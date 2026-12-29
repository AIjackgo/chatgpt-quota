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
    enum ConnectionFailure { Service, Missing, Start, Protocol, Unsupported, SignedOut, OtherLogin }

    class WidgetError : Exception
    {
        public readonly ConnectionFailure Kind;
        public WidgetError(string message, ConnectionFailure kind = ConnectionFailure.Service) : base(message) { Kind = kind; }
    }

    sealed class CodexConnectionError : WidgetError
    {
        public readonly CodexSource Installation;
        public readonly string[] Checks;
        public CodexConnectionError(WidgetError reason, CodexSource source, IEnumerable<string> checks)
            : base(reason.Message, reason.Kind)
        {
            Installation = source;
            Checks = checks.ToArray();
        }
    }

    sealed class AccountTransitionError : WidgetError
    {
        public AccountTransitionError() : base("账号正在切换，稍后重试") { }
    }

    sealed class Identity
    {
        public string Type, Email, Plan, Workspace, WorkspaceName;
        public bool IsChatGpt { get { return Type == "chatgpt" || Type == "chatgptAuthTokens"; } }
        public bool Matches(Identity other)
        {
            return other != null && Type == other.Type && Email == other.Email && Plan == other.Plan &&
                Workspace == other.Workspace && WorkspaceName == other.WorkspaceName;
        }
        public string Display
        {
            get
            {
                int at = Email.IndexOf('@');
                if (at < 1) return "ChatGPT 账号";
                string domain = Email.Substring(at + 1);
                string part = domain.Substring(0, Math.Min(1, domain.Length));
                return Email.Substring(0, 1) + "***@" + part + "***" + (domain.Contains(".") ? domain.Substring(domain.LastIndexOf('.')) : "");
            }
        }
    }

    sealed class WindowLimit
    {
        public int Minutes;
        public double? Used;
        public DateTimeOffset? Reset;
        public double? Remaining { get { return Used.HasValue ? (double?)(100 - Used.Value) : null; } }
        public bool AwaitingReset { get { return Reset.HasValue && Reset.Value <= DateTimeOffset.UtcNow; } }
        public string ShortLabel
        {
            get
            {
                if (Minutes == 10080) return "周";
                if (Minutes == 0) return "额度";
                if (Minutes % 1440 == 0) return (Minutes / 1440) + "d";
                if (Minutes % 60 == 0) return (Minutes / 60) + "h";
                return Minutes + "m";
            }
        }
        public string Label
        {
            get
            {
                if (Minutes == 10080) return "周额度";
                if (Minutes == 0) return "额度";
                if (Minutes % 1440 == 0) return (Minutes / 1440) + " 天";
                if (Minutes % 60 == 0) return (Minutes / 60) + " 小时";
                return Minutes + " 分钟";
            }
        }
        public static string Percent(double? value)
        {
            if (!value.HasValue) return "—";
            double n = value.Value;
            if (n > 0 && n < 1) return "<1%";
            if (n > 99 && n < 100) return ">99%";
            return n.ToString("0.#", CultureInfo.InvariantCulture) + "%";
        }
    }

    sealed class QuotaBucket
    {
        public string Id, Name;
        public readonly List<WindowLimit> Windows = new List<WindowLimit>();
        public string Display { get { return Id == "codex" ? "Codex" : (String.IsNullOrEmpty(Name) ? Id : Name); } }
    }

    sealed class QuotaData
    {
        public Identity Account;
        public string AccountId;
        public QuotaBucket Primary;
        public List<QuotaBucket> Extras;
        public DateTimeOffset Fetched;
        public long LatencyMs;
        public CodexSource Source;
    }

    static class Codex
    {
        public const string SetupLink = "https://developers.openai.com/codex/cli/";
        public const string UsageSettingsLink = "https://chatgpt.com/codex/settings/usage";
        public const string UsageLink = "https://help.openai.com/en/articles/20001625-understanding-chatgpt-and-codex-shared-usage-limits";
        static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static ProcessStartInfo CreateStartInfo(string path, string command)
        {
            var start = new ProcessStartInfo(path, command) { WorkingDirectory = Profile, UseShellExecute = false };
            string home = start.EnvironmentVariables["CODEX_HOME"];
            if (String.IsNullOrWhiteSpace(home))
                home = Environment.GetEnvironmentVariable("CODEX_HOME", EnvironmentVariableTarget.User);
            start.EnvironmentVariables["CODEX_HOME"] = String.IsNullOrWhiteSpace(home)
                ? Path.Combine(Profile, ".codex") : Environment.ExpandEnvironmentVariables(home);
            return start;
        }

        public static QuotaData Read(string preferred, CodexSource previous, Action<Identity> onIdentity, CancellationToken stop)
        {
            var checks = new List<string>();
            CodexConnectionError best = null;
            Identity requiredIdentity = null;
            foreach (var source in CodexInstallations.Find(preferred, previous))
            {
                stop.ThrowIfCancellationRequested();
                Identity authenticated = null;
                try
                {
                    var data = ReadSource(source.Path, identity => {
                        if (identity != null && requiredIdentity != null && !identity.Matches(requiredIdentity))
                            throw new WidgetError("此安装登录了其他账号或工作区", ConnectionFailure.OtherLogin);
                        authenticated = identity;
                        onIdentity(identity);
                    }, stop);
                    data.Source = source;
                    return data;
                }
                catch (AccountTransitionError) { throw; }
                catch (WidgetError error)
                {
                    checks.Add(source.Label + " · " + error.Message);
                    if (error.Kind == ConnectionFailure.Unsupported && authenticated != null)
                    {
                        requiredIdentity = authenticated;
                        best = new CodexConnectionError(error, source, checks);
                        continue;
                    }
                    if (authenticated != null || error.Kind == ConnectionFailure.Service)
                        throw new CodexConnectionError(error, source, checks);
                    // Preserve the account and workspace when trying another binary for an unsupported API.
                    if (best == null || (requiredIdentity == null && FailurePriority(error.Kind) > FailurePriority(best.Kind)))
                        best = new CodexConnectionError(error, source, checks);
                }
            }
            if (best != null)
            {
                if (best.Kind == ConnectionFailure.SignedOut || best.Kind == ConnectionFailure.OtherLogin) onIdentity(null);
                throw new CodexConnectionError(best, best.Installation, checks);
            }
            var missing = new WidgetError(String.IsNullOrWhiteSpace(preferred) ? "未找到可启动的 Codex，请安装官方 CLI" :
                "手动选择的 Codex 已移动或删除", ConnectionFailure.Missing);
            throw new CodexConnectionError(missing, null, checks);
        }

        static int FailurePriority(ConnectionFailure kind)
        {
            if (kind == ConnectionFailure.SignedOut || kind == ConnectionFailure.OtherLogin) return 3;
            if (kind == ConnectionFailure.Unsupported) return 2;
            return 1;
        }

        static QuotaData ReadSource(string path, Action<Identity> onIdentity, CancellationToken stop)
        {
            using (var rpc = new Rpc(path, stop))
            {
                rpc.Call("initialize", new { clientInfo = new { name = "chatgpt_quota_widget", title = "ChatGPT Quota Widget",
                    version = typeof(Codex).Assembly.GetName().Version.ToString(3) } });
                rpc.Send(new { method = "initialized" });
                Identity identity = ReadIdentity(rpc);
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    rpc.BeginIdentityCheck();
                    if (!identity.IsChatGpt)
                        throw identity.Type == "none"
                            ? new WidgetError("Codex 尚未登录 ChatGPT", ConnectionFailure.SignedOut)
                            : new WidgetError("Codex 当前使用的登录方式无法读取会员额度", ConnectionFailure.OtherLogin);
                    onIdentity(identity);
                    var stopwatch = Stopwatch.StartNew();
                    var result = rpc.Call("account/rateLimits/read", null);
                    long latency = stopwatch.ElapsedMilliseconds;
                    Identity final = ReadIdentity(rpc);
                    if (!rpc.AccountChanged && identity.Matches(final))
                    {
                        QuotaData data = ParseLimits(result, final);
                        data.LatencyMs = latency;
                        return data;
                    }
                    onIdentity(null);
                    identity = final;
                }
                throw new AccountTransitionError();
            }
        }

        static Identity ReadIdentity(Rpc rpc)
        {
            var response = rpc.Call("account/read", new { refreshToken = false });
            var account = Map(Value(response, "account"));
            return new Identity {
                Type = StringValue(account, "type", "none"), Email = StringValue(account, "email", ""),
                Plan = StringValue(account, "planType", ""), Workspace = StringValue(account, "workspaceId", StringValue(account, "accountId", "")),
                WorkspaceName = StringValue(account, "workspaceName", "")
            };
        }

        internal static QuotaData ParseLimits(Dictionary<string, object> result, Identity identity)
        {
            var buckets = new Dictionary<string, QuotaBucket>(StringComparer.OrdinalIgnoreCase);
            var byId = Map(Value(result, "rateLimitsByLimitId"));
            if (byId != null)
                foreach (var entry in byId)
                {
                    var bucket = ParseBucket(Map(entry.Value), entry.Key);
                    if (bucket != null) buckets[entry.Key] = bucket;
                }
            var legacyRow = Map(Value(result, "rateLimits"));
            var legacy = ParseBucket(legacyRow, StringValue(legacyRow, "limitId", "codex"));
            QuotaBucket primary;
            buckets.TryGetValue("codex", out primary);
            if (legacy != null && !buckets.ContainsKey(legacy.Id)) buckets[legacy.Id] = legacy;
            if (primary == null && legacy != null) primary = buckets[legacy.Id];
            if (primary == null) primary = buckets.Values.OrderBy(b => b.Id, StringComparer.Ordinal).FirstOrDefault();
            if (primary == null) throw new WidgetError("当前没有可显示的额度周期");
            return new QuotaData { Account = identity, AccountId = StringValue(result, "accountId", ""), Primary = primary, Fetched = DateTimeOffset.Now,
                Extras = buckets.Values.Where(b => b != primary).ToList() };
        }

        static QuotaBucket ParseBucket(Dictionary<string, object> row, string id)
        {
            if (row == null) return null;
            var bucket = new QuotaBucket { Id = id, Name = StringValue(row, "limitName", "") };
            foreach (string key in new[] { "primary", "secondary" })
            {
                var item = Map(Value(row, key));
                if (item == null) continue;
                double? duration = Number(Value(item, "windowDurationMins"));
                double? used = Number(Value(item, "usedPercent"));
                double? stamp = Number(Value(item, "resetsAt"));
                var window = new WindowLimit {
                    Minutes = duration > 0 && duration <= Int32.MaxValue ? (int)duration.Value : 0,
                    Used = used.HasValue ? (double?)Math.Max(0, Math.Min(100, used.Value)) : null
                };
                if (stamp > 0 && stamp <= 253402300799)
                    window.Reset = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero).AddSeconds(stamp.Value);
                bucket.Windows.Add(window);
            }
            if (bucket.Windows.Count == 0) return null;
            return bucket;
        }

        static double? Number(object value)
        {
            if (value == null || value is bool) return null;
            double n;
            if (Double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float,
                CultureInfo.InvariantCulture, out n) && !Double.IsNaN(n) && !Double.IsInfinity(n)) return n;
            return null;
        }

        static Dictionary<string, object> Map(object value) { return value as Dictionary<string, object>; }
        static object Value(Dictionary<string, object> map, string key)
        {
            object value;
            return map != null && map.TryGetValue(key, out value) ? value : null;
        }
        static string StringValue(Dictionary<string, object> map, string key, string fallback)
        {
            return Value(map, key) as string ?? fallback;
        }

        sealed class Rpc : IDisposable
        {
            readonly Process process;
            readonly CancellationToken stop;
            readonly JavaScriptSerializer json = new JavaScriptSerializer();
            CancellationTokenRegistration cancellation;
            int nextId;
            public bool AccountChanged { get; private set; }
            public void BeginIdentityCheck() { AccountChanged = false; }

            public Rpc(string path, CancellationToken stop)
            {
                this.stop = stop;
                stop.ThrowIfCancellationRequested();
                var start = CreateStartInfo(path, "app-server");
                start.CreateNoWindow = true;
                start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
                start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
                process = new Process { StartInfo = start };
                process.ErrorDataReceived += delegate { };
                try
                {
                    process.Start();
                    process.BeginErrorReadLine();
                    cancellation = stop.Register(Stop);
                }
                catch (System.ComponentModel.Win32Exception error)
                {
                    Dispose();
                    string message = error.NativeErrorCode == 5 ? "Windows 拒绝从此位置启动 Codex（5）" :
                        error.NativeErrorCode == 193 || error.NativeErrorCode == 216 ? "此 Codex 不兼容当前 Windows 架构" :
                        "无法启动 Codex（Windows 错误 " + error.NativeErrorCode + "）";
                    throw new WidgetError(message, ConnectionFailure.Start);
                }
                catch (InvalidOperationException)
                {
                    Dispose();
                    throw new WidgetError("无法建立 Codex 进程连接", ConnectionFailure.Start);
                }
            }

            public void Send(object request)
            {
                try { process.StandardInput.WriteLine(json.Serialize(request)); process.StandardInput.Flush(); }
                catch (IOException) { throw new WidgetError("Codex 连接中断", ConnectionFailure.Protocol); }
            }

            public Dictionary<string, object> Call(string method, object parameters)
            {
                int id = ++nextId;
                if (parameters == null) Send(new { id = id, method = method });
                else Send(new { id = id, method = method, @params = parameters });
                bool initialize = method == "initialize";
                bool limits = method == "account/rateLimits/read";
                var transportFailure = new WidgetError(initialize ? "Codex 初始化超时" :
                    limits ? "额度读取超时，请检查网络" : "Codex 账号读取超时",
                    initialize ? ConnectionFailure.Protocol : ConnectionFailure.Service);
                var watch = Stopwatch.StartNew();
                int timeout = initialize ? 8000 : 20000;
                while (watch.ElapsedMilliseconds < timeout)
                {
                    Task<string> read = process.StandardOutput.ReadLineAsync();
                    try
                    {
                        if (!read.Wait(Math.Max(1, timeout - (int)watch.ElapsedMilliseconds), stop)) throw transportFailure;
                    }
                    catch (AggregateException) { throw transportFailure; }
                    if (read.Result == null)
                        throw new WidgetError(initialize ? "Codex 在初始化前退出" : "Codex 连接中断", ConnectionFailure.Protocol);
                    Dictionary<string, object> reply;
                    try { reply = json.Deserialize<Dictionary<string, object>>(read.Result); }
                    catch (ArgumentException) { continue; }
                    if (StringValue(reply, "method", "") == "account/updated")
                    {
                        var update = Map(Value(reply, "params"));
                        // Workspace routing can finish on startup with the same signed-in identity.
                        // The account/read after fetching limits still checks the resulting workspace.
                        if (StringValue(update, "reason", "") != "workspaceRoutingReady") AccountChanged = true;
                    }
                    if (Number(Value(reply, "id")) != id) continue;
                    if (Value(reply, "error") != null)
                    {
                        var error = Map(Value(reply, "error"));
                        var code = Number(Value(error, "code"));
                        if (code == -32601 || (initialize && code == -32600))
                            throw new WidgetError("此 Codex 版本不支持额度接口，请更新", ConnectionFailure.Unsupported);
                        string suffix = code.HasValue ? "（" + code.Value.ToString(CultureInfo.InvariantCulture) + "）" : "";
                        throw new WidgetError((initialize ? "Codex 初始化失败" :
                            limits ? "额度接口返回错误，请检查网络或登录" : "Codex 账号读取失败") + suffix,
                            initialize ? ConnectionFailure.Protocol : ConnectionFailure.Service);
                    }
                    var result = Map(Value(reply, "result"));
                    if (result == null) throw new WidgetError("Codex 返回了无法识别的数据", ConnectionFailure.Protocol);
                    return result;
                }
                throw transportFailure;
            }

            void Stop()
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }

            public void Dispose()
            {
                cancellation.Dispose();
                Stop();
                process.Dispose();
            }
        }
    }
}
