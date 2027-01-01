using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ChatGPTQuota
{
    sealed class ThreadRpcException : Exception
    {
        public readonly string Kind;
        public readonly int Code;
        public ThreadRpcException(string kind, string message, int code = 0) : base(message)
        {
            Kind = kind;
            Code = code;
        }
    }

    sealed class ThreadRpc : IDisposable
    {
        sealed class Pending
        {
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
            public Dictionary<string, object> Reply;
        }
        readonly Process process;
        readonly StreamWriter input;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16000000 };
        readonly object writeLock = new object();
        readonly object pendingLock = new object();
        readonly object eventLock = new object();
        readonly Dictionary<int, Pending> pending = new Dictionary<int, Pending>();
        readonly Queue<Dictionary<string, object>> events = new Queue<Dictionary<string, object>>();
        Thread readerThread;
        int nextId;
        bool dead;
        string deadReason = "";

        public bool Dead { get { lock (pendingLock) { return dead; } } }
        public string DeadReason { get { lock (pendingLock) { return deadReason; } } }

        public ThreadRpc(string path)
        {
            ProcessStartInfo start;
            try { start = Codex.CreateStartInfo(path, "app-server"); }
            catch (Exception ex) { throw new ThreadRpcException("Start", "无法创建 Codex 进程参数：" + ex.Message); }
            start.CreateNoWindow = true;
            start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
            start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
            process = new Process { StartInfo = start };
            process.ErrorDataReceived += delegate { };
            try
            {
                process.Start();
                input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false));
                process.BeginErrorReadLine();
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                try { process.Dispose(); } catch { }
                string message = error.NativeErrorCode == 5 ? "Windows 拒绝从此位置启动 Codex（5）" :
                    error.NativeErrorCode == 193 || error.NativeErrorCode == 216 ? "此 Codex 不兼容当前 Windows 架构" :
                    "无法启动 Codex（Windows 错误 " + error.NativeErrorCode + "）";
                throw new ThreadRpcException("Start", message);
            }
            catch (InvalidOperationException)
            {
                try { process.Dispose(); } catch { }
                throw new ThreadRpcException("Start", "无法建立 Codex 进程连接");
            }
            readerThread = new Thread(ReaderLoop) { IsBackground = true, Name = "CodexThreadRpcReader" };
            readerThread.Start();
        }

        void ReaderLoop()
        {
            try
            {
                string line;
                while ((line = process.StandardOutput.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    Dictionary<string, object> msg;
                    try { msg = json.Deserialize<Dictionary<string, object>>(line); }
                    catch (ArgumentException) { continue; }
                    catch (InvalidOperationException) { continue; }
                    if (msg == null) continue;
                    int id = 0;
                    bool hasId = msg.ContainsKey("id") && TryInt(msg["id"], out id);
                    if (hasId && msg.ContainsKey("method"))
                    {
                        Enqueue(msg);
                        continue;
                    }
                    if (hasId)
                    {
                        Pending p = null;
                        lock (pendingLock)
                        {
                            if (pending.TryGetValue(id, out p)) pending.Remove(id);
                        }
                        if (p != null) { p.Reply = msg; p.Done.Set(); }
                        continue;
                    }
                    Enqueue(msg);
                }
                MarkDead("Codex app-server 已退出");
            }
            catch (Exception ex)
            {
                MarkDead("Codex 输出读取中断：" + ex.Message);
            }
        }

        void Enqueue(Dictionary<string, object> msg)
        {
            lock (eventLock)
            {
                events.Enqueue(msg);
                Monitor.PulseAll(eventLock);
            }
        }

        void MarkDead(string reason)
        {
            lock (pendingLock)
            {
                if (dead) return;
                dead = true;
                deadReason = reason ?? "";
                foreach (var p in pending.Values)
                {
                    p.Reply = null;
                    p.Done.Set();
                }
                pending.Clear();
            }
            lock (eventLock) { Monitor.PulseAll(eventLock); }
        }

        public void WriteRaw(object message)
        {
            lock (writeLock)
            {
                if (Dead) throw new ThreadRpcException("Exited", "Codex 连接已断开");
                try
                {
                    input.WriteLine(json.Serialize(message));
                    input.Flush();
                }
                catch (IOException) { throw new ThreadRpcException("Transport", "Codex 连接写入失败"); }
                catch (InvalidOperationException) { throw new ThreadRpcException("Transport", "Codex 连接不可用"); }
            }
        }

        public void Notify(string method, object parameters)
        {
            if (parameters == null) WriteRaw(new Dictionary<string, object> { { "method", method } });
            else WriteRaw(new Dictionary<string, object> { { "method", method }, { "params", parameters } });
        }

        public Dictionary<string, object> Call(string method, object parameters, int timeoutMs)
        {
            int id = Interlocked.Increment(ref nextId);
            var p = new Pending();
            lock (pendingLock) { pending[id] = p; }
            var request = new Dictionary<string, object> { { "id", id }, { "method", method } };
            if (parameters != null) request["params"] = parameters;
            try { WriteRaw(request); }
            catch
            {
                lock (pendingLock) { pending.Remove(id); }
                throw;
            }
            if (!p.Done.Wait(timeoutMs))
            {
                lock (pendingLock) { pending.Remove(id); }
                throw new ThreadRpcException("Timeout", "请求超时：" + method);
            }
            Dictionary<string, object> reply = p.Reply;
            if (reply == null)
            {
                throw new ThreadRpcException(Dead ? "Exited" : "Transport", "Codex 连接中断（" + DeadReason + "）");
            }
            if (reply.ContainsKey("error") && reply["error"] != null)
            {
                var err = reply["error"] as Dictionary<string, object>;
                int code = GetInt(err, "code", -1);
                string message = GetString(err, "message", "服务端返回错误");
                throw new ThreadRpcException("Rpc", QueueTime.Truncate(message, 200), code);
            }
            var result = reply.ContainsKey("result") ? reply["result"] as Dictionary<string, object> : null;
            if (result == null)
            {
                // Some methods may return null/empty result; treat empty object as valid.
                if (reply.ContainsKey("result") && reply["result"] == null) return new Dictionary<string, object>();
                throw new ThreadRpcException("Transport", "Codex 返回了无法识别的数据");
            }
            return result;
        }

        public bool WaitEvent(int timeoutMs, out Dictionary<string, object> message)
        {
            message = null;
            lock (eventLock)
            {
                if (events.Count == 0)
                {
                    Monitor.Wait(eventLock, timeoutMs);
                }
                if (events.Count > 0)
                {
                    message = events.Dequeue();
                    return true;
                }
            }
            return false;
        }

        public void Abort()
        {
            MarkDead("已中止");
            try { if (process != null && !process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        public void Dispose()
        {
            Abort();
            try { if (input != null) input.Dispose(); } catch (Exception) { }
            try { if (process != null) { process.WaitForExit(800); process.Dispose(); } }
            catch (Exception) { }
        }

        static bool TryInt(object value, out int result)
        {
            result = 0;
            if (value == null) return false;
            if (value is int) { result = (int)value; return true; }
            try { result = Convert.ToInt32(value, CultureInfo.InvariantCulture); return true; }
            catch (Exception) { return false; }
        }
        internal static int GetInt(Dictionary<string, object> map, string key, int fallback)
        {
            if (map == null || !map.ContainsKey(key) || map[key] == null) return fallback;
            int v;
            return TryInt(map[key], out v) ? v : fallback;
        }
        internal static double GetDouble(Dictionary<string, object> map, string key, double fallback)
        {
            if (map == null || !map.ContainsKey(key) || map[key] == null) return fallback;
            double v;
            if (map[key] is double) return (double)map[key];
            if (Double.TryParse(Convert.ToString(map[key], CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            return fallback;
        }
        internal static string GetString(Dictionary<string, object> map, string key, string fallback)
        {
            if (map == null || !map.ContainsKey(key)) return fallback;
            object v = map[key];
            return v == null ? fallback : (v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture));
        }
        internal static Dictionary<string, object> GetMap(Dictionary<string, object> map, string key)
        {
            if (map == null || !map.ContainsKey(key)) return null;
            return map[key] as Dictionary<string, object>;
        }
        internal static List<object> GetList(Dictionary<string, object> map, string key)
        {
            if (map == null || !map.ContainsKey(key)) return null;
            object value = map[key];
            if (value == null) return null;
            var list = value as List<object>;
            if (list != null) return list;
            // JavaScriptSerializer deserializes JSON arrays as object[] when the target is object/Dictionary<string, object>.
            var array = value as object[];
            if (array != null) return new List<object>(array);
            if (value is string) return null;
            var sequence = value as System.Collections.IEnumerable;
            if (sequence == null) return null;
            var converted = new List<object>();
            foreach (object item in sequence) converted.Add(item);
            return converted;
        }
    }

    sealed class CodexQueueGateway : IQueueGateway
    {
        static readonly object cacheLock = new object();
        static readonly Dictionary<string, RuntimeProbeInfo> probeCache = new Dictionary<string, RuntimeProbeInfo>(StringComparer.OrdinalIgnoreCase);
        readonly string preferred;
        readonly CodexSource previous;

        public CodexQueueGateway(string preferred, CodexSource previous)
        {
            this.preferred = preferred;
            this.previous = previous;
        }

        CodexSource ResolveSource()
        {
            try { return CodexInstallations.Find(preferred, previous).FirstOrDefault(); }
            catch (Exception) { return null; }
        }

        static RuntimeProbeInfo CachedFor(string path)
        {
            lock (cacheLock)
            {
                RuntimeProbeInfo info;
                if (probeCache.TryGetValue(path, out info) && DateTimeOffset.UtcNow - info.ProbedAt < TimeSpan.FromMinutes(10)) return info;
                return null;
            }
        }

        static void Remember(RuntimeProbeInfo info)
        {
            if (info == null || String.IsNullOrEmpty(info.Path)) return;
            lock (cacheLock) { probeCache[info.Path] = info; }
        }

        public static RuntimeProbeInfo PeekStatus(string preferred, CodexSource previous)
        {
            var gw = new CodexQueueGateway(preferred, previous);
            var src = gw.ResolveSource();
            if (src == null) return new RuntimeProbeInfo { Available = false, Reason = "未找到可启动的 Codex，请安装官方 CLI 或选择 codex.exe", ProbedAt = DateTimeOffset.MinValue };
            RuntimeProbeInfo cached = CachedFor(src.Path);
            if (cached != null) return cached;
            return new RuntimeProbeInfo { Available = true, Reason = "", Detail = "未探测能力", Path = src.Path, ProbedAt = DateTimeOffset.MinValue };
        }

        public bool IsAvailable(out string reason)
        {
            reason = "";
            CodexSource src = ResolveSource();
            if (src == null) { reason = "未找到可启动的 Codex，请安装官方 CLI 或选择 codex.exe"; return false; }
            RuntimeProbeInfo cached = CachedFor(src.Path);
            if (cached != null && !cached.Available) { reason = cached.Reason; return false; }
            return true;
        }

        public IQueueSession Open()
        {
            CodexSource src = ResolveSource();
            if (src == null) throw new QueueThreadException(QueueFailureKind.Unavailable, "未找到可启动的 Codex，请安装官方 CLI 或选择 codex.exe。");
            var session = new CodexQueueSession(src.Path);
            try { session.Connect(); }
            catch (QueueThreadException ex)
            {
                try { session.Dispose(); } catch { }
                if (ex.Kind == QueueFailureKind.Unavailable)
                {
                    Remember(new RuntimeProbeInfo { Available = false, Reason = ex.Message, Path = src.Path, ProbedAt = DateTimeOffset.UtcNow });
                }
                throw;
            }
            return session;
        }

        public List<ThreadChoice> ListThreads(string cwd, out string error)
        {
            error = "";
            IQueueSession session = null;
            try
            {
                session = Open();
                return session.ListThreads(cwd);
            }
            catch (QueueThreadException ex) { error = ex.Message; return new List<ThreadChoice>(); }
            catch (Exception ex) { error = QueueTime.Truncate(ex.Message ?? "无法读取本地对话", 200); return new List<ThreadChoice>(); }
            finally { if (session != null) { try { session.Dispose(); } catch { } } }
        }

        public ThreadTargetInfo Inspect(string threadId)
        {
            IQueueSession session = null;
            try
            {
                session = Open();
                return session.InspectThread(threadId);
            }
            finally { if (session != null) { try { session.Dispose(); } catch { } } }
        }

        public RuntimeProbeInfo Probe()
        {
            CodexSource src = ResolveSource();
            if (src == null)
            {
                return new RuntimeProbeInfo { Available = false, Reason = "未找到可启动的 Codex，请安装官方 CLI 或选择 codex.exe", ProbedAt = DateTimeOffset.UtcNow };
            }
            var info = new RuntimeProbeInfo { Path = src.Path, ProbedAt = DateTimeOffset.UtcNow };
            CodexQueueSession session = null;
            try
            {
                session = new CodexQueueSession(src.Path);
                session.Connect();
                info.Available = true;
                info.Reason = "";
                info.Version = session.UserAgent ?? "";
                info.Detail = String.IsNullOrEmpty(info.Version) ? "app-server v2 接口可用" : QueueTime.Truncate(info.Version, 80);
            }
            catch (QueueThreadException ex)
            {
                info.Available = false;
                info.Reason = ex.Message;
            }
            catch (ThreadRpcException ex)
            {
                info.Available = false;
                info.Reason = QueueTime.Truncate(ex.Message, 200);
            }
            catch (Exception ex)
            {
                info.Available = false;
                info.Reason = QueueTime.Truncate(ex.Message ?? "探测失败", 200);
            }
            finally { if (session != null) { try { session.Dispose(); } catch { } } }
            Remember(info);
            return info;
        }

        public void Dispose() { }
    }

    sealed partial class CodexQueueSession : IQueueSession
    {
        readonly string path;
        ThreadRpc rpc;
        string activeThreadId = "";
        string activeTurnId = "";
        volatile bool stopFlag;
        int interruptSent;
        long lastStopTicks = 0;
        int lastAgentMessageLength = 0;

        public string UserAgent { get; private set; }

        public CodexQueueSession(string path)
        {
            this.path = path;
        }

        public void Connect()
        {
            try { rpc = new ThreadRpc(path); }
            catch (ThreadRpcException ex)
            {
                throw new QueueThreadException(QueueFailureKind.NotSent, "无法启动 Codex app-server：" + ex.Message);
            }
            try
            {
                var init = rpc.Call("initialize", new Dictionary<string, object>
                {
                    { "clientInfo", new Dictionary<string, object> {
                        { "name", "chatgpt_quota_widget" }, { "title", "ChatGPT Quota Widget" },
                        { "version", typeof(CodexQueueSession).Assembly.GetName().Version.ToString(3) } } }
                }, 30000);
                UserAgent = ThreadRpc.GetString(init, "userAgent", "");
                rpc.Notify("initialized", null);
            }
            catch (ThreadRpcException ex)
            {
                if (ex.Kind == "Rpc" && (ex.Code == -32601 || ex.Code == -32600))
                    throw new QueueThreadException(QueueFailureKind.Unavailable, "此 Codex 版本不支持本地线程接口，请更新官方 CLI。");
                throw new QueueThreadException(QueueFailureKind.NotSent, "Codex 初始化失败：" + QueueTime.Truncate(ex.Message, 160));
            }
        }

        void RequireConnected()
        {
            if (rpc == null) throw new QueueThreadException(QueueFailureKind.NotSent, "Codex 连接尚未建立。");
        }

        public QueueAccountInfo ReadAccount()
        {
            RequireConnected();
            try
            {
                var first = rpc.Call("account/read", new Dictionary<string, object> { { "refreshToken", false } }, 20000);
                Identity id1 = ParseIdentity(first);
                var limits = rpc.Call("account/rateLimits/read", null, 25000);
                var second = rpc.Call("account/read", new Dictionary<string, object> { { "refreshToken", false } }, 20000);
                Identity id2 = ParseIdentity(second);
                if (!id1.Matches(id2)) throw new QueueThreadException(QueueFailureKind.Verification, "账号正在切换，稍后重试。");
                if (!id2.IsChatGpt)
                {
                    throw new QueueThreadException(QueueFailureKind.Auth,
                        id2.Type == "none" ? "Codex 尚未登录 ChatGPT，请在悬浮窗中登录后再执行。" : "Codex 当前登录方式无法读取会员额度，请切换到 ChatGPT 登录。");
                }
                QuotaData data = Codex.ParseLimits(limits, id2);
                data.Account = id2;
                data.Fetched = DateTimeOffset.Now;
                return new QueueAccountInfo
                {
                    ScopeKey = UsageHistory.ScopeKey(data) ?? "",
                    Label = id2.Display,
                    Workspace = id2.Workspace ?? "",
                    Plan = id2.Plan ?? ""
                };
            }
            catch (QueueThreadException) { throw; }
            catch (ThreadRpcException ex)
            {
                if (ex.Kind == "Rpc")
                {
                    if (ex.Code == -32601) throw new QueueThreadException(QueueFailureKind.Unavailable, "此 Codex 版本不支持账号或额度接口，请更新官方 CLI。");
                    throw new QueueThreadException(QueueFailureKind.Verification, "无法读取 Codex 账号：" + QueueTime.Truncate(ex.Message, 180));
                }
                throw new QueueThreadException(QueueFailureKind.NotSent, "读取账号或额度连接失败：" + QueueTime.Truncate(ex.Message, 160));
            }
        }

        static Identity ParseIdentity(Dictionary<string, object> response)
        {
            var account = ThreadRpc.GetMap(response, "account");
            return new Identity
            {
                Type = ThreadRpc.GetString(account, "type", "none"),
                Email = ThreadRpc.GetString(account, "email", ""),
                Plan = ThreadRpc.GetString(account, "planType", ""),
                Workspace = ThreadRpc.GetString(account, "workspaceId", ThreadRpc.GetString(account, "accountId", "")),
                WorkspaceName = ThreadRpc.GetString(account, "workspaceName", "")
            };
        }

        public ThreadTargetInfo InspectThread(string threadId)
        {
            RequireConnected();
            var info = new ThreadTargetInfo { ThreadId = threadId ?? "" };
            if (String.IsNullOrEmpty(threadId)) return info;
            try
            {
                var archived = rpc.Call("thread/list", new Dictionary<string, object>
                {
                    { "archived", true }, { "includedThreadIds", new object[] { threadId } }, { "limit", 1 }, { "currentAccountOnly", true }
                }, 20000);
                foreach (object row in (ThreadRpc.GetList(archived, "data") ?? new List<object>()))
                {
                    var map = row as Dictionary<string, object>;
                    if (map != null && ThreadRpc.GetString(map, "id", "") == threadId)
                    {
                        info.Exists = true; info.Archived = true; info.Title = ThreadTitle(map);
                        info.Cwd = ThreadRpc.GetString(map, "cwd", "");
                        return info;
                    }
                }
            }
            catch (ThreadRpcException ex)
            {
                if (ex.Kind == "Rpc" && ex.Code == -32601) throw new QueueThreadException(QueueFailureKind.Unavailable, "此 Codex 版本不支持本地线程列表，请更新官方 CLI。");
                throw MapInspectError(ex);
            }
            Dictionary<string, object> thread = null;
            try
            {
                var read = rpc.Call("thread/read", new Dictionary<string, object> { { "threadId", threadId }, { "includeTurns", false } }, 20000);
                thread = ThreadRpc.GetMap(read, "thread");
            }
            catch (ThreadRpcException ex)
            {
                if (ex.Kind == "Rpc")
                {
                    if (ex.Code == -32601) throw new QueueThreadException(QueueFailureKind.Unavailable, "此 Codex 版本不支持本地线程读取，请更新官方 CLI。");
                    info.Exists = false; info.Message = QueueTime.Truncate(ex.Message, 180);
                    return info;
                }
                throw MapInspectError(ex);
            }
            if (thread == null) { info.Exists = false; info.Message = "未找到该对话"; return info; }
            string returnedId = ThreadRpc.GetString(thread, "id", "");
            if (!String.IsNullOrEmpty(returnedId) && !String.Equals(returnedId, threadId, StringComparison.Ordinal))
            {
                info.Exists = false;
                info.Message = "返回的对话标识与请求不一致";
                return info;
            }
            info.Exists = true;
            info.Title = ThreadTitle(thread);
            info.Cwd = ThreadRpc.GetString(thread, "cwd", "");
            info.Preview = QueueTime.Truncate(ThreadRpc.GetString(thread, "preview", ""), 240);
            info.UpdatedUtcTicks = SecondsToTicks(ThreadRpc.GetDouble(thread, "updatedAt", 0));
            var status = ThreadRpc.GetMap(thread, "status");
            info.StatusText = ThreadRpc.GetString(status, "type", "unknown");
            info.Busy = info.StatusText == "active";
            try
            {
                var turns = rpc.Call("thread/turns/list", new Dictionary<string, object> { { "threadId", threadId }, { "limit", 1 } }, 25000);
                var data = ThreadRpc.GetList(turns, "data");
                if (data != null && data.Count > 0)
                {
                    var last = data[0] as Dictionary<string, object>;
                    if (last != null) info.LastTurnId = ThreadRpc.GetString(last, "id", "");
                }
            }
            catch (ThreadRpcException ex)
            {
                if (ex.Kind == "Rpc" && ex.Code == -32601) throw new QueueThreadException(QueueFailureKind.Unavailable, "此 Codex 版本不支持读取对话轮次，请更新官方 CLI。");
                throw MapInspectError(ex);
            }
            return info;
        }

        QueueThreadException MapInspectError(ThreadRpcException ex)
        {
            if (ex.Kind == "Rpc") return new QueueThreadException(QueueFailureKind.Verification, "无法读取原对话：" + QueueTime.Truncate(ex.Message, 180));
            return new QueueThreadException(QueueFailureKind.NotSent, "读取原对话连接失败：" + QueueTime.Truncate(ex.Message, 160));
        }

        static string ThreadTitle(Dictionary<string, object> thread)
        {
            string name = ThreadRpc.GetString(thread, "name", "");
            if (!String.IsNullOrWhiteSpace(name)) return QueueTime.Truncate(name.Trim(), 80);
            string preview = QueueTime.Truncate((ThreadRpc.GetString(thread, "preview", "") ?? "").Replace("\r", " ").Replace("\n", " "), 80);
            return preview.Length > 0 ? preview : "未命名对话";
        }

        static long SecondsToTicks(double seconds)
        {
            if (seconds <= 0) return 0;
            try
            {
                var epoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
                if (seconds > 253402300799) return 0;
                return epoch.AddSeconds(seconds).UtcDateTime.Ticks;
            }
            catch (ArgumentOutOfRangeException) { return 0; }
        }

        public List<ThreadChoice> ListThreads(string cwd)
        {
            RequireConnected();
            var list = new List<ThreadChoice>();
            string cursor = null;
            try
            {
                for (int page = 0; page < 5 && list.Count < 300; page++)
                {
                    var parameters = new Dictionary<string, object>
                    {
                        { "limit", 100 }, { "currentAccountOnly", true }, { "archived", false }
                    };
                    if (!String.IsNullOrEmpty(cursor)) parameters["cursor"] = cursor;
                    var result = rpc.Call("thread/list", parameters, 25000);
                    var data = ThreadRpc.GetList(result, "data") ?? new List<object>();
                    foreach (object row in data)
                    {
                        var map = row as Dictionary<string, object>;
                        if (map == null) continue;
                        string threadCwd = ThreadRpc.GetString(map, "cwd", "");
                        if (!String.IsNullOrWhiteSpace(cwd) && !QueueTime.SamePath(threadCwd, cwd)) continue;
                        var status = ThreadRpc.GetMap(map, "status");
                        list.Add(new ThreadChoice
                        {
                            Id = ThreadRpc.GetString(map, "id", ""),
                            Title = ThreadTitle(map),
                            Cwd = threadCwd,
                            Preview = QueueTime.Truncate(ThreadRpc.GetString(map, "preview", ""), 300),
                            UpdatedUtcTicks = SecondsToTicks(ThreadRpc.GetDouble(map, "updatedAt", 0)),
                            Status = ThreadRpc.GetString(status, "type", "")
                        });
                    }
                    cursor = ThreadRpc.GetString(result, "nextCursor", null);
                    if (String.IsNullOrEmpty(cursor)) break;
                }
            }
            catch (ThreadRpcException ex)
            {
                if (ex.Kind == "Rpc")
                {
                    if (ex.Code == -32601) throw new QueueThreadException(QueueFailureKind.Unavailable, "此 Codex 版本不支持本地线程列表，请更新官方 CLI。");
                    throw new QueueThreadException(QueueFailureKind.Verification, "无法列出本地对话：" + QueueTime.Truncate(ex.Message, 180));
                }
                throw new QueueThreadException(QueueFailureKind.NotSent, "列出本地对话连接失败：" + QueueTime.Truncate(ex.Message, 160));
            }
            return list.OrderByDescending(t => t.UpdatedUtcTicks).ToList();
        }

        public string EnsureExistingThread(string threadId, string cwd, bool readOnly)
        {
            RequireConnected();
            var parameters = new Dictionary<string, object>
            {
                { "threadId", threadId }, { "cwd", QueueTime.NormalizePath(cwd) },
                { "sandbox", readOnly ? "read-only" : "workspace-write" }, { "approvalPolicy", "on-request" }
            };
            try
            {
                var result = rpc.Call("thread/resume", parameters, 35000);
                var thread = ThreadRpc.GetMap(result, "thread");
                if (thread == null) throw new QueueThreadException(QueueFailureKind.Verification, "恢复原对话时没有返回线程信息。");
                string returnedId = ThreadRpc.GetString(thread, "id", "");
                string returnedCwd = ThreadRpc.GetString(thread, "cwd", "");
                if (returnedId != threadId) throw new QueueThreadException(QueueFailureKind.Verification, "恢复的对话标识与任务不一致，已停止发送。");
                if (!String.IsNullOrWhiteSpace(returnedCwd) && !QueueTime.SamePath(returnedCwd, cwd))
                    throw new QueueThreadException(QueueFailureKind.Verification, "恢复的对话目录与任务目录不一致，已停止发送。");
                return returnedId;
            }
            catch (QueueThreadException) { throw; }
            catch (ThreadRpcException ex)
            {
                if (ex.Kind == "Rpc")
                {
                    if (ex.Code == -32601) throw new QueueThreadException(QueueFailureKind.Unavailable, "此 Codex 版本不支持恢复本地对话，请更新官方 CLI。");
                    throw new QueueThreadException(QueueFailureKind.Verification, "无法恢复原对话：" + QueueTime.Truncate(ex.Message, 180));
                }
                throw new QueueThreadException(QueueFailureKind.NotSent, "恢复原对话连接失败：" + QueueTime.Truncate(ex.Message, 160));
            }
        }

        public string CreateThread(string cwd, bool readOnly, Action<string> persistThreadId)
        {
            RequireConnected();
            string normalized = QueueTime.NormalizePath(cwd);
            var parameters = new Dictionary<string, object>
            {
                { "cwd", normalized }, { "sandbox", readOnly ? "read-only" : "workspace-write" }, { "approvalPolicy", "on-request" }
            };
            Dictionary<string, object> result;
            try { result = rpc.Call("thread/start", parameters, 35000); }
            catch (ThreadRpcException ex)
            {
                if (ex.Kind == "Rpc")
                {
                    if (ex.Code == -32601) throw new QueueThreadException(QueueFailureKind.Unavailable, "此 Codex 版本不支持新建本地对话，请更新官方 CLI。");
                    throw new QueueThreadException(QueueFailureKind.NotSent, "无法新建对话：" + QueueTime.Truncate(ex.Message, 180));
                }
                throw new QueueThreadException(QueueFailureKind.NotSent, "新建对话连接失败：" + QueueTime.Truncate(ex.Message, 160));
            }
            var thread = ThreadRpc.GetMap(result, "thread");
            if (thread == null) throw new QueueThreadException(QueueFailureKind.NotSent, "新线程没有返回线程信息。");
            string id = ThreadRpc.GetString(thread, "id", "");
            string returnedCwd = ThreadRpc.GetString(thread, "cwd", "");
            if (String.IsNullOrEmpty(id)) throw new QueueThreadException(QueueFailureKind.NotSent, "新线程没有返回编号。");
            if (!String.IsNullOrWhiteSpace(returnedCwd) && !QueueTime.SamePath(returnedCwd, normalized))
                throw new QueueThreadException(QueueFailureKind.Verification, "新线程返回的目录与任务目录不一致，已停止发送。");
            if (persistThreadId != null) persistThreadId(id);
            return id;
        }

        void TryInterrupt(string threadId, string turnId)
        {
            if (String.IsNullOrEmpty(threadId) || String.IsNullOrEmpty(turnId)) return;
            try
            {
                rpc.Call("turn/interrupt", new Dictionary<string, object> { { "threadId", threadId }, { "turnId", turnId } }, 6000);
            }
            catch (Exception) { }
        }

        public TurnOutcome SendTurn(string threadId, string prompt, Action<string> persistTurnId, Action<RunEventInfo> onEvent, Func<bool> stopRequested)
        {
            RequireConnected();
            stopFlag = false;
            interruptSent = 0;
            activeThreadId = threadId;
            activeTurnId = "";
            lastAgentMessageLength = 0;
            var parameters = new Dictionary<string, object>
            {
                { "threadId", threadId },
                { "input", new object[] { new Dictionary<string, object> { { "type", "text" }, { "text", prompt ?? "" } } } },
                { "approvalPolicy", "on-request" }
            };
            Dictionary<string, object> result;
            try { result = rpc.Call("turn/start", parameters, 60000); }
            catch (ThreadRpcException ex)
            {
                if (ex.Kind == "Rpc")
                {
                    if (ex.Code == -32601) throw new QueueThreadException(QueueFailureKind.Unavailable, "此 Codex 版本不支持发送本地轮次，请更新官方 CLI。");
                    throw new QueueThreadException(QueueFailureKind.Verification, "服务端拒绝开始本轮：" + QueueTime.Truncate(ex.Message, 180));
                }
                throw new QueueThreadException(QueueFailureKind.Unknown, "发送轮次后连接异常，回执不明：" + QueueTime.Truncate(ex.Message, 140));
            }
            var turn = ThreadRpc.GetMap(result, "turn");
            string turnId = ThreadRpc.GetString(turn, "id", "");
            if (String.IsNullOrEmpty(turnId)) throw new QueueThreadException(QueueFailureKind.Unknown, "服务端没有返回轮次编号，回执不明。");
            activeTurnId = turnId;
            lastStopTicks = 0;
            persistTurnId(turnId);
            return WaitForCompletion(threadId, turnId, onEvent, stopRequested, null);
        }

        public TurnOutcome ResumeWait(string threadId, string turnId, Action<RunEventInfo> onEvent, Func<bool> stopRequested)
        {
            RequireConnected();
            stopFlag = false; interruptSent = 0;
            activeThreadId = threadId; activeTurnId = turnId;
            lastStopTicks = 0;
            RequireConnected();
            long deadline = DateTime.UtcNow.Ticks + TimeSpan.FromHours(4).Ticks;
            while (DateTime.UtcNow.Ticks < deadline)
            {
                if (rpc.Dead) throw new QueueThreadException(QueueFailureKind.Unknown, "Codex 连接中断，无法恢复监听：" + rpc.DeadReason);
                if ((stopFlag || (stopRequested != null && stopRequested())) && Interlocked.Exchange(ref interruptSent, 1) == 0)
                {
                    lastStopTicks = DateTime.UtcNow.Ticks;
                    string tId = activeThreadId, turn = activeTurnId;
                    Task.Run(delegate { TryInterrupt(tId, turn); });
                    onEvent(new RunEventInfo { Kind = "progress", Text = "已请求停止，等待服务端确认终态" });
                }
                if (lastStopTicks > 0 && DateTime.UtcNow.Ticks - lastStopTicks > TimeSpan.FromSeconds(45).Ticks)
                    throw new QueueThreadException(QueueFailureKind.Unknown, "停止请求未获确认，连接仍在等待终态。");
                Dictionary<string, object> turnInfo = FindTurn(threadId, turnId);
                if (turnInfo == null) throw new QueueThreadException(QueueFailureKind.Unknown, "无法在上次对话中找到对应轮次，回执不明。");
                string status = ThreadRpc.GetString(turnInfo, "status", "");
                if (status != "inProgress")
                {
                    TurnOutcome mapped = MapTurnOutcome(turnInfo, stopRequested != null && stopRequested());
                    if (String.IsNullOrEmpty(mapped.FinalMessage)) mapped.FinalMessage = ExtractFinalMessage(turnInfo);
                    return mapped;
                }
                if (onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "正在等待服务端完成上次轮次" });
                SleepChecking(3000, delegate { return rpc.Dead; });
            }
            throw new QueueThreadException(QueueFailureKind.Unknown, "恢复监听超时，未获得轮次终态。");
        }

        Dictionary<string, object> FindTurn(string threadId, string turnId)
        {
            string cursor = null;
            for (int page = 0; page < 4; page++)
            {
                var parameters = new Dictionary<string, object> { { "threadId", threadId }, { "limit", 20 } };
                if (!String.IsNullOrEmpty(cursor)) parameters["cursor"] = cursor;
                var result = rpc.Call("thread/turns/list", parameters, 25000);
                var data = ThreadRpc.GetList(result, "data") ?? new List<object>();
                foreach (object row in data)
                {
                    var map = row as Dictionary<string, object>;
                    if (map != null && ThreadRpc.GetString(map, "id", "") == turnId) return map;
                }
                cursor = ThreadRpc.GetString(result, "nextCursor", null);
                if (String.IsNullOrEmpty(cursor)) break;
            }
            return null;
        }

        static void SleepChecking(int totalMs, Func<bool> abort)
        {
            int slept = 0;
            while (slept < totalMs)
            {
                if (abort != null && abort()) return;
                Thread.Sleep(200);
                slept += 200;
            }
        }

        TurnOutcome WaitForCompletion(string threadId, string turnId, Action<RunEventInfo> onEvent, Func<bool> stopRequested, Dictionary<string, object> initialTurn)
        {
            long deadline = DateTime.UtcNow.Ticks + TimeSpan.FromHours(4).Ticks;
            string lastAgentText = "";
            while (DateTime.UtcNow.Ticks < deadline)
            {
                if (rpc.Dead) throw new QueueThreadException(QueueFailureKind.Unknown, "Codex 连接中断，回执不明：" + rpc.DeadReason);
                bool wantStop = stopFlag || (stopRequested != null && stopRequested());
                if (wantStop && Interlocked.Exchange(ref interruptSent, 1) == 0)
                {
                    lastStopTicks = DateTime.UtcNow.Ticks;
                    string tId = activeThreadId, turn = activeTurnId;
                    Task.Run(delegate { TryInterrupt(tId, turn); });
                    if (onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "已请求停止，等待服务端确认终态" });
                }
                if (lastStopTicks > 0 && DateTime.UtcNow.Ticks - lastStopTicks > TimeSpan.FromSeconds(45).Ticks)
                    throw new QueueThreadException(QueueFailureKind.Unknown, "停止请求未获确认，连接仍在等待终态。");
                Dictionary<string, object> ev;
                if (!rpc.WaitEvent(250, out ev))
                {
                    if (onEvent != null && lastAgentMessageLength == 0) { }
                    continue;
                }
                if (ev == null) continue;
                string method = ThreadRpc.GetString(ev, "method", "");
                var p = ThreadRpc.GetMap(ev, "params");
                if (ev.ContainsKey("id") && !String.IsNullOrEmpty(method))
                {
                    // Server request (approval / user input / auth refresh): never answer automatically.
                    string reason = ApprovalReason(method, p);
                    if (onEvent != null) onEvent(new RunEventInfo { Kind = "approval", Text = reason });
                    TryInterrupt(threadId, turnId);
                    return new TurnOutcome { Kind = OutcomeKinds.Approval, TurnId = turnId, Message = reason, ErrorCode = "approval", Summary = "需要人工审批，未自动同意并已请求中断本轮：" + reason };
                }
                if (method == "turn/completed")
                {
                    var turn = ThreadRpc.GetMap(p, "turn");
                    string evThread = ThreadRpc.GetString(p, "threadId", "");
                    if (turn != null && (String.IsNullOrEmpty(evThread) || evThread == threadId) && ThreadRpc.GetString(turn, "id", "") == turnId)
                    {
                        TurnOutcome outcome = MapTurnOutcome(turn, stopRequested != null && stopRequested());
                        if (String.IsNullOrEmpty(outcome.FinalMessage)) outcome.FinalMessage = ExtractFinalMessage(turn, lastAgentText);
                        return outcome;
                    }
                }
                else if (method == "item/completed")
                {
                    var item = ThreadRpc.GetMap(p, "item");
                    string type = ThreadRpc.GetString(item, "type", "");
                    if (type == "agentMessage")
                    {
                        string text = ThreadRpc.GetString(item, "text", "");
                        if (!String.IsNullOrEmpty(text)) lastAgentText = text;
                        if (onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "已生成回复（" + (text ?? "").Length + " 字）" });
                    }
                }
                else if (method == "item/started")
                {
                    var item = ThreadRpc.GetMap(p, "item");
                    string type = ThreadRpc.GetString(item, "type", "");
                    if (type == "commandExecution") { if (onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "正在执行命令" }); }
                    else if (type == "fileChange") { if (onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "正在修改文件" }); }
                    else if (type == "webSearch") { if (onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "正在搜索网页" }); }
                    else if (type == "mcpToolCall") { if (onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "正在调用工具" }); }
                }
                else if (method == "error")
                {
                    var err = ThreadRpc.GetMap(p, "error");
                    string msg = ThreadRpc.GetString(err, "message", "");
                    if (!String.IsNullOrEmpty(msg) && onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "服务端提示：" + QueueModel.MaskText(msg, 60) });
                }
            }
            throw new QueueThreadException(QueueFailureKind.Unknown, "等待轮次完成超时，回执不明。");
        }

        string ApprovalReason(string method, Dictionary<string, object> p)
        {
            string reason = "";
            if (p != null)
            {
                if (p.ContainsKey("reason") && p["reason"] != null) reason = Convert.ToString(p["reason"], CultureInfo.InvariantCulture);
                else if (p.ContainsKey("command") && p["command"] != null) reason = "命令 " + Convert.ToString(p["command"], CultureInfo.InvariantCulture);
                else if (p.ContainsKey("itemId") && p["itemId"] != null) reason = "项目 " + Convert.ToString(p["itemId"], CultureInfo.InvariantCulture);
            }
            string label = String.IsNullOrEmpty(method) ? "服务端请求" : method;
            string text = QueueModel.MaskText(label + (reason.Length > 0 ? "：" + reason : ""), 160);
            return text;
        }

        TurnOutcome MapTurnOutcome(Dictionary<string, object> turn, bool stopRequested)
        {
            var outcome = new TurnOutcome();
            outcome.TurnId = ThreadRpc.GetString(turn, "id", "");
            string status = ThreadRpc.GetString(turn, "status", "");
            var error = ThreadRpc.GetMap(turn, "error");
            string errorMessage = error == null ? "" : QueueModel.MaskText(ThreadRpc.GetString(error, "message", "服务端返回错误"), 200);
            object errorInfo = error != null && error.ContainsKey("codexErrorInfo") ? error["codexErrorInfo"] : null;
            string infoText = errorInfo == null ? "" : (errorInfo as string ?? new JavaScriptSerializer().Serialize(errorInfo));
            if (status == "completed" && error == null)
            {
                outcome.Kind = OutcomeKinds.Completed;
                return outcome;
            }
            if (status == "interrupted")
            {
                outcome.Kind = OutcomeKinds.Interrupted;
                outcome.Message = errorMessage.Length > 0 ? errorMessage : "轮次被中断";
                return outcome;
            }
            outcome.Kind = OutcomeKinds.Failed;
            outcome.Message = errorMessage.Length > 0 ? errorMessage : (status == "completed" ? "服务端返回了错误" : "轮次失败：" + (String.IsNullOrEmpty(status) ? "未知状态" : status));
            if (IsQuotaError(infoText, errorMessage))
            {
                outcome.Kind = OutcomeKinds.QuotaExhausted;
                outcome.ErrorCode = "usageLimitExceeded";
                outcome.Summary = "额度不足，本轮中断。";
            }
            else if (infoText.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     errorMessage.IndexOf("unauthorized", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     errorMessage.IndexOf("login", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                outcome.ErrorCode = "unauthorized";
            }
            else outcome.ErrorCode = infoText.Length > 0 ? QueueModel.MaskText(infoText, 60) : "failed";
            return outcome;
        }

        static bool IsQuotaError(string infoText, string message)
        {
            string text = (infoText ?? "") + " " + (message ?? "");
            if (text.IndexOf("usageLimitExceeded", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (text.IndexOf("rateLimitExceeded", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (text.IndexOf("sessionBudgetExceeded", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (message != null)
            {
                string m = message.ToLowerInvariant();
                if (m.Contains("usage limit") || m.Contains("rate limit") || m.Contains("quota") || m.Contains("too many requests") || m.Contains("429")) return true;
            }
            return false;
        }

        static string ExtractFinalMessage(Dictionary<string, object> turn, string fallback = null)
        {
            var items = ThreadRpc.GetList(turn, "items");
            string last = "";
            if (items != null)
            {
                // Last completed agent message is extracted below.
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i] as Dictionary<string, object>;
                    if (item == null) continue;
                    if (ThreadRpc.GetString(item, "type", "") == "agentMessage")
                    {
                        string text = ThreadRpc.GetString(item, "text", "");
                        if (!String.IsNullOrEmpty(text)) last = text;
                    }
                }
            }
            if (String.IsNullOrEmpty(last)) last = fallback ?? "";
            return QueueTime.Truncate(last, 20000);
        }

        public void RequestStop()
        {
            stopFlag = true;
            if (Interlocked.Exchange(ref interruptSent, 1) == 0)
            {
                lastStopTicks = DateTime.UtcNow.Ticks;
                string tId = activeThreadId, turn = activeTurnId;
                Task.Run(delegate { TryInterrupt(tId, turn); });
            }
        }

        public void Abort()
        {
            try { if (rpc != null) rpc.Abort(); } catch { }
        }

        public void Dispose()
        {
            try { if (rpc != null) rpc.Dispose(); } catch { }
            rpc = null;
        }
    }

    // ---------------------------------------------------------------------- demo mode gateway (in-memory, no process)

    sealed class DemoQueueGateway : IQueueGateway
    {
        static readonly object demoLock = new object();
        internal static readonly Dictionary<string, string> demoThreadCwds = new Dictionary<string, string>();
        internal static readonly Dictionary<string, string> demoThreadTurns = new Dictionary<string, string>();

        internal static void RecordTurn(string threadId, string turnId)
        {
            lock (demoLock) { demoThreadTurns[threadId] = turnId; }
        }

        internal static void RecordCwd(string threadId, string cwd)
        {
            lock (demoLock) { demoThreadCwds[threadId] = cwd; }
        }

        static string ProfileDir
        {
            get
            {
                string dir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return String.IsNullOrEmpty(dir) ? Path.GetTempPath() : dir;
            }
        }

        static QueueAccountInfo DemoAccount()
        {
            var identity = new Identity { Type = "chatgpt", Email = "preview@example.com", Plan = "plus", Workspace = "", WorkspaceName = "" };
            var bucket = new QuotaBucket { Id = "codex" };
            bucket.Windows.Add(new WindowLimit { Minutes = 300, Used = 30 });
            bucket.Windows.Add(new WindowLimit { Minutes = 10080, Used = 40 });
            var data = new QuotaData { Account = identity, Primary = bucket, Fetched = DateTimeOffset.Now };
            return new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(data) ?? "", Label = identity.Display, Workspace = "默认工作区", Plan = "plus · codex" };
        }

        static List<ThreadChoice> DemoChoices()
        {
            DateTimeOffset now = DateTimeOffset.Now;
            long ticks = now.UtcDateTime.Ticks;
            lock (demoLock)
            {
                return new List<ThreadChoice>
                {
                    new ThreadChoice { Id = "demo-thread-0001", Title = "演示对话：整理项目进度", Cwd = ProfileDir,
                        Preview = "列出已完成改动与待验证项", UpdatedUtcTicks = ticks - TimeSpan.FromHours(2).Ticks, Status = "notLoaded" },
                    new ThreadChoice { Id = "demo-thread-0002", Title = "演示对话：复查灵感编辑器", Cwd = ProfileDir,
                        Preview = "验证长文本保存、搜索后修改和窄窗口切换", UpdatedUtcTicks = ticks - TimeSpan.FromDays(1).Ticks, Status = "notLoaded" }
                };
            }
        }

        static ThreadTargetInfo DemoInspect(string threadId)
        {
            var info = new ThreadTargetInfo { ThreadId = threadId ?? "", Exists = false };
            if (String.IsNullOrEmpty(threadId)) return info;
            ThreadChoice choice = DemoChoices().FirstOrDefault(c => c.Id == threadId);
            lock (demoLock)
            {
                string cwd;
                if (!demoThreadCwds.TryGetValue(threadId, out cwd)) cwd = choice == null ? null : choice.Cwd;
                if (cwd == null && choice == null) return info;
                string lastTurn;
                if (!demoThreadTurns.TryGetValue(threadId, out lastTurn)) lastTurn = "demo-turn-1";
                info.Exists = true;
                info.Cwd = cwd;
                info.Title = choice == null ? "演示新建对话" : choice.Title;
                info.LastTurnId = lastTurn;
                info.StatusText = "idle";
                info.Preview = choice == null ? "（演示）新建的本地对话" : choice.Preview;
                info.UpdatedUtcTicks = choice == null ? DateTimeOffset.UtcNow.UtcDateTime.Ticks : choice.UpdatedUtcTicks;
            }
            return info;
        }

        public bool IsAvailable(out string reason) { reason = ""; return true; }

        public IQueueSession Open() { return new DemoQueueSession(); }

        public List<ThreadChoice> ListThreads(string cwd, out string error)
        {
            error = "";
            return DemoChoices().Where(c => String.IsNullOrWhiteSpace(cwd) || QueueTime.SamePath(c.Cwd, cwd)).ToList();
        }

        public ThreadTargetInfo Inspect(string threadId) { return DemoInspect(threadId); }

        public RuntimeProbeInfo Probe()
        {
            return new RuntimeProbeInfo { Available = true, Reason = "", Detail = "演示运行时（不访问本机 Codex，不发送真实消息）", Version = "demo", Path = "", ProbedAt = DateTimeOffset.UtcNow };
        }

        public void Dispose() { }
    }

    sealed class DemoQueueSession : IQueueSession
    {
        static int turnCounter = 100;
        volatile bool stopFlag;

        public QueueAccountInfo ReadAccount() { return DemoAccountInfoRefresh(); }

        static QueueAccountInfo DemoAccountInfoRefresh()
        {
            var identity = new Identity { Type = "chatgpt", Email = "preview@example.com", Plan = "plus", Workspace = "", WorkspaceName = "" };
            var bucket = new QuotaBucket { Id = "codex" };
            bucket.Windows.Add(new WindowLimit { Minutes = 300, Used = 30 });
            bucket.Windows.Add(new WindowLimit { Minutes = 10080, Used = 40 });
            var data = new QuotaData { Account = identity, Primary = bucket, Fetched = DateTimeOffset.Now };
            return new QueueAccountInfo { ScopeKey = UsageHistory.ScopeKey(data) ?? "", Label = identity.Display, Workspace = "默认工作区", Plan = "plus · codex" };
        }

        public ThreadTargetInfo InspectThread(string threadId)
        {
            return new DemoQueueGateway().Inspect(threadId);
        }

        public List<ThreadChoice> ListThreads(string cwd)
        {
            string error;
            return new DemoQueueGateway().ListThreads(cwd, out error);
        }

        public string EnsureExistingThread(string threadId, string cwd, bool readOnly) { return threadId; }

        public string CreateThread(string cwd, bool readOnly, Action<string> persistThreadId)
        {
            string id = "demo-thread-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            DemoQueueGateway.RecordCwd(id, cwd);
            if (persistThreadId != null) persistThreadId(id);
            return id;
        }

        public TurnOutcome SendTurn(string threadId, string prompt, Action<string> persistTurnId, Action<RunEventInfo> onEvent, Func<bool> stopRequested)
        {
            stopFlag = false;
            string turnId = "demo-turn-" + Interlocked.Increment(ref turnCounter);
            DemoQueueGateway.RecordTurn(threadId, turnId);
            persistTurnId(turnId);
            if (onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "（演示）正在生成模拟结果" });
            for (int i = 0; i < 6 && !stopFlag && !(stopRequested != null && stopRequested()); i++) Thread.Sleep(120);
            bool stopped = stopFlag || (stopRequested != null && stopRequested());
            if (stopped)
                return new TurnOutcome { Kind = OutcomeKinds.Interrupted, TurnId = turnId, Message = "（演示）已停止", Summary = "（演示）停止已确认。" };
            string final = "（演示）已完成模拟执行，未访问网络，也未向真实对话发送消息。\r\n原始任务长度：" + ((prompt ?? "").Length) + " 字符。";
            return new TurnOutcome
            {
                Kind = OutcomeKinds.Completed, TurnId = turnId,
                FinalMessage = final, Summary = "（演示）已完成模拟执行。"
            };
        }

        public TurnOutcome ResumeWait(string threadId, string turnId, Action<RunEventInfo> onEvent, Func<bool> stopRequested)
        {
            if (onEvent != null) onEvent(new RunEventInfo { Kind = "progress", Text = "（演示）恢复监听上次轮次" });
            Thread.Sleep(200);
            return new TurnOutcome
            {
                Kind = OutcomeKinds.Completed, TurnId = turnId,
                FinalMessage = "（演示）已恢复监听：上次轮次已完成。",
                Summary = "（演示）恢复监听完成。"
            };
        }

        public void RequestStop() { stopFlag = true; }
        public void Abort() { stopFlag = true; }
        public void Dispose() { }
    }
}
