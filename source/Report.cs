using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace ChatGPTQuota
{
    static class UsageReport
    {
        public static string Write(QuotaData data, List<UsageSample> samples, bool demo, bool stale, string destination = null)
        {
            var periods = data.Primary.Windows.Select(w => w.Minutes).Concat(
                samples.SelectMany(s => s.Readings.Select(r => r.Minutes))).Where(m => m > 0).Distinct().OrderBy(m => m);
            var model = new {
                demo = demo,
                stale = stale,
                generated = UsageHistory.Seconds(DateTimeOffset.Now),
                fetched = UsageHistory.Seconds(data.Fetched),
                source = data.Primary.Display,
                retention = UsageHistory.RetentionDays,
                periods = periods.ToArray(),
                current = data.Primary.Windows.Select(w => new object[] { w.Minutes, w.AwaitingReset ? null : w.Used,
                    w.Reset.HasValue ? (long?)UsageHistory.Seconds(w.Reset.Value) : null }).ToArray(),
                samples = samples.Select(s => new { t = s.Time,
                    r = s.Readings.Select(r => new object[] { r.Minutes, r.Used, r.Reset }).ToArray() }).ToArray()
            };
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16000000 };
            string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(serializer.Serialize(model)));
            string html;
            using (var stream = typeof(UsageReport).Assembly.GetManifestResourceStream("ChatGPTQuota.Report.html"))
            {
                if (stream == null) throw new InvalidOperationException("Embedded usage report is missing.");
                using (var reader = new StreamReader(stream, Encoding.UTF8)) html = reader.ReadToEnd();
            }
            if (destination == null)
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChatGPTQuota", "report");
                Directory.CreateDirectory(folder);
                destination = Path.Combine(folder, demo ? "usage-demo.html" : "usage.html");
            }
            File.WriteAllText(destination, html.Replace("__REPORT_DATA__", payload), new UTF8Encoding(false));
            return destination;
        }
    }
}
