using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Input;

namespace ChatGPTQuota
{
    public sealed class Idea
    {
        public string Text;

        // Properties for the list are excluded from the legacy JSON format.
        [ScriptIgnore]
        public string Heading { get { return Text.TrimStart().Split(new[] { '\r', '\n' }, 2)[0]; } }
        [ScriptIgnore]
        public string Detail
        {
            get
            {
                string[] lines = Text.TrimStart().Split(new[] { '\r', '\n' }, 2);
                string next = lines.Length > 1 ? lines[1].TrimStart().Split(new[] { '\r', '\n' }, 2)[0] : "";
                return next.Length > 0 ? next : Text.Length + " 字符";
            }
        }
        public override string ToString() { return Heading; }
    }
    sealed class IdeasStore
    {
        public const int MaxIdeas = 250, MaxTextLength = 16000;
        static readonly string FilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatGPTQuota", "ideas.json");
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 8000000 };
        readonly bool demo;
        public List<Idea> Entries { get; private set; }
        public bool CanSave { get; private set; }

        public IdeasStore(bool demo)
        {
            this.demo = demo;
            Entries = new List<Idea>();
            CanSave = true;
            if (demo) return;
            try
            {
                var entries = json.Deserialize<List<Idea>>(File.ReadAllText(FilePath));
                if (entries == null || entries.Any(i => i == null || String.IsNullOrWhiteSpace(i.Text)))
                    CanSave = false;
                else Entries = entries;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { CanSave = false; }
            catch (UnauthorizedAccessException) { CanSave = false; }
            catch (ArgumentException) { CanSave = false; }
            catch (InvalidOperationException) { CanSave = false; }
        }

        public bool Save(List<Idea> entries)
        {
            if (!CanSave) return false;
            try
            {
                if (!demo)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    string temp = FilePath + ".tmp";
                    File.WriteAllText(temp, json.Serialize(entries));
                    if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
                    else File.Move(temp, FilePath);
                }
                Entries = entries;
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (InvalidOperationException) { return false; }
        }
    }


    sealed class IdeasWindow : Window
    {
        readonly IdeasStore store;
        readonly Preferences prefs;
        readonly bool demo;
        readonly Grid root;
        readonly TextBox draft, search;
        readonly ListBox list;
        readonly Button save, remove, copy, focusMode, addToQueueButton, moreButton;
        readonly TextBlock status;
        readonly Action<string> addToQueue;
        Idea current;
        string original = "";
        bool syncing, focused, showNarrowList, canQueue;
        bool? appliedDark;
        bool appliedContrast;
        bool Dirty { get { return draft.Text != original; } }

