using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace CCusagebar
{
    internal static class Program
    {
        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length > 0 && args[0].StartsWith("--print-", StringComparison.Ordinal))
            {
                try
                {
                    Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
                    Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
                    UsageSnapshot snapshot;
                    switch (args[0])
                    {
                        case "--print-antigravity-usage":
                            Console.WriteLine(Json.Serialize(AntigravityUsage.Fetch().Groups.Select(group => group.ToJson()).ToArray()));
                            return 0;
                        case "--print-claude-live-usage": snapshot = new ClaudeLiveFetcher().FetchSynchronously(); break;
                        case "--print-claude-usage": snapshot = new ClaudeUsageStore().LatestSnapshot(); break;
                        case "--print-live-usage": snapshot = new CodexLiveFetcher().FetchSynchronously(); break;
                        case "--print-usage": snapshot = new CodexLocalStore().LatestSnapshot(); break;
                        default: Console.Error.WriteLine("알 수 없는 진단 옵션"); return 2;
                    }
                    if (snapshot == null) { Console.Error.WriteLine("사용량 기록 없음"); return 1; }
                    Console.WriteLine(Json.Serialize(snapshot.ToJson()));
                    return 0;
                }
                catch (Exception error)
                {
                    // Only display our own sanitized errors, never credentials/HTTP bodies.
                    Console.Error.WriteLine(error is LiveUsageException || error is UsageStoreException
                        ? error.Message : "사용량 진단 실패 (" + error.GetType().Name + ")");
                    return 1;
                }
            }

            AppInfo.MigrateLegacyData();
            // 부팅 후 경과 시간으로 로그인 자동 실행인지 수동 실행인지 가늠한다.
            Log.Write("시작 · " + Application.ExecutablePath + " · 부팅 후 " + (Environment.TickCount / 1000) + "초"
                + (args.Length > 0 ? " · " + string.Join(" ", args) : ""));
            int delaySeconds;
            if (args.Length == 2 && args[0] == SessionWatcher.DelayedStartArgument
                && int.TryParse(args[1], out delaySeconds) && delaySeconds > 0 && delaySeconds <= 600)
            {
                // 다른 앱 업데이트로 닫힌 뒤 다시 켜지는 경우: 업데이트가 끝나도록 잠시 기다린다.
                Thread.Sleep(TimeSpan.FromSeconds(delaySeconds));
            }
            AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
                Log.Error("처리되지 않은 예외(프로세스 종료)", e.ExceptionObject as Exception);

            bool created;
            using (var mutex = new Mutex(true, @"Local\CCusagebar.Windows", out created))
            {
                if (!created)
                {
                    // 인수 없이 직접 실행(바로가기)했으면 켜진 위젯을 끈다. 자동 재실행 예약은 건드리지 않는다.
                    if (args.Length == 0 && SessionWatcher.RequestQuitOfRunningInstance())
                        Log.Write("이미 실행 중인 위젯에 종료 요청");
                    else
                        Log.Write("이미 실행 중인 위젯이 있어 종료");
                    return 0;
                }
                // UI 스레드 오류는 .NET 기본 오류 창 대신 기록만 남기고 계속 실행한다.
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (sender, e) => Log.Error("UI 스레드 예외", e.Exception);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
                using (new SessionWatcher())
                using (var context = new UsageApplicationContext()) Application.Run(context);
                mutex.ReleaseMutex();
            }
            Log.Write("정상 종료");
            return 0;
        }
    }

    internal sealed class UsageApplicationContext : ApplicationContext
    {
        private readonly AppSettings settings = AppSettings.Load();
        private readonly ProviderWatcher watcher = new ProviderWatcher();
        private readonly TaskbarWidget widget = new TaskbarWidget();
        private readonly Dictionary<UsageProvider, ProviderUsageState> states = new Dictionary<UsageProvider, ProviderUsageState>();
        private readonly Dictionary<UsageProvider, UsageCoordinator> coordinators = new Dictionary<UsageProvider, UsageCoordinator>();
        private readonly DetailsPopup popup;
        private readonly System.Windows.Forms.Timer clockTimer;
        private UsageProvider active;
        private List<UsageSnapshot> antigravityGroups = new List<UsageSnapshot>();

        // The usage endpoint rate-limits per token (HTTP 429), and the Claude app and Claude Code
        // poll it too. Poll often only while the widget shows Claude. Switching to Claude refreshes
        // at most once per ClaudeSwitchRefreshAge, so alt-tabbing cannot burn the limit into a long
        // backoff; opening the popup still refreshes at once (RefreshLive keeps its 20-second floor).
        internal static readonly TimeSpan ClaudeShownInterval = TimeSpan.FromMinutes(1);
        internal static readonly TimeSpan ClaudeHiddenInterval = TimeSpan.FromMinutes(3);
        internal static readonly TimeSpan ClaudeSwitchRefreshAge = TimeSpan.FromMinutes(1);
        internal static readonly TimeSpan StaleAge = TimeSpan.FromMinutes(10);
        // Codex has no periodic live lookup (each one starts a helper process); switching to
        // Codex refreshes it instead, at most once a minute so alt-tabbing stays cheap.
        internal static readonly TimeSpan CodexSwitchRefreshAge = TimeSpan.FromMinutes(1);
        // Codex 앱이 꺼져 있어도 Claude에서 부른 Codex CLI 등이 로컬 기록을 남기므로 이 간격으로 확인한다.
        internal static readonly TimeSpan CodexClosedLocalInterval = TimeSpan.FromMinutes(1);

        public UsageApplicationContext()
        {
            foreach (UsageProvider provider in Enum.GetValues(typeof(UsageProvider)))
                states[provider] = new ProviderUsageState { Snapshot = settings.Snapshot(provider), Status = "앱 실행 대기 중", Health = ConnectionHealth.Working };
            var codexLocal = new CodexLocalStore();
            var codexLive = new CodexLiveFetcher();
            var claudeLocal = new ClaudeUsageStore();
            var claudeLive = new ClaudeLiveFetcher();
            AddCoordinator(UsageProvider.Codex, new UsageCoordinator(codexLocal.LatestSnapshot, codexLive.FetchSynchronously,
                "Codex", "Codex 로컬 세션 기록", "Codex 계정 API", TimeSpan.FromSeconds(20)));
            AddCoordinator(UsageProvider.Claude, new UsageCoordinator(claudeLocal.LatestSnapshot, claudeLive.FetchSynchronously,
                "Claude", "Claude 로컬 기록", "Claude 계정 API", TimeSpan.FromSeconds(20), ClaudeHiddenInterval));
            AddCoordinator(UsageProvider.Antigravity, new UsageCoordinator(null, AntigravityUsage.Fetch,
                "Antigravity", "", "Antigravity CLI", TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5)));
            var ag = coordinators[UsageProvider.Antigravity];
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini");
            ag.ShouldPollLive = () => watcher.FrontmostProvider() == UsageProvider.Antigravity;
            ag.NeedsRefresh = (snapshot, attempt, now) => AntigravityUsage.NeedsRefresh(snapshot, attempt, now, root);
            active = settings.LastActiveProvider ?? UsageProvider.Codex;
            popup = new DetailsPopup(provider => states[provider], IsShown);
            popup.GroupSelected += SelectAntigravityGroup;
            popup.RefreshRequested += delegate { foreach (var provider in watcher.RunningProviders) coordinators[provider].RefreshLive(true); };
            popup.QuitRequested += delegate { Log.Write("상세 창에서 종료 요청"); ExitThread(); };
            widget.LeftClick += delegate { TogglePopup(); };
            widget.RightClick += delegate { TogglePopup(); };
            watcher.Launched += provider =>
            {
                Log.Write(provider.DisplayName() + " 앱 실행 감지");
                coordinators[provider].Start(settings.Snapshot(provider));
                SyncClosedCodex();
                UpdateProvider();
            };
            watcher.Terminated += provider =>
            {
                Log.Write(provider.DisplayName() + " 앱 종료 감지");
                coordinators[provider].Stop();
                states[provider].Status = "앱 종료됨 · 마지막 기록 표시";
                states[provider].Health = ConnectionHealth.Degraded;
                SyncClosedCodex();
                UpdateProvider();
            };
            watcher.Activated += provider =>
            {
                active = provider;
                settings.SetLastActiveProvider(provider);
                coordinators[provider].RefreshLiveIfOlderThan(
                    provider == UsageProvider.Antigravity ? TimeSpan.FromMinutes(3) :
                    provider == UsageProvider.Claude ? ClaudeSwitchRefreshAge : CodexSwitchRefreshAge);
                UpdateDisplay();
            };
            watcher.Start();
            Log.Write("실행 중인 앱: " + (watcher.IsAnyProviderRunning
                ? string.Join(", ", watcher.RunningProviders.Select(provider => provider.DisplayName())) : "없음(위젯 숨김)"));
            foreach (var provider in watcher.RunningProviders) coordinators[provider].Start(settings.Snapshot(provider));
            SyncClosedCodex();
            UpdateProvider();
            clockTimer = new System.Windows.Forms.Timer { Interval = 30000 };
            clockTimer.Tick += delegate { UpdateDisplay(); };
            clockTimer.Start();
        }

        private void AddCoordinator(UsageProvider provider, UsageCoordinator coordinator)
        {
            coordinators[provider] = coordinator;
            coordinator.SnapshotChanged += snapshot =>
            {
                if (provider == UsageProvider.Antigravity && snapshot.Groups != null)
                {
                    antigravityGroups = snapshot.Groups;
                    var previous = states[provider].Snapshot;
                    SelectAntigravityGroup(previous == null ? null : previous.PlanType);
                    return;
                }
                states[provider].Snapshot = snapshot;
                settings.SetSnapshot(provider, snapshot);
                UpdateDisplay();
            };
            coordinator.Checked += at => { states[provider].CheckedAt = at; };
            coordinator.StatusChanged += (status, health) =>
            {
                // 정상 조회 문구는 매번 시각이 바뀌므로, 상태 단계가 바뀌거나 오류 문구가 달라질 때만 기록한다.
                var state = states[provider];
                bool problem = health == ConnectionHealth.Error || health == ConnectionHealth.Degraded;
                if ((health != state.Health && health != ConnectionHealth.Working) || (problem && status != state.Status))
                    Log.Write(provider.DisplayName() + " 상태 " + health + ": " + status);
                state.Status = status;
                state.Health = health;
                UpdateDisplay();
            };
        }

        /// Codex 앱이 꺼져 있어도 Claude 앱이 켜져 있으면(Claude에서 Codex CLI를 부르는 경우)
        /// 로컬 기록만 1분마다 확인한다. 두 앱이 모두 꺼지면 아무것도 조회하지 않는다.
        private void SyncClosedCodex()
        {
            var running = watcher.RunningProviders.ToList();
            if (running.Contains(UsageProvider.Codex)) return;
            var codex = coordinators[UsageProvider.Codex];
            if (running.Contains(UsageProvider.Claude)) codex.StartBackground(settings.Snapshot(UsageProvider.Codex), CodexClosedLocalInterval);
            else codex.Stop();
        }

        private void SelectAntigravityGroup(string name)
        {
            var selected = antigravityGroups.FirstOrDefault(group => group.PlanType == name) ?? antigravityGroups.First();
            states[UsageProvider.Antigravity].Snapshot = selected;
            settings.SetSnapshot(UsageProvider.Antigravity, selected);
            UpdateDisplay();
        }

        private void UpdateProvider()
        {
            active = ProviderWatcher.PreferredProvider(watcher.FrontmostProvider(), watcher.RunningProviders.ToList(), active);
            settings.SetLastActiveProvider(active);
            widget.SetVisible(watcher.IsAnyProviderRunning);
            if (!watcher.IsAnyProviderRunning) popup.Hide();
            UpdateDisplay();
        }

        private void UpdateDisplay()
        {
            coordinators[UsageProvider.Claude].SetLiveInterval(IsShown(UsageProvider.Claude) ? ClaudeShownInterval : ClaudeHiddenInterval);
            var now = DateTime.UtcNow;
            var content = new WidgetContent();
            var tooltip = new List<string>();
            var provider = active;
            var state = states[provider];
            var snapshot = state.Snapshot;
            tooltip.Add(provider.DisplayName() + " · " + (state.Status ?? "연결 중"));
            if (snapshot != null)
            {
                tooltip.AddRange(snapshot.Windows.Select(window => window.Label + ": " + window.RemainingPercent + "% 남음"));
                tooltip.Add("데이터: " + UsageFormat.Age(snapshot.FetchedAt, now));
            }
            content.Sections.Add(new WidgetSection
            {
                Provider = provider,
                Gauges = snapshot == null
                    ? new List<Gauge>()
                    : snapshot.Windows.Select(window => new Gauge { Label = window.ShortLabel, RemainingPercent = window.RemainingPercent }).ToList(),
                // Fade only when the numbers themselves are old. A failed live request with a
                // fresh local record keeps full opacity; the popup still shows the error.
                Stale = IsStale(snapshot, now)
            });
            content.Tooltip = string.Join("\n", tooltip);
            widget.SetContent(content);
            if (popup != null)
            {
                var selected = states[UsageProvider.Antigravity].Snapshot;
                popup.SetCards(DetailProviders(watcher.RunningProviders), antigravityGroups.Select(group => group.PlanType).ToArray(),
                    selected == null ? null : selected.PlanType);
                popup.Refresh(true);
            }
        }

        private bool IsShown(UsageProvider provider)
        {
            return provider == active;
        }

        internal static UsageProvider[] DetailProviders(IEnumerable<UsageProvider> running)
        {
            return running.OrderBy(provider => provider).ToArray();
        }

        internal static bool IsStale(UsageSnapshot snapshot, DateTime now)
        {
            return snapshot == null || now - snapshot.FetchedAt > StaleAge;
        }

        private void TogglePopup()
        {
            widget.HideTooltip();
            if (popup.Visible) { popup.Hide(); return; }
            if (popup.ClosedJustNow) return;
            if (watcher.RunningProviders.Contains(UsageProvider.Claude)) coordinators[UsageProvider.Claude].RefreshLive(false);
            if (watcher.RunningProviders.Contains(UsageProvider.Antigravity))
                coordinators[UsageProvider.Antigravity].RefreshLiveIfOlderThan(TimeSpan.FromMinutes(1));
            popup.ShowAbove(widget.ScreenBounds, widget.Scale, widget.IsDark);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                clockTimer.Dispose();
                watcher.Dispose();
                foreach (var coordinator in coordinators.Values) coordinator.Dispose();
                popup.Dispose();
                widget.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
