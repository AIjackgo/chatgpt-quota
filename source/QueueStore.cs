using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace ChatGPTQuota
{
    public sealed class QueueStore : IDisposable
    {
        public const int SchemaVersion = 1;
        public const int RetentionDays = 30;
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ChatGPTQuota.QueuePrompt.v1");
        static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 8000000 };
        readonly JavaScriptSerializer runJson = new JavaScriptSerializer { MaxJsonLength = 16000000 };
        readonly List<RunInstance> demoRuns = new List<RunInstance>();
        readonly object ioLock = new object();
        readonly bool demo;
        FileStream fileLock;
        bool disposed;

        public readonly string Folder;
        public readonly string QueuePath;
        public readonly string BackupPath;
        public readonly string RunsFolder;
        public QueueData Data { get; private set; }
        public bool CanRun { get; private set; }
        public string Problem { get; private set; }
        public string RunsProblem { get; private set; }
        public bool IsDemo { get { return demo; } }

        public QueueStore(string folder, bool demo)
        {
            this.demo = demo;
            Folder = String.IsNullOrWhiteSpace(folder) ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatGPTQuota") : folder;
            QueuePath = Path.Combine(Folder, "queue.json");
            BackupPath = Path.Combine(Folder, "queue.json.bak");
            RunsFolder = Path.Combine(Folder, "runs");
            CanRun = true;
            Problem = "";
            RunsProblem = "";
            Data = new QueueData();
            if (demo) return;
            if (!AcquireLock()) CanRun = false;
            LoadFromDisk();
        }

        bool AcquireLock()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                fileLock = new FileStream(Path.Combine(Folder, "queue.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                Problem = "另一个程序实例正在使用任务队列文件，已停止写入与自动执行。";
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                Problem = "当前用户无法写入任务队列目录：" + Folder;
                return false;
            }
        }

        void LoadFromDisk()
        {
            decryptFailed = false;
            try
            {
                if (!File.Exists(QueuePath))
                {
                    if (File.Exists(BackupPath))
                    {
                        // A missing main file with a readable backup is still an unexpected state: keep it read-only.
                        CanRun = false;
                        Problem = "未找到 queue.json，但存在上一份备份。请先核对后手动恢复：" + BackupPath;
                    }
                    Data = new QueueData();
                    return;
                }
                string text = File.ReadAllText(QueuePath, Encoding.UTF8);
                QueueData loaded;
                try { loaded = json.Deserialize<QueueData>(text); }
                catch (ArgumentException) { Corrupt("队列文件 queue.json 无法解析，原文件已保留，已禁止自动执行。"); return; }
                catch (InvalidOperationException) { Corrupt("队列文件 queue.json 无法解析，原文件已保留，已禁止自动执行。"); return; }
                if (loaded == null) { Corrupt("队列文件 queue.json 内容为空，原文件已保留，已禁止自动执行。"); return; }
                if (loaded.SchemaVersion != SchemaVersion)
                {
                    Corrupt("队列文件版本不兼容（" + loaded.SchemaVersion + "），原文件已保留，已禁止自动执行。");
                    return;
                }
                if (loaded.Tasks == null) loaded.Tasks = new List<TaskItem>();
                if (loaded.Tasks.Any(t => t == null)) { Corrupt("队列文件包含空任务记录，原文件已保留，已禁止自动执行。"); return; }
                if (loaded.Tasks.Any(t => String.IsNullOrEmpty(t.TaskId))) { Corrupt("队列文件包含缺少编号的任务，原文件已保留，已禁止自动执行。"); return; }
                if (loaded.Tasks.Select(t => t.TaskId).Distinct(StringComparer.Ordinal).Count() != loaded.Tasks.Count)
                {
                    Corrupt("队列文件包含重复任务编号，原文件已保留，已禁止自动执行。");
                    return;
                }
                foreach (TaskItem task in loaded.Tasks)
                {
                    if (task.Artifacts == null) task.Artifacts = new List<string>();
                    task.Prompt = "";
                    if (!String.IsNullOrEmpty(task.PromptCipher))
                    {
                        try { task.Prompt = Unprotect(task.PromptCipher); }
                        catch (CryptographicException) { decryptFailed = true; }
                        catch (FormatException) { decryptFailed = true; }
                    }
                }
                if (loaded.ActiveRun != null)
                {
                    if (String.IsNullOrEmpty(loaded.ActiveRun.RunId)) { Corrupt("队列文件中的运行记录缺少编号，原文件已保留，已禁止自动执行。"); return; }
                    if (loaded.ActiveRun.Artifacts == null) loaded.ActiveRun.Artifacts = new List<string>();
                    if (loaded.ActiveRun.QuotaBefore == null) loaded.ActiveRun.QuotaBefore = new List<SnapshotWindow>();
                    if (loaded.ActiveRun.QuotaAfter == null) loaded.ActiveRun.QuotaAfter = new List<SnapshotWindow>();
                }
                Data = loaded;
                int maxTask = 0, maxRun = 0;
                foreach (TaskItem task in Data.Tasks)
                {
                    if (task.TaskId.StartsWith("T-", StringComparison.Ordinal))
                    {
                        int n;
                        if (Int32.TryParse(task.TaskId.Substring(2), out n) && n > maxTask) maxTask = n;
                    }
                }
                foreach (string runId in EnumerateKnownRunIds())
                {
                    int n = ParseRunNumber(runId);
                    if (n > maxRun) maxRun = n;
                }
                if (Data.ActiveRun != null) maxRun = Math.Max(maxRun, ParseRunNumber(Data.ActiveRun.RunId));
                if (Data.NextTaskNumber <= maxTask) Data.NextTaskNumber = maxTask + 1;
                if (Data.NextRunNumber <= maxRun) Data.NextRunNumber = maxRun + 1;
                if (decryptFailed)
                {
                    CanRun = false;
                    if (Problem.Length == 0) Problem = "部分任务正文无法由此 Windows 用户解密（可能来自其他设备或用户），已禁止自动执行，请重新配置任务。";
                }
            }
            catch (IOException) { ReadFailure(); }
            catch (UnauthorizedAccessException) { ReadFailure(); }
            catch (ArgumentException) { Corrupt("队列文件 queue.json 无法解析，原文件已保留，已禁止自动执行。"); }
            catch (InvalidOperationException) { Corrupt("队列文件 queue.json 无法解析，原文件已保留，已禁止自动执行。"); }
        }

        bool decryptFailed;

        IEnumerable<string> EnumerateKnownRunIds()
        {
            if (!Directory.Exists(RunsFolder)) yield break;
            string[] files;
            try { files = Directory.GetFiles(RunsFolder, "*.json"); }
            catch (IOException) { yield break; }
            catch (UnauthorizedAccessException) { yield break; }
            foreach (string file in files)
            {
                List<RunInstance> list = null;
                try { list = runJson.Deserialize<List<RunInstance>>(File.ReadAllText(file, Encoding.UTF8)); }
                catch (IOException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                if (list == null) continue;
                foreach (RunInstance run in list) if (run != null && !String.IsNullOrEmpty(run.RunId)) yield return run.RunId;
            }
        }

        static int ParseRunNumber(string runId)
        {
            if (String.IsNullOrEmpty(runId)) return 0;
            int dash = runId.LastIndexOf('-');
            int n;
            if (dash >= 0 && Int32.TryParse(runId.Substring(dash + 1), out n)) return n;
            return 0;
        }

        void ReadFailure()
        {
            CanRun = false;
            Problem = "无法读取任务队列文件，请检查文件权限和磁盘：" + QueuePath;
        }

        void Corrupt(string message)
        {
            CanRun = false;
            Problem = message;
            Data = new QueueData();
        }

        public static string Protect(string plain)
        {
            if (String.IsNullOrEmpty(plain)) return "";
            byte[] bytes = Encoding.UTF8.GetBytes(plain);
            byte[] cipher = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(cipher);
        }

        public static string Unprotect(string cipherText)
        {
            if (String.IsNullOrEmpty(cipherText)) return "";
            byte[] cipher = Convert.FromBase64String(cipherText);
            byte[] plain = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }

        public bool Save()
        {
            lock (ioLock)
            {
                if (demo) return true;
                if (!CanRun) return false;
                if (disposed) return false;
                try
                {
                    foreach (TaskItem task in Data.Tasks)
                    {
                        if (task == null) continue;
                        task.Prompt = task.Prompt ?? "";
                        task.PromptCipher = Protect(task.Prompt);
                    }
                    string text = json.Serialize(Data);
                    Directory.CreateDirectory(Folder);
                    string temp = QueuePath + ".tmp";
                    WriteDurable(temp, Utf8.GetBytes(text));
                    if (File.Exists(QueuePath))
                        File.Replace(temp, QueuePath, BackupPath, true);
                    else File.Move(temp, QueuePath);
                    return true;
                }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
                catch (InvalidOperationException) { return false; }
                catch (CryptographicException) { return false; }
            }
        }

        static void WriteDurable(string path, byte[] bytes)
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
        }

        string RunFile(string month)
        {
            return Path.Combine(RunsFolder, month + ".json");
        }

        static void ValidateRun(RunInstance run)
        {
            if (run.Summary != null) run.Summary = QueueTime.Truncate(run.Summary, 800);
            if (run.FinalMessage != null) run.FinalMessage = QueueTime.Truncate(run.FinalMessage, 20000);
            if (run.WaitingReason != null) run.WaitingReason = QueueTime.Truncate(run.WaitingReason, 600);
            if (run.LastEvent != null) run.LastEvent = QueueTime.Truncate(run.LastEvent, 300);
            if (run.ArtifactsFound == null) run.ArtifactsFound = new List<string>();
            if (run.EventLog == null) run.EventLog = new List<string>();
            if (run.EventLog.Count > 200) run.EventLog = run.EventLog.Skip(run.EventLog.Count - 200).ToList();
            if (run.QuotaBefore == null) run.QuotaBefore = new List<SnapshotWindow>();
            if (run.QuotaAfter == null) run.QuotaAfter = new List<SnapshotWindow>();
            if (run.Artifacts == null) run.Artifacts = new List<string>();
        }

        public bool ArchiveRun(RunInstance run)
        {
            if (run == null || String.IsNullOrEmpty(run.RunId)) return false;
            // Archived records keep a short, masked summary only: never the full reply or prompt.
            RunInstance stored = run.Clone();
            if (!String.IsNullOrEmpty(stored.FinalMessage))
            {
                if (String.IsNullOrWhiteSpace(stored.Summary)) stored.Summary = QueueModel.MaskText(stored.FinalMessage, 300);
                stored.FinalMessage = "";
            }
            if (stored.Summary != null) stored.Summary = QueueModel.MaskText(stored.Summary, 500);
            ValidateRun(stored);
            if (demo)
            {
                lock (ioLock)
                {
                    int found = demoRuns.FindIndex(r => r != null && r.RunId == stored.RunId);
                    if (found >= 0) demoRuns[found] = stored.Clone(); else demoRuns.Add(stored.Clone());
                }
                return true;
            }
            lock (ioLock)
            {
                if (disposed) return false;
                try
                {
                    Directory.CreateDirectory(RunsFolder);
                    long stamp = stored.EndedUtcTicks > 0 ? stored.EndedUtcTicks : DateTime.UtcNow.Ticks;
                    string month = new DateTime(Math.Max(DateTime.MinValue.Ticks, Math.Min(DateTime.MaxValue.Ticks, stamp)), DateTimeKind.Utc)
                        .ToString("yyyy-MM");
                    string file = RunFile(month);
                    var list = new List<RunInstance>();
                    if (File.Exists(file))
                    {
                        try { list = runJson.Deserialize<List<RunInstance>>(File.ReadAllText(file, Encoding.UTF8)) ?? new List<RunInstance>(); }
                        catch (ArgumentException) { TryPreserve(file); list = new List<RunInstance>(); }
                        catch (InvalidOperationException) { TryPreserve(file); list = new List<RunInstance>(); }
                        if (list == null) list = new List<RunInstance>();
                        list = list.Where(r => r != null && !String.IsNullOrEmpty(r.RunId)).ToList();
                    }
                    int index = list.FindIndex(r => r.RunId == stored.RunId);
                    if (index >= 0) list[index] = stored.Clone(); else list.Add(stored.Clone());
                    long cutoff = stamp - TimeSpan.FromDays(RetentionDays).Ticks;
                    list = list.Where(r => r.EndedUtcTicks <= 0 || r.EndedUtcTicks >= cutoff).ToList();
                    string temp = file + ".tmp";
                    WriteDurable(temp, Utf8.GetBytes(runJson.Serialize(list)));
                    if (File.Exists(file)) File.Replace(temp, file, file + ".bak", true);
                    else File.Move(temp, file);
                    RunsProblem = "";
                    return true;
                }
                catch (IOException) { RunsProblem = "无法写入执行记录目录，请检查磁盘空间与权限。"; return false; }
                catch (UnauthorizedAccessException) { RunsProblem = "当前无法写入执行记录目录。"; return false; }
                catch (InvalidOperationException) { RunsProblem = "无法序列化执行记录。"; return false; }
            }
        }

        void TryPreserve(string file)
        {
            try { File.Copy(file, file + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".bak", true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public List<RunInstance> LoadRuns()
        {
            var all = new List<RunInstance>();
            if (demo)
            {
                lock (ioLock) { foreach (var run in demoRuns) if (run != null) all.Add(run.Clone()); }
                return all.OrderByDescending(r => r.EndedUtcTicks).ThenByDescending(r => r.StartedUtcTicks).ToList();
            }
            lock (ioLock)
            {
                if (!Directory.Exists(RunsFolder)) return all;
                string[] files;
                try { files = Directory.GetFiles(RunsFolder, "*.json"); }
                catch (IOException) { RunsProblem = "无法读取执行记录目录。"; return all; }
                catch (UnauthorizedAccessException) { RunsProblem = "无法读取执行记录目录。"; return all; }
                foreach (string file in files)
                {
                    try
                    {
                        var list = runJson.Deserialize<List<RunInstance>>(File.ReadAllText(file, Encoding.UTF8));
                        if (list != null) foreach (var run in list) if (run != null && !String.IsNullOrEmpty(run.RunId)) all.Add(run);
                    }
                    catch (IOException) { RunsProblem = "部分执行记录无法读取。"; }
                    catch (ArgumentException) { RunsProblem = "部分执行记录文件损坏，已跳过显示。"; }
                    catch (InvalidOperationException) { RunsProblem = "部分执行记录文件损坏，已跳过显示。"; }
                }
            }
            return all.GroupBy(r => r.RunId, StringComparer.Ordinal).Select(g => g.First())
                .OrderByDescending(r => r.EndedUtcTicks).ThenByDescending(r => r.StartedUtcTicks).ToList();
        }

        public bool UpdateRunRecord(string runId, Action<RunInstance> update)
        {
            if (update == null) return true;
            if (demo)
            {
                lock (ioLock)
                {
                    foreach (var run in demoRuns)
                        if (run != null && run.RunId == runId) { update(run); ValidateRun(run); }
                }
                return true;
            }
            lock (ioLock)
            {
                if (disposed || !Directory.Exists(RunsFolder)) return false;
                string[] files;
                try { files = Directory.GetFiles(RunsFolder, "*.json"); }
                catch (IOException) { return false; }
                foreach (string file in files)
                {
                    try
                    {
                        var list = runJson.Deserialize<List<RunInstance>>(File.ReadAllText(file, Encoding.UTF8));
                        if (list == null) continue;
                        bool changed = false;
                        foreach (RunInstance run in list)
                        {
                            if (run != null && run.RunId == runId) { update(run); ValidateRun(run); changed = true; }
                        }
                        if (!changed) continue;
                        string temp = file + ".tmp";
                        WriteDurable(temp, Utf8.GetBytes(runJson.Serialize(list)));
                        File.Replace(temp, file, file + ".bak", true);
                        return true;
                    }
                    catch (IOException) { return false; }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                }
            }
            return true;
        }

        public int CleanupRuns(DateTimeOffset now)
        {
            if (demo)
            {
                lock (ioLock)
                {
                    long demoCutoff = now.UtcDateTime.Ticks - TimeSpan.FromDays(RetentionDays).Ticks;
                    int before = demoRuns.Count;
                    demoRuns.RemoveAll(r => r != null && r.EndedUtcTicks > 0 && r.EndedUtcTicks < demoCutoff);
                    return before - demoRuns.Count;
                }
            }
            int removed = 0;
            lock (ioLock)
            {
                if (!Directory.Exists(RunsFolder)) return 0;
                long cutoff = now.UtcDateTime.Ticks - TimeSpan.FromDays(RetentionDays).Ticks;
                foreach (string file in Directory.GetFiles(RunsFolder, "*.json"))
                {
                    try
                    {
                        var list = runJson.Deserialize<List<RunInstance>>(File.ReadAllText(file, Encoding.UTF8)) ?? new List<RunInstance>();
                        var keep = list.Where(r => r != null && (r.EndedUtcTicks <= 0 || r.EndedUtcTicks >= cutoff)).ToList();
                        removed += list.Count - keep.Count;
                        if (keep.Count == 0)
                        {
                            File.Delete(file);
                            TryDeleteRunArtifacts(file);
                        }
                        else if (keep.Count != list.Count)
                        {
                            string temp = file + ".tmp";
                            WriteDurable(temp, Utf8.GetBytes(runJson.Serialize(keep)));
                            File.Replace(temp, file, file + ".bak", true);
                        }
                    }
                    catch (IOException) { RunsProblem = "清理执行记录时遇到文件占用。"; }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                }
            }
            return removed;
        }

        static void TryDeleteBackup(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        static void TryDeleteRunArtifacts(string file)
        {
            TryDeleteBackup(file + ".bak");
            TryDeleteBackup(file + ".tmp");
            string folder = Path.GetDirectoryName(file);
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
            string[] corrupt;
            try { corrupt = Directory.GetFiles(folder, Path.GetFileName(file) + ".corrupt-*.bak"); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            foreach (string path in corrupt) TryDeleteBackup(path);
        }

        static bool IsRunArtifact(string path)
        {
            string name = Path.GetFileName(path) ?? "";
            if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".json.bak", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".json.tmp", StringComparison.OrdinalIgnoreCase)) return true;
            return name.IndexOf(".json.corrupt-", StringComparison.OrdinalIgnoreCase) >= 0 &&
                name.EndsWith(".bak", StringComparison.OrdinalIgnoreCase);
        }

        public void ClearRuns()
        {
            if (demo) { lock (ioLock) { demoRuns.Clear(); } return; }
            lock (ioLock)
            {
                if (!Directory.Exists(RunsFolder)) return;
                try
                {
                    foreach (string file in Directory.GetFiles(RunsFolder))
                    {
                        if (IsRunArtifact(file)) File.Delete(file);
                    }
                }
                catch (IOException) { RunsProblem = "无法删除部分执行记录文件。"; }
                catch (UnauthorizedAccessException) { RunsProblem = "无法删除部分执行记录文件。"; }
            }
        }

        public void Dispose()
        {
            lock (ioLock)
            {
                if (disposed) return;
                disposed = true;
                if (fileLock != null)
                {
                    try { fileLock.Dispose(); } catch (IOException) { }
                    fileLock = null;
                }
            }
        }
    }
}
