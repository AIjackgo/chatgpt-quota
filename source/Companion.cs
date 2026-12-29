using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace ChatGPTQuota
{
    public sealed class RecoveryReminder
    {
        public string Scope;
        public int Minutes;
        public long ResetUtcTicks;
        public double Remaining;

        internal bool IsConfirmed(WindowLimit window, DateTimeOffset fetched)
        {
            return fetched.UtcDateTime.Ticks >= ResetUtcTicks && window.Remaining > Remaining &&
                (window.Reset.HasValue ? window.Reset > fetched : window.Used == 0);
        }
    }

    static class PetWalk
    {
        // All coordinates are physical screen pixels, including on monitors left of the primary one.
        public static Drawing.Point Target(Drawing.Rectangle cat, Drawing.Rectangle area,
            Drawing.Point mouse, double scale, bool free, Random random)
        {
            if (area.Width < cat.Width || area.Height < cat.Height || cat.Contains(mouse)) return cat.Location;
            int gap = (int)Math.Round(16 * scale);
            int right = area.Right - cat.Width, bottom = area.Bottom - cat.Height;
            int x = Math.Max(area.Left, Math.Min(right, mouse.X - cat.Width / 2));
            int y = free ? Math.Max(area.Top, Math.Min(bottom, mouse.Y + gap)) : cat.Top;
            int minX = area.Left, maxX = right;

            // Keep the entire window off the pointer, including its transparent margins.
            if (mouse.Y >= Math.Min(cat.Top, y) && mouse.Y < Math.Max(cat.Top, y) + cat.Height)
            {
                int leftOfMouse = mouse.X - gap - cat.Width, rightOfMouse = mouse.X + gap;
                bool onLeft = cat.Right <= mouse.X;
                if (!onLeft && cat.Left <= mouse.X)
                {
                    // Directly above the pointer. Step sideways before descending past it.
                    onLeft = leftOfMouse >= area.Left && (rightOfMouse > right || cat.Left - leftOfMouse <= rightOfMouse - cat.Left);
                    y = cat.Top;
                }
                if (onLeft) maxX = Math.Max(area.Left, leftOfMouse);
                else minX = Math.Min(right, rightOfMouse);
                x = onLeft ? maxX : minX;
            }

            // Approach the pointer first. Once there, alternate short excursions and returns.
            if (Math.Abs(cat.Left - x) < 20 * scale && Math.Abs(cat.Top - y) < 20 * scale)
            {
                int stride = (int)Math.Round(random.Next(48, 97) * scale) * (random.Next(2) == 0 ? -1 : 1);
                if (x + stride < minX || x + stride > maxX) stride = -stride;
                x = Math.Max(minX, Math.Min(maxX, x + stride));
                if (free && y > mouse.Y) y = Math.Min(bottom, y + (int)Math.Round(random.Next(32) * scale));
            }
            return new Drawing.Point(x, y);
        }
    }

    sealed partial class Widget
    {
        sealed class RecoveryChoice
        {
            public readonly string Label;
            public readonly Action Action;
            public RecoveryChoice(string label, Action action = null) { Label = label; Action = action; }
        }

        static IEnumerable<WindowLimit> UniqueWindows(QuotaData sample)
        {
            return sample.Primary.Windows.GroupBy(w => w.Minutes).Where(g => g.Count() == 1).Select(g => g.First());
        }

        IEnumerable<RecoveryChoice> RecoveryChoices()
        {
            var requests = prefs.RecoveryReminders;
            var scope = data == null ? null : UsageHistory.ScopeKey(data);
            bool canAdd = false;
            if (scope != null)
            {
                foreach (var window in UniqueWindows(data))
                {
                    var existing = requests.Find(r => r.Scope == scope && r.Minutes == window.Minutes);
                    if (existing != null)
                        yield return new RecoveryChoice("取消 " + window.Label + " 恢复提醒", () => RemoveReminder(existing));
                    else if (!loading && error == null && window.Remaining <= 20 && window.Reset.HasValue)
                    {
                        canAdd = true;
                        var request = new RecoveryReminder { Scope = scope, Minutes = window.Minutes,
                            ResetUtcTicks = window.Reset.Value.UtcDateTime.Ticks, Remaining = window.Remaining.Value };
                        yield return new RecoveryChoice(window.Label + " · 恢复后提醒我", () => AddReminder(request));
                    }
                }
            }
            if (requests.Count > 0)
                yield return new RecoveryChoice("取消全部恢复提醒（" + requests.Count + "）", () => RemoveReminder(null));
            else if (!canAdd)
                yield return new RecoveryChoice("剩余 20% 或更低时可预约");
        }

        bool HasRecoveryReminder(WindowLimit window)
        {
            if (prefs.RecoveryReminders.Count == 0 || data == null) return false;
            string scope = UsageHistory.ScopeKey(data);
            return prefs.RecoveryReminders.Any(r => r.Minutes == window.Minutes && r.Scope == scope);
        }

        void AddReminder(RecoveryReminder request)
        {
            if (data == null || UsageHistory.ScopeKey(data) != request.Scope) return;
            var updated = prefs.RecoveryReminders.Where(r => r.Scope != request.Scope || r.Minutes != request.Minutes).ToList();
            updated.Add(request);
            if (!SaveReminders(updated)) return;
            ScheduleRecoveryCheck();
            Render();
        }

        void RemoveReminder(RecoveryReminder request)
        {
            var updated = request == null ? new List<RecoveryReminder>() : prefs.RecoveryReminders.Where(r => r != request).ToList();
            if (!SaveReminders(updated)) return;
            Render();
        }

        bool SaveReminders(List<RecoveryReminder> updated)
        {
            var previous = prefs.RecoveryReminders;
            prefs.RecoveryReminders = updated;
            if (Save()) return true;
            prefs.RecoveryReminders = previous;
            MessageBox.Show("无法保存提醒设置。请检查程序设置目录的访问权限。", "额度恢复提醒");
            return false;
        }

        void ScheduleRecoveryCheck()
        {
            if (demo || data == null || failures > 0) return;
            var scope = UsageHistory.ScopeKey(data);
            var now = DateTimeOffset.UtcNow;
            var minutes = UniqueWindows(data).Select(w => w.Minutes).ToArray();
            foreach (var request in prefs.RecoveryReminders.Where(r => r.Scope == scope && minutes.Contains(r.Minutes)))
            {
                long target = request.ResetUtcTicks;
                // Keep polling when the service still reports the old limit after reset.
                if (target <= data.Fetched.UtcDateTime.Ticks)
                    target = data.Fetched.AddMinutes(1).UtcDateTime.Ticks;
                if (target < nextRead.UtcDateTime.Ticks)
                    nextRead = target <= now.UtcDateTime.Ticks ? now : new DateTimeOffset(target, TimeSpan.Zero);
            }
        }

        void CheckRecovery(QuotaData previous)
        {
            var scope = UsageHistory.ScopeKey(data);
            if (scope == null) return;
            var notices = new List<string>();
            bool recovered = false;
            var earlier = previous != null && UsageHistory.ScopeKey(previous) == scope
                ? UniqueWindows(previous).ToArray() : new WindowLimit[0];
            foreach (var window in UniqueWindows(data))
            {
                var request = prefs.RecoveryReminders.Find(r => r.Scope == scope && r.Minutes == window.Minutes);
                if (request != null && request.IsConfirmed(window, data.Fetched))
                {
                    prefs.RecoveryReminders.Remove(request);
                    notices.Add(window.Label + "剩余 " + WindowLimit.Percent(window.Remaining));
                    recovered = true;
                }
                var old = earlier.FirstOrDefault(w => w.Minutes == window.Minutes);
                if (old != null && old.Reset.HasValue && old.Remaining.HasValue)
                {
                    var cycle = new RecoveryReminder { ResetUtcTicks = old.Reset.Value.UtcDateTime.Ticks,
                        Remaining = old.Remaining.Value };
                    recovered |= cycle.IsConfirmed(window, data.Fetched);
                }
            }
            if (notices.Count > 0) RecordRecoveryNotice(scope, notices);
            if (recovered && !ReminderPolicy.IsQuiet(prefs, DateTimeOffset.Now))
                BeginPetDance();
        }

        void PreviewRecovery(bool restore)
        {
            if (data.Primary.Windows[0].Remaining > 20)
                data.Primary.Windows[0].Used = 95;
            if (restore)
            {
                var previous = data;
                var first = previous.Primary.Windows[0];
                var fetched = first.Reset.Value.AddSeconds(1);
                var bucket = new QuotaBucket { Id = previous.Primary.Id };
                bucket.Windows.Add(new WindowLimit { Minutes = first.Minutes, Used = 8, Reset = fetched.AddMinutes(first.Minutes) });
                var second = previous.Primary.Windows[1];
                bucket.Windows.Add(new WindowLimit { Minutes = second.Minutes, Used = second.Used, Reset = second.Reset });
                data = new QuotaData { Account = account, Primary = bucket, Extras = previous.Extras,
                    Fetched = fetched, LatencyMs = previous.LatencyMs };
                CheckRecovery(previous);
            }
            else StopPetDance();
            Render();
        }

        DispatcherTimer danceTimer;
        bool petDancing;
        MenuItem petDanceCommand;
        FrameworkElement desktopCat;
        PetPose renderedPose;
        bool renderedMotion, renderedFacingRight, facingRight;
        DispatcherTimer roamDelay, walkTimer;
        readonly Stopwatch walkTime = new Stopwatch();
        Drawing.Rectangle walkStart;
        Drawing.Point walkTo, walkMouse;
        double walkSeconds, nextMouseCheck;
        readonly Random petRandom = new Random();

        void TogglePet()
        {
            prefs.PetMode = !prefs.PetMode;
            pinned = detail = false;
            Save();
            RestoreModePosition();
        }

        void RestoreModePosition()
        {
            Render();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate {
                if (!closing && IsVisible) PlaceInitial();
            }));
        }

        PetPose CurrentPetPose()
        {
            var current = data == null ? Enumerable.Empty<WindowLimit>() : data.Primary.Windows.Where(w => !w.AwaitingReset && w.Remaining.HasValue);
            if (error != null || !current.Any() || data.Primary.Windows.Any(w => w.AwaitingReset)) return PetPose.Waiting;
            return current.Any(w => w.Remaining <= 20) ? PetPose.Sleeping : PetPose.Awake;
        }

        void RequestPetDance()
        {
            Reveal();
            if (!DesktopPet) TogglePet();
            BeginPetDance();
            RenderPet();
        }

        void TogglePetDance()
        {
            if (petDancing) StopPetDance();
            else BeginPetDance();
            RenderPet();
        }

        void BeginPetDance()
        {
            if (!DesktopPet || !IsVisible || !SystemParameters.ClientAreaAnimation || petDancing) return;
            petDancing = true;
            StopPetWalk();
            if (danceTimer == null)
            {
                danceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(PetScene.DanceSeconds) };
                danceTimer.Tick += delegate {
                    StopPetDance();
                    if (DesktopPet && IsVisible && !closing) RenderPet();
                };
            }
            danceTimer.Start();
        }

        void StopPetDance()
        {
            petDancing = false;
            if (danceTimer != null) danceTimer.Stop();
        }

        void RenderPet()
        {
            Width = PetScene.Size;
            var pose = CurrentPetPose();
            bool motion = IsVisible && SystemParameters.ClientAreaAnimation;
            if (!motion) StopPetDance();
            if (petDanceCommand != null)
                petDanceCommand.Header = petDancing ? "停止跳舞" : "让小猫跳舞";
            if (petDancing) pose = PetPose.Dancing;
            if (pose != PetPose.Awake || !motion || !prefs.PetRoaming || prefs.Locked) StopPetWalk();
            if (walkTime.IsRunning) pose = PetPose.Walking;
            if (desktopCat == null || renderedPose != pose || renderedMotion != motion || renderedFacingRight != facingRight)
            {
                desktopCat = PetScene.Create(pose, motion, facingRight);
                AutomationProperties.SetName(desktopCat, "额度小宠物");
                BindWindowPointer(desktopCat, true);
                desktopCat.MouseRightButtonUp += delegate(object sender, MouseButtonEventArgs e) {
                    e.Handled = true;
                    OpenMenu();
                };
                Content = desktopCat;
                renderedPose = pose;
                renderedMotion = motion;
                renderedFacingRight = facingRight;
            }
            var summary = data == null ? Status() : String.Join("\n", data.Primary.Windows.Select(w =>
                w.Label + "剩余 " + WindowLimit.Percent(w.AwaitingReset ? null : w.Remaining) + " · " + ResetLabel(w)));
            if (petCard != null && petCard.IsOpen) FillPetCard();
            AutomationProperties.SetHelpText(desktopCat, summary);
            UpdatePetRoaming();
        }

        Popup petCard;
        Border petCardFrame;
        DispatcherTimer petLeaveDelay;
        bool petCardPinned, petCardExpanded, petClickPending;

        void ShowPetCard()
        {
            if (!DesktopPet || !IsVisible || closing) return;
            if (petCard == null)
            {
                petCardFrame = new Border { CornerRadius = new CornerRadius(14),
                    BorderThickness = new Thickness(1), Padding = new Thickness(13, 9, 13, 9) };
                petCard = new Popup { PlacementTarget = this, Placement = PlacementMode.Custom,
                    CustomPopupPlacementCallback = PetCardPlacements, AllowsTransparency = true,
                    StaysOpen = true, Child = petCardFrame };
                petLeaveDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(280) };
                petLeaveDelay.Tick += delegate {
                    petLeaveDelay.Stop();
                    if (!petCardPinned && !IsMouseOver && !petCardFrame.IsMouseOver) ClosePetCard();
                };
                petCardFrame.MouseEnter += delegate { petLeaveDelay.Stop(); };
                petCardFrame.MouseLeave += delegate { DelayPetCardDismiss(); };
                petCardFrame.MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
                    if (e.ClickCount != 2) return;
                    petCardPinned = true;
                    petCardExpanded = !petCardExpanded;
                    FillPetCard();
                    e.Handled = true;
                };
            }
            petLeaveDelay.Stop();
            bool walking = walkTime.IsRunning;
            StopPetWalk();
            if (roamDelay != null) roamDelay.Stop();
            FillPetCard();
            petCard.IsOpen = true;
            if (walking) RenderPet();
        }

        static CustomPopupPlacement[] PetCardPlacements(Size popup, Size cat, Point offset)
        {
            double center = (cat.Width - popup.Width) / 2;
            return new[] {
                new CustomPopupPlacement(new Point(center, -popup.Height - 3), PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(new Point(center, cat.Height + 3), PopupPrimaryAxis.Horizontal)
            };
        }

        void PositionPetCard()
        {
            if (petCard == null || !petCard.IsOpen) return;
            // WPF positions a Popup on open, but moving the owner need not invalidate placement.
            petCard.HorizontalOffset = petCard.HorizontalOffset == 0 ? 0.01 : 0;
        }

        void DelayPetCardDismiss()
        {
            if (petLeaveDelay == null || petCardPinned || !petCard.IsOpen) return;
            petLeaveDelay.Stop();
            petLeaveDelay.Start();
        }

        void ClosePetCard()
        {
            if (petLeaveDelay != null) petLeaveDelay.Stop();
            if (petCard != null) petCard.IsOpen = false;
            petCardPinned = petCardExpanded = false;
            if (IsVisible && DesktopPet && !closing) UpdatePetRoaming();
        }

        void FillPetCard()
        {
            petCardFrame.Width = petCardExpanded ? 264 : 192;
            petCardFrame.Background = surface;
            petCardFrame.BorderBrush = line;
            var rows = new StackPanel();
            rows.Children.Add(Row(Text("额度剩余", 13, foreground, true),
                Text(petCardPinned ? "已固定" : "预览", 10, subtle)));
            if (data != null)
                foreach (var window in data.Primary.Windows)
                {
                    double? value = window.AwaitingReset ? null : window.Remaining;
                    var tone = error != null || !value.HasValue ? subtle : value <= 5 ? red : value <= 20 ? amber : green;
                    var row = Row(Text(window.ShortLabel, 12, foreground),
                        Text(WindowLimit.Percent(window.AwaitingReset ? null : window.Remaining), petCardExpanded ? 21 : 16, tone, true));
                    row.Margin = new Thickness(0, 4, 0, 0);
                    rows.Children.Add(row);
                    if (value.HasValue)
                    {
                        var track = new Grid { Height = 3, Margin = new Thickness(0, 2, 0, 3) };
                        double fraction = Math.Max(0, Math.Min(100, value.Value));
                        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fraction, GridUnitType.Star) });
                        track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - fraction, GridUnitType.Star) });
                        var rail = new Border { Background = line, CornerRadius = new CornerRadius(2) };
                        Grid.SetColumnSpan(rail, 2);
                        track.Children.Add(rail);
                        track.Children.Add(new Border { Background = tone, CornerRadius = new CornerRadius(2) });
                        rows.Children.Add(track);
                    }
                    rows.Children.Add(Text(petCardExpanded ? ResetLabel(window) : CompactReset(window), 10, subtle));
                }
            rows.Children.Add(Text(Status(), 10, error != null ? amber : subtle));
            if (petCardExpanded) rows.Children.Add(Text("双击收起  ·  点小猫取消固定", 10, subtle));
            petCardFrame.Child = rows;
        }

        bool CanPetRoam()
        {
            return !closing && IsVisible && DesktopPet && !petDancing && (petCard == null || !petCard.IsOpen) && prefs.PetRoaming && !prefs.Locked &&
                SystemParameters.ClientAreaAnimation && CurrentPetPose() == PetPose.Awake;
        }

        void TogglePetRoaming()
        {
            prefs.PetRoaming = !prefs.PetRoaming;
            Save();
            RenderPet();
        }

        void TogglePetFreeWalk()
        {
            StopPetWalk();
            prefs.PetFreeWalk = !prefs.PetFreeWalk;
            Save();
            RenderPet();
        }

        void UpdatePetRoaming()
        {
            if (!CanPetRoam())
            {
                if (roamDelay != null) roamDelay.Stop();
                if (walkTime.IsRunning) { StopPetWalk(); RenderPet(); }
                return;
            }
            if (walkTime.IsRunning) return;
            if (roamDelay == null)
            {
                roamDelay = new DispatcherTimer(DispatcherPriority.Background);
                roamDelay.Tick += delegate { roamDelay.Stop(); StartPetWalk(); };
            }
            if (!roamDelay.IsEnabled)
            {
                roamDelay.Interval = TimeSpan.FromSeconds(demo ? 2.5 : petRandom.Next(3, 7));
                roamDelay.Start();
            }
        }

        bool CanWalkNow()
        {
            return CanPetRoam() && !IsMouseOver && !dragOrigin.HasValue && (ContextMenu == null || !ContextMenu.IsOpen);
        }

        void StartPetWalk()
        {
            NativeRect r;
            if (!CanWalkNow() || !GetWindowRect(Handle, out r))
            {
                FinishPetWalk();
                return;
            }
            var area = Forms.Screen.FromHandle(Handle).WorkingArea;
            walkStart = Drawing.Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            walkMouse = Forms.Cursor.Position;
            walkTo = PetWalk.Target(walkStart, area, walkMouse, Scale, prefs.PetFreeWalk, petRandom);
            double dx = walkTo.X - walkStart.X, dy = walkTo.Y - walkStart.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (distance < 8 * Scale)
            {
                FinishPetWalk();
                return;
            }
            if (dx != 0) facingRight = dx > 0;
            walkSeconds = distance / (62 * Scale);
            nextMouseCheck = 1.2;
            if (walkTimer == null)
            {
                walkTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(32) };
                walkTimer.Tick += delegate { AdvancePetWalk(); };
            }
            walkTime.Restart();
            RenderPet();
            walkTimer.Start();
        }

        void AdvancePetWalk()
        {
            if (!CanWalkNow())
            {
                FinishPetWalk();
                return;
            }
            double elapsed = walkTime.Elapsed.TotalSeconds;
            var mouse = Forms.Cursor.Position;
            if (elapsed >= nextMouseCheck)
            {
                nextMouseCheck = elapsed + 1.2;
                if (Math.Abs(mouse.X - walkMouse.X) > 72 * Scale ||
                    (prefs.PetFreeWalk && Math.Abs(mouse.Y - walkMouse.Y) > 72 * Scale))
                {
                    StartPetWalk();
                    return;
                }
            }
            double fraction = Math.Min(1, elapsed / walkSeconds);
            var next = walkStart;
            next.X += (int)Math.Round((walkTo.X - walkStart.X) * fraction);
            next.Y += (int)Math.Round((walkTo.Y - walkStart.Y) * fraction);
            // The pointer may have moved into our route since the last direction check.
            if (!next.Contains(mouse)) Move(next.X, next.Y);
            else { FinishPetWalk(); return; }
            if (fraction >= 1) FinishPetWalk();
        }

        void FinishPetWalk()
        {
            StopPetWalk();
            if (!closing && IsVisible && DesktopPet) RenderPet();
        }

        void StopPetWalk()
        {
            walkTime.Reset();
            if (walkTimer != null) walkTimer.Stop();
        }

        void PauseDesktopPet()
        {
            StopPetDance();
            ClosePetCard();
            petClickPending = false;
            StopPetWalk();
            if (roamDelay != null) roamDelay.Stop();
            if (desktopCat == null) return;
            if (Content == desktopCat) Content = null;
            desktopCat = null;
        }

        const int IdeasHotkeyId = 1, HotkeyMessage = 0x0312;
        const uint AltControlShiftNoRepeat = 0x4007, KeyJ = 0x4A;
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
        HwndSource hotkeySource;
        bool hotkeyRegistered;
        IdeasWindow ideasWindow;
        IdeasStore ideasStore;

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            if (demo) return;
            hotkeySource = HwndSource.FromHwnd(Handle);
            hotkeySource.AddHook(HandleHotkey);
            UpdateIdeasHotkey();
        }

        IntPtr HandleHotkey(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message == HotkeyMessage && wParam.ToInt32() == IdeasHotkeyId)
            {
                handled = true;
                Dispatcher.BeginInvoke(new Action(OpenIdeas));
            }
            return IntPtr.Zero;
        }

        void ToggleIdeasHotkey()
        {
            prefs.IdeasHotkey = !prefs.IdeasHotkey;
            Save();
            UpdateIdeasHotkey();
            if (prefs.IdeasHotkey && !hotkeyRegistered)
                MessageBox.Show("无法注册 Ctrl+Alt+Shift+J。仍可从悬浮窗或托盘打开灵感暂存。", "灵感暂存");
            Render();
        }

        void UpdateIdeasHotkey()
        {
            if (hotkeySource == null || hotkeySource.IsDisposed) return;
            if (hotkeyRegistered && !prefs.IdeasHotkey)
            {
                UnregisterHotKey(Handle, IdeasHotkeyId);
                hotkeyRegistered = false;
            }
            else if (!hotkeyRegistered && prefs.IdeasHotkey)
                hotkeyRegistered = RegisterHotKey(Handle, IdeasHotkeyId, AltControlShiftNoRepeat, KeyJ);
        }

        void OpenIdeas()
        {
            if (closing) return;
            if (ideasWindow == null)
            {
                if (ideasStore == null) ideasStore = new IdeasStore(demo);
                string shortcut = demo ? "演示记录仅保留在本次运行" : hotkeyRegistered ? "全局快捷键 Ctrl+Alt+Shift+J" :
                    prefs.IdeasHotkey ? "全局快捷键未能注册，可从托盘打开" : "可从托盘打开";
                ideasWindow = new IdeasWindow(ideasStore, shortcut, demo, prefs, delegate(string text) { OpenTaskDraftFromIdea(text, ideasWindow); });
                Theme();
                ideasWindow.Closed += delegate { ideasWindow = null; Save(); };
                ideasWindow.Show();
            }
            ideasWindow.FocusDraft();
        }

        void StopCompanionFeatures()
        {
            PauseDesktopPet();
            if (hotkeySource == null || hotkeySource.IsDisposed) return;
            if (hotkeyRegistered) UnregisterHotKey(hotkeySource.Handle, IdeasHotkeyId);
            hotkeySource.RemoveHook(HandleHotkey);
        }
    }
}

