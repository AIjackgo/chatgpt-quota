using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace ChatGPTQuota
{
    // Real end-to-end verification harness: production QueueEngine + QueueStore + CodexQueueGateway
    // against the locally installed Codex app-server. Uses a dedicated queue folder and empty test cwd.
    sealed class RealE2E
    {
        static int failures = 0;
        static readonly List<string> evidence = new List<string>();

        static void Log(string text)
        {
            string line = DateTimeOffset.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + text;
            Console.WriteLine(line);
            evidence.Add(line);
        }

        static void Check(bool condition, string name, string detail = "")
        {
            if (condition) Log("PASS " + name);
            else { failures++; Log("FAIL " + name + (String.IsNullOrEmpty(detail) ? "" : " :: " + detail)); }
        }

        static string BuildTaskPrompt(string reply)
        {
            return "这是一次本地自动化任务中心的端到端验证。请只回复下面这三个字/文字，不要调用任何工具、不要读取或修改任何文件、不要提问：\r\n" + reply;
        }

        static TaskItem BuildTask(string cwd, string name, string prompt, long dueTicks)
        {
            return new TaskItem
            {
                Name = name, Prompt = prompt, Cwd = cwd, ThreadMode = "new", ThreadId = "", ThreadTitle = "", BaselineTurnId = "",
                Criteria = "只回复指定文本；不调用工具；不修改任何文件。", Acceptance = "auto",
                Artifacts = new List<string>(), ReadOnly = true, WriteDirs = "",
                TriggerType = TriggerTypes.At, DueUtcTicks = dueTicks, DelayMinutes = 1, TimeZoneId = "UTC", DailyTime = "02:40",
                LatestStartLocal = "", LatestStartUtcTicks = 0, DependsOn = "", DependsSinceTicks = 0,
                ReservePercent = 0, MaxRetries = 2, AutoContinue = false, MaxContinuations = 1,
                RecoveryNextCycle = false, RecoveryWindowMinutes = 0
            };
        }

        static string Describe(QueueTaskView v)
        {
            if (v == null) return "no view";
            string s = "task=" + v.Task.TaskId + " state=" + v.Task.State + " display=" + v.DisplayState + " enabled=" + v.Task.Enabled;
            if (v.ActiveRun != null)
                s += " run=" + v.ActiveRun.RunId + "/" + v.ActiveRun.State + " attempt=" + v.ActiveRun.Attempt +
                    " thread=" + ShortId(v.ActiveRun.ThreadId) + " turn=" + ShortId(v.ActiveRun.TurnId) +
                    " continuations=" + v.ActiveRun.Continuations + " events=" + (v.ActiveRun.EventLog == null ? 0 : v.ActiveRun.EventLog.Count);
            if (!String.IsNullOrEmpty(v.WaitingReason)) s += " reason=" + QueueTime.Truncate(v.WaitingReason, 160);
            if (!String.IsNullOrEmpty(v.Task.LastSummary)) s += " last=" + QueueTime.Truncate(v.Task.LastSummary, 160);
            return s;
        }

        static string ShortId(string id)
        {
            if (String.IsNullOrEmpty(id)) return "none";
            return id.Length <= 12 ? id : id.Substring(0, 8) + "..." + id.Substring(id.Length - 4);
        }

        static QuotaData ReadQuota(string codexPath)
        {
            return Codex.Read(codexPath, null, delegate(Identity id) { }, CancellationToken.None);
        }

        static string QuotaSummary(QuotaData data)
        {
            if (data == null) return "no sample";
            var sb = new StringBuilder();
            sb.Append("plan=" + (data.Account == null ? "unknown" : data.Account.Plan) + " fetched=" + data.Fetched.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            if (data.Primary != null && data.Primary.Windows != null)
                foreach (WindowLimit w in data.Primary.Windows)
                    sb.Append(" | " + w.Label + " used=" + w.Used + " reset=" + (w.Reset.HasValue ? w.Reset.Value.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : "none"));
            return sb.ToString();
        }

        static bool IsTerminal(QueueTaskView v)
        {
            if (v == null) return false;
            if (v.ActiveRun != null && v.ActiveRun.State == RunStates.NeedsAttention) return true;
            if (v.ActiveRun != null) return false;
            return v.Task.State == TaskStates.Succeeded || v.Task.State == TaskStates.Failed || v.Task.State == TaskStates.Cancelled ||
                v.Task.State == TaskStates.NeedsAttention;
        }

        static bool Drive(QueueEngine engine, string codexPath, string taskId, int timeoutSeconds, ref QuotaData sample, ref DateTime lastQuotaRead,
            out QueueTaskView finalView)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            string previous = "";
            while (DateTime.UtcNow < deadline)
            {
                QueueTaskView v = engine.GetView(taskId);
                string description = Describe(v);
                if (description != previous) { Log("STATE " + description); previous = description; }
                if (IsTerminal(v)) { finalView = v; return true; }
                bool activeUseful = v != null && v.ActiveRun != null &&
                    (v.ActiveRun.State == RunStates.Submitting || v.ActiveRun.State == RunStates.Running ||
                     v.ActiveRun.State == RunStates.WaitingRetry || v.ActiveRun.State == RunStates.WaitingRecovery);
                bool quotaOld = sample == null || (DateTimeOffset.Now - sample.Fetched).TotalSeconds > 25;
                if (quotaOld && !activeUseful)
                {
                    try
                    {
                        QuotaData fresh = ReadQuota(codexPath);
                        if (fresh != null)
                        {
                            engine.ProvideQuota(fresh); sample = fresh; lastQuotaRead = DateTime.Now;
                            Log("QUOTA " + QuotaSummary(fresh));
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("QUOTA_READ_FAIL " + ex.GetType().Name + ": " + QueueTime.Truncate(ex.Message ?? "", 200));
                    }
                }
                engine.Evaluate();
                Thread.Sleep(700);
            }
            finalView = engine.GetView(taskId);
            return false;
        }

        static int Main(string[] args)
        {
            string codexPath = null, baseDir = null;
            int timeoutSeconds = 240;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--codex" && i + 1 < args.Length) codexPath = args[++i];
                else if (args[i] == "--base" && i + 1 < args.Length) baseDir = args[++i];
                else if (args[i] == "--timeout" && i + 1 < args.Length) Int32.TryParse(args[++i], out timeoutSeconds);
            }
            if (String.IsNullOrEmpty(codexPath) || !File.Exists(codexPath)) { Console.WriteLine("codex executable not found: " + codexPath); return 2; }
            if (String.IsNullOrEmpty(baseDir)) { Console.WriteLine("--base directory is required"); return 2; }
            baseDir = Path.GetFullPath(baseDir);
            string cwdDir = Path.Combine(baseDir, "cwd");
            string queueDir = Path.Combine(baseDir, "queue");
            Directory.CreateDirectory(baseDir);
            if (Directory.Exists(cwdDir) && Directory.GetFileSystemEntries(cwdDir).Length > 0)
            {
                Console.WriteLine("test cwd is not empty: " + cwdDir); return 2;
            }
            Directory.CreateDirectory(cwdDir);
            if (!Directory.Exists(queueDir)) Directory.CreateDirectory(queueDir);
            Log("BASE " + baseDir);
            Log("CWD " + cwdDir);
            Log("CODEX " + codexPath);
            Log("CWD_EMPTY_BEFORE " + (Directory.GetFileSystemEntries(cwdDir).Length == 0));

            QueueStore store = null;
            QueueEngine engine = null;
            try
            {
                store = new QueueStore(queueDir, false);
                if (!store.CanRun) throw new InvalidOperationException("queue store unavailable: " + store.Problem);
                engine = new QueueEngine(store, new SystemQueueClock(), delegate { return new CodexQueueGateway(codexPath, null); }, false, false);
                engine.Notify += delegate(string title, string text) { Log("NOTIFY " + title + " | " + text); };

                QuotaData sample = null;
                DateTime lastQuotaRead = DateTime.MinValue;
                // Read account/quota through the production quota channel; no secrets are printed.
                sample = ReadQuota(codexPath);
                if (sample == null) throw new InvalidOperationException("quota read returned null");
                Log("QUOTA_INITIAL " + QuotaSummary(sample));
                engine.ProvideQuota(sample);

                // Probe runtime via the same gateway type used for dispatch.
                var probeGateway = new CodexQueueGateway(codexPath, null);
                RuntimeProbeInfo probe = probeGateway.Probe();
                Check(probe.Available, "real runtime probe available", probe.Reason + " " + probe.Version);
                Log("PROBE " + probe.Version + " / " + probe.Detail);
                probeGateway.Dispose();

                // ---------------- Scenario A: new thread + real turn + auto acceptance + archive ----------------
                TaskItem taskA = BuildTask(cwdDir, "E2E 新建对话验证", BuildTaskPrompt("通过"), QueueTime.NowTicks(DateTimeOffset.UtcNow) + TimeSpan.FromSeconds(4).Ticks);
                string error;
                Check(engine.SaveTask(taskA, out error), "scenario A task saves", error);
                Check(engine.ConfirmEnable(taskA.TaskId, out error), "scenario A task confirms and enables", error);
                QueueTaskView viewA;
                bool doneA = Drive(engine, codexPath, taskA.TaskId, timeoutSeconds, ref sample, ref lastQuotaRead, out viewA);
                Check(doneA && viewA != null && viewA.Task.State == TaskStates.Succeeded, "scenario A completes with success", Describe(viewA));
                string threadA = "", turnA = "";
                List<RunInstance> runsA = store.LoadRuns();
                RunInstance runA = runsA.FirstOrDefault(r => r.TaskId == taskA.TaskId);
                if (runA != null) { threadA = runA.ThreadId ?? ""; turnA = runA.TurnId ?? ""; }
                Check(runA != null && runA.State == RunStates.Succeeded && !String.IsNullOrEmpty(threadA) && !String.IsNullOrEmpty(turnA),
                    "scenario A archived run records thread and turn ids", runA == null ? "no run" : "thread=" + ShortId(threadA) + " turn=" + ShortId(turnA) + " state=" + runA.State);
                Log("EVIDENCE_A run=" + (runA == null ? "" : runA.RunId) + " thread=" + threadA + " turn=" + turnA +
                    " events=" + (runA == null || runA.EventLog == null ? 0 : runA.EventLog.Count));
                if (!String.IsNullOrEmpty(threadA))
                {
                    ThreadTargetInfo inspect;
                    List<ThreadChoice> listed;
                    string listError;
                    using (var verifyGateway = new CodexQueueGateway(codexPath, null))
                    {
                        inspect = verifyGateway.Inspect(threadA);
                        listed = verifyGateway.ListThreads(cwdDir, out listError);
                    }
                    Check(inspect != null && inspect.Exists && !inspect.Archived && QueueTime.SamePath(inspect.Cwd, cwdDir),
                        "scenario A real thread exists in dedicated cwd", inspect == null ? "null" : "exists=" + inspect.Exists + " archived=" + inspect.Archived + " cwd=" + inspect.Cwd);
                    Check(listed != null && listed.Any(c => c != null && c.Id == threadA),
                        "scenario A real thread list finds dedicated thread", "count=" + (listed == null ? 0 : listed.Count) + " error=" + listError);
                    Check(inspect != null && inspect.LastTurnId == turnA, "scenario A real thread last turn matches archived turn",
                        inspect == null ? "" : "last=" + ShortId(inspect.LastTurnId) + " archived=" + ShortId(turnA));
                    Check(inspect != null && !inspect.Busy, "scenario A real thread is idle after completion");
                    // ---------------- Scenario B: resume dedicated thread and run one more turn ----------------
                    if (inspect != null && inspect.Exists && !inspect.Archived && !inspect.Busy && !String.IsNullOrEmpty(inspect.LastTurnId))
                    {
                        QuotaData beforeB = ReadQuota(codexPath);
                        engine.ProvideQuota(beforeB); sample = beforeB; lastQuotaRead = DateTime.Now;
                        Log("QUOTA_BEFORE_B " + QuotaSummary(beforeB));
                        TaskItem taskB = BuildTask(cwdDir, "E2E 原对话续做验证", BuildTaskPrompt("续做通过"), QueueTime.NowTicks(DateTimeOffset.UtcNow) + TimeSpan.FromSeconds(4).Ticks);
                        taskB.ThreadMode = "existing"; taskB.ThreadId = threadA; taskB.ThreadTitle = String.IsNullOrEmpty(inspect.Title) ? "E2E 测试对话" : inspect.Title;
                        taskB.BaselineTurnId = inspect.LastTurnId;
                        Check(engine.SaveTask(taskB, out error), "scenario B existing-thread task saves", error);
                        Check(engine.ConfirmEnable(taskB.TaskId, out error), "scenario B existing-thread task confirms and enables", error);
                        QueueTaskView viewB;
                        bool doneB = Drive(engine, codexPath, taskB.TaskId, timeoutSeconds, ref sample, ref lastQuotaRead, out viewB);
                        Check(doneB && viewB != null && viewB.Task.State == TaskStates.Succeeded, "scenario B existing-thread turn completes with success", Describe(viewB));
                        RunInstance runB = store.LoadRuns().FirstOrDefault(r => r.TaskId == taskB.TaskId);
                        Check(runB != null && runB.State == RunStates.Succeeded && runB.ThreadId == threadA && !String.IsNullOrEmpty(runB.TurnId) && runB.TurnId != turnA,
                            "scenario B uses same real thread with a new turn id", runB == null ? "no run" : "thread=" + ShortId(runB.ThreadId) + " turn=" + ShortId(runB.TurnId));
                        Log("EVIDENCE_B run=" + (runB == null ? "" : runB.RunId) + " thread=" + (runB == null ? "" : runB.ThreadId) + " turn=" + (runB == null ? "" : runB.TurnId));
                        using (var verifyGateway2 = new CodexQueueGateway(codexPath, null))
                        {
                            ThreadTargetInfo inspect2 = verifyGateway2.Inspect(threadA);
                            Check(inspect2 != null && inspect2.Exists && inspect2.LastTurnId == (runB == null ? "" : runB.TurnId),
                                "scenario B real thread last turn updated without duplicate thread",
                                inspect2 == null ? "" : "last=" + ShortId(inspect2.LastTurnId) + " expected=" + ShortId(runB == null ? "" : runB.TurnId));
                        }
                    }
                    else
                    {
                        Check(false, "scenario B preconditions (idle verified thread)", inspect == null ? "no inspect" : "busy=" + inspect.Busy + " last=" + ShortId(inspect.LastTurnId));
                    }
                }
                // ---------------- Scenario C: real turn/interrupt on a fresh thread ----------------
                {
                    QuotaData beforeC = ReadQuota(codexPath);
                    engine.ProvideQuota(beforeC); sample = beforeC; lastQuotaRead = DateTime.Now;
                    Log("QUOTA_BEFORE_C " + QuotaSummary(beforeC));
                    string longPrompt = "请从数字 1 开始逐个列出到数字 400，每个数字单独占一行，并在每行后面用一句话说明这个数字的一个特点。不要调用任何工具，不要修改文件。";
                    TaskItem taskC = BuildTask(cwdDir, "E2E 停止请求验证", longPrompt, QueueTime.NowTicks(DateTimeOffset.UtcNow) + TimeSpan.FromSeconds(4).Ticks);
                    string errorC;
                    Check(engine.SaveTask(taskC, out errorC), "scenario C task saves", errorC);
                    Check(engine.ConfirmEnable(taskC.TaskId, out errorC), "scenario C task confirms and enables", errorC);
                    bool sawRunning = false, terminalBeforeStop = false;
                    string prevC = "";
                    DateTime stopDeadline = DateTime.UtcNow.AddSeconds(60);
                    QueueTaskView viewC = null;
                    while (DateTime.UtcNow < stopDeadline)
                    {
                        viewC = engine.GetView(taskC.TaskId);
                        string descC = Describe(viewC);
                        if (descC != prevC) { Log("STATE " + descC); prevC = descC; }
                        if (viewC != null && viewC.ActiveRun != null && viewC.ActiveRun.State == RunStates.Running && !String.IsNullOrEmpty(viewC.ActiveRun.TurnId))
                        {
                            sawRunning = true; break;
                        }
                        if (IsTerminal(viewC)) { terminalBeforeStop = true; break; }
                        engine.Evaluate();
                        Thread.Sleep(400);
                    }
                    Check(sawRunning && !terminalBeforeStop, "scenario C reaches a running real turn before stop");
                    if (sawRunning)
                    {
                        Thread.Sleep(600);
                        string stopError;
                        bool accepted = engine.RequestStopCurrent(out stopError);
                        Check(accepted, "scenario C stop request is accepted", stopError);
                        if (accepted)
                        {
                            QueueTaskView doneC;
                            bool okC = Drive(engine, codexPath, taskC.TaskId, 60, ref sample, ref lastQuotaRead, out doneC);
                            Check(okC && doneC != null && doneC.Task.State == TaskStates.Cancelled,
                                "scenario C interrupted real turn ends cancelled with confirmed stop", Describe(doneC));
                            RunInstance runC = store.LoadRuns().FirstOrDefault(r => r.TaskId == taskC.TaskId);
                            Check(runC != null && runC.State == RunStates.Cancelled && !String.IsNullOrEmpty(runC.TurnId) && (runC.Summary ?? "").Contains("停止"),
                                "scenario C cancelled run is archived with stop result",
                                runC == null ? "no run" : "state=" + runC.State + " summary=" + QueueTime.Truncate(runC.Summary ?? "", 80) + " turn=" + ShortId(runC.TurnId));
                            Log("EVIDENCE_C run=" + (runC == null ? "" : runC.RunId) + " thread=" + (runC == null ? "" : runC.ThreadId) + " turn=" + (runC == null ? "" : runC.TurnId) +
                                " state=" + (runC == null ? "" : runC.State));
                        }
                    }
                }

                // ---------------- Scenario D: real workspace write and artifact verification ----------------
                string writeCwd = Path.Combine(baseDir, "write-cwd");
                if (Directory.Exists(writeCwd) && Directory.GetFileSystemEntries(writeCwd).Length > 0)
                    throw new InvalidOperationException("write test cwd is not empty: " + writeCwd);
                if (!Directory.Exists(writeCwd)) Directory.CreateDirectory(writeCwd);
                {
                    QuotaData beforeD = ReadQuota(codexPath);
                    engine.ProvideQuota(beforeD); sample = beforeD; lastQuotaRead = DateTime.Now;
                    Log("QUOTA_BEFORE_D " + QuotaSummary(beforeD));
                    TaskItem taskD = BuildTask(writeCwd, "E2E 交付物写入验证",
                        "请在当前工作目录创建文件 result.txt，文件内容只写入一行：e2e-artifact-ok。不要创建或修改其他文件。完成后只回复：已创建。",
                        QueueTime.NowTicks(DateTimeOffset.UtcNow) + TimeSpan.FromSeconds(4).Ticks);
                    taskD.ReadOnly = false; taskD.WriteDirs = writeCwd; taskD.Acceptance = "artifacts";
                    taskD.Artifacts = new List<string> { "result.txt" };
                    string errorD;
                    Check(engine.SaveTask(taskD, out errorD), "scenario D write task saves", errorD);
                    Check(engine.ConfirmEnable(taskD.TaskId, out errorD), "scenario D write task confirms and enables", errorD);
                    QueueTaskView doneD;
                    bool okD = Drive(engine, codexPath, taskD.TaskId, 120, ref sample, ref lastQuotaRead, out doneD);
                    Check(okD && doneD != null && doneD.Task.State == TaskStates.Succeeded, "scenario D workspace write with artifact succeeds", Describe(doneD));
                    string artifactPath = Path.Combine(writeCwd, "result.txt");
                    string artifactText = File.Exists(artifactPath) ? File.ReadAllText(artifactPath).Trim() : "";
                    Check(artifactText == "e2e-artifact-ok", "scenario D real artifact exists with expected content", "text=" + QueueTime.Truncate(artifactText, 80));
                    RunInstance runD = store.LoadRuns().FirstOrDefault(r => r.TaskId == taskD.TaskId);
                    Check(runD != null && runD.State == RunStates.Succeeded && !String.IsNullOrEmpty(runD.ThreadId) && !String.IsNullOrEmpty(runD.TurnId),
                        "scenario D write run archived succeeded");
                    Log("EVIDENCE_D run=" + (runD == null ? "" : runD.RunId) + " thread=" + (runD == null ? "" : runD.ThreadId) + " turn=" + (runD == null ? "" : runD.TurnId) +
                        " artifact=" + artifactPath + " text=" + artifactText);
                }
                Check(Directory.GetFileSystemEntries(cwdDir).Length == 0, "dedicated test cwd remains empty (no files created)",
                    "entries=" + Directory.GetFileSystemEntries(cwdDir).Length);
                Log("CWD_EMPTY_AFTER " + (Directory.GetFileSystemEntries(cwdDir).Length == 0));

                Log(failures == 0 ? "REAL E2E OK" : "REAL E2E FAILED: " + failures);
                return failures == 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Log("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                return 3;
            }
            finally
            {
                try { if (engine != null) engine.Shutdown(); } catch { }
                try { if (store != null) store.Dispose(); } catch { }
                try
                {
                    var payload = new Dictionary<string, object>
                    {
                        { "timestamp", DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture) },
                        { "baseDir", baseDir },
                        { "cwdDir", cwdDir },
                        { "queueDir", queueDir },
                        { "failures", failures },
                        { "lines", evidence },
                        { "cwdEmptyAfter", !Directory.Exists(cwdDir) || Directory.GetFileSystemEntries(cwdDir).Length == 0 }
                    };
                    var ser = new JavaScriptSerializer();
                    File.WriteAllText(Path.Combine(baseDir, "evidence.json"), ser.Serialize(payload), new UTF8Encoding(false));
                }
                catch (Exception ex) { Console.WriteLine("EVIDENCE_WRITE_FAIL " + ex.Message); }
            }
        }
    }
}
