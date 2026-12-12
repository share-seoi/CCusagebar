using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace CCusagebar
{
    internal static class AntigravityUsage
    {
        internal static bool NeedsRefresh(UsageSnapshot snapshot, DateTime attempt, DateTime now, string root)
        {
            var age = now - attempt;
            if (age < TimeSpan.Zero || age >= TimeSpan.FromMinutes(15)) return true;
            var groups = snapshot.Groups ?? new List<UsageSnapshot> { snapshot };
            if (groups.Any(g => g.Windows.Any(w => w.ResetsAt > attempt && w.ResetsAt <= now))) return true;

            // Only timestamps are needed. Unknown layouts fall back to regular polling.
            try
            {
                var db = Path.Combine(root, "antigravity", "conversation_summaries.db");
                if (!File.Exists(db)) return true;
                foreach (var folder in new[] { "antigravity", "antigravity-cli" })
                foreach (var name in new[] { "conversation_summaries.db", "conversation_summaries.db-wal", "conversations" })
                    if (File.GetLastWriteTimeUtc(Path.Combine(root, folder, name)) > attempt) return true;
                return false;
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }

        public static UsageSnapshot Fetch()
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"agy\bin\agy.exe");
            if (!File.Exists(path))
                throw new LiveUsageException("Antigravity CLI 설치 필요 (agy 1.5.22 이상)");
            var start = new ProcessStartInfo(path, "usage --json") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8, RedirectStandardError = true, RedirectStandardInput = true
            };
            using (var process = Process.Start(start))
            {
                process.StandardInput.Close();
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(25000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    throw new LiveUsageException("Antigravity 한도 조회 시간 초과");
                }
                if (process.ExitCode != 0 || !Task.WaitAll(new Task[] { output, error }, 2000))
                    throw new LiveUsageException("Antigravity CLI 로그인 및 버전 확인 필요");
                return Parse(output.Result, DateTime.UtcNow);
            }
        }

        internal static UsageSnapshot Parse(string json, DateTime now)
        {
            var root = Json.TryParse(json) as Dictionary<string, object>;
            var data = root;
            if (root != null && (root.ContainsKey("command") || root.ContainsKey("status")))
            {
                var command = Json.Object(root, "command");
                if (Json.Get(root, "status") as string != "SUCCESS" || Json.Get(command, "name") as string != "usage")
                    throw new LiveUsageException("CLI 로그인 확인 필요");
                data = Json.Object(command, "data");
            }
            var groups = new List<UsageSnapshot>();
            foreach (var group in Objects(data, "groups"))
            {
                var name = Json.Get(group, "name") as string;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var windows = new List<UsageWindow>();
                foreach (var bucket in Objects(group, "buckets"))
                {
                    if (Equals(Json.Get(bucket, "disabled"), true) || Equals(Json.Get(bucket, "enabled"), false)) continue;
                    string window = Json.Get(bucket, "window") as string;
                    if (window != "weekly" && window != "5h") continue;
                    var fraction = Json.Number(Json.Get(bucket, "remaining_fraction") ?? Json.Get(bucket, "remainingFraction"));
                    if (!fraction.HasValue || !(fraction >= 0 && fraction <= 1)) continue;
                    var reset = Json.ParseIsoDate((Json.Get(bucket, "reset_time") ?? Json.Get(bucket, "resetTime")) as string);
                    if (reset <= Json.FromUnixSeconds(0)) reset = null;
                    bool weekly = window == "weekly";
                    windows.Add(new UsageWindow(weekly ? "주간 한도" : "5시간 한도",
                        100 - (int)Math.Round(fraction.Value * 100, MidpointRounding.AwayFromZero),
                        weekly ? 10080 : 300, reset));
                }
                if (windows.Count > 0)
                    groups.Add(new UsageSnapshot(windows.OrderBy(w => w.WindowDurationMinutes).ToList(), name, now));
            }
            if (groups.Count == 0) throw new LiveUsageException("Antigravity 응답에서 백분율 한도를 찾을 수 없음");
            return new UsageSnapshot(groups[0].Windows, groups[0].PlanType, now, groups);
        }

        private static IEnumerable<Dictionary<string, object>> Objects(Dictionary<string, object> parent, string key)
        {
            var items = Json.Get(parent, key) as object[];
            return (items ?? new object[0]).OfType<Dictionary<string, object>>();
        }
    }
}
