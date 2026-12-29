using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Interop;
using System.Threading;
using System.Windows.Media;
using System.Windows.Threading;
using System.ComponentModel;
using Forms = System.Windows.Forms;

namespace ChatGPTQuota
{
    static class TaskUi
    {
        public static void EnableCompatibleRendering(Window window)
        {
            window.SourceInitialized += delegate {
                var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
                if (source != null && source.CompositionTarget != null)
                    source.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
            };
        }
        public static void ApplyPalette(FrameworkElement target, bool dark)
        {
            bool contrast = SystemParameters.HighContrast;
            string[] keys = { "Page", "Rail", "Paper", "Ink", "Muted", "Line", "Accent", "OnAccent", "Tint", "Danger" };
            string[] colors = dark
                ? new[] { "#142235", "#101B2A", "#1B2C41", "#F2F7FD", "#ADBED2", "#394C63", "#66E1BF", "#0B2924", "#203F41", "#FFABB1" }
                : new[] { "#F9FBFD", "#F0F4F8", "#FFFFFF", "#192C40", "#54687E", "#D6E0E9", "#087563", "#FFFFFF", "#D8F1EB", "#B53649" };
            Brush[] system = { SystemColors.WindowBrush, SystemColors.WindowBrush, SystemColors.WindowBrush,
                SystemColors.WindowTextBrush, SystemColors.WindowTextBrush, SystemColors.WindowTextBrush,
                SystemColors.HighlightBrush, SystemColors.HighlightTextBrush, SystemColors.WindowBrush, SystemColors.WindowTextBrush };
            for (int i = 0; i < keys.Length; i++)
            {
                Brush brush = contrast ? system[i] : (Brush)new BrushConverter().ConvertFromString(colors[i]);
                target.Resources[keys[i]] = brush;
            }
        }
        public static bool IsDark(string theme)
        {
            if (theme == "dark") return true;
            if (theme == "light") return false;
            try
            {
                return Convert.ToInt32(Microsoft.Win32.Registry.GetValue(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0)) == 0;
            }
            catch { return true; }
        }
    }

    static class TaskText
    {
        public static string WindowLabel(int minutes)
        {
            if (minutes == 10080) return "周额度";
            if (minutes == 0) return "额度";
            if (minutes % 1440 == 0) return (minutes / 1440) + " 天";
            if (minutes % 60 == 0) return (minutes / 60) + " 小时";
            return minutes + " 分钟";
        }
        public static string ZoneName(string id)
        {
            TimeZoneInfo zone = QueueEngine.ResolveZone(id);
            return (String.IsNullOrWhiteSpace(id) ? "本机时区 " : "") + zone.Id;
        }
        public static string TriggerText(TaskItem t)
        {
            if (t == null) return "";
            switch (t.TriggerType)
            {
                case TriggerTypes.Recovery:
                    return "本次额度恢复 · " + WindowLabel(t.RecoveryWindowMinutes) +
                        (t.RecoveryResetUtcTicks > 1000000000000L ? " · 预约重置 " + QueueTime.LocalLabel(t.RecoveryResetUtcTicks, "MM-dd HH:mm") +
                        " · 基准余量 " + t.RecoveryRemaining.ToString("0.#", CultureInfo.InvariantCulture) + "%" : " · 确认启用时按当前样本确定基准");
                case TriggerTypes.At:
                    return "指定日期时间 · " + QueueTime.LocalLabel(t.DueUtcTicks, "yyyy-MM-dd HH:mm") +
                        (t.LatestStartUtcTicks > 0 ? " · 最晚开始 " + QueueTime.LocalLabel(t.LatestStartUtcTicks, "MM-dd HH:mm") : "");
                case TriggerTypes.Delay:
                    return "延迟 " + t.DelayMinutes + " 分钟" +
                        (t.DueUtcTicks > 1000000000000L ? "（计划 " + QueueTime.LocalLabel(t.DueUtcTicks, "MM-dd HH:mm") + "）" : "（确认启用时开始计时）");
                case TriggerTypes.After: return "上一个任务完成后 · 前置 " + (String.IsNullOrEmpty(t.DependsOn) ? "未选择" : t.DependsOn);
                case TriggerTypes.Daily:
                    return "每天 " + t.DailyTime + " · " + ZoneName(t.TimeZoneId) +
                        (String.IsNullOrWhiteSpace(t.LatestStartLocal) ? "" : " · 最晚开始 " + t.LatestStartLocal);
                default: return t.TriggerType;
            }
        }
        public static string ShortId(string id)
        {
            if (String.IsNullOrEmpty(id)) return "无";
            return id.Length <= 8 ? id : "…" + id.Substring(id.Length - 8);
        }
        public static string ShortPath(string path)
        {
            if (String.IsNullOrEmpty(path)) return "";
            int slash = path.LastIndexOfAny(new[] { '\\', '/' });
            if (slash < 0) return path;
            int prev = path.LastIndexOfAny(new[] { '\\', '/' }, Math.Max(0, slash - 1));
            return prev >= 0 && prev < slash ? "…" + path.Substring(prev) : path;
        }
        public static string RunTime(long ticks)
        {
            return ticks > 0 ? QueueTime.LocalLabel(ticks, "MM-dd HH:mm:ss") : "—";
        }
        public static string NextStepText(TaskItem task, RunInstance run)
        {
            if (run != null)
            {
                string kind = run.AttentionKind ?? "";
                if (run.State == RunStates.NeedsAttention)
                {
                    if (kind == "approval") return "审批请求不会自动同意，本轮已请求中断。请到 Codex 核对或人工执行，再取消本轮并按需重新运行。";
                    if (kind == "quotaManual") return "选择继续续做（等待额度恢复）或取消本轮；也可先到 Codex 对话核对已完成部分。";
                    if (kind == "quotaMax") return "已达续做上限；需要继续时选择继续续做并确认，或取消本轮。";
                    if (kind == "unknownSubmit") return "先核对提交结果，再选择确认未发送并重新排队或取消本轮；不要直接重发。";
                    if (kind == "unknown") return "回执不明不会自动重发；取消前先到 Codex 对话核对该轮是否已执行。";
                    if (kind == "auth") return "重新确认本机 ChatGPT 登录与工作区，再决定是否重新运行。";
                    if (kind == "runtime" || kind == "write") return "检查本机 Codex 运行时或队列目录写入权限，处理后恢复队列并按需重新运行。";
                    if (kind == "target") return "到本机 Codex 核对目标对话的目录、归档或活动状态，再重新选择目标。";
                    if (kind == "review" || kind == "acceptance") return "在任务中心核对结果与交付物，选择复核通过或复核未通过。";
                    return "按等待原因人工处理后再恢复队列。";
                }
                if (run.State == RunStates.WaitingRetry) return "连接失败发生在发送前，会按退避时间自动重试，无需手动重发。";
                if (run.State == RunStates.WaitingRecovery) return "达到所选额度恢复条件后自动在同一对话续做；也可以取消本轮。";
                if (run.State == RunStates.Submitting) return "已先保存提交意图，等待 Codex 轮次标识；期间不会派发其他任务。";
                if (run.State == RunStates.Running) return "监听当前 Codex 轮次，收到终态后按验收方式归档；不要重复提交。";
            }
            if (task == null) return "";
            if (task.State == TaskStates.Draft) return "编辑并确认启用后才会进入队列。";
            if (task.State == TaskStates.Waiting) return "满足时间、依赖、额度与目标校验后会自动运行；条件满足时也可立即运行。";
            if (task.State == TaskStates.NeedsAttention) return task.ReviewPending ? "核对本轮结果，在任务中心选择复核通过或复核未通过。" : "查看原因；可重新运行并再次确认，或编辑任务后重新启用。";
            if (task.State == TaskStates.Succeeded) return "已成功完成；可导出脱敏报告或重新运行（会生成新的运行编号）。";
            if (task.State == TaskStates.Failed) return "查看失败原因，必要时修正任务或重新运行；重新运行需要再次确认。";
            if (task.State == TaskStates.Cancelled) return "本轮已取消；可编辑并重新启用，或复制为新的草稿任务。";
            return "";
        }
    }

    public sealed class QueueRow
    {
        // WPF data binding only observes CLR properties, not fields.
        public string TaskId { get; set; }
        public string Name { get; set; }
        public string State { get; set; }
        public string Kind { get; set; }
        public string Reason { get; set; }
        public string Meta { get; set; }
        public QueueRow() { TaskId = ""; Name = ""; State = ""; Reason = ""; Meta = ""; }
        public override string ToString() { return Name + " · " + State; }
    }

    sealed class RunHistoryItem
    {
        public string RunId = "";
        public string Label = "";
        public override string ToString() { return Label; }
    }

    sealed class TaskCenterWindow : Window
    {
        readonly QueueEngine engine;
        readonly bool demo;
        readonly Func<bool> getDark;
        readonly Action requestRefresh;
        readonly string dataFolder;
        readonly Grid root;
        readonly ListBox list, historyList;
        readonly TextBox search, promptBox, logBox, answerBox;
        readonly TextBlock summaryText, summaryCounts, listEmpty, bannerText, footerText, detailName, detailOrder, detailState, detailReason, headerSub, runHistoryHint;
        readonly Border banner, bannerDot;
        readonly FrameworkElement detailEmpty, detailScroll;
        readonly Panel detailInfo, detailActions;
        readonly Button pauseAll, resumeAll, stopCurrent, probeRuntime, openRecords, cleanupRecords, refreshQuota, toggleLog, viewRunRecord, copyPrompt;
        readonly List<Button> filterButtons = new List<Button>();
        readonly List<QueueTaskView> lastViews = new List<QueueTaskView>();
        readonly List<RunInstance> cachedRuns = new List<RunInstance>();
        readonly List<QueueRow> rows = new List<QueueRow>();
        string filter = "all";
        string selectedTaskId = "";
        string viewingRunId = "";
        string shownRunId = "";
        string rowSignature = "";
        string detailSignature = "";
        string historySignature = "";
        bool suppressSelection, logExpanded;
        volatile bool closingWindow;
        int refreshPending;
        bool? appliedDark;
        DateTimeOffset lastRunsLoad = DateTimeOffset.MinValue;
        List<RunInstance> selectedHistoryRuns = new List<RunInstance>();

        T Part<T>(string name) where T : FrameworkElement { return (T)root.FindName(name); }
        TextBlock LabelPart(string name) { return Part<TextBlock>(name); }
        Button Bind(string name, Action command)
        {
            var button = Part<Button>(name);
            button.Click += delegate { command(); };
            return button;
        }
        Brush Res(string key) { return root.Resources[key] as Brush ?? Brushes.Transparent; }

        public TaskCenterWindow(QueueEngine engine, bool demo, Func<bool> getDark, Action requestRefresh, string dataFolder)
        {
            this.engine = engine;
            this.demo = demo;
            this.getDark = getDark;
            this.requestRefresh = requestRefresh;
            this.dataFolder = dataFolder;
            Title = demo ? "自动化任务中心 · 演示" : "自动化任务中心";
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Rect work = SystemParameters.WorkArea;
            MinWidth = Math.Min(900, work.Width);
            MinHeight = Math.Min(560, work.Height);
            Width = Math.Min(1180, work.Width * 0.96);
            Height = Math.Min(800, work.Height * 0.94);
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            FontSize = 13;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            TaskUi.EnableCompatibleRendering(this);
            using (var stream = typeof(TaskCenterWindow).Assembly.GetManifestResourceStream("ChatGPTQuota.TaskCenter.xaml"))
                root = (Grid)XamlReader.Load(stream);
            Content = root;
            ApplyTheme();

            headerSub = LabelPart("HeaderSub");
            summaryText = LabelPart("SummaryText");
            summaryCounts = LabelPart("SummaryCounts");
            listEmpty = LabelPart("ListEmpty");
            banner = Part<Border>("Banner");
            bannerDot = Part<Border>("BannerDot");
            bannerText = LabelPart("BannerText");
            footerText = LabelPart("FooterText");
            detailName = LabelPart("DetailName");
            detailOrder = LabelPart("DetailOrder");
            detailState = LabelPart("DetailState");
            detailReason = LabelPart("DetailReason");
            runHistoryHint = LabelPart("RunHistoryHint");
            detailEmpty = Part<FrameworkElement>("DetailEmpty");
            detailScroll = Part<FrameworkElement>("DetailScroll");
            detailInfo = Part<Panel>("DetailInfo");
            detailActions = Part<Panel>("DetailActions");
            list = Part<ListBox>("TaskList");
            historyList = Part<ListBox>("RunHistoryList");
            search = Part<TextBox>("SearchBox");
            promptBox = Part<TextBox>("DetailPrompt");
            logBox = Part<TextBox>("DetailLog");
            answerBox = Part<TextBox>("DetailAnswer");
            pauseAll = Bind("PauseAll", delegate { SetPaused(true); });
            resumeAll = Bind("ResumeAll", delegate { SetPaused(false); });
            stopCurrent = Bind("StopCurrent", StopCurrentTask);
            probeRuntime = Bind("ProbeRuntime", ProbeRuntime);
            openRecords = Bind("OpenRecords", OpenRecordsFolder);
            cleanupRecords = Bind("CleanupRecords", CleanupRecords);
            refreshQuota = Bind("RefreshQuota", delegate { if (requestRefresh != null) requestRefresh(); });
            toggleLog = Bind("ToggleLog", ToggleLog);
            viewRunRecord = Bind("ViewRunRecord", ViewSelectedRecord);
            copyPrompt = Bind("CopyPrompt", CopyPrompt);
            Bind("NewTask", delegate { EditTask(null, false); });
            Bind("EmptyNewTask", delegate { EditTask(null, false); });
            Bind("RefreshCenter", RequestRefreshView);
            Bind("CloseButton", delegate { Close(); });
            Bind("ClearSearch", delegate { search.Clear(); search.Focus(); });
            filterButtons.Add(Bind("FilterAll", delegate { SetFilter("all"); }));
            filterButtons[filterButtons.Count - 1].Tag = "all";
            filterButtons.Add(Bind("FilterWaiting", delegate { SetFilter("waiting"); }));
            filterButtons[filterButtons.Count - 1].Tag = "waiting";
            filterButtons.Add(Bind("FilterActive", delegate { SetFilter("active"); }));
            filterButtons[filterButtons.Count - 1].Tag = "active";
            filterButtons.Add(Bind("FilterAttention", delegate { SetFilter("attention"); }));
            filterButtons[filterButtons.Count - 1].Tag = "attention";
            filterButtons.Add(Bind("FilterDone", delegate { SetFilter("done"); }));
            filterButtons[filterButtons.Count - 1].Tag = "done";
            filterButtons.Add(Bind("FilterDraft", delegate { SetFilter("draft"); }));
            filterButtons[filterButtons.Count - 1].Tag = "draft";
            UpdateFilterStyles();

            search.TextChanged += delegate { if (!suppressSelection) { string keep = selectedTaskId; RefreshAll(); } };
            list.SelectionChanged += delegate
            {
                if (suppressSelection) return;
                var row = list.SelectedItem as QueueRow;
                string next = row == null ? "" : row.TaskId;
                if (next == selectedTaskId) return;
                selectedTaskId = next;
                viewingRunId = "";
                detailSignature = "";
                RefreshDetail(true, true);
            };
            bannerText.Text = "正在读取本地任务队列…";
            listEmpty.Text = "正在加载任务…";
            pauseAll.IsEnabled = resumeAll.IsEnabled = stopCurrent.IsEnabled = false;
            engine.Changed += OnEngineChanged;
            Loaded += delegate { RequestRefreshView(); };
            ContentRendered += delegate { RequestRefreshView(); };
        }

