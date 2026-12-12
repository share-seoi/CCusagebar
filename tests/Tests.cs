using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace CCusagebar
{
    internal static class Tests
    {
        private static int assertions;
        // Entirely fabricated usage values and timestamps; no captured account response.
        private const string Payload = "{\"five_hour\":{\"utilization\":25,\"resets_at\":\"2030-01-01T17:00:00.123456+00:00\"},\"seven_day\":{\"utilization\":40,\"resets_at\":\"2030-01-08T12:00:00.654321+00:00\"}}";

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                var now = new DateTime(2030, 1, 1, 12, 0, 0, DateTimeKind.Utc);
                var groupJson = @"{""status"":""SUCCESS"",""command"":{""name"":""usage"",""data"":{""groups"":[
                    {""name"":""First"",""buckets"":[{""window"":""weekly"",""remaining_fraction"":0,""reset_time"":""1970-01-01T00:00:00Z""},
                    {""window"":""5h"",""remaining_fraction"":0.42,""reset_time"":""2030-01-02T00:00:00Z""}]},
                    {""name"":""Second"",""buckets"":[{""window"":""weekly"",""remaining_fraction"":1}]}]}}}";
                var all = AntigravityUsage.Parse(groupJson, now);
                var groups = all.Groups;
                var plain = AntigravityUsage.Parse(@"{""groups"":[{""name"":""A"",""buckets"":[
                    {""disabled"":true,""window"":""weekly"",""remaining_fraction"":1},
                    {""enabled"":false,""window"":""5h"",""remainingFraction"":1},
                    {""window"":""5h"",""remainingFraction"":0,""resetTime"":""2030-01-02T00:00:00Z""}]}]}", now);
                Check(plain.Windows.Count == 1 && plain.Windows[0].RemainingPercent == 0 && plain.Windows[0].ResetsAt.HasValue, "active zero and alternate fields");
                Expect(() => AntigravityUsage.Parse(groupJson.Replace("SUCCESS", "ERROR"), now), "failed envelope");
                var root = Path.Combine(args[0], "activity");
                var dir = Directory.CreateDirectory(Path.Combine(root, "antigravity")).FullName;
                var db = Path.Combine(dir, "conversation_summaries.db");
                File.WriteAllText(db, "");
                File.SetLastWriteTimeUtc(db, now.AddSeconds(-1));
                Check(!AntigravityUsage.NeedsRefresh(all, now, now.AddMinutes(5), root), "idle skip");
                Check(AntigravityUsage.NeedsRefresh(all, now, now.AddMinutes(15), root), "idle deadline");
                Check(AntigravityUsage.NeedsRefresh(all, now.AddHours(12).AddMinutes(-1), now.AddHours(12), root), "reset deadline");
                File.SetLastWriteTimeUtc(db, now.AddSeconds(1));
                Check(AntigravityUsage.NeedsRefresh(all, now, now.AddMinutes(5), root), "recent activity");
                Check(AntigravityUsage.NeedsRefresh(all, now, now.AddMinutes(5), dir), "missing layout");
                File.Delete(db);
                Check(groups.Count == 2 && groups[1].PlanType == "Second", "model groups kept separate");
                Check(groups[0].Windows[0].ShortLabel == "5h" && groups[0].Windows[0].RemainingPercent == 42, "5h remaining fraction");
                Check(groups[0].Windows[1].RemainingPercent == 0 && groups[0].Windows[1].ResetsAt == null, "empty bucket and unknown reset");
                Expect(() => AntigravityUsage.Parse("{}", now), "missing Antigravity quotas");
                Check(ProviderApps.ProviderForPath(@"C:\Apps\Antigravity\Antigravity.exe") == UsageProvider.Antigravity, "Antigravity foreground");
                var snapshot = ClaudeLiveFetcher.ParseUsage(Payload, now);
                Check(snapshot.Windows.Count == 2 && snapshot.OverallRemainingPercent == 60, "API percentages");
                Check(snapshot.Windows[1].RemainingPercent == 60, "weekly remaining");
                Check(snapshot.Windows[0].ShortLabel == "5h" && snapshot.Windows[1].ShortLabel == "W", "short labels");
                Check(snapshot.Windows[0].ResetsAt.HasValue && snapshot.Windows[0].ResetsAt.Value.Kind == DateTimeKind.Utc, "fractional ISO reset date");
                Check(ClaudeLiveFetcher.ParseUsage("{\"five_hour\":{\"utilization\":0},\"seven_day\":null}", now).OverallRemainingPercent == 100, "zero is valid");
                Expect(() => ClaudeLiveFetcher.ParseUsage("{}", now), "missing windows");
                Expect(() => ClaudeLiveFetcher.ParseUsage("{\"five_hour\":{\"utilization\":\"20\"}}", now), "string utilization rejected");
                Expect(() => ClaudeLiveFetcher.ParseUsage("{\"five_hour\":{\"utilization\":-1}}", now), "negative utilization rejected");
                Expect(() => ClaudeLiveFetcher.ParseUsage("{\"five_hour\":{\"utilization\":200}}", now), "invalid utilization rejected");
                Expect(() => ClaudeLiveFetcher.ParseUsage("not JSON", now), "invalid JSON");
                var credentials = ClaudeLiveFetcher.ParseCodeCredentials("{\"claudeAiOauth\":{\"accessToken\":\"synthetic-token\",\"expiresAt\":1893499200000}}");
                Check(credentials.AccessToken == "synthetic-token" && credentials.ExpiresAt.HasValue, "Code credentials parsed");
                Check(ClaudeLiveFetcher.ParseCodeCredentials("{}") == null, "missing credentials");
                Check(new ClaudeToken("synthetic", now.AddSeconds(59), "test").IsExpired(now), "expiry margin");
                Check(SessionWatcher.IsAppCloseOnly(0x1), "updater close relaunches");
                Check(!SessionWatcher.IsAppCloseOnly(0x80000001L) && !SessionWatcher.IsAppCloseOnly(0), "logoff/shutdown does not relaunch");
                Check(!UsageApplicationContext.IsStale(new UsageSnapshot(snapshot.Windows, null, now.AddMinutes(-3)), now), "3-minute-old record stays opaque despite API failure");
                Check(UsageApplicationContext.IsStale(new UsageSnapshot(snapshot.Windows, null, now.AddMinutes(-11)), now), "11-minute-old record fades");
                Check(UsageApplicationContext.IsStale(null, now), "missing record fades");
                // Fabricated Codex payloads: Plus returns 5h + weekly, weekly-only accounts return one window.
                var plusLive = RateLimitParser.ParseResponseObject((Dictionary<string, object>)Json.TryParse(
                    "{\"result\":{\"rateLimits\":{\"primary\":{\"usedPercent\":30,\"windowDurationMins\":300,\"resetsAt\":1893499200},\"secondary\":{\"usedPercent\":10,\"windowDurationMins\":10080,\"resetsAt\":1894000000}}}}"), now);
                Check(string.Join(",", plusLive.Windows.Select(w => w.ShortLabel + w.RemainingPercent)) == "5h70,W90", "Codex Plus live shows 5h and W");
                var weeklyLive = RateLimitParser.ParseResponseObject((Dictionary<string, object>)Json.TryParse(
                    "{\"result\":{\"rateLimits\":{\"primary\":{\"usedPercent\":4,\"windowDurationMins\":10080,\"resetsAt\":1894000000}}}}"), now);
                Check(weeklyLive.Windows.Count == 1 && weeklyLive.Windows[0].ShortLabel == "W", "weekly-only Codex account gets one W battery");
                var plusLocal = RateLimitParser.ParseSessionEventLine(
                    "{\"timestamp\":\"2030-01-01T12:00:00Z\",\"payload\":{\"type\":\"token_count\",\"rate_limits\":{\"primary\":{\"used_percent\":30,\"window_minutes\":300,\"resets_at\":1893499200},\"secondary\":{\"used_percent\":10,\"window_minutes\":10080,\"resets_at\":1894000000}}}}");
                Check(string.Join(",", plusLocal.Windows.Select(w => w.ShortLabel)) == "5h,W", "Codex Plus session record shows 5h and W");
                var weekly = new List<Gauge> { new Gauge { Label = "W", RemainingPercent = 96 } };
                var unlabeled = new List<Gauge> { new Gauge { Label = "개인 한도", RemainingPercent = 96 } };
                Check(BatteryRenderer.Width(1f, weekly) > BatteryRenderer.Width(1f, unlabeled), "single weekly battery reserves room for its W label");
                Check(BatteryRenderer.Width(1f, new List<Gauge>()) == BatteryRenderer.Width(1f, unlabeled), "empty widget has no label space");
                Check(UsageApplicationContext.ClaudeShownInterval == TimeSpan.FromMinutes(1) && UsageApplicationContext.ClaudeHiddenInterval == TimeSpan.FromMinutes(3), "Claude poll intervals");

                int calls = 0, reads = 0;
                var fakeResponse = new ClaudeUsageResponse { StatusCode = 200, Body = Payload };
                var fetcher = new ClaudeLiveFetcher(() => { reads++; return new ClaudeToken("synthetic", null, "test"); },
                    token => { calls++; return fakeResponse; }, () => now);
                Check(fetcher.FetchSynchronously().OverallRemainingPercent == 60 && calls == 1, "successful fetch");
                now = now.AddSeconds(20);
                fetcher.FetchSynchronously();
                Check(reads == 2, "20-second refresh and renewed token re-read");
                now = now.AddSeconds(61);
                fakeResponse = new ClaudeUsageResponse { StatusCode = 401, Body = "SECRET-MUST-NOT-APPEAR" };
                var error = Expect(() => fetcher.FetchSynchronously(), "authentication error");
                Check(!error.Contains("SECRET") && error.Contains("401"), "error body redacted");
                now = now.AddSeconds(61);
                fakeResponse = new ClaudeUsageResponse { StatusCode = 429, RetryAfter = "300" };
                Expect(() => fetcher.FetchSynchronously(), "429 handled");
                int limitedCalls = calls;
                now = now.AddSeconds(299);
                Expect(() => fetcher.FetchSynchronously(), "Retry-After cooldown");
                Check(calls == limitedCalls, "429 cannot be bypassed");
                now = now.AddSeconds(2);
                fakeResponse = new ClaudeUsageResponse { StatusCode = 200, Body = Payload };
                fetcher.FetchSynchronously();
                Check(calls == limitedCalls + 1, "recovers after cooldown");
                Check(UsageApplicationContext.ClaudeSwitchRefreshAge == TimeSpan.FromMinutes(1), "switching to Claude refreshes at most once a minute");

                // 429 without Retry-After: 1, 2, 4, then capped at 5 minutes; a success resets it.
                // Each wait is counted second by second until a request goes out again (and is limited again).
                var waits = new List<int>();
                fakeResponse = new ClaudeUsageResponse { StatusCode = 429 };
                Expect(() => fetcher.FetchSynchronously(), "429 backoff");
                for (int i = 0; i < 4; i++)
                {
                    int sent = calls, seconds = 0;
                    do
                    {
                        now = now.AddSeconds(1);
                        seconds++;
                        try { fetcher.FetchSynchronously(); } catch (LiveUsageException) { }
                    } while (calls == sent);
                    waits.Add(seconds);
                }
                Check(waits.SequenceEqual(new[] { 60, 120, 240, 300 }), "429 backoff 1, 2, 4, 5 minutes: " + string.Join(",", waits));
                now = now.AddMinutes(10);
                fakeResponse = new ClaudeUsageResponse { StatusCode = 200, Body = Payload };
                fetcher.FetchSynchronously();
                fakeResponse = new ClaudeUsageResponse { StatusCode = 429 };
                Expect(() => fetcher.FetchSynchronously(), "429 after success");
                now = now.AddSeconds(ClaudeLiveFetcher.InitialBackoffSeconds - 1);
                limitedCalls = calls;
                Expect(() => fetcher.FetchSynchronously(), "backoff reset to a minute");
                Check(calls == limitedCalls, "backoff reset holds its minute");
                now = now.AddSeconds(2);
                fakeResponse = new ClaudeUsageResponse { StatusCode = 200, Body = Payload };
                fetcher.FetchSynchronously();
                Check(calls == limitedCalls + 1, "backoff reset recovers after a minute");

                Check(ClaudeLiveFetcher.RetryTime(now.AddMinutes(20).ToString("R"), now, 120) == now.AddMinutes(20), "HTTP date retry header");
                Check(ClaudeLiveFetcher.RetryTime("NaN", now, 120) == now.AddSeconds(120), "invalid retry header");
                Check(ClaudeLiveFetcher.RetryTime("1", now, 120) == now.AddSeconds(120), "minimum backoff respected");
                foreach (var code in new[] { 403, 500, 302 })
                {
                    now = now.AddMinutes(20);
                    fakeResponse = new ClaudeUsageResponse { StatusCode = code, Body = "SECRET" };
                    Check(Expect(() => fetcher.FetchSynchronously(), "HTTP error").Contains(code.ToString()), "HTTP status preserved");
                }
                var expired = new ClaudeLiveFetcher(() => new ClaudeToken("synthetic", now, "test"),
                    token => { throw new Exception("must not send"); }, () => now);
                Expect(() => expired.FetchSynchronously(), "expired token makes no request");
                var missing = new ClaudeLiveFetcher(() => null, token => { throw new Exception("must not send"); }, () => now);
                Expect(() => missing.FetchSynchronously(), "missing token makes no request");
                var fallback = ClaudeUsageStore.ParseHistory("{\"samples\":[{\"t\":1,\"u\":{\"fh\":85,\"sd\":22}}]}", now);
                Check(fallback.Windows[0].UsedPercent == 85, "old local history is not invented as zero");
                Check(!Json.Serialize(snapshot.ToJson()).Contains("synthetic"), "snapshot has no credentials");
                Check(ProviderApps.IsProviderApp(UsageProvider.Claude, @"C:\Program Files\WindowsApps\Claude_1\app\Claude.exe"), "Store desktop detected");
                Check(!ProviderApps.IsProviderApp(UsageProvider.Claude, @"C:\Users\test\AppData\Roaming\Claude\claude-code\1\claude.exe"), "CLI excluded");
                Check(ProviderApps.IsProviderApp(UsageProvider.Codex, @"C:\Program Files\WindowsApps\OpenAI.Codex_1\app\ChatGPT.exe"), "current Codex Desktop detected");
                Check(!ProviderApps.IsProviderApp(UsageProvider.Codex, @"C:\Program Files\WindowsApps\OpenAI.ChatGPT_1\app\ChatGPT.exe"), "ordinary ChatGPT excluded");
                Check(!ProviderApps.IsProviderApp(UsageProvider.Codex, @"C:\Users\test\AppData\Local\OpenAI\Codex\bin\version\codex.exe"), "Codex CLI excluded from desktop watcher");

                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
                Application.EnableVisualStyles();
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                TestCoordinator(snapshot);
                foreach (UsageProvider provider in Enum.GetValues(typeof(UsageProvider)))
                {
                    var only = new[] { provider };
                    Check(UsageApplicationContext.DetailProviders(only).SequenceEqual(only), "single card " + provider);
                }
                RenderPopup(snapshot, args[0]);
                Console.WriteLine("PASS: " + assertions + " assertions; light/dark popup and battery renders saved.");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }

        private static void TestCoordinator(UsageSnapshot snapshot)
        {
            var statuses = new System.Collections.Concurrent.ConcurrentQueue<string>();
            int liveCalls = 0;
            using (var coordinator = new UsageCoordinator(() => snapshot,
                () => { Interlocked.Increment(ref liveCalls); throw new LiveUsageException("synthetic auth failure"); }, "Test", "local", "live", TimeSpan.FromSeconds(10)))
            {
                coordinator.StatusChanged += (status, health) => statuses.Enqueue(status + ":" + health);
                coordinator.Start(null);
                PumpUntil(() => statuses.Any(status => status.Contains("synthetic auth failure")));
                coordinator.RefreshLive(true);
                coordinator.RequestLocalRefresh();
                Pump(150);
                Check(statuses.Last().Contains("조회 실패"), "explicit failure");
                Check(liveCalls == 1, "manual request cannot bypass coordinator's 20-second interval");
                Check(statuses.Last().Contains("synthetic auth failure") && statuses.Last().EndsWith("Degraded"), "local poll preserves API failure");
                coordinator.Stop();
            }
            int attempts = 0;
            int successes = 0;
            using (var ag = new UsageCoordinator(null, () => { Interlocked.Increment(ref attempts); return snapshot; },
                "Antigravity", "", "CLI", TimeSpan.FromMinutes(5)))
            {
                ag.NeedsRefresh = (cached, attempt, now) => false;
                ag.StatusChanged += (status, health) => { if (health == ConnectionHealth.Ok) successes++; };
                ag.Start(null);
                PumpUntil(() => successes == 1);
                ag.RefreshLive(false);
                Pump(50);
                Check(attempts == 1, "idle activity gate skips automatic refresh");
                ag.RefreshLive(true);
                ag.RefreshLive(true);
                PumpUntil(() => successes == 2);
                Check(attempts == 2, "manual lookup bypasses idle gate without duplicate calls");
            }
            int codexCalls = 0;
            var codexStatuses = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using (var coordinator = new UsageCoordinator(() => null,
                () => { Interlocked.Increment(ref codexCalls); return snapshot; }, "Test", "local", "Codex 계정 API", TimeSpan.FromSeconds(10)))
            {
                coordinator.StatusChanged += (status, health) => codexStatuses.Enqueue(status + ":" + health);
                coordinator.Start(null);
                PumpUntil(() => codexStatuses.Any(status => status.EndsWith("Ok")));
                Check(codexStatuses.Last().StartsWith("Codex 계정 API · 마지막 조회 ") && codexStatuses.Last().EndsWith(":Ok"), "live success shows its lookup time");
                coordinator.RefreshLiveIfOlderThan(TimeSpan.FromMinutes(1));
                Pump(150);
                Check(codexCalls == 1, "switching back within a minute does not start another Codex lookup");
                coordinator.Stop();
            }
            int closedCalls = 0;
            var closedStatuses = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using (var coordinator = new UsageCoordinator(() => snapshot,
                () => { Interlocked.Increment(ref closedCalls); return snapshot; }, "Test", "local", "live", TimeSpan.FromSeconds(10)))
            {
                coordinator.StatusChanged += (status, health) => closedStatuses.Enqueue(status);
                coordinator.StartBackground(null, TimeSpan.FromMinutes(1));
                PumpUntil(() => closedStatuses.Any(status => status == "local · 앱 꺼짐 · 1분마다 확인"));
                coordinator.RefreshLive(true);
                coordinator.RefreshLiveIfOlderThan(TimeSpan.Zero);
                Pump(150);
                Check(closedCalls == 0 && coordinator.IsBackground, "closed app reads local history only");
                coordinator.Start(null);
                PumpUntil(() => closedCalls == 1);
                Check(!coordinator.IsBackground, "launching the app resumes live lookups");
                coordinator.Stop();
            }
            using (var release = new ManualResetEvent(false))
            using (var coordinator = new UsageCoordinator(() => null,
                () => { release.WaitOne(2000); return snapshot; }, "Test", "local", "live", TimeSpan.FromSeconds(10)))
            {
                int delivered = 0;
                coordinator.SnapshotChanged += value => delivered++;
                coordinator.Start(null);
                coordinator.Stop();
                release.Set();
                Pump(150);
                Check(delivered == 0, "stopped coordinator ignores late responses");
            }
        }

        private static void RenderPopup(UsageSnapshot snapshot, string directory)
        {
            var claudeState = new ProviderUsageState { Snapshot = snapshot, Status = "Claude 계정 API · 마지막 조회 오후 8:01:05", Health = ConnectionHealth.Ok };
            var codexState = new ProviderUsageState {
                Snapshot = new UsageSnapshot(new List<UsageWindow> { new UsageWindow("주간 한도", 20, 10080, DateTime.UtcNow.AddDays(5)) }, "test-plan", DateTime.UtcNow),
                Status = "Codex 계정 API · 마지막 조회 오후 7:29:42", Health = ConnectionHealth.Ok };
            foreach (var dark in new[] { false, true })
            foreach (var renderScale in new[] { 1f, 1.25f, 1.5f, 2f })
            foreach (var error in new[] { false, true })
            {
                claudeState.Status = error ? "Claude 토큰 인증 실패 (HTTP 401) · Claude 앱 로그인 확인 필요 · 마지막 기록 표시" : "Claude 계정 API · 마지막 조회 오후 8:01:05";
                claudeState.Health = error ? ConnectionHealth.Degraded : ConnectionHealth.Ok;
                var suffix = (renderScale == 1f ? "" : "-" + (int)(renderScale * 100)) + (error ? "-error" : "");
                using (var popup = new DetailsPopup(provider => provider == UsageProvider.Claude ? claudeState : codexState, provider => provider == UsageProvider.Codex))
                {
                    var pair = new[] { UsageProvider.Codex, UsageProvider.Claude };
                    var cards = UsageApplicationContext.DetailProviders(pair);
                    Check(cards.SequenceEqual(pair), "both running");
                    popup.SetCards(cards, new string[0], null);
                    popup.ShowAbove(new Rectangle(-2000, -2000, 100, 50), renderScale, dark);
                    popup.Hide();
                    using (var image = new Bitmap(popup.Width, popup.Height))
                    {
                        popup.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                        image.Save(Path.Combine(directory, (dark ? "popup-dark" : "popup-light") + suffix + ".png"));
                    }
                }
                if (!error)
                {
                    foreach (var singleProvider in new[] { UsageProvider.Codex, UsageProvider.Claude })
                    {
                        using (var popup = new DetailsPopup(provider => {
                            Check(provider == singleProvider, "closed app must not be measured or drawn");
                            return provider == UsageProvider.Claude ? claudeState : codexState;
                        }, provider => true))
                        {
                            popup.SetCards(new[] { singleProvider }, new string[0], null);
                            popup.ShowAbove(new Rectangle(-2000, -2000, 100, 50), renderScale, dark);
                            using (var image = new Bitmap(popup.Width, popup.Height))
                            {
                                popup.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                                image.Save(Path.Combine(directory, singleProvider + (dark ? "-dark" : "-light") + suffix + ".png"));
                            }
                        }
                    }
                }
                if (!error)
                {
                    var agState = new ProviderUsageState { Snapshot = snapshot, Health = ConnectionHealth.Degraded, Status = "조회 실패 · CLI 로그인 확인 필요\n마지막 기록 표시" };
                    using (var popup = new DetailsPopup(provider => provider == UsageProvider.Antigravity ? agState : provider == UsageProvider.Codex ? codexState : claudeState,
                        provider => provider == UsageProvider.Antigravity))
                    {
                        var triple = UsageApplicationContext.DetailProviders(new[] { UsageProvider.Antigravity, UsageProvider.Claude, UsageProvider.Codex });
                        Check(triple.Length == 3 && triple[2] == UsageProvider.Antigravity, "all running cards");
                        popup.SetCards(new[] { UsageProvider.Antigravity }, new[] { "Gemini Models", "Claude and GPT models" }, "Gemini Models");
                        popup.ShowAbove(new Rectangle(-2000, -2000, 100, 50), renderScale, dark);
                        int singleWidth = popup.Width;
                        popup.SetCards(triple, new[] { "Gemini Models", "Claude and GPT models" }, "Gemini Models");
                        popup.Refresh(true);
                        var picker = popup.Controls.OfType<ComboBox>().Single();
                        Check(popup.Width > singleWidth && picker.Left > popup.Width * 0.65 && picker.Right < popup.Width, "third column picker");
                        Check(picker.Visible && picker.Items.Count == 2 && (string)picker.SelectedItem == "Gemini Models", "model group picker");
                        using (var image = new Bitmap(popup.Width, popup.Height))
                        {
                            popup.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                            image.Save(Path.Combine(directory, "antigravity-" + (dark ? "dark" : "light") + suffix + ".png"));
                        }
                    }
                }
                var codexGauges = new List<Gauge> { new Gauge { Label = "W", RemainingPercent = 75 } };
                var claudeGauges = new List<Gauge> { new Gauge { Label = "5h", RemainingPercent = 63 }, new Gauge { Label = "W", RemainingPercent = 12 } };
                var single = WidgetContent.Single(UsageProvider.Codex, codexGauges);
                using (var image = BatteryRenderer.Render(single, new Size(BatteryRenderer.Width(renderScale, single), (int)(48 * renderScale)), renderScale, dark, false))
                    image.Save(Path.Combine(directory, (dark ? "battery-dark" : "battery-light") + suffix + ".png"));
                var dual = WidgetContent.Single(UsageProvider.Claude, claudeGauges);
                using (var image = BatteryRenderer.Render(dual, new Size(BatteryRenderer.Width(renderScale, dual), (int)(48 * renderScale)), renderScale, dark, false))
                    image.Save(Path.Combine(directory, (dark ? "battery-dual-dark" : "battery-dual-light") + suffix + ".png"));
            }
            Check(true, "UI rendered");
        }

        private static void PumpUntil(Func<bool> condition)
        {
            var until = DateTime.UtcNow.AddSeconds(3);
            while (!condition() && DateTime.UtcNow < until) Pump(10);
            Check(condition(), "async completion");
        }
        private static void Pump(int milliseconds)
        {
            var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
            do { Application.DoEvents(); Thread.Sleep(5); } while (DateTime.UtcNow < until);
        }
        private static void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new Exception("FAIL: " + message);
        }
        private static string Expect(Action action, string message)
        {
            try { action(); } catch (LiveUsageException error) { Check(true, message); return error.Message; }
            throw new Exception("FAIL: " + message + " (no error)");
        }
    }
}
