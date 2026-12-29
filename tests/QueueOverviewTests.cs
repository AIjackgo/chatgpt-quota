using System;
namespace ChatGPTQuota {
    static class QueueOverviewTests {
        static void Check(bool ok, string label) { if (!ok) throw new Exception(label); Console.WriteLine("PASS " + label); }
        [STAThread] public static void Main() {
            DateTimeOffset now = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero);
            var active = new QueueTaskView { IsActive=true, WaitingReason="等待额度新周期", Task = new TaskItem { TaskId="a", Name="当前任务", Enabled=true, State=TaskStates.Waiting, ScopeKey="scope", ReservePercent=10 }, ActiveRun = new RunInstance { State=RunStates.WaitingRecovery, RecoveryWindowMinutes=300, RecoveryResetTicks=now.AddHours(1).UtcTicks } };
            var pending = new QueueTaskView { Task = new TaskItem { TaskId="b", Name="候选任务", Enabled=true, State=TaskStates.Waiting, ScopeKey="scope", ReservePercent=10 }, WaitingReason="5 小时剩余 5%，不高于预留线", HasNext=true, Next=now.AddHours(1) };
            var ready = new QueueTaskView { Task = new TaskItem { TaskId="c", Enabled=true, State=TaskStates.Waiting, Order=5 }, CanStartNow=true };
            var sample = new QuotaTargetView { HasSample=true, ScopeKey="scope", FetchedUtcTicks=now.UtcTicks };
            sample.Windows.Add(new WindowLimit { Minutes=300, Used=95, Reset=now.AddHours(1) });
            sample.Windows.Add(new WindowLimit { Minutes=10080, Used=98, Reset=now.AddHours(3) });
            Check(QueueOverview.Candidate(new[] {active,pending,ready}) == ready, "ready candidate takes precedence");
            Check(QueueOverview.Candidate(new[] {active,pending}) == pending, "candidate skips active");
            string result = QueueOverview.Recovery(active,sample,now);
            Check(result.Contains(now.AddHours(3).ToLocalTime().ToString("MM-dd HH:mm")) && result.Contains("不保证"), "latest of multiple blocked cycles and caveat");
            var summary = new QueueSummaryInfo { ActiveTaskId="a", ActiveTaskName="当前任务", ActiveState=RunStates.WaitingRecovery };
            string text = QueueOverview.Describe(summary,new[] {active,pending},sample,now);
            Check(text.Contains("当前任务") && text.Contains("候选任务") && text.Contains("预留线") && text.Contains("候选复查"), "overview supplies current next reason and recheck");
            sample.FetchedUtcTicks=now.AddMinutes(-2).UtcTicks;
            Check(QueueOverview.Recovery(pending,sample,now).Contains("旧数据"), "stale data never predicts");
            sample.FetchedUtcTicks=now.UtcTicks; sample.ScopeKey="different";
            Check(QueueOverview.Recovery(pending,sample,now).Contains("待核对"), "mismatched account never predicts");
            sample.ScopeKey="scope"; sample.Windows[0].Reset=now.AddMinutes(-1);
            Check(QueueOverview.Recovery(pending,sample,now).Contains("服务端确认"), "old cycle never predicts");
            Console.WriteLine("QUEUE OVERVIEW TESTS OK");
        }
    }
}