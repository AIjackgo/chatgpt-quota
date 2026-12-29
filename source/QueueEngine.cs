using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forms = System.Windows.Forms;

namespace ChatGPTQuota
{
    public sealed class QueueTaskView
    {
        public TaskItem Task;
        public RunInstance ActiveRun;
        public string DisplayState = "";
        public string WaitingReason = "";
        public bool HasNext;
        public DateTimeOffset Next;
        public bool CanStartNow;
        public bool IsActive;
        public int Index;
    }

    public sealed class QueueSummaryInfo
    {
        public bool Paused;
        public bool UserPaused;
        public bool SystemPause;
        public string PauseReason = "";
        public string Problem = "";
        public int TotalTasks;
        public int Running;
        public int Waiting;
        public int Attention;
        public int Drafts;
        public string ActiveTaskId = "";
        public string ActiveTaskName = "";
        public string ActiveState = "";
        public string ActiveAttentionKind = "";
        public string ActiveWaitingReason = "";
        public bool CanStop;
        public bool HasNext;
        public DateTimeOffset Next;
        public string RuntimeBlock = "";
        public string QueueMessage = "";
        public string RecordsProblem = "";
    }

    sealed class QuotaTargetView
    {
        public bool HasSample;
        public string AccountLabel = "";
        public string WorkspaceLabel = "";
        public string PlanLabel = "";
        public string ScopeKey = "";
        public long FetchedUtcTicks = 0;
        public List<WindowLimit> Windows = new List<WindowLimit>();
    }

    sealed class QueueEngine : IDisposable
    {
        sealed class Plan
        {
            public string RunId = "";
            public string Mode = "dispatch";
            public Plan(string runId, string mode) { RunId = runId; Mode = mode; }
        }
        sealed class Notice
        {
            public string Title = "";
            public string Text = "";
        }
        sealed class TaskEval
        {
            public string TaskId = "";
            public bool Ready = false;
            public bool NeedsAttention = false;
            public string Reason = "";
            public bool HasNext = false;
            public DateTimeOffset Next;
            public string ScheduleKey = "";
            public bool ConfigProblem = false;
        }
        sealed class GateResult
        {
            public bool Ready = false;
            public bool ConfigProblem = false;
            public string Reason = "";
            public bool HasNext = false;
            public DateTimeOffset Next;
            public bool WantRefresh = false;
        }
        sealed class Streak
        {
            public long FetchedTicks = 0;
            public int Count = 0;
            public bool Notified = false;
        }

        readonly QueueStore store;
        readonly IQueueClock clock;
        readonly Func<IQueueGateway> gatewayFactory;
        readonly bool demo;
        readonly bool syncWorker;
        readonly object sync = new object();
        readonly Dictionary<string, Streak> streaks = new Dictionary<string, Streak>();
        readonly List<Notice> notices = new List<Notice>();

        QuotaData sample;
        List<QueueTaskView> views = new List<QueueTaskView>();
        DateTimeOffset nextCheck = DateTimeOffset.MinValue;
        bool hasNextCheck;
        bool reconciled;
        bool workerBusy;
        string workerRunId = null;
        bool disposed;
        bool needsResume;
        IQueueSession activeSession;
        IQueueGateway metadataGateway;
        DateTimeOffset lastRefreshAsk = DateTimeOffset.MinValue;
        long lastEventSaveTicks = 0;
        RuntimeProbeInfo runtimeInfo;
        string runtimeBlockReason = "";
        DateTimeOffset runtimeBlockUntil = DateTimeOffset.MinValue;
        string queueMessage = "";

        public QueueStore Store { get { return store; } }
        public bool Demo { get { return demo; } }
        public bool CanRun { get { return store.CanRun; } }
        public string DataProblem { get { return store.Problem; } }

        public event Action Changed;
        public event Action<string, string> Notify;
        public event Action RequestQuotaRefresh;

        public QueueEngine(QueueStore store, IQueueClock clock, Func<IQueueGateway> gatewayFactory, bool demo, bool synchronousWorker = false)
        {
            this.store = store;
            this.clock = clock ?? new SystemQueueClock();
            this.gatewayFactory = gatewayFactory;
            this.demo = demo;
            this.syncWorker = synchronousWorker;
            queueMessage = store.Problem ?? "";
        }

        DateTimeOffset Now { get { return clock.UtcNow; } }
        QueueData Data { get { return store.Data; } }

        public void ProvideQuota(QuotaData sample)
        {
            lock (sync) { this.sample = sample; }
        }

        public QuotaData CurrentQuotaSample
        {
            get { lock (sync) { return sample; } }
        }

        public QuotaTargetView GetTargetView()
        {
            lock (sync) { return BuildTargetViewLocked(sample); }
        }

        QuotaTargetView BuildTargetViewLocked(QuotaData data)
        {
            var view = new QuotaTargetView();
            if (data == null) return view;
            view.HasSample = true;
            view.FetchedUtcTicks = QueueTime.Ticks(data.Fetched);
            view.ScopeKey = UsageHistory.ScopeKey(data) ?? "";
            Identity who = data.Account;
            view.AccountLabel = who == null ? "ChatGPT 账号" : who.Display;
            view.WorkspaceLabel = MaskWorkspace(who);
            view.PlanLabel = (who == null || String.IsNullOrWhiteSpace(who.Plan) ? "套餐未知" : who.Plan) +
                (data.Primary == null ? "" : " · " + data.Primary.Display);
            if (data.Primary != null && data.Primary.Windows != null)
                foreach (var w in data.Primary.Windows)
                    view.Windows.Add(new WindowLimit { Minutes = w.Minutes, Used = w.Used, Reset = w.Reset });
            return view;
        }

        static string MaskWorkspace(Identity who)
        {
            if (who == null) return "工作区未知";
            string name = who.WorkspaceName ?? "";
            if (name.Length > 0) return name.Length <= 2 ? name.Substring(0, 1) + "***" : name.Substring(0, 1) + "***";
            string id = who.Workspace ?? "";
            if (id.Length >= 4) return "工作区 …" + id.Substring(id.Length - 4);
            return String.IsNullOrEmpty(id) ? "默认工作区" : "工作区未知";
        }

        // ------------------------------------------------------------------ public state accessors

        public List<QueueTaskView> GetViews()
        {
            lock (sync) { return views.Select(v => CloneView(v)).ToList(); }
        }

        public QueueTaskView GetView(string taskId)
        {
            lock (sync)
            {
                var found = views.FirstOrDefault(v => v.Task != null && v.Task.TaskId == taskId);
                return found == null ? null : CloneView(found);
            }
        }

        static QueueTaskView CloneView(QueueTaskView v)
        {
            return new QueueTaskView
            {
                Task = v.Task == null ? null : v.Task.Clone(),
                ActiveRun = v.ActiveRun == null ? null : v.ActiveRun.Clone(),
                DisplayState = v.DisplayState, WaitingReason = v.WaitingReason, HasNext = v.HasNext,
                Next = v.Next, CanStartNow = v.CanStartNow, IsActive = v.IsActive, Index = v.Index
            };
        }

        public QueueSummaryInfo GetSummary()
        {
            lock (sync)
            {
                var s = new QueueSummaryInfo();
                var data = Data;
                s.Paused = data.Paused || data.SystemPause;
                s.UserPaused = data.Paused;
                s.SystemPause = data.SystemPause;
                s.PauseReason = data.PauseReason ?? "";
                s.Problem = store.CanRun ? "" : (store.Problem ?? "");
                s.QueueMessage = queueMessage ?? "";
                s.RecordsProblem = store.RunsProblem ?? "";
                s.TotalTasks = data.Tasks == null ? 0 : data.Tasks.Count;
                s.HasNext = hasNextCheck;
                s.Next = nextCheck;
                s.RuntimeBlock = runtimeBlockReason ?? "";
                foreach (QueueTaskView v in views)
                {
                    if (v.Task == null) continue;
                    bool activeForTask = data.ActiveRun != null && data.ActiveRun.TaskId == v.Task.TaskId;
                    if (v.Task.State == TaskStates.Draft) s.Drafts++;
                    if (v.DisplayState == QueueModel.StateLabel(RunStates.NeedsAttention)) s.Attention++;
                    if (v.Task.Enabled && v.Task.State == TaskStates.Waiting && !activeForTask &&
                        (v.DisplayState == "等待" || v.DisplayState == "等待重试" || v.DisplayState == "等待额度恢复")) s.Waiting++;
                }
                if (data.ActiveRun != null)
                {
                    s.Running = 1;
                    s.ActiveTaskId = data.ActiveRun.TaskId;
                    s.ActiveTaskName = data.ActiveRun.TaskName;
                    s.ActiveState = data.ActiveRun.State;
                    s.ActiveAttentionKind = data.ActiveRun.AttentionKind ?? "";
                    s.ActiveWaitingReason = data.ActiveRun.WaitingReason ?? "";
                    s.CanStop = data.ActiveRun.State == RunStates.Running || data.ActiveRun.State == RunStates.WaitingRecovery ||
                        data.ActiveRun.State == RunStates.WaitingRetry;
                }
                return s;
            }
        }

        public bool ShouldPoll()
        {
            lock (sync)
            {
                if (disposed) return false;
                var data = Data;
                if (data.ActiveRun != null || workerBusy) return true;
                if (data.Tasks != null && data.Tasks.Any(t => t != null && t.Enabled && t.State == TaskStates.Waiting))
                    return !(data.Paused || data.SystemPause);
                return false;
            }
        }

        public TaskItem GetTaskForEdit(string taskId)
        {
            lock (sync)
            {
                var task = FindTaskLocked(taskId);
                return task == null ? null : task.Clone();
            }
        }

        // ------------------------------------------------------------------ notifications / events

        void QueueNotice(string title, string text)
        {
            notices.Add(new Notice { Title = title, Text = text });
        }

        void FlushOutside()
        {
            List<Notice> pending;
            lock (sync)
            {
                pending = notices.ToList();
                notices.Clear();
            }
            Action<string, string> n = Notify;
            if (n != null) foreach (var item in pending) { try { n(item.Title, item.Text); } catch { } }
            Action c = Changed;
            if (c != null) { try { c(); } catch { } }
        }

        bool PersistLocked()
        {
            if (store.Save()) return true;
            MarkWriteFailureLocked("无法写入队列文件，已暂停全部自动执行。请检查磁盘空间与文件权限。");
            return false;
        }

        void MarkWriteFailureLocked(string message)
        {
            queueMessage = message;
            Data.Paused = true;
            Data.SystemPause = true;
            Data.PauseReason = message;
        }

        void ClearSystemPauseLocked()
        {
            Data.SystemPause = false;
            Data.PauseReason = "";
        }

        int StreakFor(string key, long fetchedTicks)
        {
            Streak entry;
            if (!streaks.TryGetValue(key, out entry))
            {
                entry = new Streak { FetchedTicks = fetchedTicks, Count = 1 };
                streaks[key] = entry;
            }
            else if (fetchedTicks > entry.FetchedTicks)
            {
                entry.FetchedTicks = fetchedTicks;
                entry.Count++;
            }
            if (streaks.Count > 40)
            {
                foreach (var stale in streaks.Keys.Take(10).ToList()) streaks.Remove(stale);
            }
            return entry.Count;
        }

        // ------------------------------------------------------------------ evaluate

        public void Evaluate()
        {
            Plan plan = null;
            bool wantRefresh = false;
            lock (sync)
            {
                if (disposed) return;
                DateTimeOffset now = Now;
                if (!store.CanRun)
                {
                    queueMessage = store.Problem ?? "队列文件异常，已停止自动执行。";
                    hasNextCheck = false;
                    nextCheck = now.AddSeconds(30);
                    RebuildBlockedViewsLocked("队列文件异常，已停止自动执行");
                    plan = null;
                }
                else
                {
                    if (!reconciled) ReconcileLocked(now);
                    plan = EvaluateLocked(now, ref wantRefresh);
                }
            }
            FlushOutside();
            if (wantRefresh) AskRefresh();
            if (plan != null) StartWorker(plan);
        }

        void AskRefresh()
        {
            bool ask = false;
            lock (sync)
            {
                DateTimeOffset now = Now;
                if (now - lastRefreshAsk >= TimeSpan.FromSeconds(4))
                {
                    lastRefreshAsk = now;
                    ask = true;
                }
            }
            if (!ask) return;
            Action h = RequestQuotaRefresh;
            if (h != null) { try { h(); } catch { } }
        }

        void RebuildBlockedViewsLocked(string reason)
        {
            var list = new List<QueueTaskView>();
            int index = 1;
            var data = Data;
            foreach (TaskItem task in (data.Tasks ?? new List<TaskItem>()).OrderBy(t => t.Order).ThenBy(t => t.TaskId))
            {
                if (task == null) continue;
                var view = new QueueTaskView { Task = task.Clone(), Index = index++, DisplayState = QueueModel.StateLabel(task.State),
                    WaitingReason = task.State == TaskStates.Draft ? "" : reason, IsActive = data.ActiveRun != null && data.ActiveRun.TaskId == task.TaskId };
                if (data.ActiveRun != null && data.ActiveRun.TaskId == task.TaskId)
                {
                    view.ActiveRun = data.ActiveRun.Clone();
                    view.DisplayState = QueueModel.StateLabel(data.ActiveRun.State);
                    view.WaitingReason = data.ActiveRun.WaitingReason ?? "";
                }
                list.Add(view);
            }
            views = list;
        }

        void ReconcileLocked(DateTimeOffset now)
        {
            reconciled = true;
            long nowTicks = QueueTime.NowTicks(now);
            bool dirty = false;
            var data = Data;
            if (data.Paused || data.SystemPause) { /* preserved */ }
            if (data.ActiveRun != null)
            {
                RunInstance run = data.ActiveRun;
                TaskItem task = FindTaskLocked(run.TaskId);
                if (task == null)
                {
                    run.State = RunStates.NeedsAttention; run.AttentionKind = "orphan";
                    run.WaitingReason = "找不到运行记录对应的任务，待人工处理。"; run.UpdatedUtcTicks = nowTicks;
                    data.SystemPause = true; data.PauseReason = "运行记录对应的任务不存在，已暂停队列。"; dirty = true;
                }
                else if (run.State == RunStates.Submitting)
                {
                    if (run.RequestSentTicks == 0)
                    {
                        if (run.Continuations > 0 && run.RecoveryResetTicks > 0)
                        {
                            run.State = RunStates.WaitingRecovery;
                            run.WaitingReason = "上次续做尚未发出，已恢复等待额度条件。";
                            run.UpdatedUtcTicks = nowTicks;
                            dirty = true;
                        }
                        else
                        {
                            data.ActiveRun = null;
                            task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                            task.State = TaskStates.Waiting; task.WaitingReason = "上次提交尚未发出，已恢复等待。";
                            task.UpdatedUtcTicks = nowTicks;
                            dirty = true;
                        }
                    }
                    else if (String.IsNullOrEmpty(run.TurnId))
                    {
                        run.State = RunStates.NeedsAttention; run.AttentionKind = "unknownSubmit";
                        run.WaitingReason = "待对账：上次提交回执不明，未自动重发。请核对后选择“确认未发送并重新排队”或取消本轮。";
                        run.UpdatedUtcTicks = nowTicks;
                        data.SystemPause = true;
                        data.PauseReason = "检测到未决提交，已暂停队列，请先对账。";
                        dirty = true;
                    }
                }
                else if (run.State == RunStates.Running)
                {
                    if (!task.Enabled || String.IsNullOrEmpty(run.ThreadId) || String.IsNullOrEmpty(run.TurnId))
                    {
                        run.State = RunStates.NeedsAttention; run.AttentionKind = "unknown";
                        run.WaitingReason = "待对账：运行记录缺少线程、轮次标识或任务未启用，未自动重发。";
                        run.UpdatedUtcTicks = nowTicks;
                        data.SystemPause = true;
                        if (String.IsNullOrEmpty(data.PauseReason)) data.PauseReason = "运行记录状态不明，已暂停队列。";
                        dirty = true;
                    }
                    else needsResume = true;
                }
                else if (run.State == RunStates.NeedsAttention)
                {
                    bool soft = run.AttentionKind == "quotaManual" || run.AttentionKind == "quotaMax";
                    if (!soft && !data.SystemPause)
                    {
                        data.SystemPause = true;
                        if (String.IsNullOrEmpty(data.PauseReason)) data.PauseReason = "有任务等待人工处理，队列已暂停。";
                        dirty = true;
                    }
                }
            }
            if (data.ActiveRun == null)
            {
                foreach (TaskItem t in data.Tasks)
                {
                    if (t == null) continue;
                    if (!String.IsNullOrEmpty(t.CurrentRunId))
                    {
                        t.CurrentRunId = ""; t.CurrentScheduleKey = "";
                        if (t.State == TaskStates.Waiting) t.WaitingReason = "";
                        dirty = true;
                    }
                }
            }
            if (dirty)
            {
                data.Revision++;
                PersistLocked();
            }
        }

