using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ChatGPTQuota {
    static class ExperienceTests {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        static void Check(bool good, string label) { if (!good) throw new InvalidOperationException(label); Console.WriteLine("PASS " + label); }
        static IEnumerable<DependencyObject> Walk(DependencyObject obj) {
            if (obj == null) yield break;
            yield return obj;
            foreach(var child in LogicalTreeHelper.GetChildren(obj).OfType<DependencyObject>())
                foreach(var node in Walk(child)) yield return node;
        }
        static string Texts(DependencyObject root) { return String.Join("\n", Walk(root).OfType<TextBlock>().Select(t=>t.Text)); }
        static void Capture(FrameworkElement element, string path, double width = 420) {
            element.Measure(new Size(width, Double.PositiveInfinity));
            var size = element.DesiredSize;
            element.Arrange(new Rect(0,0,size.Width,size.Height));
            element.UpdateLayout();
            var bmp = new RenderTargetBitmap(Math.Max(1,(int)Math.Ceiling(size.Width)),Math.Max(1,(int)Math.Ceiling(size.Height)),96,96,PixelFormats.Pbgra32);
            bmp.Render(element);
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bmp));using(var f=File.Create(path))encoder.Save(f);
        }
        [STAThread] static int Main(string[] args) {
            try {
                var app=new Application {ShutdownMode=ShutdownMode.OnExplicitShutdown};
                var widget=new Widget(true);
                var content=(FrameworkElement)widget.Content;
                var texts=Texts(content);
                Check(texts.Contains("预计") || texts.Contains("续航预估") || texts.Contains("估计"),"standard widget renders forecast");
                Check(texts.Contains("当前：") && texts.Contains("下一候选："),"standard widget renders queue status");
                if(args.Length==1)Capture(content,Path.Combine(args[0],"widget.png"));
                var menu=(ContextMenu)typeof(Widget).GetMethod("BuildMenu",Private).Invoke(widget,null);
                var center=menu.Items.OfType<MenuItem>().First(m=>m.Header.ToString().Contains("智能提醒中心"));
                center.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var window=(Window)typeof(Widget).GetField("reminderCenter",Private).GetValue(widget);
                Check(window!=null && window.Title=="智能提醒中心","actual menu opens reminder center");
                window.Opacity=0;
                if(args.Length==1)Capture((FrameworkElement)window.Content,Path.Combine(args[0],"reminders.png"),680);
                window.Close();
                typeof(Widget).GetField("detail",Private).SetValue(widget,true);
                typeof(Widget).GetMethod("Render",Private,null,Type.EmptyTypes,null).Invoke(widget,null);
                Check(Texts((DependencyObject)widget.Content).Contains("基于本账号当前周期近 2 小时"),"expanded widget renders forecast basis");
                typeof(Widget).GetField("detail",Private).SetValue(widget,false);
                var toggle=typeof(Widget).GetMethod("ToggleCompact",Private);
                toggle.Invoke(widget,null);
                var mini=(FrameworkElement)widget.Content;
                string miniText=Texts(mini);
                Check(widget.Width==148,"mini card 148 logical pixels wide");
                Check(!miniText.Contains("自动化") && !miniText.Contains("任务") && !miniText.Contains("下一候选"),"mini hides all task status even with demo queued task");
                Check(miniText.Contains("68%") && miniText.Contains("32%") && miniText.Contains("重置"),"mini keeps both quota values and reset times");
                Check(miniText.Contains("112 ms"),"mini shows live numeric latency");
                if(args.Length==1)Capture(mini,Path.Combine(args[0],"mini.png"),148);
                var icon = Walk(mini).OfType<Button>().First(b => System.Windows.Automation.AutomationProperties.GetName(b) == "自动化任务中心");
                Check(icon.Content is System.Windows.Shapes.Path && icon.Width==24, "compact task center vector icon present");
                icon.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var tasksWindow=(Window)typeof(Widget).GetField("taskCenterWindow",Private).GetValue(widget);
                Check(tasksWindow!=null && tasksWindow.IsVisible,"mini icon opens real demo task center");
                tasksWindow.Opacity=0;
                tasksWindow.Close();
                typeof(Widget).GetField("error",Private).SetValue(widget,"mock disconnect");
                typeof(Widget).GetMethod("Render",Private,null,Type.EmptyTypes,null).Invoke(widget,null);
                Check(Texts((DependencyObject)widget.Content).Contains("离线 · 旧值"),"mini keeps stale-data warning");
                typeof(Widget).GetField("error",Private).SetValue(widget,null);
                typeof(Widget).GetMethod("Render",Private,null,Type.EmptyTypes,null).Invoke(widget,null);
                var compactMenu=(ContextMenu)typeof(Widget).GetMethod("BuildMenu",Private).Invoke(widget,null);
                Check(compactMenu.Items.OfType<MenuItem>().Any(m=>m.Header.ToString().Contains("自动化任务中心")),"task center still available in menu");
                toggle.Invoke(widget,null);
                Check(Texts((DependencyObject)widget.Content).Contains("下一候选："),"return to standard preserves queue overview");
                widget.Close();
                app.Shutdown();return 0;
            } catch(Exception e){Console.WriteLine(e.GetType().FullName+": "+e.Message);return 1;}
        }
    }
}