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
 static class TaskWorkflowTests {
  const BindingFlags P=BindingFlags.Instance|BindingFlags.NonPublic;
  static void Check(bool ok,string text){if(!ok)throw new InvalidOperationException(text);Console.WriteLine("PASS "+text);}
  static IEnumerable<DependencyObject> Walk(DependencyObject obj){if(obj==null)yield break;yield return obj;foreach(var c in LogicalTreeHelper.GetChildren(obj).OfType<DependencyObject>())foreach(var n in Walk(c))yield return n;}
  static T Part<T>(Window w,string name) where T:FrameworkElement{return (T)((FrameworkElement)w.Content).FindName(name);}
  static void Click(Button b){if(b==null||!b.IsEnabled)throw new InvalidOperationException("button unavailable");b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));}
  static void Pump(){Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle,new Action(delegate {}));}
  static void Capture(Window w,string path){
    Pump();w.UpdateLayout();Pump();var r=(FrameworkElement)w.Content;
    Check(r.ActualWidth>200&&r.ActualHeight>200,"actual modal layout");
    var h=System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(w).Handle);
    Check(h!=null && h.CompositionTarget.RenderMode==System.Windows.Interop.RenderMode.SoftwareOnly,"compatibility renderer active");
    var bmp=new RenderTargetBitmap((int)Math.Ceiling(r.ActualWidth),(int)Math.Ceiling(r.ActualHeight),96,96,PixelFormats.Pbgra32);
    bmp.Render(r);byte[] pixels=new byte[bmp.PixelWidth*bmp.PixelHeight*4];bmp.CopyPixels(pixels,bmp.PixelWidth*4,0);
    var colors=new HashSet<int>();for(int i=0;i<pixels.Length;i+=4)if(pixels[i+3]>0)colors.Add(pixels[i]|(pixels[i+1]<<8)|(pixels[i+2]<<16));
    Check(colors.Count>50,"visible rendered dialog pixels "+colors.Count);
    var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bmp));using(var f=File.Create(path))enc.Save(f);
  }
  static void Modal(Button trigger,Action<TaskEditorWindow> test){
    Exception fail=null;
    Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(delegate{
      var e=Application.Current.Windows.OfType<TaskEditorWindow>().FirstOrDefault();
      try{Check(e!=null&&e.IsVisible,"actual modal opens through user button");e.Opacity=0;test(e);}
      catch(Exception ex){fail=ex;if(e!=null)e.Close();}
    }));
    Click(trigger);
    if(fail!=null)throw fail;
  }
  [STAThread] static int Main(string[] args){
    try{
      var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
      var widget=new Widget(true);
      var prefs=(Preferences)typeof(Widget).GetField("prefs",P).GetValue(widget);prefs.Theme="light";
      typeof(Widget).GetMethod("ToggleCompact",P).Invoke(widget,null);
      var icon=Walk((DependencyObject)widget.Content).OfType<Button>().First(b=>AutomationProperties.GetName(b)=="自动化任务中心");
      Click(icon);var center=(TaskCenterWindow)typeof(Widget).GetField("taskCenterWindow",P).GetValue(widget);
      center.Opacity=0;Pump();
      Check(Part<TextBlock>(center,"OverviewWaiting").Text=="1" && Part<TextBlock>(center,"OverviewDrafts").Text=="1","overview reads seeded queue counts");
      Capture(center,Path.Combine(args[0],"center-light.png"));
      string name="隔离验收草稿";string prompt="仅模拟：核对本地演示页面，不发送。";
      Modal(Part<Button>(center,"NewTask"),editor=>{
        Check(Part<TextBlock>(editor,"EditTitle").Text=="新建自动化任务","normal new title");
        Check(Part<TextBox>(editor,"NameBox").IsVisible && Part<Button>(editor,"SaveDraft").IsVisible,"fields and save visible");
        Check(Part<TextBlock>(editor,"EditorReadyText").Text=="待完善","incomplete form state clear");
        Capture(editor,Path.Combine(args[0],"editor-light.png"));
        Part<TextBox>(editor,"NameBox").Text=name;
        Part<TextBox>(editor,"CwdBox").Text=args[0];
        Part<TextBox>(editor,"PromptBox").Text=prompt;
        Part<TextBox>(editor,"CriteriaBox").Text="预览显示清楚即可";
        Click(Part<Button>(editor,"NavTrigger"));Pump();
        Check(Part<ScrollViewer>(editor,"EditorScroll").VerticalOffset>0,"section navigation scrolls");
        foreach(string mode in new[]{"Recovery","At","Delay","After","Daily"}){
          Click(Part<Button>(editor,"Trig"+mode));Pump();
          Check(Part<StackPanel>(editor,"TrigPanel"+mode).Visibility==Visibility.Visible,"trigger "+mode+" displays controls");
        }
        Click(Part<Button>(editor,"TrigDelay"));Click(Part<Button>(editor,"Delay5"));
        Click(Part<Button>(editor,"AccArtifacts"));Check(Part<StackPanel>(editor,"ArtifactsPanel").Visibility==Visibility.Visible,"artifact acceptance fields");
        Click(Part<Button>(editor,"AccReview"));
        var readOnly=Part<CheckBox>(editor,"ReadOnlyCheck");readOnly.IsChecked=false;readOnly.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(Part<Border>(editor,"WriteDirsFrame").Visibility==Visibility.Visible,"permission field toggles");
        readOnly.IsChecked=true;readOnly.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
        Check(Part<TextBlock>(editor,"EditorSummaryText").Text.Contains("只读"),"live summary follows permission");
        Click(Part<Button>(editor,"NavVerify"));Pump();
        Check(Part<TextBlock>(editor,"EditorReadyText").Text=="校验通过","validated draft visibly ready");
        Click(Part<Button>(editor,"Simulate"));
        Check(Part<TextBox>(editor,"SimText").Text.Length>0,"simulation result displayed without dispatch");
        Capture(editor,Path.Combine(args[0],"editor-validated.png"));
        Click(Part<Button>(editor,"SaveDraft"));
      });
      Pump();
      var queue=(QueueEngine)typeof(Widget).GetField("queue",P).GetValue(widget);
      var saved=queue.GetViews().Single(v=>v.Task.Name==name).Task;
      Check(!saved.Enabled && saved.State==TaskStates.Draft && saved.Prompt==prompt && saved.TriggerType==TriggerTypes.Delay && saved.DelayMinutes==5,"draft saved disabled, correct content and trigger");
      Check(Part<TextBlock>(center,"OverviewDrafts").Text=="2","overview count updates after saved draft");
      Capture(center,Path.Combine(args[0],"center-draft.png"));
      prefs.Theme="dark";center.ApplyTheme();Pump();
      var edit=Walk((DependencyObject)center.Content).OfType<Button>().First(b=>(b.Content??"").ToString()=="编辑任务");
      Modal(edit,editor=>{
        Check(Part<TextBox>(editor,"NameBox").Text==name && Part<TextBox>(editor,"PromptBox").Text==prompt,"saved draft opens from editor button");
        Capture(editor,Path.Combine(args[0],"editor-dark.png"));
        Check(!editor.EnabledAfterSave,"no activation");
        Click(Part<Button>(editor,"CancelEdit"));
      });
      Check(!queue.GetViews().Single(v=>v.Task.Name==name).Task.Enabled,"reopen/cancel does not enable task");
      var range=new ReportRangeWindow(DateTime.Today.AddDays(-2),DateTime.Today,true){Opacity=0};range.Show();Capture(range,Path.Combine(args[0],"report-range.png"));range.Close();
      center.Close();widget.Close();app.Shutdown();return 0;
    }catch(Exception e){Console.WriteLine(e.GetType().FullName+": "+e.Message);return 1;}
  }
 }
}