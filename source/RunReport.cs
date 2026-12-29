using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace ChatGPTQuota
{
    // Offline, sanitised per-task report. By default only status and statistics are exported:
    // prompt text, final reply, acceptance criteria and credentials are never included.
    static class RunReport
    {
        public sealed class Result
        {
            public string HtmlPath = "";
            public string CsvPath = "";
            public int Runs = 0;
            public string Error = "";
        }

        static string H(string value) { return WebUtility.HtmlEncode(value ?? ""); }

        static string CsvCell(string value)
        {
            string text = value ?? "";
            // Prevent spreadsheet formula execution for cells starting with = + - @ tab or CR.
            if (text.Length > 0)
            {
                char first = text[0];
                if (first == '=' || first == '+' || first == '-' || first == '@' || first == '\t' || first == '\r')
                    text = "'" + text;
            }
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }

        public static Result Write(TaskItem task, IEnumerable<RunInstance> source, int days, string htmlPath)
        {
            int safeDays = Math.Max(1, Math.Min(3650, days));
            DateTime toDate = DateTime.Now.Date;
            DateTime fromDate = toDate.AddDays(-(safeDays - 1));
            string label = "近 " + safeDays + " 天（" + fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 至 " +
                toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "，本地日期）";
            return WriteCore(task, source, fromDate, toDate, label, htmlPath);
        }

        // Inclusive local-date range selected by the user in the report dialog.
        public static Result Write(TaskItem task, IEnumerable<RunInstance> source, DateTime fromDate, DateTime toDate, string htmlPath)
        {
            fromDate = fromDate.Date;
            toDate = toDate.Date;
            if (fromDate > toDate)
            {
                var invalid = new Result();
                invalid.Error = "开始日期不能晚于结束日期。";
                return invalid;
            }
            string label = "按任务与日期筛选（" + fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " 至 " +
                toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "，本地日期）";
            return WriteCore(task, source, fromDate, toDate, label, htmlPath);
        }

        static long LocalDateUtcTicks(DateTime date)
        {
            DateTime local = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified);
            return TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local).Ticks;
        }

        static Result WriteCore(TaskItem task, IEnumerable<RunInstance> source, DateTime fromDate, DateTime toDate, string rangeLabel, string htmlPath)
        {
            var result = new Result();
            try
            {
                if (task == null) { result.Error = "找不到任务。"; return result; }
                if (String.IsNullOrEmpty(htmlPath)) { result.Error = "未选择保存位置。"; return result; }
                long startTicks = LocalDateUtcTicks(fromDate);
                long endTicks = LocalDateUtcTicks(toDate.AddDays(1));
                var runs = (source ?? new List<RunInstance>()).Where(r => r != null && r.TaskId == task.TaskId)
                    .Where(r => { long stamp = r.StartedUtcTicks > 0 ? r.StartedUtcTicks : r.EndedUtcTicks; return stamp >= startTicks && stamp < endTicks; })
                    .OrderByDescending(r => r.EndedUtcTicks > 0 ? r.EndedUtcTicks : r.StartedUtcTicks).ToList();
                result.Runs = runs.Count;
                result.HtmlPath = htmlPath;
                result.CsvPath = Path.ChangeExtension(htmlPath, ".csv");
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(htmlPath)));

                var html = new StringBuilder();
                html.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
                html.Append("<title>任务运行报告 · ").Append(H(task.TaskId)).Append("</title><style>");
                html.Append("body{font-family:'Segoe UI','Microsoft YaHei UI',sans-serif;color:#1c2b3a;background:#f5f8fb;margin:0;padding:28px;line-height:1.6}");
                html.Append("main{max-width:1100px;margin:0 auto;background:#fff;border:1px solid #d9e3ec;border-radius:12px;padding:26px 30px}");
                html.Append("h1{font-size:22px;margin:0 0 4px}h2{font-size:16px;margin:24px 0 10px}p.meta{color:#55687c;margin:0 0 18px;font-size:13px}");
                html.Append("table{border-collapse:collapse;width:100%;font-size:12.5px}th,td{border:1px solid #d9e3ec;padding:7px 8px;text-align:left;vertical-align:top;word-break:break-word}th{background:#eef4f9}");
                html.Append(".stats{display:flex;gap:12px;flex-wrap:wrap;margin:12px 0}.stat{border:1px solid #d9e3ec;border-radius:8px;padding:8px 14px;background:#f8fbfd}.stat b{font-size:18px;display:block}");
                html.Append(".hint{color:#55687c;font-size:12.5px;margin-top:10px}@media print{body{background:#fff;padding:0}main{border:0;padding:0}}");
                html.Append("</style></head><body><main>");
                html.Append("<h1>任务运行报告</h1>");
                html.Append("<p class=\"meta\">任务：").Append(H(task.Name)).Append("（").Append(H(task.TaskId)).Append("）　·　");
                html.Append("触发方式：").Append(H(QueueModel.TriggerLabel(task.TriggerType))).Append("　·　");
                html.Append("统计数据生成于 ").Append(H(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)));
                html.Append("　·　范围：").Append(H(rangeLabel)).Append("</p>");

                int ok = runs.Count(r => r.State == RunStates.Succeeded);
                int failed = runs.Count(r => r.State == RunStates.Failed);
                int att = runs.Count(r => r.State == RunStates.NeedsAttention);
                int cancelled = runs.Count(r => r.State == RunStates.Cancelled);
                html.Append("<div class=\"stats\">")
                    .Append("<div class=\"stat\"><b>").Append(runs.Count).Append("</b>运行总数</div>")
                    .Append("<div class=\"stat\"><b>").Append(ok).Append("</b>成功</div>")
                    .Append("<div class=\"stat\"><b>").Append(failed).Append("</b>失败</div>")
                    .Append("<div class=\"stat\"><b>").Append(att).Append("</b>待人工处理</div>")
                    .Append("<div class=\"stat\"><b>").Append(cancelled).Append("</b>已取消</div></div>");
                html.Append("<p class=\"hint\">默认仅导出状态与统计，不含提示词、原始输出、凭据或完整会话内容。额度变动可能受其他设备影响，不作为单任务精确扣费依据。</p>");

                html.Append("<h2>运行记录</h2><table><thead><tr><th>运行编号</th><th>状态</th><th>开始</th><th>结束</th><th>耗时</th><th>尝试/续做</th><th>线程标识（末段）</th><th>结果摘要</th><th>交付物</th><th>额度快照（前 → 后）</th></tr></thead><tbody>");
                if (runs.Count == 0)
                    html.Append("<tr><td colspan=\"10\">所选时间范围内没有运行记录。</td></tr>");
                foreach (RunInstance r in runs)
                {
                    html.Append("<tr>");
                    html.Append("<td>").Append(H(r.RunId)).Append("</td>");
                    html.Append("<td>").Append(H(QueueModel.StateLabel(r.State))).Append("</td>");
                    html.Append("<td>").Append(H(TaskTime(r.StartedUtcTicks))).Append("</td>");
                    html.Append("<td>").Append(H(TaskTime(r.EndedUtcTicks))).Append("</td>");
                    html.Append("<td>").Append(H(QueueModel.FormatDuration(r.StartedUtcTicks, r.EndedUtcTicks))).Append("</td>");
                    html.Append("<td>").Append(r.Attempt).Append(" / ").Append(r.Continuations).Append("</td>");
                    html.Append("<td>").Append(H(TaskText.ShortId(r.ThreadId))).Append("</td>");
                    html.Append("<td>").Append(H(QueueModel.MaskText(r.Summary, 500))).Append("</td>");
                    html.Append("<td>").Append(H(r.ArtifactsFound == null || r.ArtifactsFound.Count == 0 ? "—" : String.Join("；", r.ArtifactsFound.ToArray()))).Append("</td>");
                    html.Append("<td>").Append(H(QueueModel.QuotaText(r.QuotaBefore) + " → " + QueueModel.QuotaText(r.QuotaAfter))).Append("</td>");
                    html.Append("</tr>");
                }
                html.Append("</tbody></table>");
                html.Append("<p class=\"hint\">记录保留期 30 天；本报告为离线单文件，可直接打印或另存为 PDF。CSV 同目录导出，单元格已按文本转义以防公式执行。</p>");
                html.Append("</main></body></html>");
                var utf8 = new UTF8Encoding(false);
                File.WriteAllText(htmlPath, html.ToString(), utf8);

                var csv = new StringBuilder();
                csv.AppendLine(String.Join(",", new[] { "任务编号", "任务名称", "运行编号", "状态", "开始（本地）", "结束（本地）", "耗时", "尝试", "续做", "线程标识末段", "结果摘要", "交付物", "额度变化" }.Select(CsvCell)));
                foreach (RunInstance r in runs)
                {
                    csv.AppendLine(String.Join(",", new[] {
                        task.TaskId, task.Name, r.RunId, QueueModel.StateLabel(r.State), TaskTime(r.StartedUtcTicks), TaskTime(r.EndedUtcTicks),
                        QueueModel.FormatDuration(r.StartedUtcTicks, r.EndedUtcTicks), r.Attempt.ToString(CultureInfo.InvariantCulture), r.Continuations.ToString(CultureInfo.InvariantCulture),
                        TaskText.ShortId(r.ThreadId), QueueModel.MaskText(r.Summary, 500),
                        r.ArtifactsFound == null ? "" : String.Join("；", r.ArtifactsFound.ToArray()),
                        QueueModel.QuotaText(r.QuotaBefore) + " → " + QueueModel.QuotaText(r.QuotaAfter)
                    }.Select(CsvCell)));
                }
                File.WriteAllText(result.CsvPath, csv.ToString(), new UTF8Encoding(true));
                return result;
            }
            catch (IOException ex) { result.Error = "写入报告失败：" + ex.Message; return result; }
            catch (UnauthorizedAccessException ex) { result.Error = "没有权限写入报告：" + ex.Message; return result; }
            catch (ArgumentOutOfRangeException) { result.Error = "日期范围无效。"; return result; }
            catch (ArgumentException ex) { result.Error = "保存路径无效：" + ex.Message; return result; }
            catch (NotSupportedException ex) { result.Error = "保存路径无效：" + ex.Message; return result; }
        }

        static string TaskTime(long ticks)
        {
            return ticks > 0 ? QueueTime.LocalLabel(ticks, "yyyy-MM-dd HH:mm:ss") : "—";
        }
    }
}
