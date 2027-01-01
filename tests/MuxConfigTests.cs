using System;
using System.IO;
using System.Linq;
using System.Text;

namespace ChatGPTQuota
{
    static class MuxConfigTests
    {
        static string tempRoot;

        static void Check(bool result, string label)
        { if (!result) throw new InvalidOperationException(label); Console.WriteLine("PASS " + label); }

        [STAThread] public static int Main()
        {
            try { Run(); return 0; }
            catch (Exception e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); return 1; }
        }

        static void Run()
        {
            tempRoot = Path.Combine(Path.GetTempPath(), "cq-mux-" + Guid.NewGuid().ToString("N"));
            string home = Path.Combine(tempRoot, "home");
            string codex = Path.Combine(tempRoot, "codex");
            Directory.CreateDirectory(home);
            Directory.CreateDirectory(codex);
            Environment.SetEnvironmentVariable("CHATGPTQUOTA_HOME", home);
            Environment.SetEnvironmentVariable("CODEX_HOME", codex);
            try { Cases(); }
            finally { try { Directory.Delete(tempRoot, true); } catch { } }
        }

        static void WriteConfig(string text)
        { File.WriteAllText(MuxFiles.ConfigPath, text, new UTF8Encoding(false)); }

        static string ReadConfig()
        { return File.ReadAllText(MuxFiles.ConfigPath, Encoding.UTF8); }

        static int Blocks(string text)
        { return text.Split(new[] { "[model_providers." + MuxFiles.ProviderId + "]" }, StringSplitOptions.None).Length - 1; }

        static void Cases()
        {
            const string original = "model = \"gpt-5.5\"\nmodel_provider = \"openai\"\n\n[model_providers.openai]\nname = \"OpenAI\"\n\n[profiles.fast]\nmodel = \"gpt-5.4\"\n";
            WriteConfig(original);
            string backup = MuxConfig.Enable(18999);
            Check(File.Exists(backup), "backup written");
            Check(File.ReadAllText(backup, Encoding.UTF8) == original, "backup keeps original text");

            string text = ReadConfig();
            Check(text.Contains("model_provider = \"codex-mux\""), "provider switched");
            Check(text.Contains("base_url = \"http://127.0.0.1:18999/v1\""), "port written");
            Check(text.Contains("model_catalog_url = \"http://127.0.0.1:18999/codex-mux-models.json\""), "catalog url written");
            Check(Blocks(text) == 1, "provider block appears once");
            Check(text.Contains("[profiles.fast]") && text.Contains("model = \"gpt-5.4\""), "other sections kept");
            Check(text.EndsWith("\n", StringComparison.Ordinal), "trailing newline after enable");

            MuxState state = MuxFiles.ReadState();
            Check(state.Enabled && state.Port == 18999, "state enabled with port");
            Check(state.PreviousProvider == "openai", "previous provider recorded");
            Check(state.BackupPath == backup, "state keeps backup path");

            string secondBackup = MuxConfig.Enable(19001);
            Check(secondBackup == backup, "re-enable keeps first backup");
            Check(MuxFiles.ReadState().PreviousProvider == "openai", "re-enable keeps original provider");
            text = ReadConfig();
            Check(Blocks(text) == 1, "block not duplicated");
            Check(text.Contains("http://127.0.0.1:19001/v1"), "port updated in place");

            Check(MuxConfig.Disable(), "disable reports a change");
            text = ReadConfig();
            Check(text.Contains("model_provider = \"openai\""), "provider restored");
            Check(Blocks(text) == 0, "provider block removed");
            Check(text.Contains("[profiles.fast]") && text.Contains("model = \"gpt-5.4\""), "sections intact after disable");
            Check(!text.Contains("codex-mux"), "no leftover provider reference");
            Check(text.EndsWith("\n", StringComparison.Ordinal), "trailing newline after disable");
            Check(!MuxFiles.ReadState().Enabled, "state disabled");

            WriteConfig("model_provider = \"deepseek-flash\"\n\n[model_providers.deepseek-flash]\nname = \"DeepSeek\"\n");
            MuxConfig.Enable(18999);
            MuxConfig.Disable();
            text = ReadConfig();
            Check(text.Contains("model_provider = \"deepseek-flash\""), "custom provider restored");
            Check(Blocks(text) == 0, "custom config cleaned");

            WriteConfig("model = \"gpt-5.5\"\n\n[profiles.fast]\nmodel = \"gpt-5.4\"\n");
            MuxConfig.Enable(18999);
            text = ReadConfig();
            Check(text.IndexOf("model_provider = \"codex-mux\"", StringComparison.Ordinal) >= 0 &&
                  text.IndexOf("model_provider = \"codex-mux\"", StringComparison.Ordinal) < text.IndexOf("[profiles.fast]", StringComparison.Ordinal),
                  "missing provider line inserted before first section");
            MuxConfig.Disable();
            Check(!ReadConfig().Contains("[model_providers.codex-mux]"), "inserted block removed on disable");

            var models = MuxFiles.LoadModels();
            Check(models.Count == 0, "no bundled default models");
            Check(!MuxFiles.HasAnyUsableModel(models), "empty model list is not usable");
            models.Add(new MuxModel { Slug = "test-model", Name = "Test", BaseUrl = "https://example.invalid/v1", Wire = "chat", ApiKey = "test-key", Priority = 7 });
            Check(MuxFiles.HasAnyUsableModel(models), "configured model is usable");
            MuxFiles.SaveModels(models);
            var reloaded = MuxFiles.LoadModels();
            Check(reloaded.Count == 1 && reloaded[0].Slug == "test-model" && reloaded[0].ApiKey == "test-key" && reloaded[0].Priority == 7, "models roundtrip");
        }
    }
}