        T Part<T>(string name) where T : FrameworkElement { return (T)root.FindName(name); }
        TextBlock LabelPart(string name) { return Part<TextBlock>(name); }
        Button Bind(string name, Action command)
        {
            var button = Part<Button>(name);
            button.Click += delegate { command(); };
            return button;
        }
        void Visible(string name, bool visible)
        {
            Part<FrameworkElement>(name).Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        public IdeasWindow(IdeasStore store, string shortcut, bool demo, Preferences prefs) : this(store, shortcut, demo, prefs, null) { }

        public IdeasWindow(IdeasStore store, string shortcut, bool demo, Preferences prefs, Action<string> addToQueue)
        {
            this.store = store;
            this.prefs = prefs;
            this.demo = demo;
            this.addToQueue = addToQueue;
            Title = demo ? "灵感暂存 · 演示" : "灵感暂存";
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Rect work = SystemParameters.WorkArea;
            MinWidth = Math.Min(420, work.Width);
            MinHeight = Math.Min(400, work.Height);
            Width = Math.Min(prefs.IdeasWidth > 0 ? prefs.IdeasWidth : 1060, work.Width * .96);
            Height = Math.Min(prefs.IdeasHeight > 0 ? prefs.IdeasHeight : 720, work.Height * .94);
            if (prefs.IdeasMaximized) WindowState = WindowState.Maximized;
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            FontSize = 14;
            UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            using (var stream = typeof(IdeasWindow).Assembly.GetManifestResourceStream("ChatGPTQuota.Ideas.xaml"))
                root = (Grid)XamlReader.Load(stream);
            Content = root;
            ApplyTheme(false);
            draft = Part<TextBox>("Draft");
            search = Part<TextBox>("Search");
            list = Part<ListBox>("List");
            status = LabelPart("Status");
            LabelPart("Shortcut").Text = shortcut;
            save = Bind("Save", delegate { SaveIdea(); });
            remove = Bind("Remove", DeleteIdea);
            copy = Bind("Copy", CopyIdea);
            addToQueueButton = Bind("AddToQueue", QueueCurrent);
            moreButton = Bind("More", ShowMoreMenu);
            Bind("Back", FocusDraft);
            Bind("New", NewIdea);
            Bind("QuickNew", NewIdea);
            Bind("Clear", delegate { search.Clear(); search.Focus(); });
            Bind("Task", delegate { TemplateText("任务目标\r\n\r\n背景与材料\r\n\r\n具体要求\r\n\r\n期望交付物\r\n"); });
            Bind("Continue", delegate { TemplateText("请先核对当前进度，跳过已经完成的步骤，继续以下任务。\r\n\r\n已完成\r\n\r\n待完成\r\n\r\n验收标准\r\n"); });
            Bind("Compare", delegate { TemplateText("需要解决的问题\r\n\r\n备选方案\r\n\r\n比较维度\r\n\r\n请用表格比较各方案，给出建议和理由。"); });
            focusMode = Bind("FocusMode", ToggleFocus);
            root.SizeChanged += delegate { ArrangePanels(); };
            search.TextChanged += delegate { if (!syncing) Filter(false); };
            list.SelectionChanged += delegate {
                var next = list.SelectedItem as Idea;
                if (syncing || next == null || next == current) return;
                if (!LeaveDraft()) { Filter(false); return; }
                LoadIdea(next);
            };
            list.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e) {
                if (!Narrow || current == null) return;
                var row = ItemsControl.ContainerFromElement(list, e.OriginalSource as DependencyObject) as ListBoxItem;
                if (row != null && row.IsSelected) { FocusDraft(); e.Handled = true; }
            };
            list.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None) { FocusDraft(); e.Handled = true; }
            };
            search.PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Escape) { search.Clear(); FocusDraft(); e.Handled = true; }
                else if ((e.Key == Key.Enter || e.Key == Key.Down) && Keyboard.Modifiers == ModifierKeys.None && list.Items.Count > 0)
                {
                    if (list.SelectedIndex == 0) FocusDraft();
                    else list.SelectedIndex = 0;
                    e.Handled = true;
                }
            };
            draft.TextChanged += delegate { if (!syncing) UpdateEditor(); };
            PreviewKeyDown += Shortcuts;
            LoadIdea(null);
        }

        internal void ApplyTheme(bool dark)
        {
            bool contrast = SystemParameters.HighContrast;
            if (appliedDark == dark && appliedContrast == contrast) return;
            appliedDark = dark;
            appliedContrast = contrast;
            string[] keys = { "Page", "Rail", "Paper", "Ink", "Muted", "Line", "Accent", "OnAccent", "Tint", "Danger" };
            string[] colors = dark
                ? new[] { "#142235", "#101B2A", "#1B2C41", "#F2F7FD", "#ADBED2", "#394C63", "#66E1BF", "#0B2924", "#203F41", "#FFABB1" }
                : new[] { "#F9FBFD", "#F0F4F8", "#FFFFFF", "#192C40", "#54687E", "#D6E0E9", "#087563", "#FFFFFF", "#D8F1EB", "#B53649" };
            Brush[] system = { SystemColors.WindowBrush, SystemColors.WindowBrush, SystemColors.WindowBrush,
                SystemColors.WindowTextBrush, SystemColors.WindowTextBrush, SystemColors.WindowTextBrush,
                SystemColors.HighlightBrush, SystemColors.HighlightTextBrush, SystemColors.WindowBrush, SystemColors.WindowTextBrush };
            for (int i = 0; i < keys.Length; i++)
            {
                var brush = contrast ? system[i] : (Brush)new BrushConverter().ConvertFromString(colors[i]);
                Resources[keys[i]] = brush;
            }
        }

        bool Narrow { get { return root.ActualWidth < 740; } }
        void ArrangePanels()
        {
            bool library = Narrow ? showNarrowList : !focused;
            Visible("Library", library);
            Visible("Main", !Narrow || !library);
            Visible("QuickNew", !library);
            Part<Border>("Library").Width = Narrow ? root.ActualWidth : root.ActualWidth < 900 ? 236 : 284;
            double available = root.ActualWidth - (library ? Part<Border>("Library").Width : 0);
            Part<Grid>("Main").Margin = available < 560 ? new Thickness(16,16,16,12) : new Thickness(30,24,30,18);
            Visible("Badge", available >= 485);
            Visible("Keys", available >= 395);
            focusMode.Content = library ? "专注写作" : "灵感列表";
            focusMode.ToolTip = library ? "隐藏列表  F6" : "显示列表  F6";
            Visible("Back", Narrow);
            bool queueWide = root.ActualWidth >= 640;
            Visible("AddToQueue", queueWide);
            Visible("More", !queueWide);
            Visible("Brand", root.ActualHeight >= 465);
            Visible("SideNote", root.ActualHeight >= 460);
            Part<Border>("Library").Padding = root.ActualHeight >= 465 ? new Thickness(18,22,18,16) : new Thickness(14,12,14,8);
        }

        void ToggleFocus()
        {
            if (Narrow) showNarrowList = !showNarrowList;
            else focused = !focused;
            ArrangePanels();
            if (Narrow && showNarrowList) search.Focus();
            else draft.Focus();
        }

        internal void FocusDraft()
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            showNarrowList = false;
            ArrangePanels();
            Activate();
            draft.Focus();
        }

        void Shortcuts(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.F6) ToggleFocus();
            else if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                switch (e.Key)
                {
                    case Key.Enter:
                    case Key.S: if (save.IsEnabled) SaveIdea(); break;
                    case Key.N: NewIdea(); break;
                    case Key.F:
                        focused = false;
                        showNarrowList = Narrow;
                        ArrangePanels();
                        search.Focus();
                        search.SelectAll();
                        break;
                    default: return;
                }
            }
            else return;
            e.Handled = true;
        }

        void TemplateText(string value)
        {
            if (draft.Text.Length != 0) return;
            draft.Text = value;
            draft.CaretIndex = value.IndexOf("\r\n", StringComparison.Ordinal) + 2;
            draft.Focus();
        }

        void Filter(bool clear)
        {
            syncing = true;
            try
            {
                if (clear) search.Clear();
                string query = search.Text.Trim();
                var found = store.Entries.Where(i => i.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                list.ItemsSource = found;
                list.SelectedItem = found.Contains(current) ? current : null;
                if (list.SelectedItem != null) list.ScrollIntoView(current);
                Visible("SearchHint", search.Text.Length == 0);
                Visible("Clear", search.Text.Length > 0);
                LabelPart("Total").Text = query == "" ? "已保存   " + found.Length : "搜索结果   " + found.Length + " / " + store.Entries.Count;
                LabelPart("Empty").Text = found.Length > 0 ? "" : !store.CanSave ? "无法读取灵感库" :
                    query != "" ? "没有找到匹配的灵感\n试试其他关键词" : "还没有保存的灵感\n写好后按 Ctrl+Enter 保存";
            }
            finally { syncing = false; }
        }

        void LoadIdea(Idea item)
        {
            current = item;
            syncing = true;
            draft.IsUndoEnabled = false;
            draft.Text = item == null ? "" : item.Text;
            original = draft.Text;
            draft.IsUndoEnabled = true;
            draft.CaretIndex = 0;
            draft.ScrollToHome();
            syncing = false;
            Filter(item == null);
            UpdateEditor();
            showNarrowList = false;
            ArrangePanels();
            if (IsVisible) draft.Focus();
        }

        void NewIdea()
        {
            if (LeaveDraft()) LoadIdea(null);
        }

        void Message(string text, bool warning = false)
        {
            status.Text = text;
            status.SetResourceReference(TextBlock.ForegroundProperty, warning ? "Danger" : "Muted");
        }

        void UpdateEditor()
        {
            int length = draft.Text.Length;
            bool hasText = !String.IsNullOrWhiteSpace(draft.Text);
            bool over = length > IdeasStore.MaxTextLength;
            LabelPart("Heading").Text = current == null ? "新灵感" : "编辑灵感";
            LabelPart("State").Text = Dirty ? "未保存" : current != null ? "已保存" : "草稿";
            LabelPart("Count").Text = length.ToString("N0") + " / 16,000";
            LabelPart("Count").SetResourceReference(TextBlock.ForegroundProperty, over ? "Danger" : "Muted");
            save.Content = current == null ? "保存灵感" : "保存修改";
            save.IsEnabled = Dirty && store.CanSave && hasText && !over;
            copy.IsEnabled = hasText;
            canQueue = hasText;
            addToQueueButton.IsEnabled = hasText;
            remove.IsEnabled = store.CanSave && !Dirty;
            Visible("Remove", current != null);
            Visible("Hint", length == 0);
            Visible("Templates", length == 0 && current == null);
            if (!store.CanSave) Message("无法读取 ideas.json，已停止写入。请复制草稿并检查文件。", true);
            else if (over) Message("超出 " + (length - IdeasStore.MaxTextLength) + " 个字符，请分段保存。仍可复制全文。", true);
            else if (Dirty) Message("内容尚未保存，按 Ctrl+S 保存。");
            else Message(demo ? "演示模式下的灵感仅保留到程序退出。" : "灵感仅保存在本机，复制后可粘贴到 ChatGPT。");
        }

        bool LeaveDraft()
        {
            if (!Dirty) return true;
            var result = MessageBox.Show(this, "要保存当前修改吗？\n选择“否”将放弃修改，选择“取消”继续编辑。",
                Title, MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
            if (result == MessageBoxResult.Yes && save.IsEnabled) return SaveIdea();
            if (result == MessageBoxResult.No) return true;
            if (result == MessageBoxResult.Yes && String.IsNullOrWhiteSpace(draft.Text))
                Message("不能保存空白内容，请填写正文或放弃修改。", true);
            FocusDraft();
            return false;
        }

        bool SaveIdea()
        {
            if (!save.IsEnabled) return false;
            if (current == null && store.Entries.Count >= IdeasStore.MaxIdeas)
            {
                Message("已保存 250 条灵感，请先复制草稿并整理灵感库。", true);
                FocusDraft();
                return false;
            }
            var updated = new List<Idea>(store.Entries);
            if (current != null) updated.Remove(current);
            var item = new Idea { Text = draft.Text };
            updated.Insert(0, item);
            if (!store.Save(updated))
            {
                Message("保存失败，草稿仍在。请检查存储空间、文件权限和灵感库容量。", true);
                FocusDraft();
                return false;
            }
            current = item;
            original = draft.Text;
            Filter(true);
            UpdateEditor();
            Message(demo ? "已暂存到演示列表，退出程序后清除。" : "已保存到本机。按 Ctrl+N 记录下一条灵感。");
            FocusDraft();
            return true;
        }

        void CopyIdea()
        {
            try
            {
                Clipboard.SetDataObject(draft.Text, true);
                Message(Dirty ? "已复制当前全文，修改尚未保存。" : "已复制全文，可粘贴到 ChatGPT。");
            }
            catch (ExternalException) { Message("剪贴板暂时不可用，请稍后再试。", true); }
        }

        void QueueCurrent()
        {
            if (!canQueue || String.IsNullOrWhiteSpace(draft.Text)) { Message("请先填写任务正文，再加入队列。", true); return; }
            if (addToQueue == null) { Message("当前没有可用的任务中心。", true); return; }
            addToQueue(draft.Text);
            Message(Dirty ? "已把当前正文快照送入任务草稿窗口；灵感修改尚未保存，任务快照独立生效。" : "已把当前正文快照送入任务草稿窗口；保存灵感不会改动已填入的正文。");
        }

        void ShowMoreMenu()
        {
            var menu = new ContextMenu();
            var queueItem = new MenuItem { Header = "加入队列（使用当前正文快照）…", IsEnabled = canQueue && addToQueue != null };
            queueItem.Click += delegate { QueueCurrent(); };
            menu.Items.Add(queueItem);
            var copyItem = new MenuItem { Header = "复制全文", IsEnabled = canQueue };
            copyItem.Click += delegate { CopyIdea(); };
            menu.Items.Add(copyItem);
            menu.PlacementTarget = moreButton;
            menu.IsOpen = true;
        }

        void DeleteIdea()
        {
            if (current == null || Dirty || MessageBox.Show(this, "确认删除当前灵感？删除后无法恢复。",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            var updated = new List<Idea>(store.Entries);
            updated.Remove(current);
            if (!store.Save(updated)) { Message("删除失败，灵感仍然保留。", true); return; }
            LoadIdea(null);
            Message("灵感已删除。");
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (!LeaveDraft()) e.Cancel = true;
            if (!e.Cancel && !RestoreBounds.IsEmpty)
            {
                prefs.IdeasWidth = (int)RestoreBounds.Width;
                prefs.IdeasHeight = (int)RestoreBounds.Height;
                prefs.IdeasMaximized = WindowState == WindowState.Maximized;
            }
            base.OnClosing(e);
        }
    }
}



