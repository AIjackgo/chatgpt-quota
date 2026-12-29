using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace ChatGPTQuota
{
    public sealed class UsageReading
    {
        public int Minutes { get; set; }
        public double Used { get; set; }
        public long? Reset { get; set; }
    }

    public sealed class UsageSample
    {
        public long Time { get; set; }
        public List<UsageReading> Readings { get; set; }
    }

    sealed class UsageHistory
    {
        static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ChatGPTQuota", "history");
        static readonly DateTimeOffset Epoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public const int RetentionDays = 30;
        const int RetentionSeconds = RetentionDays * 24 * 3600;
        const int MaxSamples = 45000;
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 16000000 };
        string file;
        public List<UsageSample> Samples { get; private set; }

        public UsageHistory() { Samples = new List<UsageSample>(); }
        public static long Seconds(DateTimeOffset timestamp) { return (long)(timestamp - Epoch).TotalSeconds; }
        public static DateTimeOffset LocalTime(long seconds) { return Epoch.AddSeconds(seconds).ToLocalTime(); }

        public void ClearView()
        {
            file = null;
            Samples.Clear();
        }

        public void Record(QuotaData data)
        {
            string target = SampleFile(data);
            long now = Seconds(data.Fetched);
            if (!String.Equals(file, target, StringComparison.Ordinal))
            {
                ClearView();
                file = target;
                if (file != null)
                {
                    try
                    {
                        if (new FileInfo(file).Length < json.MaxJsonLength)
                            Samples = json.Deserialize<List<UsageSample>>(File.ReadAllText(file)) ?? new List<UsageSample>();
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                }
            }
            Samples = Samples.Where(s => s != null && s.Time >= now - RetentionSeconds && s.Time <= now &&
                s.Readings != null && s.Readings.TrueForAll(r => r != null && r.Used >= 0 && r.Used <= 100))
                .OrderBy(s => s.Time).ToList();
            var sample = new UsageSample {
                Time = now,
                Readings = data.Primary.Windows.Where(w => w.Minutes > 0 && w.Used.HasValue && !w.AwaitingReset)
                    .GroupBy(w => w.Minutes).Select(g => g.First())
                    .Select(w => new UsageReading { Minutes = w.Minutes, Used = w.Used.Value,
                        Reset = w.Reset.HasValue ? (long?)Seconds(w.Reset.Value) : null }).ToList()
            };
            if (sample.Readings.Count == 0) return;
            if (Samples.Count > 0 && Samples.Last().Time / 60 == now / 60 &&
                Samples.Last().Readings.Select(r => r.Reset).SequenceEqual(sample.Readings.Select(r => r.Reset)))
                Samples[Samples.Count - 1] = sample;
            else
                Samples.Add(sample);
            if (Samples.Count > MaxSamples) Samples.RemoveRange(0, Samples.Count - MaxSamples);
            Save();
        }

        static string SampleFile(QuotaData data)
        {
            string digest = ScopeKey(data);
            return digest == null ? null : Path.Combine(Folder, digest + ".json");
        }

        public static string ScopeKey(QuotaData data)
        {
            if (String.IsNullOrEmpty(data.AccountId) && String.IsNullOrEmpty(data.Account.Email)) return null;
            string identity = String.Join("\n", new[] { data.AccountId, data.Account.Email.ToLowerInvariant(),
                data.Account.Workspace, data.Account.WorkspaceName, data.Account.Plan, data.Primary.Id });
            using (var hash = SHA256.Create())
            {
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(identity))).Replace("-", "");
            }
        }

        void Save()
        {
            if (file == null) return;
            try
            {
                Directory.CreateDirectory(Folder);
                // Also prune inactive profiles, rather than retaining their snapshots indefinitely.
                foreach (string candidate in Directory.EnumerateFiles(Folder, "*.json"))
                {
                    string name = Path.GetFileNameWithoutExtension(candidate);
                    if (name.Length == 64 && name.All(Uri.IsHexDigit) &&
                        File.GetLastWriteTimeUtc(candidate) < DateTime.UtcNow.AddDays(-RetentionDays)) File.Delete(candidate);
                }
                File.WriteAllText(file + ".tmp", json.Serialize(Samples));
                if (File.Exists(file)) File.Replace(file + ".tmp", file, null);
                else File.Move(file + ".tmp", file);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
