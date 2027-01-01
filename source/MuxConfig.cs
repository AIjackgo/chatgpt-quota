using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ChatGPTQuota
{
    // One user-configured third-party model exposed through the local codex-mux provider.
    sealed class MuxModel
    {
        public string Slug = "";
        public string Name = "";
        public string BaseUrl = "";
        public string ApiKey = "";
        public string Wire = "responses"; // "responses" | "chat"
        public string Headers = "";       // optional extra headers, one "Name: value" per line
        public int Priority = 2;          // sort order in the Codex model picker: smaller = higher up
    }

    sealed class MuxState
    {
        public bool Enabled;
        public string PreviousProvider = "openai";
        public string BackupPath = "";
        public int Port = 18790;
        public string EnabledAt = "";
    }

    static class MuxFiles
    {
        public const string ProviderId = "codex-mux";
        public const int DefaultPort = 18790;

        public static string Folder()
        {
            string over = Environment.GetEnvironmentVariable("CHATGPTQUOTA_HOME");
            if (!String.IsNullOrEmpty(over)) return over;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatGPTQuota");
        }
        public static string ModelsPath { get { return Path.Combine(Folder(), "models.json"); } }
        public static string StatePath { get { return Path.Combine(Folder(), "mux-state.json"); } }

        public static string CodexHome()
        {
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!String.IsNullOrEmpty(home)) return home;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }
        public static string ConfigPath { get { return Path.Combine(CodexHome(), "config.toml"); } }
        public static string BundledModelsPath { get { return Path.Combine(CodexHome(), "bundled_models.json"); } }

        public static List<MuxModel> DefaultModels()
        {
            // No models are bundled: the gateway only exposes what the user configures locally.
            return new List<MuxModel>();
        }

        public static List<MuxModel> LoadModels()
        {
            try
            {
                if (File.Exists(ModelsPath))
                {
                    var loaded = new JavaScriptSerializer().Deserialize<List<MuxModel>>(File.ReadAllText(ModelsPath, Encoding.UTF8));
                    if (loaded != null) return loaded.Where(m => m != null && !String.IsNullOrWhiteSpace(m.Slug)).ToList();
                }
            }
            catch { }
            var defaults = DefaultModels();
            SaveModels(defaults);
            return defaults;
        }

        public static void SaveModels(List<MuxModel> models)
        {
            try
            {
                Directory.CreateDirectory(Folder());
                var json = new JavaScriptSerializer { MaxJsonLength = Int32.MaxValue };
                File.WriteAllText(ModelsPath, json.Serialize(models ?? new List<MuxModel>()), new UTF8Encoding(false));
            }
            catch { }
        }

        public static MuxState ReadState()
        {
            try
            {
                if (File.Exists(StatePath))
                    return new JavaScriptSerializer().Deserialize<MuxState>(File.ReadAllText(StatePath, Encoding.UTF8)) ?? new MuxState();
            }
            catch { }
            return new MuxState();
        }

        public static void WriteState(MuxState state)
        {
            try
            {
                Directory.CreateDirectory(Folder());
                File.WriteAllText(StatePath, new JavaScriptSerializer().Serialize(state), new UTF8Encoding(false));
            }
            catch { }
        }

        public static bool HasAnyUsableModel(List<MuxModel> models)
        {
            return models != null && models.Any(m => !String.IsNullOrWhiteSpace(m.Slug) && !String.IsNullOrWhiteSpace(m.BaseUrl));
        }
    }

    // Rewrites ~/.codex/config.toml so the desktop's default provider is our local gateway.
    static class MuxConfig
    {
        static readonly Regex TopLevelProvider = new Regex(@"^(\s*model_provider\s*=\s*)""([^""]*)""(.*)$", RegexOptions.CultureInvariant);
        static readonly Regex TopLevelProviderAny = new Regex(@"^\s*model_provider\s*=", RegexOptions.CultureInvariant);
        static readonly Regex ModelProviderValue = new Regex(@"^\s*model_provider\s*=\s*""?([^""#\s]+)""?", RegexOptions.CultureInvariant);

        public static string ProviderBlock(int port)
        {
            return "[model_providers.codex-mux]\n" +
                   "name = \"Multi-Model (ChatGPTQuota)\"\n" +
                   "base_url = \"http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/v1\"\n" +
                   "wire_api = \"responses\"\n" +
                   "requires_openai_auth = true\n" +
                   "model_catalog_url = \"http://127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) + "/codex-mux-models.json\"\n";
        }

        public static string FindCurrentProvider(string text)
        {
            var lines = SplitLines(text);
            foreach (var line in lines)
            {
                if (line.TrimStart().StartsWith("[", StringComparison.Ordinal)) break;
                var m = ModelProviderValue.Match(line);
                if (m.Success) return m.Groups[1].Value;
            }
            return null;
        }

        public static string SetTopLevelProvider(string text, string provider)
        {
            var newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = new List<string>(SplitLines(text));
            int insertAt = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].TrimStart().StartsWith("[", StringComparison.Ordinal)) { insertAt = i; break; }
                if (TopLevelProviderAny.IsMatch(lines[i]))
                {
                    var m = TopLevelProvider.Match(lines[i]);
                    lines[i] = m.Success ? m.Groups[1].Value + "\"" + provider + "\"" + m.Groups[3].Value
                                         : "model_provider = \"" + provider + "\"";
                    return String.Join(newline, lines.ToArray());
                }
            }
            if (insertAt < 0) insertAt = lines.Count;
            lines.Insert(insertAt, "model_provider = \"" + provider + "\"");
            return String.Join(newline, lines.ToArray());
        }

        public static string RemoveProviderBlock(string text)
        {
            var newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = new List<string>(SplitLines(text));
            int start = -1;
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].Trim() == "[model_providers." + MuxFiles.ProviderId + "]") { start = i; break; }
            }
            if (start < 0) return text;
            int end = start + 1;
            while (end < lines.Count && !lines[end].TrimStart().StartsWith("[", StringComparison.Ordinal)) end++;
            lines.RemoveRange(start, end - start);
            while (start > 0 && start <= lines.Count && lines[start - 1].Trim().Length == 0) lines.RemoveAt(start - 1);
            return String.Join(newline, lines.ToArray());
        }

        static string[] SplitLines(string text)
        {
            var parts = text.Replace("\r\n", "\n").Split('\n');
            var list = new List<string>(parts);
            if (list.Count > 0 && list[list.Count - 1].Length == 0) list.RemoveAt(list.Count - 1);
            return list.ToArray();
        }

        public static bool HasProviderBlock(string text)
        {
            return Regex.IsMatch(text, @"(?m)^\s*\[model_providers\." + Regex.Escape(MuxFiles.ProviderId) + @"\]\s*$");
        }

        // Returns the backup path; throws on IO problems with a readable message.
        public static string Enable(int port)
        {
            string path = MuxFiles.ConfigPath;
            if (!File.Exists(path)) throw new FileNotFoundException("找不到 Codex 配置文件：" + path);
            string text = File.ReadAllText(path, Encoding.UTF8);
            var state = MuxFiles.ReadState();
            string previous = FindCurrentProvider(text);
            if (String.IsNullOrEmpty(previous) || String.Equals(previous, MuxFiles.ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                previous = (!String.IsNullOrEmpty(state.PreviousProvider) &&
                            !String.Equals(state.PreviousProvider, MuxFiles.ProviderId, StringComparison.OrdinalIgnoreCase))
                    ? state.PreviousProvider : "openai";
            }
            bool wasEnabled = state.Enabled;
            string backup = path + ".bak-cqmux-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            if (!wasEnabled)
            {
                File.Copy(path, backup, true);
                state.PreviousProvider = previous;
                state.BackupPath = backup;
            }
            string updated = SetTopLevelProvider(text, MuxFiles.ProviderId);
            updated = RemoveProviderBlock(updated);
            updated = updated.TrimEnd() + "\n\n" + ProviderBlock(port);
            File.WriteAllText(path, updated, new UTF8Encoding(false));
            state.Enabled = true;
            state.Port = port;
            state.EnabledAt = DateTime.Now.ToString("s", CultureInfo.InvariantCulture);
            MuxFiles.WriteState(state);
            return state.BackupPath;
        }

        public static bool Disable()
        {
            string path = MuxFiles.ConfigPath;
            var state = MuxFiles.ReadState();
            if (!File.Exists(path)) { state.Enabled = false; MuxFiles.WriteState(state); return false; }
            string text = File.ReadAllText(path, Encoding.UTF8);
            string current = FindCurrentProvider(text);
            if (String.Equals(current, MuxFiles.ProviderId, StringComparison.OrdinalIgnoreCase))
            {
                string prev = String.IsNullOrEmpty(state.PreviousProvider) ? "openai" : state.PreviousProvider;
                text = SetTopLevelProvider(text, prev);
            }
            text = RemoveProviderBlock(text);
            if (text.Length > 0 && !text.EndsWith("\n", StringComparison.Ordinal)) text += "\n";
            File.WriteAllText(path, text, new UTF8Encoding(false));
            state.Enabled = false;
            state.EnabledAt = "";
            MuxFiles.WriteState(state);
            return true;
        }
    }
}
