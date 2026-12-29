using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
namespace ChatGPTQuota {
    static class QuotaNoticeTests {
        static void Assert(bool v, string reason) { if (!v) throw new InvalidOperationException(reason); }
        [STAThread] static int Main() { try { Run(); return 0; } catch (Exception e) { Console.WriteLine(e.GetType().FullName + ": " + e.Message); return 1; } } static void Run() {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var quick = new QuotaNoticeWindow(false, null, 2) { Opacity = 0 };
            quick.Append("low", "test");
            quick.Show();
            Assert(quick.TimerRunning && quick.RemainingSeconds == 2, "timer starts");
            quick.Close();
            Assert(!quick.TimerRunning && !quick.IsVisible, "manual close stops timer");
            Console.WriteLine("PASS manual dismissal");
            var notice = new QuotaNoticeWindow(true, null) { Opacity = 0 };
            var frame = new DispatcherFrame();
            var elapsed = Stopwatch.StartNew();
            bool closed = false;
            notice.Closed += delegate { closed = true; frame.Continue = false; };
            var watchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(65) };
            watchdog.Tick += delegate { frame.Continue = false; };
            notice.Append("recovery", "simulated");
            notice.Show();
            Assert(notice.RemainingSeconds == 60 && notice.TimerRunning, "default 60-second countdown");
            watchdog.Start(); Dispatcher.PushFrame(frame); watchdog.Stop();
            Assert(closed && !notice.IsVisible && !notice.TimerRunning, "real window auto closed");
            Assert(elapsed.Elapsed.TotalSeconds >= 59.5 && elapsed.Elapsed.TotalSeconds < 65, "actual time range");
            Console.WriteLine("PASS actual auto dismissal: " + elapsed.Elapsed.TotalSeconds.ToString("F2") + " sec");
            app.Shutdown();
        }
    }
}