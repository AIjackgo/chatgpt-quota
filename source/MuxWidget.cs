using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;

namespace ChatGPTQuota
{
    sealed partial class Widget
    {
        MuxGateway muxGateway;
        MuxWindow muxWindow;

        static bool MuxPortAlreadyServing(int port)
        {
            try
            {
                var request = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(
                    "http://127.0.0.1:" + port + "/codex-mux-models.json");
                request.Method = "GET";
                request.Proxy = null;
                request.Timeout = 1500;
                using (var response = (System.Net.HttpWebResponse)request.GetResponse())
                    return (int)response.StatusCode == 200;
            }
            catch { return false; }
        }

        void StartMuxGatewayIfEnabled()
        {
            try
            {
                var state = MuxFiles.ReadState();
                if (!state.Enabled) return;
                if (muxGateway != null && muxGateway.Running) return;
                int port = state.Port > 0 ? state.Port : MuxFiles.DefaultPort;
                var gateway = new MuxGateway(port);
                try { gateway.Start(); muxGateway = gateway; }
                catch (System.Net.Sockets.SocketException) { /* port already served (another instance or an external router) */ }
            }
            catch { }
        }

        void StopMuxGateway()
        {
            try { if (muxGateway != null) muxGateway.Dispose(); } catch { }
            muxGateway = null;
        }

        void OpenMuxWindow()
        {
            if (demo) return;
            if (muxWindow == null)
            {
                muxWindow = new MuxWindow();
                muxWindow.Closed += delegate { muxWindow = null; };
                muxWindow.Show();
            }
            muxWindow.Activate();
        }

        void EnableMuxModels()
        {
            if (demo) return;
            try
            {
                var models = MuxFiles.LoadModels();
                if (!MuxFiles.HasAnyUsableModel(models))
                {
                    MessageBox.Show(this, "还没有可用模型。请先在「模型配置…」里填好至少一个模型的 ID、上游地址和 API Key。",
                        "Codex 多模型", MessageBoxButton.OK, MessageBoxImage.Information);
                    OpenMuxWindow();
                    return;
                }
                var state = MuxFiles.ReadState();
                int port = state.Port > 0 ? state.Port : MuxFiles.DefaultPort;
                if (muxGateway == null || !muxGateway.Running)
                {
                    var gateway = new MuxGateway(port);
                    try { gateway.Start(); muxGateway = gateway; }
                    catch (System.Net.Sockets.SocketException)
                    {
                        if (!MuxPortAlreadyServing(port))
                            throw new InvalidOperationException("端口 " + port + " 被其他程序占用，内置网关无法启动。");
                    }
                }
                string backup = MuxConfig.Enable(port);
                var answer = MessageBox.Show(this,
                    "已启用 Codex 多模型。\n配置已备份到：" + Path.GetFileName(backup) + "\n\n现在重启 Codex 让新配置生效吗？（未发送的输入会丢失）",
                    "Codex 多模型", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer == MessageBoxResult.Yes) RestartCodexApp();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "启用多模型失败：" + ex.Message, "Codex 多模型", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            UpdateTray();
        }

        void DisableMuxModels()
        {
            if (demo) return;
            try
            {
                MuxConfig.Disable();
                StopMuxGateway();
                var answer = MessageBox.Show(this,
                    "已停用 Codex 多模型，config.toml 的 model_provider 已还原。\n\n现在重启 Codex 吗？",
                    "Codex 多模型", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer == MessageBoxResult.Yes) RestartCodexApp();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "停用多模型失败：" + ex.Message, "Codex 多模型", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            UpdateTray();
        }

        void RestartCodexApp()
        {
            try
            {
                foreach (var process in Process.GetProcessesByName("ChatGPT"))
                {
                    try { process.Kill(); } catch { }
                }
                Thread.Sleep(1800);
                Process.Start(new ProcessStartInfo("explorer.exe", @"shell:AppsFolder\OpenAI.Codex_2p2nqsd0c76g0!App") { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "自动重启 Codex 失败，请手动退出并重新打开 Codex。\n" + ex.Message,
                    "Codex 多模型", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        string MuxStateLabel()
        {
            if (demo) return "已启用";
            bool on = MuxFiles.ReadState().Enabled;
            bool running = muxGateway != null && muxGateway.Running;
            return on ? (running ? "已启用" : "已启用（网关未在运行）") : "未启用";
        }
    }
}