        Plan EvaluateLocked(DateTimeOffset now, ref bool wantRefresh)
        {
            var data = Data;
            long nowTicks = QueueTime.NowTicks(now);
            bool dirty = false;
            string sampleScope = sample == null ? null : UsageHistory.ScopeKey(sample);
            Plan plan = null;
            hasNextCheck = false;
            nextCheck = now.AddMinutes(5);

            if (sample != null && sampleScope != null)
            {
                bool mismatch = data.Tasks.Any(t => t != null && t.Enabled && t.State == TaskStates.Waiting &&
                    !String.IsNullOrEmpty(t.ScopeKey) && t.ScopeKey != sampleScope);
                if (mismatch && !data.SystemPause)
                {
                    data.SystemPause = true;
                    data.PauseReason = "检测到账号或工作区变化，队列已暂停；请重新确认任务目标。";
                    dirty = true;
                }
            }

            RunInstance active = data.ActiveRun;
            TaskItem activeTask = active == null ? null : FindTaskLocked(active.TaskId);
            string activeReason = "";
            bool activeHasNext = false;
            DateTimeOffset activeNext = now.AddMinutes(5);
            if (active != null && !workerBusy && !disposed)
            {
                plan = HandleActiveLocked(now, nowTicks, sampleScope, active, activeTask, ref dirty, ref wantRefresh,
                    out activeReason, out activeHasNext, out activeNext);
            }
            else if (active != null)
            {
                activeReason = String.IsNullOrEmpty(active.WaitingReason) ? QueueModel.StateLabel(active.State) : active.WaitingReason;
            }

            var sorted = data.Tasks.Where(t => t != null).OrderBy(t => t.Order).ThenBy(t => t.TaskId).ToList();
            var evals = new Dictionary<string, TaskEval>();
            foreach (TaskItem task in sorted)
            {
                if (!task.Enabled || task.State != TaskStates.Waiting) continue;
                bool evalDirty = false;
                TaskEval ev = EvaluateTaskConditionLocked(task, now, nowTicks, sample, sampleScope, sorted, ref wantRefresh, ref evalDirty);
                evals[task.TaskId] = ev;
                if (evalDirty) dirty = true;
                if (ev.NeedsAttention)
                {
                    task.State = TaskStates.NeedsAttention;
                    task.WaitingReason = ev.Reason;
                    task.ReviewPending = false;
                    task.UpdatedUtcTicks = nowTicks;
                    dirty = true;
                }
                if (ev.ConfigProblem && !data.SystemPause)
                {
                    data.SystemPause = true;
                    data.PauseReason = ev.Reason + " 已停止派发，请核对额度数据。";
                    dirty = true;
                }
            }
            bool pausedNow = data.Paused || data.SystemPause;
            if (active == null && plan == null && !pausedNow && !workerBusy && !disposed)
            {
                foreach (TaskItem task in sorted)
                {
                    TaskEval ev;
                    if (!evals.TryGetValue(task.TaskId, out ev)) continue;
                    if (!ev.Ready || ev.NeedsAttention || task.State != TaskStates.Waiting || !task.Enabled) continue;
                    plan = StartDispatchPlanLocked(task, now, nowTicks, sample, ev.ScheduleKey, ref dirty);
                    if (plan != null) break;
                }
            }

            var newViews = new List<QueueTaskView>();
            int index = 1;
            foreach (TaskItem task in sorted)
            {
                if (task == null) continue;
                if (data.ActiveRun != null && data.ActiveRun.TaskId == task.TaskId)
                {
                    RunInstance run = data.ActiveRun;
                    string reason = active != null && active.RunId == run.RunId && !String.IsNullOrEmpty(activeReason)
                        ? activeReason : (String.IsNullOrEmpty(run.WaitingReason) ? QueueModel.StateLabel(run.State) : run.WaitingReason);
                    if (run.State == RunStates.Submitting && String.IsNullOrEmpty(run.WaitingReason)) reason = "提交中";
                    if (run.State == RunStates.Running && String.IsNullOrEmpty(run.WaitingReason)) reason = "运行中";
                    newViews.Add(new QueueTaskView
                    {
                        Task = task.Clone(), ActiveRun = run.Clone(), Index = index++,
                        DisplayState = QueueModel.StateLabel(run.State), WaitingReason = reason,
                        IsActive = true, CanStartNow = false,
                        HasNext = active != null && active.RunId == run.RunId && activeHasNext, Next = activeNext
                    });
                    if (active != null && activeHasNext && active.RunId == run.RunId) NoteNext(activeNext, ref hasNextCheck, ref nextCheck);
                    continue;
                }
                TaskEval ev;
                if (task.Enabled && task.State == TaskStates.Waiting && evals.TryGetValue(task.TaskId, out ev) && !ev.NeedsAttention)
                {
                    string reason = ev.Reason;
                    bool paused = data.Paused || data.SystemPause;
                    bool ready = ev.Ready;
                    if (task.State == TaskStates.Waiting && ready)
                    {
                        if (paused)
                        {
                            reason = "队列已暂停" + (String.IsNullOrEmpty(data.PauseReason) ? "" : "：" + data.PauseReason);
                            if (String.IsNullOrEmpty(reason)) reason = "队列已暂停";
                        }
                        else if (data.ActiveRun != null)
                        {
                            reason = "等待前一项任务结束（" + QueueModel.StateLabel(data.ActiveRun.State) + "）";
                        }
                        else if (workerBusy) reason = "等待调度器空闲";
                    }
                    else if (paused)
                        reason = reason + "（队列已暂停）";
                    var v = new QueueTaskView
                    {
                        Task = task.Clone(), Index = index++, DisplayState = "等待", WaitingReason = reason,
                        HasNext = ev.HasNext, Next = ev.Next,
                        CanStartNow = ready && !paused && data.ActiveRun == null && !workerBusy && !disposed
                    };
                    if (data.ActiveRun == null && ev.HasNext && !paused) NoteNext(ev.Next, ref hasNextCheck, ref nextCheck);
                    newViews.Add(v);
                    continue;
                }
                newViews.Add(new QueueTaskView
                {
                    Task = task.Clone(), Index = index++, DisplayState = QueueModel.StateLabel(task.State),
                    WaitingReason = task.State == TaskStates.Draft ? "" : (task.WaitingReason ?? ""),
                    CanStartNow = false
                });
            }
            views = newViews;

            if (dirty)
            {
                data.Revision++;
                if (!PersistLocked())
                {
                    if (plan != null)
                    {
                        string droppedRunId = plan.RunId;
                        plan = null;
                        if (workerRunId == droppedRunId) { workerBusy = false; workerRunId = null; }
                    }
                }
            }
            return plan;
        }

        void NoteNext(DateTimeOffset candidate, ref bool has, ref DateTimeOffset current)
        {
            if (candidate == DateTimeOffset.MinValue) return;
            if (!has || candidate < current) { current = candidate; has = true; }
        }

        Plan StartDispatchPlanLocked(TaskItem task, DateTimeOffset now, long nowTicks, QuotaData currentSample, string scheduleKey, ref bool dirty)
        {
            var data = Data;
            int number = data.NextRunNumber <= 0 ? 1 : data.NextRunNumber;
            string runId = "R-" + now.ToLocalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-" + number.ToString("D4", CultureInfo.InvariantCulture);
            data.NextRunNumber = number + 1;
            if (String.IsNullOrEmpty(scheduleKey)) scheduleKey = ComputeScheduleKeyLocked(task, now);
            var run = new RunInstance
            {
                RunId = runId, TaskId = task.TaskId, TaskName = task.Name, State = RunStates.Submitting,
                ScheduleKey = scheduleKey, Attempt = 0, Continuations = 0,
                ThreadMode = task.ThreadMode, Cwd = task.Cwd, ScopeKey = task.ScopeKey, AccountLabel = task.AccountLabel,
                StartedUtcTicks = nowTicks, UpdatedUtcTicks = nowTicks, SubmitIntentTicks = nowTicks, RequestSentTicks = 0,
                ThreadId = task.ThreadMode == "existing" ? (task.ThreadId ?? "") : "", TurnId = "",
                QuotaBefore = SnapshotWindows(currentSample, now), QuotaBeforeFetchedTicks = currentSample == null ? 0 : QueueTime.Ticks(currentSample.Fetched),
                ReadOnly = task.ReadOnly, WriteDirs = task.WriteDirs ?? "", Acceptance = task.Acceptance,
                Artifacts = new List<string>(task.Artifacts ?? new List<string>()),
                WaitingReason = "提交中"
            };
            data.ActiveRun = run;
            task.CurrentRunId = runId;
            task.CurrentScheduleKey = scheduleKey;
            if (scheduleKey.StartsWith("daily:", StringComparison.Ordinal)) task.LastScheduleKey = scheduleKey;
            task.WaitingReason = "";
            task.UpdatedUtcTicks = nowTicks;
            data.Revision++;
            if (!PersistLocked())
            {
                data.ActiveRun = null;
                task.CurrentRunId = ""; task.CurrentScheduleKey = ""; task.WaitingReason = "写入队列失败，未发送。";
                return null;
            }
            workerBusy = true; workerRunId = runId;
            return new Plan(runId, "dispatch");
        }

        string ComputeScheduleKeyLocked(TaskItem task, DateTimeOffset now)
        {
            switch (task.TriggerType)
            {
                case TriggerTypes.Daily:
                    if (!String.IsNullOrEmpty(task.CurrentScheduleKey)) return task.CurrentScheduleKey;
                    TimeZoneInfo tz = ResolveZone(task.TimeZoneId);
                    DateTime localDate = TimeZoneInfo.ConvertTime(now, tz).Date;
                    return "daily:" + localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                case TriggerTypes.Recovery: return "recovery:" + task.RecoveryResetUtcTicks;
                case TriggerTypes.At: return "at:" + task.DueUtcTicks;
                case TriggerTypes.Delay: return "delay:" + task.DueUtcTicks;
                case TriggerTypes.After: return "after:" + (task.DependsOn ?? "");
                default: return task.TriggerType + ":" + QueueTime.Ticks(now);
            }
        }

        // ------------------------------------------------------------------ active run handling

        Plan HandleActiveLocked(DateTimeOffset now, long nowTicks, string sampleScope, RunInstance active, TaskItem task,
            ref bool dirty, ref bool wantRefresh, out string reason, out bool hasNext, out DateTimeOffset next)
        {
            var data = Data;
            reason = String.IsNullOrEmpty(active.WaitingReason) ? QueueModel.StateLabel(active.State) : active.WaitingReason;
            hasNext = false;
            next = now.AddMinutes(5);
            bool paused = data.Paused || data.SystemPause;
            switch (active.State)
            {
                case RunStates.Submitting:
                    if (String.IsNullOrEmpty(reason)) reason = "提交中";
                    return null;
                case RunStates.Running:
                    if (String.IsNullOrEmpty(reason)) reason = "运行中";
                    if (needsResume && !String.IsNullOrEmpty(active.ThreadId) && !String.IsNullOrEmpty(active.TurnId))
                    {
                        needsResume = false;
                        workerBusy = true; workerRunId = active.RunId;
                        reason = "恢复监听上次轮次";
                        return new Plan(active.RunId, "resume");
                    }
                    return null;
                case RunStates.WaitingRetry:
                    if (paused) { reason = "等待重试（队列已暂停）"; hasNext = true; next = now.AddSeconds(30); return null; }
                    if (nowTicks < active.NextRetryTicks)
                    {
                        reason = "连接失败（未发送），" + QueueTime.LocalLabel(active.NextRetryTicks, "HH:mm") + " 开始第 " + active.Attempt + " 次重试";
                        hasNext = true; next = QueueTime.FromTicks(active.NextRetryTicks);
                        return null;
                    }
                    string runtimeReason;
                    if (!RuntimeAllowsLocked(out runtimeReason))
                    {
                        reason = "运行时不可用：" + runtimeReason; hasNext = true; next = now.AddSeconds(30); return null;
                    }
                    if (!SampleFreshLocked(now))
                    {
                        reason = "等待最新额度样本后进行重试"; wantRefresh = true; hasNext = true; next = now.AddSeconds(5); return null;
                    }
                    active.State = RunStates.Submitting; active.RequestSentTicks = 0; active.TurnId = "";
                    active.SubmitIntentTicks = nowTicks; active.StopRequested = false; active.ErrorCode = "";
                    active.WaitingReason = "正在重试（第 " + active.Attempt + " 次）"; active.UpdatedUtcTicks = nowTicks;
                    data.Revision++;
                    if (!PersistLocked()) { reason = queueMessage; active.State = RunStates.WaitingRetry; return null; }
                    reason = active.WaitingReason;
                    workerBusy = true; workerRunId = active.RunId;
                    return new Plan(active.RunId, "dispatch");
                case RunStates.WaitingRecovery:
                    if (paused) { reason = "等待额度恢复（队列已暂停）"; hasNext = true; next = now.AddSeconds(30); return null; }
                    string evReason; DateTimeOffset evNext; bool evHasNext, evRefresh, evMissing;
                    bool ev = CheckRecoveryEvidenceLocked(active.RecoveryWindowMinutes, active.RecoveryResetTicks,
                        active.RecoveryBaselineRemaining, now, sample, out evReason, out evNext, out evHasNext, out evRefresh, out evMissing);
                    if (evRefresh) wantRefresh = true;
                    if (!ev)
                    {
                        reason = evReason; hasNext = evHasNext; next = evNext;
                        return null;
                    }
                    if (task == null)
                    {
                        reason = "找不到任务记录，等待人工处理。"; return null;
                    }
                    GateResult gate = CheckQuotaGateLocked(task, now, sample, sampleScope);
                    if (gate.WantRefresh) wantRefresh = true;
                    if (!gate.Ready)
                    {
                        reason = gate.Reason; hasNext = gate.HasNext; next = gate.Next;
                        if (gate.ConfigProblem) { if (!data.SystemPause) { data.SystemPause = true; data.PauseReason = gate.Reason + " 已停止派发。"; dirty = true; } }
                        return null;
                    }
                    if (!RuntimeAllowsLocked(out runtimeReason))
                    {
                        reason = "运行时不可用：" + runtimeReason; hasNext = true; next = now.AddSeconds(30); return null;
                    }
                    active.State = RunStates.Submitting; active.RequestSentTicks = 0; active.SubmitIntentTicks = nowTicks;
                    active.StopRequested = false; active.ErrorCode = "";
                    active.WaitingReason = "正在续做（已续做 " + active.Continuations + "/" + Math.Max(0, task.MaxContinuations) + " 次）";
                    active.UpdatedUtcTicks = nowTicks;
                    data.Revision++;
                    if (!PersistLocked()) { reason = queueMessage; active.State = RunStates.WaitingRecovery; return null; }
                    reason = active.WaitingReason;
                    workerBusy = true; workerRunId = active.RunId;
                    return new Plan(active.RunId, "continuation");
                case RunStates.NeedsAttention:
                    if (String.IsNullOrEmpty(reason)) reason = "待人工处理";
                    return null;
                default:
                    reason = QueueModel.StateLabel(active.State);
                    return null;
            }
        }

        // ------------------------------------------------------------------ task condition evaluation

        TaskEval EvaluateTaskConditionLocked(TaskItem task, DateTimeOffset now, long nowTicks, QuotaData currentSample, string sampleScope,
            List<TaskItem> sorted, ref bool wantRefresh, ref bool dirty)
        {
            var ev = new TaskEval { TaskId = task.TaskId, ScheduleKey = task.CurrentScheduleKey };
            string reason; bool hasNext, needsAttention, triggerReady; DateTimeOffset next;
            bool depsOk = true;
            if (task.TriggerType != TriggerTypes.After && !String.IsNullOrEmpty(task.DependsOn))
            {
                depsOk = CheckDependencyLocked(task, sorted, now, out reason, out hasNext, out next, out needsAttention);
                if (needsAttention)
                {
                    ev.NeedsAttention = true; ev.Reason = reason; return ev;
                }
                if (!depsOk)
                {
                    ev.Reason = reason; ev.HasNext = hasNext; ev.Next = next; return ev;
                }
            }
            if (!EvaluateTriggerLocked(task, now, nowTicks, currentSample, sorted, out triggerReady, out reason, out hasNext, out next, out needsAttention, out ev.ScheduleKey))
            {
                if (needsAttention) { ev.NeedsAttention = true; ev.Reason = reason; return ev; }
                ev.Reason = reason; ev.HasNext = hasNext; ev.Next = next; return ev;
            }
            if (!triggerReady)
            {
                ev.Reason = reason; ev.HasNext = hasNext; ev.Next = next; return ev;
            }
            GateResult gate = CheckQuotaGateLocked(task, now, currentSample, sampleScope);
            if (gate.WantRefresh) wantRefresh = true;
            if (!gate.Ready)
            {
                ev.Reason = gate.Reason; ev.HasNext = gate.HasNext; ev.Next = gate.Next; ev.ConfigProblem = gate.ConfigProblem;
                return ev;
            }
            string runtimeReason;
            if (!RuntimeAllowsLocked(out runtimeReason))
            {
                ev.Reason = "运行时不可用：" + runtimeReason;
                ev.HasNext = true; ev.Next = now.AddSeconds(30);
                return ev;
            }
            ev.Ready = true;
            ev.Reason = "就绪";
            return ev;
        }

