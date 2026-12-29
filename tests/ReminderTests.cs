using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;

namespace ChatGPTQuota
{
    static class ReminderTests
    {
        static void Check(bool result, string label)
        { if (!result) throw new InvalidOperationException(label); Console.WriteLine("PASS " + label); }
        [STAThread] public static int Main()
        {
            try { Run(); return 0; }
            catch (Exception e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); return 1; }
        }
        static void Run()
        {
            var n = new DateTimeOffset(2026,12,23,10,0,0,TimeSpan.FromHours(8));
            var p = new Preferences();
            ReminderPolicy.Normalize(p, n);
            Check(p.ReminderThresholds.SequenceEqual(new[] {50,20,5}), "default 50/20/5");
            List<int> levels;
            Check(ReminderPolicy.TryThresholds("20，5,50,20", out levels) && levels.SequenceEqual(new[] {50,20,5}), "custom level parse");
            Check(!ReminderPolicy.TryThresholds("0,105", out levels) && !ReminderPolicy.TryThresholds("abc", out levels), "invalid thresholds rejected");
            long reset = n.AddHours(2).UtcDateTime.Ticks;
            Check(ReminderPolicy.Cross(p,"a",300,reset,65,n) == null, "no alert above threshold");
            Check(ReminderPolicy.Cross(p,"a",300,reset,49,n) == 50, "cross 50");
            Check(ReminderPolicy.Cross(p,"a",300,reset,49,n) == null, "dedup same sample");
            Check(ReminderPolicy.Cross(p,"a",300,reset,3,n) == 5, "cross multiple alerts most severe");
            Check(ReminderPolicy.Cross(p,"a",300,reset,15,n) == null, "no old intermediate alert");
            var serialized = new JavaScriptSerializer().Serialize(p);
            p = new JavaScriptSerializer().Deserialize<Preferences>(serialized);
            ReminderPolicy.Normalize(p,n);
            Check(ReminderPolicy.Cross(p,"a",300,reset,3,n) == null, "dedup survives restart");
            Check(ReminderPolicy.Cross(p,"b",300,reset,3,n) == 5, "account scope independent");
            Check(ReminderPolicy.Cross(p,"a",10080,reset,3,n) == 5, "window independent");
            Check(ReminderPolicy.Cross(p,"a",300,reset+n.Offset.Ticks,3,n) == 5, "new reset independent");
            Check(ReminderPolicy.Cross(p,"a",300,n.UtcDateTime.Ticks,3,n) == null, "expired reset not alerted");
            Check(ReminderPolicy.Cross(p,"a",300,reset,null,n) == null && ReminderPolicy.Cross(p,null,300,reset,3,n) == null, "unknown sample not alerted");
            p.QuietReminders=true; p.QuietStart="23:00"; p.QuietEnd="07:00";
            Check(ReminderPolicy.IsQuiet(p,n.Date.AddHours(23)) && ReminderPolicy.IsQuiet(p,n.Date.AddHours(6)) &&
                !ReminderPolicy.IsQuiet(p,n.Date.AddHours(7)), "overnight quiet boundary");
            Check(ReminderPolicy.Outcome(p,false,new DateTimeOffset(2026,12,23,23,0,0,n.Offset)).Contains("免打扰"), "quiet low");
            Check(ReminderPolicy.Outcome(p,true,new DateTimeOffset(2026,12,23,23,0,0,n.Offset)).Contains("免打扰"), "quiet recovery");
            p.Muted=true;
            Check(ReminderPolicy.Outcome(p,false,n).Contains("静音") && ReminderPolicy.Outcome(p,true,n)=="已弹窗", "manual recovery independent of low mute");
            ReminderPolicy.Record(p,"a","低额度","mock","已弹窗",n);
            ReminderPolicy.Record(p,"b","恢复","other","仅记录",n);
            Check(ReminderPolicy.ForScope(p,"a").Count()==1 && ReminderPolicy.ForScope(p,"a").First().Message=="mock", "history isolated");
            for(int i=0;i<210;i++) ReminderPolicy.Record(p,"a","低额度","mock","已弹窗",n);
            Check(p.ReminderHistory.Count==200, "history bounded");
            // Actual WPF window, all callbacks local and mock.
            var app = new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
            bool saved=false, tested=false;
            var settings = new ReminderCenterWindow(p, () => "a", () => false, () => {saved=true;return true;}, () => tested=true) {Opacity=0};
            settings.Show();
            var field=typeof(ReminderCenterWindow).GetField("threshold",BindingFlags.Instance|BindingFlags.NonPublic);
            var input=(TextBox)field.GetValue(settings);
            var apply=typeof(ReminderCenterWindow).GetMethod("Apply",BindingFlags.Instance|BindingFlags.NonPublic);
            input.Text="999"; apply.Invoke(settings,null);
            Check(!saved, "invalid settings do not persist");
            input.Text="80,30,8"; apply.Invoke(settings,null);
            Check(saved && p.ReminderThresholds.SequenceEqual(new[]{80,30,8}), "settings UI saves valid custom thresholds");
            var scroll=(ScrollViewer)settings.Content;var panel=(StackPanel)scroll.Content;
            var testButton=panel.Children.OfType<StackPanel>().SelectMany(x=>x.Children.OfType<Button>()).First(x=>x.Content.ToString().Contains("测试"));
            testButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(tested,"UI test alert callback");
            settings.Close(); app.Shutdown();
        }
    }
}