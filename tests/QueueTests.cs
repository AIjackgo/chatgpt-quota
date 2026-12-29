using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;

namespace ChatGPTQuota
{
    sealed class QueueClock : IQueueClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }

    sealed class QueueFakeGateway : IQueueGateway
    {
        public QueueAccountInfo Account = new QueueAccountInfo();
        public string LastPrompt = "";
        public string LastCwd = "";
        public string LastThreadId = "";
        public List<string> Prompts = new List<string>();
        public Queue<TurnOutcome> Outcomes = new Queue<TurnOutcome>();
        public Queue<Exception> SendFailures = new Queue<Exception>();
        public int CreateFailures = 0;
        public int CreateCalls = 0;
        public int SendCalls = 0;
        public int ResumeCalls = 0;
        public string ThreadCwd = "";
        public string InspectLastTurnId = "";
        public string InspectReturnId = null;
        public bool InspectExists = true;
        public bool InspectArchived = false;
        public bool InspectBusy = false;
        public bool IsAvailable(out string reason) { reason = ""; return true; }
        public IQueueSession Open() { return new QueueFakeSession(this); }
        public List<ThreadChoice> ListThreads(string cwd, out string error) { error = ""; return new List<ThreadChoice>(); }
        public ThreadTargetInfo Inspect(string threadId) { return new ThreadTargetInfo { Exists = true, ThreadId = threadId, LastTurnId = "" }; }
        public RuntimeProbeInfo Probe() { return new RuntimeProbeInfo { Available = true }; }
        public void Dispose() { }
    }

    sealed class QueueFakeSession : IQueueSession
    {
        readonly QueueFakeGateway gateway;
        public QueueFakeSession(QueueFakeGateway gateway) { this.gateway = gateway; }
        public QueueAccountInfo ReadAccount() { return gateway.Account; }
        public ThreadTargetInfo InspectThread(string threadId)
        {
            return new ThreadTargetInfo
            {
                Exists = gateway.InspectExists, ThreadId = String.IsNullOrEmpty(gateway.InspectReturnId) ? threadId : gateway.InspectReturnId, LastTurnId = gateway.InspectLastTurnId,
                Cwd = gateway.ThreadCwd, Archived = gateway.InspectArchived, Busy = gateway.InspectBusy
            };
        }
        public List<ThreadChoice> ListThreads(string cwd) { return new List<ThreadChoice>(); }
        public string EnsureExistingThread(string threadId, string cwd, bool readOnly) { return threadId; }
        public string CreateThread(string cwd, bool readOnly, Action<string> persistThreadId)
        {
            gateway.CreateCalls++;
            if (gateway.CreateFailures > 0)
            {
                gateway.CreateFailures--;
                throw new QueueThreadException(QueueFailureKind.NotSent, "模拟建连失败");
            }
            string id = "thread-fake-" + gateway.CreateCalls.ToString("D4");
            gateway.LastCwd = cwd;
            if (String.IsNullOrEmpty(gateway.ThreadCwd)) gateway.ThreadCwd = cwd;
            persistThreadId(id);
            return id;
        }
        public TurnOutcome SendTurn(string threadId, string prompt, Action<string> persistTurnId, Action<RunEventInfo> onEvent, Func<bool> stopRequested)
        {
            gateway.SendCalls++;
            gateway.LastPrompt = prompt;
            gateway.LastThreadId = threadId;
            gateway.Prompts.Add(prompt);
            string turnId = "turn-fake-" + gateway.SendCalls.ToString("D4");
            persistTurnId(turnId);
            onEvent(new RunEventInfo { Kind = "progress", Text = "working in test" });
            if (gateway.SendFailures.Count > 0) throw gateway.SendFailures.Dequeue();
            gateway.InspectLastTurnId = turnId;
            TurnOutcome outcome;
            if (gateway.Outcomes.Count > 0) outcome = gateway.Outcomes.Dequeue();
            else outcome = new TurnOutcome
            {
                Kind = OutcomeKinds.Completed, TurnId = turnId,
                FinalMessage = "FULL PRIVATE REPLY SHOULD NOT BE ARCHIVED", Summary = "完成测试摘要"
            };
            if (String.IsNullOrEmpty(outcome.TurnId)) outcome.TurnId = turnId;
            return outcome;
        }
        public TurnOutcome ResumeWait(string threadId, string turnId, Action<RunEventInfo> onEvent, Func<bool> stopRequested)
        {
            gateway.ResumeCalls++;
            return new TurnOutcome { Kind = OutcomeKinds.Completed, TurnId = turnId, FinalMessage = "resumed", Summary = "已恢复" };
        }
        public void RequestStop() { }
        public void Abort() { }
        public void Dispose() { }
    }

    public static class QueueTests
    {
        static int failures = 0;
        static void Check(bool condition, string name, string detail = "")
        {
            if (condition) Console.WriteLine("PASS " + name);
            else { failures++; Console.WriteLine("FAIL " + name + (String.IsNullOrEmpty(detail) ? "" : " :: " + detail)); }
        }

        static QuotaData Sample(DateTimeOffset now, int shortUsed, int weekUsed, int resetMinutes = 300)
        {
            var bucket = new QuotaBucket { Id = "codex" };
            bucket.Windows.Add(new WindowLimit { Minutes = 300, Used = shortUsed, Reset = now.AddMinutes(resetMinutes) });
            bucket.Windows.Add(new WindowLimit { Minutes = 10080, Used = weekUsed, Reset = now.AddDays(7) });
            return new QuotaData
            {
                Account = new Identity { Type = "chatgpt", Email = "tester@example.com", Plan = "plus" },
                Primary = bucket, Fetched = now
            };
        }

        static TaskItem Draft(string cwd, string prompt = "测试提示词")
        {
            return new TaskItem
            {
                Name = "测试任务", Prompt = prompt, Cwd = cwd, ThreadMode = "new",
                Acceptance = "auto", ReadOnly = true, TriggerType = TriggerTypes.Delay, DelayMinutes = 1,
                ReservePercent = 10, MaxRetries = 3, MaxContinuations = 2
            };
        }

        static void TestQuotaDelayAndArchive()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_queue_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 100);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = Draft(dir);
                string error;
                Check(engine.SaveTask(task, out error), "queue save draft", error);
                Check(engine.ConfirmEnable(task.TaskId, out error), "queue confirm enable", error);
                engine.Evaluate();
                QueueTaskView view = engine.GetView(task.TaskId);
                Check(view != null && view.Task.State == TaskStates.Waiting && !view.IsActive, "delay waits for due time");

                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                sample = Sample(clock.UtcNow, 0, 100);
                engine.ProvideQuota(sample);
                engine.Evaluate();
                view = engine.GetView(task.TaskId);
                Check(view != null && view.Task.State == TaskStates.Waiting && !view.IsActive, "week 0% blocks start", Describe(view, store));
                Check(view != null && (view.WaitingReason ?? "").Contains("预留"), "waiting reason explains reserve", view == null ? "" : view.WaitingReason);

                sample = Sample(clock.UtcNow, 0, 90);
                engine.ProvideQuota(sample);
                engine.Evaluate();
                view = engine.GetView(task.TaskId);
                Check(view != null && view.Task.State == TaskStates.Waiting && !view.IsActive, "week 10% equal to reserve still blocks", Describe(view, store));

                sample = Sample(clock.UtcNow, 0, 89);
                engine.ProvideQuota(sample);
                engine.Evaluate();
                view = engine.GetView(task.TaskId);
                Check(view != null && view.Task.State == TaskStates.Succeeded, "week 11% with reserve 10% runs", Describe(view, store));
                Check(gateway.LastPrompt == "测试提示词", "exact confirmed prompt sent");
                List<RunInstance> runs = store.LoadRuns();
                Check(runs.Count == 1 && runs[0].State == RunStates.Succeeded, "run archived once");
                Check(runs.Count == 1 && String.IsNullOrEmpty(runs[0].FinalMessage), "archived record drops full reply");
                Check(runs.Count == 1 && (runs[0].Summary ?? "").IndexOf("FULL PRIVATE", StringComparison.Ordinal) < 0, "archived summary has no private full reply");
                engine.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static string Describe(QueueTaskView v, QueueStore store)
        {
            if (v == null) return "no view";
            string active = store.Data.ActiveRun == null ? "none" : store.Data.ActiveRun.State + "/" + store.Data.ActiveRun.WaitingReason;
            return "task=" + v.Task.State + " display=" + v.DisplayState + " active=" + v.IsActive + " run=" + active + " reason=" + v.WaitingReason + " runs=" + store.LoadRuns().Count;
        }

        static void TestSingleWindowAndDaylight()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_queue_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                TimeZoneInfo zone;
                try { zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York"); }
                catch (TimeZoneNotFoundException) { zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); }
                // 2026-03-08 02:30 does not exist in New York; first valid local time is 03:00.
                DateTimeOffset occurrence = QueueTime.DailyOccurrenceUtc(new DateTime(2026, 3, 8), new TimeSpan(2, 30, 0), zone);
                TimeZoneInfo.ConvertTime(occurrence, zone);
                DateTime local = TimeZoneInfo.ConvertTime(occurrence, zone).DateTime;
                Check(local.Hour == 3 && local.Minute == 0, "DST gap shifts 02:30 to 03:00", local.ToString("yyyy-MM-dd HH:mm"));
                DateTimeOffset first = QueueTime.DailyOccurrenceUtc(new DateTime(2026, 11, 1), new TimeSpan(1, 30, 0), zone);
                DateTimeOffset second = first.AddHours(1);
                Check(second.ToLocalTime().Hour == first.ToLocalTime().Hour || TimeZoneInfo.ConvertTime(second, zone).Hour == 1, "DST overlap deterministic");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static long LocalTicks(DateTime date, int hour)
        {
            var local = new DateTime(date.Year, date.Month, date.Day, hour, 0, 0, DateTimeKind.Unspecified);
            return TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local).Ticks;
        }

        static RunInstance Run(string id, string taskId, DateTime localDate, int hour)
        {
            long ticks = LocalTicks(localDate, hour);
            return new RunInstance
            {
                RunId = id, TaskId = taskId, State = RunStates.Succeeded,
                StartedUtcTicks = ticks, EndedUtcTicks = ticks + TimeSpan.FromMinutes(1).Ticks,
                Summary = "完成 " + id
            };
        }

        static void TestRetryNotSent()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_retry_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 20);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = Draft(dir, "retry prompt");
                task.MaxRetries = 3;
                string error;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "retry task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                sample = Sample(clock.UtcNow, 0, 20);
                engine.ProvideQuota(sample);
                gateway.CreateFailures = 1;
                engine.Evaluate();
                RunInstance active = store.Data.ActiveRun;
                Check(active != null && active.State == RunStates.WaitingRetry && active.Attempt == 1, "not-sent failure schedules retry",
                    active == null ? "no active" : active.State + "/attempt " + active.Attempt);
                Check(gateway.CreateCalls == 1 && gateway.SendCalls == 0, "not-sent failure never sends prompt");
                int callsBefore = gateway.CreateCalls;
                engine.Evaluate();
                Check(gateway.CreateCalls == callsBefore, "retry waits for backoff time");
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                sample = Sample(clock.UtcNow, 0, 20);
                engine.ProvideQuota(sample);
                engine.Evaluate();
                QueueTaskView view = engine.GetView(task.TaskId);
                Check(view != null && view.Task.State == TaskStates.Succeeded && gateway.SendCalls == 1, "not-sent retry succeeds after backoff", Describe(view, store));
                Check(store.LoadRuns().Count == 1 && store.LoadRuns()[0].State == RunStates.Succeeded, "retry archives exactly one successful run");
                engine.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestUnknownReceipt()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_unknown_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 20);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = Draft(dir, "unknown prompt");
                string error;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "unknown task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                sample = Sample(clock.UtcNow, 0, 20);
                engine.ProvideQuota(sample);
                gateway.SendFailures.Enqueue(new QueueThreadException(QueueFailureKind.Unknown, "连接断开，未收到完成回执"));
                engine.Evaluate();
                RunInstance active = store.Data.ActiveRun;
                Check(active != null && active.State == RunStates.NeedsAttention && active.AttentionKind == "unknown", "ambiguous receipt pauses for manual review",
                    active == null ? "no active" : active.State + "/" + active.AttentionKind);
                Check(store.Data.SystemPause && gateway.SendCalls == 1, "ambiguous receipt pauses queue after one send");
                engine.Evaluate();
                engine.Evaluate();
                Check(gateway.SendCalls == 1, "ambiguous receipt never auto-resends");
                bool resolved = engine.ResolveActive("cancel", out error);
                Check(resolved && store.Data.ActiveRun == null && !store.Data.SystemPause, "manual cancel clears ambiguous receipt pause", error);
                QueueTaskView view = engine.GetView(task.TaskId);
                Check(view != null && view.Task.State == TaskStates.Cancelled && store.LoadRuns().Count == 1, "cancel after ambiguous receipt archives once", Describe(view, store));
                engine.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestApprovalOutcome()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_approval_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 20);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = Draft(dir, "approval prompt");
                string error;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "approval task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                sample = Sample(clock.UtcNow, 0, 20);
                engine.ProvideQuota(sample);
                gateway.Outcomes.Enqueue(new TurnOutcome { Kind = OutcomeKinds.Approval, Message = "需要批准执行命令" });
                engine.Evaluate();
                RunInstance active = store.Data.ActiveRun;
                Check(active != null && active.State == RunStates.NeedsAttention && active.AttentionKind == "approval", "approval request needs human attention",
                    active == null ? "no active" : active.State + "/" + active.AttentionKind);
                Check(store.Data.SystemPause && gateway.SendCalls == 1, "approval pauses queue without auto-approving");
                engine.Evaluate();
                Check(gateway.SendCalls == 1, "approval is not answered automatically");
                bool resolved = engine.ResolveActive("cancel", out error);
                Check(resolved && store.Data.ActiveRun == null && !store.Data.SystemPause, "human cancel clears approval pause", error);
                Check(engine.GetView(task.TaskId).Task.State == TaskStates.Cancelled && store.LoadRuns().Count == 1, "approval cancel archives once");
                engine.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestAutoContinuation()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_cont_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 85);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = Draft(dir, "original prompt for continuation");
                task.AutoContinue = true;
                task.MaxContinuations = 2;
                string error;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "continuation task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                sample = Sample(clock.UtcNow, 0, 85);
                engine.ProvideQuota(sample);
                gateway.Outcomes.Enqueue(new TurnOutcome
                {
                    Kind = OutcomeKinds.QuotaExhausted, Summary = "额度耗尽，本轮中断",
                    FinalMessage = "phase one finished; remaining files pending"
                });
                engine.Evaluate();
                RunInstance active = store.Data.ActiveRun;
                Check(active != null && active.State == RunStates.WaitingRecovery && active.Continuations == 0, "quota exhaustion waits for recovery",
                    active == null ? "no active" : active.State + "/" + active.Continuations);
                Check(gateway.SendCalls == 1 && gateway.InspectLastTurnId == "turn-fake-0001", "quota exhaustion records existing turn");
                clock.UtcNow = clock.UtcNow.AddDays(7).AddMinutes(1);
                sample = Sample(clock.UtcNow, 0, 10);
                engine.ProvideQuota(sample);
                engine.Evaluate();
                QueueTaskView view = engine.GetView(task.TaskId);
                Check(gateway.SendCalls == 2 && gateway.Prompts.Count == 2, "quota recovery sends one continuation", "calls=" + gateway.SendCalls);
                Check(gateway.Prompts.Count == 2 && gateway.Prompts[1].Contains("自动续做") && gateway.Prompts[1].Contains("original prompt for continuation") &&
                    gateway.Prompts[1].Contains("phase one finished"), "continuation prompt includes original and progress summary");
                Check(view != null && view.Task.State == TaskStates.Succeeded && store.Data.ActiveRun == null, "continuation completes task", Describe(view, store));
                List<RunInstance> runs = store.LoadRuns();
                Check(runs.Count == 1 && runs[0].State == RunStates.Succeeded && runs[0].Continuations == 1, "continuation archives one run with count");
                engine.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestManualQuotaContinuation()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_manualcont_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 85);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = Draft(dir, "manual continuation prompt");
                task.AutoContinue = false;
                task.MaxContinuations = 2;
                string error;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "manual continuation task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                sample = Sample(clock.UtcNow, 0, 85);
                engine.ProvideQuota(sample);
                gateway.Outcomes.Enqueue(new TurnOutcome { Kind = OutcomeKinds.QuotaExhausted, Summary = "quota stop", FinalMessage = "partial work" });
                engine.Evaluate();
                RunInstance active = store.Data.ActiveRun;
                Check(active != null && active.State == RunStates.NeedsAttention && active.AttentionKind == "quotaManual", "quota stop awaits manual choice when auto continuation is off",
                    active == null ? "no active" : active.State + "/" + active.AttentionKind);
                Check(active != null && active.RecoveryWindowMinutes == 10080 && active.RecoveryResetTicks > QueueTime.NowTicks(clock.UtcNow) && active.RecoveryBaselineRemaining > 14.5,
                    "manual quota stop records blocking recovery window", active == null ? "" : active.RecoveryWindowMinutes + "/" + active.RecoveryBaselineRemaining);
                Check(gateway.SendCalls == 1 && active != null && active.EndedUtcTicks == 0, "manual quota stop keeps slot without resending");
                bool resolved = engine.ResolveActive("continue", out error);
                active = store.Data.ActiveRun;
                Check(resolved && active != null && active.State == RunStates.WaitingRecovery, "manual continue enters waiting recovery", error);
                Check(!engine.GetView(task.TaskId).Task.AutoContinue, "manual continue does not enable automatic continuation");
                Check(gateway.SendCalls == 1, "manual continue still waits for quota reset");
                clock.UtcNow = clock.UtcNow.AddDays(7).AddMinutes(1);
                engine.ProvideQuota(Sample(clock.UtcNow, 0, 10));
                engine.Evaluate();
                QueueTaskView view = engine.GetView(task.TaskId);
                Check(gateway.SendCalls == 2 && view != null && view.Task.State == TaskStates.Succeeded, "manual continuation sends once after quota recovery", Describe(view, store));
                Check(store.LoadRuns().Count == 1 && store.LoadRuns()[0].Continuations == 1, "manual continuation archives one run");
                engine.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestManualContinueRepeatedStop()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_manualrepeat_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 85);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = Draft(dir, "manual repeated stop prompt");
                task.AutoContinue = false;
                task.MaxContinuations = 2;
                string error;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "manual repeated stop task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                engine.ProvideQuota(Sample(clock.UtcNow, 0, 85));
                gateway.Outcomes.Enqueue(new TurnOutcome { Kind = OutcomeKinds.QuotaExhausted, Message = "quota one", FinalMessage = "part one" });
                engine.Evaluate();
                Check(engine.ResolveActive("continue", out error), "manual repeated stop first continue", error);
                clock.UtcNow = clock.UtcNow.AddDays(7).AddMinutes(1);
                engine.ProvideQuota(Sample(clock.UtcNow, 0, 10));
                gateway.Outcomes.Enqueue(new TurnOutcome { Kind = OutcomeKinds.QuotaExhausted, Message = "quota two", FinalMessage = "part two" });
                engine.Evaluate();
                QueueTaskView view = engine.GetView(task.TaskId);
                RunInstance active = store.Data.ActiveRun;
                Check(gateway.SendCalls == 2, "manual continuation sent one continuation before second stop");
                Check(active != null && active.State == RunStates.NeedsAttention && active.AttentionKind == "quotaManual",
                    "second quota exhaustion requires another manual decision when auto continuation is off", active == null ? "no active" : active.State + "/" + active.AttentionKind);
                Check(view != null && !view.Task.AutoContinue && view.Task.State == TaskStates.Waiting, "manual continuation never enables auto mode for later stops");
                engine.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestContinuationLimit()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_contlimit_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 85);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = Draft(dir, "limit prompt");
                task.AutoContinue = true;
                task.MaxContinuations = 1;
                string error;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "limit task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                engine.ProvideQuota(Sample(clock.UtcNow, 0, 85));
                gateway.Outcomes.Enqueue(new TurnOutcome { Kind = OutcomeKinds.QuotaExhausted, Summary = "first quota stop", FinalMessage = "part one" });
                gateway.Outcomes.Enqueue(new TurnOutcome { Kind = OutcomeKinds.QuotaExhausted, Summary = "second quota stop", FinalMessage = "part two" });
                engine.Evaluate();
                Check(gateway.SendCalls == 1 && store.Data.ActiveRun != null && store.Data.ActiveRun.State == RunStates.WaitingRecovery, "limit run waits after first quota stop");
                clock.UtcNow = clock.UtcNow.AddDays(7).AddMinutes(1);
                engine.ProvideQuota(Sample(clock.UtcNow, 0, 30));
                engine.Evaluate();
                RunInstance active = store.Data.ActiveRun;
                Check(gateway.SendCalls == 2 && active != null && active.State == RunStates.NeedsAttention && active.AttentionKind == "quotaMax",
                    "continuation limit stops at configured maximum", active == null ? "no active" : active.State + "/" + active.AttentionKind);
                Check(active != null && active.Continuations == 1, "continuation count respects maximum");
                clock.UtcNow = clock.UtcNow.AddDays(7).AddMinutes(1);
                engine.ProvideQuota(Sample(clock.UtcNow, 0, 0));
                engine.Evaluate();
                Check(gateway.SendCalls == 2, "continuation limit never auto-sends beyond maximum");
                bool resolved = engine.ResolveActive("continue", out error);
                Check(resolved && engine.GetTaskForEdit(task.TaskId).MaxContinuations == 2, "human continue raises continuation limit explicitly", error);
                QueueTaskView limitView = engine.GetView(task.TaskId);
                Check(gateway.SendCalls == 3 && store.Data.ActiveRun == null && limitView != null && limitView.Task.State == TaskStates.Succeeded,
                    "human continue resumes once when quota already recovered", Describe(limitView, store));
                engine.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static TaskItem ExistingDraft(string cwd, string prompt)
        {
            TaskItem t = Draft(cwd, prompt);
            t.Name = "原对话任务";
            t.ThreadMode = "existing";
            t.ThreadId = "thread-existing-0001";
            t.ThreadTitle = "已有线程";
            t.BaselineTurnId = "";
            return t;
        }

        static void TestRecoveryTriggerConfirmation()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_recovery_trigger_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                // Case 1: chosen window's reset time has already passed at confirmation.
                var store = new QueueStore(Path.Combine(dir, "a"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData expired = Sample(clock.UtcNow, 20, 20);
                expired.Primary.Windows[0].Reset = clock.UtcNow.AddMinutes(-1);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(expired), Label = "t@example.com" };
                engine.ProvideQuota(expired);
                TaskItem task = Draft(dir, "recovery expired cycle prompt");
                task.TriggerType = TriggerTypes.Recovery; task.RecoveryWindowMinutes = 300; task.RecoveryNextCycle = false;
                string error;
                Check(engine.SaveTask(task, out error), "recovery task draft saves", error);
                Check(!engine.ConfirmEnable(task.TaskId, out error) && (error ?? "").Contains("预计重置时间"),
                    "confirming expired recovery cycle requires explicit choice", error);
                task.RecoveryNextCycle = true;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "explicit next-cycle recovery confirms", error);
                QueueTaskView confirmed = engine.GetView(task.TaskId);
                Check(confirmed != null && confirmed.Task.RecoveryResetUtcTicks > QueueTime.NowTicks(clock.UtcNow) &&
                    confirmed.Task.RecoveryRemaining == 0, "explicit next-cycle recovery schedules a future reset and zero baseline",
                    confirmed == null ? "" : confirmed.Task.RecoveryResetUtcTicks + "/" + confirmed.Task.RecoveryRemaining);
                engine.Evaluate();
                Check(gateway.SendCalls == 0, "explicit next-cycle recovery waits for its reset");
                long scheduledReset = confirmed.Task.RecoveryResetUtcTicks;
                clock.UtcNow = new DateTimeOffset(scheduledReset, TimeSpan.Zero).AddSeconds(2);
                QuotaData recovered = Sample(clock.UtcNow, 0, 0);
                engine.ProvideQuota(recovered);
                engine.Evaluate();
                QueueTaskView done = engine.GetView(task.TaskId);
                Check(gateway.SendCalls == 1 && done != null && done.Task.State == TaskStates.Succeeded,
                    "explicit next-cycle recovery runs once after new cycle arrives", Describe(done, store));
                engine.Shutdown();

                // Case 2: future reset at confirmation; stale old-cycle sample must be ignored, then a new cycle starts once.
                clock.UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
                var store2 = new QueueStore(Path.Combine(dir, "b"), true);
                var gateway2 = new QueueFakeGateway();
                var engine2 = new QueueEngine(store2, clock, delegate { return gateway2; }, true, true);
                QuotaData initial = Sample(clock.UtcNow, 20, 20);
                gateway2.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(initial), Label = "t@example.com" };
                engine2.ProvideQuota(initial);
                TaskItem task2 = Draft(dir, "recovery old cycle prompt");
                task2.TriggerType = TriggerTypes.Recovery; task2.RecoveryWindowMinutes = 300;
                Check(engine2.SaveTask(task2, out error) && engine2.ConfirmEnable(task2.TaskId, out error), "future recovery task save and confirm", error);
                QueueTaskView view2 = engine2.GetView(task2.TaskId);
                Check(view2 != null && view2.Task.RecoveryResetUtcTicks == QueueTime.Ticks(initial.Primary.Windows[0].Reset.Value) &&
                    view2.Task.RecoveryRemaining > 79.5 && view2.Task.RecoveryRemaining < 80.5, "future recovery task records reset and remaining baseline");
                clock.UtcNow = clock.UtcNow.AddMinutes(301);
                QuotaData stale = Sample(clock.UtcNow, 0, 0);
                stale.Primary.Windows[0].Reset = initial.Primary.Windows[0].Reset;
                stale.Primary.Windows[0].Used = 0;
                engine2.ProvideQuota(stale);
                engine2.Evaluate();
                QueueTaskView waiting = engine2.GetView(task2.TaskId);
                Check(gateway2.SendCalls == 0 && waiting != null && waiting.Task.State == TaskStates.Waiting,
                    "old cycle sample after reset does not dispatch", Describe(waiting, store2));
                QuotaData fresh = Sample(clock.UtcNow, 0, 0);
                engine2.ProvideQuota(fresh);
                engine2.Evaluate();
                QueueTaskView run2 = engine2.GetView(task2.TaskId);
                Check(gateway2.SendCalls == 1 && run2 != null && run2.Task.State == TaskStates.Succeeded,
                    "new cycle sample dispatches recovery task once", Describe(run2, store2));
                engine2.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestTargetGuards()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_guard_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "a"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 20);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = ExistingDraft(dir, "archived prompt");
                TaskItem otherA = Draft(dir, "independent prompt after archived target");
                string error;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "existing thread task save and enable", error);
                Check(engine.SaveTask(otherA, out error) && engine.ConfirmEnable(otherA.TaskId, out error), "independent task after archived target saves", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                engine.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                gateway.ThreadCwd = dir;
                gateway.InspectArchived = true;
                engine.Evaluate();
                QueueTaskView view = engine.GetView(task.TaskId);
                QueueTaskView viewOtherA = engine.GetView(otherA.TaskId);
                Check(gateway.SendCalls == 0 && gateway.CreateCalls == 0, "archived thread blocks dispatch without sending");
                Check(store.Data.ActiveRun == null && view != null && view.Task.State == TaskStates.NeedsAttention && (view.WaitingReason ?? "").Contains("归档"),
                    "archived thread requires attention", view == null ? "" : view.WaitingReason);
                Check(store.Data.SystemPause && viewOtherA != null && viewOtherA.Task.State == TaskStates.Waiting && (store.Data.PauseReason ?? "").Contains("目标对话"),
                    "archived thread pauses whole queue for confirmation", store.Data.PauseReason);
                engine.Shutdown();

                var storeB = new QueueStore(Path.Combine(dir, "b"), true);
                var gatewayB = new QueueFakeGateway();
                gatewayB.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                var engineB = new QueueEngine(storeB, clock, delegate { return gatewayB; }, true, true);
                engineB.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                TaskItem taskB = ExistingDraft(dir, "mismatch prompt");
                TaskItem otherB = Draft(dir, "independent prompt after mismatched target");
                Check(engineB.SaveTask(taskB, out error) && engineB.ConfirmEnable(taskB.TaskId, out error), "mismatch task save and enable", error);
                Check(engineB.SaveTask(otherB, out error) && engineB.ConfirmEnable(otherB.TaskId, out error), "independent task after mismatched target saves", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(1);
                engineB.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                gatewayB.ThreadCwd = dir;
                gatewayB.InspectReturnId = "thread-other-9999";
                engineB.Evaluate();
                QueueTaskView viewB = engineB.GetView(taskB.TaskId);
                QueueTaskView viewOtherB = engineB.GetView(otherB.TaskId);
                Check(gatewayB.SendCalls == 0 && gatewayB.CreateCalls == 0, "returned thread id mismatch blocks sending");
                Check(viewB != null && viewB.Task.State == TaskStates.NeedsAttention && (viewB.WaitingReason ?? "").Contains("标识"),
                    "returned thread id mismatch needs attention", viewB == null ? "" : viewB.WaitingReason);
                Check(storeB.Data.SystemPause && viewOtherB != null && viewOtherB.Task.State == TaskStates.Waiting,
                    "returned thread id mismatch pauses whole queue");
                engineB.Shutdown();

                var storeC = new QueueStore(Path.Combine(dir, "c"), true);
                var gatewayC = new QueueFakeGateway();
                gatewayC.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                var engineC = new QueueEngine(storeC, clock, delegate { return gatewayC; }, true, true);
                engineC.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                TaskItem taskC = Draft(dir, "account switch prompt");
                Check(engineC.SaveTask(taskC, out error) && engineC.ConfirmEnable(taskC.TaskId, out error), "account switch task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(1);
                engineC.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                gatewayC.Account = new QueueAccountInfo { ScopeKey = "other-account-scope", Label = "other@example.com" };
                engineC.Evaluate();
                QueueTaskView viewC = engineC.GetView(taskC.TaskId);
                Check(gatewayC.SendCalls == 0 && gatewayC.CreateCalls == 0, "account switch blocks before creating thread or sending");
                Check(storeC.Data.ActiveRun == null && storeC.Data.SystemPause && viewC != null && viewC.Task.State == TaskStates.NeedsAttention,
                    "account switch pauses queue for confirmation", viewC == null ? "" : viewC.WaitingReason);
                engineC.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestReviewAndPause()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_review_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "a"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 20);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem taskA = Draft(dir, "review approve prompt");
                taskA.Acceptance = "review";
                TaskItem taskB = Draft(dir, "dependent after review prompt");
                taskB.TriggerType = TriggerTypes.After;
                string error;
                Check(engine.SaveTask(taskA, out error), "review predecessor saves", error);
                taskB.DependsOn = taskA.TaskId;
                Check(engine.SaveTask(taskB, out error), "review dependent saves", error);
                Check(engine.ConfirmEnable(taskA.TaskId, out error) && engine.ConfirmEnable(taskB.TaskId, out error), "review tasks enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                engine.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                gateway.Outcomes.Enqueue(new TurnOutcome { Kind = OutcomeKinds.Completed, Summary = "已完成，请复核", FinalMessage = "private details" });
                engine.Evaluate();
                QueueTaskView viewA = engine.GetView(taskA.TaskId);
                QueueTaskView viewB = engine.GetView(taskB.TaskId);
                Check(gateway.SendCalls == 1 && viewA != null && viewA.Task.State == TaskStates.NeedsAttention && viewA.Task.ReviewPending,
                    "completed review task waits for human", Describe(viewA, store));
                Check(viewB != null && viewB.Task.State == TaskStates.Waiting && gateway.SendCalls == 1, "dependent waits while predecessor review is pending");
                Check(engine.ApproveTaskReview(taskA.TaskId, true, out error), "approve pending review", error);
                viewA = engine.GetView(taskA.TaskId);
                viewB = engine.GetView(taskB.TaskId);
                Check(viewA != null && viewA.Task.State == TaskStates.Succeeded && !viewA.Task.ReviewPending && (viewA.Task.LastSummary ?? "").Contains("复核通过"),
                    "approved review marks task succeeded", Describe(viewA, store));
                Check(viewB != null && viewB.Task.State == TaskStates.Succeeded && gateway.SendCalls == 2,
                    "approving predecessor releases dependent task", Describe(viewB, store));
                RunInstance archivedA = store.LoadRuns().FirstOrDefault(r => r.RunId == viewA.Task.LastRunId);
                Check(archivedA != null && archivedA.State == RunStates.Succeeded && (archivedA.Summary ?? "").Contains("人工复核通过"), "approved run record updated");
                engine.Shutdown();

                var storeB = new QueueStore(Path.Combine(dir, "b"), true);
                var gatewayB = new QueueFakeGateway();
                var engineB = new QueueEngine(storeB, clock, delegate { return gatewayB; }, true, true);
                QuotaData sampleB = Sample(clock.UtcNow, 0, 20);
                gatewayB.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sampleB), Label = "t@example.com" };
                engineB.ProvideQuota(sampleB);
                TaskItem taskC = Draft(dir, "review reject prompt");
                taskC.Acceptance = "review";
                Check(engineB.SaveTask(taskC, out error) && engineB.ConfirmEnable(taskC.TaskId, out error), "reject review task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(1);
                engineB.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                gatewayB.Outcomes.Enqueue(new TurnOutcome { Kind = OutcomeKinds.Completed, Summary = "结果不符合标准", FinalMessage = "bad result body" });
                engineB.Evaluate();
                Check(engineB.ApproveTaskReview(taskC.TaskId, false, out error), "reject pending review", error);
                QueueTaskView viewC = engineB.GetView(taskC.TaskId);
                Check(viewC != null && viewC.Task.State == TaskStates.Failed && !viewC.Task.ReviewPending && (viewC.Task.LastSummary ?? "").Contains("复核未通过"),
                    "rejected review marks task failed", Describe(viewC, storeB));
                RunInstance archivedC = storeB.LoadRuns().FirstOrDefault(r => r.RunId == viewC.Task.LastRunId);
                Check(archivedC != null && archivedC.State == RunStates.Failed && (archivedC.Summary ?? "").Contains("人工复核未通过") && String.IsNullOrEmpty(archivedC.FinalMessage),
                    "rejected run archived without full reply");
                engineB.Shutdown();

                var storeC = new QueueStore(Path.Combine(dir, "c"), true);
                var gatewayC = new QueueFakeGateway();
                var engineC = new QueueEngine(storeC, clock, delegate { return gatewayC; }, true, true);
                QuotaData sampleC = Sample(clock.UtcNow, 0, 20);
                gatewayC.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sampleC), Label = "t@example.com" };
                engineC.ProvideQuota(sampleC);
                TaskItem taskD = Draft(dir, "paused prompt one");
                TaskItem taskE = Draft(dir, "paused prompt two");
                Check(engineC.SaveTask(taskD, out error) && engineC.SaveTask(taskE, out error) && engineC.ConfirmEnable(taskD.TaskId, out error) && engineC.ConfirmEnable(taskE.TaskId, out error),
                    "pause tasks save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                engineC.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                Check(engineC.SetPaused(true, out error), "pause all succeeds", error);
                engineC.Evaluate();
                Check(gatewayC.SendCalls == 0 && storeC.Data.Paused && engineC.GetSummary().UserPaused, "pause all blocks new dispatch");
                Check(engineC.SetPaused(false, out error), "resume queue succeeds", error);
                engineC.Evaluate();
                if (gatewayC.SendCalls < 2) engineC.Evaluate();
                QueueTaskView viewD = engineC.GetView(taskD.TaskId);
                QueueTaskView viewE = engineC.GetView(taskE.TaskId);
                Check(gatewayC.SendCalls == 2 && viewD != null && viewD.Task.State == TaskStates.Succeeded && viewE != null && viewE.Task.State == TaskStates.Succeeded,
                    "resume dispatches paused due tasks in order", "sends=" + gatewayC.SendCalls + " / " + Describe(viewD, storeC) + " / " + Describe(viewE, storeC));
                engineC.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestDependencies()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_dep_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue"), true);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 20);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                string error;
                TaskItem a = Draft(dir, "prompt A"); a.Name = "任务A";
                Check(engine.SaveTask(a, out error) && engine.ConfirmEnable(a.TaskId, out error), "dependency predecessor save and enable", error);
                TaskItem c = Draft(dir, "prompt C"); c.Name = "任务C";
                Check(engine.SaveTask(c, out error) && engine.ConfirmEnable(c.TaskId, out error), "independent task save and enable", error);
                TaskItem b = Draft(dir, "prompt B"); b.Name = "任务B";
                b.TriggerType = TriggerTypes.After; b.DependsOn = a.TaskId;
                Check(engine.SaveTask(b, out error) && engine.ConfirmEnable(b.TaskId, out error), "dependent task save and enable", error);
                Check(gateway.Prompts.Count == 0 && engine.GetView(b.TaskId).Task.State == TaskStates.Waiting, "dependent task waits before predecessor completes");
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                sample = Sample(clock.UtcNow, 0, 20);
                engine.ProvideQuota(sample);
                engine.Evaluate();
                Check(gateway.Prompts.Count == 3 && gateway.Prompts[0] == "prompt A" && gateway.Prompts[1] == "prompt C" && gateway.Prompts[2] == "prompt B",
                    "dependent runs after predecessor in user order", String.Join(",", gateway.Prompts.ToArray()));
                Check(engine.GetView(a.TaskId).Task.State == TaskStates.Succeeded && engine.GetView(b.TaskId).Task.State == TaskStates.Succeeded &&
                    engine.GetView(c.TaskId).Task.State == TaskStates.Succeeded, "one-slot queue completes all independent and dependent tasks");
                Check(store.LoadRuns().Count == 3, "dependency chain archives each run once");
                engine.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestCorruptStoreStopsDispatch()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_corrupt_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "queue.json"), "{not valid json", new UTF8Encoding(false));
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var gateway = new QueueFakeGateway();
                var store = new QueueStore(dir, false);
                try
                {
                    Check(!store.CanRun && !String.IsNullOrEmpty(store.Problem), "corrupt store disables dispatch", store.Problem);
                    var engine = new QueueEngine(store, clock, delegate { return gateway; }, false, true);
                    engine.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                    bool threw = false;
                    try { engine.Evaluate(); } catch (Exception) { threw = true; }
                    Check(!threw && gateway.SendCalls == 0, "corrupt store evaluate is blocked without sending");
                    engine.Shutdown();
                }
                finally { store.Dispose(); }
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static RunInstance CrashRun(TaskItem task, string dir, long nowTicks, string state, string threadId, string turnId, bool requestSent)
        {
            return new RunInstance
            {
                RunId = "R-20261220-0001", TaskId = task.TaskId, TaskName = task.Name, State = state,
                ScheduleKey = "delay:" + task.DueUtcTicks, Attempt = 0, Continuations = 0,
                ThreadMode = "new", Cwd = dir, ScopeKey = task.ScopeKey, AccountLabel = task.AccountLabel,
                StartedUtcTicks = nowTicks, UpdatedUtcTicks = nowTicks, SubmitIntentTicks = nowTicks,
                RequestSentTicks = requestSent ? nowTicks : 0, ThreadId = threadId ?? "", TurnId = turnId ?? "",
                ReadOnly = task.ReadOnly, WriteDirs = task.WriteDirs ?? "", Acceptance = task.Acceptance
            };
        }

        static void TestRestartReconciliation()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_restart_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                var store = new QueueStore(Path.Combine(dir, "queue1"), true);
                var setupGateway = new QueueFakeGateway();
                var setup = new QueueEngine(store, clock, delegate { return setupGateway; }, true, true);
                QuotaData sample = Sample(clock.UtcNow, 0, 20);
                setup.ProvideQuota(sample);
                TaskItem task = Draft(dir, "restart prompt");
                string error;
                Check(setup.SaveTask(task, out error) && setup.ConfirmEnable(task.TaskId, out error), "restart task saved and enabled", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(2);
                sample = Sample(clock.UtcNow, 0, 20);
                long nowTicks = QueueTime.NowTicks(clock.UtcNow);
                RunInstance crashed = CrashRun(task, dir, nowTicks, RunStates.Submitting, "thread-fake-0001", "", true);
                crashed.RunId = "R-20261220-0001";
                store.Data.ActiveRun = crashed;
                task.CurrentRunId = crashed.RunId;
                var gateway = new QueueFakeGateway();
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
                engine.ProvideQuota(sample);
                engine.Evaluate();
                RunInstance active = store.Data.ActiveRun;
                Check(active != null && active.State == RunStates.NeedsAttention && active.AttentionKind == "unknownSubmit" && store.Data.SystemPause,
                    "restart detects unresolved submission", active == null ? "no active" : active.State + "/" + active.AttentionKind);
                Check(gateway.SendCalls == 0 && gateway.CreateCalls == 0, "restart never resends unresolved submission");
                engine.ProvideQuota(null);
                bool resolved = engine.ResolveActive("retry_unsent", out error);
                Check(resolved && store.Data.ActiveRun == null && !store.Data.SystemPause, "confirm-unsent clears unresolved submission", error);
                Check(engine.GetView(task.TaskId).Task.State == TaskStates.Waiting && gateway.SendCalls == 0, "confirmed-unsent task requeues without auto resend");
                Check(store.LoadRuns().Count == 1 && store.LoadRuns()[0].State == RunStates.Cancelled, "confirmed-unsent archives cancelled attempt once");

                var store2 = new QueueStore(Path.Combine(dir, "queue2"), true);
                var setup2 = new QueueEngine(store2, clock, delegate { return new QueueFakeGateway(); }, true, true);
                QuotaData sample2 = Sample(clock.UtcNow, 0, 20);
                setup2.ProvideQuota(sample2);
                TaskItem task2 = Draft(dir, "resume prompt");
                Check(setup2.SaveTask(task2, out error) && setup2.ConfirmEnable(task2.TaskId, out error), "resume task saved and enabled", error);
                long nowTicks2 = QueueTime.NowTicks(clock.UtcNow);
                RunInstance running = CrashRun(task2, dir, nowTicks2, RunStates.Running, "thread-fake-0001", "turn-fake-0001", true);
                running.RunId = "R-20261220-0002";
                store2.Data.ActiveRun = running;
                task2.CurrentRunId = running.RunId;
                var gateway2 = new QueueFakeGateway();
                gateway2.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample2), Label = "t@example.com" };
                var engine2 = new QueueEngine(store2, clock, delegate { return gateway2; }, true, true);
                engine2.ProvideQuota(sample2);
                engine2.Evaluate();
                Check(gateway2.ResumeCalls == 1 && gateway2.SendCalls == 0 && gateway2.CreateCalls == 0, "restart resumes existing turn without new send");
                QueueTaskView view2 = engine2.GetView(task2.TaskId);
                Check(view2 != null && view2.Task.State == TaskStates.Succeeded && store2.Data.ActiveRun == null, "resumed turn completes once", Describe(view2, store2));
                Check(store2.LoadRuns().Count == 1 && store2.LoadRuns()[0].Summary == "已恢复", "resumed turn archived once");
                engine.Shutdown();
                engine2.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestStoreEncryptionLockAndCorruption()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_store_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                string folder = Path.Combine(dir, "queue");
                var store = new QueueStore(folder, false);
                var engine = new QueueEngine(store, clock, delegate { return new QueueFakeGateway(); }, false, true);
                TaskItem task = Draft(dir, "SECRET_PROMPT_SHOULD_BE_ENCRYPTED");
                string error;
                Check(engine.SaveTask(task, out error), "non-demo queue save", error);
                string raw = File.ReadAllText(store.QueuePath, Encoding.UTF8);
                Check(raw.IndexOf("SECRET_PROMPT_SHOULD_BE_ENCRYPTED", StringComparison.Ordinal) < 0, "queue file never stores plaintext prompt");
                string storedCipher = store.Data.Tasks[0].PromptCipher;
                Check(!String.IsNullOrEmpty(storedCipher) && raw.Contains("PromptCipher") && raw.Contains(storedCipher), "queue file prompt cipher is DPAPI protected");
                var second = new QueueStore(folder, false);
                Check(!second.CanRun && !String.IsNullOrEmpty(second.Problem), "second writer is blocked by single-instance lock", second.Problem);
                second.Dispose();
                Check(store.CanRun, "first writer remains usable after second lock attempt");
                engine.Shutdown();
                store.Dispose();

                var reopened = new QueueStore(folder, false);
                bool loadedPrompt = reopened.Data.Tasks.Any(t => t.Prompt == "SECRET_PROMPT_SHOULD_BE_ENCRYPTED");
                Check(reopened.CanRun && loadedPrompt, "reopened queue decrypts prompt for same Windows user", reopened.Problem);
                reopened.Dispose();

                string broken = raw.Replace(storedCipher, "!!!not-a-valid-cipher!!!");
                File.WriteAllText(Path.Combine(folder, "queue.json"), broken, new UTF8Encoding(false));
                var corrupt = new QueueStore(folder, false);
                Check(!corrupt.CanRun && (corrupt.Problem ?? "").Contains("解密"), "undecryptable prompt disables dispatch", corrupt.Problem);
                corrupt.Dispose();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestDelayPersistenceAndLatestStart()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_delay_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var clock = new QueueClock { UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero) };
                QuotaData sample = Sample(clock.UtcNow, 0, 20);
                string folder = Path.Combine(dir, "q1");
                var store = new QueueStore(folder, false);
                var gateway = new QueueFakeGateway();
                var engine = new QueueEngine(store, clock, delegate { return gateway; }, false, true);
                gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "t@example.com" };
                engine.ProvideQuota(sample);
                TaskItem task = Draft(dir, "delay persisted prompt");
                task.DelayMinutes = 180;
                string error;
                Check(engine.SaveTask(task, out error) && engine.ConfirmEnable(task.TaskId, out error), "delay task save and enable", error);
                long due = engine.GetView(task.TaskId).Task.DueUtcTicks;
                Check(due == QueueTime.NowTicks(clock.UtcNow) + TimeSpan.FromMinutes(180).Ticks, "delay saves absolute due time from confirmation");
                engine.Shutdown();
                store.Dispose();

                clock.UtcNow = clock.UtcNow.AddMinutes(60);
                var reopened = new QueueStore(folder, false);
                var gateway2 = new QueueFakeGateway();
                gateway2.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(Sample(clock.UtcNow, 0, 20)), Label = "t@example.com" };
                var engine2 = new QueueEngine(reopened, clock, delegate { return gateway2; }, false, true);
                engine2.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                engine2.Evaluate();
                QueueTaskView waiting = engine2.GetView(task.TaskId);
                Check(waiting != null && waiting.Task.State == TaskStates.Waiting && waiting.Task.DueUtcTicks == due && gateway2.SendCalls == 0,
                    "delay countdown does not reset after restart", Describe(waiting, reopened));
                clock.UtcNow = new DateTimeOffset(due, TimeSpan.Zero).AddSeconds(2);
                engine2.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                engine2.Evaluate();
                QueueTaskView done = engine2.GetView(task.TaskId);
                Check(gateway2.SendCalls == 1 && done != null && done.Task.State == TaskStates.Succeeded, "persisted delay runs once at original due time", Describe(done, reopened));
                Check(reopened.LoadRuns().Count == 1, "persisted delay archives once");
                engine2.Shutdown();
                reopened.Dispose();

                clock.UtcNow = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
                var store3 = new QueueStore(Path.Combine(dir, "q3"), true);
                var gateway3 = new QueueFakeGateway();
                var engine3 = new QueueEngine(store3, clock, delegate { return gateway3; }, true, true);
                QuotaData sample3 = Sample(clock.UtcNow, 0, 20);
                gateway3.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample3), Label = "t@example.com" };
                engine3.ProvideQuota(sample3);
                TaskItem task3 = Draft(dir, "latest start prompt");
                task3.TriggerType = TriggerTypes.At;
                task3.DueUtcTicks = QueueTime.NowTicks(clock.UtcNow) + TimeSpan.FromMinutes(10).Ticks;
                task3.LatestStartUtcTicks = QueueTime.NowTicks(clock.UtcNow) + TimeSpan.FromMinutes(20).Ticks;
                Check(engine3.SaveTask(task3, out error) && engine3.ConfirmEnable(task3.TaskId, out error), "latest start task save and enable", error);
                clock.UtcNow = clock.UtcNow.AddMinutes(21);
                engine3.ProvideQuota(Sample(clock.UtcNow, 0, 20));
                engine3.Evaluate();
                QueueTaskView late = engine3.GetView(task3.TaskId);
                Check(gateway3.SendCalls == 0 && late != null && late.Task.State == TaskStates.NeedsAttention && (late.WaitingReason ?? "").Contains("最晚"),
                    "missed latest start requires attention without sending", late == null ? "" : late.WaitingReason);
                engine3.Evaluate();
                Check(gateway3.SendCalls == 0, "missed latest start is not auto-caught up");
                engine3.Shutdown();
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestReportRangeAndCleanup()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_range_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                DateTime today = DateTime.Today;
                var task = new TaskItem { TaskId = "T-001", Name = "报告任务", TriggerType = TriggerTypes.At };
                var runs = new List<RunInstance>
                {
                    Run("R-old", "T-001", today.AddDays(-40), 10),
                    Run("R-in", "T-001", today.AddDays(-2), 10),
                    Run("R-edge", "T-001", today, 0),
                    Run("R-after", "T-001", today.AddDays(1), 0),
                    Run("R-other", "T-999", today, 10)
                };
                string path = Path.Combine(dir, "range.html");
                RunReport.Result result = RunReport.Write(task, runs, today.AddDays(-2), today, path);
                string html = File.ReadAllText(path, Encoding.UTF8);
                string[] csv = File.ReadAllLines(result.CsvPath, Encoding.UTF8);
                Check(result.Runs == 2 && html.Contains("R-in") && html.Contains("R-edge"), "report filters inclusive local date range", "runs=" + result.Runs);
                Check(!html.Contains("R-old") && !html.Contains("R-after") && !html.Contains("R-other"), "report excludes out-of-range and other tasks");
                Check(csv.Length == 3 && csv[0].Contains("任务编号"), "filtered CSV matches selected range");
                Check(html.Contains(today.AddDays(-2).ToString("yyyy-MM-dd")) && html.Contains("按任务与日期筛选"), "report shows selected date range");
                RunReport.Result invalid = RunReport.Write(task, runs, today, today.AddDays(-1), Path.Combine(dir, "invalid.html"));
                Check(!String.IsNullOrEmpty(invalid.Error) && invalid.Runs == 0, "report rejects inverted date range", invalid.Error);

                string storeDir = Path.Combine(dir, "store");
                var store = new QueueStore(storeDir, false);
                try
                {
                    RunInstance old = Run("R-clean-old", "T-001", today.AddDays(-40), 9);
                    Check(store.ArchiveRun(old) && store.ArchiveRun(old), "archive old run with backup");
                    Check(store.LoadRuns().Count == 1, "old run archived");
                    int removed = store.CleanupRuns(DateTimeOffset.Now);
                    Check(removed == 1 && store.LoadRuns().Count == 0, "cleanup removes runs older than retention", "removed=" + removed);
                    Check(!Directory.Exists(store.RunsFolder) || Directory.GetFiles(store.RunsFolder).Length == 0, "cleanup also removes run backup files");

                    RunInstance recent = Run("R-recent", "T-001", today, 9);
                    RunInstance recent2 = Run("R-recent-2", "T-001", today, 10);
                    Check(store.ArchiveRun(recent) && store.ArchiveRun(recent2) && store.ArchiveRun(recent2), "archive recent runs with backup");
                    Check(store.LoadRuns().Count == 2, "recent runs archived");
                    Check(Directory.GetFiles(store.RunsFolder, "*.bak").Length > 0, "run backup exists before clear");
                    store.ClearRuns();
                    Check(store.LoadRuns().Count == 0 && Directory.GetFiles(store.RunsFolder).Length == 0, "clear runs removes json and backup files");
                    string recordMonth = new DateTime(Run("R-corrupt-probe", "T-001", today, 9).EndedUtcTicks, DateTimeKind.Utc).ToString("yyyy-MM");
                    File.WriteAllText(Path.Combine(store.RunsFolder, recordMonth + ".json"), "{damaged run record", new UTF8Encoding(false));
                    File.WriteAllText(Path.Combine(store.RunsFolder, recordMonth + ".json.tmp"), "partial temp", new UTF8Encoding(false));
                    Check(store.ArchiveRun(Run("R-after-corrupt", "T-001", today, 11)), "archive recovers from corrupt run month file");
                    Check(Directory.GetFiles(store.RunsFolder, "*.corrupt-*.bak").Length > 0, "corrupt run file preserved as backup");
                    store.ClearRuns();
                    Check(store.LoadRuns().Count == 0 && Directory.GetFiles(store.RunsFolder).Length == 0, "clear runs removes corrupt backup copies and temp artifacts");
                }
                finally { store.Dispose(); }
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestReport()
        {
            string dir = Path.Combine(Path.GetTempPath(), "cq_report_test_" + Guid.NewGuid().ToString("N"));
            try
            {
                var task = new TaskItem { TaskId = "T-001", Name = "=cmd|' /C calc'!A0", TriggerType = TriggerTypes.At, Prompt = "SECRET_PROMPT_MARKER" };
                var run = new RunInstance
                {
                    RunId = "R-900", TaskId = "T-001", State = RunStates.Succeeded, Attempt = 2, Continuations = 1,
                    StartedUtcTicks = new DateTime(2026, 12, 20, 1, 0, 0, DateTimeKind.Utc).Ticks,
                    EndedUtcTicks = new DateTime(2026, 12, 20, 1, 2, 0, DateTimeKind.Utc).Ticks,
                    Summary = "<script>alert(1)</script> =1+1", FinalMessage = "SECRET_FINAL_MARKER",
                    ArtifactsFound = new List<string> { "=HYPERLINK(\"http://x\")" }, ThreadId = "thread-1234567890"
                };
                string path = Path.Combine(dir, "report.html");
                RunReport.Result result = RunReport.Write(task, new List<RunInstance> { run }, 30, path);
                Check(String.IsNullOrEmpty(result.Error) && File.Exists(path) && File.Exists(result.CsvPath), "report files written", result.Error);
                string html = File.ReadAllText(path, Encoding.UTF8);
                Check(html.Contains("&lt;script&gt;"), "HTML escapes tags");
                Check(!html.Contains("<script>alert"), "HTML has no raw script");
                Check(!html.Contains("SECRET_PROMPT_MARKER") && !html.Contains("SECRET_FINAL_MARKER"), "report excludes prompt and full reply");
                string[] lines = File.ReadAllLines(result.CsvPath, Encoding.UTF8);
                Check(lines.Length == 2, "CSV has header and one row");
                Check(lines[1].Contains("'=cmd") && lines[1].Contains("'=HYPERLINK"), "CSV neutralises formula cells");
                Check(!lines[1].Contains(",=cmd") && !lines[1].Contains(",\"=cmd"), "CSV cells do not begin with raw formula");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        static void TestWindowsLoad()
        {
            var clock = new QueueClock { UtcNow = DateTimeOffset.UtcNow };
            var store = new QueueStore(Path.Combine(Path.GetTempPath(), "cq_ui_demo"), true);
            var gateway = new QueueFakeGateway();
            var engine = new QueueEngine(store, clock, delegate { return gateway; }, true, true);
            QuotaData sample = Sample(clock.UtcNow, 20, 30);
            gateway.Account = new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(sample), Label = "tester" };
            engine.ProvideQuota(sample);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            try
            {
                var center = new TaskCenterWindow(engine, true, delegate { return true; }, null, store.Folder);
                Check(center != null, "TaskCenter XAML loads");
                Check(typeof(QueueRow).GetProperty("Name") != null && typeof(QueueRow).GetProperty("State") != null &&
                      typeof(QueueRow).GetProperty("Reason") != null && typeof(QueueRow).GetProperty("Meta") != null,
                      "QueueRow exposes bindable properties");
                string cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (String.IsNullOrEmpty(cwd) || !Directory.Exists(cwd)) cwd = Path.GetTempPath();
                TaskItem waitTask = Draft(cwd, "中心详情测试");
                string error;
                engine.SaveTask(waitTask, out error);
                engine.ConfirmEnable(waitTask.TaskId, out error);
                center.Show();
                center.SelectTask(waitTask.TaskId);
                center.RefreshAll();
                center.Close();
                var editor = new TaskEditorWindow(engine, null, true, delegate { return true; });
                Check(editor != null, "TaskEditor XAML loads");
                editor.Show();
                editor.Close();
                var seed = new TaskItem { Prompt = "来自灵感的正文", Name = "来自灵感的正文", Cwd = cwd, ThreadMode = "new", Acceptance = "review", ReadOnly = true };
                var seeded = new TaskEditorWindow(engine, seed, true, delegate { return true; }, true);
                Check(seeded != null, "TaskEditor seeded from idea loads");
                seeded.Show();
                seeded.Close();
                DateTime rangeStart, rangeEnd;
                string rangeError;
                Check(ReportRangeWindow.ValidateRange(DateTime.Today.AddDays(-6), DateTime.Today, out rangeStart, out rangeEnd, out rangeError),
                    "report range validation accepts inclusive dates", rangeError);
                Check(!ReportRangeWindow.ValidateRange(DateTime.Today, DateTime.Today.AddDays(-1), out rangeStart, out rangeEnd, out rangeError),
                    "report range validation rejects inverted dates", rangeError);
                Check(TaskText.NextStepText(null, new RunInstance { State = RunStates.NeedsAttention, AttentionKind = "approval" }).Contains("审批"), "next step explains approval handling");
                Check(TaskText.NextStepText(new TaskItem { State = TaskStates.NeedsAttention, ReviewPending = true }, null).Contains("复核"), "next step explains review handling");
                Check(TaskText.NextStepText(null, new RunInstance { State = RunStates.WaitingRecovery }).Contains("续做"), "next step explains quota continuation");
                var arrayPayload = new Dictionary<string, object> { { "data", new object[] { "turn-1", "turn-2" } } };
                List<object> arrayList = ThreadRpc.GetList(arrayPayload, "data");
                Check(arrayList != null && arrayList.Count == 2 && (string)arrayList[0] == "turn-1", "json object array is accepted by response list reader");
                Check(ThreadRpc.GetList(new Dictionary<string, object> { { "data", new List<object> { 1 } } }, "data").Count == 1, "response list reader still accepts List<object>");
                Check(ThreadRpc.GetList(new Dictionary<string, object> { { "data", "text" } }, "data") == null, "response list reader rejects string values");
                var rangeWindow = new ReportRangeWindow(DateTime.Today.AddDays(-6), DateTime.Today, false);
                Check(rangeWindow != null, "ReportRangeWindow loads");
                rangeWindow.Show();
                rangeWindow.Close();
            }
            finally
            {
                engine.Shutdown();
                app.Shutdown();
            }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                if (args != null && args.Contains("--real-probe"))
                {
                    var gateway = new CodexQueueGateway("", null);
                    RuntimeProbeInfo info = gateway.Probe();
                    Console.WriteLine("REAL PROBE available=" + info.Available + " path=" + info.Path + " detail=" + info.Detail + " reason=" + info.Reason);
                }
                TestQuotaDelayAndArchive();
                TestRetryNotSent();
                TestUnknownReceipt();
                TestApprovalOutcome();
                TestAutoContinuation();
                TestManualQuotaContinuation();
                TestManualContinueRepeatedStop();
                TestContinuationLimit();
                TestRecoveryTriggerConfirmation();
                TestTargetGuards();
                TestReviewAndPause();
                TestDependencies();
                TestCorruptStoreStopsDispatch();
                TestStoreEncryptionLockAndCorruption();
                TestDelayPersistenceAndLatestStart();
                TestRestartReconciliation();
                TestSingleWindowAndDaylight();
                TestReportRangeAndCleanup();
                TestReport();
                TestWindowsLoad();
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("FAIL unhandled :: " + ex);
            }
            Console.WriteLine(failures == 0 ? "QUEUE TESTS OK" : "QUEUE TESTS FAILED: " + failures);
            return failures == 0 ? 0 : 1;
        }
    }
}