        bool CheckDependencyLocked(TaskItem task, List<TaskItem> tasks, DateTimeOffset now, out string reason, out bool hasNext,
            out DateTimeOffset next, out bool needsAttention)
        {
            reason = ""; hasNext = false; next = now.AddSeconds(30); needsAttention = false;
            if (String.IsNullOrEmpty(task.DependsOn)) return true;
            if (task.DependsOn == task.TaskId) { needsAttention = true; reason = "任务不能依赖自身。"; return false; }
            TaskItem dep = tasks.FirstOrDefault(t => t != null && t.TaskId == task.DependsOn);
            if (dep == null) { needsAttention = true; reason = "前置任务 " + task.DependsOn + " 不存在。"; return false; }
            if (CreatesCycle(task, tasks)) { needsAttention = true; reason = "任务依赖存在循环，已停止执行。"; return false; }
            bool ok = dep.Enabled && dep.LastRunState == RunStates.Succeeded && dep.LastFinishedUtcTicks >= task.DependsSinceTicks;
            if (ok) return true;
            string suffix = "";
            if (dep.State == TaskStates.NeedsAttention) suffix = "（当前待人工处理）";
            else if (dep.LastRunState == RunStates.Failed || dep.State == TaskStates.Failed) suffix = "（上次失败）";
            else if (!dep.Enabled) suffix = "（前置任务未启用）";
            reason = "等待前置任务「" + dep.Name + "」成功" + suffix;
            return false;
        }

        bool CreatesCycle(TaskItem task, List<TaskItem> tasks)
        {
            if (task == null || String.IsNullOrEmpty(task.DependsOn)) return false;
            if (task.DependsOn == task.TaskId) return true;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            seen.Add(task.TaskId);
            string current = task.DependsOn;
            int guard = 0;
            while (!String.IsNullOrEmpty(current) && guard++ < 256)
            {
                if (!seen.Add(current)) return true;
                TaskItem nextTask = tasks == null ? null : tasks.FirstOrDefault(t => t != null && t.TaskId == current);
                if (nextTask == null) return false;
                current = nextTask.DependsOn;
            }
            return false;
        }

        bool EvaluateTriggerLocked(TaskItem task, DateTimeOffset now, long nowTicks, QuotaData currentSample, List<TaskItem> sorted,
            out bool ready, out string reason, out bool hasNext, out DateTimeOffset next,
            out bool needsAttention, out string scheduleKey)
        {
            ready = false; reason = ""; hasNext = false; next = now.AddMinutes(5); needsAttention = false;
            scheduleKey = task.CurrentScheduleKey;
            switch (task.TriggerType)
            {
                case TriggerTypes.At:
                case TriggerTypes.Delay:
                    if (task.DueUtcTicks <= 0) { needsAttention = true; reason = "缺少计划时间，请重新配置。"; return false; }
                    if (task.LatestStartUtcTicks > 0 && nowTicks > task.LatestStartUtcTicks)
                    {
                        needsAttention = true;
                        reason = "已超过最晚开始时间（" + QueueTime.LocalLabel(task.LatestStartUtcTicks, "MM-dd HH:mm") + "），未自动补发，待确认。";
                        return false;
                    }
                    if (nowTicks < task.DueUtcTicks)
                    {
                        reason = "计划于 " + QueueTime.LocalLabel(task.DueUtcTicks, "MM-dd HH:mm") + " 执行";
                        hasNext = true; next = QueueTime.FromTicks(task.DueUtcTicks);
                        return true;
                    }
                    ready = true;
                    scheduleKey = (task.TriggerType == TriggerTypes.Delay ? "delay:" : "at:") + task.DueUtcTicks;
                    return true;
                case TriggerTypes.Recovery:
                    bool evRefresh, evMissing;
                    DateTimeOffset evNext;
                    if (String.IsNullOrEmpty(task.ScopeKey) || task.RecoveryWindowMinutes <= 0 || task.RecoveryResetUtcTicks <= 0)
                    {
                        ready = true; return true; // draft preview; ConfirmEnable fills baseline
                    }
                    bool ok = CheckRecoveryEvidenceLocked(task.RecoveryWindowMinutes, task.RecoveryResetUtcTicks, task.RecoveryRemaining,
                        now, currentSample, out reason, out evNext, out hasNext, out evRefresh, out evMissing);
                    next = evNext;
                    if (ok) ready = true;
                    scheduleKey = "recovery:" + task.RecoveryResetUtcTicks;
                    return true;
                case TriggerTypes.After:
                    if (String.IsNullOrEmpty(task.DependsOn)) { needsAttention = true; reason = "“上一个任务完成后”需要选择前置任务。"; return false; }
                    string depReason; bool depHasNext, depNeedsAttention; DateTimeOffset depNext;
                    bool depOk = CheckDependencyLocked(task, sorted, now, out depReason, out depHasNext, out depNext, out depNeedsAttention);
                    if (depNeedsAttention) { needsAttention = true; reason = depReason; return false; }
                    if (!depOk)
                    {
                        reason = depReason; hasNext = depHasNext; next = depNext; return true;
                    }
                    ready = true;
                    scheduleKey = "after:" + task.DependsOn;
                    return true;
                case TriggerTypes.Daily: return EvaluateDailyTriggerLocked(task, now, nowTicks, out ready, out reason, out hasNext, out next, out needsAttention, out scheduleKey);
                default:
                    needsAttention = true; reason = "未知的触发类型：" + task.TriggerType; return false;
            }
        }

        bool EvaluateDailyTriggerLocked(TaskItem task, DateTimeOffset now, long nowTicks, out bool ready, out string reason,
            out bool hasNext, out DateTimeOffset next, out bool needsAttention, out string scheduleKey)
        {
            ready = false; reason = ""; hasNext = false; next = now.AddMinutes(5); needsAttention = false; scheduleKey = task.CurrentScheduleKey;
            TimeZoneInfo zone = ResolveZone(task.TimeZoneId);
            TimeSpan tod, latestTod;
            if (!TryParseClock(task.DailyTime, out tod))
            {
                needsAttention = true; reason = "每日时间格式无效，应为 HH:mm。"; return false;
            }
            DateTime localDate = TimeZoneInfo.ConvertTime(now, zone).Date;
            DateTimeOffset occurrence = QueueTime.DailyOccurrenceUtc(localDate, tod, zone);
            string key = "daily:" + localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            scheduleKey = key;
            if (task.LastScheduleKey == key)
            {
                DateTimeOffset tomorrow = QueueTime.DailyOccurrenceUtc(localDate.AddDays(1), tod, zone);
                reason = "今日已执行，下次 " + ZoneLabel(tomorrow, zone);
                hasNext = true; next = tomorrow;
                return true;
            }
            if (task.DependsSinceTicks > 0 && QueueTime.Ticks(occurrence) < task.DependsSinceTicks)
            {
                DateTimeOffset tomorrow = QueueTime.DailyOccurrenceUtc(localDate.AddDays(1), tod, zone);
                reason = "每日 " + QueueTime.FormatClock(tod) + "，下次 " + ZoneLabel(tomorrow, zone);
                hasNext = true; next = tomorrow;
                return true;
            }
            if (nowTicks < QueueTime.Ticks(occurrence))
            {
                reason = "每日 " + QueueTime.FormatClock(tod) + "，下次 " + ZoneLabel(occurrence, zone);
                hasNext = true; next = occurrence;
                return true;
            }
            if (!String.IsNullOrWhiteSpace(task.LatestStartLocal) && TryParseClock(task.LatestStartLocal, out latestTod))
            {
                DateTimeOffset latest = QueueTime.DailyOccurrenceUtc(localDate, latestTod, zone);
                if (nowTicks > QueueTime.Ticks(latest))
                {
                    needsAttention = true;
                    reason = "已超过最晚开始时间（" + QueueTime.FormatClock(latestTod) + "），今日不再自动补发，待确认。";
                    return false;
                }
            }
            ready = true;
            scheduleKey = key;
            return true;
        }

        string ZoneLabel(DateTimeOffset utc, TimeZoneInfo zone)
        {
            try { return TimeZoneInfo.ConvertTime(utc, zone).ToString("MM-dd HH:mm", CultureInfo.InvariantCulture); }
            catch (ArgumentException) { return utc.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture); }
        }

