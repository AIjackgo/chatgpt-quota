using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;

namespace ChatGPTQuota
{
    internal enum ForecastStatus { Stale, UnknownScope, AwaitingReset, Insufficient, NoRecentConsumption, Exhausted, BeforeReset, ThroughReset, EstimateElapsed }

    internal sealed class ForecastResult
    {
        internal ForecastStatus Status;
        internal int Samples;
        internal TimeSpan Observed;
        internal double PointsPerHour;
        internal DateTimeOffset? EstimatedExhaustion;
        internal DateTimeOffset? Reset;
        internal DateTimeOffset Now;
        internal static string Duration(TimeSpan span)
        {
            int minutes = (int)Math.Ceiling(Math.Max(0, span.TotalMinutes));
            if (minutes < 60) return minutes + " 分钟";
            return minutes / 60 + " 小时" + (minutes % 60 == 0 ? "" : " " + minutes % 60 + " 分");
        }
        internal static string Local(DateTimeOffset time) { return time.ToLocalTime().ToString("MM-dd HH:mm"); }
        internal string Summary
        {
            get
            {
                switch (Status)
                {
                    case ForecastStatus.Stale: return "续航预估：数据较旧，刷新后更新";
                    case ForecastStatus.UnknownScope: return "续航预估：账号或额度周期未确认";
                    case ForecastStatus.AwaitingReset: return "续航预估：等待确认重置";
                    case ForecastStatus.Insufficient: return "续航预估：近期样本不足";
                    case ForecastStatus.NoRecentConsumption: return "续航预估：近期消耗太少，暂无法推算";
                    case ForecastStatus.Exhausted: return "本周期额度已耗尽";
                    case ForecastStatus.BeforeReset:
                        return "估计还能用 " + Duration(EstimatedExhaustion.Value - Now) + "（重置前耗尽风险）";
                    case ForecastStatus.ThroughReset: return "按近期速度预计可撑到重置";
                    case ForecastStatus.EstimateElapsed: return "估计耗尽时间已过，请刷新确认";
                    default: return "续航预估：暂不可用";
                }
            }
        }
        internal string Detail
        {
            get
            {
                string text = Summary;
                if (Status == ForecastStatus.BeforeReset) text += "\n预计耗尽：" + Local(EstimatedExhaustion.Value);
                if (Reset.HasValue) text += "\n预计重置：" + Local(Reset.Value);
                if (Samples > 0)
                {
                    text += "\n依据：" + Samples + " 个连续样本 / 近 " + Duration(Observed);
                    if (PointsPerHour > 0) text += " · 每小时约 " + PointsPerHour.ToString("0.#") + " 个百分点";
                }
                return text;
            }
        }
    }

    internal static class QuotaForecast
    {
        internal const int FreshMinutes = 20;
        internal const int LookbackMinutes = 120;
        internal const int MaxGapMinutes = 30;
        internal const int MinObservedMinutes = 20;
        internal const int MinSamples = 3;
        internal const double MinimumObservedPoints = 1.0;

