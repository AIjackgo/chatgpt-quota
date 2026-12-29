using System;
using System.Collections.Generic;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
namespace ChatGPTQuota {
    static class ForecastTests {
        static DateTimeOffset now = new DateTimeOffset(2026,12,23,1,30,0,TimeSpan.Zero);
        static DateTimeOffset reset = now.AddHours(2);
        static WindowLimit limit = new WindowLimit { Minutes = 300, Used = 80, Reset = reset };
        static UsageSample Sample(int minutesAgo, double used, DateTimeOffset? cycle = null) {
            return new UsageSample { Time = UsageHistory.Seconds(now.AddMinutes(-minutesAgo)),
                Readings = new List<UsageReading> { new UsageReading { Minutes = 300, Used = used, Reset = UsageHistory.Seconds(cycle ?? reset) } } };
        }
        static void Check(bool truth, string label) {
            if (!truth) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }
        static ForecastResult Estimate(UsageSample[] samples, bool scoped = true, bool fresh = true, DateTimeOffset? current = null) {
            return QuotaForecast.Estimate(samples,limit,now,current ?? now,scoped,fresh);
        }
        [STAThread] static int Main() {
            try {
                var fast = new [] { Sample(60,50), Sample(40,60), Sample(20,70), Sample(0,80) };
                var actual = Estimate(fast);
                Check(actual.Status == ForecastStatus.BeforeReset && actual.EstimatedExhaustion == now.AddMinutes(40) &&
                    Math.Abs(actual.PointsPerHour - 30) < 0.001 && actual.Samples == 4, "fresh continuous series");
                Check(Estimate(new [] { Sample(20,79), Sample(10,79.5) }).Status == ForecastStatus.ThroughReset, "reset first");
                Check(Estimate(new [] { Sample(25,79.8), Sample(10,79.8) }).Status == ForecastStatus.NoRecentConsumption, "insufficient growth");
                Check(Estimate(new [] { Sample(20,75) }).Status == ForecastStatus.Insufficient, "too few samples");
                Check(Estimate(new [] { Sample(10,74), Sample(5,78) }).Status == ForecastStatus.Insufficient, "too little span");
                Check(Estimate(new [] { Sample(60,50), Sample(10,70), Sample(5,75) }).Status == ForecastStatus.Insufficient, "large gap breaks series");
                Check(Estimate(new [] { Sample(60,50), Sample(40,60), Sample(20,70,reset.AddHours(-5)) }).Status == ForecastStatus.Insufficient, "old reset breaks series");
                Check(Estimate(new [] { Sample(60,50), Sample(40,60), Sample(20,85) }).Status == ForecastStatus.Insufficient, "decrease breaks series");
                Check(Estimate(new [] { Sample(60,50), Sample(40,60), Sample(20,70), Sample(20,71) }).Status == ForecastStatus.Insufficient, "duplicate timestamps rejected");
                Check(Estimate(fast,false).Status == ForecastStatus.UnknownScope, "unverified account");
                Check(Estimate(fast,true,false).Status == ForecastStatus.Stale, "failed refresh stale");
                Check(Estimate(fast,current:now.AddMinutes(21)).Status == ForecastStatus.Stale, "timed stale");
                var burst = new [] { Sample(30,40), Sample(15,60) };
                Check(Estimate(burst,current:now.AddMinutes(18)).Status == ForecastStatus.EstimateElapsed, "elapsed prediction requires fresh confirmation");
                var original = limit.Reset;
                limit.Reset = now.AddSeconds(-1); Check(Estimate(fast).Status == ForecastStatus.AwaitingReset, "awaiting reset");
                limit.Reset = original; limit.Used = 100; Check(Estimate(fast).Status == ForecastStatus.Exhausted, "reported exhaustion");
                limit.Used = 80;
                // The demo uses only synthetic in-memory history, never a real account.
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var widget = new Widget(true);
                var line = (TextBlock)typeof(Widget).GetMethod("ForecastLine", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(widget,new object[] { new WindowLimit { Minutes = 300, Used = 32, Reset = DateTimeOffset.UtcNow.AddHours(2) } });
                Check(line.Text.Contains("续航预估") || line.Text.Contains("预计") || line.Text.Contains("估计"), "demo widget forecast label");
                var details = (Border)typeof(Widget).GetMethod("ForecastDetails", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(widget,new object[0]);
                Check(((StackPanel)details.Child).Children.Count >= 4, "demo detail contains both windows");
                widget.Close(); app.Shutdown();
                return 0;
            } catch(Exception e){ Console.WriteLine(e.GetType().FullName + ": " + e.Message);return 1;}
        }
    }
}