        public static TimeZoneInfo ResolveZone(string id)
        {
            if (String.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Local;
            try { return TimeZoneInfo.FindSystemTimeZoneById(id.Trim()); }
            catch (TimeZoneNotFoundException) { return TimeZoneInfo.Local; }
            catch (InvalidTimeZoneException) { return TimeZoneInfo.Local; }
        }

        public static bool TryParseClock(string text, out TimeSpan time)
        {
            time = TimeSpan.Zero;
            if (String.IsNullOrWhiteSpace(text)) return false;
            string[] parts = text.Trim().Split(':');
            int h, m;
            if (parts.Length != 2 || !Int32.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out h) ||
                !Int32.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out m)) return false;
            if (h < 0 || h > 23 || m < 0 || m > 59) return false;
            time = new TimeSpan(h, m, 0);
            return true;
        }

        GateResult CheckQuotaGateLocked(TaskItem task, DateTimeOffset now, QuotaData currentSample, string sampleScope)
        {
            var gate = new GateResult();
            if (currentSample == null)
            {
                gate.Reason = "尚未取得额度样本"; gate.HasNext = true; gate.Next = now.AddSeconds(15); return gate;
            }
            if (String.IsNullOrEmpty(sampleScope))
            {
                gate.Reason = "账号身份未知，无法核对额度"; gate.HasNext = true; gate.Next = now.AddSeconds(30); return gate;
            }
            if (!String.IsNullOrEmpty(task.ScopeKey) && task.ScopeKey != sampleScope)
            {
                gate.Reason = "账号或工作区已变化，等待重新确认目标"; gate.HasNext = true; gate.Next = now.AddSeconds(30); return gate;
            }
            if (QueueTime.NowTicks(now) - QueueTime.Ticks(currentSample.Fetched) > TimeSpan.FromSeconds(60).Ticks)
            {
                gate.Reason = "等待最新额度样本"; gate.HasNext = true; gate.Next = now.AddSeconds(5); gate.WantRefresh = true; return gate;
            }
            if (currentSample.Primary == null || currentSample.Primary.Windows == null || currentSample.Primary.Windows.Count == 0)
            {
                gate.ConfigProblem = true; gate.Reason = "额度数据缺少周期"; gate.HasNext = true; gate.Next = now.AddSeconds(60); return gate;
            }
            var windows = currentSample.Primary.Windows;
            if (windows.GroupBy(w => w.Minutes).Any(g => g.Count() > 1))
            {
                gate.ConfigProblem = true; gate.Reason = "额度周期数据重复，无法判断预留线"; gate.HasNext = true; gate.Next = now.AddSeconds(60); return gate;
            }
            long nowTicks = QueueTime.NowTicks(now);
            foreach (WindowLimit w in windows)
            {
                if (w.Reset.HasValue && w.Reset.Value.UtcDateTime.Ticks <= nowTicks)
                {
                    bool sampleAfterReset = QueueTime.Ticks(currentSample.Fetched) >= w.Reset.Value.UtcDateTime.Ticks;
                    gate.HasNext = true;
                    if (!sampleAfterReset)
                    {
                        gate.Reason = "等待确认" + w.Label + "重置"; gate.Next = now.AddSeconds(5); gate.WantRefresh = true;
                        return gate;
                    }
                    string key = "gate:" + w.Minutes + ":" + w.Reset.Value.UtcDateTime.Ticks;
                    int streak = StreakFor(key, QueueTime.Ticks(currentSample.Fetched));
                    int interval = streak >= 5 ? 5 : 1;
                    gate.Reason = "等待确认" + w.Label + "重置（仍为旧周期" + (streak >= 5 ? "，已连续 " + streak + " 次未变化，改为每 5 分钟复查" : "") + "）";
                    gate.Next = now.AddMinutes(interval);
                    gate.WantRefresh = true;
                    Streak entry;
                    if (streak >= 5 && streaks.TryGetValue(key, out entry) && !entry.Notified)
                    {
                        entry.Notified = true;
                        QueueNotice("额度重置待确认", "已连续 5 次仍读到旧周期，改为每 5 分钟复查。");
                    }
                    return gate;
                }
                if (!w.Remaining.HasValue)
                {
                    gate.Reason = w.Label + "额度数据不完整"; gate.HasNext = true; gate.Next = now.AddSeconds(60); return gate;
                }
                if (w.Remaining.Value <= task.ReservePercent)
                {
                    gate.Reason = w.Label + "剩余 " + WindowLimit.Percent(w.Remaining) + "，不高于预留线 " + task.ReservePercent + "%";
                    gate.HasNext = true;
                    gate.Next = w.Reset.HasValue && w.Reset.Value.UtcDateTime.Ticks > nowTicks
                        ? w.Reset.Value.AddSeconds(30) : now.AddMinutes(5);
                    return gate;
                }
            }
            gate.Ready = true;
            gate.Reason = "额度高于预留线";
            return gate;
        }

        bool CheckRecoveryEvidenceLocked(int minutes, long resetTicks, double baselineRemaining, DateTimeOffset now, QuotaData currentSample,
            out string reason, out DateTimeOffset next, out bool hasNext, out bool wantRefresh, out bool missing)
        {
            reason = ""; next = now.AddMinutes(5); hasNext = false; wantRefresh = false; missing = false;
            if (currentSample == null)
            {
                reason = "尚未取得额度样本"; hasNext = false; return false;
            }
            long nowTicks = QueueTime.NowTicks(now);
            if (nowTicks < resetTicks)
            {
                reason = "等待重置时间 " + QueueTime.LocalLabel(resetTicks, "MM-dd HH:mm");
                next = QueueTime.FromTicks(resetTicks); hasNext = true;
                return false;
            }
            if (QueueTime.Ticks(currentSample.Fetched) < resetTicks)
            {
                reason = "等待重置后的额度样本"; next = now.AddSeconds(5); hasNext = true; wantRefresh = true;
                return false;
            }
            if (currentSample.Primary == null || currentSample.Primary.Windows == null)
            {
                missing = true; reason = "额度数据缺少周期"; next = now.AddMinutes(5); hasNext = true; return false;
            }
            if (minutes > 0)
            {
                var matches = currentSample.Primary.Windows.Where(win => win.Minutes == minutes).ToList();
                if (matches.Count == 0)
                {
                    missing = true; reason = "额度周期缺失（" + minutes + " 分钟），无法确认恢复"; next = now.AddMinutes(5); hasNext = true; return false;
                }
                if (matches.Count > 1)
                {
                    missing = true; reason = "额度周期重复（" + minutes + " 分钟），无法确认恢复"; next = now.AddMinutes(5); hasNext = true; return false;
                }
                WindowLimit w = matches[0];
                bool oldCycle = w.Reset.HasValue && w.Reset.Value.UtcDateTime.Ticks <= nowTicks;
                if (oldCycle)
                {
                    bool sampleAfter = QueueTime.Ticks(currentSample.Fetched) >= w.Reset.Value.UtcDateTime.Ticks;
                    hasNext = true;
                    if (!sampleAfter) { reason = "等待确认 " + w.Label + " 重置"; next = now.AddSeconds(5); wantRefresh = true; return false; }
                    string key = "rec:" + minutes + ":" + resetTicks;
                    int streak = StreakFor(key, QueueTime.Ticks(currentSample.Fetched));
                    int interval = streak >= 5 ? 5 : 1;
                    reason = "等待确认 " + w.Label + " 重置（仍为旧周期" + (streak >= 5 ? "，已连续 " + streak + " 次未变化，改为每 5 分钟复查" : "") + "）";
                    next = now.AddMinutes(interval); wantRefresh = true;
                    Streak entry;
                    if (streak >= 5 && streaks.TryGetValue(key, out entry) && !entry.Notified)
                    {
                        entry.Notified = true;
                        QueueNotice("额度重置待确认", "已连续 5 次仍读到旧周期，改为每 5 分钟复查。");
                    }
                    return false;
                }
                bool newCycle = w.Reset.HasValue
                    ? w.Reset.Value.UtcDateTime.Ticks > QueueTime.Ticks(currentSample.Fetched)
                    : (w.Used.HasValue && w.Used.Value == 0);
                if (newCycle && w.Remaining.HasValue && w.Remaining.Value > baselineRemaining) return true;
                reason = "等待 " + w.Label + " 新周期额度回升（当前 " + WindowLimit.Percent(w.Remaining) + "，预约基准 " +
                    baselineRemaining.ToString("0.#", CultureInfo.InvariantCulture) + "%）";
                next = now.AddSeconds(60); hasNext = true; wantRefresh = true;
                return false;
            }
            foreach (WindowLimit w in currentSample.Primary.Windows)
            {
                if (w.Reset.HasValue && w.Reset.Value.UtcDateTime.Ticks > QueueTime.Ticks(currentSample.Fetched) &&
                    w.Reset.Value.UtcDateTime.Ticks > resetTicks && w.Remaining.HasValue && w.Remaining.Value > baselineRemaining) return true;
            }
            reason = "等待额度新周期"; next = now.AddMinutes(1); hasNext = true; wantRefresh = true;
            return false;
        }

        bool SampleFreshLocked(DateTimeOffset now)
        {
            return sample != null && QueueTime.NowTicks(now) - QueueTime.Ticks(sample.Fetched) <= TimeSpan.FromSeconds(60).Ticks;
        }

        // ------------------------------------------------------------------ runtime availability

        IQueueGateway MetadataGatewayLocked()
        {
            if (metadataGateway == null && gatewayFactory != null)
            {
                try { metadataGateway = gatewayFactory(); }
                catch { metadataGateway = null; }
            }
            return metadataGateway;
        }

        bool RuntimeAllowsLocked(out string reason)
        {
            reason = "";
            DateTimeOffset now = Now;
            if (now < runtimeBlockUntil && !String.IsNullOrEmpty(runtimeBlockReason))
            {
                reason = runtimeBlockReason;
                return false;
            }
            if (runtimeInfo != null && !runtimeInfo.Available && now - runtimeInfo.ProbedAt < TimeSpan.FromMinutes(10))
            {
                reason = runtimeInfo.Reason;
                return false;
            }
            IQueueGateway gw = MetadataGatewayLocked();
            if (gw == null)
            {
                reason = "未配置本机 Codex 线程客户端";
                return false;
            }
            string why;
            bool ok;
            try { ok = gw.IsAvailable(out why); }
            catch (Exception ex) { ok = false; why = QueueModel.MaskText(ex.Message, 160); }
            if (!ok)
            {
                reason = String.IsNullOrEmpty(why) ? "本机 Codex 运行时不可用" : why;
                return false;
            }
            return true;
        }

        // ------------------------------------------------------------------ worker

        void StartWorker(Plan plan)
        {
            IQueueGateway gateway = null;
            try { if (gatewayFactory != null) gateway = gatewayFactory(); }
            catch { gateway = null; }
            if (syncWorker) Worker(plan, gateway);
            else Task.Run(() => Worker(plan, gateway));
        }

        void Worker(Plan plan, IQueueGateway gateway)
        {
            IQueueSession session = null;
            bool sentMarker = false;
            try
            {
                if (gateway == null) throw new QueueThreadException(QueueFailureKind.Unavailable, "无法创建本机 Codex 线程客户端。");
                string avail;
                if (!gateway.IsAvailable(out avail)) throw new QueueThreadException(QueueFailureKind.Unavailable, String.IsNullOrEmpty(avail) ? "本机 Codex 运行时不可用。" : avail);
                session = gateway.Open();
                lock (sync)
                {
                    if (disposed) return;
                    activeSession = session;
                }
                TaskItem wtask; RunInstance wrun;
                lock (sync)
                {
                    if (disposed) return;
                    RunInstance run = GetActiveRunLocked(plan.RunId);
                    if (run == null) return;
                    TaskItem task = FindTaskLocked(run.TaskId);
                    if (task == null)
                    {
                        CompleteTaskAttentionLocked(run, null, "找不到对应任务记录，已停止发送。", "orphan", false, Now);
                        return;
                    }
                    wtask = task.Clone();
                    wrun = run.Clone();
                }
                bool isResume = plan.Mode == "resume";
                bool isCont = plan.Mode == "continuation";

                QueueAccountInfo acct;
                try { acct = session.ReadAccount(); }
                catch (QueueThreadException) { throw; }
                catch (Exception ex) { throw new QueueThreadException(QueueFailureKind.NotSent, SafeMessage(ex)); }
                lock (sync)
                {
                    if (disposed) return;
                    RunInstance run = GetActiveRunLocked(plan.RunId);
                    if (run == null) return;
                    if (acct == null || String.IsNullOrEmpty(acct.ScopeKey) || acct.ScopeKey != wtask.ScopeKey)
                    {
                        CompleteAuthAttentionLocked(run, FindTaskLocked(run.TaskId),
                            "账号或工作区识别结果与任务不一致，已停止发送（" + (acct == null ? "无账号信息" : acct.Label) + "）。", Now);
                        return;
                    }
                    runtimeBlockReason = ""; runtimeBlockUntil = DateTimeOffset.MinValue;
                    if (runtimeInfo != null && !runtimeInfo.Available) runtimeInfo = null;
                }

                if (isResume)
                {
                    TurnOutcome resumed;
                    try
                    {
                        resumed = session.ResumeWait(wrun.ThreadId, wrun.TurnId, delegate(RunEventInfo ev) { OnRunEvent(plan.RunId, ev); },
                            delegate { return IsStopRequested(plan.RunId); });
                    }
                    catch (QueueThreadException) { throw; }
                    catch (Exception ex) { throw new QueueThreadException(QueueFailureKind.Unknown, SafeMessage(ex)); }
                    sentMarker = true;
                    HandleOutcome(plan.RunId, resumed);
                    return;
                }

                string targetError = null;
                string threadId = "";
                if (isCont)
                {
                    ThreadTargetInfo info;
                    try { info = session.InspectThread(wrun.ThreadId); }
                    catch (QueueThreadException) { throw; }
                    catch (Exception ex) { throw new QueueThreadException(QueueFailureKind.NotSent, SafeMessage(ex)); }
                    targetError = VerifyThreadForContinuation(wrun, info);
                    if (targetError == null)
                    {
                        try { session.EnsureExistingThread(wrun.ThreadId, wrun.Cwd, wtask.ReadOnly); }
                        catch (QueueThreadException ex)
                        {
                            if (ex.Kind == QueueFailureKind.NotSent) throw new QueueThreadException(QueueFailureKind.Verification, "无法恢复原对话：" + ex.Message);
                            throw;
                        }
                        threadId = wrun.ThreadId;
                    }
                }
                else if (wtask.ThreadMode == "existing" || !String.IsNullOrEmpty(wrun.ThreadId))
                {
                    bool isExistingTask = wtask.ThreadMode == "existing";
                    string expectedId = isExistingTask ? wtask.ThreadId : wrun.ThreadId;
                    string expectedBaseline = isExistingTask ? (wtask.BaselineTurnId ?? "") : "";
                    ThreadTargetInfo info;
                    try { info = session.InspectThread(expectedId); }
                    catch (QueueThreadException) { throw; }
                    catch (Exception ex) { throw new QueueThreadException(QueueFailureKind.NotSent, SafeMessage(ex)); }
                    targetError = VerifyThreadForDispatch(expectedId, wtask.Cwd, expectedBaseline, info, isExistingTask);
                    if (targetError == null)
                    {
                        try { session.EnsureExistingThread(expectedId, wtask.Cwd, wtask.ReadOnly); }
                        catch (QueueThreadException ex)
                        {
                            if (ex.Kind == QueueFailureKind.NotSent) throw new QueueThreadException(QueueFailureKind.Verification, "无法恢复原对话：" + ex.Message);
                            throw;
                        }
                        threadId = expectedId;
                    }
                }
                else
                {
                    try
                    {
                        threadId = session.CreateThread(wtask.Cwd, wtask.ReadOnly, delegate(string id) { PersistThreadId(plan.RunId, id); });
                    }
                    catch (QueueWriteException) { throw; }
                    catch (QueueThreadException) { throw; }
                    catch (Exception ex) { throw new QueueThreadException(QueueFailureKind.NotSent, SafeMessage(ex)); }
                    if (String.IsNullOrEmpty(threadId)) throw new QueueThreadException(QueueFailureKind.NotSent, "新线程没有返回编号。");
                }
                if (targetError != null)
                {
                    lock (sync)
                    {
                        if (disposed) return;
                        RunInstance run = GetActiveRunLocked(plan.RunId);
                        if (run == null) return;
                        CompleteTaskAttentionLocked(run, FindTaskLocked(run.TaskId), targetError, "target", false, Now);
                    }
                    return;
                }

                lock (sync)
                {
                    if (disposed) return;
                    RunInstance run = GetActiveRunLocked(plan.RunId);
                    if (run == null) return;
                    long nowTicks = QueueTime.NowTicks(Now);
                    if (isCont) run.Continuations = run.Continuations + 1;
                    run.TurnId = ""; run.State = RunStates.Submitting; run.SubmitIntentTicks = nowTicks; run.RequestSentTicks = nowTicks;
                    run.UpdatedUtcTicks = nowTicks; run.WaitingReason = "提交中，等待轮次标识"; run.LastEvent = "已发送请求";
                    run.StopRequested = false; run.ErrorCode = "";
                    Data.Revision++;
                    if (!PersistLocked())
                    {
                        run.State = RunStates.NeedsAttention; run.AttentionKind = "write";
                        run.WaitingReason = "写入队列失败，已暂停，本轮未发送。"; run.UpdatedUtcTicks = nowTicks;
                        return;
                    }
                }
                sentMarker = true;
                string prompt = isCont ? BuildContinuationPrompt(wtask, wrun) : wtask.Prompt;
                TurnOutcome outcome;
                lock (sync) { if (disposed) return; activeSession = session; }
                try
                {
                    outcome = session.SendTurn(threadId, prompt, delegate(string tid) { PersistTurnId(plan.RunId, tid); },
                        delegate(RunEventInfo ev) { OnRunEvent(plan.RunId, ev); }, delegate { return IsStopRequested(plan.RunId); });
                }
                catch (QueueWriteException) { throw; }
                catch (QueueThreadException) { throw; }
                catch (Exception ex) { throw new QueueThreadException(QueueFailureKind.Unknown, SafeMessage(ex)); }
                HandleOutcome(plan.RunId, outcome);
            }
            catch (QueueWriteException ex)
            {
                lock (sync)
                {
                    if (disposed) return;
                    RunInstance run = GetActiveRunLocked(plan.RunId);
                    if (run != null)
                    {
                        run.State = RunStates.NeedsAttention; run.AttentionKind = "write";
                        run.WaitingReason = ex.Message; run.UpdatedUtcTicks = QueueTime.NowTicks(Now);
                        Data.SystemPause = true; Data.PauseReason = "写入队列失败，已暂停队列。";
                        Data.Revision++;
                        store.Save();
                    }
                }
            }
            catch (QueueThreadException ex)
            {
                HandleWorkerException(plan, ex, sentMarker);
            }
            catch (Exception ex)
            {
                HandleWorkerException(plan, new QueueThreadException(sentMarker ? QueueFailureKind.Unknown : QueueFailureKind.NotSent, SafeMessage(ex)), sentMarker);
            }
            finally
            {
                if (session != null) { try { session.Dispose(); } catch { } }
                if (gateway != null) { try { gateway.Dispose(); } catch { } }
                lock (sync)
                {
                    activeSession = null;
                    if (workerRunId == plan.RunId) { workerBusy = false; workerRunId = null; }
                }
                FlushOutside();
                // Rebuild the cached views and let the next eligible task dispatch even when this
                // was a one-shot terminal task (ShouldPoll would otherwise stop polling).
                if (!disposed) { try { Evaluate(); } catch (Exception) { } }
            }
        }

        // ------------------------------------------------------------------ worker callbacks

        void PersistThreadId(string runId, string threadId)
        {
            lock (sync)
            {
                if (disposed) return;
                RunInstance run = GetActiveRunLocked(runId);
                if (run == null) throw new QueueWriteException("运行记录已变化，无法保存线程编号。");
                run.ThreadId = threadId ?? "";
                run.UpdatedUtcTicks = QueueTime.NowTicks(Now);
                run.LastEvent = "已创建新线程";
                if (!PersistLocked()) throw new QueueWriteException("无法写入新线程编号，已暂停队列。");
            }
            FlushOutside();
        }

        void PersistTurnId(string runId, string turnId)
        {
            lock (sync)
            {
                if (disposed) return;
                RunInstance run = GetActiveRunLocked(runId);
                if (run == null) throw new QueueWriteException("运行记录已变化，无法保存轮次编号。");
                run.TurnId = turnId ?? "";
                run.State = RunStates.Running;
                run.WaitingReason = "";
                run.UpdatedUtcTicks = QueueTime.NowTicks(Now);
                run.LastEvent = "轮次已开始";
                if (!PersistLocked()) throw new QueueWriteException("无法写入轮次编号，已暂停队列。");
            }
            FlushOutside();
        }

        void OnRunEvent(string runId, RunEventInfo ev)
        {
            if (ev == null) return;
            bool changed = false;
            lock (sync)
            {
                if (disposed) return;
                RunInstance run = GetActiveRunLocked(runId);
                if (run == null) return;
                long nowTicks = QueueTime.NowTicks(Now);
                string text = QueueModel.MaskText(ev.Text, 180);
                if (text.Length > 0)
                {
                    string line = Now.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) + " " +
                        (ev.Kind == "approval" ? "审批：" : "进度：") + text;
                    run.LastEvent = (ev.Kind == "approval" ? "审批：" : "进度：") + text;
                    if (run.EventLog == null) run.EventLog = new List<string>();
                    run.EventLog.Add(line);
                    if (run.EventLog.Count > 200) run.EventLog.RemoveRange(0, run.EventLog.Count - 200);
                    run.UpdatedUtcTicks = nowTicks;
                    changed = true;
                }
                if (changed && nowTicks - lastEventSaveTicks > TimeSpan.FromSeconds(4).Ticks)
                {
                    lastEventSaveTicks = nowTicks;
                    if (!PersistLocked()) { /* write failure flag recorded for next critical save */ }
                }
            }
            if (changed) FlushOutside();
        }

        bool IsStopRequested(string runId)
        {
            lock (sync)
            {
                RunInstance run = GetActiveRunLocked(runId);
                return run != null && run.StopRequested;
            }
        }

        string VerifyThreadForDispatch(string expectedId, string cwd, string baselineTurnId, ThreadTargetInfo info, bool isExistingTask)
        {
            if (info == null || !info.Exists)
                return "原对话不存在或当前账号不可见（…" + ShortId(expectedId) + "），已停止发送，请重新选择目标。";
            if (!String.IsNullOrEmpty(info.ThreadId) && !String.Equals(info.ThreadId, expectedId, StringComparison.Ordinal))
                return "返回的对话标识与预期不一致（请求 …" + ShortId(expectedId) + "，返回 …" + ShortId(info.ThreadId) + "），已停止发送，请重新选择目标。";
            if (info.Archived) return "原对话已被归档，已停止发送，请重新选择目标。";
            if (info.Busy) return "原对话已有活动轮次，可能正被其他客户端使用，已停止发送。";
            if (!QueueTime.SamePath(info.Cwd, cwd))
                return "原对话所属目录与任务目录不一致，已停止发送，请重新确认目标。";
            string actual = info.LastTurnId ?? "", baseline = baselineTurnId ?? "";
            if (actual != baseline)
            {
                return (isExistingTask ? "原对话在预约后出现了新的活动" : "新线程在发送前出现了意外活动") +
                    "（最近轮次 …" + ShortId(actual) + "），请重新确认上下文后再执行。";
            }
            return null;
        }

        string VerifyThreadForContinuation(RunInstance run, ThreadTargetInfo info)
        {
            if (info == null || !info.Exists) return "续做目标对话不存在或当前账号不可见，已停止发送。";
            if (!String.IsNullOrEmpty(info.ThreadId) && !String.Equals(info.ThreadId, run.ThreadId, StringComparison.Ordinal))
                return "续做目标返回的对话标识与预期不一致，已停止发送。";
            if (info.Archived) return "续做目标对话已被归档，已停止发送。";
            if (info.Busy) return "续做目标对话已有活动轮次，暂不能续做，等待人工确认。";
            if (!QueueTime.SamePath(info.Cwd, run.Cwd)) return "续做目标对话的目录与任务目录不一致，已停止发送。";
            string actual = info.LastTurnId ?? "";
            if (actual != (run.TurnId ?? ""))
                return "原对话在中断后出现了新的轮次（…" + ShortId(actual) + "），请重新确认上下文后再续做。";
            return null;
        }

        static string ShortId(string id)
        {
            if (String.IsNullOrEmpty(id)) return "无";
            return id.Length <= 8 ? id : id.Substring(id.Length - 8);
        }

        string BuildContinuationPrompt(TaskItem task, RunInstance run)
        {
            string original = QueueTime.Truncate(task.Prompt ?? "", 12000);
            string progress = String.IsNullOrEmpty(run.FinalMessage)
                ? "（无可用文字摘要，请查看对话历史与已修改文件）"
                : QueueModel.MaskText(run.FinalMessage, 1500);
            string criteria = String.IsNullOrWhiteSpace(task.Criteria) ? "（未填写）" : task.Criteria;
            string text = "这是同一个任务的自动续做。上次执行因额度不足中断，请不要重做已经完成的步骤。\r\n\r\n" +
                "原任务：\r\n" + original + "\r\n\r\n" +
                "上次中断前的进度摘要（仅供定位，请先只读核对项目中的实际产物）：\r\n" + progress + "\r\n\r\n" +
                "续做要求：先只读核对当前项目状态与已完成产出，跳过已完成步骤，仅补做未完成部分；不要覆盖已确认的结果。\r\n" +
                "验收标准：\r\n" + criteria + "\r\n" +
                "若需要变更外部服务、覆盖用户数据或扩大授权，请暂停并说明原因，等待人工确认。";
            return QueueTime.Truncate(text, 30000);
        }

        void HandleOutcome(string runId, TurnOutcome outcome)
        {
            lock (sync)
            {
                if (disposed) return;
                RunInstance run = GetActiveRunLocked(runId);
                if (run == null) return;
                TaskItem task = FindTaskLocked(run.TaskId);
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                string kind = outcome == null || String.IsNullOrEmpty(outcome.Kind) ? OutcomeKinds.Failed : outcome.Kind;
                bool wasStop = run.StopRequested;
                if (outcome != null)
                {
                    if (!String.IsNullOrEmpty(outcome.TurnId)) run.TurnId = outcome.TurnId;
                    if (!String.IsNullOrEmpty(outcome.FinalMessage)) run.FinalMessage = QueueTime.Truncate(outcome.FinalMessage, 20000);
                    if (!String.IsNullOrEmpty(outcome.Message)) run.LastEvent = QueueModel.MaskText(outcome.Message, 200);
                    if (!String.IsNullOrEmpty(outcome.ErrorCode)) run.ErrorCode = outcome.ErrorCode;
                }
                run.UpdatedUtcTicks = nowTicks;
                run.QuotaAfter = SnapshotWindows(sample, now);
                run.QuotaAfterFetchedTicks = sample == null ? 0 : QueueTime.Ticks(sample.Fetched);
                string summary = BuildOutcomeSummary(run, outcome, kind);
                run.WaitingReason = "";
                run.AttentionKind = "";
                run.StopRequested = false;
                switch (kind)
                {
                    case OutcomeKinds.Completed:
                        if (wasStop) CompleteTerminalLocked(run, task, RunStates.Cancelled, "已请求停止；任务在停止前完成，结果已保留。", now);
                        else ApplyCompletedLocked(run, task, summary, now);
                        break;
                    case OutcomeKinds.Cancelled:
                        CompleteTerminalLocked(run, task, RunStates.Cancelled, String.IsNullOrEmpty(summary) ? "已停止（停止已确认）。" : summary, now);
                        break;
                    case OutcomeKinds.Interrupted:
                        if (wasStop) CompleteTerminalLocked(run, task, RunStates.Cancelled, "停止已确认，本轮已取消。", now);
                        else CompleteTerminalLocked(run, task, RunStates.Failed, String.IsNullOrEmpty(summary) ? "任务被中断。" : summary, now);
                        break;
                    case OutcomeKinds.QuotaExhausted:
                        BeginWaitingRecoveryLocked(run, task, String.IsNullOrEmpty(summary) ? "额度不足，本轮中断。" : summary, now);
                        break;
                    case OutcomeKinds.Approval:
                        run.State = RunStates.NeedsAttention; run.AttentionKind = "approval";
                        run.WaitingReason = "审批请求待人工处理（未自动同意，已请求中断本轮）：" + (String.IsNullOrEmpty(outcome == null ? null : outcome.Message) ? "服务端请求人工确认" : QueueModel.MaskText(outcome.Message, 120));
                        run.EndedUtcTicks = 0;
                        Data.SystemPause = true;
                        Data.PauseReason = "有任务需要人工审批，已暂停队列（不会自动同意）。";
                        Data.Revision++;
                        PersistLocked();
                        QueueNotice("自动化任务暂停", "任务「" + run.TaskName + "」需要人工审批，已暂停队列。");
                        break;
                    default:
                        if (!String.IsNullOrEmpty(run.ErrorCode) && (run.ErrorCode == "unauthorized" || run.ErrorCode == "auth"))
                        {
                            CompleteAuthAttentionLocked(run, task, "登录已过期或需要重新授权：" + summary, now);
                        }
                        else CompleteTerminalLocked(run, task, RunStates.Failed, String.IsNullOrEmpty(summary) ? "任务失败。" : summary, now);
                        break;
                }
            }
            FlushOutside();
        }

        string BuildOutcomeSummary(RunInstance run, TurnOutcome outcome, string kind)
        {
            if (outcome != null && !String.IsNullOrWhiteSpace(outcome.Summary)) return QueueTime.Truncate(outcome.Summary, 600);
            if (!String.IsNullOrWhiteSpace(run.FinalMessage)) return QueueModel.MaskText(run.FinalMessage, 300);
            if (outcome != null && !String.IsNullOrWhiteSpace(outcome.Message)) return QueueModel.MaskText(outcome.Message, 300);
            if (kind == OutcomeKinds.Completed) return "任务已完成。";
            if (kind == OutcomeKinds.QuotaExhausted) return "额度不足，本轮中断。";
            return "任务未成功完成。";
        }

        void ApplyCompletedLocked(RunInstance run, TaskItem task, string summary, DateTimeOffset now)
        {
            if (task == null) { CompleteTerminalLocked(run, null, RunStates.Succeeded, summary, now); return; }
            string acceptance = task.Acceptance ?? "review";
            if (acceptance == "auto")
            {
                CompleteTerminalLocked(run, task, RunStates.Succeeded, summary, now);
                return;
            }
            if (acceptance == "artifacts")
            {
                var result = ArtifactVerifier.Verify(task.Cwd, task.Artifacts);
                run.ArtifactsFound = new List<string>(result.Found);
                if (result.Ok)
                {
                    CompleteTerminalLocked(run, task, RunStates.Succeeded,
                        "完成，交付物已核对：" + (result.Found.Count == 0 ? "（未列明）" : String.Join("、", result.Found)), now);
                }
                else
                {
                    var missing = result.Missing.Concat(result.Invalid).Distinct().ToList();
                    CompleteTaskAttentionLocked(run, task, "任务已完成，但未找到交付物：" +
                        (missing.Count == 0 ? "交付物列表为空" : String.Join("、", missing)), "acceptance", true, now);
                }
                return;
            }
            CompleteTaskAttentionLocked(run, task, "任务已完成，等待人工复核验收。", "review", true, now);
        }

        void CompleteTerminalLocked(RunInstance run, TaskItem task, string terminalState, string summary, DateTimeOffset now)
        {
            long nowTicks = QueueTime.NowTicks(now);
            run.State = terminalState;
            run.EndedUtcTicks = nowTicks;
            run.UpdatedUtcTicks = nowTicks;
            run.Summary = QueueTime.Truncate(summary ?? "", 800);
            run.WaitingReason = "";
            run.AttentionKind = "";
            bool repeatable = task != null && task.TriggerType == TriggerTypes.Daily;
            if (task != null)
            {
                task.LastRunId = run.RunId;
                task.LastRunState = terminalState;
                task.LastFinishedUtcTicks = nowTicks;
                task.LastSummary = run.Summary;
                task.LastErrorCode = run.ErrorCode ?? "";
                task.ReviewPending = false;
                if (terminalState == RunStates.Succeeded) task.LastSuccessUtcTicks = nowTicks;
                task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                task.UpdatedUtcTicks = nowTicks;
                if (repeatable && task.Enabled)
                {
                    task.State = TaskStates.Waiting;
                    task.WaitingReason = "等待下次计划";
                }
                else
                {
                    task.State = terminalState;
                    task.WaitingReason = "";
                }
            }
            if (Data.ActiveRun != null && Data.ActiveRun.RunId == run.RunId) Data.ActiveRun = null;
            Data.Revision++;
            bool archiveOk = store.ArchiveRun(run);
            PersistLocked();
            if (!archiveOk)
            {
                Data.SystemPause = true;
                if (String.IsNullOrEmpty(Data.PauseReason)) Data.PauseReason = "执行记录写入失败，已暂停队列。";
                Data.Revision++;
                store.Save();
            }
            if (terminalState == RunStates.Succeeded)
                QueueNotice("自动化任务完成", "任务「" + run.TaskName + "」已完成。");
            else if (terminalState == RunStates.Failed)
                QueueNotice("自动化任务失败", "任务「" + run.TaskName + "」失败，请查看执行记录。");
        }

        void CompleteTaskAttentionLocked(RunInstance run, TaskItem task, string reason, string attentionKind, bool reviewPending, DateTimeOffset now)
        {
            long nowTicks = QueueTime.NowTicks(now);
            run.State = RunStates.NeedsAttention;
            run.AttentionKind = attentionKind;
            run.EndedUtcTicks = nowTicks;
            run.UpdatedUtcTicks = nowTicks;
            run.Summary = QueueTime.Truncate(reason, 800);
            run.WaitingReason = reason;
            if (task != null)
            {
                task.LastRunId = run.RunId;
                task.LastRunState = RunStates.NeedsAttention;
                task.LastFinishedUtcTicks = nowTicks;
                task.LastSummary = run.Summary;
                task.LastErrorCode = run.ErrorCode ?? "";
                task.ReviewPending = reviewPending;
                task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                task.State = TaskStates.NeedsAttention;
                task.WaitingReason = reason;
                task.UpdatedUtcTicks = nowTicks;
            }
            if (Data.ActiveRun != null && Data.ActiveRun.RunId == run.RunId) Data.ActiveRun = null;
            if (attentionKind == "target" || attentionKind == "orphan")
            {
                Data.SystemPause = true;
                Data.PauseReason = attentionKind == "orphan"
                    ? "运行记录缺少对应任务，无法确认目标身份，已暂停队列。"
                    : "任务的目标对话无法确认（已归档、身份变化、目录不一致或已有外部活动），已暂停队列。";
            }
            Data.Revision++;
            store.ArchiveRun(run);
            PersistLocked();
            QueueNotice("自动化任务待处理", "任务「" + run.TaskName + "」需要人工处理，请查看任务中心。");
        }

        void CompleteAuthAttentionLocked(RunInstance run, TaskItem task, string reason, DateTimeOffset now)
        {
            long nowTicks = QueueTime.NowTicks(now);
            run.State = RunStates.NeedsAttention; run.AttentionKind = "auth";
            run.EndedUtcTicks = nowTicks; run.UpdatedUtcTicks = nowTicks;
            run.Summary = QueueTime.Truncate(reason, 800); run.WaitingReason = run.Summary;
            if (task != null)
            {
                task.LastRunId = run.RunId; task.LastRunState = RunStates.NeedsAttention; task.LastFinishedUtcTicks = nowTicks;
                task.LastSummary = run.Summary; task.ReviewPending = false;
                task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                task.State = TaskStates.NeedsAttention; task.WaitingReason = run.Summary; task.UpdatedUtcTicks = nowTicks;
            }
            if (Data.ActiveRun != null && Data.ActiveRun.RunId == run.RunId) Data.ActiveRun = null;
            Data.SystemPause = true;
            Data.PauseReason = "账号或登录身份需要确认，已暂停队列。";
            Data.Revision++;
            store.ArchiveRun(run);
            PersistLocked();
            QueueNotice("自动化任务暂停", "任务「" + run.TaskName + "」账号身份需要确认，已暂停队列。");
        }

        void BeginWaitingRecoveryLocked(RunInstance run, TaskItem task, string summary, DateTimeOffset now)
        {
            long nowTicks = QueueTime.NowTicks(now);
            run.Summary = QueueTime.Truncate(summary, 800);
            run.LastEvent = "额度耗尽";
            run.UpdatedUtcTicks = nowTicks;
            SnapshotWindow sw = PickBlockingWindow(sample, now);
            if (sw != null)
            {
                run.RecoveryWindowMinutes = sw.Minutes;
                run.RecoveryResetTicks = sw.ResetUtcTicks > 0 ? sw.ResetUtcTicks : nowTicks;
                run.RecoveryBaselineRemaining = Math.Min(sw.Remaining, 99.0);
            }
            else
            {
                run.RecoveryWindowMinutes = 0; run.RecoveryResetTicks = nowTicks; run.RecoveryBaselineRemaining = 0;
            }
            bool auto = task != null && task.AutoContinue && run.Continuations < Math.Max(0, task.MaxContinuations);
            if (auto)
            {
                run.State = RunStates.WaitingRecovery;
                run.WaitingReason = "额度耗尽，等待下个周期后自动续做（已续做 " + run.Continuations + "/" + task.MaxContinuations + " 次）";
                run.AttentionKind = "";
                run.EndedUtcTicks = 0;
                Data.Revision++;
                PersistLocked();
                QueueNotice("自动化任务等待额度", "任务「" + run.TaskName + "」额度耗尽，满足恢复条件后自动续做。");
                return;
            }
            run.State = RunStates.NeedsAttention;
            if (task != null && !task.AutoContinue)
            {
                run.AttentionKind = "quotaManual";
                run.WaitingReason = "额度不足，未开启自动续做，待人工处理。可选择继续续做或取消本轮。";
            }
            else
            {
                run.AttentionKind = "quotaMax";
                run.WaitingReason = "自动续做已达上限（" + (task == null ? 0 : task.MaxContinuations) + " 次），待人工处理。";
            }
            run.EndedUtcTicks = 0;
            run.UpdatedUtcTicks = nowTicks;
            Data.Revision++;
            PersistLocked();
            QueueNotice("自动化任务待处理", "任务「" + run.TaskName + "」额度不足，等待人工处理。");
        }

        SnapshotWindow PickBlockingWindow(QuotaData data, DateTimeOffset now)
        {
            if (data == null || data.Primary == null || data.Primary.Windows == null) return null;
            SnapshotWindow best = null;
            double bestRemaining = Double.MaxValue;
            foreach (WindowLimit w in data.Primary.Windows)
            {
                if (!w.Used.HasValue || w.Minutes <= 0) continue;
                double remaining = Math.Max(0, Math.Min(100, 100 - w.Used.Value));
                if (remaining < bestRemaining)
                {
                    bestRemaining = remaining;
                    best = new SnapshotWindow
                    {
                        Minutes = w.Minutes, Used = w.Used.Value, Remaining = remaining,
                        ResetUtcTicks = w.Reset.HasValue ? w.Reset.Value.UtcDateTime.Ticks : 0,
                        AwaitingReset = w.Reset.HasValue && w.Reset.Value.UtcDateTime.Ticks <= QueueTime.NowTicks(now)
                    };
                }
            }
            return best;
        }

        void HandleWorkerException(Plan plan, QueueThreadException ex, bool sentMarker)
        {
            lock (sync)
            {
                if (disposed) return;
                RunInstance run = GetActiveRunLocked(plan.RunId);
                if (run == null) return;
                TaskItem task = FindTaskLocked(run.TaskId);
                QueueFailureKind kind = ex.Kind;
                if (!sentMarker && (kind == QueueFailureKind.Unknown || kind == QueueFailureKind.NotSent)) kind = QueueFailureKind.NotSent;
                else if (sentMarker && kind == QueueFailureKind.NotSent) kind = QueueFailureKind.Unknown;
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                string msg = QueueModel.MaskText(SafeMessage(ex), 240);
                if (String.IsNullOrEmpty(msg)) msg = "未提供原因";
                run.UpdatedUtcTicks = nowTicks;
                run.LastEvent = "异常：" + msg;
                switch (kind)
                {
                    case QueueFailureKind.Unavailable:
                        run.State = RunStates.NeedsAttention; run.AttentionKind = "runtime";
                        run.EndedUtcTicks = nowTicks; run.Summary = "运行时不可用：" + msg;
                        run.WaitingReason = "运行时不可用：" + msg; run.ErrorCode = "unavailable";
                        runtimeBlockReason = msg; runtimeBlockUntil = now.AddMinutes(5);
                        if (task != null)
                        {
                            task.LastRunId = run.RunId; task.LastRunState = RunStates.Failed; task.LastFinishedUtcTicks = nowTicks;
                            task.LastSummary = run.Summary; task.LastErrorCode = "unavailable"; task.ReviewPending = false;
                            task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                            task.State = TaskStates.NeedsAttention; task.WaitingReason = run.WaitingReason; task.UpdatedUtcTicks = nowTicks;
                        }
                        Data.ActiveRun = null; Data.Revision++;
                        store.ArchiveRun(run); PersistLocked();
                        QueueNotice("自动化任务待处理", "任务「" + run.TaskName + "」运行时不可用，已等待人工处理。");
                        break;
                    case QueueFailureKind.Auth:
                        CompleteAuthAttentionLocked(run, task, "账号或工作区身份变化或登录已过期：" + msg, now);
                        break;
                    case QueueFailureKind.Verification:
                        run.State = RunStates.NeedsAttention; run.AttentionKind = "target";
                        run.EndedUtcTicks = nowTicks; run.Summary = "目标校验未通过：" + msg;
                        run.WaitingReason = run.Summary; run.ErrorCode = "target";
                        if (task != null)
                        {
                            task.LastRunId = run.RunId; task.LastRunState = RunStates.NeedsAttention; task.LastFinishedUtcTicks = nowTicks;
                            task.LastSummary = run.Summary; task.LastErrorCode = "target"; task.ReviewPending = false;
                            task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                            task.State = TaskStates.NeedsAttention; task.WaitingReason = run.Summary; task.UpdatedUtcTicks = nowTicks;
                        }
                        Data.ActiveRun = null; Data.Revision++;
                        store.ArchiveRun(run); PersistLocked();
                        QueueNotice("自动化任务待处理", "任务「" + run.TaskName + "」目标校验未通过，已等待确认。");
                        break;
                    case QueueFailureKind.Unknown:
                        run.State = RunStates.NeedsAttention; run.AttentionKind = "unknown"; run.EndedUtcTicks = 0;
                        run.WaitingReason = "提交状态不明：" + msg + "。未自动重发，请核对后处理。"; run.ErrorCode = "unknown";
                        Data.SystemPause = true; Data.PauseReason = "提交状态不明，已暂停队列，未自动重发。";
                        Data.Revision++; PersistLocked();
                        QueueNotice("自动化任务暂停", "任务「" + run.TaskName + "」提交状态不明，已暂停并等待核对。");
                        break;
                    default:
                        RetryNotSentLocked(run, task, msg, now);
                        break;
                }
            }
            FlushOutside();
        }

        void RetryNotSentLocked(RunInstance run, TaskItem task, string msg, DateTimeOffset now)
        {
            long nowTicks = QueueTime.NowTicks(now);
            int max = task == null ? 0 : Math.Max(0, Math.Min(5, task.MaxRetries));
            if (run.Attempt < max)
            {
                int delayMinutes = run.Attempt == 0 ? 1 : run.Attempt == 1 ? 3 : 10;
                run.Attempt = run.Attempt + 1;
                run.NextRetryTicks = nowTicks + TimeSpan.FromMinutes(delayMinutes).Ticks;
                run.State = RunStates.WaitingRetry;
                run.WaitingReason = "连接失败（未发送）：" + msg + "；" + QueueTime.LocalLabel(run.NextRetryTicks, "HH:mm") +
                    " 开始第 " + run.Attempt + "/" + max + " 次重试";
                run.ErrorCode = "notSent"; run.EndedUtcTicks = 0;
                run.UpdatedUtcTicks = nowTicks;
                Data.Revision++;
                PersistLocked();
            }
            else
            {
                CompleteTerminalLocked(run, task, RunStates.Failed, "连接失败（未发送），已重试 " + max + " 次：" + msg, now);
            }
        }

        string SafeMessage(Exception ex)
        {
            if (ex == null) return "";
            string message = ex.Message ?? "";
            message = message.Replace("\r", " ").Replace("\n", " ");
            return QueueTime.Truncate(message, 240);
        }

        static List<SnapshotWindow> SnapshotWindows(QuotaData data, DateTimeOffset now)
        {
            var list = new List<SnapshotWindow>();
            if (data == null || data.Primary == null || data.Primary.Windows == null) return list;
            long nowTicks = QueueTime.NowTicks(now);
            foreach (WindowLimit w in data.Primary.Windows)
            {
                if (!w.Used.HasValue) continue;
                long resetTicks = w.Reset.HasValue ? w.Reset.Value.UtcDateTime.Ticks : 0;
                list.Add(new SnapshotWindow
                {
                    Minutes = w.Minutes, Used = w.Used.Value,
                    Remaining = Math.Max(0, Math.Min(100, 100 - w.Used.Value)),
                    ResetUtcTicks = resetTicks, AwaitingReset = resetTicks > 0 && resetTicks <= nowTicks
                });
            }
            return list;
        }

        RunInstance GetActiveRunLocked(string runId)
        {
            RunInstance run = Data.ActiveRun;
            if (run == null || run.RunId != runId) return null;
            return run;
        }

        TaskItem FindTaskLocked(string taskId)
        {
            if (String.IsNullOrEmpty(taskId)) return null;
            return Data.Tasks.FirstOrDefault(t => t != null && t.TaskId == taskId);
        }

        // ------------------------------------------------------------------ UI operations

        public bool SaveTask(TaskItem input, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                if (disposed || !store.CanRun) { error = store.CanRun ? "队列已关闭。" : store.Problem; return false; }
                if (input == null) { error = "任务内容为空。"; return false; }
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                var data = Data;
                TaskItem existing = String.IsNullOrEmpty(input.TaskId) ? null : FindTaskLocked(input.TaskId);
                if (existing != null && data.ActiveRun != null && data.ActiveRun.TaskId == existing.TaskId)
                {
                    error = "任务正在执行中，请先停止或处理本轮，再修改任务。";
                    return false;
                }
                TaskItem task = input.Clone();
                if (String.IsNullOrWhiteSpace(task.Name)) { error = "请填写任务别名。"; return false; }
                task.Name = task.Name.Trim();
                if (task.Name.Length > 80) { error = "任务别名不能超过 80 个字符。"; return false; }
                if (String.IsNullOrEmpty(task.Prompt)) { error = "提示词快照不能为空。"; return false; }
                if (task.Prompt.Length > 16000) { error = "提示词快照不能超过 16,000 个字符，当前 " + task.Prompt.Length + " 个。"; return false; }
                task.Cwd = (task.Cwd ?? "").Trim();
                task.ThreadTitle = (task.ThreadTitle ?? "").Trim();
                task.Criteria = task.Criteria ?? "";
                task.Artifacts = (task.Artifacts ?? new List<string>()).Select(a => (a ?? "").Trim()).Where(a => a.Length > 0).ToList();
                task.WriteDirs = task.WriteDirs ?? "";
                task.DependsOn = (task.DependsOn ?? "").Trim();
                task.Enabled = false; task.State = TaskStates.Draft; task.WaitingReason = ""; task.ReviewPending = false;
                task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                task.PromptCipher = "";
                task.UpdatedUtcTicks = nowTicks;
                if (existing == null)
                {
                    if (String.IsNullOrEmpty(task.TaskId))
                    {
                        int n = data.NextTaskNumber <= 0 ? 1 : data.NextTaskNumber;
                        task.TaskId = "T-" + n.ToString("D3", CultureInfo.InvariantCulture);
                        data.NextTaskNumber = n + 1;
                    }
                    else if (FindTaskLocked(task.TaskId) != null) { error = "任务编号重复。"; return false; }
                    if (task.Order <= 0) task.Order = (data.Tasks.Count == 0 ? 0 : data.Tasks.Max(t => t.Order)) + 10;
                    task.CreatedUtcTicks = nowTicks;
                    task.LastRunId = ""; task.LastRunState = ""; task.LastFinishedUtcTicks = 0; task.LastSuccessUtcTicks = 0;
                    task.LastSummary = ""; task.LastErrorCode = ""; task.LastScheduleKey = "";
                    data.Tasks.Add(task);
                }
                else
                {
                    int index = data.Tasks.IndexOf(existing);
                    task.TaskId = existing.TaskId;
                    task.CreatedUtcTicks = existing.CreatedUtcTicks;
                    if (task.Order <= 0) task.Order = existing.Order;
                    if (existing.TriggerType != task.TriggerType) task.LastScheduleKey = "";
                    data.Tasks[index] = task;
                }
                // A draft cannot carry a dependency cycle or duplicate id even before full validation.
                if (data.Tasks.Any(t => t != null && t.TaskId == task.TaskId && !Object.ReferenceEquals(t, task))) { error = "任务编号重复。"; return false; }
                data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return false; }
                input.TaskId = task.TaskId;
                ok = true;
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        public bool ValidateTask(TaskItem task, bool forEnable, out string error)
        {
            error = "";
            if (task == null) { error = "任务内容为空。"; return false; }
            if (String.IsNullOrWhiteSpace(task.Name)) { error = "请填写任务别名。"; return false; }
            if (task.Name.Trim().Length > 80) { error = "任务别名不能超过 80 个字符。"; return false; }
            if (String.IsNullOrEmpty(task.Prompt)) { error = "提示词快照不能为空。"; return false; }
            if (task.Prompt.Length > 16000) { error = "提示词快照不能超过 16,000 个字符，当前 " + task.Prompt.Length + " 个。"; return false; }
            if (!forEnable) return true;
            if (String.IsNullOrWhiteSpace(task.Cwd)) { error = "请选择本地绝对目录。"; return false; }
            string cwd = QueueTime.NormalizePath(task.Cwd);
            if (cwd.Length == 0 || !Path.IsPathRooted(task.Cwd.Trim())) { error = "本地目录必须是绝对路径。"; return false; }
            if (!Directory.Exists(cwd)) { error = "目录不存在：" + task.Cwd; return false; }
            if (task.ThreadMode != "existing" && task.ThreadMode != "new") { error = "线程模式无效。"; return false; }
            if (task.ThreadMode == "existing" && String.IsNullOrWhiteSpace(task.ThreadId))
            {
                error = "原对话续做必须选定具体线程（重复标题时请按标识选择）。"; return false;
            }
            if (!String.IsNullOrWhiteSpace(task.ThreadId) && task.ThreadMode == "existing" && String.IsNullOrEmpty(task.ThreadTitle))
            {
                // title is informative only; identifier is authoritative
            }
            if (task.ReadOnly)
            {
                // read-only default: no writable directories are sent.
            }
            else
            {
                var dirs = (task.WriteDirs ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(d => d.Trim()).Where(d => d.Length > 0).ToList();
                if (dirs.Count == 0) { error = "已取消只读，请列明允许写入的限定目录（每行一个绝对路径）。"; return false; }
                foreach (string dir in dirs)
                {
                    string norm = QueueTime.NormalizePath(dir);
                    if (!Path.IsPathRooted(dir) || norm.Length == 0) { error = "允许写入的目录必须是绝对路径：" + dir; return false; }
                    if (!Directory.Exists(norm)) { error = "允许写入的目录不存在：" + dir; return false; }
                }
            }
            string acc = task.Acceptance ?? "review";
            if (acc != "auto" && acc != "artifacts" && acc != "review") { error = "验收方式无效。"; return false; }
            if (acc == "artifacts")
            {
                var patterns = (task.Artifacts ?? new List<string>()).Where(a => !String.IsNullOrWhiteSpace(a)).ToList();
                if (patterns.Count == 0) { error = "验收方式为检查交付物时，请填写至少一个相对路径或通配符。"; return false; }
                foreach (string pattern in patterns)
                {
                    string patternError;
                    if (!ArtifactVerifier.ValidPattern(pattern, out patternError)) { error = patternError; return false; }
                }
            }
            if (task.ReservePercent < 0 || task.ReservePercent > 99) { error = "预留比例需在 0 到 99 之间。"; return false; }
            if (task.MaxRetries < 0 || task.MaxRetries > 5) { error = "重试上限需在 0 到 5 次之间。"; return false; }
            if (task.MaxContinuations < 0 || task.MaxContinuations > 10) { error = "续做上限需在 0 到 10 次之间。"; return false; }
            var all = Data.Tasks;
            if (!String.IsNullOrEmpty(task.DependsOn))
            {
                if (task.DependsOn == task.TaskId) { error = "任务不能依赖自身。"; return false; }
                if (all.All(t => t == null || t.TaskId != task.DependsOn)) { error = "所选前置任务不存在。"; return false; }
                if (CreatesCycleWith(task, all)) { error = "任务依赖存在循环，请调整前置任务。"; return false; }
            }
            if (task.TriggerType == TriggerTypes.After && String.IsNullOrEmpty(task.DependsOn))
            {
                error = "触发方式为“上一个任务完成后”时，请选择前置任务。"; return false;
            }
            long nowTicks = QueueTime.NowTicks(Now);
            switch (task.TriggerType)
            {
                case TriggerTypes.At:
                    if (task.DueUtcTicks <= 0) { error = "请填写有效的计划日期和时间（本地时间）。"; return false; }
                    if (task.LatestStartUtcTicks > 0)
                    {
                        if (task.LatestStartUtcTicks < task.DueUtcTicks) { error = "最晚开始时间必须晚于计划时间。"; return false; }
                        if (task.LatestStartUtcTicks <= nowTicks) { error = "最晚开始时间已经过去，请调整或清除。"; return false; }
                    }
                    break;
                case TriggerTypes.Delay:
                    if (task.DelayMinutes <= 0 || task.DelayMinutes > 10080) { error = "延迟分钟数需在 1 到 10,080 之间。"; return false; }
                    break;
                case TriggerTypes.Daily:
                    TimeSpan dailyTod, latestTod;
                    if (!TryParseClock(task.DailyTime, out dailyTod)) { error = "每天定时时间格式无效，应为 HH:mm。"; return false; }
                    if (!String.IsNullOrWhiteSpace(task.LatestStartLocal) && !TryParseClock(task.LatestStartLocal, out latestTod))
                    {
                        error = "最晚开始时间格式无效，应为 HH:mm。"; return false;
                    }
                    if (!String.IsNullOrWhiteSpace(task.LatestStartLocal) && TryParseClock(task.LatestStartLocal, out latestTod) && latestTod < dailyTod)
                    {
                        error = "最晚开始时间不能早于每日执行时间。"; return false;
                    }
                    if (!String.IsNullOrWhiteSpace(task.TimeZoneId))
                    {
                        try { TimeZoneInfo.FindSystemTimeZoneById(task.TimeZoneId.Trim()); }
                        catch (TimeZoneNotFoundException) { error = "找不到时区：" + task.TimeZoneId; return false; }
                        catch (InvalidTimeZoneException) { error = "时区无效：" + task.TimeZoneId; return false; }
                    }
                    break;
                case TriggerTypes.Recovery:
                    if (task.RecoveryWindowMinutes <= 0) { error = "请选择要等待恢复的额度周期。"; return false; }
                    break;
            }
            return true;
        }

        bool CreatesCycleWith(TaskItem candidate, List<TaskItem> all)
        {
            var combined = all.Where(t => t != null && t.TaskId != candidate.TaskId).Select(t => t.Clone()).ToList();
            combined.Add(candidate.Clone());
            return CreatesCycle(candidate, combined);
        }

        public bool ConfirmEnable(string taskId, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                if (disposed || !store.CanRun) { error = store.CanRun ? "队列已关闭。" : store.Problem; return false; }
                TaskItem task = FindTaskLocked(taskId);
                if (task == null) { error = "找不到任务。"; return false; }
                if (Data.ActiveRun != null && Data.ActiveRun.TaskId == taskId) { error = "任务正在执行中。"; return false; }
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                if (!ValidateTask(task, true, out error)) return false;
                QuotaData currentSample = sample;
                if (currentSample == null) { error = "尚未取得额度样本，无法确认账号、工作区与触发条件。请先刷新额度。"; return false; }
                string scope = UsageHistory.ScopeKey(currentSample);
                if (String.IsNullOrEmpty(scope)) { error = "当前额度样本缺少账号身份，无法确认任务目标。"; return false; }
                if (task.TriggerType == TriggerTypes.Recovery)
                {
                    if (currentSample.Primary == null || currentSample.Primary.Windows == null)
                    {
                        error = "当前额度样本没有周期数据。"; return false;
                    }
                    var matches = currentSample.Primary.Windows.Where(win => win.Minutes == task.RecoveryWindowMinutes).ToList();
                    if (matches.Count != 1) { error = "当前额度样本中找不到所选的额度周期，请重新选择。"; return false; }
                    WindowLimit w = matches[0];
                    if (!w.Reset.HasValue) { error = "所选周期没有重置时间，无法预约本次恢复。请改选其他触发方式。"; return false; }
                    if (!w.Remaining.HasValue) { error = "所选周期缺少剩余额度数据。"; return false; }
                    long baselineReset = w.Reset.Value.UtcDateTime.Ticks;
                    double baselineRemaining = Math.Min(w.Remaining.Value, 99.0);
                    if (baselineReset <= nowTicks)
                    {
                        if (!task.RecoveryNextCycle)
                        {
                            error = "所选周期已到达预计重置时间，可能已经恢复出新额度。请改用“指定日期时间”选择当前时刻，或勾选“若所选周期在确认时已经恢复，则预约下一次（默认不跨周期）”后重新确认。";
                            return false;
                        }
                        long interval = TimeSpan.FromMinutes(task.RecoveryWindowMinutes).Ticks;
                        if (interval > 0)
                        {
                            long steps = ((nowTicks - baselineReset) / interval) + 1;
                            baselineReset += steps * interval;
                        }
                        baselineRemaining = 0;
                    }
                    task.RecoveryResetUtcTicks = baselineReset;
                    task.RecoveryRemaining = baselineRemaining;
                }
                else if (task.TriggerType == TriggerTypes.Delay)
                {
                    task.DueUtcTicks = nowTicks + TimeSpan.FromMinutes(task.DelayMinutes).Ticks;
                }
                task.ScopeKey = scope;
                task.AccountLabel = currentSample.Account == null ? "ChatGPT 账号" : currentSample.Account.Display;
                task.WorkspaceLabel = MaskWorkspace(currentSample.Account);
                task.PlanLabel = (currentSample.Account == null || String.IsNullOrWhiteSpace(currentSample.Account.Plan) ? "套餐未知" : currentSample.Account.Plan) +
                    (currentSample.Primary == null ? "" : " · " + currentSample.Primary.Display);
                task.Enabled = true;
                task.State = TaskStates.Waiting;
                task.WaitingReason = "";
                task.ReviewPending = false;
                task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                task.LastRunId = ""; task.LastRunState = ""; task.LastFinishedUtcTicks = 0; task.LastSuccessUtcTicks = 0;
                task.LastSummary = ""; task.LastErrorCode = ""; task.LastScheduleKey = "";
                task.DependsSinceTicks = nowTicks;
                task.UpdatedUtcTicks = nowTicks;
                Data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return false; }
                ok = true;
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        public bool CancelTask(string taskId, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                TaskItem task = FindTaskLocked(taskId);
                if (task == null) { error = "找不到任务。"; return false; }
                if (Data.ActiveRun != null && Data.ActiveRun.TaskId == taskId)
                {
                    error = "任务正在执行中，请使用“停止当前任务”或先处理本轮运行。"; return false;
                }
                task.Enabled = false; task.State = TaskStates.Cancelled; task.WaitingReason = "";
                task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                task.ReviewPending = false;
                task.UpdatedUtcTicks = QueueTime.NowTicks(Now);
                Data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return false; }
                ok = true;
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        public bool DeleteDraftTask(string taskId, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                TaskItem task = FindTaskLocked(taskId);
                if (task == null) { error = "找不到任务。"; return false; }
                if (task.State != TaskStates.Draft || task.Enabled)
                {
                    error = "只有未启用的草稿可以删除；已启用的任务请使用“取消任务”。"; return false;
                }
                if (Data.ActiveRun != null && Data.ActiveRun.TaskId == taskId) { error = "任务正在执行中。"; return false; }
                Data.Tasks.Remove(task);
                NormalizeOrderLocked();
                Data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return false; }
                ok = true;
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        void NormalizeOrderLocked()
        {
            int index = 0;
            foreach (TaskItem task in Data.Tasks.Where(t => t != null).OrderBy(t => t.Order).ThenBy(t => t.TaskId).ToList())
                task.Order = index++ * 10;
        }

        public TaskItem DuplicateTask(string taskId, out string error)
        {
            error = "";
            TaskItem copyResult = null;
            lock (sync)
            {
                if (!store.CanRun) { error = store.Problem; return null; }
                TaskItem source = FindTaskLocked(taskId);
                if (source == null) { error = "找不到任务。"; return null; }
                TaskItem copy = source.Clone();
                copy.TaskId = "";
                copy.Name = QueueTime.Truncate((source.Name ?? "任务") + " 副本", 80);
                copy.Enabled = false; copy.State = TaskStates.Draft; copy.WaitingReason = "";
                copy.LastRunId = ""; copy.LastRunState = ""; copy.LastFinishedUtcTicks = 0; copy.LastSuccessUtcTicks = 0;
                copy.LastSummary = ""; copy.LastErrorCode = ""; copy.CurrentRunId = ""; copy.CurrentScheduleKey = "";
                copy.LastScheduleKey = ""; copy.ReviewPending = false;
                copy.CreatedUtcTicks = QueueTime.NowTicks(Now); copy.UpdatedUtcTicks = copy.CreatedUtcTicks;
                copy.DependsSinceTicks = 0;
                copy.Order = (Data.Tasks.Count == 0 ? 0 : Data.Tasks.Max(t => t.Order)) + 10;
                int n = Data.NextTaskNumber <= 0 ? 1 : Data.NextTaskNumber;
                copy.TaskId = "T-" + n.ToString("D3", CultureInfo.InvariantCulture);
                Data.NextTaskNumber = n + 1;
                Data.Tasks.Add(copy);
                Data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return null; }
                copyResult = copy.Clone();
            }
            if (copyResult != null) { FlushOutside(); Evaluate(); }
            return copyResult;
        }

        public bool MoveTask(string taskId, int direction, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                var ordered = Data.Tasks.Where(t => t != null).OrderBy(t => t.Order).ThenBy(t => t.TaskId).ToList();
                int index = ordered.FindIndex(t => t.TaskId == taskId);
                if (index < 0) { error = "找不到任务。"; return false; }
                int target = index + direction;
                if (target < 0 || target >= ordered.Count) return false;
                TaskItem moving = ordered[index];
                ordered.RemoveAt(index);
                ordered.Insert(target, moving);
                for (int i = 0; i < ordered.Count; i++) ordered[i].Order = i * 10;
                Data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return false; }
                ok = true;
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        public bool SetPaused(bool paused, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                Data.Paused = paused;
                if (!paused) { ClearSystemPauseLocked(); }
                else if (String.IsNullOrEmpty(Data.PauseReason)) Data.PauseReason = "用户暂停了全部任务。";
                Data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return false; }
                ok = true;
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        public bool RequestStopCurrent(out string error)
        {
            error = "";
            IQueueSession sessionToNotify = null;
            bool ok = false;
            lock (sync)
            {
                RunInstance run = Data.ActiveRun;
                if (run == null) { error = "当前没有运行中的任务。"; return false; }
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                if (run.State == RunStates.Running)
                {
                    run.StopRequested = true;
                    run.WaitingReason = "正在停止，等待终态确认";
                    run.UpdatedUtcTicks = nowTicks;
                    Data.Revision++;
                    if (!PersistLocked()) { error = queueMessage; return false; }
                    sessionToNotify = activeSession;
                    ok = true;
                }
                else if (run.State == RunStates.WaitingRecovery || run.State == RunStates.WaitingRetry)
                {
                    CompleteTerminalLocked(run, FindTaskLocked(run.TaskId), RunStates.Cancelled, "已手动停止（停止已确认）。", now);
                    ok = true;
                }
                else
                {
                    error = run.State == RunStates.Submitting
                        ? "提交请求正在发送，暂不能停止；请等待轮次标识。"
                        : "当前状态不能停止：" + QueueModel.StateLabel(run.State);
                    return false;
                }
            }
            if (sessionToNotify != null)
            {
                try { sessionToNotify.RequestStop(); } catch { }
            }
            FlushOutside();
            Evaluate();
            return ok;
        }

        public bool ResolveActive(string action, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                RunInstance run = Data.ActiveRun;
                if (run == null) { error = "当前没有需要处理的运行。"; return false; }
                if (run.State != RunStates.NeedsAttention) { error = "当前运行不在待人工处理状态。"; return false; }
                DateTimeOffset now = Now;
                TaskItem task = FindTaskLocked(run.TaskId);
                switch (action)
                {
                    case "cancel":
                        CompleteTerminalLocked(run, task, RunStates.Cancelled, "人工处理：本轮已取消。", now);
                        ClearSystemPauseLocked();
                        ok = true;
                        break;
                    case "retry_unsent":
                        if (run.AttentionKind != "unknownSubmit") { error = "只有提交回执不明的任务可以确认未发送并重新排队。"; return false; }
                        run.State = RunStates.Cancelled; run.EndedUtcTicks = QueueTime.NowTicks(now); run.Summary = "回执不明：人工确认未发送，已取消该次提交。";
                        run.WaitingReason = ""; run.AttentionKind = "";
                        store.ArchiveRun(run);
                        Data.ActiveRun = null;
                        if (task != null)
                        {
                            task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                            task.State = TaskStates.Waiting; task.WaitingReason = "";
                            task.DependsSinceTicks = QueueTime.NowTicks(now);
                            if (task.TriggerType == TriggerTypes.At || task.TriggerType == TriggerTypes.Delay) task.DueUtcTicks = QueueTime.NowTicks(now);
                            if (task.TriggerType == TriggerTypes.Daily) task.LastScheduleKey = "";
                            task.UpdatedUtcTicks = QueueTime.NowTicks(now);
                        }
                        ClearSystemPauseLocked();
                        Data.Revision++;
                        if (!PersistLocked()) { error = queueMessage; return false; }
                        ok = true;
                        break;
                    case "continue":
                        if (run.AttentionKind != "quotaManual" && run.AttentionKind != "quotaMax")
                        {
                            error = "当前待处理项不是额度不足，不能选择继续续做。"; return false;
                        }
                        if (task == null) { error = "找不到任务记录。"; return false; }
                        // One manual approval continues this run once; it must not switch on automatic continuation
                        // for future quota stops or for the next run of a daily task.
                        if (run.AttentionKind == "quotaMax") task.MaxContinuations = Math.Max(task.MaxContinuations, run.Continuations + 1);
                        if (run.RecoveryWindowMinutes <= 0 || run.RecoveryResetTicks <= 0)
                        {
                            // Persisted runs from before this field was filled, or a sample without windows at stop time.
                            // Bind the wait to the currently blocking window instead of allowing an immediate resend.
                            SnapshotWindow sw = PickBlockingWindow(sample, now);
                            long clickTicks = QueueTime.NowTicks(now);
                            if (sw != null)
                            {
                                run.RecoveryWindowMinutes = sw.Minutes;
                                run.RecoveryResetTicks = sw.ResetUtcTicks > 0 ? sw.ResetUtcTicks : clickTicks;
                                run.RecoveryBaselineRemaining = Math.Min(sw.Remaining, 99.0);
                            }
                            else
                            {
                                run.RecoveryWindowMinutes = 0; run.RecoveryResetTicks = clickTicks; run.RecoveryBaselineRemaining = 0;
                            }
                        }
                        run.State = RunStates.WaitingRecovery;
                        run.WaitingReason = "等待额度恢复后继续续做";
                        run.AttentionKind = ""; run.EndedUtcTicks = 0;
                        run.UpdatedUtcTicks = QueueTime.NowTicks(now);
                        Data.Revision++;
                        if (!PersistLocked()) { error = queueMessage; return false; }
                        ok = true;
                        break;
                    default:
                        error = "未知的处理操作。";
                        return false;
                }
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        string StartNowBlockReasonLocked(TaskItem task, DateTimeOffset now, long nowTicks)
        {
            var data = Data;
            if (disposed || !store.CanRun) return String.IsNullOrEmpty(store.Problem) ? "队列不可用。" : store.Problem;
            if (data.ActiveRun != null)
                return "当前有未结束的本轮运行（" + data.ActiveRun.TaskName + " · " + QueueModel.StateLabel(data.ActiveRun.State) + "），请先停止或处理。";
            if (data.Paused || data.SystemPause)
                return "队列已暂停" + (String.IsNullOrEmpty(data.PauseReason) ? "，请先恢复队列。" : "：" + data.PauseReason);
            string validation;
            if (!ValidateTask(task, true, out validation)) return validation;
            if (sample == null) return "尚未取得额度样本，无法核对目标与额度。";
            string sampleScope = UsageHistory.ScopeKey(sample);
            if (String.IsNullOrEmpty(sampleScope)) return "当前额度样本缺少账号身份，无法核对目标。";
            if (!String.IsNullOrEmpty(task.ScopeKey) && task.ScopeKey != sampleScope)
                return "任务确认的账号或工作区与当前额度样本不一致，请重新确认任务目标。";
            var sorted = data.Tasks.Where(t => t != null).OrderBy(t => t.Order).ThenBy(t => t.TaskId).ToList();
            if (!String.IsNullOrEmpty(task.DependsOn) && task.TriggerType != TriggerTypes.After)
            {
                string depReason; bool depNext, depAttention; DateTimeOffset depNextAt;
                if (!CheckDependencyLocked(task, sorted, now, out depReason, out depNext, out depNextAt, out depAttention))
                    return depReason;
                if (depAttention) return depReason;
            }
            if (task.TriggerType == TriggerTypes.After)
            {
                if (String.IsNullOrEmpty(task.DependsOn)) return "“上一个任务完成后”需要先选择前置任务。";
                string depReason; bool depNext, depAttention; DateTimeOffset depNextAt;
                if (!CheckDependencyLocked(task, sorted, now, out depReason, out depNext, out depNextAt, out depAttention))
                    return depReason;
                if (depAttention) return depReason;
            }
            GateResult gate = CheckQuotaGateLocked(task, now, sample, sampleScope);
            if (!gate.Ready) return gate.Reason;
            string runtimeReason;
            if (!RuntimeAllowsLocked(out runtimeReason)) return "运行时不可用：" + runtimeReason;
            return "";
        }

        public bool PreviewStartNow(string taskId, out string text)
        {
            text = "";
            lock (sync)
            {
                if (disposed) { text = "队列已关闭。"; return false; }
                TaskItem task = FindTaskLocked(taskId);
                if (task == null) { text = "找不到任务。"; return false; }
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                string block = StartNowBlockReasonLocked(task, now, nowTicks);
                QuotaTargetView target = BuildTargetViewLocked(sample);
                var lines = new List<string>();
                lines.Add("任务：" + task.Name + "（" + task.TaskId + "）");
                lines.Add("原触发方式：" + QueueModel.TriggerLabel(task.TriggerType) + "（“立即运行”不会改写原计划的日期时间设置，只立即派发这一次）");
                lines.Add("目标：" + (target.HasSample ? target.AccountLabel + " · " + target.WorkspaceLabel + " · " + target.PlanLabel : "尚未取得额度样本"));
                lines.Add("目录：" + task.Cwd + " · 权限：" + (task.ReadOnly ? "只读" : "限定目录可写：" + (task.WriteDirs ?? "").Replace("\r", " ").Replace("\n", " ")));
                lines.Add("验收：" + QueueModel.AcceptanceLabel(task.Acceptance));
                lines.Add("额度：" + CurrentSampleText() + "；预留线 " + task.ReservePercent + "%");
                if (String.IsNullOrEmpty(block))
                {
                    lines.Add("队列状态：" + QueueSummaryShortLocked());
                    lines.Add("判定：条件满足，可以立即运行。确认后会在本机创建或续做 Codex 对话并发送已确认的提示词快照。");
                    text = String.Join("\r\n", lines);
                    return true;
                }
                lines.Add("判定：暂不能立即运行：" + block);
                text = String.Join("\r\n", lines);
                return false;
            }
        }

        string CurrentSampleText()
        {
            if (sample == null || sample.Primary == null || sample.Primary.Windows == null) return "无样本";
            return String.Join(" / ", sample.Primary.Windows.Select(w => w.Label + " 剩余 " + WindowLimit.Percent(w.Remaining) +
                (w.Reset.HasValue ? "（" + w.Reset.Value.ToLocalTime().ToString("MM-dd HH:mm") + " 重置）" : "")));
        }

        string QueueSummaryShortLocked()
        {
            var parts = new List<string>();
            parts.Add(Data.Paused || Data.SystemPause ? "队列已暂停" : "队列未暂停");
            int waiting = Data.Tasks.Count(t => t != null && t.Enabled && t.State == TaskStates.Waiting);
            parts.Add("共有 " + waiting + " 个等待任务");
            return String.Join("，", parts);
        }

        public bool StartNow(string taskId, out string error)
        {
            error = "";
            Plan plan = null;
            lock (sync)
            {
                TaskItem task = FindTaskLocked(taskId);
                if (task == null) { error = "找不到任务。"; return false; }
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                string block = StartNowBlockReasonLocked(task, now, nowTicks);
                if (!String.IsNullOrEmpty(block)) { error = block; return false; }
                bool dirty = false;
                string key = "manual:" + nowTicks;
                if (task.TriggerType == TriggerTypes.Daily) key = ComputeScheduleKeyLocked(task, now);
                plan = StartDispatchPlanLocked(task, now, nowTicks, sample, key, ref dirty);
                if (plan == null) { error = String.IsNullOrEmpty(queueMessage) ? "无法派发任务。" : queueMessage; return false; }
                if (dirty)
                {
                    Data.Revision++;
                    if (!PersistLocked())
                    {
                        plan = null; workerBusy = false; workerRunId = null; error = queueMessage; return false;
                    }
                }
            }
            FlushOutside();
            if (plan != null) StartWorker(plan);
            return true;
        }

        public bool RerunTask(string taskId, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                TaskItem task = FindTaskLocked(taskId);
                if (task == null) { error = "找不到任务。"; return false; }
                if (Data.ActiveRun != null && Data.ActiveRun.TaskId == taskId) { error = "任务正在执行中。"; return false; }
                if (!task.Enabled) { error = "请先确认启用任务，再重新运行。"; return false; }
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                string newReset = null; double newBaseline = 0;
                if (task.TriggerType == TriggerTypes.Recovery)
                {
                    if (sample == null || sample.Primary == null || sample.Primary.Windows == null)
                    {
                        error = "尚未取得额度样本，无法重设计恢复基准。"; return false;
                    }
                    var matches = sample.Primary.Windows.Where(w => w.Minutes == task.RecoveryWindowMinutes).ToList();
                    if (matches.Count != 1 || !matches[0].Reset.HasValue || !matches[0].Remaining.HasValue)
                    {
                        error = "当前额度样本缺少所选周期的重置时间，无法重新运行。"; return false;
                    }
                    long reset = matches[0].Reset.Value.UtcDateTime.Ticks;
                    double baseline = Math.Min(matches[0].Remaining.Value, 99.0);
                    string rsn; DateTimeOffset nx; bool hn, wr, miss;
                    bool already = CheckRecoveryEvidenceLocked(task.RecoveryWindowMinutes, reset, baseline, now, sample, out rsn, out nx, out hn, out wr, out miss);
                    if (already) reset += TimeSpan.FromMinutes(task.RecoveryWindowMinutes).Ticks;
                    task.RecoveryResetUtcTicks = reset; task.RecoveryRemaining = baseline;
                    newBaseline = baseline; newReset = reset.ToString(CultureInfo.InvariantCulture);
                }
                task.State = TaskStates.Waiting; task.WaitingReason = ""; task.ReviewPending = false;
                task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                task.LastRunId = ""; task.LastRunState = ""; task.LastFinishedUtcTicks = 0; task.LastSuccessUtcTicks = 0;
                task.LastSummary = ""; task.LastErrorCode = "";
                task.DependsSinceTicks = nowTicks;
                if (task.TriggerType == TriggerTypes.At || task.TriggerType == TriggerTypes.Delay)
                {
                    task.DueUtcTicks = nowTicks; task.LatestStartUtcTicks = 0;
                    task.DependsSinceTicks = nowTicks;
                }
                else if (task.TriggerType == TriggerTypes.Daily)
                {
                    task.LastScheduleKey = "";
                }
                task.UpdatedUtcTicks = nowTicks;
                Data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return false; }
                ok = true;
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        public bool ApproveTaskReview(string taskId, bool approve, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                TaskItem task = FindTaskLocked(taskId);
                if (task == null) { error = "找不到任务。"; return false; }
                if (task.State != TaskStates.NeedsAttention || !task.ReviewPending)
                {
                    error = "当前任务没有等待复核的验收结果。"; return false;
                }
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                bool repeatable = task.TriggerType == TriggerTypes.Daily && task.Enabled;
                if (approve)
                {
                    task.LastRunState = RunStates.Succeeded;
                    task.LastSuccessUtcTicks = nowTicks; task.LastFinishedUtcTicks = nowTicks;
                    task.State = repeatable ? TaskStates.Waiting : TaskStates.Succeeded;
                    task.LastSummary = (task.LastSummary ?? "") + "（人工复核通过）";
                    if (task.LastRunId.Length > 0)
                        store.UpdateRunRecord(task.LastRunId, delegate(RunInstance r)
                        {
                            r.State = RunStates.Succeeded; r.WaitingReason = ""; r.AttentionKind = "";
                            if (r.EndedUtcTicks <= 0) r.EndedUtcTicks = nowTicks;
                            r.Summary = QueueTime.Truncate((r.Summary ?? "") + "（人工复核通过）", 800);
                            if (r.StopRequested) r.StopRequested = false;
                        });
                }
                else
                {
                    task.LastRunState = RunStates.Failed; task.LastFinishedUtcTicks = nowTicks;
                    task.State = repeatable ? TaskStates.Waiting : TaskStates.Failed;
                    task.LastSummary = (task.LastSummary ?? "") + "（人工复核未通过）";
                    if (task.LastRunId.Length > 0)
                        store.UpdateRunRecord(task.LastRunId, delegate(RunInstance r)
                        {
                            r.State = RunStates.Failed; r.WaitingReason = ""; r.AttentionKind = "";
                            if (r.EndedUtcTicks <= 0) r.EndedUtcTicks = nowTicks;
                            r.Summary = QueueTime.Truncate((r.Summary ?? "") + "（人工复核未通过）", 800);
                        });
                }
                task.ReviewPending = false;
                task.WaitingReason = repeatable ? "等待下次计划" : "";
                task.UpdatedUtcTicks = nowTicks;
                Data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return false; }
                ok = true;
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        public bool ResetTaskToDraft(string taskId, out string error)
        {
            error = "";
            bool ok = false;
            lock (sync)
            {
                TaskItem task = FindTaskLocked(taskId);
                if (task == null) { error = "找不到任务。"; return false; }
                if (Data.ActiveRun != null && Data.ActiveRun.TaskId == taskId) { error = "任务正在执行中，请先处理本轮运行。"; return false; }
                task.Enabled = false; task.State = TaskStates.Draft; task.WaitingReason = ""; task.ReviewPending = false;
                task.CurrentRunId = ""; task.CurrentScheduleKey = "";
                task.UpdatedUtcTicks = QueueTime.NowTicks(Now);
                Data.Revision++;
                if (!PersistLocked()) { error = queueMessage; return false; }
                ok = true;
            }
            if (ok) { FlushOutside(); Evaluate(); }
            return ok;
        }

        // ------------------------------------------------------------------ simulation / metadata queries

        public bool PreviewTask(TaskItem input, out string text)
        {
            text = "";
            var lines = new List<string>();
            lock (sync)
            {
                DateTimeOffset now = Now;
                long nowTicks = QueueTime.NowTicks(now);
                QuotaData currentSample = sample;
                TaskItem task = input == null ? new TaskItem() : input.Clone();
                bool forEnable = ValidateTask(task, true, out text);
                if (!forEnable)
                {
                    text = "配置尚未通过校验：" + text + "\r\n（先修正以上问题，再模拟下一次判定。）";
                    return false;
                }
                var sorted = Data.Tasks.Where(t => t != null && t.TaskId != task.TaskId).Select(t => t.Clone()).ToList();
                task.Enabled = true; task.State = TaskStates.Waiting;
                bool isNew = Data.Tasks.All(t => t == null || t.TaskId != task.TaskId || t.Enabled == false);
                if (isNew || task.State == TaskStates.Draft) task.DependsSinceTicks = nowTicks;
                if (task.DependsSinceTicks <= 0) task.DependsSinceTicks = nowTicks;
                sorted.Add(task);
                lines.Add("模拟时间：" + now.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "（仅本地计算，不写队列、不发送消息）");
                lines.Add("触发方式：" + QueueModel.TriggerLabel(task.TriggerType) + (task.TriggerType == TriggerTypes.After ? " → " + DependsNameLocked(task.DependsOn) : ""));
                if (task.TriggerType == TriggerTypes.Recovery)
                {
                    if (currentSample == null || currentSample.Primary == null || currentSample.Primary.Windows == null)
                    {
                        lines.Add("判定结果：暂不启动：尚未取得额度样本。");
                        text = String.Join("\r\n", lines); return false;
                    }
                    var matches = currentSample.Primary.Windows.Where(w => w.Minutes == task.RecoveryWindowMinutes).ToList();
                    if (matches.Count != 1 || !matches[0].Reset.HasValue || !matches[0].Remaining.HasValue)
                    {
                        lines.Add("判定结果：暂不启动：找不到所选额度周期的重置时间或余量。");
                        text = String.Join("\r\n", lines); return false;
                    }
                    long reset = matches[0].Reset.Value.UtcDateTime.Ticks;
                    double baseline = Math.Min(matches[0].Remaining.Value, 99.0);
                    string er; DateTimeOffset en; bool ehn, ewr, em;
                    bool already = CheckRecoveryEvidenceLocked(task.RecoveryWindowMinutes, reset, baseline, now, currentSample, out er, out en, out ehn, out ewr, out em);
                    if (already)
                    {
                        if (task.RecoveryNextCycle)
                        {
                            reset += TimeSpan.FromMinutes(task.RecoveryWindowMinutes).Ticks;
                            lines.Add("当前所选周期已恢复：按“预约下一次”处理，基准重置时间推迟一个周期。");
                        }
                        else
                        {
                            lines.Add("当前所选周期已经恢复出新额度：确认启用时会被要求改选“现在运行”或“预约下一次恢复”。");
                            lines.Add("判定结果：需要重新选择触发方式（不会悄悄跨周期）。");
                            text = String.Join("\r\n", lines); return false;
                        }
                    }
                    task.RecoveryResetUtcTicks = reset; task.RecoveryRemaining = baseline;
                }
                bool wantRefresh = false, dirty = false;
                TaskEval ev = EvaluateTaskConditionLocked(task, now, nowTicks, currentSample, currentSample == null ? null : UsageHistory.ScopeKey(currentSample), sorted, ref wantRefresh, ref dirty);
                QuotaTargetView tv = BuildTargetViewLocked(currentSample);
                lines.Add("目标：" + (tv.HasSample ? tv.AccountLabel + " · " + tv.WorkspaceLabel + " · " + tv.PlanLabel : "尚未取得额度样本"));
                lines.Add("额度：" + (currentSample == null ? "无样本" :
                    "短/长周期 " + QuotaModelText(currentSample) + "；预留线 " + task.ReservePercent + "%") +
                    (currentSample != null && currentSample.Fetched != null ? "；样本时间 " + currentSample.Fetched.ToLocalTime().ToString("HH:mm:ss") : ""));
                if (task.TriggerType == TriggerTypes.Daily)
                    lines.Add("时区：" + (String.IsNullOrWhiteSpace(task.TimeZoneId) ? TimeZoneInfo.Local.Id : task.TimeZoneId) +
                        "；每日 " + task.DailyTime + (String.IsNullOrWhiteSpace(task.LatestStartLocal) ? "" : "；最晚开始 " + task.LatestStartLocal));
                if (task.TriggerType == TriggerTypes.Recovery)
                    lines.Add("恢复基准：重置 " + QueueTime.LocalLabel(task.RecoveryResetUtcTicks, "MM-dd HH:mm") + "；基准余量 " +
                        task.RecoveryRemaining.ToString("0.#", CultureInfo.InvariantCulture) + "%");
                var summary = GetSummary();
                if (summary.Paused) lines.Add("队列状态：已暂停（" + (String.IsNullOrEmpty(summary.PauseReason) ? "用户暂停" : summary.PauseReason) + "），解除前不会派发。");
                else if (summary.Running > 0) lines.Add("队列状态：有任务占用执行位（" + summary.ActiveTaskName + " · " + QueueModel.StateLabel(summary.ActiveState) + "），需等其结束。");
                if (ev.NeedsAttention)
                    lines.Add("判定结果：任务会转为待人工处理：" + ev.Reason);
                else if (ev.Ready)
                    lines.Add("判定结果：条件满足，若队列空闲、未暂停且运行时可用，下一次检查将启动一项。");
                else
                    lines.Add("判定结果：暂不启动：" + ev.Reason +
                        (ev.HasNext ? "；预计复查 " + ev.Next.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : "") +
                        (wantRefresh ? "（会请求刷新额度）" : ""));
                text = String.Join("\r\n", lines);
                return !ev.NeedsAttention;
            }
        }

        string DependsNameLocked(string taskId)
        {
            TaskItem dep = FindTaskLocked(taskId);
            return dep == null ? taskId : "「" + dep.Name + "」";
        }

        static string QuotaModelText(QuotaData data)
        {
            if (data == null || data.Primary == null || data.Primary.Windows == null) return "无";
            return String.Join(" / ", data.Primary.Windows.Select(w => w.Label + " " + WindowLimit.Percent(w.Remaining) +
                (w.Reset.HasValue ? "（" + w.Reset.Value.ToLocalTime().ToString("MM-dd HH:mm") + " 重置）" : "")));
        }

        public void QueryThreads(string cwd, Action<List<ThreadChoice>, string> done)
        {
            IQueueGateway gw;
            lock (sync) { gw = MetadataGatewayLocked(); }
            if (gw == null) { if (done != null) done(new List<ThreadChoice>(), "未配置本机 Codex 线程客户端。"); return; }
            Task.Run(delegate
            {
                try
                {
                    string err;
                    List<ThreadChoice> list = gw.ListThreads(cwd, out err);
                    if (done != null) done(list ?? new List<ThreadChoice>(), err ?? "");
                }
                catch (Exception ex) { if (done != null) done(new List<ThreadChoice>(), QueueModel.MaskText(SafeMessage(ex), 200)); }
            });
        }

        public void InspectThreadAsync(string threadId, Action<ThreadTargetInfo, string> done)
        {
            IQueueGateway gw;
            lock (sync) { gw = MetadataGatewayLocked(); }
            if (gw == null) { if (done != null) done(null, "未配置本机 Codex 线程客户端。"); return; }
            Task.Run(delegate
            {
                try
                {
                    ThreadTargetInfo info = gw.Inspect(threadId);
                    if (done != null) done(info, "");
                }
                catch (Exception ex) { if (done != null) done(null, QueueModel.MaskText(SafeMessage(ex), 200)); }
            });
        }

        public void ProbeRuntimeAsync(Action<RuntimeProbeInfo> done)
        {
            IQueueGateway gw;
            lock (sync) { gw = MetadataGatewayLocked(); }
            RuntimeProbeInfo info;
            if (gw == null) info = new RuntimeProbeInfo { Available = false, Reason = "未配置本机 Codex 线程客户端。", ProbedAt = Now };
            else
            {
                try { info = gw.Probe() ?? new RuntimeProbeInfo { Available = false, Reason = "探测没有返回结果。", ProbedAt = Now }; }
                catch (Exception ex) { info = new RuntimeProbeInfo { Available = false, Reason = QueueModel.MaskText(SafeMessage(ex), 200), ProbedAt = Now }; }
            }
            lock (sync)
            {
                runtimeInfo = info;
                if (info.Available) { runtimeBlockReason = ""; runtimeBlockUntil = DateTimeOffset.MinValue; }
                else { runtimeBlockReason = info.Reason; runtimeBlockUntil = Now.AddMinutes(SettingsProbeMinutes); }
            }
            if (done != null) done(info);
        }

        const int SettingsProbeMinutes = 5;

        public RuntimeProbeInfo CachedRuntimeInfo
        {
            get { lock (sync) { return runtimeInfo; } }
        }

        // ------------------------------------------------------------------ lifecycle

        public void Shutdown()
        {
            IQueueSession toAbort = null;
            lock (sync)
            {
                if (disposed) return;
                disposed = true;
                toAbort = activeSession;
            }
            if (toAbort != null) { try { toAbort.Abort(); } catch { } }
            lock (sync)
            {
                if (metadataGateway != null) { try { metadataGateway.Dispose(); } catch { } metadataGateway = null; }
                try { store.Dispose(); } catch { }
            }
        }

        public void Dispose() { Shutdown(); }
    }
}
