using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace ChatGPTQuota
{
    static class MuxCli
    {
        public static int Run(string[] args)
        {
            using (var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)))
            {
                try
                {
                    if (args.Contains("--mux-serve")) return Serve(args, output);
                    if (args.Contains("--mux-enable"))
                    {
                        int port = ParsePort(args);
                        string backup = MuxConfig.Enable(port);
                        output.WriteLine("已启用 codex-mux（端口 " + port + "），配置备份：" + backup);
                        output.WriteLine("重启 ChatGPT(Codex) 桌面后生效；停用请运行 --mux-disable。");
                        return 0;
                    }
                    if (args.Contains("--mux-disable"))
                    {
                        bool changed = MuxConfig.Disable();
                        output.WriteLine(changed ? "已停用 codex-mux 并还原 config.toml 的 model_provider。" : "未找到 Codex 配置文件。");
                        return 0;
                    }
                    if (args.Contains("--mux-status"))
                    {
                        var state = MuxFiles.ReadState();
                        output.WriteLine("enabled=" + state.Enabled + " port=" + state.Port + " previous=" + state.PreviousProvider + " backup=" + state.BackupPath);
                        foreach (var m in MuxFiles.LoadModels())
                            output.WriteLine("model " + m.Slug + " | " + m.Name + " | " + m.Wire + " | " + m.BaseUrl);
                        output.WriteLine("config=" + MuxFiles.ConfigPath);
                        output.WriteLine("models=" + MuxFiles.ModelsPath);
                        return 0;
                    }
                    return 2;
                }
                catch (Exception ex)
                {
                    output.WriteLine("MUX 失败：" + ex.Message);
                    return 1;
                }
            }
        }

        static int ParsePort(string[] args)
        {
            int i = Array.IndexOf(args, "--port");
            int port;
            if (i >= 0 && i + 1 < args.Length && Int32.TryParse(args[i + 1], out port) && port > 0 && port < 65536) return port;
            var state = MuxFiles.ReadState();
            return state.Port > 0 ? state.Port : MuxFiles.DefaultPort;
        }

        // Foreground helper used by tests and by advanced users: runs the gateway until stdin closes or Ctrl+C.
        static int Serve(string[] args, TextWriter output)
        {
            int port = ParsePort(args);
            using (var gateway = new MuxGateway(port))
            {
                gateway.Start();
                output.WriteLine("codex-mux gateway listening on 127.0.0.1:" + port);
                output.Flush();
                try { Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e) { e.Cancel = true; gateway.Stop(); }; }
                catch { }
                string line;
                while ((line = Console.In.ReadLine()) != null) { }
                gateway.Stop();
            }
            return 0;
        }
    }
}
