using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace ChatGPTQuota
{
    sealed partial class Widget
    {
        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        const uint SleepContinuous = 0x80000000, SleepSystemRequired = 0x00000001;
        QueueStore queueStore;
        QueueEngine queue;
        DispatcherTimer queueTimer;
        TaskCenterWindow taskCenterWindow;
        string widgetQueueSig = "";
        bool sleepHeld, exitConfirmed;

        void InitializeQueue()
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatGPTQuota", demo ? "demo-queue" : "");
            queueStore = new QueueStore(folder, demo);
            queueStore.CleanupRuns(DateTimeOffset.UtcNow);
            Func<IQueueGateway> factory = delegate
            {
                return demo ? (IQueueGateway)new DemoQueueGateway() : (IQueueGateway)new CodexQueueGateway(prefs.Cli ?? "", selectedCodex);
            };
            queue = new QueueEngine(queueStore, new SystemQueueClock(), factory, demo, false);
            queue.Changed += OnQueueChanged;
            queue.Notify += OnQueueNotify;
            queue.RequestQuotaRefresh += delegate { Dispatcher.BeginInvoke(new Action(delegate { if (!closing) RefreshSoon(); })); };
            // Seed after the demo quota sample exists, so demo tasks bind to the demo account scope.
            if (data != null) queue.ProvideQuota(data);
            if (demo) SeedDemoTasks();
            queueTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            queueTimer.Tick += delegate { QueueTick(); };
            queueTimer.Start();
            queue.Evaluate();
            UpdateSleepGuard();
        }

        void SeedDemoTasks()
        {
            if (queueStore == null || queueStore.Data.Tasks.Count > 0) return;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            long nowTicks = QueueTime.NowTicks(now);
            string cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (String.IsNullOrEmpty(cwd) || !Directory.Exists(cwd)) cwd = Path.GetTempPath();
            QuotaTargetView target = queue.GetTargetView();
            var first = new TaskItem
            {
                TaskId = "T-001", Name = "演示：把本周灵感整理成任务清单", Order = 0,
                Enabled = false, State = TaskStates.Draft, WaitingReason = "",
                Cwd = cwd, ThreadMode = "new", ThreadId = "", ThreadTitle = "", BaselineTurnId = "",
                Prompt = "请把下面三条灵感整理成可执行的步骤清单，并标注风险与验证方式：\r\n" +
                    "1. 给悬浮窗加一个任务中心入口\r\n2. 灵感可一键复制为提示词\r\n3. 为任务增加失败重试与人工复核\r\n" +
                    "这是演示模式，只会产生模拟结果。",
                Criteria = "输出三步以内的可执行清单，每一步给出验证方式；只读，不修改文件。",
                Acceptance = "review", Artifacts = new System.Collections.Generic.List<string>(),
                ReadOnly = true, WriteDirs = "",
                TriggerType = TriggerTypes.At, DueUtcTicks = nowTicks, DelayMinutes = 30,
                TimeZoneId = "", DailyTime = "02:40", LatestStartLocal = "", LatestStartUtcTicks = 0,
                DependsOn = "", DependsSinceTicks = 0, ReservePercent = 10, MaxRetries = 3,
                AutoContinue = false, MaxContinuations = 2,
                ScopeKey = target.ScopeKey, AccountLabel = target.AccountLabel, WorkspaceLabel = target.WorkspaceLabel, PlanLabel = target.PlanLabel,
                LastScheduleKey = "", CurrentRunId = "", CurrentScheduleKey = "",
                LastRunId = "", LastRunState = "", LastFinishedUtcTicks = 0, LastSuccessUtcTicks = 0, LastSummary = "", LastErrorCode = "",
                ReviewPending = false, CreatedUtcTicks = nowTicks, UpdatedUtcTicks = nowTicks
            };
            var second = new TaskItem
            {
                TaskId = "T-002", Name = "演示：等待额度恢复后复查项目说明", Order = 10,
                Enabled = true, State = TaskStates.Waiting, WaitingReason = "",
                Cwd = cwd, ThreadMode = "new", ThreadId = "", ThreadTitle = "", BaselineTurnId = "",
                Prompt = "请只读核对本项目的说明文档与当前已实现功能是否一致，列出差异与修改建议。不要修改任何文件。这是演示模式，只会产生模拟结果。",
                Criteria = "只读核对，不修改文件，给出差异清单与建议。",
                Acceptance = "review", Artifacts = new System.Collections.Generic.List<string>(),
                ReadOnly = true, WriteDirs = "",
                TriggerType = TriggerTypes.At, DueUtcTicks = nowTicks + TimeSpan.FromHours(3).Ticks, DelayMinutes = 30,
                TimeZoneId = "", DailyTime = "02:40", LatestStartLocal = "", LatestStartUtcTicks = 0,
                DependsOn = "", DependsSinceTicks = nowTicks, ReservePercent = 10, MaxRetries = 3,
                AutoContinue = false, MaxContinuations = 2,
                ScopeKey = target.ScopeKey, AccountLabel = target.AccountLabel, WorkspaceLabel = target.WorkspaceLabel, PlanLabel = target.PlanLabel,
                LastScheduleKey = "", CurrentRunId = "", CurrentScheduleKey = "",
                LastRunId = "", LastRunState = "", LastFinishedUtcTicks = 0, LastSuccessUtcTicks = 0, LastSummary = "", LastErrorCode = "",
                ReviewPending = false, CreatedUtcTicks = nowTicks, UpdatedUtcTicks = nowTicks
            };
            queueStore.Data.Tasks.Add(first);
            queueStore.Data.Tasks.Add(second);
            queueStore.Data.NextTaskNumber = 3;
            queueStore.Data.Revision++;
            queueStore.Save();
        }

        void QueueTick()
        {
            if (closing || queue == null) return;
            // Demo mode has no live quota fetcher; keep its simulated sample fresh so demo tasks can dispatch.
            if (demo && data != null && (DateTimeOffset.Now - data.Fetched).TotalSeconds > 20)
            {
                data.Fetched = DateTimeOffset.Now;
                queue.ProvideQuota(data);
            }
            if (queue.ShouldPoll()) queue.Evaluate();
            UpdateSleepGuard();
        }

        bool InNightWindow()
        {
            TimeSpan start = QueueTime.ParseClock(prefs.NightStart, new TimeSpan(23, 0, 0));
            TimeSpan end = QueueTime.ParseClock(prefs.NightEnd, new TimeSpan(7, 0, 0));
            TimeSpan now = DateTime.Now.TimeOfDay;
            if (start == end) return true;
            if (start < end) return now >= start && now < end;
            return now >= start || now < end;
        }

        // Hold ES_SYSTEM_REQUIRED only while the queue is authorised, unpaused, armed and inside
        // the user's night window. Display may still turn off. Never edits power plans.
        void UpdateSleepGuard()
        {
            if (demo || closing || queue == null || !prefs.PreventSleep)
            {
                ReleaseSleepGuard();
                return;
            }
            QueueSummaryInfo s = queue.GetSummary();
            bool activeUseful = !String.IsNullOrEmpty(s.ActiveTaskId) &&
                (s.ActiveState == RunStates.Submitting || s.ActiveState == RunStates.Running ||
                 s.ActiveState == RunStates.WaitingRetry || s.ActiveState == RunStates.WaitingRecovery);
            bool want = String.IsNullOrEmpty(s.Problem) && !s.Paused && !s.UserPaused && !s.SystemPause &&
                (activeUseful || s.Waiting > 0) && InNightWindow();
            if (want)
            {
                if (!sleepHeld)
                {
                    try { if (SetThreadExecutionState(SleepContinuous | SleepSystemRequired) != 0) sleepHeld = true; }
                    catch (Exception) { }
                }
            }
            else if (sleepHeld) ReleaseSleepGuard();
        }

        void ReleaseSleepGuard()
        {
            if (!sleepHeld) return;
            try { SetThreadExecutionState(SleepContinuous); }
            catch (Exception) { }
            sleepHeld = false;
        }

        void OpenTaskDraftFromIdea(string text, Window owner)
        {
            if (queue == null || closing || String.IsNullOrWhiteSpace(text)) return;
            string cwd = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (String.IsNullOrEmpty(cwd) || !System.IO.Directory.Exists(cwd)) cwd = System.IO.Path.GetTempPath();
            string heading = "";
            foreach (string raw in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (raw.Trim().Length > 0) { heading = raw.Trim(); break; }
            }
            var seed = new TaskItem
            {
                Prompt = text,
                Name = QueueTime.Truncate(String.IsNullOrEmpty(heading) ? "来自灵感的任务" : heading, 40),
                Cwd = cwd, ThreadMode = "new", State = TaskStates.Draft, Enabled = false,
                TriggerType = TriggerTypes.At, DueUtcTicks = 0, DelayMinutes = 30, DailyTime = "02:40",
                Acceptance = "review", ReadOnly = true, ReservePercent = 10, MaxRetries = 3,
                AutoContinue = false, MaxContinuations = 2
            };
            var editor = new TaskEditorWindow(queue, seed, demo, delegate { return TaskUi.IsDark(prefs.Theme); }, true);
            if (owner != null && owner.IsVisible) editor.Owner = owner;
            editor.ShowDialog();
            if (!String.IsNullOrEmpty(editor.SavedTaskId))
            {
                OpenTasks();
                if (taskCenterWindow != null) taskCenterWindow.SelectTask(editor.SavedTaskId);
            }
        }

        void OnQueueChanged()
        {
            if (closing) return;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (closing || queue == null) return;
                string sig = QueueWidgetSignature();
                if (sig != widgetQueueSig)
                {
                    widgetQueueSig = sig;
                    Render();
                    UpdateTray();
                }
                UpdateSleepGuard();
            }));
        }

        void OnQueueNotify(string title, string text)
        {
            if (closing || demo && String.IsNullOrEmpty(title)) return;
            Dispatcher.BeginInvoke(new Action(delegate
            {
                if (closing) return;
                try { tray.ShowBalloonTip(6500, title ?? "自动化任务", text ?? "", Forms.ToolTipIcon.Info); }
                catch (Exception) { }
            }));
        }

        string QueueWidgetSignature()
        {
            if (queue == null) return "";
            QueueSummaryInfo s = queue.GetSummary();
            return String.Join("|", new[] { s.Problem ?? "", s.Paused.ToString(), s.PauseReason ?? "", s.Running.ToString(), s.Waiting.ToString(),
                s.Attention.ToString(), s.Drafts.ToString(), s.TotalTasks.ToString(), s.ActiveTaskName ?? "", s.ActiveState ?? "", s.ActiveWaitingReason ?? "",
                s.CanStop.ToString(), s.HasNext.ToString(), s.HasNext ? s.Next.UtcTicks.ToString() : "", s.QueueMessage ?? "", QueueShortLine(s) });
        }

        string QueueShortLine(QueueSummaryInfo s)
        {
            return QueueOverview.Describe(s, queue.GetViews(), queue.GetTargetView(), DateTimeOffset.UtcNow);
        }

        TextBlock QueueOverviewLabel(string status, double size, Brush tone)
        {
            var label = Text(status, size, tone);
            label.TextWrapping = TextWrapping.Wrap;
            label.TextTrimming = TextTrimming.None;
            label.ToolTip = status;
            return label;
        }

        string QueueCountsText(QueueSummaryInfo s)
        {
            return "运行 " + s.Running + " · 等待 " + s.Waiting + " · 待人工处理 " + s.Attention + (s.Drafts > 0 ? " · 草稿 " + s.Drafts : "");
        }

        UIElement QueueCard()
        {
            if (queue == null) return new StackPanel();
            QueueSummaryInfo s = queue.GetSummary();
            var block = new StackPanel();
            var head = Row(Text("自动化任务", 12, foreground, true),
                Text(QueueCountsText(s), 11, s.Attention > 0 || s.Paused ? amber : subtle));
            head.ToolTip = "自动化任务中心：管理定时/额度恢复/连续任务";
            block.Children.Add(head);
            var status = QueueShortLine(s);
            block.Children.Add(QueueOverviewLabel(status, 11, s.Paused || s.Attention > 0 ? amber : subtle));

            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            if (s.TotalTasks > 0)
                actions.Children.Add(Button(s.UserPaused ? "恢复" : "暂停", s.UserPaused ? "恢复自动化任务队列" : "暂停全部自动化任务", delegate { ToggleQueuePause(); }));
            actions.Children.Add(Button("任务中心 ›", "打开自动化任务中心", OpenTasks));
            var foot = Row(Text("", 11, subtle), actions);
            foot.Margin = new Thickness(0, 3, 0, 0);
            block.Children.Add(foot);
            return new Border
            {
                BorderBrush = line_, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 7, 0, 0),
                Padding = new Thickness(0, 3, 0, 0), Child = block
            };
        }

        // Distinct field name helper to avoid clashing with local 'line' variables in widget code.
        Brush line_ { get { return line; } }

        UIElement QueueCompactLine()
        {
            if (queue == null) return new StackPanel();
            QueueSummaryInfo s = queue.GetSummary();
            string text = "自动化  运行 " + s.Running + " · 等待 " + s.Waiting + " · 待处理 " + s.Attention;
            var label = Text(text, 10.5, s.Attention > 0 || s.Paused ? amber : subtle);
            var block = new StackPanel();
            block.Children.Add(Row(label, Button("任务中心 ›", "打开自动化任务中心", OpenTasks)));
            block.Children.Add(QueueOverviewLabel(QueueShortLine(s), 10.5, s.Paused || s.Attention > 0 ? amber : subtle));
            return new Border
            {
                BorderBrush = line, BorderThickness = new Thickness(0, 1, 0, 0), Margin = new Thickness(0, 5, 0, 0), Padding = new Thickness(0, 3, 0, 0),
                Child = block
            };
        }

        void ToggleQueuePause()
        {
            if (queue == null) return;
            QueueSummaryInfo s = queue.GetSummary();
            bool pause = !s.UserPaused;
            string error;
            if (!queue.SetPaused(pause, out error)) MessageBox.Show(this, error, "自动化任务", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        void OpenTasks()
        {
            if (closing || queue == null) return;
            if (taskCenterWindow == null)
            {
                taskCenterWindow = new TaskCenterWindow(queue, demo,
                    delegate { return TaskUi.IsDark(prefs.Theme); },
                    delegate { RefreshSoon(); }, queueStore.Folder);
                taskCenterWindow.Closed += delegate { taskCenterWindow = null; widgetQueueSig = ""; };
                taskCenterWindow.Show();
                taskCenterWindow.Activate();
            }
            else
            {
                if (taskCenterWindow.WindowState == WindowState.Minimized) taskCenterWindow.WindowState = WindowState.Normal;
                taskCenterWindow.RequestRefreshView();
                taskCenterWindow.Activate();
            }
        }

        void StopQueueFeatures()
        {
            ReleaseSleepGuard();
            exitConfirmed = true;
            if (queueTimer != null) queueTimer.Stop();
            if (taskCenterWindow != null)
            {
                try { taskCenterWindow.Close(); } catch (Exception) { }
                taskCenterWindow = null;
            }
            if (queue != null)
            {
                queue.Changed -= OnQueueChanged;
                queue.Notify -= OnQueueNotify;
                try { queue.Shutdown(); } catch (Exception) { }
                queue = null;
            }
        }
    }

    // Projection only: read the engine's cloned snapshots without changing its gates or ordering.
    static class QueueOverview
    {
        static string At(DateTimeOffset v) { return v.ToLocalTime().ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture); }
        static string Reason(QueueTaskView v) { return String.IsNullOrWhiteSpace(v.WaitingReason) ? v.DisplayState : v.WaitingReason; }
        internal static QueueTaskView Candidate(IEnumerable<QueueTaskView> views)
        {
            return views.Where(v => v != null && v.Task != null && v.Task.Enabled && v.Task.State == TaskStates.Waiting && !v.IsActive)
                .OrderByDescending(v => v.CanStartNow).ThenBy(v => v.Task.Order).ThenBy(v => v.Task.TaskId).FirstOrDefault();
        }
        internal static string Recovery(QueueTaskView v, QuotaTargetView target, DateTimeOffset now)
        {
            if (v == null || v.Task == null) return "";
            bool activeRecovery = v.IsActive && v.ActiveRun != null && v.ActiveRun.State == RunStates.WaitingRecovery;
            string why = Reason(v) ?? "";
            bool lowGate = why.Contains("预留线") || why.Contains("等待确认") && why.Contains("重置");
            bool recoveryTrigger = v.Task.TriggerType == TriggerTypes.Recovery && !v.IsActive && (why.Contains("额度") || why.Contains("重置"));
            if (!activeRecovery && !lowGate && !recoveryTrigger) return "";
            if (target == null || !target.HasSample || String.IsNullOrEmpty(target.ScopeKey) || String.IsNullOrEmpty(v.Task.ScopeKey) || target.ScopeKey != v.Task.ScopeKey)
                return "额度恢复：待核对账号或样本";
            long age = now.UtcTicks - target.FetchedUtcTicks;
            if (target.FetchedUtcTicks <= 0 || age < 0 || age > TimeSpan.FromSeconds(60).Ticks)
                return "额度恢复：等待最新样本，旧数据不作预估";
            if (target.Windows == null || target.Windows.Count == 0 || target.Windows.Any(w => w == null || !w.Remaining.HasValue) ||
                target.Windows.GroupBy(w => w.Minutes).Any(g => g.Count() != 1))
                return "额度恢复：周期数据不全，无法预估";
            var resets = new List<DateTimeOffset>();
            bool uncertain = false;
            foreach (WindowLimit w in target.Windows)
            {
                if (w.Reset.HasValue && w.Reset.Value <= now) uncertain = true;
                if (w.Remaining.Value > v.Task.ReservePercent) continue;
                if (!w.Reset.HasValue || w.Reset.Value <= now) uncertain = true;
                else resets.Add(w.Reset.Value);
            }
            int minutes = activeRecovery ? v.ActiveRun.RecoveryWindowMinutes : (recoveryTrigger ? v.Task.RecoveryWindowMinutes : 0);
            long bookedTicks = activeRecovery ? v.ActiveRun.RecoveryResetTicks : (recoveryTrigger ? v.Task.RecoveryResetUtcTicks : 0);
            if (minutes > 0)
            {
                if (target.Windows.Count(w => w.Minutes == minutes) != 1) uncertain = true;
                if (bookedTicks > now.UtcTicks && bookedTicks <= DateTimeOffset.MaxValue.UtcTicks)
                    resets.Add(new DateTimeOffset(bookedTicks, TimeSpan.Zero));
                else if (bookedTicks > 0) uncertain = true;
            }
            if (uncertain || resets.Count == 0) return "额度恢复：等待服务端确认，暂不能确定时间";
            return "预计额度重置：" + At(resets.Max()) + "（届时复查，不保证开跑）";
        }
        internal static string Describe(QueueSummaryInfo summary, IEnumerable<QueueTaskView> views, QuotaTargetView target, DateTimeOffset now)
        {
            var rows = views.ToList();
            var active = rows.FirstOrDefault(v => v.IsActive);
            var next = Candidate(rows);
            var lines = new List<string>();
            if (!String.IsNullOrEmpty(summary.Problem)) lines.Add("队列异常：" + summary.Problem);
            else if (summary.Paused) lines.Add("队列暂停：" + (String.IsNullOrEmpty(summary.PauseReason) ? "等待恢复" : summary.PauseReason));
            if (!String.IsNullOrEmpty(summary.ActiveTaskId))
            {
                lines.Add("当前：" + summary.ActiveTaskName + " · " + QueueModel.StateLabel(summary.ActiveState));
                string reason = active == null ? summary.ActiveWaitingReason : Reason(active);
                if (!String.IsNullOrWhiteSpace(reason)) lines.Add("状态：" + reason);
                string recovery = Recovery(active, target, now);
                if (recovery.Length > 0) lines.Add(recovery);
                if (active != null && active.HasNext) lines.Add("当前复查：" + At(active.Next));
            }
            else lines.Add("当前：无运行任务");
            if (next != null)
            {
                lines.Add("下一候选：" + (String.IsNullOrWhiteSpace(next.Task.Name) ? next.Task.TaskId : next.Task.Name) + "（满足条件才执行）");
                if (!String.IsNullOrWhiteSpace(Reason(next))) lines.Add("等待：" + Reason(next));
                string recovery = Recovery(next, target, now);
                if (recovery.Length > 0) lines.Add(recovery);
                if (next.HasNext) lines.Add("候选复查：" + At(next.Next));
            }
            else lines.Add(summary.Attention > 0 ? "下一候选：无 · 有任务待人工处理" : "下一候选：无");
            return String.Join("\n", lines);
        }
    }
}
