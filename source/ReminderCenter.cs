using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ChatGPTQuota
{
    public sealed class ReminderSeen
    {
        public string Scope;
        public int Minutes, Threshold;
        public long ResetUtcTicks;
    }

    public sealed class ReminderEvent
    {
        public string Scope, Kind, Message, Outcome;
        public long TimeUtcTicks;
    }

    internal static class ReminderPolicy
    {
        internal static readonly int[] DefaultThresholds = { 50, 20, 5 };

        internal static bool TryThresholds(string text, out List<int> values)
        {
            values = new List<int>();
            foreach (var token in (text ?? "").Split(new[] { ',', '，', ' ', '、', ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int v;
                if (!Int32.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) || v < 1 || v > 100)
                    return false;
                if (!values.Contains(v)) values.Add(v);
            }
            values.Sort((a, b) => b.CompareTo(a));
            return values.Count > 0 && values.Count <= 10;
        }

        internal static bool TryTime(string value, out TimeSpan result)
        {
            DateTime parsed;
            if (DateTime.TryParseExact((value ?? "").Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
            { result = parsed.TimeOfDay; return true; }
            result = TimeSpan.Zero; return false;
        }

        internal static bool IsQuiet(Preferences prefs, DateTimeOffset now)
        {
            TimeSpan start, end;
            if (!prefs.QuietReminders || !TryTime(prefs.QuietStart, out start) ||
                !TryTime(prefs.QuietEnd, out end) || start == end) return false;
            var local = now.TimeOfDay;
            return start < end ? local >= start && local < end : local >= start || local < end;
        }

        internal static void Normalize(Preferences prefs, DateTimeOffset now)
        {
            prefs.ReminderThresholds = (prefs.ReminderThresholds ?? DefaultThresholds.ToList())
                .Where(v => v >= 1 && v <= 100).Distinct().OrderByDescending(v => v).Take(10).ToList();
            if (prefs.ReminderThresholds.Count == 0) prefs.ReminderThresholds = DefaultThresholds.ToList();
            long cutoff = now.UtcDateTime.AddDays(-30).Ticks;
            prefs.SeenReminders = (prefs.SeenReminders ?? new List<ReminderSeen>())
                .Where(s => s != null && !String.IsNullOrEmpty(s.Scope) && s.ResetUtcTicks > now.UtcDateTime.Ticks
                    && s.Threshold >= 1 && s.Threshold <= 100 && s.Minutes > 0).ToList();
            prefs.ReminderHistory = (prefs.ReminderHistory ?? new List<ReminderEvent>())
                .Where(r => r != null && !String.IsNullOrEmpty(r.Scope) && r.TimeUtcTicks >= cutoff && r.TimeUtcTicks <= DateTime.MaxValue.Ticks)
                .OrderByDescending(r => r.TimeUtcTicks).Take(200).ToList();
        }

        // A window can cross several thresholds at once. Only the most severe
        // newly crossed threshold is shown; all crossed levels are persisted.
        internal static int? Cross(Preferences prefs, string scope, int minutes, long resetTicks, double? remaining, DateTimeOffset now)
        {
            if (String.IsNullOrEmpty(scope) || !remaining.HasValue || Double.IsNaN(remaining.Value)
                || Double.IsInfinity(remaining.Value) || remaining.Value < 0 || remaining.Value > 100
                || minutes <= 0 || resetTicks <= now.UtcDateTime.Ticks) return null;
            int? result = null;
            foreach (int level in prefs.ReminderThresholds.Where(t => remaining <= t))
            {
                if (prefs.SeenReminders.Any(s => s.Scope == scope && s.Minutes == minutes &&
                    s.Threshold == level && s.ResetUtcTicks == resetTicks)) continue;
                prefs.SeenReminders.Add(new ReminderSeen { Scope = scope, Minutes = minutes, Threshold = level, ResetUtcTicks = resetTicks });
                if (!result.HasValue || level < result.Value) result = level;
            }
            return result;
        }

        internal static string Outcome(Preferences prefs, bool recovery, DateTimeOffset now)
        {
            if (IsQuiet(prefs, now)) return "免打扰 · 仅记录";
            if (!recovery && prefs.Muted) return "静音 · 仅记录";
            return "已弹窗";
        }

        internal static void Record(Preferences prefs, string scope, string kind, string message, string outcome, DateTimeOffset now)
        {
            if (String.IsNullOrEmpty(scope)) return;
            prefs.ReminderHistory.Insert(0, new ReminderEvent { Scope = scope, Kind = kind, Message = message,
                Outcome = outcome, TimeUtcTicks = now.UtcDateTime.Ticks });
            if (prefs.ReminderHistory.Count > 200) prefs.ReminderHistory.RemoveRange(200, prefs.ReminderHistory.Count - 200);
        }

        internal static IEnumerable<ReminderEvent> ForScope(Preferences prefs, string scope)
        {
            return prefs.ReminderHistory.Where(r => r.Scope == scope).OrderByDescending(r => r.TimeUtcTicks);
        }
    }

    sealed partial class Widget
    {
        ReminderCenterWindow reminderCenter;
        bool reminderWriteFailed;
        string ReminderScope() { return data == null ? null : UsageHistory.ScopeKey(data); }
        void InitReminders() { ReminderPolicy.Normalize(prefs, DateTimeOffset.Now); }
        void ProcessSmartLowAlerts()
        {
            if (data == null || error != null || data.Primary == null) return;
            string scope = ReminderScope();
            if (String.IsNullOrEmpty(scope)) return;
            var now = DateTimeOffset.Now;
            if (!demo && (data.Fetched > now.AddMinutes(1) || now - data.Fetched > TimeSpan.FromMinutes(2))) return;
            ReminderPolicy.Normalize(prefs, now);
            var notices = new List<string>();
            string outcome = ReminderPolicy.Outcome(prefs, false, now);
            foreach (var window in UniqueWindows(data))
            {
                if (!window.Reset.HasValue || window.Reset.Value <= now) continue;
                int? level = ReminderPolicy.Cross(prefs, scope, window.Minutes, window.Reset.Value.UtcDateTime.Ticks, window.Remaining, now);
                if (!level.HasValue) continue;
                string text = window.Label + " 剩余 " + WindowLimit.Percent(window.Remaining) + "（" + level + "% 阈值） · " + ResetLabel(window);
                ReminderPolicy.Record(prefs, scope, "低额度", text, outcome, now);
                notices.Add(text);
            }
            if (notices.Count > 0)
            {
                reminderWriteFailed = !Save();
                if (outcome == "已弹窗") ShowQuotaNotice("ChatGPT 额度提醒", String.Join("\n", notices));
            }
            if (reminderCenter != null) reminderCenter.RefreshHistory();
        }

        void RecordRecoveryNotice(string scope, List<string> notices)
        {
            var now = DateTimeOffset.Now;
            ReminderPolicy.Normalize(prefs, now);
            string outcome = ReminderPolicy.Outcome(prefs, true, now);
            string message = String.Join("，", notices);
            ReminderPolicy.Record(prefs, scope, "恢复", message, outcome, now);
            reminderWriteFailed = !Save(); // Persist completed reservations and history together.
            if (outcome == "已弹窗") ShowQuotaNotice(demo ? "额度已恢复 · 演示" : "ChatGPT 额度已恢复", message);
            if (reminderCenter != null) reminderCenter.RefreshHistory();
        }

        void OpenReminderCenter()
        {
            if (reminderCenter == null)
            {
                reminderCenter = new ReminderCenterWindow(prefs, ReminderScope, () => reminderWriteFailed, () => {
                    reminderWriteFailed = !Save();
                    if (!reminderWriteFailed)
                    {
                        Render();
                        UpdateTray();
                    }
                    return !reminderWriteFailed;
                }, () => ShowQuotaNotice("额度提醒 · 测试", "模拟提醒，不影响额度、记录或任务。"));
                reminderCenter.Closed += delegate { reminderCenter = null; };
                reminderCenter.Show();
            }
            else reminderCenter.Activate();
        }

        void CloseReminderCenter() { if (reminderCenter != null) reminderCenter.Close(); }
    }

    sealed class ReminderCenterWindow : Window
    {
        readonly Preferences prefs;
        readonly Func<string> scope;
        readonly Func<bool> failed, save;
        readonly TextBox threshold, start, end;
        readonly CheckBox quiet, muted;
        readonly TextBlock info, log;
        readonly StackPanel rows;
        readonly Brush panelInk;

        internal ReminderCenterWindow(Preferences prefs, Func<string> scope, Func<bool> failed, Func<bool> save, Action test)
        {
            this.prefs = prefs; this.scope = scope; this.failed = failed; this.save = save;
            Title = "智能提醒中心";
            Width = Math.Min(700, Math.Max(400, SystemParameters.WorkArea.Width - 24));
            Height = Math.Min(690, Math.Max(360, SystemParameters.WorkArea.Height - 24));
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            FontSize = 13;
            // Explicit palette keeps the content legible in rendered previews and desktop themes.
            bool dark = prefs.Theme == "dark";
            if (prefs.Theme == "system")
            {
                try { dark = Convert.ToInt32(Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1)) == 0; }
                catch { }
            }
            Background = dark ? new SolidColorBrush(Color.FromRgb(24, 34, 48)) : new SolidColorBrush(Color.FromRgb(248, 250, 253));
            panelInk = dark ? Brushes.WhiteSmoke : new SolidColorBrush(Color.FromRgb(23, 40, 59));
            if (SystemParameters.HighContrast) { Background = SystemColors.WindowBrush; panelInk = SystemColors.WindowTextBrush; }
            Foreground = panelInk;
            var body = new StackPanel { Margin = new Thickness(20) };
            System.Windows.Documents.TextElement.SetForeground(body, panelInk);
            body.Children.Add(new TextBlock { Text = "智能提醒中心", FontSize = 24, FontWeight = FontWeights.SemiBold });
            body.Children.Add(Description("低额度与恢复提醒默认 60 秒自动关闭。每个额度周期的同一阈值只提醒一次，即使重启程序。"));
            body.Children.Add(Heading("剩余额度阈值 (%)"));
            threshold = new TextBox { Text = String.Join(", ", prefs.ReminderThresholds), Padding = new Thickness(6), ToolTip = "逗号分隔，1–100 的整数，最多 10 个" };
            body.Children.Add(threshold);
            body.Children.Add(Description("例如 50, 20, 5；一次跨过多个阈值时，只弹出最紧急的一条。"));
            muted = new CheckBox { Content = "静音低额度提醒（只记录，不影响手动预约的恢复提醒）", IsChecked = prefs.Muted, Margin = new Thickness(0, 10, 0, 5) };
            body.Children.Add(muted);
            quiet = new CheckBox { Content = "启用免打扰时段（低额度与恢复提醒只记历史，不弹窗）", IsChecked = prefs.QuietReminders, Margin = new Thickness(0, 5, 0, 5) };
            body.Children.Add(quiet);
            var times = new StackPanel { Orientation = Orientation.Horizontal };
            start = new TextBox { Text = prefs.QuietStart, Width = 85, Padding = new Thickness(5), ToolTip = "HH:mm" };
            end = new TextBox { Text = prefs.QuietEnd, Width = 85, Padding = new Thickness(5), ToolTip = "HH:mm" };
            times.Children.Add(start); times.Children.Add(new TextBlock { Text = " 至 ", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10,0,10,0) }); times.Children.Add(end);
            quiet.Checked += delegate { start.IsEnabled = end.IsEnabled = true; };
            quiet.Unchecked += delegate { start.IsEnabled = end.IsEnabled = false; };
            start.IsEnabled = end.IsEnabled = quiet.IsChecked == true;
            body.Children.Add(times); body.Children.Add(Description("使用本机时间，支持跨午夜。静音/免打扰不会暂停或改变任务；结束后不补弹旧提醒。"));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 4) };
            var apply = new Button { Content = "保存设置", Padding = new Thickness(12, 6, 12, 6) };
            apply.Click += delegate { Apply(); }; buttons.Children.Add(apply);
            var preview = new Button { Content = "测试 60 秒提醒", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(8,0,0,0) };
            preview.Click += delegate { if (test != null) test(); }; buttons.Children.Add(preview);
            body.Children.Add(buttons);
            info = Description(""); info.Foreground = Brushes.DarkOrange; body.Children.Add(info);
            body.Children.Add(Heading("本账号 / 工作区 · 最近提醒"));
            log = Description(""); body.Children.Add(log);
            rows = new StackPanel(); body.Children.Add(rows);
            Content = new ScrollViewer { Content = body, Background = Background, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            RefreshHistory();
        }

        static TextBlock Heading(string text) { return new TextBlock { Text = text, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 13, 0, 7) }; }
        static TextBlock Description(string text) { return new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 5) }; }
        void Apply()
        {
            List<int> values;
            TimeSpan st, en;
            if (!ReminderPolicy.TryThresholds(threshold.Text, out values))
            { info.Text = "请输入 1–100 的整数，用逗号分隔，至少一项，最多十项。"; return; }
            if (!ReminderPolicy.TryTime(start.Text, out st) || !ReminderPolicy.TryTime(end.Text, out en) || (quiet.IsChecked == true && st == en))
            { info.Text = "时间请输入 HH:mm；启用免打扰时，起止时间不能相同。"; return; }
            var old = prefs.ReminderThresholds; bool oldMuted = prefs.Muted, oldQuiet = prefs.QuietReminders;
            string os = prefs.QuietStart, oe = prefs.QuietEnd;
            prefs.ReminderThresholds = values; prefs.Muted = muted.IsChecked == true;
            prefs.QuietReminders = quiet.IsChecked == true;
            prefs.QuietStart = st.ToString(@"hh\:mm"); prefs.QuietEnd = en.ToString(@"hh\:mm");
            if (!save())
            {
                prefs.ReminderThresholds = old; prefs.Muted = oldMuted; prefs.QuietReminders = oldQuiet; prefs.QuietStart = os; prefs.QuietEnd = oe;
                info.Text = "未能保存本地设置，请检查程序目录权限。原设置保留。"; return;
            }
            threshold.Text = String.Join(", ", values);
            info.Foreground = panelInk;
            info.Text = "已保存，下一次成功读取额度后生效。";
            RefreshHistory();
        }

        internal void RefreshHistory()
        {
            // Does not overwrite input draft or show data from another scope.
            string key = scope();
            var entries = String.IsNullOrEmpty(key) ? new List<ReminderEvent>() : ReminderPolicy.ForScope(prefs, key).ToList();
            log.Text = (String.IsNullOrEmpty(key) ? "尚无已确认的账号额度。" : entries.Count == 0 ? "暂无提醒记录。" : "近 30 天，最多 200 条（本地保存）。") +
                (failed() ? "  注意：上次保存失败，重启后可能重复提醒。" : "");
            rows.Children.Clear();
            foreach (var e in entries)
            {
                string at = new DateTime(e.TimeUtcTicks, DateTimeKind.Utc).ToLocalTime().ToString("MM-dd HH:mm:ss");
                rows.Children.Add(new Border { BorderThickness = new Thickness(0,0,0,1), BorderBrush = SystemColors.ControlLightBrush,
                    Padding = new Thickness(0, 7, 0, 7), Child = Description(at + " · " + e.Kind + " · " + e.Outcome + "\n" + e.Message) });
            }
        }
    }
}