        internal void SelectTask(string taskId)
        {
            if (String.IsNullOrEmpty(taskId)) return;
            selectedTaskId = taskId;
            viewingRunId = "";
            detailSignature = ""; rowSignature = "";
            RefreshAll();
        }

        internal void ApplyTheme()
        {
            bool dark = getDark == null ? TaskUi.IsDark("system") : getDark();
            if (appliedDark == dark) return;
            appliedDark = dark;
            TaskUi.ApplyPalette(root, dark);
            Background = Res("Page");
        }

        internal void RefreshAll()
        {
            if (closingWindow) return;
            try
            {
                ApplyTheme();
                RefreshList();
                RefreshBanner();
                RefreshDetail(false, false);
                RefreshFooter();
            }
            catch (Exception ex)
            {
                // UI recovery only: keep saved queue and execution records untouched.
                rowSignature = detailSignature = historySignature = "";
                bannerText.Text = "任务界面读取失败（" + ex.GetType().Name + "）。现有任务未修改，请点右上角“刷新界面”重试。";
                bannerDot.Background = Res("Danger");
                if (list.Items.Count == 0) listEmpty.Text = "暂时无法显示任务，原任务记录仍保留。";
            }
        }

        // Coalesce queue updates and let the initial WPF frame render before data refresh.
        // No calls to dispatch, read quota, approve, or mutate tasks are made here.
        internal void RequestRefreshView()
        {
            if (closingWindow || Interlocked.Exchange(ref refreshPending, 1) != 0) return;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate {
                Interlocked.Exchange(ref refreshPending, 0);
                if (!closingWindow) RefreshAll();
            }));
        }

        void RefreshList()
        {
            lastViews.Clear();
            lastViews.AddRange(engine.GetViews());
            var summary = engine.GetSummary();
            string query = (search.Text ?? "").Trim();
            var matched = new List<QueueRow>();
            foreach (QueueTaskView v in lastViews)
            {
                if (v.Task == null) continue;
                if (!MatchesFilter(v)) continue;
                if (query.Length > 0 && !MatchesQuery(v, query)) continue;
                matched.Add(new QueueRow
                {
                    TaskId = v.Task.TaskId,
                    Name = v.Task.Name,
                    State = "#" + v.Index + " " + v.DisplayState,
                    Kind = RowKind(v),
                    Reason = QueueTime.Truncate(String.IsNullOrEmpty(v.WaitingReason) ? DefaultReason(v) : v.WaitingReason, 110),
                    Meta = RowMeta(v)
                });
            }
            string sig = String.Join("|", matched.Select(r => r.TaskId + ":" + r.Name + ":" + r.State + ":" + r.Kind + ":" + r.Reason + ":" + r.Meta)) + "#" + (selectedTaskId ?? "");
            if (sig != rowSignature)
            {
                rowSignature = sig;
                suppressSelection = true;
                try
                {
                    list.ItemsSource = null;
                    list.ItemsSource = matched;
                    QueueRow chosen = matched.FirstOrDefault(r => r.TaskId == selectedTaskId);
                    if (chosen != null) list.SelectedItem = chosen;
                    else list.SelectedItem = null;
                }
                finally { suppressSelection = false; }
            }
            listEmpty.Text = lastViews.Count == 0 ? "还没有任务。\n点右上角“新建任务”，保存草稿后确认启用才会进入队列。"
                : matched.Count == 0 ? "没有符合筛选或搜索条件的任务。" : "";
            headerSub.Text = demo ? "演示模式：队列、执行记录仅在内存中，不会发送真实消息，也不会写入真实队列文件。" :
                "队列顺序即派发顺序；同一时刻只有一个执行位。编辑或修改任务后会转为草稿，需要重新确认启用。";
            LabelPart("OverviewRunning").Text = summary.Running.ToString();
            LabelPart("OverviewWaiting").Text = summary.Waiting.ToString();
            LabelPart("OverviewAttention").Text = summary.Attention.ToString();
            LabelPart("OverviewDrafts").Text = summary.Drafts.ToString();
            summaryText.Text = SummaryLine(summary);
            summaryCounts.Text = "共 " + summary.TotalTasks + " 个任务　·　等待 " + summary.Waiting + "　·　运行中 " + summary.Running +
                "　·　待人工处理 " + summary.Attention + "　·　草稿 " + summary.Drafts;
            if (!String.IsNullOrEmpty(summary.Problem)) summaryText.Text = summary.Problem;
            if (!String.IsNullOrEmpty(summary.RecordsProblem)) runHistoryHint.Text = summary.RecordsProblem;
        }

        static string RowKind(QueueTaskView v)
        {
            if (v == null || v.Task == null) return "draft";
            if (v.DisplayState == QueueModel.StateLabel(RunStates.NeedsAttention) || v.Task.State == TaskStates.NeedsAttention) return "attention";
            if (v.IsActive)
            {
                if (v.ActiveRun != null && (v.ActiveRun.State == RunStates.WaitingRecovery || v.ActiveRun.State == RunStates.WaitingRetry)) return "waiting";
                return "running";
            }
            switch(v.Task.State)
            {
                case TaskStates.Waiting: return "waiting";
                case TaskStates.Succeeded: return "done";
                case TaskStates.Failed: return "failed";
                case TaskStates.Cancelled: return "cancelled";
                default: return "draft";
            }
        }
        bool MatchesFilter(QueueTaskView v)
        {
            switch (filter)
            {
                case "waiting": return v.Task.Enabled && v.Task.State == TaskStates.Waiting && !v.IsActive;
                case "active": return v.IsActive;
                case "attention": return v.DisplayState == QueueModel.StateLabel(RunStates.NeedsAttention);
                case "done": return v.Task.State == TaskStates.Succeeded || v.Task.State == TaskStates.Failed || v.Task.State == TaskStates.Cancelled;
                case "draft": return v.Task.State == TaskStates.Draft;
                default: return true;
            }
        }

        bool MatchesQuery(QueueTaskView v, string query)
        {
            string haystack = (v.Task.Name ?? "") + "\n" + (v.Task.Cwd ?? "") + "\n" + (v.WaitingReason ?? "") + "\n" +
                (v.Task.Prompt ?? "") + "\n" + (v.Task.TaskId ?? "") + "\n" + (v.Task.LastSummary ?? "");
            return haystack.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        string DefaultReason(QueueTaskView v)
        {
            if (v.Task.State == TaskStates.Draft) return "草稿：保存后未确认启用，不会进入队列。";
            if (v.Task.State == TaskStates.Succeeded) return String.IsNullOrEmpty(v.Task.LastSummary) ? "已完成。" : v.Task.LastSummary;
            if (v.Task.State == TaskStates.Failed) return String.IsNullOrEmpty(v.Task.LastSummary) ? "上次运行失败。" : v.Task.LastSummary;
            if (v.Task.State == TaskStates.Cancelled) return "已取消。";
            return "";
        }

        string RowMeta(QueueTaskView v)
        {
            if (v.IsActive && v.ActiveRun != null)
                return "运行 " + v.ActiveRun.RunId + " · " + QueueText(v.ActiveRun.StartedUtcTicks, "MM-dd HH:mm") + " 开始" +
                    (v.HasNext ? " · 下次复查 " + QueueText(v.Next, "HH:mm") : "");
            string meta = (v.Task.ThreadMode == "existing" ? "原对话" : "新对话") + " · " + QueueModel.TriggerLabel(v.Task.TriggerType) + " · " + TaskText.ShortPath(v.Task.Cwd);
            if (v.HasNext) meta += " · 下次复查 " + QueueText(v.Next, "HH:mm");
            else if (!String.IsNullOrEmpty(v.Task.LastRunId)) meta += " · 上次 " + QueueModel.StateLabel(v.Task.LastRunState) + " " + QueueText(v.Task.LastFinishedUtcTicks, "MM-dd HH:mm");
            return meta;
        }
        static string QueueText(DateTimeOffset time, string format) { return time.ToLocalTime().ToString(format, CultureInfo.InvariantCulture); }
        static string QueueText(long ticks, string format) { return ticks > 0 ? QueueTime.LocalLabel(ticks, format) : "—"; }

        string SummaryLine(QueueSummaryInfo s)
        {
            if (!String.IsNullOrEmpty(s.Problem)) return s.Problem;
            if (s.Paused) return "队列已暂停" + (String.IsNullOrEmpty(s.PauseReason) ? "" : "：" + s.PauseReason);
            if (s.Running > 0) return "正在执行：" + s.ActiveTaskName + "（" + QueueModel.StateLabel(s.ActiveState) + "）" +
                (String.IsNullOrEmpty(s.ActiveWaitingReason) ? "" : " · " + s.ActiveWaitingReason);
            if (s.HasNext) return "队列空闲，下一次复查 " + QueueText(s.Next, "MM-dd HH:mm") + "。";
            return "队列空闲。";
        }

        void RefreshBanner()
        {
            var s = engine.GetSummary();
            if (!String.IsNullOrEmpty(s.Problem))
            {
                bannerText.Text = s.Problem;
                bannerDot.Background = Res("Danger");
            }
            else if (s.Paused)
            {
                bannerText.Text = "队列已暂停 · " + (String.IsNullOrEmpty(s.PauseReason) ? "恢复队列前不会派发新任务。" : s.PauseReason) +
                    (s.UserPaused && s.SystemPause ? "（包含用户暂停）" : "");
                bannerDot.Background = Res("Danger");
            }
            else if (s.Running > 0)
            {
                bannerText.Text = "运行中：" + s.ActiveTaskName + "（" + QueueModel.StateLabel(s.ActiveState) + "）" +
                    (String.IsNullOrEmpty(s.ActiveWaitingReason) ? "" : " · " + s.ActiveWaitingReason);
                bannerDot.Background = Res("Accent");
            }
            else
            {
                bannerText.Text = "队列空闲 · 没有正在执行的任务" + (s.Waiting > 0 ? "；" + s.Waiting + " 个任务在等待条件。" : "。");
                bannerDot.Background = Res("Muted");
            }
            pauseAll.IsEnabled = !s.Paused;
            resumeAll.IsEnabled = (s.UserPaused || s.SystemPause) && String.IsNullOrEmpty(s.Problem);
            stopCurrent.IsEnabled = s.CanStop;
            stopCurrent.Content = s.CanStop && s.ActiveState == RunStates.Running ? "停止当前任务…" : "停止当前任务";
            pauseAll.Content = s.Paused ? "暂停全部（已暂停）" : "暂停全部";
        }

        void RefreshFooter()
        {
            string runtime;
            RuntimeProbeInfo info = engine.CachedRuntimeInfo;
            if (demo) runtime = "演示运行时（内存模拟，不发送真实消息）";
            else if (info != null) runtime = info.Display;
            else runtime = "运行时尚未探测（首次执行时会自动检测本机 Codex）";
            string where = demo ? "演示队列仅保存在内存" : "队列文件 " + engine.Store.QueuePath;
            footerText.Text = where + (String.IsNullOrEmpty(engine.Store.RunsProblem) ? "" : " · " + engine.Store.RunsProblem) +
                "\n运行时：" + runtime + " · 执行记录保留 30 天";
        }

        void SetFilter(string next)
        {
            bool changed = next != filter;
            filter = next;
            UpdateFilterStyles();
            if (changed) { detailSignature = ""; RefreshAll(); }
            // If the selected task is no longer in the filtered list, follow the first visible row.
            var row = list.SelectedItem as QueueRow;
            if (row != null && row.TaskId != selectedTaskId)
            {
                selectedTaskId = row.TaskId; viewingRunId = ""; detailSignature = ""; RefreshDetail(true, true);
            }
        }

        void UpdateFilterStyles()
        {
            foreach (Button b in filterButtons)
            {
                bool on = String.Equals(b.Tag as string, filter, StringComparison.Ordinal);
                b.Background = on ? Res("Tint") : Brushes.Transparent;
                b.Foreground = on ? Res("Accent") : Res("Muted");
                b.BorderBrush = on ? Res("Accent") : Brushes.Transparent;
            }
        }

        void SetPaused(bool paused)
        {
            string error;
            if (!engine.SetPaused(paused, out error)) Report(error);
            else if (!paused && engine.GetSummary().SystemPause) { }
            RefreshAll();
        }

        void StopCurrentTask()
        {
            var s = engine.GetSummary();
            if (!s.CanStop) return;
            string message = s.ActiveState == RunStates.Running
                ? "请求停止当前任务？\n\n会先停止接收新输出并向服务端请求中断轮次；只有收到终态确认后才记为“已取消”。若服务端未确认，将转为待对账处理。"
                : "当前任务正在等待重试或额度恢复，确认后立即取消本轮？";
            if (MessageBox.Show(this, message, Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            string error;
            if (!engine.RequestStopCurrent(out error)) Report(error);
            RefreshAll();
        }

        void ProbeRuntime()
        {
            probeRuntime.IsEnabled = false;
            if (!demo) footerText.Text = "正在探测本机 Codex 运行时…";
            engine.ProbeRuntimeAsync(delegate(RuntimeProbeInfo info)
            {
                Dispatcher.BeginInvoke(new Action(delegate {
                    if (closingWindow) return;
                    probeRuntime.IsEnabled = true;
                    RefreshFooter();
                    RefreshDetail(true, true);
                    if (!demo)
                        MessageBox.Show(this, info.Display, "运行时探测", MessageBoxButton.OK, info.Available ? MessageBoxImage.Information : MessageBoxImage.Warning);
                }));
            });
        }

        void OpenRecordsFolder()
        {
            if (demo)
            {
                MessageBox.Show(this, "演示模式下的执行记录只保存在内存中，退出程序后清除。", Title);
                return;
            }
            try
            {
                Directory.CreateDirectory(engine.Store.RunsFolder);
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + engine.Store.RunsFolder + "\"") { UseShellExecute = true });
            }
            catch (IOException ex) { Report("无法打开执行记录文件夹：" + ex.Message); }
            catch (System.ComponentModel.Win32Exception ex) { Report("无法打开执行记录文件夹：" + ex.Message); }
        }

        void ToggleLog()
        {
            logExpanded = !logExpanded;
            toggleLog.Content = logExpanded ? "收起完整日志" : "展开完整日志";
            logBox.MaxHeight = logExpanded ? 440 : 150;
        }

        void CopyPrompt()
        {
            var view = engine.GetView(selectedTaskId);
            if (view == null) return;
            try
            {
                Clipboard.SetDataObject(view.Task.Prompt ?? "", true);
                footerText.Text = "已复制提示词快照到剪贴板。";
            }
            catch (System.Runtime.InteropServices.ExternalException) { Report("剪贴板暂时不可用，请稍后再试。"); }
        }

        void ViewSelectedRecord()
        {
            var item = historyList.SelectedItem as RunHistoryItem;
            if (item == null && selectedHistoryRuns.Count > 0) item = historyList.Items[0] as RunHistoryItem;
            if (item == null) { Report("当前没有可查看的历史运行记录。"); return; }
            viewingRunId = item.RunId;
            detailSignature = "";
            RefreshDetail(true, true);
        }

        void OnEngineChanged() { RequestRefreshView(); }

        void Report(string message)
        {
            if (String.IsNullOrEmpty(message)) return;
            MessageBox.Show(this, message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        void RefreshRuns(bool force)
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (force || cachedRuns.Count == 0 || now - lastRunsLoad > TimeSpan.FromSeconds(5))
            {
                try { cachedRuns.Clear(); cachedRuns.AddRange(engine.Store.LoadRuns()); }
                catch (Exception) { }
                lastRunsLoad = now;
            }
        }

        RunInstance LastArchivedRun(string taskId)
        {
            RunInstance best = null;
            foreach (RunInstance run in cachedRuns)
            {
                if (run == null || run.TaskId != taskId) continue;
                if (best == null || run.StartedUtcTicks > best.StartedUtcTicks) best = run;
            }
            return best;
        }

        void RefreshHistory(QueueTaskView view)
        {
            if (view == null) { historyList.ItemsSource = null; historySignature = ""; return; }
            var items = new List<RunHistoryItem>();
            selectedHistoryRuns = cachedRuns.Where(r => r != null && r.TaskId == view.Task.TaskId)
                .OrderByDescending(r => r.EndedUtcTicks > 0 ? r.EndedUtcTicks : r.StartedUtcTicks).Take(50).ToList();
            foreach (RunInstance r in selectedHistoryRuns)
            {
                items.Add(new RunHistoryItem
                {
                    RunId = r.RunId,
                    Label = TaskText.RunTime(r.StartedUtcTicks) + " · " + QueueModel.StateLabel(r.State) +
                        (r.Continuations > 0 ? " · 续做 " + r.Continuations + " 次" : "") +
                        (r.Attempt > 0 ? " · 重试 " + r.Attempt + " 次" : "") +
                        " · " + QueueTime.Truncate(String.IsNullOrEmpty(r.Summary) ? "无摘要" : QueueModel.MaskText(r.Summary, 120), 92)
                });
            }
            string sig = view.Task.TaskId + ":" + String.Join("|", items.Select(i => i.RunId + ":" + i.Label)) + ":" + selectedHistoryRuns.Count;
            if (sig == historySignature) return;
            historySignature = sig;
            historyList.ItemsSource = items;
            if (items.Count > 0) historyList.SelectedIndex = -1;
            runHistoryHint.Text = items.Count == 0
                ? (engine.Store.IsDemo ? "演示模式：尚未有归档运行记录；本轮结束后会归档在内存中。" : "该任务尚无归档的运行记录；完成后会自动归档（保留 30 天）。")
                : "共 " + items.Count + " 条记录（最多显示最近 50 条，保留 30 天）。选中一条后点“查看所选记录”。";
        }

        void RefreshDetail(bool force, bool selectionChanged)
        {
            ApplyTheme();
            QueueTaskView view = String.IsNullOrEmpty(selectedTaskId) ? null : engine.GetView(selectedTaskId);
            if (view == null)
            {
                detailEmpty.Visibility = Visibility.Visible;
                detailScroll.Visibility = Visibility.Collapsed;
                detailSignature = "";
                return;
            }
            detailEmpty.Visibility = Visibility.Collapsed;
            detailScroll.Visibility = Visibility.Visible;
            RefreshRuns(selectionChanged || force);
            QueueSummaryInfo summary = engine.GetSummary();
            RunInstance active = view.IsActive ? view.ActiveRun : null;
            RunInstance overrideRun = String.IsNullOrEmpty(viewingRunId) ? null : cachedRuns.FirstOrDefault(r => r != null && r.RunId == viewingRunId);
            if (!String.IsNullOrEmpty(viewingRunId) && overrideRun == null) { viewingRunId = ""; }
            RunInstance archived = active == null ? LastArchivedRun(view.Task.TaskId) : null;
            RunInstance shown = overrideRun ?? active ?? archived;
            shownRunId = shown == null ? "" : shown.RunId;
            string sig = BuildDetailSignature(view, shown, overrideRun != null, summary, active != null);
            if (!force && sig == detailSignature) return;
            detailSignature = sig;
            RefreshHistory(view);

            detailOrder.Text = "队列序号 #" + view.Index;
            detailName.Text = view.Task.Name;
            detailState.Text = overrideRun != null ? "历史记录" : view.DisplayState;
            string reason = view.WaitingReason;
            if (overrideRun != null) reason = "正在查看历史运行 " + overrideRun.RunId + "（" + QueueModel.StateLabel(overrideRun.State) + "）；下面是该次运行的记录，点击“返回当前状态”可回到当前任务。";
            else if (String.IsNullOrEmpty(reason)) reason = DefaultReason(view);
            detailReason.Text = reason;
            detailReason.Foreground = view.DisplayState == QueueModel.StateLabel(RunStates.NeedsAttention) ? Res("Danger") : Res("Muted");

            BuildActions(view);
            BuildInfo(view, shown, overrideRun != null);
            promptBox.Text = view.Task.Prompt ?? "";
            string log = shown == null ? "" : String.Join("\r\n", (shown.EventLog ?? new List<string>()).ToArray());
            if (shown == null) log = view.Task.State == TaskStates.Draft ? "草稿尚未运行。确认启用并满足条件后，这里会显示执行日志。" : "尚无执行日志。";
            else if (log.Length == 0) log = String.IsNullOrEmpty(shown.LastEvent) ? "本次运行尚未产生日志。" : shown.LastEvent;
            if (logBox.Text != log) { logBox.Text = log; logBox.ScrollToEnd(); }
            string answer;
            if (shown == null) answer = "尚无最终答复。";
            else
            {
                answer = shown.FinalMessage ?? "";
                if (String.IsNullOrWhiteSpace(answer))
                {
                    if (shown.State == RunStates.Succeeded && !String.IsNullOrEmpty(shown.Summary)) answer = "（未记录最终答复文本）\r\n摘要：" + shown.Summary;
                    else if (!String.IsNullOrEmpty(shown.Summary)) answer = "（尚无最终答复）\r\n摘要：" + shown.Summary;
                    else answer = "（尚无最终答复）";
                }
            }
            if (answerBox.Text != answer) answerBox.Text = answer;
        }

        string BuildDetailSignature(QueueTaskView view, RunInstance shown, bool isOverride, QueueSummaryInfo summary, bool active)
        {
            string histCount = selectedHistoryRuns.Count.ToString(CultureInfo.InvariantCulture) + ":" + cachedRuns.Count;
            return String.Join("|", new[] {
                view.Task.TaskId, view.Task.UpdatedUtcTicks.ToString(CultureInfo.InvariantCulture), view.Task.State, view.Task.Enabled.ToString(),
                view.Task.Name, view.Task.Cwd, view.Task.Prompt ?? "", view.Task.Criteria ?? "", view.Task.ReadOnly.ToString(), view.Task.WriteDirs ?? "",
                view.Task.DependsOn ?? "", view.Task.TriggerType, view.Task.DueUtcTicks.ToString(CultureInfo.InvariantCulture),
                view.Task.RecoveryResetUtcTicks.ToString(CultureInfo.InvariantCulture), view.Task.RecoveryRemaining.ToString(CultureInfo.InvariantCulture),
                view.Task.LastRunId ?? "", view.Task.LastRunState ?? "", view.Task.LastSummary ?? "", view.Task.ReviewPending.ToString(),
                view.DisplayState, view.WaitingReason ?? "", view.IsActive.ToString(), view.Index.ToString(CultureInfo.InvariantCulture),
                view.Task.ThreadMode, view.Task.ThreadId ?? "", view.Task.BaselineTurnId ?? "",
                summary.Paused.ToString(), summary.PauseReason ?? "", summary.Problem ?? "", summary.QueueMessage ?? "",
                summary.UserPaused.ToString(), summary.SystemPause.ToString(), summary.CanStop.ToString(), summary.Problem ?? "",
                isOverride ? viewingRunId : "", shown == null ? "none" : shown.RunId + ":" + shown.State + ":" + shown.UpdatedUtcTicks.ToString(CultureInfo.InvariantCulture) + ":" +
                    shown.WaitingReason + ":" + shown.Summary + ":" + shown.LastEvent + ":" + shown.EventLog.Count.ToString(CultureInfo.InvariantCulture) + ":" +
                    (shown.FinalMessage ?? "").Length.ToString(CultureInfo.InvariantCulture) + ":" + shown.Continuations + ":" + shown.Attempt,
                active ? summary.ActiveWaitingReason + ":" + summary.ActiveState + ":" + summary.ActiveAttentionKind : "inactive",
                histCount
            });
        }

        void AddInfoRow(string label, string value)
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
            row.Children.Add(new TextBlock { Text = label, FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Res("Muted"), Margin = new Thickness(0, 0, 0, 1) });
            row.Children.Add(new TextBlock { Text = value ?? "", FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = Res("Ink"), LineHeight = 19 });
            detailInfo.Children.Add(row);
        }

        void BuildInfo(QueueTaskView view, RunInstance shown, bool isHistory)
        {
            detailInfo.Children.Clear();
            TaskItem task = view.Task;
            AddInfoRow("任务编号", task.TaskId + (String.IsNullOrEmpty(task.ScopeKey) ? "" : "　·　目标范围 " + task.ScopeKey));
            string target = String.IsNullOrEmpty(task.AccountLabel) && String.IsNullOrEmpty(task.WorkspaceLabel)
                ? "确认启用时按当前账号/工作区固定" : task.AccountLabel + " · " + task.WorkspaceLabel + " · " + task.PlanLabel;
            AddInfoRow("目标账号", target);
            AddInfoRow("触发方式", TaskText.TriggerText(task) + "　·　依赖：" + (String.IsNullOrEmpty(task.DependsOn) ? "无" : task.DependsOn));
            AddInfoRow("项目目录", task.Cwd);
            string permission = task.ReadOnly ? "只读（不修改文件）" : "限定目录可写：" + (String.IsNullOrWhiteSpace(task.WriteDirs) ? "（未填写可写目录）" : task.WriteDirs.Replace("\r", " ").Replace("\n", "；"));
            AddInfoRow("权限", permission);
            string thread;
            if (task.ThreadMode == "existing")
                thread = "原对话续做 · " + (String.IsNullOrEmpty(task.ThreadTitle) ? "未命名对话" : task.ThreadTitle) + " · " + TaskText.ShortId(task.ThreadId) +
                    " · 起始轮次 " + (String.IsNullOrEmpty(task.BaselineTurnId) ? "无（空对话）" : TaskText.ShortId(task.BaselineTurnId));
            else
                thread = "新建对话（发送前创建）" + (String.IsNullOrEmpty(task.ThreadId) ? "" : " · 已记录对话 " + TaskText.ShortId(task.ThreadId));
            AddInfoRow("线程", thread);
            string acceptance = QueueModel.AcceptanceLabel(task.Acceptance) + "　·　续做：" + (task.AutoContinue ? "开启（最多 " + task.MaxContinuations + " 次）" : "关闭") +
                "　·　失败重试：" + task.MaxRetries + " 次　·　预留额度线：" + task.ReservePercent + "%" +
                (task.TriggerType == TriggerTypes.Recovery && task.RecoveryNextCycle ? "　·　启用后续跑下一次恢复" : "");
            AddInfoRow("验收与策略", acceptance);
            string criteria = String.IsNullOrWhiteSpace(task.Criteria) ? "（未填写验收说明）" : task.Criteria;
            if (task.Acceptance == "artifacts")
                criteria += "\n产物检查：" + ((task.Artifacts == null || task.Artifacts.Count == 0) ? "（未列出）" : String.Join("、", task.Artifacts.ToArray()));
            AddInfoRow("验收说明", criteria);
            if (shown == null)
            {
                AddInfoRow("运行记录", "尚未运行" + (task.ReviewPending ? "　·　上一次结果等待人工复核" : ""));
                AddInfoRow("下一步", TaskText.NextStepText(task, null));
                return;
            }
            string runText = (isHistory ? "历史运行 " : "当前运行 ") + (shown.RunId ?? "") + " · " + QueueModel.StateLabel(shown.State) +
                " · 尝试 " + shown.Attempt + (shown.Continuations > 0 ? " · 续做 " + shown.Continuations + " 次" : "") +
                "\n开始 " + TaskText.RunTime(shown.StartedUtcTicks) + " · 更新 " + TaskText.RunTime(shown.UpdatedUtcTicks) +
                (shown.EndedUtcTicks > 0 ? " · 结束 " + TaskText.RunTime(shown.EndedUtcTicks) : "") +
                (String.IsNullOrEmpty(shown.ThreadId) ? "" : "\nCodex 对话 " + shown.ThreadId + (String.IsNullOrEmpty(shown.TurnId) ? "" : " · 轮次 " + shown.TurnId)) +
                "\n额度快照：" + QueueModel.QuotaText(shown.QuotaBefore) + " → " + QueueModel.QuotaText(shown.QuotaAfter);
            if (!String.IsNullOrEmpty(shown.WaitingReason)) runText += "\n等待原因：" + shown.WaitingReason;
            if (!String.IsNullOrEmpty(shown.ErrorCode)) runText += "\n记录代码：" + shown.ErrorCode;
            if (!String.IsNullOrEmpty(shown.Summary)) runText += "\n摘要：" + shown.Summary;
            if (shown.ArtifactsFound != null && shown.ArtifactsFound.Count > 0) runText += "\n找到的产物：" + String.Join("、", shown.ArtifactsFound.ToArray());
            AddInfoRow("运行记录", runText);
            AddInfoRow("下一步", TaskText.NextStepText(isHistory ? null : task, isHistory ? null : shown));
        }

        void AddButton(string label, string tip, bool enabled, Action action)
        {
            var b = new Button
            {
                Content = label, ToolTip = tip, IsEnabled = enabled, Margin = new Thickness(0, 0, 7, 7),
                Padding = new Thickness(10, 5, 10, 5), FontSize = 12, Cursor = Cursors.Hand
            };
            b.Click += delegate { action(); };
            detailActions.Children.Add(b);
        }

        void AddPrimaryButton(string label, string tip, bool enabled, Action action)
        {
            var b = new Button
            {
                Content = label, ToolTip = tip, IsEnabled = enabled, Margin = new Thickness(0, 0, 16, 7),
                Padding = new Thickness(12, 6, 12, 6), FontSize = 15, FontWeight = FontWeights.SemiBold,
                Foreground = Res("OnAccent"), Background = Res("Accent"), BorderThickness = new Thickness(1),
                BorderBrush = Res("Accent"), Cursor = Cursors.Hand, Style = null
            };
            var template = new ControlTemplate(typeof(Button));
            var border = new FrameworkElementFactory(typeof(Border));
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Button.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Button.BorderBrushProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Button.PaddingProperty));
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
            presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(presenter);
            template.VisualTree = border;
            b.Template = template;
            b.Click += delegate { action(); };
            detailActions.Children.Add(b);
        }

        RunInstance FindShownRun()
        {
            QueueTaskView v = String.IsNullOrEmpty(selectedTaskId) ? null : engine.GetView(selectedTaskId);
            if (v == null) return null;
            if (!String.IsNullOrEmpty(shownRunId))
            {
                if (v.ActiveRun != null && v.ActiveRun.RunId == shownRunId) return v.ActiveRun;
                RefreshRuns(false);
                RunInstance found = cachedRuns.FirstOrDefault(r => r != null && r.RunId == shownRunId);
                if (found != null) return found;
            }
            if (v.ActiveRun != null) return v.ActiveRun;
            RefreshRuns(false);
            return LastArchivedRun(v.Task.TaskId);
        }

        void CopyShownResult()
        {
            RunInstance run = FindShownRun();
            if (run == null) { Report("当前没有可复制的结果。"); return; }
            string text = !String.IsNullOrWhiteSpace(run.FinalMessage) ? run.FinalMessage : (run.Summary ?? "");
            if (String.IsNullOrWhiteSpace(text)) { Report("该次运行没有记录结果摘要。"); return; }
            try
            {
                Clipboard.SetDataObject(text, true);
                footerText.Text = "已复制结果文本（" + text.Length + " 字符）。";
            }
            catch (System.Runtime.InteropServices.ExternalException) { Report("剪贴板暂时不可用，请稍后再试。"); }
        }

        void CopyShownThread()
        {
            RunInstance run = FindShownRun();
            if (run == null || String.IsNullOrEmpty(run.ThreadId)) { Report("该次运行没有记录 Codex 对话标识。"); return; }
            try
            {
                Clipboard.SetDataObject(run.ThreadId, true);
                footerText.Text = "已复制完整对话标识：" + run.ThreadId;
            }
            catch (System.Runtime.InteropServices.ExternalException) { Report("剪贴板暂时不可用，请稍后再试。"); }
        }

        const string OfficialScheduledTasksHelp = "https://help.openai.com/en/articles/10291617-scheduled-tasks-in-chatgpt";

        void CloudTaskGuide()
        {
            QueueTaskView v = String.IsNullOrEmpty(selectedTaskId) ? null : engine.GetView(selectedTaskId);
            if (v == null) { Report("请先选择任务。"); return; }
            string prompt = v.Task.Prompt ?? "";
            if (String.IsNullOrWhiteSpace(prompt)) { Report("当前任务没有可复制的提示词快照。"); return; }
            try { Clipboard.SetDataObject(prompt, true); }
            catch (System.Runtime.InteropServices.ExternalException) { Report("剪贴板暂时不可用，请稍后再试。"); return; }
            footerText.Text = "已复制当前任务的提示词快照（" + prompt.Length + " 字符）。";
            MessageBox.Show(this,
                "已复制当前任务保存的提示词快照。\n\n" +
                "普通 ChatGPT 对话（包括云端和项目内对话）不在本工具的自动派发范围内：本工具无法绑定、跳转、核对这类对话，也不会替它们检查额度或收取结果。\n\n" +
                "如需在 ChatGPT 中定时执行，请点击“确定”后用浏览器打开 OpenAI 官方帮助页，在 ChatGPT 的「Scheduled / 计划任务」中新建任务、粘贴提示词并设置时间。执行频率、提前/延后启动窗口及可用性以官方说明和你账号的实际界面为准。\n\n" +
                "官方英文帮助：Scheduled tasks in ChatGPT\n" + OfficialScheduledTasksHelp,
                "普通 ChatGPT 对话 · 官方计划任务指引", MessageBoxButton.OK, MessageBoxImage.Information);
            try
            {
                Process.Start(new ProcessStartInfo(OfficialScheduledTasksHelp) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                footerText.Text = "提示词已复制；无法打开浏览器（" + ex.GetType().Name + "）。请手动访问帮助页：" + OfficialScheduledTasksHelp;
            }
        }

        void CleanupRecords()
        {
            const string title = "清理执行记录";
            if (demo)
            {
                MessageBox.Show(this, "演示模式下的执行记录只保存在内存中，退出程序后自动清除。\n\n继续可在本次演示中测试“清理 30 天前”或“清空全部”。",
                    title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
            MessageBoxResult choice = MessageBox.Show(this,
                "请选择清理方式：\n\n“是”：立即清理超过 30 天的记录\n“否”：清空全部执行记录\n“取消”：返回",
                title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (choice == MessageBoxResult.Cancel) return;
            if (choice == MessageBoxResult.Yes)
            {
                int removed = engine.Store.CleanupRuns(DateTimeOffset.UtcNow);
                RefreshRuns(true);
                RefreshAll();
                string problem = engine.Store.RunsProblem;
                footerText.Text = "已清理超过 30 天的运行记录 " + removed + " 条。" + (String.IsNullOrEmpty(problem) ? "" : " " + problem);
                if (!String.IsNullOrEmpty(problem)) MessageBox.Show(this, problem, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (MessageBox.Show(this, "确定清空全部执行记录？此操作不可恢复；队列中的任务与设置不受影响。",
                title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            engine.Store.ClearRuns();
            RefreshRuns(true);
            RefreshAll();
            string clearProblem = engine.Store.RunsProblem;
            footerText.Text = "已清空执行记录。" + (String.IsNullOrEmpty(clearProblem) ? "" : " " + clearProblem);
            if (!String.IsNullOrEmpty(clearProblem)) MessageBox.Show(this, clearProblem, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        void ExportReport()
        {
            QueueTaskView v = String.IsNullOrEmpty(selectedTaskId) ? null : engine.GetView(selectedTaskId);
            if (v == null) return;
            var range = new ReportRangeWindow(DateTime.Today.AddDays(-29), DateTime.Today, getDark != null && getDark()) { Owner = this };
            if (range.ShowDialog() != true) return;
            DateTime fromDate = range.FromDate, toDate = range.ToDate;
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "导出脱敏运行报告",
                Filter = "离线报告（HTML）|*.html",
                FileName = "任务运行报告_" + v.Task.TaskId + "_" + fromDate.ToString("yyyyMMdd") + "-" + toDate.ToString("yyyyMMdd") + ".html",
                AddExtension = true, DefaultExt = ".html", OverwritePrompt = true
            };
            if (dialog.ShowDialog(this) != true) return;
            RefreshRuns(true);
            RunReport.Result result = RunReport.Write(v.Task, cachedRuns, fromDate, toDate, dialog.FileName);
            if (!String.IsNullOrEmpty(result.Error)) { Report(result.Error); return; }
            MessageBox.Show(this, "已导出 " + fromDate.ToString("yyyy-MM-dd") + " 至 " + toDate.ToString("yyyy-MM-dd") + " 的状态与统计（共 " + result.Runs + " 条运行记录），默认不含提示词、原始输出与凭据。\n\nHTML：" + result.HtmlPath + "\nCSV：" + result.CsvPath +
                "\n\nCSV 单元格已按纯文本转义，防止公式执行。", "导出脱敏报告", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        void BuildActions(QueueTaskView view)
        {
            detailActions.Children.Clear();
            TaskItem task = view.Task;
            QueueSummaryInfo summary = engine.GetSummary();
            AddButton("导出脱敏报告…", "选择本地日期范围，导出当前任务的状态与统计（HTML 与 CSV），默认不含提示词、输出与凭据。", true, ExportReport);
            AddButton("复制提示词并打开官方计划任务指引…", "普通 ChatGPT 云端/项目对话不归本工具派发；复制当前保存的提示词快照，并打开 OpenAI 官方计划任务帮助。", true, CloudTaskGuide);
            if (!String.IsNullOrEmpty(shownRunId))
            {
                AddButton("复制结果", "复制当前所选运行的结果摘要或最终答复文本。", true, CopyShownResult);
                AddButton("复制对话标识", "复制当前所选运行的完整 Codex 对话标识，便于人工核对。", true, CopyShownThread);
            }
            if (view.IsActive && view.ActiveRun != null)
            {
                RunInstance run = view.ActiveRun;
                string kind = run.AttentionKind ?? "";
                if (run.State == RunStates.NeedsAttention)
                {
                    if (kind == "unknownSubmit")
                    {
                        AddPrimaryButton("确认未发送并重新排队", "仅在确认服务端没有收到这次提交时使用；会把本轮取消并让任务重新等待条件。", true, delegate { ResolveActive("retry_unsent"); });
                        AddButton("取消本轮", "如果服务端可能已收到请求，请取消本轮并到 Codex 对话中人工核对。", true, delegate { ResolveActive("cancel"); });
                    }
                    else if (kind == "quotaManual" || kind == "quotaMax")
                    {
                        AddPrimaryButton("继续续做（等待额度恢复）", "开启自动续做并在额度恢复后于同一对话继续；仍遵守续做上限。", true, delegate { ResolveActive("continue"); });
                        AddButton("取消本轮", "取消本轮，不再续做。", true, delegate { ResolveActive("cancel"); });
                    }
                    else if (kind == "approval")
                    {
                        AddPrimaryButton("取消本轮", "审批请求不会自动同意，本轮已请求中断；请先到 Codex 核对或人工执行，再取消本轮。", true, delegate { ResolveActive("cancel"); });
                    }
                    else if (kind == "unknown")
                    {
                        AddPrimaryButton("取消本轮（可能已发送）", "回执不明且不会自动重发；取消后请人工核对对话，再用“重新运行”重试。", true, delegate { ResolveActive("cancel"); });
                    }
                    else
                    {
                        AddPrimaryButton("取消本轮", "取消本轮运行并解除暂停后继续。", true, delegate { ResolveActive("cancel"); });
                    }
                }
                else
                {
                    AddButton("停止当前任务…", summary.CanStop ? "停止当前任务并等待终态确认。" : "提交请求正在发送或等待轮次标识，稍后才能停止。", summary.CanStop, StopCurrentTask);
                }
                return;
            }
            if (viewingRunId.Length > 0)
                AddButton("返回当前状态", "清除历史记录查看。", true, delegate { viewingRunId = ""; detailSignature = ""; RefreshDetail(true, true); });
            if (task.State == TaskStates.Draft)
            {
                AddPrimaryButton("确认启用…", "校验并展示固定摘要后，把任务加入等待队列。", true, delegate { ConfirmEnable(task.TaskId); });
                AddButton("编辑任务", "修改草稿。", true, delegate { EditTask(task.TaskId, false); });
                AddButton("模拟判定", "查看下一次判定会显示什么原因。", true, SimulateTask);
                AddButton("复制任务", "复制为新的未启用草稿。", true, delegate { DuplicateTask(task.TaskId); });
                AddButton("删除草稿", "只有未启用的草稿可以删除。", true, delegate { DeleteDraft(task.TaskId); });
                AddMoveButtons(view);
                return;
            }
            if (task.State == TaskStates.Cancelled)
            {
                AddPrimaryButton("编辑并重新启用…", "编辑为草稿并重新确认启用。", true, delegate { EditTask(task.TaskId, true); });
                AddButton("复制任务", "复制为新的未启用草稿。", true, delegate { DuplicateTask(task.TaskId); });
                AddMoveButtons(view);
                return;
            }
            if (task.State == TaskStates.NeedsAttention)
            {
                if (task.ReviewPending)
                {
                    AddPrimaryButton("复核通过", "确认验收结果通过，记为成功。", true, delegate { ReviewTask(task.TaskId, true); });
                    AddButton("复核未通过", "标记失败，不记为成功。", true, delegate { ReviewTask(task.TaskId, false); });
                }
                else if (task.Enabled)
                {
                    AddPrimaryButton("重新运行…", "重新校验并展示判定摘要后，把任务重新排队（保留当前配置）。", true, delegate { ConfirmRerun(task.TaskId); });
                }
                AddButton("编辑任务", "修改后转为未启用草稿，需要重新确认启用。", true, delegate { EditTask(task.TaskId, true); });
                AddButton("取消任务", "取消这个任务（不会影响已归档的本轮记录）。", true, delegate { CancelTask(task.TaskId); });
                AddButton("复制任务", "复制为新的未启用草稿。", true, delegate { DuplicateTask(task.TaskId); });
                AddMoveButtons(view);
                return;
            }
            if (task.State == TaskStates.Waiting)
            {
                AddButton("立即运行…", view.CanStartNow ? "满足条件时可不等待原定时间，立即校验并派发一次（不改写原计划时间）。" : "当前条件不满足，暂时不能立即运行；请看本页等待原因。", view.CanStartNow, delegate { StartNowTask(task.TaskId); });
                AddButton("编辑任务", "修改后转为未启用草稿并重新确认启用。", true, delegate { EditTask(task.TaskId, true); });
                AddButton("取消任务", "取消后不再等待触发。", true, delegate { CancelTask(task.TaskId); });
                AddButton("复制任务", "复制为新的未启用草稿。", true, delegate { DuplicateTask(task.TaskId); });
                AddMoveButtons(view);
                return;
            }
            // Succeeded / Failed / Cancelled terminal one-shot
            if (task.Enabled)
                AddPrimaryButton("重新运行…", "重新校验并展示判定摘要后，把任务重新排队。", true, delegate { ConfirmRerun(task.TaskId); });
            AddButton("编辑任务", "修改后转为未启用草稿，需要重新确认启用。", true, delegate { EditTask(task.TaskId, true); });
            AddButton("复制任务", "复制为新的未启用草稿。", true, delegate { DuplicateTask(task.TaskId); });
            AddButton("取消任务", "把任务标记为已取消。", true, delegate { CancelTask(task.TaskId); });
            AddMoveButtons(view);
        }

        void AddMoveButtons(QueueTaskView view)
        {
            int total = engine.GetViews().Count;
            AddButton("上移", "在待执行顺序中上移一位。", view.Index > 1, delegate { MoveTask(view.Task.TaskId, -1); });
            AddButton("下移", "在待执行顺序中下移一位。", view.Index < total, delegate { MoveTask(view.Task.TaskId, 1); });
        }

        void ResolveActive(string action)
        {
            string prompt = action == "retry_unsent"
                ? "确认上次提交没有发送到 Codex 吗？\n\n只有在你能确认连接失败发生在请求送达之前时，才选择“是”。确认后会把本轮标记为已取消，并让任务重新等待条件；之后仍可能再次派发。\n\n如果无法确认，请选择“否”并取消本轮。"
                : action == "continue"
                ? "确认继续续做？\n\n任务会在所选额度周期恢复、且各周期剩余均高于预留线后，在同一对话中发送续做提示。"
                : "确认取消本轮运行？\n\n已归档的日志与最终答复会保留；如果回执不明，请人工到 Codex 对话中核对是否已发送。";
            if (MessageBox.Show(this, prompt, Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            string error;
            if (!engine.ResolveActive(action, out error)) Report(error);
            detailSignature = "";
            RefreshAll();
        }

        void ConfirmEnable(string taskId)
        {
            TaskItem task = engine.GetTaskForEdit(taskId);
            if (task == null) { Report("找不到任务。"); return; }
            string validation;
            if (!engine.ValidateTask(task, true, out validation)) { Report("配置尚未通过校验：" + validation); return; }
            string preview; engine.PreviewTask(task, out preview);
            QuotaTargetView target = engine.GetTargetView();
            string summary = "确认启用任务「" + task.Name + "」？\n\n" +
                "目标：" + (target.HasSample ? target.AccountLabel + " · " + target.WorkspaceLabel + " · " + target.PlanLabel : "尚未取得额度样本") + "\n" +
                "触发：" + TaskText.TriggerText(task) + "\n" +
                "目录：" + task.Cwd + "\n" +
                "线程：" + (task.ThreadMode == "existing" ? "原对话续做 · " + TaskText.ShortId(task.ThreadId) : "新建对话（发送前创建）") + "\n" +
                "权限：" + (task.ReadOnly ? "只读" : "限定目录可写") + "\n" +
                "验收：" + QueueModel.AcceptanceLabel(task.Acceptance) + "\n" +
                "预留额度线：" + task.ReservePercent + "%\n" +
                "正文开头：" + QueueTime.Truncate(QueueModel.MaskText(task.Prompt, 160), 160) + "\n\n" + preview +
                "\n\n确认后任务会进入等待队列；满足条件时会自动向本机 Codex 发起真实对话并发送上面的提示词快照，不会再次人工确认。";
            if (MessageBox.Show(this, QueueTime.Truncate(summary, 1600), "确认启用", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            string error;
            if (!engine.ConfirmEnable(taskId, out error)) Report(error);
            else if (selectedTaskId != taskId) { selectedTaskId = taskId; }
            detailSignature = "";
            RefreshAll();
        }

        void ConfirmRerun(string taskId)
        {
            TaskItem task = engine.GetTaskForEdit(taskId);
            if (task == null) { Report("找不到任务。"); return; }
            string validation;
            if (!engine.ValidateTask(task, true, out validation)) { Report("配置尚未通过校验，请先编辑：" + validation); return; }
            string preview;
            bool ready = engine.PreviewTask(task, out preview);
            string header = "重新运行任务「" + task.Name + "」？\n\n会把该任务重新加入等待：原定的一次性时间会改为现在（每天定时会重新允许今天再次执行），并清空上次结果与依赖成功时间。\n\n";
            if (MessageBox.Show(this, QueueTime.Truncate(header + preview, 1500), "重新运行", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            string error;
            if (!engine.RerunTask(taskId, out error)) Report(error);
            detailSignature = "";
            RefreshAll();
        }

        void StartNowTask(string taskId)
        {
            string preview;
            bool ready = engine.PreviewStartNow(taskId, out preview);
            if (!ready) { MessageBox.Show(this, preview, "立即运行", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            if (MessageBox.Show(this, preview + "\n\n确认立即运行？", "立即运行", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            string error;
            if (!engine.StartNow(taskId, out error)) Report(error);
            detailSignature = "";
            RefreshAll();
        }

        void SimulateTask()
        {
            TaskItem task = engine.GetTaskForEdit(selectedTaskId);
            if (task == null) return;
            string text;
            engine.PreviewTask(task, out text);
            MessageBox.Show(this, text, "模拟判定", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        void DuplicateTask(string taskId)
        {
            string error;
            TaskItem copy = engine.DuplicateTask(taskId, out error);
            if (copy == null) { Report(error); return; }
            selectedTaskId = copy.TaskId; viewingRunId = "";
            detailSignature = ""; rowSignature = "";
            RefreshAll();
        }

        void DeleteDraft(string taskId)
        {
            if (MessageBox.Show(this, "确认删除这个未启用的草稿？删除后无法恢复。", Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            string error;
            if (!engine.DeleteDraftTask(taskId, out error)) Report(error);
            selectedTaskId = ""; viewingRunId = "";
            detailSignature = ""; rowSignature = "";
            RefreshAll();
        }

        void CancelTask(string taskId)
        {
            if (MessageBox.Show(this, "确认取消任务？取消后不会再自动派发；已归档的执行记录会保留。", Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            string error;
            if (!engine.CancelTask(taskId, out error)) Report(error);
            detailSignature = "";
            RefreshAll();
        }

        void MoveTask(string taskId, int direction)
        {
            string error;
            engine.MoveTask(taskId, direction, out error);
            if (!String.IsNullOrEmpty(error)) Report(error);
            rowSignature = ""; detailSignature = "";
            RefreshAll();
        }

        void ReviewTask(string taskId, bool approve)
        {
            string prompt = approve ? "确认人工复核通过？\n\n任务会记为成功（每天定时的任务会继续等待下次计划）；依赖它的任务可以继续。" :
                "确认人工复核未通过？\n\n任务会记为失败（每天定时的任务会继续等待下次计划）；依赖它的任务不会因此成功。";
            if (MessageBox.Show(this, prompt, Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            string error;
            if (!engine.ApproveTaskReview(taskId, approve, out error)) Report(error);
            detailSignature = "";
            RefreshAll();
        }

        void EditTask(string taskId, bool warnDraft)
        {
            TaskItem existing = String.IsNullOrEmpty(taskId) ? null : engine.GetTaskForEdit(taskId);
            if (!String.IsNullOrEmpty(taskId) && existing == null) { Report("找不到任务。"); return; }
            if (existing != null && existing.Enabled && !warnDraft && existing.State != TaskStates.Draft)
                warnDraft = true;
            if (warnDraft && existing != null && existing.State != TaskStates.Draft)
            {
                if (MessageBox.Show(this, "修改已排队或已结束的任务会把它转回未启用草稿：\n· 未开始的旧计划会被替换，需要重新“确认启用”；\n· 已归档的执行记录仍保留；\n· 当前提示词快照会带入编辑器，可继续修改。\n\n继续编辑？", Title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            }
            var editor = new TaskEditorWindow(engine, existing, demo, getDark);
            editor.Owner = this;
            editor.ShowDialog();
            if (!String.IsNullOrEmpty(editor.SavedTaskId))
            {
                selectedTaskId = editor.SavedTaskId;
                viewingRunId = "";
            }
            detailSignature = ""; rowSignature = ""; historySignature = "";
            RefreshAll();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            closingWindow = true;
            engine.Changed -= OnEngineChanged;
            base.OnClosing(e);
        }
    }

    // ---------------------------------------------------------------------- task editor

    sealed class ZoneItem
    {
        public string Id = "";
        public string Label = "";
        public override string ToString() { return Label; }
    }
    sealed class RecoveryItem
    {
        public int Minutes;
        public string Label = "";
        public override string ToString() { return Label; }
    }
    sealed class DepItem
    {
        public string TaskId = "";
        public string Label = "";
        public override string ToString() { return Label; }
    }

    sealed class TaskEditorWindow : Window
    {
        readonly QueueEngine engine;
        readonly bool demo;
        readonly Func<bool> getDark;
        readonly TaskItem template;
        readonly bool isNew;
        readonly bool wasEnabled;
        bool fromIdeaSeed;
        readonly Grid root;
        readonly TextBox nameBox, cwdBox, promptBox, criteriaBox, artifactsBox, writeDirsBox;
        readonly TextBox threadSearchBox, atDateBox, atTimeBox, latestDateBox, latestTimeBox, delayMinutesBox, dailyTimeBox, dailyLatestBox;
        readonly TextBox reserveBox, maxRetriesBox, maxContinuationsBox;
        readonly TextBlock promptCount, targetInfo, threadInfo, editorStatus, validationText, atPreview, editTitle;
        readonly TextBox simText;
        readonly Button simulateButton, saveDraftButton;
        readonly ListBox threadList, recoveryList;
        readonly ComboBox timeZoneBox, afterDependsBox, dependsBox;
        readonly CheckBox readOnlyCheck, autoContinueCheck, recoveryNextCycleCheck;
        readonly Border writeDirsFrame;
        readonly TextBlock writeDirsLabel, threadNewHint, accHint;
        readonly StackPanel threadExistingPanel, artifactsPanel, trigPanelRecovery, trigPanelAt, trigPanelDelay, trigPanelAfter, trigPanelDaily;
        readonly Button threadNew, threadExisting, accAuto, accArtifacts, accReview, trigRecovery, trigAt, trigDelay, trigAfter, trigDaily, enableTask;
        readonly List<Button> acceptanceButtons = new List<Button>();
        readonly List<Button> triggerButtons = new List<Button>();
        readonly List<ThreadChoice> currentThreads = new List<ThreadChoice>();
        readonly List<RecoveryItem> recoveryItems = new List<RecoveryItem>();
        readonly List<DepItem> dependsItems = new List<DepItem>();
        readonly List<DepItem> afterItems = new List<DepItem>();
        QuotaTargetView targetView;
        TaskItem draft;
        bool baselineKnown = true;
        bool loading = true;
        bool closingEditor, initializationFailed;
        string inspectedThreadId = "";
        string inspectedMessage = "";
        bool? appliedDark;

        public string SavedTaskId = "";
        public bool EnabledAfterSave = false;

        T Part<T>(string name) where T : FrameworkElement { return (T)root.FindName(name); }
        TextBlock LabelPart(string name) { return Part<TextBlock>(name); }
        Button Bind(string name, Action command)
        {
            var button = Part<Button>(name);
            button.Click += delegate { command(); };
            return button;
        }
        Brush Res(string key) { return root.Resources[key] as Brush ?? Brushes.Transparent; }

        public TaskEditorWindow(QueueEngine engine, TaskItem existing, bool demo, Func<bool> getDark) : this(engine, existing, demo, getDark, false) { }

        public TaskEditorWindow(QueueEngine engine, TaskItem existing, bool demo, Func<bool> getDark, bool newFromSeed)
        {
            this.engine = engine;
            this.demo = demo;
            this.getDark = getDark;
            fromIdeaSeed = newFromSeed && existing != null;
            this.template = existing == null ? new TaskItem() : existing.Clone();
            isNew = existing == null || newFromSeed;
            wasEnabled = !isNew && existing != null && existing.Enabled;
            targetView = engine.GetTargetView();
            Title = (isNew ? "新建自动化任务" : "编辑自动化任务") + (demo ? " · 演示" : "");
            TaskUi.EnableCompatibleRendering(this);
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Rect work = SystemParameters.WorkArea;
            MinWidth = Math.Min(780, work.Width);
            MinHeight = Math.Min(520, work.Height);
            Width = Math.Min(960, work.Width * 0.94);
            Height = Math.Min(860, work.Height * 0.94);
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            FontSize = 13;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            using (var stream = typeof(TaskEditorWindow).Assembly.GetManifestResourceStream("ChatGPTQuota.TaskEditor.xaml"))
                root = (Grid)XamlReader.Load(stream);
            Content = root;
            ApplyTheme();

            nameBox = Part<TextBox>("NameBox");
            cwdBox = Part<TextBox>("CwdBox");
            promptBox = Part<TextBox>("PromptBox");
            criteriaBox = Part<TextBox>("CriteriaBox");
            artifactsBox = Part<TextBox>("ArtifactsBox");
            writeDirsBox = Part<TextBox>("WriteDirsBox");
            threadSearchBox = Part<TextBox>("ThreadSearchBox");
            atDateBox = Part<TextBox>("AtDateBox");
            atTimeBox = Part<TextBox>("AtTimeBox");
            latestDateBox = Part<TextBox>("LatestDateBox");
            latestTimeBox = Part<TextBox>("LatestTimeBox");
            delayMinutesBox = Part<TextBox>("DelayMinutesBox");
            dailyTimeBox = Part<TextBox>("DailyTimeBox");
            dailyLatestBox = Part<TextBox>("DailyLatestBox");
            reserveBox = Part<TextBox>("ReserveBox");
            maxRetriesBox = Part<TextBox>("MaxRetriesBox");
            maxContinuationsBox = Part<TextBox>("MaxContinuationsBox");
            promptCount = LabelPart("PromptCount");
            targetInfo = LabelPart("TargetInfo");
            threadInfo = LabelPart("ThreadInfo");
            editorStatus = LabelPart("EditorStatus");
            validationText = LabelPart("ValidationText");
            simText = Part<TextBox>("SimText");
            atPreview = LabelPart("AtPreview");
            threadList = Part<ListBox>("ThreadList");
            recoveryList = Part<ListBox>("RecoveryWindowList");
            timeZoneBox = Part<ComboBox>("TimeZoneBox");
            afterDependsBox = Part<ComboBox>("AfterDependsBox");
            dependsBox = Part<ComboBox>("DependsBox");
            readOnlyCheck = Part<CheckBox>("ReadOnlyCheck");
            autoContinueCheck = Part<CheckBox>("AutoContinueCheck");
            recoveryNextCycleCheck = Part<CheckBox>("RecoveryNextCycleCheck");
            writeDirsFrame = Part<Border>("WriteDirsFrame");
            writeDirsLabel = LabelPart("WriteDirsLabel");
            threadNewHint = LabelPart("ThreadNewHint");
            accHint = LabelPart("AccHint");
            threadExistingPanel = Part<StackPanel>("ThreadExistingPanel");
            artifactsPanel = Part<StackPanel>("ArtifactsPanel");
            trigPanelRecovery = Part<StackPanel>("TrigPanelRecovery");
            trigPanelAt = Part<StackPanel>("TrigPanelAt");
            trigPanelDelay = Part<StackPanel>("TrigPanelDelay");
            trigPanelAfter = Part<StackPanel>("TrigPanelAfter");
            trigPanelDaily = Part<StackPanel>("TrigPanelDaily");
            threadNew = Bind("ThreadNew", delegate { SetThreadMode("new"); });
            threadExisting = Bind("ThreadExisting", delegate { SetThreadMode("existing"); });
            accAuto = Bind("AccAuto", delegate { SetAcceptance("auto"); });
            accArtifacts = Bind("AccArtifacts", delegate { SetAcceptance("artifacts"); });
            accReview = Bind("AccReview", delegate { SetAcceptance("review"); });
            trigRecovery = Bind("TrigRecovery", delegate { SetTrigger(TriggerTypes.Recovery); });
            trigAt = Bind("TrigAt", delegate { SetTrigger(TriggerTypes.At); });
            trigDelay = Bind("TrigDelay", delegate { SetTrigger(TriggerTypes.Delay); });
            trigAfter = Bind("TrigAfter", delegate { SetTrigger(TriggerTypes.After); });
            trigDaily = Bind("TrigDaily", delegate { SetTrigger(TriggerTypes.Daily); });
            enableTask = Bind("EnableTask", delegate { ConfirmEnable(); });
            editTitle = LabelPart("EditTitle");
            simulateButton = Bind("Simulate", delegate { Simulate(); });
            saveDraftButton = Bind("SaveDraft", delegate { SaveDraft(); });
            Bind("CancelEdit", delegate { Close(); });
            Bind("NavBasic", delegate { JumpSection("BasicSection"); });
            Bind("NavPrompt", delegate { JumpSection("PromptSection"); });
            Bind("NavAcceptance", delegate { JumpSection("AcceptanceSection"); });
            Bind("NavPermission", delegate { JumpSection("PermissionSection"); });
            Bind("NavTrigger", delegate { JumpSection("TriggerSection"); });
            Bind("NavVerify", delegate { JumpSection("VerifySection"); });
            Bind("ReloadEditor", TryLoadTemplate);
            Bind("BrowseCwd", delegate { BrowseCwd(); });
            Bind("SearchThreads", delegate { SearchThreads(); });
            Bind("PastePrompt", delegate { PastePrompt(); });
            Bind("AtNowButton", delegate { FillAtNow(); });
            Bind("Delay5", delegate { delayMinutesBox.Text = "5"; });
            Bind("Delay30", delegate { delayMinutesBox.Text = "30"; });
            Bind("Delay120", delegate { delayMinutesBox.Text = "120"; });
            acceptanceButtons.AddRange(new[] { accAuto, accArtifacts, accReview });
            triggerButtons.AddRange(new[] { trigRecovery, trigAt, trigDelay, trigAfter, trigDaily });

            string[] controlEvents = { };
            foreach (TextBox box in new[] { nameBox, cwdBox, criteriaBox, artifactsBox, writeDirsBox, threadSearchBox, atDateBox, atTimeBox, latestDateBox, latestTimeBox,
                delayMinutesBox, dailyTimeBox, dailyLatestBox, reserveBox, maxRetriesBox, maxContinuationsBox })
            {
                box.TextChanged += delegate { if (!loading) OnFieldChanged(); };
            }
            promptBox.TextChanged += delegate { if (!loading) OnFieldChanged(); };
            readOnlyCheck.Click += delegate { if (!loading) { UpdatePermissionUi(); OnFieldChanged(); } };
            autoContinueCheck.Click += delegate { if (!loading) OnFieldChanged(); };
            recoveryNextCycleCheck.Click += delegate { if (!loading) OnFieldChanged(); };
            timeZoneBox.SelectionChanged += delegate { if (!loading) OnFieldChanged(); };
            dependsBox.SelectionChanged += delegate { if (!loading) SyncDependsFromCombo(dependsBox, false); };
            afterDependsBox.SelectionChanged += delegate { if (!loading) SyncDependsFromCombo(afterDependsBox, true); };
            recoveryList.SelectionChanged += delegate { if (!loading) OnFieldChanged(); };
            threadSearchBox.TextChanged += delegate { if (!loading) FilterThreads(); };
            threadList.SelectionChanged += delegate { if (!loading) OnThreadSelected(); };

            TryLoadTemplate();
        }

        internal void ApplyTheme()
        {
            bool dark = getDark == null ? TaskUi.IsDark("system") : getDark();
            if (appliedDark == dark) return;
            appliedDark = dark;
            TaskUi.ApplyPalette(root, dark);
            Background = Res("Page");
            Foreground = Res("Ink");

        }

        void JumpSection(string name)
        {
            var section = root.FindName(name) as FrameworkElement;
            if (section != null) section.BringIntoView();
        }

        // Loading errors must remain visible instead of returning an empty modal.
        void TryLoadTemplate()
        {
            initializationFailed = false;
            try
            {
                saveDraftButton.IsEnabled = true;
                LoadTemplate();
                Part<Button>("ReloadEditor").Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                initializationFailed = true;
                loading = false;
                saveDraftButton.IsEnabled = enableTask.IsEnabled = simulateButton.IsEnabled = false;
                validationText.Text = "表单加载失败（" + ex.GetType().Name + "）。未修改原任务。请点击右上角“重试加载”。";
                validationText.Foreground = Res("Danger");
                editorStatus.Text = validationText.Text;
                LabelPart("EditorReadyText").Text = "加载失败";
                LabelPart("EditorReadyText").Foreground = Res("Danger");
                Part<Button>("ReloadEditor").Visibility = Visibility.Visible;
            }
        }
        void LoadTemplate()
        {
            loading = true;
            try
            {
                draft = template.Clone();
                if (fromIdeaSeed)
                {
                    draft.TaskId = ""; draft.Order = 0; draft.Enabled = false; draft.State = TaskStates.Draft;
                    draft.ScopeKey = ""; draft.WaitingReason = ""; draft.LastRunId = ""; draft.LastRunState = "";
                    draft.ReviewPending = false; draft.CurrentRunId = ""; draft.CurrentScheduleKey = "";
                }
                editTitle.Text = isNew ? (fromIdeaSeed ? "新建自动化任务 · 来自灵感" : "新建自动化任务") : "编辑任务 · " + (draft.TaskId.Length == 0 ? "" : draft.TaskId);
                nameBox.Text = draft.Name ?? "";
                cwdBox.Text = draft.Cwd ?? "";
                promptBox.Text = draft.Prompt ?? "";
                criteriaBox.Text = draft.Criteria ?? "";
                artifactsBox.Text = String.Join("\r\n", (draft.Artifacts ?? new List<string>()).ToArray());
                writeDirsBox.Text = draft.WriteDirs ?? "";
                readOnlyCheck.IsChecked = draft.ReadOnly;
                autoContinueCheck.IsChecked = draft.AutoContinue;
                recoveryNextCycleCheck.IsChecked = draft.RecoveryNextCycle;
                reserveBox.Text = draft.ReservePercent.ToString(CultureInfo.InvariantCulture);
                maxRetriesBox.Text = draft.MaxRetries.ToString(CultureInfo.InvariantCulture);
                maxContinuationsBox.Text = draft.MaxContinuations.ToString(CultureInfo.InvariantCulture);
                delayMinutesBox.Text = draft.DelayMinutes.ToString(CultureInfo.InvariantCulture);
                dailyTimeBox.Text = String.IsNullOrEmpty(draft.DailyTime) ? "02:40" : draft.DailyTime;
                dailyLatestBox.Text = draft.LatestStartLocal ?? "";

                LoadTargetInfo();
                LoadDepends();
                LoadTimeZones();
                LoadThreadChoicesIntoUi();
                LoadRecoveryWindows();
                if (isNew && draft.TriggerType == TriggerTypes.At)
                {
                    DateTime local = DateTime.Now.AddMinutes(5);
                    atDateBox.Text = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    atTimeBox.Text = local.ToString("HH:mm", CultureInfo.InvariantCulture);
                }
                else
                {
                    if (draft.DueUtcTicks > 1000000000000L)
                    {
                        var local = QueueTime.FromTicks(draft.DueUtcTicks).ToLocalTime();
                        atDateBox.Text = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        atTimeBox.Text = local.ToString("HH:mm", CultureInfo.InvariantCulture);
                    }
                    if (draft.LatestStartUtcTicks > 1000000000000L)
                    {
                        var local = QueueTime.FromTicks(draft.LatestStartUtcTicks).ToLocalTime();
                        latestDateBox.Text = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        latestTimeBox.Text = local.ToString("HH:mm", CultureInfo.InvariantCulture);
                    }
                }
                if (String.IsNullOrEmpty(draft.ThreadMode)) draft.ThreadMode = "new";
                baselineKnown = draft.ThreadMode != "existing" || !String.IsNullOrEmpty(draft.BaselineTurnId) || String.IsNullOrEmpty(draft.ThreadId);
                SetThreadModeUi();
                SetAcceptanceUi();
                SetTriggerUi();
                UpdatePermissionUi();
                SaveDraftButtonState();
                loading = false;
                UpdateValidation();
                if (draft.ThreadMode == "existing" && !String.IsNullOrEmpty(draft.ThreadId) && !baselineKnown)
                    threadInfo.Text = "原对话基线轮次未知：请点击“搜索原对话”并重新选择该线程，固定当前起始轮次后才能启用。";
                else if (draft.ThreadMode == "existing" && !String.IsNullOrEmpty(draft.ThreadId))
                    threadInfo.Text = "原对话续做 · " + (String.IsNullOrEmpty(draft.ThreadTitle) ? "未命名对话" : draft.ThreadTitle) +
                        " · " + TaskText.ShortId(draft.ThreadId) +
                        (String.IsNullOrEmpty(draft.BaselineTurnId) ? " · 起始轮次：无（空对话）" : " · 起始轮次 " + TaskText.ShortId(draft.BaselineTurnId));
            }
            finally { loading = false; }
        }

        void SaveDraftButtonState()
        {
            saveDraftButton.Content = isNew ? "保存为未启用草稿" : "保存修改为未启用草稿";
            enableTask.Content = wasEnabled ? "保存并重新确认启用…" : "确认启用…";
        }

        void LoadTargetInfo()
        {
            if (!targetView.HasSample)
                targetInfo.Text = "尚未取得额度样本：请回到悬浮窗刷新额度后再确认启用；草稿可以先保存基本信息。";
            else
                targetInfo.Text = "当前目标：" + targetView.AccountLabel + " · " + targetView.WorkspaceLabel + " · " + targetView.PlanLabel +
                    " · 样本时间 " + QueueTime.LocalLabel(targetView.FetchedUtcTicks, "MM-dd HH:mm:ss") + "。确认启用时按此账号/工作区固定目标。";
        }

        void LoadDepends()
        {
            var tasks = engine.GetViews().Select(v => v.Task).Where(t => t != null && t.TaskId != (isNew ? "" : template.TaskId)).ToList();
            dependsItems.Clear();
            dependsItems.Add(new DepItem { TaskId = "", Label = "（不依赖）" });
            foreach (TaskItem t in tasks.OrderBy(t => t.Order))
                dependsItems.Add(new DepItem { TaskId = t.TaskId, Label = t.Name + "（" + t.TaskId + "）" });
            SetComboItems(dependsBox, dependsItems, "Label", "TaskId", draft.DependsOn ?? "");

            afterItems.Clear();
            afterItems.Add(new DepItem { TaskId = "", Label = "（请选择前置任务）" });
            foreach (DepItem it in dependsItems.Skip(1)) afterItems.Add(it);
            SetComboItems(afterDependsBox, afterItems, "Label", "TaskId", draft.DependsOn ?? "");
        }

        void SetComboItems(ComboBox box, System.Collections.IEnumerable items, string display, string value, string current)
        {
            box.DisplayMemberPath = display;
            box.SelectedValuePath = value;
            box.ItemsSource = items;
            box.SelectedValue = current ?? "";
            if (box.SelectedIndex < 0) box.SelectedIndex = 0;
        }

        void LoadTimeZones()
        {
            var items = new List<ZoneItem>();
            TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.Now);
            string off = (offset < TimeSpan.Zero ? "-" : "+") + Math.Abs(offset.Hours).ToString("00") + ":" + Math.Abs(offset.Minutes).ToString("00");
            items.Add(new ZoneItem { Id = "", Label = "本机时区 " + TimeZoneInfo.Local.Id + "（UTC" + off + "）" });
            string[] ids = { "UTC", "Asia/Shanghai", "Asia/Tokyo", "Asia/Singapore", "Europe/London", "America/New_York", "America/Los_Angeles" };
            foreach (string id in ids)
            {
                try
                {
                    TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                    TimeSpan o = zone.GetUtcOffset(DateTime.UtcNow);
                    string label = id + "（UTC" + (o < TimeSpan.Zero ? "-" : "+") + Math.Abs(o.Hours).ToString("00") + ":" + Math.Abs(o.Minutes).ToString("00") + "）";
                    items.Add(new ZoneItem { Id = id, Label = label });
                }
                catch (TimeZoneNotFoundException) { }
                catch (InvalidTimeZoneException) { }
            }
            string wanted = draft.TimeZoneId ?? "";
            bool found = items.Any(z => String.Equals(z.Id, wanted, StringComparison.OrdinalIgnoreCase));
            if (!found && wanted.Length > 0) items.Add(new ZoneItem { Id = wanted, Label = wanted });
            timeZoneBox.DisplayMemberPath = "Label";
            timeZoneBox.ItemsSource = items;
            ZoneItem chosen = items.FirstOrDefault(z => String.Equals(z.Id, wanted, StringComparison.OrdinalIgnoreCase));
            timeZoneBox.SelectedItem = chosen ?? items[0];
        }

        void LoadThreadChoicesIntoUi()
        {
            if (!String.IsNullOrEmpty(draft.ThreadId) && draft.ThreadMode == "existing")
            {
                currentThreads.Clear();
                threadList.ItemsSource = null;
                threadInfo.Text = "已保存的选择：" + (String.IsNullOrEmpty(draft.ThreadTitle) ? "未命名对话" : draft.ThreadTitle) + " · " + TaskText.ShortId(draft.ThreadId) +
                    (baselineKnown ? " · 起始轮次 " + (String.IsNullOrEmpty(draft.BaselineTurnId) ? "无" : TaskText.ShortId(draft.BaselineTurnId)) : " · 需要重新搜索并选择以固定基线");
            }
        }

        void LoadRecoveryWindows()
        {
            recoveryItems.Clear();
            if (targetView.HasSample)
            {
                var seen = new HashSet<int>();
                foreach (WindowLimit w in targetView.Windows)
                {
                    if (!seen.Add(w.Minutes)) continue;
                    string reset = w.Reset.HasValue ? QueueTime.LocalLabel(w.Reset.Value.UtcDateTime.Ticks, "MM-dd HH:mm") + " 重置" : "无重置时间（不可预约）";
                    bool selectable = w.Reset.HasValue && w.Remaining.HasValue;
                    recoveryItems.Add(new RecoveryItem
                    {
                        Minutes = w.Minutes,
                        Label = TaskText.WindowLabel(w.Minutes) + "周期 · 剩余 " + WindowLimit.Percent(w.Remaining) + " · " + reset + (selectable ? "" : " · 不可选")
                    });
                }
            }
            recoveryList.ItemsSource = recoveryItems;
            RecoveryItem chosen = recoveryItems.FirstOrDefault(r => r.Minutes == draft.RecoveryWindowMinutes && !r.Label.Contains("不可选"));
            if (chosen == null && draft.TriggerType == TriggerTypes.Recovery)
                chosen = recoveryItems.FirstOrDefault(r => !r.Label.Contains("不可选"));
            if (chosen != null) recoveryList.SelectedItem = chosen;
            if (recoveryItems.Count == 0)
                recoveryItems.Add(new RecoveryItem { Minutes = 0, Label = "尚未取得额度样本，请刷新额度后再配置恢复触发。" });
        }

        void SetThreadMode(string mode)
        {
            draft.ThreadMode = mode;
            SetThreadModeUi();
            OnFieldChanged();
        }

        void SetThreadModeUi()
        {
            bool existing = draft.ThreadMode == "existing";
            threadExistingPanel.Visibility = existing ? Visibility.Visible : Visibility.Collapsed;
            threadNewHint.Visibility = existing ? Visibility.Collapsed : Visibility.Visible;
            Toggle(threadNew, !existing);
            Toggle(threadExisting, existing);
        }

        void SetAcceptance(string mode)
        {
            draft.Acceptance = mode;
            SetAcceptanceUi();
            OnFieldChanged();
        }

        void SetAcceptanceUi()
        {
            string mode = String.IsNullOrEmpty(draft.Acceptance) ? "review" : draft.Acceptance;
            artifactsPanel.Visibility = mode == "artifacts" ? Visibility.Visible : Visibility.Collapsed;
            accHint.Text = mode == "auto" ? "只要服务端返回“轮次完成”即记为成功，不核验正文；适合明确、无需人工判断的任务。"
                : mode == "artifacts" ? "完成后检查本地项目目录中是否存在所列相对路径（支持 * 和 ? 通配符）；找不到则转待人工处理。"
                : "完成后先转待人工处理，由你在任务中心人工复核通过或不通过。";
            Toggle(accAuto, mode == "auto");
            Toggle(accArtifacts, mode == "artifacts");
            Toggle(accReview, mode == "review");
        }

        void SetTrigger(string type)
        {
            draft.TriggerType = type;
            SetTriggerUi();
            OnFieldChanged();
        }

        void SetTriggerUi()
        {
            bool recovery = draft.TriggerType == TriggerTypes.Recovery, at = draft.TriggerType == TriggerTypes.At,
                delay = draft.TriggerType == TriggerTypes.Delay, after = draft.TriggerType == TriggerTypes.After, daily = draft.TriggerType == TriggerTypes.Daily;
            trigPanelRecovery.Visibility = recovery ? Visibility.Visible : Visibility.Collapsed;
            trigPanelAt.Visibility = at ? Visibility.Visible : Visibility.Collapsed;
            trigPanelDelay.Visibility = delay ? Visibility.Visible : Visibility.Collapsed;
            trigPanelAfter.Visibility = after ? Visibility.Visible : Visibility.Collapsed;
            trigPanelDaily.Visibility = daily ? Visibility.Visible : Visibility.Collapsed;
            dependsBox.IsEnabled = !after;
            Toggle(trigRecovery, recovery);
            Toggle(trigAt, at);
            Toggle(trigDelay, delay);
            Toggle(trigAfter, after);
            Toggle(trigDaily, daily);
        }

        void UpdatePermissionUi()
        {
            bool readOnly = readOnlyCheck.IsChecked == true;
            writeDirsFrame.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
            writeDirsLabel.Visibility = readOnly ? Visibility.Collapsed : Visibility.Visible;
            writeDirsBox.IsEnabled = !readOnly;
        }

        void Toggle(Button button, bool on)
        {
            button.Background = on ? Res("Accent") : Brushes.Transparent;
            button.Foreground = on ? Res("OnAccent") : Res("Ink");
            button.BorderBrush = on ? Res("Accent") : Res("Line");
        }

        void BrowseCwd()
        {
            var picker = new Forms.FolderBrowserDialog { Description = "选择任务使用的本地目录", ShowNewFolderButton = true };
            if (picker.ShowDialog() == Forms.DialogResult.OK) cwdBox.Text = picker.SelectedPath;
        }

        void PastePrompt()
        {
            try
            {
                if (Clipboard.ContainsText()) promptBox.Text = Clipboard.GetText();
            }
            catch (System.Runtime.InteropServices.ExternalException) { editorStatus.Text = "剪贴板暂时不可用。"; }
        }

        void FillAtNow()
        {
            DateTime now = DateTime.Now;
            atDateBox.Text = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            atTimeBox.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        void SearchThreads()
        {
            string cwd = QueueTime.NormalizePath(cwdBox.Text);
            threadInfo.Text = "正在搜索本机 Codex 对话…";
            engine.QueryThreads(cwd, delegate(List<ThreadChoice> list, string error)
            {
                Dispatcher.BeginInvoke(new Action(delegate {
                    if (closingEditor) return;
                    if (!String.IsNullOrEmpty(error)) { threadInfo.Text = "搜索失败：" + error; return; }
                    currentThreads.Clear();
                    currentThreads.AddRange(list ?? new List<ThreadChoice>());
                    FilterThreads();
                    threadInfo.Text = currentThreads.Count == 0
                        ? "本机没有找到该目录下的 Codex 对话（只列出当前登录账号可见的对话）。也可以选择“新建对话”。"
                        : "找到 " + currentThreads.Count + " 个对话。请选择一个具体线程（标题重复时按末尾标识区分），选中后会读取起始轮次。";
                }));
            });
        }

        void FilterThreads()
        {
            string q = (threadSearchBox.Text ?? "").Trim();
            var filtered = currentThreads.Where(t => q.Length == 0 || (t.Title ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                (t.Id ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            threadList.DisplayMemberPath = "Display";
            threadList.ItemsSource = filtered;
            if (!String.IsNullOrEmpty(draft.ThreadId))
            {
                var chosen = filtered.FirstOrDefault(t => t.Id == draft.ThreadId);
                if (chosen != null) threadList.SelectedItem = chosen;
            }
        }

        void OnThreadSelected()
        {
            var choice = threadList.SelectedItem as ThreadChoice;
            if (choice == null) return;
            draft.ThreadId = choice.Id;
            draft.ThreadTitle = choice.Title;
            draft.BaselineTurnId = "";
            baselineKnown = false;
            inspectedThreadId = "";
            inspectedMessage = "正在读取对话信息…";
            threadInfo.Text = "正在读取对话信息：" + choice.Title + " · " + TaskText.ShortId(choice.Id);
            string requested = choice.Id;
            engine.InspectThreadAsync(choice.Id, delegate(ThreadTargetInfo info, string error)
            {
                Dispatcher.BeginInvoke(new Action(delegate {
                    if (closingEditor || draft.ThreadId != requested) return;
                    inspectedThreadId = requested;
                    if (!String.IsNullOrEmpty(error) || info == null)
                    {
                        inspectedMessage = "读取失败：" + (String.IsNullOrEmpty(error) ? "无返回" : error); baselineKnown = false;
                    }
                    else if (!info.Exists) { inspectedMessage = "对话不存在或当前账号不可见：" + (info.Message ?? ""); baselineKnown = false; }
                    else if (info.Archived) { inspectedMessage = "对话已归档，不能作为续做目标。"; baselineKnown = false; }
                    else if (info.Busy) { inspectedMessage = "对话当前有活动轮次，可能正在被其他客户端使用，请等待结束后重新选择。"; baselineKnown = false; }
                    else
                    {
                        baselineKnown = true;
                        draft.BaselineTurnId = info.LastTurnId ?? "";
                        draft.ThreadTitle = String.IsNullOrEmpty(info.Title) ? choice.Title : info.Title;
                        inspectedMessage = "已固定基线：原对话「" + draft.ThreadTitle + "」 · " + TaskText.ShortId(choice.Id) +
                            " · 起始轮次 " + (String.IsNullOrEmpty(draft.BaselineTurnId) ? "无（空对话）" : TaskText.ShortId(draft.BaselineTurnId)) +
                            " · 目录 " + info.Cwd;
                        if (!String.IsNullOrEmpty(info.Cwd) && !String.IsNullOrEmpty(cwdBox.Text.Trim()) && !QueueTime.SamePath(info.Cwd, cwdBox.Text))
                            inspectedMessage += "（注意：与当前填写的任务目录不一致，启用前请统一）";
                    }
                    threadInfo.Text = inspectedMessage;
                    OnFieldChanged();
                }));
            });
        }

        void SyncDependsFromCombo(ComboBox source, bool fromAfter)
        {
            var item = source.SelectedItem as DepItem;
            string id = item == null ? "" : item.TaskId;
            if (fromAfter) afterDependsBox.SelectedValue = id; else dependsBox.SelectedValue = id;
            if (draft.DependsOn != id)
            {
                draft.DependsOn = id;
                OnFieldChanged();
            }
        }

        void OnFieldChanged()
        {
            if (loading) return;
            UpdateValidation();
        }

        void ApplyControlsToDraft()
        {
            if (draft == null) return;
            draft.Name = nameBox.Text.Trim();
            draft.Cwd = cwdBox.Text.Trim();
            draft.Prompt = promptBox.Text;
            draft.Criteria = criteriaBox.Text;
            draft.Artifacts = (artifactsBox.Text ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
            draft.ReadOnly = readOnlyCheck.IsChecked == true;
            draft.WriteDirs = writeDirsBox.Text ?? "";
            draft.Acceptance = String.IsNullOrEmpty(draft.Acceptance) ? "review" : draft.Acceptance;
            draft.AutoContinue = autoContinueCheck.IsChecked == true;
            draft.RecoveryNextCycle = recoveryNextCycleCheck.IsChecked == true;
            draft.MaxRetries = ParseInt(maxRetriesBox.Text, -1);
            draft.MaxContinuations = ParseInt(maxContinuationsBox.Text, -1);
            draft.ReservePercent = ParseInt(reserveBox.Text, -1);
            draft.DelayMinutes = ParseInt(delayMinutesBox.Text, -1);
            draft.DailyTime = (dailyTimeBox.Text ?? "").Trim();
            draft.LatestStartLocal = (dailyLatestBox.Text ?? "").Trim();
            ZoneItem zone = timeZoneBox.SelectedItem as ZoneItem;
            draft.TimeZoneId = zone == null ? "" : zone.Id;
            DepItem afterItem = afterDependsBox.SelectedItem as DepItem;
            if (draft.TriggerType == TriggerTypes.After && afterItem != null) draft.DependsOn = afterItem.TaskId;
            else
            {
                DepItem dep = dependsBox.SelectedItem as DepItem;
                draft.DependsOn = dep == null ? "" : dep.TaskId;
            }
            RecoveryItem rec = recoveryList.SelectedItem as RecoveryItem;
            draft.RecoveryWindowMinutes = rec == null ? 0 : rec.Minutes;
            if (draft.TriggerType == TriggerTypes.At)
            {
                DateTime local;
                string text = (atDateBox.Text ?? "").Trim() + " " + (atTimeBox.Text ?? "").Trim();
                if (DateTime.TryParseExact(text, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out local) ||
                    DateTime.TryParseExact(text, "yyyy-M-d H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out local))
                    draft.DueUtcTicks = new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(local)).UtcDateTime.Ticks;
                else draft.DueUtcTicks = 0;
                if (String.IsNullOrWhiteSpace(latestDateBox.Text) && String.IsNullOrWhiteSpace(latestTimeBox.Text)) draft.LatestStartUtcTicks = 0;
                else
                {
                    DateTime latest;
                    string ltext = (latestDateBox.Text ?? "").Trim() + " " + (latestTimeBox.Text ?? "").Trim();
                    if (DateTime.TryParseExact(ltext, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out latest))
                        draft.LatestStartUtcTicks = new DateTimeOffset(DateTime.SpecifyKind(latest, DateTimeKind.Unspecified), TimeZoneInfo.Local.GetUtcOffset(latest)).UtcDateTime.Ticks;
                    else draft.LatestStartUtcTicks = -1;
                }
            }
            else if (draft.TriggerType == TriggerTypes.Delay)
            {
                draft.DueUtcTicks = draft.DelayMinutes > 0 ? QueueTime.NowTicks(DateTimeOffset.UtcNow) + TimeSpan.FromMinutes(draft.DelayMinutes).Ticks : 0;
            }
        }

        static int ParseInt(string text, int fallback)
        {
            int v;
            return Int32.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : fallback;
        }

        void UpdateValidation()
        {
            if (initializationFailed) return;
            ApplyControlsToDraft();
            int len = draft.Prompt == null ? 0 : draft.Prompt.Length;
            promptCount.Text = len.ToString("N0") + " / 16,000 字符";
            promptCount.Foreground = len > 16000 ? Res("Danger") : Res("Muted");
            UpdateAtPreview();
            string error = "";
            bool ok = engine.ValidateTask(draft, true, out error);
            if (ok) error = ExtraValidation();
            if (error.Length > 0) ok = false;
            if (ok)
            {
                validationText.Text = "校验通过，可以保存草稿或确认启用。确认启用时会再展示一次目标、触发、权限与判定的固定摘要。";
                validationText.Foreground = Res("Accent");
                editorStatus.Text = wasEnabled ? "该任务已启用：保存修改会转回未启用草稿，需要重新确认启用。" : "提示：可先“模拟下一次判定”，确认条件与目标无误后再启用。";
            }
            else
            {
                validationText.Text = "尚未通过校验：" + error;
                validationText.Foreground = Res("Danger");
                editorStatus.Text = "校验未通过时不能确认启用；基本信息（别名、正文）有效时可以保存为未启用草稿。";
            }
            var ready = LabelPart("EditorReadyText");
            ready.Text = ok ? "校验通过" : "待完善";
            ready.Foreground = ok ? Res("Accent") : Res("Danger");
            Part<Border>("EditorReadyBadge").BorderBrush = ok ? Res("Accent") : Res("Line");
            Part<Border>("EditorReadyBadge").Background = ok ? Res("Tint") : Res("Rail");
            string trigger = QueueModel.TriggerLabel(draft.TriggerType);
            LabelPart("EditorSummaryText").Text = trigger + "  |  " + (draft.ReadOnly ? "只读" : "限定目录可写") +
                "  |  " + QueueModel.AcceptanceLabel(draft.Acceptance) + "  |  预留 " + (draft.ReservePercent < 0 ? "待填写" : draft.ReservePercent + "%");
            enableTask.IsEnabled = ok;
            simulateButton.IsEnabled = ok;
        }

        string ExtraValidation()
        {
            if (draft.TriggerType == TriggerTypes.At && draft.LatestStartUtcTicks < 0) return "最晚开始时间格式无效，应为 yyyy-MM-dd HH:mm（可留空）。";
            if (draft.TriggerType == TriggerTypes.At && draft.LatestStartUtcTicks > 0)
            {
                if (String.IsNullOrWhiteSpace(latestDateBox.Text) || String.IsNullOrWhiteSpace(latestTimeBox.Text)) return "最晚开始时间需同时填写日期与时间，或两者都留空。";
            }
            if (draft.ThreadMode == "existing" && !String.IsNullOrEmpty(draft.ThreadId) && !baselineKnown)
                return "原对话基线轮次未知：请重新搜索并选择具体线程，固定当前起始轮次。";
            if (!String.IsNullOrEmpty(draft.DependsOn) && draft.TriggerType != TriggerTypes.After)
            {
                bool any = dependsItems.Any(d => d.TaskId == draft.DependsOn);
                if (!any) return "所选前置任务不存在，请重新选择。";
            }
            return "";
        }

        void UpdateAtPreview()
        {
            if (draft.TriggerType != TriggerTypes.At) { atPreview.Text = ""; return; }
            if (draft.DueUtcTicks <= 0) { atPreview.Text = "日期或时间格式无效，请填写 yyyy-MM-dd 和 HH:mm。"; return; }
            DateTimeOffset utc = QueueTime.FromTicks(draft.DueUtcTicks);
            atPreview.Text = "本地 " + QueueTime.FromTicks(draft.DueUtcTicks).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) +
                " ↔ UTC " + utc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) +
                (draft.LatestStartUtcTicks > 0 ? " · 最晚开始 " + QueueTime.FromTicks(draft.LatestStartUtcTicks).ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) : " · 未设置最晚开始时间");
        }

        void Simulate()
        {
            ApplyControlsToDraft();
            string error;
            if (!engine.ValidateTask(draft, true, out error)) { simText.Text = "配置尚未通过校验：" + error; return; }
            error = ExtraValidation();
            if (error.Length > 0) { simText.Text = "配置尚未通过校验：" + error; return; }
            string text;
            engine.PreviewTask(draft, out text);
            simText.Text = text;
        }

        void SaveDraft()
        {
            ApplyControlsToDraft();
            string error;
            if (!engine.SaveTask(draft, out error)) { MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            SavedTaskId = draft.TaskId;
            EnabledAfterSave = false;
            Close();
        }

        void ConfirmEnable()
        {
            ApplyControlsToDraft();
            string error = ExtraValidation();
            if (error.Length == 0)
            {
                string invalid;
                if (!engine.ValidateTask(draft, true, out invalid)) error = invalid;
            }
            if (error.Length > 0) { validationText.Text = "尚未通过校验：" + error; MessageBox.Show(this, "配置尚未通过校验：" + error, Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!targetView.HasSample)
            {
                MessageBox.Show(this, "尚未取得额度样本，无法确认账号、工作区与触发条件。请先回到悬浮窗刷新额度，或先保存为草稿。", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string preview;
            engine.PreviewTask(draft, out preview);
            string summary = "确认启用任务「" + draft.Name + "」？\n\n" +
                "目标：" + targetView.AccountLabel + " · " + targetView.WorkspaceLabel + " · " + targetView.PlanLabel + "\n" +
                "触发：" + TaskText.TriggerText(draftForDisplay()) + "\n" +
                "目录：" + draft.Cwd + "\n" +
                "线程：" + (draft.ThreadMode == "existing" ? "原对话续做 · " + TaskText.ShortId(draft.ThreadId) + " · 起始轮次 " + TaskText.ShortId(draft.BaselineTurnId) : "新建对话（发送前创建）") + "\n" +
                "权限：" + (draft.ReadOnly ? "只读" : "限定目录可写：" + (draft.WriteDirs ?? "").Replace("\r", " ").Replace("\n", " ")) + "\n" +
                "验收：" + QueueModel.AcceptanceLabel(draft.Acceptance) + "\n" +
                "预留额度线：" + draft.ReservePercent + "%\n" +
                "提示词长度：" + (draft.Prompt == null ? 0 : draft.Prompt.Length).ToString("N0") + " 字符\n" +
                "正文开头：" + QueueTime.Truncate(QueueModel.MaskText(draft.Prompt, 160), 160) + "\n\n" + preview +
                "\n\n确认后任务会进入等待队列；满足条件时会自动向本机 Codex 发起真实对话并发送上面的提示词快照，不会再次人工确认。";
            if (MessageBox.Show(this, QueueTime.Truncate(summary, 1600), "确认启用", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (!engine.SaveTask(draft, out error)) { MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            string id = draft.TaskId;
            SavedTaskId = id;
            if (!engine.ConfirmEnable(id, out error))
            {
                MessageBox.Show(this, "已保存为未启用草稿，但启用未完成：" + error, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                EnabledAfterSave = false;
                Close();
                return;
            }
            EnabledAfterSave = true;
            Close();
        }

        TaskItem draftForDisplay()
        {
            TaskItem t = draft.Clone();
            if (t.TriggerType == TriggerTypes.Delay && t.DueUtcTicks <= 0)
                t.DueUtcTicks = QueueTime.NowTicks(DateTimeOffset.UtcNow) + TimeSpan.FromMinutes(Math.Max(0, t.DelayMinutes)).Ticks;
            return t;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            closingEditor = true;
            base.OnClosing(e);
        }
    }

    sealed class ReportRangeWindow : Window
    {
        readonly DatePicker fromPicker, toPicker;
        readonly TextBlock rangeHint;
        public DateTime FromDate { get; private set; }
        public DateTime ToDate { get; private set; }

        internal static bool ValidateRange(DateTime? from, DateTime? to, out DateTime start, out DateTime end, out string error)
        {
            start = DateTime.MinValue;
            end = DateTime.MinValue;
            error = "";
            if (!from.HasValue || !to.HasValue) { error = "请选择开始日期和结束日期。"; return false; }
            start = from.Value.Date;
            end = to.Value.Date;
            if (start > end) { error = "开始日期不能晚于结束日期。"; return false; }
            return true;
        }

        public ReportRangeWindow(DateTime initialFrom, DateTime initialTo, bool dark)
        {
            FromDate = initialFrom.Date;
            ToDate = initialTo.Date;
            Title = "导出脱敏报告 · 选择日期范围";
            TaskUi.EnableCompatibleRendering(this);
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            SizeToContent = SizeToContent.Height;
            Width = 410;
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            FontSize = 13;
            TaskUi.ApplyPalette(this, dark);
            Background = Resources["Page"] as Brush;
            Foreground = Resources["Ink"] as Brush;

            var panel = new StackPanel { Margin = new Thickness(20) };
            panel.Children.Add(new TextBlock { Text = "导出脱敏运行报告", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            var hint = new TextBlock
            {
                Text = "按本地日期筛选当前任务的运行记录（含首尾两天）。报告仅含状态、统计与脱敏摘要，不含提示词、完整输出或凭据。",
                TextWrapping = TextWrapping.Wrap, LineHeight = 19, FontSize = 12, Margin = new Thickness(0, 0, 0, 14)
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(hint);

            var fromLabel = new TextBlock { Text = "开始日期", FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 3) };
            fromLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(fromLabel);
            fromPicker = new DatePicker { SelectedDate = FromDate, Margin = new Thickness(0, 0, 0, 10) };
            panel.Children.Add(fromPicker);

            var toLabel = new TextBlock { Text = "结束日期", FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 3) };
            toLabel.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(toLabel);
            toPicker = new DatePicker { SelectedDate = ToDate };
            panel.Children.Add(toPicker);

            rangeHint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
            rangeHint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            panel.Children.Add(rangeHint);
            fromPicker.SelectedDateChanged += delegate { UpdateRangeHint(); };
            toPicker.SelectedDateChanged += delegate { UpdateRangeHint(); };
            UpdateRangeHint();

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 78, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0) };
            var ok = new Button { Content = "选择保存位置…", IsDefault = true, MinWidth = 122, Padding = new Thickness(10, 5, 10, 5) };
            ok.Click += delegate { Accept(); };
            buttons.Children.Add(cancel);
            buttons.Children.Add(ok);
            panel.Children.Add(buttons);
            Content = panel;
        }

        void UpdateRangeHint()
        {
            DateTime start, end;
            string error;
            if (!ValidateRange(fromPicker.SelectedDate, toPicker.SelectedDate, out start, out end, out error))
            {
                rangeHint.Text = error;
                return;
            }
            FromDate = start;
            ToDate = end;
            rangeHint.Text = "将导出 " + start.ToString("yyyy-MM-dd") + " 至 " + end.ToString("yyyy-MM-dd") + " 的运行记录（本地日期）。";
        }

        void Accept()
        {
            DateTime start, end;
            string error;
            if (!ValidateRange(fromPicker.SelectedDate, toPicker.SelectedDate, out start, out end, out error))
            {
                MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            FromDate = start;
            ToDate = end;
            DialogResult = true;
        }
    }
}
