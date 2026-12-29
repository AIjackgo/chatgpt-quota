using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace ChatGPTQuota
{
    public static class TaskStates
    {
        public const string Draft = "Draft", Waiting = "Waiting", NeedsAttention = "NeedsAttention",
            Succeeded = "Succeeded", Failed = "Failed", Cancelled = "Cancelled";
    }

    public static class RunStates
    {
        public const string Submitting = "Submitting", Running = "Running", WaitingRetry = "WaitingRetry",
            WaitingRecovery = "WaitingRecovery", NeedsAttention = "NeedsAttention",
            Succeeded = "Succeeded", Failed = "Failed", Cancelled = "Cancelled";
    }

    public static class TriggerTypes
    {
        public const string Recovery = "recovery", At = "at", Delay = "delay", After = "after", Daily = "daily";
    }

    public static class OutcomeKinds
    {
        public const string Completed = "completed", Failed = "failed", Interrupted = "interrupted",
            QuotaExhausted = "quota", Approval = "approval", Cancelled = "cancelled";
    }

    public enum QueueFailureKind
    {
        NotSent, Unknown, Auth, Verification, Unavailable, Approval
    }

    public sealed class QueueThreadException : Exception
    {
        public readonly QueueFailureKind Kind;
        public readonly string Code;
        public QueueThreadException(QueueFailureKind kind, string message, string code = "") : base(message)
        {
            Kind = kind;
            Code = code ?? "";
        }
    }

    public sealed class QueueWriteException : Exception
    {
        public QueueWriteException(string message) : base(message) { }
    }

    public sealed class SnapshotWindow
    {
        public int Minutes;
        public double Used = 0;
        public double Remaining = 0;
        public long ResetUtcTicks = 0;
        public bool AwaitingReset = false;
        public SnapshotWindow Clone() { return (SnapshotWindow)MemberwiseClone(); }
    }

    public sealed class TaskItem
    {
        public string TaskId = "";
        public string Name = "";
        public int Order = 0;
        public bool Enabled = false;
        public string State = TaskStates.Draft;
        public string WaitingReason = "";
        public string ScopeKey = "";
        public string AccountLabel = "";
        public string WorkspaceLabel = "";
        public string PlanLabel = "";
        public string Cwd = "";
        public string ThreadMode = "new";
        public string ThreadId = "";
        public string ThreadTitle = "";
        public string BaselineTurnId = "";

        [ScriptIgnore]
        public string Prompt = "";
        // Encrypted with the current Windows user's DPAPI scope when saved to queue.json.
        public string PromptCipher = "";

        public string Criteria = "";
        public string Acceptance = "review"; // auto | artifacts | review
        public List<string> Artifacts = new List<string>();
        public bool ReadOnly = true;
        public string WriteDirs = "";

        public string TriggerType = TriggerTypes.At;
        public long DueUtcTicks = 0;
        public int DelayMinutes = 30;
        public string TimeZoneId = "";
        public string DailyTime = "02:40";
        public string LatestStartLocal = "";
        public long LatestStartUtcTicks = 0;
        public string DependsOn = "";
        public long DependsSinceTicks = 0;
        public int ReservePercent = 10;
        public int MaxRetries = 3;
        public bool AutoContinue = false;
        public int MaxContinuations = 2;

        public int RecoveryWindowMinutes = 0;
        public long RecoveryResetUtcTicks = 0;
        public double RecoveryRemaining = 0;
        public bool RecoveryNextCycle = false;

        public string LastScheduleKey = "";
        public string CurrentRunId = "";
        public string CurrentScheduleKey = "";

        public string LastRunId = "";
        public string LastRunState = "";
        public long LastFinishedUtcTicks = 0;
        public long LastSuccessUtcTicks = 0;
        public string LastSummary = "";
        public string LastErrorCode = "";
        public bool ReviewPending = false;

        public long CreatedUtcTicks = 0;
        public long UpdatedUtcTicks = 0;

        public TaskItem Clone()
        {
            var copy = (TaskItem)MemberwiseClone();
            copy.Artifacts = new List<string>(Artifacts ?? new List<string>());
            return copy;
        }
    }

    public sealed class RunInstance
    {
        public string RunId = "";
        public string TaskId = "";
        public string TaskName = "";
        public string State = RunStates.Submitting;
        public string ScheduleKey = "";
        public int Attempt = 0;
        public int Continuations = 0;
        public string ThreadId = "";
        public string TurnId = "";
        public string ThreadMode = "new";
        public string Cwd = "";
        public string ScopeKey = "";
        public string AccountLabel = "";
        public long StartedUtcTicks = 0;
        public long UpdatedUtcTicks = 0;
        public long EndedUtcTicks = 0;
        public long SubmitIntentTicks = 0;
        public long RequestSentTicks = 0;
        public string LastEvent = "";
        public string WaitingReason = "";
        public string Summary = "";
        public string ErrorCode = "";
        public string FinalMessage = "";
        public string AttentionKind = "";
        public List<string> EventLog = new List<string>();
        public List<string> ArtifactsFound = new List<string>();
        public List<SnapshotWindow> QuotaBefore = new List<SnapshotWindow>();
        public List<SnapshotWindow> QuotaAfter = new List<SnapshotWindow>();
        public long QuotaBeforeFetchedTicks = 0;
        public long QuotaAfterFetchedTicks = 0;
        public int RecoveryWindowMinutes = 0;
        public long RecoveryResetTicks = 0;
        public double RecoveryBaselineRemaining = 0;
        public long NextRetryTicks = 0;
        public bool StopRequested = false;
        public bool ReadOnly = true;
        public string WriteDirs = "";
        public string Acceptance = "review";
        public List<string> Artifacts = new List<string>();

        public RunInstance Clone()
        {
            var copy = (RunInstance)MemberwiseClone();
            copy.EventLog = new List<string>(EventLog ?? new List<string>());
            copy.ArtifactsFound = new List<string>(ArtifactsFound ?? new List<string>());
            copy.QuotaBefore = (QuotaBefore ?? new List<SnapshotWindow>()).Select(w => w.Clone()).ToList();
            copy.QuotaAfter = (QuotaAfter ?? new List<SnapshotWindow>()).Select(w => w.Clone()).ToList();
            copy.Artifacts = new List<string>(Artifacts ?? new List<string>());
            return copy;
        }
    }

    public sealed class QueueData
    {
        public int SchemaVersion = 1;
        public int Revision = 0;
        public bool Paused = false;
        public bool SystemPause = false;
        public string PauseReason = "";
        public int NextTaskNumber = 1;
        public int NextRunNumber = 1;
        public List<TaskItem> Tasks = new List<TaskItem>();
        public RunInstance ActiveRun = null;
    }

    public sealed class QueueAccountInfo
    {
        public string ScopeKey = "";
        public string Label = "";
        public string Workspace = "";
        public string Plan = "";
    }

    public sealed class ThreadChoice
    {
        public string Id = "";
        public string Title = "";
        public string Cwd = "";
        public string Preview = "";
        public long UpdatedUtcTicks = 0;
        public string Status = "";
        public string IdShort { get { return Id.Length <= 8 ? Id : Id.Substring(Id.Length - 8); } }
        public string Display
        {
            get
            {
                string time = UpdatedUtcTicks > 0 ? QueueTime.LocalLabel(UpdatedUtcTicks, "MM-dd HH:mm") : "时间未知";
                return Title + "　·　" + time + "　·　…" + IdShort;
            }
        }
        public override string ToString() { return Display; }
    }

    public sealed class ThreadTargetInfo
    {
        public string ThreadId = "";
        public bool Exists = false;
        public bool Archived = false;
        public bool Busy = false;
        public string Cwd = "";
        public string Title = "";
        public string Preview = "";
        public string LastTurnId = "";
        public string StatusText = "";
        public long UpdatedUtcTicks = 0;
        public string Message = "";
    }

    public sealed class RunEventInfo
    {
        public string Kind = "progress";
        public string Text = "";
    }

    public sealed class TurnOutcome
    {
        public string Kind = OutcomeKinds.Completed;
        public string TurnId = "";
        public string ErrorCode = "";
        public string Message = "";
        public string FinalMessage = "";
        public string Summary = "";
    }

    public sealed class RuntimeProbeInfo
    {
        public bool Available = false;
        public string Reason = "";
        public string Detail = "";
        public string Path = "";
        public string Version = "";
        public DateTimeOffset ProbedAt = DateTimeOffset.MinValue;
        public string Display
        {
            get
            {
                if (String.IsNullOrEmpty(Path) && !Available) return "不可用：" + Reason;
                return (Available ? "可用" : "不可用") + (String.IsNullOrEmpty(Detail) ? "" : " · " + Detail) +
                    (String.IsNullOrEmpty(Path) ? "" : " · " + Path);
            }
        }
    }

    public interface IQueueGateway : IDisposable
    {
        bool IsAvailable(out string reason);
        IQueueSession Open();
        List<ThreadChoice> ListThreads(string cwd, out string error);
        ThreadTargetInfo Inspect(string threadId);
        RuntimeProbeInfo Probe();
    }

    public interface IQueueSession : IDisposable
    {
        QueueAccountInfo ReadAccount();
        ThreadTargetInfo InspectThread(string threadId);
        List<ThreadChoice> ListThreads(string cwd);
        string EnsureExistingThread(string threadId, string cwd, bool readOnly);
        string CreateThread(string cwd, bool readOnly, Action<string> persistThreadId);
        TurnOutcome SendTurn(string threadId, string prompt, Action<string> persistTurnId,
            Action<RunEventInfo> onEvent, Func<bool> stopRequested);
        TurnOutcome ResumeWait(string threadId, string turnId, Action<RunEventInfo> onEvent, Func<bool> stopRequested);
        void RequestStop();
        void Abort();
    }

    public interface IQueueClock
    {
        DateTimeOffset UtcNow { get; }
    }

    public sealed class SystemQueueClock : IQueueClock
    {
        public DateTimeOffset UtcNow { get { return DateTimeOffset.UtcNow; } }
    }

    public static class QueueTime
    {
        public static long Ticks(DateTimeOffset value) { return value.UtcDateTime.Ticks; }
        public static long NowTicks(DateTimeOffset now) { return now.UtcDateTime.Ticks; }
        public static DateTimeOffset FromTicks(long ticks)
        {
            if (ticks <= 0) return DateTimeOffset.MinValue;
            long min = DateTime.MinValue.Ticks, max = DateTime.MaxValue.Ticks;
            if (ticks < min) ticks = min;
            if (ticks > max) ticks = max;
            return new DateTimeOffset(new DateTime(ticks, DateTimeKind.Utc));
        }
        public static string LocalLabel(long ticks, string format = "MM-dd HH:mm")
        {
            if (ticks <= 0) return "未设置";
            return FromTicks(ticks).ToLocalTime().ToString(format, CultureInfo.InvariantCulture);
        }
        public static string Truncate(string value, int max)
        {
            if (String.IsNullOrEmpty(value)) return "";
            if (value.Length <= max) return value;
            int cut = max;
            if (cut > 0 && Char.IsHighSurrogate(value[cut - 1])) cut--;
            return value.Substring(0, cut);
        }
        public static bool SamePath(string a, string b)
        {
            string left = NormalizePath(a), right = NormalizePath(b);
            return left.Length > 0 && String.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
        public static string NormalizePath(string path)
        {
            if (String.IsNullOrWhiteSpace(path)) return "";
            try
            {
                string full = Path.GetFullPath(path.Trim().Trim('"'));
                if (full.Length > 3) full = full.TrimEnd('\\', '/');
                return full;
            }
            catch (ArgumentException) { return ""; }
            catch (NotSupportedException) { return ""; }
            catch (PathTooLongException) { return ""; }
        }

        // Convert a local wall-clock time on a specific calendar date in a time zone to UTC.
        // In a DST gap, move forward to the first valid local time of that day.
        // In a repeated (ambiguous) hour, choose the earlier UTC instant so a daily task fires once.
        public static DateTimeOffset DailyOccurrenceUtc(DateTime localDate, TimeSpan timeOfDay, TimeZoneInfo zone)
        {
            DateTime local = DateTime.SpecifyKind(localDate.Date + timeOfDay, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(local))
            {
                DateTime shifted = local;
                for (int i = 1; i <= 240; i++)
                {
                    DateTime candidate = local.AddMinutes(i);
                    if (candidate.Date != local.Date) break;
                    if (!zone.IsInvalidTime(candidate)) { shifted = candidate; break; }
                }
                local = shifted;
            }
            TimeSpan offset;
            if (zone.IsAmbiguousTime(local))
            {
                offset = zone.GetAmbiguousTimeOffsets(local).OrderByDescending(o => o).First();
            }
            else offset = zone.GetUtcOffset(local);
            return new DateTimeOffset(local, offset).ToUniversalTime();
        }

        public static TimeSpan ParseClock(string text, TimeSpan fallback)
        {
            if (String.IsNullOrWhiteSpace(text)) return fallback;
            string[] parts = text.Trim().Split(':');
            int h, m;
            if (parts.Length < 2 || !Int32.TryParse(parts[0], out h) || !Int32.TryParse(parts[1], out m)) return fallback;
            if (h < 0 || h > 23 || m < 0 || m > 59) return fallback;
            return new TimeSpan(h, m, 0);
        }
        public static string FormatClock(TimeSpan time) { return time.Hours.ToString("00") + ":" + time.Minutes.ToString("00"); }
    }

    public static class QueueModel
    {
        public static string StateLabel(string state)
        {
            switch (state)
            {
                case RunStates.Submitting: return "提交中";
                case RunStates.Running: return "运行中";
                case RunStates.WaitingRetry: return "等待重试";
                case RunStates.WaitingRecovery: return "等待额度恢复";
                case RunStates.NeedsAttention: return "待人工处理";
                case RunStates.Succeeded: return "成功";
                case RunStates.Failed: return "失败";
                case RunStates.Cancelled: return "已取消";
                case TaskStates.Draft: return "草稿";
                case TaskStates.Waiting: return "等待";
                default: return state;
            }
        }
        public static string TriggerLabel(string type)
        {
            switch (type)
            {
                case TriggerTypes.Recovery: return "本次额度恢复";
                case TriggerTypes.At: return "指定日期时间";
                case TriggerTypes.Delay: return "延迟执行";
                case TriggerTypes.After: return "上一个任务完成后";
                case TriggerTypes.Daily: return "每天定时";
                default: return type;
            }
        }
        public static string AcceptanceLabel(string mode)
        {
            switch (mode)
            {
                case "auto": return "自动（完成事件）";
                case "artifacts": return "检查交付物";
                default: return "人工复核";
            }
        }
        public static string MaskText(string value, int max)
        {
            string text = value ?? "";
            text = text.Replace("\r", " ").Replace("\n", " ");
            return QueueTime.Truncate(text, max);
        }
        public static string FormatDuration(long startTicks, long endTicks)
        {
            if (startTicks <= 0 || endTicks <= 0 || endTicks < startTicks) return "—";
            TimeSpan span = TimeSpan.FromTicks(endTicks - startTicks);
            if (span.TotalSeconds < 60) return ((int)span.TotalSeconds) + " 秒";
            if (span.TotalMinutes < 60) return ((int)span.TotalMinutes) + " 分 " + span.Seconds + " 秒";
            return ((int)span.TotalHours) + " 小时 " + span.Minutes + " 分";
        }
        public static string QuotaText(List<SnapshotWindow> windows)
        {
            if (windows == null || windows.Count == 0) return "无样本";
            return String.Join(" / ", windows.Select(w =>
                (w.Minutes == 10080 ? "周" : w.Minutes == 300 ? "5h" : w.Minutes + "m") + " " +
                w.Remaining.ToString("0.#", CultureInfo.InvariantCulture) + "%" +
                (w.ResetUtcTicks > 0 ? "（" + QueueTime.LocalLabel(w.ResetUtcTicks, "MM-dd HH:mm") + " 重置）" : "")));
        }
    }

    public static class ArtifactVerifier
    {
        public sealed class Result
        {
            public List<string> Found = new List<string>();
            public List<string> Missing = new List<string>();
            public List<string> Invalid = new List<string>();
            public bool Ok { get { return Missing.Count == 0 && Invalid.Count == 0; } }
        }
        public static bool ValidPattern(string pattern, out string error)
        {
            error = "";
            string p = (pattern ?? "").Trim();
            if (p.Length == 0) { error = "交付物路径不能为空"; return false; }
            if (Path.IsPathRooted(p) || p.StartsWith("\\\\") || p.StartsWith("//")) { error = "交付物必须是相对项目目录的路径：" + p; return false; }
            string[] parts = p.Replace('\\', '/').Split('/');
            if (parts.Any(x => x == "..")) { error = "交付物路径不能包含 ..：" + p; return false; }
            if (p.IndexOf(':') >= 0) { error = "交付物路径不能包含盘符：" + p; return false; }
            return true;
        }
        public static Result Verify(string cwd, IEnumerable<string> patterns)
        {
            var result = new Result();
            string root = QueueTime.NormalizePath(cwd);
            foreach (string raw in patterns ?? new List<string>())
            {
                string pattern = (raw ?? "").Trim();
                if (pattern.Length == 0) continue;
                string error;
                if (!ValidPattern(pattern, out error)) { result.Invalid.Add(pattern); continue; }
                try
                {
                    string normalized = pattern.Replace('\\', '/');
                    int slash = normalized.LastIndexOf('/');
                    string dirPart = slash >= 0 ? normalized.Substring(0, slash) : "";
                    string filePart = slash >= 0 ? normalized.Substring(slash + 1) : normalized;
                    string dir = dirPart.Length == 0 ? root : QueueTime.NormalizePath(Path.Combine(root, dirPart.Replace('/', Path.DirectorySeparatorChar)));
                    if (String.IsNullOrEmpty(dir) || !Directory.Exists(dir)) { result.Missing.Add(pattern); continue; }
                    if (!QueueTime.SamePath(dir, root) && !QueueTime.NormalizePath(dir).StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        result.Invalid.Add(pattern);
                        continue;
                    }
                    bool wildcard = filePart.IndexOf('*') >= 0 || filePart.IndexOf('?') >= 0;
                    string[] matches = wildcard ? Directory.GetFiles(dir, filePart) : (File.Exists(Path.Combine(dir, filePart)) ? new[] { Path.Combine(dir, filePart) } : new string[0]);
                    if (matches.Length == 0) { result.Missing.Add(pattern); continue; }
                    foreach (string file in matches.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        string rel = file;
                        if (file.StartsWith(root, StringComparison.OrdinalIgnoreCase) && file.Length > root.Length + 1)
                            rel = file.Substring(root.Length + 1).Replace('\\', '/');
                        if (!result.Found.Contains(rel)) result.Found.Add(rel);
                    }
                }
                catch (IOException) { result.Missing.Add(pattern); }
                catch (UnauthorizedAccessException) { result.Missing.Add(pattern); }
                catch (ArgumentException) { result.Invalid.Add(pattern); }
            }
            return result;
        }
    }
}
