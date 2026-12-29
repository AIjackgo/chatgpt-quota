using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Automation;
using System.Windows.Threading;
namespace ChatGPTQuota {
    static class TaskWindowRenderTests {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        static void Check(bool good,string label) { if(!good)throw new InvalidOperationException(label);Console.WriteLine("PASS "+label); }
        static IEnumerable<DependencyObject> Walk(DependencyObject obj){
            if(obj==null)yield break;yield return obj;
            foreach(var child in LogicalTreeHelper.GetChildren(obj).OfType<DependencyObject>())
                foreach(var node in Walk(child))yield return node;
        }
        static void Pump(){Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(delegate {}));}
        static void Capture(Window window,string path){
            Pump(); window.UpdateLayout();Pump();
            var root=(FrameworkElement)window.Content;
            var hwnd = System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(window).Handle);
            Check(hwnd != null && hwnd.CompositionTarget.RenderMode == System.Windows.Interop.RenderMode.SoftwareOnly,"window-specific software renderer");
            Check(Walk(root).OfType<Button>().Any(x=>(x.Content??"").ToString()=="刷新界面" && x.IsVisible),"manual interface refresh visible");
            Check(root.ActualWidth>200&&root.ActualHeight>200,"window content has real layout");
            var bmp = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth),(int)Math.Ceiling(root.ActualHeight),96,96,PixelFormats.Pbgra32);
            bmp.Render(root);
            byte[] pixels=new byte[bmp.PixelWidth*bmp.PixelHeight*4];bmp.CopyPixels(pixels,bmp.PixelWidth*4,0);
            var colors=new HashSet<int>();
            for(int i=0;i<pixels.Length;i+=4){
                if(pixels[i+3]>0)colors.Add(pixels[i]|(pixels[i+1]<<8)|(pixels[i+2]<<16));
            }
            Check(colors.Count>50,"rendered content has text and controls (pixel check: "+colors.Count+" colors)");
            var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bmp));
            using(var stream=File.Create(path))encoder.Save(stream);
            Check(Walk(root).OfType<TextBlock>().Any(x=>x.Text.Contains("任务中心") && x.IsVisible),"task center heading visible");
            Check(Walk(root).OfType<Button>().Any(x=>(x.Content??"").ToString().Contains("新建任务")&&x.IsVisible),"new task control visible");
        }
        [STAThread] static int Main(string[] args){
            try{
                var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
                var widget=new Widget(true);
                typeof(Widget).GetMethod("ToggleCompact",Private).Invoke(widget,null);
                var icon=Walk((DependencyObject)widget.Content).OfType<Button>().First(b=>AutomationProperties.GetName(b)=="自动化任务中心");
                icon.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var center=(Window)typeof(Widget).GetField("taskCenterWindow",Private).GetValue(widget);
                Check(center!=null&&center.IsVisible,"mini icon opens center");
                center.Opacity=0;
                Capture(center,Path.Combine(args[0],"task-center-seeded.png"));
                center.Close();widget.Close();Pump();
                var store=new QueueStore(Path.Combine(args[0],"isolated-memory"),true);
                var engine=new QueueEngine(store,new SystemQueueClock(),()=>new DemoQueueGateway(),true,false);
                bool dark=false; var empty=new TaskCenterWindow(engine,false,()=>dark,null,store.Folder){Opacity=0};
                empty.Show();
                Capture(empty,Path.Combine(args[0],"task-center-empty.png"));
                Check(Walk((DependencyObject)empty.Content).OfType<TextBlock>().Any(x=>x.Text.Contains("还没有任务")),"empty queue shows placeholder");
                Check(Walk((DependencyObject)empty.Content).OfType<Button>().Any(x=>(x.Content??"").ToString().Contains("新建任务草稿") && x.IsVisible),"empty workspace has direct new draft entry");
                var refresh=Walk((DependencyObject)empty.Content).OfType<Button>().First(x=>(x.Content??"").ToString()=="刷新界面");
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
                Check(Walk((DependencyObject)empty.Content).OfType<TextBlock>().Any(x=>x.Text.Contains("还没有任务")),"manual refresh reloads the empty state");
                // Inject one UI-only failure. No real data is changed; restore the in-memory engine immediately.
                var engineField=typeof(TaskCenterWindow).GetField("engine",Private);
                engineField.SetValue(empty,null);
                empty.RefreshAll();
                Check(Walk((DependencyObject)empty.Content).OfType<TextBlock>().Any(x=>x.Text.Contains("任务界面读取失败")),"failure is visible instead of blank");
                engineField.SetValue(empty,engine);
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Pump();
                Check(Walk((DependencyObject)empty.Content).OfType<TextBlock>().Any(x=>x.Text.Contains("还没有任务")),"retry after display failure recovers");
                dark=true; empty.ApplyTheme(); Pump();
                Capture(empty,Path.Combine(args[0],"task-center-dark.png"));
                empty.Close();engine.Dispose();store.Dispose();app.Shutdown();return 0;
            }catch(Exception e){Console.WriteLine(e.GetType().FullName+": "+e.Message);return 1;}
        }
    }
}