        internal static ForecastResult Estimate(IEnumerable<UsageSample> samples, WindowLimit window, DateTimeOffset fetched,
            DateTimeOffset now, bool currentScope, bool sourceFresh)
        {
            var result = new ForecastResult { Status = ForecastStatus.UnknownScope, Now = now, Reset = window == null ? null : window.Reset };
            if (!sourceFresh || fetched > now || now - fetched > TimeSpan.FromMinutes(FreshMinutes))
            {
                result.Status = ForecastStatus.Stale; return result;
            }
            if (!currentScope || window == null || window.Minutes <= 0 || !window.Reset.HasValue ||
                !window.Used.HasValue || Double.IsNaN(window.Used.Value) || Double.IsInfinity(window.Used.Value) ||
                window.Used.Value < 0 || window.Used.Value > 100) return result;
            if (window.Reset.Value <= now)
            {
                result.Status = ForecastStatus.AwaitingReset; return result;
            }
            if (window.Used.Value == 100)
            {
                result.Status = ForecastStatus.Exhausted; return result;
            }
            var end = UsageHistory.Seconds(fetched);
            var reset = UsageHistory.Seconds(window.Reset.Value);
            var start = Math.Max(end - LookbackMinutes * 60L, reset - window.Minutes * 60L);
            if (end < start || samples == null)
            {
                result.Status = ForecastStatus.Insufficient; return result;
            }
            // Only matching reset and window duration. A different reset identifies a new cycle;
            // a gap or decrease makes earlier usage unsuitable. The latest live quota is authoritative.
            var readings = samples.Where(s => s != null && s.Time >= start && s.Time < end)
                .GroupBy(s => s.Time).OrderByDescending(g => g.Key);
            long earliest = end;
            double previous = window.Used.Value, initial = previous;
            result.Samples = 1;
            foreach (var reading in readings)
            {
                if (reading.Count() != 1 || reading.First().Readings == null) break;
                var entries = reading.First().Readings.Where(r => r != null && r.Minutes == window.Minutes).ToArray();
                if (entries.Length != 1 || entries[0].Reset != reset ||
                    Double.IsNaN(entries[0].Used) || Double.IsInfinity(entries[0].Used) ||
                    entries[0].Used < 0 || entries[0].Used > 100) break;
                var value = entries[0].Used;
                if (earliest - reading.Key > MaxGapMinutes * 60L || value > previous + 0.000001) break;
                result.Samples++;
                earliest = reading.Key;
                previous = initial = value;
            }
            result.Observed = TimeSpan.FromSeconds(end - earliest);
            if (result.Samples < MinSamples || result.Observed < TimeSpan.FromMinutes(MinObservedMinutes))
            {
                result.Status = ForecastStatus.Insufficient; return result;
            }
            double delta = window.Used.Value - initial;
            if (delta < MinimumObservedPoints)
            {
                result.Status = ForecastStatus.NoRecentConsumption; return result;
            }
            result.PointsPerHour = delta / result.Observed.TotalHours;
            var hours = (100 - window.Used.Value) / result.PointsPerHour;
            // Never extrapolate beyond the current cycle or imply a guaranteed outcome.
            if (hours >= (window.Reset.Value - fetched).TotalHours)
            {
                result.Status = ForecastStatus.ThroughReset; return result;
            }
            result.EstimatedExhaustion = fetched.AddHours(hours);
            result.Status = result.EstimatedExhaustion <= now ? ForecastStatus.EstimateElapsed : ForecastStatus.BeforeReset;
            return result;
        }
    }

    sealed partial class Widget
    {
        ForecastResult CurrentForecast(WindowLimit window)
        {
            bool scope = data != null && data.Account != null && data.Primary != null &&
                data.Primary.Windows.Count(w => w.Minutes == window.Minutes) == 1 &&
                (demo || (account != null && data.Account.Matches(account) && data.Account.Email != null && UsageHistory.ScopeKey(data) != null));
            return QuotaForecast.Estimate(history.Samples, window, data == null ? DateTimeOffset.MinValue : data.Fetched,
                DateTimeOffset.UtcNow, scope, error == null);
        }

        UIElement ForecastLine(WindowLimit window)
        {
            var forecast = CurrentForecast(window);
            var label = Wrapped(forecast.Summary, forecast.Status == ForecastStatus.BeforeReset ||
                forecast.Status == ForecastStatus.EstimateElapsed || forecast.Status == ForecastStatus.Exhausted ? amber : subtle);
            label.ToolTip = forecast.Detail + "\n仅按当前周期近期消耗估算，不代表保证可用时间。实际任务消耗可能变化。";
            return label;
        }

        UIElement ForecastDetails()
        {
            var stack = new StackPanel { Margin = new Thickness(0, 3, 0, 6) };
            stack.Children.Add(Text("续航预估", 12, foreground, true));
            if (data != null && data.Primary != null)
                foreach (var window in data.Primary.Windows)
                {
                    var estimate = CurrentForecast(window);
                    var details = Wrapped(window.Label + " · " + estimate.Detail,
                        estimate.Status == ForecastStatus.BeforeReset || estimate.Status == ForecastStatus.EstimateElapsed ? amber : subtle);
                    stack.Children.Add(details);
                }
            stack.Children.Add(Wrapped("基于本账号当前周期近 2 小时的连续采样；至少 3 个样本、跨 20 分钟。仅供参考，不影响任务执行。", subtle));
            return new Border { Child = stack, Padding = new Thickness(10, 3, 10, 5), Margin = new Thickness(0, 1, 0, 6),
                Background = hover, CornerRadius = new CornerRadius(9) };
        }
    }
}