using System;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Reflection;

namespace ChatGPTQuota
{
    static class IdeasTests
    {
        static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            Console.WriteLine("PASS " + name);
        }

        [STAThread]
        public static void Main(string[] args)
        {
            var app = new Application();
            var store = new IdeasStore(true);
            var json = new JavaScriptSerializer();
            var saved = json.Deserialize<List<Idea>>("[{\"Text\":\"夜间任务安排\\r\\n先核对剩余额度，再继续上次的工作。\"},{\"Text\":\"用量报告优化\\r\\n补充按天汇总和 CSV 导出说明。\"},{\"Text\":\"整理项目进度\\r\\n列出已完成的改动和待验证项。\"}]");
            Check(store.Save(saved) && !json.Serialize(saved).Contains("Heading"), "legacy JSON");
            var window = new IdeasWindow(store, "演示记录仅保留在本次运行", true, new Preferences());
            var grid = (Grid)window.Content;
            var draft = (TextBox)grid.FindName("Draft");
            var search = (TextBox)grid.FindName("Search");
            var list = (ListBox)grid.FindName("List");
            var save = (Button)grid.FindName("Save");
            Action<string> run = name => typeof(IdeasWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(window, null);
            Action<int,int> layout = (width,height) => {
                grid.Measure(new Size(width,height));
                grid.Arrange(new Rect(0,0,width,height));
                grid.UpdateLayout();
                run("ArrangePanels");
                grid.UpdateLayout();
            };
            if (args.Length > 0 && args[0] == "render")
            {
                layout(1040,680);
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(1040,680,96,96,System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(grid);
                var png = new System.Windows.Media.Imaging.PngBitmapEncoder();
                png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using (var file = System.IO.File.Create(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ideas.png"))) png.Save(file);
                return;
            }
            if (args.Length > 0)
            {
                if (Array.IndexOf(args, "dark") >= 0) window.ApplyTheme(true);
                if (Array.IndexOf(args, "edit") >= 0) list.SelectedIndex = 0;
                if (Array.IndexOf(args, "small") >= 0) { window.Width = 420; window.Height = 400; }
                window.Title = "灵感暂存 · 界面验证";
                window.Loaded += delegate { window.FocusDraft(); };
                var end = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(38) };
                end.Tick += delegate { app.Shutdown(); };
                end.Start();
                app.Run(window);
                return;
            }
            layout(1040,680);
            Check(draft.ActualHeight > 350 && list.Items.Count == 3, "large editor");
            search.Text = "csv";
            Check(list.Items.Count == 1, "body search");
            list.SelectedIndex = 0;
            Check(draft.Text.Contains("报告"), "filtered selection");
            draft.Text += "\r\n保留空行\r\n";
            run("SaveIdea");
            Check(store.Entries.Count == 3 && store.Entries[0].Text.EndsWith("保留空行\r\n") && store.Entries[1].Text.Contains("夜间"), "update selected only");
            run("NewIdea");
            Check(draft.Text == "" && !draft.CanUndo, "new draft undo isolation");
            draft.Text = new string('文',16001);
            Check(!save.IsEnabled && draft.Text.Length == 16001, "overflow visible without truncation");
            draft.Text = draft.Text.Substring(1);
            run("SaveIdea");
            Check(store.Entries.Count == 4 && store.Entries[0].Text.Length == 16000, "save long draft");
            run("ToggleFocus");
            Check(((Border)grid.FindName("Library")).Visibility == Visibility.Collapsed, "focus mode");
            window.ApplyTheme(true);
            layout(404,360);
            run("ToggleFocus");
            Check(((Grid)grid.FindName("Main")).Visibility == Visibility.Collapsed, "narrow list");
            grid.UpdateLayout();
            Check(list.ActualHeight > 145, "short window list space");
            run("ToggleFocus");
            Check(((Grid)grid.FindName("Main")).Visibility == Visibility.Visible, "narrow editor");
            run("NewIdea");
            for (int i=store.Entries.Count; i<250; i++) store.Entries.Add(new Idea { Text="旧记录" });
            draft.Text = "保留草稿";
            run("SaveIdea");
            Check(store.Entries.Count==250 && draft.Text=="保留草稿", "capacity protection");
        }
    }
}


