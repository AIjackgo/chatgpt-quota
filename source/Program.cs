using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

[assembly: System.Reflection.AssemblyTitle("ChatGPT Quota Widget")]
[assembly: System.Reflection.AssemblyProduct("ChatGPT Quota Widget")]
[assembly: System.Reflection.AssemblyVersion("1.11.1.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.11.1.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace ChatGPTQuota
{
    public sealed class Preferences
    {
        public bool Compact, Locked, Muted, PetMode;
        public bool PetRoaming = true;
        public bool PetFreeWalk;
        public bool IdeasHotkey = true;
        public int IdeasWidth, IdeasHeight;
        public bool IdeasMaximized;
        public List<RecoveryReminder> RecoveryReminders = new List<RecoveryReminder>();
        public List<int> ReminderThresholds = new List<int> { 50, 20, 5 };
        public bool QuietReminders;
        public string QuietStart = "23:00", QuietEnd = "07:00";
        public List<ReminderSeen> SeenReminders = new List<ReminderSeen>();
        public List<ReminderEvent> ReminderHistory = new List<ReminderEvent>();
        public bool PreventSleep;
        public string NightStart = "23:00", NightEnd = "07:00";
        public bool Topmost = true;
        public string Theme = "system", Cli = "";
        public int? X, Y, PetX, PetY;
        static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatGPTQuota");
        static readonly string FilePath = Path.Combine(Folder, "settings.json");
        public static Preferences Read()
        {
            try { return new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(FilePath)) ?? new Preferences(); }
            catch { return new Preferences(); }
        }
        public bool Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, new JavaScriptSerializer().Serialize(this));
                if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
                else File.Move(temp, FilePath);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    static class Program
    {
        // Ask the current user's desktop to own the launch. A tool that starts
        // this EXE may terminate its entire process tree when it closes.
        static bool LaunchFromDesktop(bool demo)
        {
            const int desktopWindow = 8, needDispatch = 1;
            try
            {
                var shellWindows = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"));
                dynamic windows = Activator.CreateInstance(shellWindows);
                object location = 0, root = null;
                int handle = 0;
                dynamic desktop = windows.FindWindowSW(ref location, ref root, desktopWindow, ref handle, needDispatch);
                if (desktop == null) return false;
                string executable = typeof(Program).Assembly.Location;
                desktop.Document.Application.ShellExecute(executable, demo ? "--desktop --demo" : "--desktop",
                    Path.GetDirectoryName(executable), "open", 1);
                return true;
            }
            // An alternate shell or a restarting Explorer may have no desktop automation.
            catch (COMException) { return false; }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return false; }
        }

        [STAThread]
        public static void Main(string[] args)
        {
            if (args.Contains("--mux-serve") || args.Contains("--mux-enable") || args.Contains("--mux-disable") || args.Contains("--mux-status"))
            {
                Environment.ExitCode = MuxCli.Run(args);
                return;
            }
            bool demo = args.Contains("--demo");
            if (!args.Contains("--desktop") && LaunchFromDesktop(demo)) return;
            using (var instance = new Mutex(false, demo ? @"Local\ChatGPTQuotaWidgetDemo" : @"Local\ChatGPTQuotaWidget"))
            using (var reveal = new EventWaitHandle(false, EventResetMode.AutoReset,
                demo ? @"Local\ChatGPTQuotaWidgetDemoReveal" : @"Local\ChatGPTQuotaWidgetReveal"))
            {
                bool owns;
                try { owns = instance.WaitOne(0); }
                catch (AbandonedMutexException) { owns = true; }
                if (!owns) { reveal.Set(); return; }
                try
                {
                    var app = new Application();
                    var window = new Widget(demo);
                    var listener = ThreadPool.RegisterWaitForSingleObject(reveal, delegate {
                        app.Dispatcher.BeginInvoke(new Action(window.Reveal));
                    }, null, Timeout.Infinite, false);
                    try { app.Run(window); }
                    finally { listener.Unregister(null); }
                }
                finally { instance.ReleaseMutex(); }
            }
        }
    }

    sealed partial class Widget : Window
    {
        const uint NoSizeNoZOrderNoActivate = 0x0015;
        const int WorkAreaMargin = 12;
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
        [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect { public int Left, Top, Right, Bottom; }

        readonly Preferences prefs;
        readonly bool demo;
        readonly Forms.NotifyIcon tray;
        readonly Drawing.Icon trayIcon;
        readonly DispatcherTimer clock, hovering;
        readonly UsageHistory history = new UsageHistory();
        readonly CancellationTokenSource shutdown = new CancellationTokenSource();
        readonly int[] retryMinutes = { 1, 2, 5, 15 };
        QuotaData data;
        CodexSource selectedCodex;
        CodexConnectionError connectionError;
        bool loginInProgress;
        Identity account, confirmed;
        string confirmedBucket, error;
        bool loading, closing, detail, pinned, started, repositionQueued, rightAligned, havePosition;
        int failures;
        Point? dragOrigin;
        DateTimeOffset nextRead = DateTimeOffset.MinValue, lastAttempt = DateTimeOffset.MinValue;
        DateTimeOffset lastTick = DateTimeOffset.UtcNow;
        Brush surface, foreground, subtle, line, green, amber, red, hover;
        IntPtr Handle { get { return new WindowInteropHelper(this).Handle; } }
        bool Compact { get { return prefs.Compact && !detail; } }
        bool DesktopPet { get { return prefs.PetMode && !detail; } }
        bool HasSharedLabel { get { return data != null && account != null && account.Matches(confirmed) && confirmedBucket == data.Primary.Id; } }

        public Widget(bool demo)
        {
            this.demo = demo;
            prefs = demo ? new Preferences() : Preferences.Read();
            InitReminders();
            prefs.RecoveryReminders = (prefs.RecoveryReminders ?? new List<RecoveryReminder>())
                .Where(r => r != null && !String.IsNullOrEmpty(r.Scope)).ToList();
            Title = demo ? "ChatGPT 额度 · 演示" : "ChatGPT 额度";
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            FontSize = 13;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Height;
            WindowStartupLocation = WindowStartupLocation.Manual;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;
            ShowActivated = false;
            UseLayoutRounding = true;
            Topmost = prefs.Topmost;
            SetValue(TextOptions.TextFormattingModeProperty, TextFormattingMode.Display);
            trayIcon = Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location) ?? Drawing.SystemIcons.Information;
            tray = new Forms.NotifyIcon { Icon = trayIcon, Text = Title, Visible = true };
            tray.MouseClick += delegate(object sender, Forms.MouseEventArgs e) {
                if (e.Button == Forms.MouseButtons.Left) Reveal();
            };
            tray.BalloonTipClicked += delegate { Reveal(); };
            if (demo) LoadDemo();
            InitializeQueue();
            StartMuxGatewayIfEnabled();
            clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            clock.Tick += delegate { Tick(); };
            hovering = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            hovering.Tick += delegate {
                hovering.Stop();
                if (IsMouseOver && !detail && !Compact && !prefs.PetMode && data != null) { detail = true; Render(); }
            };
            LocationChanged += delegate { PositionPetCard(); };
            MouseEnter += delegate {
                if (DesktopPet) ShowPetCard();
                if (!pinned && !Compact && !prefs.PetMode)
                {
                    hovering.Interval = TimeSpan.FromMilliseconds(400);
                    hovering.Start();
                }
            };
            MouseLeave += delegate {
                if (DesktopPet) DelayPetCardDismiss();
                hovering.Stop();
                if (!pinned && detail) { detail = false; Render(); }
            };
            PreviewKeyDown += OnKey;
            ContextMenuOpening += delegate { ContextMenu = BuildMenu(); };
            Loaded += async delegate {
                if (started) return;
                started = true;
                PlaceInitial();
                clock.Start();
                if (!demo) await Refresh(false);
            };
            SizeChanged += delegate { QueueReposition(); };
            IsVisibleChanged += delegate {
                if (!IsVisible) PauseDesktopPet();
                else if (DesktopPet) RenderPet();
            };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DisplayChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += ThemeChanged;
            Render();
            UpdateTray();
        }

        void LoadDemo()
        {
            account = new Identity { Type = "chatgpt", Email = "preview@example.com", Plan = "plus", Workspace = "" };
            var bucket = new QuotaBucket { Id = "codex" };
            bucket.Windows.Add(new WindowLimit { Minutes = 300, Used = 32, Reset = DateTimeOffset.Now.AddHours(2) });
            bucket.Windows.Add(new WindowLimit { Minutes = 10080, Used = 68, Reset = DateTimeOffset.Now.AddDays(2) });
            data = new QuotaData { Account = account, Primary = bucket, Fetched = DateTimeOffset.Now,
                LatencyMs = 112, Extras = new List<QuotaBucket>() };
            confirmed = account;
            confirmedBucket = bucket.Id;
            history.ClearView();
            long now = UsageHistory.Seconds(data.Fetched);
            const int samples = UsageHistory.RetentionDays * 24 * 4;
            if (queue != null) { queue.ProvideQuota(data); queue.Evaluate(); }
            for (int i = 0; i <= samples; i++)
            {
                long time = now - (samples - i) * 15 * 60;
                long shortReset = now + 2 * 3600;
                shortReset -= (shortReset - time - 1) / (5 * 3600) * (5 * 3600);
                long weekReset = now + 2 * 86400;
                weekReset -= (weekReset - time - 1) / (7 * 86400) * (7 * 86400);
                double shortFraction = 1 - (shortReset - time) / (5.0 * 3600);
                int cycle = (int)((now + 2 * 3600 - shortReset) / (5 * 3600));
                double shortUsed = Math.Floor(shortFraction * (cycle == 0 ? 53.35 : 44 + (cycle * 17) % 41));
                double weeklyUsed = Math.Floor((1 - (weekReset - time) / (7.0 * 86400)) * 95.3);
                history.Samples.Add(new UsageSample {
                    Time = time, Readings = new List<UsageReading> {
                        new UsageReading { Minutes = 300, Used = shortUsed, Reset = shortReset },
                        new UsageReading { Minutes = 10080, Used = weeklyUsed, Reset = weekReset }
                    }
                });
            }
        }

        bool Save() { return demo || prefs.Save(); }
        void UpdateTray()
        {
            var old = tray.ContextMenuStrip;
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("显示悬浮窗", null, delegate { Reveal(); });
            menu.Items.Add("立即刷新", null, async delegate { Reveal(); await Refresh(true); });
            menu.Items.Add("切换桌面小猫", null, delegate { Reveal(); TogglePet(); });
            menu.Items.Add("让小猫跳舞", null, delegate { RequestPetDance(); }).Enabled = SystemParameters.ClientAreaAnimation;
            menu.Items.Add("灵感暂存", null, delegate { OpenIdeas(); });
            menu.Items.Add("自动化任务中心", null, delegate { OpenTasks(); });
            var mux = new Forms.ToolStripMenuItem("Codex 多模型");
            mux.DropDownOpening += delegate {
                foreach (Forms.ToolStripItem entry in mux.DropDownItems.Cast<Forms.ToolStripItem>().ToArray())
                    entry.Dispose();
                mux.DropDownItems.Clear();
                bool on = !demo && MuxFiles.ReadState().Enabled;
                mux.DropDownItems.Add(new Forms.ToolStripMenuItem(on ? "已启用 · 点击停用" : "启用多模型（一键生效）", null,
                    delegate { if (on) DisableMuxModels(); else EnableMuxModels(); }));
                mux.DropDownItems.Add(new Forms.ToolStripMenuItem("模型配置…", null, delegate { OpenMuxWindow(); }));
                mux.DropDownItems.Add(new Forms.ToolStripMenuItem("重启 Codex 使配置生效", null, delegate { RestartCodexApp(); }));
            };
            mux.DropDownItems.Add("正在读取状态…");
            menu.Items.Add(mux);
            menu.Items.Add("连接诊断", null, delegate { ShowConnection(); });
            var reminders = new Forms.ToolStripMenuItem("额度恢复提醒");
            reminders.DropDownOpening += delegate {
                foreach (Forms.ToolStripItem entry in reminders.DropDownItems.Cast<Forms.ToolStripItem>().ToArray())
                    entry.Dispose();
                reminders.DropDownItems.Clear();
                foreach (var choice in RecoveryChoices())
                    reminders.DropDownItems.Add(new Forms.ToolStripMenuItem(choice.Label, null,
                        delegate { choice.Action(); }) { Enabled = choice.Action != null });
            };
            // A placeholder makes the submenu open before the first refresh.
            reminders.DropDownItems.Add("正在读取额度…");
            menu.Items.Add(reminders);
            menu.Items.Add("智能提醒中心…", null, delegate { OpenReminderCenter(); });
            menu.Items.Add("测试额度提醒（60 秒）", null, delegate { ShowQuotaNotice("额度提醒 · 测试", "这是一条模拟提醒，不影响真实额度或任务。"); });
            menu.Items.Add("关闭悬浮窗", null, delegate { Exit(); });
            tray.ContextMenuStrip = menu;
            if (old != null) old.Dispose();
        }
        public void Reveal()
        {
            if (closing) return;
            if (!IsVisible) Show();
            Activate();
            QueueReposition();
            if (DateTimeOffset.UtcNow >= nextRead) RefreshSoon();
        }
        void RefreshSoon() { Dispatcher.BeginInvoke(new Action(async delegate { await Refresh(false); })); }
        void ToTray()
        {
            pinned = detail = false;
            Hide();
            if (failures == 0 && !demo)
            {
                nextRead = DateTimeOffset.UtcNow.AddMinutes(15);
                ScheduleRecoveryCheck();
            }
        }

        void Tick()
        {
            var now = DateTimeOffset.UtcNow;
            if (demo) return;
            bool woke = (now - lastTick).TotalSeconds > 30 || now < lastTick;
            lastTick = now;
            bool crossedReset = data != null && data.Primary.Windows.Any(w => w.AwaitingReset && w.Reset > data.Fetched);
            if (woke || now >= nextRead || (crossedReset && failures == 0 && (now - lastAttempt).TotalSeconds > 60))
                RefreshSoon();
            else if (IsVisible && (crossedReset || (!detail && !IsKeyboardFocusWithin && !IsMouseOver))) Render();
        }

        void AcceptIdentity(Identity next)
        {
            if (closing) return;
            if (next == null || account == null || !account.Matches(next))
            {
                data = null;
                confirmed = null;
                confirmedBucket = null;
                history.ClearView();
                if (queue != null) queue.ProvideQuota(null);
            }
            account = next;
            if (reminderCenter != null) reminderCenter.RefreshHistory();
            Render();
        }

        async Task Refresh(bool manual)
        {
            if (loading || closing) return;
            if (demo) { if (manual) { LoadDemo(); Render(); } return; }
            var now = DateTimeOffset.UtcNow;
            if (manual && error == null && now >= lastAttempt && (now - lastAttempt).TotalSeconds < 10) return;
            loading = true;
            lastAttempt = now;
            Render();
            string preferred = prefs.Cli;
            var previousSource = selectedCodex;
            try
            {
                var updated = await Task.Run(() => Codex.Read(preferred, previousSource,
                    identity => Dispatcher.Invoke(new Action(() => AcceptIdentity(identity))), shutdown.Token));
                if (closing) return;
                if (data != null && data.AccountId != updated.AccountId)
                {
                    confirmed = null;
                }
                if (data == null || data.Primary.Id != updated.Primary.Id ||
                    !data.Primary.Windows.Select(w => w.Minutes).SequenceEqual(updated.Primary.Windows.Select(w => w.Minutes)))
                    confirmed = null;
                var previous = data;
                data = updated;
                selectedCodex = updated.Source;
                connectionError = null;
                history.Record(updated);
                error = null;
                failures = 0;
                nextRead = DateTimeOffset.UtcNow.AddMinutes(IsVisible ? 5 : 15);
                Alert();
                CheckRecovery(previous);
                ScheduleRecoveryCheck();
                if (queue != null) { queue.ProvideQuota(data); queue.Evaluate(); }
            }
            catch (Exception exception)
            {
                if (closing) return;
                var known = exception as WidgetError;
                connectionError = exception as CodexConnectionError;
                error = known == null ? "无法获取额度，请重试" : known.Message;
                nextRead = exception is AccountTransitionError
                    ? DateTimeOffset.UtcNow.AddSeconds(10)
                    : DateTimeOffset.UtcNow.AddMinutes(retryMinutes[Math.Min(failures, retryMinutes.Length - 1)]);
                if (failures < retryMinutes.Length) failures++;
            }
            finally { loading = false; if (!closing) Render(); }
        }

        void Alert() { ProcessSmartLowAlerts(); }

        void Exit() { Close(); }
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            if (!exitConfirmed && queue != null)
            {
                QueueSummaryInfo s = queue.GetSummary();
                if (!String.IsNullOrEmpty(s.ActiveTaskId))
                {
                    var result = MessageBox.Show(this,
                        "任务「" + s.ActiveTaskName + "」仍在" + QueueModel.StateLabel(s.ActiveState) + "。\n\n" +
                        "退出会中止本轮等待并保存现场；下次启动会先核对未决提交，不会自动重发。\n\n确认退出？",
                        "自动化任务", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                    if (result != MessageBoxResult.Yes) { e.Cancel = true; return; }
                    exitConfirmed = true;
                }
            }
            if (ideasWindow != null)
            {
                ideasWindow.Close();
                e.Cancel = ideasWindow != null;
            }
            if (!e.Cancel && taskCenterWindow != null)
            {
                taskCenterWindow.Close();
            }
            base.OnClosing(e);
        }
        protected override void OnClosed(EventArgs e)
        {
            closing = true;
            if (quotaNotice != null) quotaNotice.Close();
            CloseReminderCenter();
            clock.Stop();
            hovering.Stop();
            StopCompanionFeatures();
            StopQueueFeatures();
            shutdown.Cancel();
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            Microsoft.Win32.SystemEvents.UserPreferenceChanged -= ThemeChanged;
            tray.Visible = false;
            if (tray.ContextMenuStrip != null) tray.ContextMenuStrip.Dispose();
            tray.Dispose();
            if (trayIcon != Drawing.SystemIcons.Information) trayIcon.Dispose();
            base.OnClosed(e);
        }

        void DisplayChanged(object sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(delegate {
                if (DesktopPet) StopPetWalk();
                Reposition(true);
                if (DesktopPet && IsVisible) RememberPosition();
            }));
        }
        void ThemeChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        { Dispatcher.BeginInvoke(new Action(delegate { if (!closing) Render(); })); }

        Drawing.Rectangle DefaultArea { get { return Forms.Screen.PrimaryScreen.WorkingArea; } }
        double Scale
        {
            get
            {
                var source = PresentationSource.FromVisual(this);
                return source == null ? 1 : source.CompositionTarget.TransformToDevice.M11;
            }
        }
        void PlaceInitial()
        {
            int? x = DesktopPet ? prefs.PetX : prefs.X, y = DesktopPet ? prefs.PetY : prefs.Y;
            if (x.HasValue && y.HasValue && Forms.Screen.AllScreens.Any(s => s.WorkingArea.Contains(x.Value, y.Value)))
            {
                Move(x.Value, y.Value);
                NativeRect r;
                if (GetWindowRect(Handle, out r))
                {
                    var area = Forms.Screen.FromHandle(Handle).WorkingArea;
                    rightAligned = !DesktopPet && area.Right - r.Right <= Math.Round(WorkAreaMargin * Scale) + 3;
                }
                Reposition(true);
            }
            else ResetPosition();
            havePosition = true;
        }
        void ResetPosition()
        {
            var area = DefaultArea;
            int gap = (int)Math.Round(WorkAreaMargin * Scale);
            int width = (int)Math.Ceiling(ActualWidth * Scale);
            // Leave space for the existing 252-DIP OpenCode Go card in the upper-right corner.
            int adjacent = (int)Math.Ceiling(252 * Scale) + 2 * gap;
            rightAligned = false;
            if (DesktopPet)
            {
                StopPetWalk();
                int height = (int)Math.Ceiling(ActualHeight * Scale);
                Move(Math.Max(area.Left, area.Right - width - adjacent), Math.Max(area.Top, area.Bottom - height - gap));
            }
            else Move(Math.Max(area.Left + gap, area.Right - width - adjacent), area.Top + gap);
            RememberPosition();
        }
        void Move(int x, int y) { SetWindowPos(Handle, IntPtr.Zero, x, y, 0, 0, NoSizeNoZOrderNoActivate); }
        void RememberPosition()
        {
            NativeRect r;
            if (!GetWindowRect(Handle, out r)) return;
            if (DesktopPet)
            {
                prefs.PetX = r.Left;
                prefs.PetY = r.Top;
            }
            else
            {
                prefs.X = r.Left;
                prefs.Y = r.Top;
            }
            Save();
        }
        void QueueReposition()
        {
            if (!havePosition || repositionQueued || closing) return;
            repositionQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate {
                repositionQueued = false;
                Reposition(false);
            }));
        }
        void Reposition(bool snap)
        {
            if (closing || !IsVisible) return;
            NativeRect r;
            if (!GetWindowRect(Handle, out r)) return;
            var rect = Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            bool visible = Forms.Screen.AllScreens.Any(s => Drawing.Rectangle.Intersect(s.WorkingArea, rect).Width > 20 &&
                Drawing.Rectangle.Intersect(s.WorkingArea, rect).Height > 20);
            var area = visible ? Forms.Screen.FromRectangle(rect).WorkingArea : DefaultArea;
            int gap = (int)Math.Round(WorkAreaMargin * Scale);
            int x = Math.Max(area.Left, Math.Min(r.Left, area.Right - rect.Width));
            int y = Math.Max(area.Top, Math.Min(r.Top, area.Bottom - rect.Height));
            if (snap && !DesktopPet)
            {
                rightAligned = area.Right - x - rect.Width <= gap * 2;
                if (x - area.Left <= gap * 2) x = area.Left + gap;
                if (y - area.Top <= gap * 2) y = area.Top + gap;
                else if (area.Bottom - y - rect.Height <= gap * 2) y = Math.Max(area.Top, area.Bottom - rect.Height - gap);
            }
            if (rightAligned && !DesktopPet) x = Math.Max(area.Left, area.Right - rect.Width - gap);
            if (!visible) { ResetPosition(); return; }
            if (x != r.Left || y != r.Top) Move(x, y);
        }
        static bool IsControl(DependencyObject item)
        {
            while (item != null)
            {
                if (item is System.Windows.Controls.Primitives.ButtonBase || item is ScrollViewer) return true;
                item = item is Visual ? VisualTreeHelper.GetParent(item) : LogicalTreeHelper.GetParent(item);
            }
            return false;
        }
        void BindWindowPointer(FrameworkElement card, bool pet = false)
        {
            card.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
                dragOrigin = null;
                if (IsControl(e.OriginalSource as DependencyObject)) return;
                if (pet) { StopPetWalk(); petClickPending = e.ClickCount == 1; }
                hovering.Stop();
                if (e.ClickCount == 2)
                {
                    e.Handled = true;
                    if (pet) TogglePet();
                    else ToggleCompact();
                    return;
                }
                if (!prefs.Locked) dragOrigin = e.GetPosition(this);
            };
            card.PreviewMouseLeftButtonUp += delegate {
                dragOrigin = null;
                if (pet)
                {
                    if (petClickPending && card.IsMouseOver)
                    {
                        petCardPinned = !petCardPinned;
                        petCardExpanded = false;
                        ShowPetCard();
                    }
                    petClickPending = false;
                    RenderPet();
                    return;
                }
                if (!detail && !Compact && !prefs.PetMode && card.IsMouseOver)
                {
                    hovering.Interval = TimeSpan.FromMilliseconds(Math.Max(400, Forms.SystemInformation.DoubleClickTime + 20));
                    hovering.Start();
                }
            };
            card.MouseMove += delegate(object sender, MouseEventArgs e) {
                if (!dragOrigin.HasValue || e.LeftButton != MouseButtonState.Pressed) return;
                var delta = e.GetPosition(this) - dragOrigin.Value;
                if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                dragOrigin = null;
                if (pet) petClickPending = false;
                try { DragMove(); } catch (InvalidOperationException) { return; }
                Reposition(true);
                RememberPosition();
                if (pet) RenderPet();
            };
        }
        void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F5) { RefreshSoonManual(); e.Handled = true; }
            if (e.Key == Key.Escape && detail) { pinned = detail = false; Render(); e.Handled = true; }
        }
        async void RefreshSoonManual() { await Refresh(true); }
        void ToggleCompact()
        {
            bool wasPet = DesktopPet;
            prefs.Compact = prefs.PetMode || !Compact;
            prefs.PetMode = false;
            pinned = detail = false;
            Save();
            if (wasPet) RestoreModePosition();
            else Render();
        }
        void ToggleDetails()
        {
            pinned = !pinned;
            detail = pinned;
            Render();
        }
        void Browse(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { MessageBox.Show(this, url, "打开浏览器"); }
        }
        void OpenUsageReport()
        {
            if (data == null) return;
            try
            {
                string report = UsageReport.Write(data, history.Samples, demo, error != null);
                Browse(report);
            }
            catch (IOException) { MessageBox.Show(this, "无法写入本地用量报告，请检查可用磁盘空间。", "额度用量报告"); }
            catch (UnauthorizedAccessException) { MessageBox.Show(this, "当前无法写入本地报告目录。", "额度用量报告"); }
        }
        void PickCli()
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = "Codex CLI (codex.exe)|codex.exe", CheckFileExists = true };
            if (picker.ShowDialog(this) == true)
            {
                prefs.Cli = picker.FileName;
                ConfigurationChanged();
            }
        }
        void ConfigurationChanged()
        {
            selectedCodex = null;
            connectionError = null;
            data = null;
            account = confirmed = null;
            history.ClearView();
            if (queue != null) { queue.ProvideQuota(null); }
            Save();
            nextRead = DateTimeOffset.MinValue;
            RefreshSoon();
        }
        void ShowConnection()
        {
            string message = demo ? "当前为演示模式。" : Status();
            if (connectionError != null)
            {
                var checks = connectionError.Checks.Distinct().ToArray();
                if (checks.Length > 0) message = connectionError.Message + "\n\n" + String.Join("\n", checks);
                if (connectionError.Kind == ConnectionFailure.SignedOut || connectionError.Kind == ConnectionFailure.OtherLogin)
                    message += "\n\n请用同一个 ChatGPT 账号登录 Codex，再核对账号和工作区。";
                else if (connectionError.Kind == ConnectionFailure.Start || connectionError.Kind == ConnectionFailure.Missing ||
                    connectionError.Kind == ConnectionFailure.Unsupported)
                    message += "\n\n请安装或更新官方 Codex CLI，然后刷新。也可以手动选择 codex.exe。";
            }
            else if (selectedCodex != null) message += "\n\n额度来源  " + selectedCodex.Label;
            MessageBox.Show(message, "连接诊断");
        }

        async void LoginToCodex()
        {
            var failure = connectionError;
            if (loginInProgress || failure == null || failure.Kind != ConnectionFailure.SignedOut || failure.Installation == null) return;
            loginInProgress = true;
            try
            {
                using (var process = Process.Start(Codex.CreateStartInfo(failure.Installation.Path, "login")))
                    await Task.Run(() => process.WaitForExit());
                if (!closing) { lastAttempt = DateTimeOffset.MinValue; await Refresh(true); }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                MessageBox.Show("无法启动 Codex 登录。请打开官方登录说明，在终端运行 codex login。", "登录 Codex");
            }
            finally { loginInProgress = false; if (!closing) Render(); }
        }
        void ConfirmShared()
        {
            if (data == null || loading || error != null || String.IsNullOrEmpty(account.Email)) return;
            var candidate = data;
            var result = MessageBox.Show(this,
                "请在 ChatGPT 的「设置 → 用量」核对当前账号和工作区，确认各周期的剩余比例及重置时间与卡片一致。\n\n确认后，本次运行将当前额度标注为「共享额度」。",
                "核对共享额度", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
            if (result == MessageBoxResult.Yes && data == candidate && !loading && error == null)
            {
                confirmed = account;
                confirmedBucket = data.Primary.Id;
                Render();
            }
        }

        MenuItem Menu(string label, Action action, bool enabled = true, bool? check = null)
        {
            var item = new MenuItem { Header = label, IsEnabled = enabled };
            if (check.HasValue) { item.IsCheckable = true; item.IsChecked = check.Value; }
            item.Click += delegate { action(); };
            return item;
        }
        ContextMenu BuildMenu()
        {
            var menu = new ContextMenu();
            menu.Items.Add(Menu("立即刷新（F5）", RefreshSoonManual, !loading));
            menu.Items.Add(Menu("迷你模式", ToggleCompact, true, prefs.Compact && !prefs.PetMode));
            menu.Items.Add(Menu(DesktopPet ? "切回数字卡片" : "额度小宠物", TogglePet));
            petDanceCommand = null;
            if (DesktopPet)
            {
                petDanceCommand = Menu(petDancing ? "停止跳舞" : "让小猫跳舞", TogglePetDance, SystemParameters.ClientAreaAnimation);
                menu.Items.Add(petDanceCommand);
                menu.Items.Add(Menu("空闲时跟随鼠标", TogglePetRoaming, !prefs.Locked, prefs.PetRoaming));
                menu.Items.Add(Menu("完全自由行走（允许上下）", TogglePetFreeWalk, !prefs.Locked && prefs.PetRoaming, prefs.PetFreeWalk));
            }
            var reminders = new MenuItem { Header = "额度恢复提醒" };
            foreach (var choice in RecoveryChoices())
                reminders.Items.Add(Menu(choice.Label, choice.Action ?? delegate { }, choice.Action != null));
            menu.Items.Add(reminders);
            menu.Items.Add(Menu("智能提醒中心…", OpenReminderCenter));
            menu.Items.Add(Menu("测试额度提醒（60 秒）", delegate { ShowQuotaNotice("额度提醒 · 测试", "这是一条模拟提醒，不影响真实额度或任务。"); }));
            menu.Items.Add(Menu("灵感暂存…", OpenIdeas));
            menu.Items.Add(Menu("灵感暂存全局快捷键", ToggleIdeasHotkey, !demo, prefs.IdeasHotkey));
            menu.Items.Add(Menu("自动化任务中心…", OpenTasks));
            QueueSummaryInfo queueInfo = queue == null ? null : queue.GetSummary();
            if (queueInfo != null)
                menu.Items.Add(Menu(queueInfo.UserPaused ? "恢复自动化队列" : "暂停全部自动化任务", ToggleQueuePause, String.IsNullOrEmpty(queueInfo.Problem), queueInfo.UserPaused));
            if (demo)
            {
                menu.Items.Add(Menu("演示：额度偏低", delegate { PreviewRecovery(false); ProcessSmartLowAlerts(); }));
                menu.Items.Add(Menu("演示：额度恢复", delegate { PreviewRecovery(true); ShowQuotaNotice("额度恢复 · 演示", "额度已恢复（模拟）"); }));
            }
            if (!DesktopPet) menu.Items.Add(Menu("固定详情", ToggleDetails, true, pinned));
            menu.Items.Add(Menu("打开用量报告（HTML）", OpenUsageReport, data != null));
            menu.Items.Add(Menu("置顶显示", delegate { prefs.Topmost = Topmost = !Topmost; Save(); }, true, Topmost));
            menu.Items.Add(Menu("锁定位置", delegate { prefs.Locked = !prefs.Locked; Save(); UpdatePetRoaming(); }, true, prefs.Locked));
            menu.Items.Add(Menu("静音低额度提醒", delegate { prefs.Muted = !prefs.Muted; Save(); }, true, prefs.Muted));
            var themes = new MenuItem { Header = "主题" };
            foreach (var item in new[] { "system", "dark", "light" })
            {
                string key = item;
                themes.Items.Add(Menu(item == "system" ? "跟随系统" : item == "dark" ? "深色" : "浅色", delegate {
                    prefs.Theme = key; Save(); Render();
                }, true, prefs.Theme == item));
            }
            var sleepMenu = new MenuItem { Header = "夜间运行时防休眠（默认关闭）" };
            sleepMenu.Items.Add(Menu(prefs.PreventSleep ? "已启用 · 点击关闭" : "启用夜间防休眠", delegate {
                prefs.PreventSleep = !prefs.PreventSleep; Save(); UpdateSleepGuard(); Render(); UpdateTray();
            }, !demo, prefs.PreventSleep));
            string[] periods = { "22:00-06:00", "23:00-07:00", "00:00-08:00" };
            foreach (string period in periods)
            {
                string chosen = period;
                string[] ends = period.Split('-');
                sleepMenu.Items.Add(Menu("授权时段 " + period, delegate {
                    prefs.NightStart = ends[0]; prefs.NightEnd = ends[1]; Save(); UpdateSleepGuard(); UpdateTray();
                }, !demo, prefs.NightStart == ends[0] && prefs.NightEnd == ends[1]));
            }
            sleepMenu.Items.Add(new Separator());
            sleepMenu.Items.Add(Menu("仅保持系统运行、允许关屏；不改电源计划", delegate { }, false));
            menu.Items.Add(sleepMenu);
            menu.Items.Add(themes);
            menu.Items.Add(new Separator());
            menu.Items.Add(Menu("核对并标注共享额度…", ConfirmShared,
                !demo && !loading && error == null && data != null && !HasSharedLabel && !String.IsNullOrEmpty(account.Email)));
            menu.Items.Add(Menu("清除共享额度标注", delegate { confirmed = null; Render(); }, !demo && HasSharedLabel));
            menu.Items.Add(Menu("官方用量说明", delegate { Browse(Codex.UsageLink); }));
            menu.Items.Add(Menu("打开官方用量页面 ↗", delegate { Browse(Codex.UsageSettingsLink); }));
            var mux = new MenuItem { Header = "Codex 多模型" };
            bool muxOn = !demo && MuxFiles.ReadState().Enabled;
            mux.Items.Add(Menu(muxOn ? "已启用 · 点击停用" : "启用多模型（一键生效）",
                delegate { if (muxOn) DisableMuxModels(); else EnableMuxModels(); }, !demo, muxOn));
            mux.Items.Add(Menu("模型配置…", OpenMuxWindow, !demo));
            mux.Items.Add(Menu("重启 Codex 使配置生效", RestartCodexApp, !demo));
            menu.Items.Add(mux);
            menu.Items.Add(Menu("连接诊断…", ShowConnection));
            if (connectionError != null && connectionError.Kind == ConnectionFailure.SignedOut && connectionError.Installation != null)
                menu.Items.Add(Menu("用 ChatGPT 登录 Codex…", LoginToCodex, !loginInProgress));
            menu.Items.Add(Menu("选择 codex.exe…", PickCli, !demo && !loading));
            menu.Items.Add(Menu("恢复自动查找 Codex", delegate { prefs.Cli = ""; ConfigurationChanged(); }, !demo && !loading && !String.IsNullOrEmpty(prefs.Cli)));
            menu.Items.Add(Menu("Codex 安装与登录说明", delegate { Browse(Codex.SetupLink); }));
            menu.Items.Add(new Separator());
            menu.Items.Add(Menu("重置窗口位置", ResetPosition));
            menu.Items.Add(Menu("隐藏到托盘", ToTray));
            menu.Items.Add(Menu("退出", Exit));
            return menu;
        }
        static Brush Color(string color) { return (Brush)new BrushConverter().ConvertFromString(color); }
        void Theme()
        {
            bool dark = prefs.Theme == "dark";
            if (prefs.Theme == "system")
            {
                try
                {
                    dark = Convert.ToInt32(Microsoft.Win32.Registry.GetValue(
                        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0)) == 0;
                }
                catch { dark = true; }
            }
            if (ideasWindow != null) ideasWindow.ApplyTheme(dark);
            if (taskCenterWindow != null) taskCenterWindow.ApplyTheme();
            surface = Color(dark ? "#122033" : "#F9FBFE");
            foreground = Color(dark ? "#F4F8FD" : "#17283B");
            subtle = Color(dark ? "#B4C4D4" : "#4E6279");
            line = Color(dark ? "#34465B" : "#D6E1EA");
            green = Color(dark ? "#59E1BA" : "#006D59");
            amber = Color(dark ? "#FFCA75" : "#955100");
            red = Color(dark ? "#FF9999" : "#B22536");
            hover = Color(dark ? "#24374D" : "#E5EDF5");
            if (SystemParameters.HighContrast)
            {
                surface = SystemColors.WindowBrush;
                foreground = subtle = amber = red = SystemColors.WindowTextBrush;
                green = SystemColors.HotTrackBrush;
                line = hover = SystemColors.ControlBrush;
            }
        }
        TextBlock Text(string value, double size, Brush brush, bool bold = false)
        {
            return new TextBlock { Text = value, FontSize = size, Foreground = brush,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        }
        Button Button(string label, string name, Action click, bool icon = false)
        {
            var button = new Button { Content = label, ToolTip = name, Foreground = subtle, Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), MinHeight = Compact ? 26 : 30, MinWidth = icon ? 29 : 0,
                FontSize = icon ? 16 : 12, Padding = icon ? new Thickness(0) : new Thickness(7, 2, 7, 2), Cursor = Cursors.Hand };
            var template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border));
            border.Name = "ButtonSurface";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            var content = new FrameworkElementFactory(typeof(ContentPresenter));
            content.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            content.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(content);
            template.VisualTree = border;
            foreach (var property in new[] { IsMouseOverProperty, IsKeyboardFocusedProperty })
            {
                var trigger = new Trigger { Property = property, Value = true };
                trigger.Setters.Add(new Setter(Border.BackgroundProperty, hover, "ButtonSurface"));
                template.Triggers.Add(trigger);
            }
            button.Template = template;
            AutomationProperties.SetName(button, name);
            button.Click += delegate { click(); };
            return button;
        }
        DockPanel Row(UIElement first, UIElement last)
        {
            var row = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(last, Dock.Right);
            row.Children.Add(last);
            row.Children.Add(first);
            return row;
        }
        static string ResetLabel(WindowLimit window)
        {
            if (window.AwaitingReset) return "等待确认重置";
            if (!window.Reset.HasValue) return "重置时间未知";
            var time = window.Reset.Value.ToLocalTime();
            return (time.Date == DateTime.Today ? "今天 " + time.ToString("HH:mm") : time.ToString("MM-dd HH:mm")) + " 重置";
        }
        static string CompactReset(WindowLimit window)
        {
            if (window.AwaitingReset) return "重置待确认";
            if (!window.Reset.HasValue) return "重置未知";
            var time = window.Reset.Value.ToLocalTime();
            return "重置 " + time.ToString(time.Date == DateTime.Today ? "HH:mm" : "MM-dd HH:mm");
        }
        static string PlanLabel(string plan)
        {
            if (String.IsNullOrWhiteSpace(plan)) return "套餐未知";
            return String.Join(" ", plan.Replace("_", " ").Replace("-", " ").Split(' ')
                .Select(s => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s)));
        }
        string Scope()
        {
            if (demo) return "演示数据";
            if (data == null) return "";
            return HasSharedLabel ? "共享额度" : data.Primary.Display + " 额度";
        }
        string Status()
        {
            if (demo) return "演示数据";
            if (loading) return "正在刷新…";
            if (error != null) return data == null ? error : "旧数据 · " + data.Fetched.ToString("HH:mm");
            if (data != null && data.Primary.Windows.Any(w => w.AwaitingReset)) return "重置待确认";
            return data == null ? "准备读取…" : "更新于 " + data.Fetched.ToString("HH:mm");
        }
        void Render()
        {
            Theme();
            if (DesktopPet)
            {
                RenderPet();
                return;
            }
            PauseDesktopPet();
            Width = Compact ? 148 : 298;
            var panel = new StackPanel();
            if (Compact)
            {
                if (data != null)
                    foreach (var window in data.Primary.Windows) panel.Children.Add(Limit(window));
                else
                {
                    var unavailable = Wrapped(error ?? "正在连接…", error == null ? subtle : amber);
                    unavailable.Margin = new Thickness(0, 3, 0, 4);
                    panel.Children.Add(unavailable);
                }
                panel.Children.Add(CompactConnection());
                SetCard(panel);
                return;
            }
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(Button("↻", "立即刷新（F5）", RefreshSoonManual, true));
            buttons.Children.Add(Button("−", "收起卡片（也可双击）", ToggleCompact, true));
            buttons.Children.Add(Button("⋯", "打开菜单", OpenMenu, true));
            var title = new StackPanel { Orientation = Orientation.Horizontal, Background = Brushes.Transparent };
            title.Children.Add(new Border { Width = 13, Height = 13, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center,
                BorderBrush = green, BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(8) });
            title.Children.Add(Text("ChatGPT", 15, foreground, true));
            panel.Children.Add(Row(title, buttons));
            string who = account != null && account.IsChatGpt ? account.Display + "  ·  " + PlanLabel(account.Plan) : "ChatGPT 账号";
            var identity = Text(who, 12, subtle);
            identity.ToolTip = who;
            identity.Margin = new Thickness(0, 2, 0, 9);
            panel.Children.Add(identity);
            if (!String.IsNullOrEmpty(Scope()) && !demo)
            {
                var scope = Text(Scope(), 11, green, true);
                scope.Margin = new Thickness(0, 0, 0, 4);
                panel.Children.Add(scope);
            }
            if (data != null)
            {
                foreach (var window in data.Primary.Windows) panel.Children.Add(Limit(window));
            }
            else if (error != null)
            {
                var kind = connectionError == null ? ConnectionFailure.Service : connectionError.Kind;
                bool missingManual = kind == ConnectionFailure.Missing && !String.IsNullOrEmpty(prefs.Cli);
                string label = missingManual ? "恢复自动查找 Codex" :
                    kind == ConnectionFailure.Missing || kind == ConnectionFailure.Start || kind == ConnectionFailure.Unsupported
                    ? "安装或更新 Codex ↗" : kind == ConnectionFailure.SignedOut ? "用 ChatGPT 登录 Codex…" :
                    kind == ConnectionFailure.OtherLogin ? "查看登录说明 ↗" : "重试";
                panel.Children.Add(Button(label, label, delegate {
                    if (label == "重试") RefreshSoonManual();
                    else if (missingManual) { prefs.Cli = ""; ConfigurationChanged(); }
                    else if (kind == ConnectionFailure.SignedOut) LoginToCodex();
                    else Browse(Codex.SetupLink);
                }));
            }
            var foot = Text(Status(), 11, error != null ? amber : subtle);
            if (data == null) { foot.TextWrapping = TextWrapping.Wrap; foot.TextTrimming = TextTrimming.None; }
            foot.ToolTip = error ?? Status();
            var footer = Row(foot, Button(pinned ? "收起详情" : "详情 ›", pinned ? "收起详情" : "固定详情", ToggleDetails));
            panel.Children.Add(new Border { BorderBrush = line, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(0, 2, 0, 0), Child = footer });
            panel.Children.Add(QueueCard());
            if (detail) panel.Children.Add(Details());
            SetCard(panel);
        }
        void OpenMenu()
        {
            ContextMenu = BuildMenu();
            ContextMenu.PlacementTarget = this;
            ContextMenu.IsOpen = true;
        }
        void SetCard(UIElement panel)
        {
            var frame = new Border { Background = surface, BorderBrush = line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(Compact ? 13 : 18),
                Padding = Compact ? new Thickness(9, 4, 9, 2) : new Thickness(15, 8, 15, 10),
                Child = panel };
            BindWindowPointer(frame);
            frame.ContextMenu = BuildMenu();
            Content = frame;
        }
        UIElement CompactConnection()
        {
            bool online = error == null && data != null;
            var tone = online ? green : error == null ? subtle : amber;
            string label = loading ? "连接中" : online ? Math.Max(1, data.LatencyMs) + " ms" : error == null ? "待连接" :
                data == null ? "连接异常" : "离线 · 旧值";
            var indicator = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            indicator.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 6, 0), Background = loading ? subtle : tone, VerticalAlignment = VerticalAlignment.Center });
            if (!String.IsNullOrEmpty(label)) indicator.Children.Add(Text(label, 10, loading ? subtle : tone, online));
            indicator.ToolTip = loading ? "正在读取额度" : error ?? (online ? (demo ? "模拟连接 · " : "连接正常 · ") + Math.Max(1, data.LatencyMs) + " ms" : "等待响应");
            AutomationProperties.SetName(indicator, loading ? "连接中" : online ? "连接正常，" + Math.Max(1, data.LatencyMs) + " 毫秒" : label);
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            var tasks = Button("", "自动化任务中心", OpenTasks, true);
            tasks.MinWidth = 24; tasks.Width = 24;
            tasks.Content = new System.Windows.Shapes.Path {
                Width = 14, Height = 14, Stretch = Stretch.Uniform, Stroke = subtle, StrokeThickness = 1.4,
                StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                Data = Geometry.Parse("M 2,2 L 14,2 14,14 2,14 Z M 4,6 L 5.5,7.5 8,5 M 9.5,7 L 12,7 M 4,10 L 5.5,11.5 8,9 M 9.5,11 L 12,11")
            };
            var more = Button("⋯", "打开菜单", OpenMenu, true);
            more.MinWidth = 24; more.Width = 24;
            actions.Children.Add(tasks); actions.Children.Add(more);
            return new Border { BorderBrush = line, BorderThickness = new Thickness(0, 1, 0, 0),
                Margin = new Thickness(0, 3, 0, 0), Padding = new Thickness(0),
                Child = Row(indicator, actions) };
        }
        UIElement Limit(WindowLimit window)
        {
            var value = window.AwaitingReset ? null : window.Remaining;
            var tone = error != null || !value.HasValue ? subtle : value <= 5 ? red : value <= 20 ? amber : green;
            var stack = new StackPanel { Margin = new Thickness(0, Compact ? 3 : 8, 0, Compact ? 0 : 4) };
            var label = Text((Compact ? window.ShortLabel : window.Label) + "剩余", Compact ? 12 : 13, foreground);
            var percent = Text(WindowLimit.Percent(value), Compact ? 17 : 24, tone, true);
            percent.FontFamily = new FontFamily("Segoe UI Variable, Segoe UI");
            stack.Children.Add(Row(label, percent));
            if (Compact)
            {
                var resetText = Text(CompactReset(window) + (HasRecoveryReminder(window) ? " · 已约" : ""), 10.5, subtle);
                resetText.ToolTip = ResetLabel(window) + (HasRecoveryReminder(window) ? " · 已预约恢复提醒" : "");
                stack.Children.Add(resetText);
                return stack;
            }
            var track = new Grid { Height = 5, Margin = new Thickness(0, 4, 0, 4) };
            track.Children.Add(new Border { Background = line, CornerRadius = new CornerRadius(3) });
            if (value > 0)
            {
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(value.Value, GridUnitType.Star) });
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - value.Value, GridUnitType.Star) });
                Grid.SetColumnSpan(track.Children[0], 2);
                track.Children.Add(new Border { Background = tone, CornerRadius = new CornerRadius(3) });
            }
            stack.Children.Add(track);
            string reset = ResetLabel(window);
            if (HasRecoveryReminder(window)) reset += "  ·  已预约恢复提醒";
            else if (error == null && value <= 5) reset += "  ·  告急";
            else if (error == null && value <= 20) reset += "  ·  偏低";
            stack.Children.Add(Text(reset, 11, tone == green ? subtle : tone));
            stack.Children.Add(ForecastLine(window));
            return stack;
        }
        UIElement Details()
        {
            var block = new StackPanel { Margin = new Thickness(0, 5, 0, 0) };
            if (error != null) block.Children.Add(Wrapped(error, amber));
            if (data != null)
            {
                block.Children.Add(UsageSummary());
                block.Children.Add(ForecastDetails());
                block.Children.Add(Wrapped(demo ? "模拟额度" : "来源  " + (selectedCodex == null ? "Codex App Server" : selectedCodex.Label), subtle));
                block.Children.Add(Wrapped("上次成功  " + data.Fetched.ToLocalTime().ToString("MM-dd HH:mm:ss"), subtle));
                foreach (var quota in new[] { data.Primary }.Concat(data.Extras))
                    foreach (var window in quota.Windows)
                        block.Children.Add(Wrapped(quota.Display + " · " + window.Label +
                            (window.AwaitingReset ? "，等待确认重置" :
                            "，已用 " + WindowLimit.Percent(window.Used) + "，剩余 " +
                            WindowLimit.Percent(window.Remaining) + "，" + ResetLabel(window)), subtle));
            }
            if (!demo) block.Children.Add(Button("官方用量说明 ↗", "打开官方用量说明", delegate { Browse(Codex.UsageLink); }));
            int screenHeight = (Handle == IntPtr.Zero ? DefaultArea : Forms.Screen.FromHandle(Handle).WorkingArea).Height;
            return new ScrollViewer { Content = block, MaxHeight = Math.Max(100, Math.Min(264, screenHeight / Scale - 293)),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        }
        UIElement UsageSummary()
        {
            var block = new StackPanel();
            var link = Button("打开用量报告 ↗", "用浏览器打开完整用量报告", OpenUsageReport);
            link.Foreground = green;
            link.FontWeight = FontWeights.SemiBold;
            var label = Text("近 24 小时", 12, foreground, true);
            block.Children.Add(Row(label, link));
            long cutoff = UsageHistory.Seconds(DateTimeOffset.Now.AddHours(-24));
            var samples = history.Samples.Where(s => s.Time >= cutoff).ToArray();
            foreach (var window in data.Primary.Windows.GroupBy(w => w.Minutes).Select(g => g.First()))
            {
                var values = samples.SelectMany(s => s.Readings).Where(r => r.Minutes == window.Minutes).ToArray();
                string peak = WindowLimit.Percent(values.Length == 0 ? null : (double?)values.Max(r => r.Used));
                var row = Row(Text(window.Label + "已用峰值", 11, subtle), Text(peak, 15, foreground, true));
                row.Margin = new Thickness(0, 2, 0, 2);
                block.Children.Add(row);
            }
            block.Children.Add(Wrapped(samples.Length + " 次" + (demo ? "模拟" : "") + "采样", subtle));
            return new Border { Child = block, Padding = new Thickness(10, 3, 10, 5), Margin = new Thickness(0, 1, 0, 6),
                Background = hover, CornerRadius = new CornerRadius(9) };
        }
        TextBlock Wrapped(string content, Brush brush)
        {
            var text = Text(content, 11, brush);
            text.TextWrapping = TextWrapping.Wrap;
            text.Margin = new Thickness(0, 2, 0, 2);
            return text;
        }
    }

    // Shell notification duration is controlled by Windows; this non-modal
    // app-owned reminder uses a monotonic timer and closes independently.
    sealed class QuotaNoticeWindow : Window
    {
        internal const int TimeoutSeconds = 60;
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        readonly Stopwatch elapsed = new Stopwatch();
        readonly TimeSpan duration;
        readonly StackPanel messages = new StackPanel();
        readonly TextBlock countdown = new TextBlock { FontSize = 12 };
        readonly Brush ink, muted;
        internal int RemainingSeconds { get { return Math.Max(0, (int)Math.Ceiling((duration - elapsed.Elapsed).TotalSeconds)); } }
        internal bool TimerRunning { get { return timer.IsEnabled; } }

        internal QuotaNoticeWindow(bool dark, Action reveal, int timeoutSeconds = TimeoutSeconds)
        {
            duration = TimeSpan.FromSeconds(timeoutSeconds);
            Title = "ChatGPT 额度提醒";
            ShowInTaskbar = false; ShowActivated = false; Topmost = true;
            WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.Manual;
            SizeToContent = SizeToContent.Height;
            Width = Math.Min(350, Math.Max(180, SystemParameters.WorkArea.Width - 24));
            MaxHeight = Math.Max(100, SystemParameters.WorkArea.Height - 24);
            Background = dark ? new SolidColorBrush(Color.FromRgb(30, 34, 42)) : Brushes.White;
            ink = dark ? Brushes.WhiteSmoke : new SolidColorBrush(Color.FromRgb(22, 29, 40));
            muted = dark ? Brushes.LightGray : Brushes.DimGray;
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            var panel = new StackPanel { Margin = new Thickness(16) };
            var header = new DockPanel { LastChildFill = true };
            var close = new Button { Content = "×", Width = 30, Height = 26, ToolTip = "立即关闭" };
            close.Click += delegate { Close(); };
            DockPanel.SetDock(close, Dock.Right); header.Children.Add(close);
            header.Children.Add(new TextBlock { Text = "额度提醒", FontSize = 18, FontWeight = FontWeights.SemiBold, Foreground = ink, VerticalAlignment = VerticalAlignment.Center });
            panel.Children.Add(header);
            panel.Children.Add(new ScrollViewer { Content = messages, MaxHeight = 260, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 10) });
            countdown.Foreground = muted; panel.Children.Add(countdown);
            var open = new Button { Content = "查看额度", Padding = new Thickness(12, 4, 12, 4), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
            open.Click += delegate { Close(); if (reveal != null) reveal(); };
            panel.Children.Add(open);
            Content = new Border { BorderBrush = dark ? Brushes.DimGray : Brushes.LightGray, BorderThickness = new Thickness(1), Child = panel };
            SizeChanged += delegate { Position(); };
            Loaded += delegate { Position(); };
            PreviewKeyDown += delegate(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
            timer.Tick += delegate {
                if (RemainingSeconds <= 0) { Close(); return; }
                UpdateCountdown();
            };
        }
        void Position()
        {
            Rect area = SystemParameters.WorkArea;
            Left = Math.Max(area.Left, area.Right - ActualWidth - 12);
            Top = Math.Max(area.Top, area.Bottom - ActualHeight - 12);
        }
        void UpdateCountdown() { countdown.Text = "将在 " + RemainingSeconds + " 秒后自动关闭"; }
        internal void Append(string title, string body)
        {
            var entry = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            entry.Children.Add(new TextBlock { Text = title, Foreground = ink, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            entry.Children.Add(new TextBlock { Text = body, Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
            messages.Children.Add(entry);
            while (messages.Children.Count > 4) messages.Children.RemoveAt(0);
            elapsed.Restart(); UpdateCountdown(); timer.Start();
        }
        protected override void OnClosed(EventArgs e)
        {
            timer.Stop(); elapsed.Stop(); base.OnClosed(e);
        }
    }

    sealed partial class Widget
    {
        QuotaNoticeWindow quotaNotice;
        void ShowQuotaNotice(string title, string text)
        {
            if (closing) return;
            if (quotaNotice == null)
            {
                bool dark = prefs.Theme == "dark";
                if (prefs.Theme == "system") { try { dark = (int)Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) == 0; } catch { } }
                var notice = new QuotaNoticeWindow(dark, Reveal);
                quotaNotice = notice;
                notice.Closed += delegate { if (quotaNotice == notice) quotaNotice = null; };
                notice.Append(title, text);
                notice.Show();
            }
            else quotaNotice.Append(title, text);
        }
    }
}

