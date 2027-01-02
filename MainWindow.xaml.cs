using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using AppleMusicCompanion.Models;
using AppleMusicCompanion.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace AppleMusicCompanion;

public partial class MainWindow : Window
{
    private readonly DatabaseService _db;
    private readonly SmtcService _smtc;
    private readonly ListeningTrackerService _tracker;
    private readonly OfflineRankingsService _offline;
    private readonly LocalSyncServerService _syncServer;
    private readonly CriticAggregatorService _critics;
    private readonly StreamingAndHddService _streamingHdd;
    private readonly UpdateCheckService _updateChecker;
    private readonly WindowDockService _dock;

    private AppSettings _settings;
    private NowPlayingState _currentState = new();
    private AlbumCritics? _currentCritics;
    private LiveCommercialMetrics? _currentLiveMetrics;
    private bool _isLoadingCritics;
    private bool _webReady;
    private string _lastFetchedAlbumKey = string.Empty;
    private string _inFlightAlbumKey = string.Empty;
    private string _lastFetchedTrackKey = string.Empty;
    private string _inFlightTrackKey = string.Empty;
    private readonly bool _startInTray;
    private string _liveMetricsInFlightTrackKey = string.Empty;
    private CancellationTokenSource? _fetchCts;
    private CancellationTokenSource? _liveMetricsCts;
    private CancellationTokenSource? _updateCts;
    private CancellationTokenSource? _collapseFallbackCts;
    private int _collapseSeq;
    private bool _pendingCollapseFromAutoRetract;
    private string _updateStatus = "idle"; // idle | checking | latest | available | failed
    private string? _latestUpdateVersion;
    private string? _latestUpdateTag;
    private string? _latestUpdateUrl;
    private bool _silentUpdateCheckStarted;
    private bool _silentUpdateNotified;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public bool IsLaunchAtStartupEnabled => _settings.LaunchAtStartup;

    public MainWindow(DatabaseService db, bool startInTray = false)
    {
        InitializeComponent();
        _startInTray = startInTray;

        _db = db;
        _db.PurgeOutdatedCriticCache(CriticAggregatorService.CurrentCacheSchemaVersion);
        _settings = _db.LoadSettings();
        if (IsLaunchAtStartupRegistered() && !_settings.LaunchAtStartup)
        {
            _settings.LaunchAtStartup = true;
            _db.SaveSettings(_settings);
        }
        if (_settings.LaunchAtStartup)
        {
            ApplyLaunchAtStartup(true);
        }
        _smtc = new SmtcService();
        _tracker = new ListeningTrackerService(_db);
        _offline = new OfflineRankingsService();
        _syncServer = new LocalSyncServerService(_offline);
        _syncServer.SyncReceived += OnLocalSyncReceived;
        _syncServer.Start();
        _critics = new CriticAggregatorService(_db, _offline);
        _streamingHdd = new StreamingAndHddService();
        _updateChecker = new UpdateCheckService();
        _dock = new WindowDockService(this);

        Width = Math.Clamp(_settings.PanelWidth, 320, 440);
        Height = Math.Min(700, Math.Max(480, SystemParameters.WorkArea.Height - 24));
        Left = SystemParameters.WorkArea.Right - Width - 10;
        Top = SystemParameters.WorkArea.Top + 12;

        _smtc.PlaybackStateChanged += OnPlaybackStateChanged;
        _smtc.TimelineUpdated += _tracker.OnTimelineUpdated;
        _tracker.StatsUpdated += OnStatsUpdated;
        _dock.DockModeChanged += (_, _) => PushFullState();
        _dock.AutoRetractRequested += () => RequestAnimatedCollapse(fromAutoRetract: true);
        _dock.AutoRetractCancelled += () => CancelPendingCollapse(notifyWeb: true);

        SourceInitialized += (_, _) =>
        {
            WindowDockService.ApplyWindows11RoundedCorners(this, _settings.Theme != "light");
            AttachTaskbarCreatedHook();
        };
        Loaded += MainWindow_Loaded;
    }

    private uint _taskbarCreatedMsg;

    private void AttachTaskbarCreatedHook()
    {
        try
        {
            _taskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
            var hwnd = new WindowInteropHelper(this).Handle;
            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(WndProcHook);
        }
        catch { }
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            (System.Windows.Application.Current as App)?.RefreshTrayIcon();
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var webOk = await InitializeWebViewAsync();
            if (!webOk)
            {
                System.Windows.Application.Current?.Shutdown(1);
                return;
            }

            _dock.Configure(_settings.DockSide, _settings.PanelWidth, _settings.AutoHideWhenAppleMusicClosed);
            if (_startInTray)
            {
                _dock.SetForceVisible(false);
                _dock.SetHiddenToTray(true);
                Hide();
                Opacity = 1;
                AppLogger.Info("Startup", "Launched silently in background tray (--startup).");
            }
            else
            {
                _dock.SetForceVisible(true); // Show visibly on first launch until user hides or closes player
            }
            _dock.Start();

            _tracker.Start();
            await _smtc.StartAsync();
            ScheduleSilentUpdateCheck();
        }
        catch (Exception ex)
        {
            AppLogger.Error("MainWindow", "Failed during MainWindow_Loaded", ex);
            var res = System.Windows.MessageBox.Show(
                $"初始化侧边栏服务时发生异常：\n{ex.Message}\n\n日志位置：{AppLogger.CurrentLogPath}\n\n是否打开日志目录？",
                "Sleeve Note - 初始化失败",
                MessageBoxButton.YesNo,
                MessageBoxImage.Error);
            if (res == MessageBoxResult.Yes)
            {
                AppLogger.OpenLogDirectory();
            }
        }
    }

    private async Task<bool> InitializeWebViewAsync()
    {
        var wvVersion = AppLogger.TryDetectWebView2Version();
        if (string.IsNullOrWhiteSpace(wvVersion))
        {
            AppLogger.Error("WebView2", "Microsoft Edge WebView2 Runtime not found.");
            var res = System.Windows.MessageBox.Show(
                "未检测到 Microsoft Edge WebView2 Runtime，侧边栏界面无法启动。\n\n是否立即打开微软官方页面下载安装（Evergreen 引导程序，约 2 MB）？",
                "Sleeve Note - 缺少 WebView2 运行时",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res == MessageBoxResult.Yes)
            {
                AppLogger.OpenExternalUrl("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
            }
            return false;
        }

        var userDataFolder = Path.Combine(_db.DatabaseDirectory, "WebView2Cache");
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await WebView.EnsureCoreWebView2Async(env);
        }
        catch (Exception firstEx)
        {
            AppLogger.Warn("WebView2", $"Default WebView2 cache init failed ({firstEx.Message}), attempting recovery cache...");
            try
            {
                var recoveryFolder = Path.Combine(_db.DatabaseDirectory, $"WebView2Cache_Recovery_{DateTime.Now:yyyyMMddHHmmss}");
                var env = await CoreWebView2Environment.CreateAsync(null, recoveryFolder);
                await WebView.EnsureCoreWebView2Async(env);
                AppLogger.Info("WebView2", $"Recovered WebView2 initialization using {recoveryFolder}");
            }
            catch (Exception secondEx)
            {
                AppLogger.Error("WebView2", "WebView2 initialization failed after recovery attempt", secondEx);
                var res = System.Windows.MessageBox.Show(
                    $"WebView2 界面引擎初始化失败，且自动重建缓存后仍无法恢复。\n\n错误详情：{secondEx.Message}\n日志位置：{AppLogger.CurrentLogPath}\n\n是否打开日志目录？",
                    "Sleeve Note - WebView2 初始化失败",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Error);
                if (res == MessageBoxResult.Yes)
                {
                    AppLogger.OpenLogDirectory();
                }
                return false;
            }
        }

        WebView.DefaultBackgroundColor = _settings.Theme == "light"
            ? System.Drawing.Color.FromArgb(255, 255, 255, 255)
            : System.Drawing.Color.FromArgb(255, 28, 28, 30);

        var core = WebView.CoreWebView2;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.IsZoomControlEnabled = false;

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        core.SetVirtualHostNameToFolderMapping("app.local", wwwroot, CoreWebView2HostResourceAccessKind.Allow);
        core.WebMessageReceived += Core_WebMessageReceived;
        core.Navigate("https://app.local/index.html");
        return true;
    }

    private void OnPlaybackStateChanged(NowPlayingState incoming)
    {
        bool albumChanged = !string.Equals(_currentState.AlbumKey, incoming.AlbumKey, StringComparison.Ordinal)
            || !string.Equals(_currentState.Title, incoming.Title, StringComparison.Ordinal) && string.IsNullOrWhiteSpace(incoming.AlbumKey);

        // Preserve artwork & enriched metadata when skipping tracks inside the same album
        if (!albumChanged && incoming.IsConnected)
        {
            if (string.IsNullOrWhiteSpace(incoming.ArtworkDataUrl) && !string.IsNullOrWhiteSpace(_currentState.ArtworkDataUrl))
            {
                incoming.ArtworkDataUrl = _currentState.ArtworkDataUrl;
            }
            if (string.IsNullOrWhiteSpace(incoming.AlbumKey)
                && !string.IsNullOrWhiteSpace(_currentState.AlbumKey)
                && string.Equals(_currentState.TrackKey, incoming.TrackKey, StringComparison.Ordinal))
            {
                incoming.Album = _currentState.Album;
                incoming.RawAlbum = _currentState.RawAlbum;
                incoming.AlbumKey = _currentState.AlbumKey;
            }
            incoming.ArtworkRemoteUrl ??= _currentState.ArtworkRemoteUrl;
            incoming.ReleaseYear ??= _currentState.ReleaseYear;
            if (string.IsNullOrWhiteSpace(incoming.Genre) && !string.IsNullOrWhiteSpace(_currentState.Genre))
            {
                incoming.Genre = _currentState.Genre;
            }
            incoming.AlbumTrackCount ??= _currentState.AlbumTrackCount;
        }

        _currentState = incoming;
        _dock.SetPreferredPlayer(incoming.IsConnected ? incoming.SourceAppId : null);
        _tracker.OnPlaybackStateUpdated(incoming);

        if (!incoming.IsConnected)
        {
            _currentCritics = null;
            _currentLiveMetrics = null;
            _lastFetchedAlbumKey = string.Empty;
            _inFlightAlbumKey = string.Empty;
            _lastFetchedTrackKey = string.Empty;
            _inFlightTrackKey = string.Empty;
            _isLoadingCritics = false;
            PushFullState();
            return;
        }

        // Instant 0ms live metrics lookup from in-memory Kworb/HDD/UK/SpotifyDaily/Melon caches on track switch
        var effectiveGenre = !string.IsNullOrWhiteSpace(incoming.Genre)
            ? incoming.Genre
            : _currentCritics?.PrimaryGenre;
        var offlineTrackAccolades = !string.IsNullOrWhiteSpace(incoming.Title)
            ? _offline.FindTrackChartAccolades(incoming.Artist, incoming.Title, incoming.Album, effectiveGenre)
            : null;
        var (isKoreanTrack, _) = _offline.DetectTrackEastAsianLanguage(incoming.Artist, incoming.Album, incoming.Title, effectiveGenre);
        var knownMelonSongId = !string.IsNullOrWhiteSpace(incoming.Title)
            ? _offline.FindKnownMelonSongId(incoming.Artist, incoming.Title)
            : null;
        var knownSpoTrackId = offlineTrackAccolades?.SpotifyDaily?.TrackId;
        var cachedLive = _streamingHdd.TryLookupCached(incoming.Artist, incoming.Album, incoming.Title, _currentCritics?.WikipediaTitle, knownSpoTrackId, isKoreanTrack, knownMelonSongId);
        _currentLiveMetrics = cachedLive;
        bool needLiveFetch = cachedLive == null
            || cachedLive.Spotify == null
            || (!string.IsNullOrWhiteSpace(incoming.Title)
                && (cachedLive.Spotify.TrackStreams == null
                    || !_streamingHdd.HasCachedTrackCharts(incoming.Artist, incoming.Title, knownSpoTrackId, isKoreanTrack, knownMelonSongId)));

        bool hasAlbumKey = !string.IsNullOrWhiteSpace(incoming.AlbumKey);
        bool canReverseLookupAlbum = !hasAlbumKey
            && !string.IsNullOrWhiteSpace(incoming.Title)
            && !string.IsNullOrWhiteSpace(incoming.Artist);

        bool sameAlbumInFlight = !albumChanged
            && _isLoadingCritics
            && hasAlbumKey
            && string.Equals(_inFlightAlbumKey, incoming.AlbumKey, StringComparison.Ordinal);

        bool sameTrackNoAlbumInFlight = canReverseLookupAlbum
            && _isLoadingCritics
            && string.Equals(_inFlightTrackKey, incoming.TrackKey, StringComparison.Ordinal);

        bool needCriticFetch = hasAlbumKey
            ? (!sameAlbumInFlight && (albumChanged || string.IsNullOrWhiteSpace(_lastFetchedAlbumKey) || _lastFetchedAlbumKey != incoming.AlbumKey))
            : (canReverseLookupAlbum && !sameTrackNoAlbumInFlight && _lastFetchedTrackKey != incoming.TrackKey);

        if (needCriticFetch)
        {
            var cached = hasAlbumKey ? _db.GetCachedCritics(incoming.AlbumKey) : null;
            if (cached != null && cached.CacheSchemaVersion >= CriticAggregatorService.CurrentCacheSchemaVersion)
            {
                _critics.ApplyOfflineRankings(cached, incoming.Artist, incoming.Album, cached.WikipediaTitle, _settings.UseVerifiedUserScoreSnapshot);
                if (cached.ReleaseYear.HasValue) _currentState.ReleaseYear = cached.ReleaseYear;
                _currentCritics = cached;
                _lastFetchedAlbumKey = incoming.AlbumKey;
                _lastFetchedTrackKey = incoming.TrackKey;
                _inFlightAlbumKey = string.Empty;
                _inFlightTrackKey = string.Empty;
                _isLoadingCritics = false;
                PushFullState();
                ScheduleLiveMetricsFetch(incoming, delayMs: 250, wikipediaTitle: cached.WikipediaTitle);
            }
            else
            {
                // 0ms Instant Progressive Offline Paint (RS500, 2010s Decade, Year-End, RYM/AOTY, BB200, Grammy)
                var prelim = _critics.BuildPreliminaryOfflineCritics(incoming, _settings.UseVerifiedUserScoreSnapshot);
                _currentState.ReleaseYear ??= prelim.ReleaseYear;
                _currentCritics = prelim;
                _inFlightAlbumKey = incoming.AlbumKey;
                _inFlightTrackKey = incoming.TrackKey;
                _isLoadingCritics = true;
                PushFullState();
                ScheduleCriticFetch(incoming, forceRefresh: false, manualQuery: null, delayMs: 300);
                ScheduleLiveMetricsFetch(incoming, delayMs: 250);
            }
        }
        else
        {
            PushFullState();
            if (needLiveFetch)
            {
                ScheduleLiveMetricsFetch(incoming, delayMs: 350, wikipediaTitle: _currentCritics?.WikipediaTitle);
            }
        }
    }

    private void ScheduleLiveMetricsFetch(NowPlayingState targetState, int delayMs, string? wikipediaTitle = null)
    {
        _liveMetricsCts?.Cancel();
        _liveMetricsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _liveMetricsCts = cts;
        var inFlightKey = targetState.TrackKey;
        _liveMetricsInFlightTrackKey = inFlightKey;

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs, cts.Token);
                var wikiTitle = !string.IsNullOrWhiteSpace(wikipediaTitle)
                    ? wikipediaTitle
                    : _currentCritics?.WikipediaTitle;
                var effectiveGenre = !string.IsNullOrWhiteSpace(targetState.Genre)
                    ? targetState.Genre
                    : _currentCritics?.PrimaryGenre;
                var (isKoreanTrack, _) = _offline.DetectTrackEastAsianLanguage(targetState.Artist, targetState.Album, targetState.Title, effectiveGenre);
                var knownMelonSongId = !string.IsNullOrWhiteSpace(targetState.Title)
                    ? _offline.FindKnownMelonSongId(targetState.Artist, targetState.Title)
                    : null;
                var knownSpoTrackId = !string.IsNullOrWhiteSpace(targetState.Title)
                    ? _offline.FindSpotifyDailySummary(targetState.Artist, targetState.Title)?.TrackId
                    : null;
                var live = await _streamingHdd.FetchAsync(targetState.Artist, targetState.Album, targetState.Title, wikiTitle, knownSpoTrackId, cts.Token, isKoreanTrack, knownMelonSongId);
                if (cts.Token.IsCancellationRequested) return;
                if (live == null) return;

                var cur = _currentState;
                bool sameTrack = string.Equals(cur.TrackKey, targetState.TrackKey, StringComparison.Ordinal);
                bool sameAlbum = !string.IsNullOrWhiteSpace(targetState.AlbumKey)
                    && string.Equals(cur.AlbumKey, targetState.AlbumKey, StringComparison.Ordinal);

                if (sameTrack || (sameAlbum && _currentLiveMetrics == null))
                {
                    _currentLiveMetrics = live;
                    PushFullState();
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.Warn("MainWindow", $"Live metrics fetch failed for '{targetState.Artist} - {targetState.Title}': {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(_liveMetricsCts, cts))
                {
                    _liveMetricsInFlightTrackKey = string.Empty;
                }
            }
        }, cts.Token);
    }

    private void ScheduleCriticFetch(NowPlayingState targetState, bool forceRefresh, string? manualQuery, int delayMs)
    {
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _fetchCts = cts;
        _inFlightAlbumKey = targetState.AlbumKey;
        _inFlightTrackKey = targetState.TrackKey;

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0)
                {
                    await Task.Delay(delayMs, cts.Token);
                }

                var (enriched, critics) = await _critics.FetchForTrackAsync(
                    targetState,
                    forceRefresh,
                    manualQuery,
                    _settings.UseVerifiedUserScoreSnapshot,
                    cts.Token);
                if (cts.Token.IsCancellationRequested) return;

                // Compare AlbumKey when non-empty so fast track switches within the same album never discard fetched critics
                var cur = _currentState;
                bool sameTarget = !string.IsNullOrWhiteSpace(targetState.AlbumKey)
                    ? string.Equals(cur.AlbumKey, targetState.AlbumKey, StringComparison.Ordinal)
                    : string.Equals(cur.TrackKey, targetState.TrackKey, StringComparison.Ordinal);

                if (sameTarget)
                {
                    bool albumNewlyResolved = string.IsNullOrWhiteSpace(cur.AlbumKey)
                        && !string.IsNullOrWhiteSpace(enriched.AlbumKey);

                    if (string.IsNullOrWhiteSpace(cur.Album) && !string.IsNullOrWhiteSpace(enriched.Album))
                    {
                        cur.Album = enriched.Album;
                        cur.AlbumKey = enriched.AlbumKey;
                    }
                    cur.ReleaseYear ??= enriched.ReleaseYear;
                    if (string.IsNullOrWhiteSpace(cur.Genre) && !string.IsNullOrWhiteSpace(enriched.Genre))
                    {
                        cur.Genre = enriched.Genre;
                    }
                    cur.AlbumTrackCount ??= enriched.AlbumTrackCount;
                    cur.ArtworkRemoteUrl ??= enriched.ArtworkRemoteUrl;
                    if (string.IsNullOrWhiteSpace(cur.ArtworkDataUrl) && !string.IsNullOrWhiteSpace(enriched.ArtworkDataUrl))
                    {
                        cur.ArtworkDataUrl = enriched.ArtworkDataUrl;
                    }

                    if (albumNewlyResolved)
                    {
                        _tracker.OnPlaybackStateUpdated(cur);
                    }

                    _currentCritics = critics;
                    _lastFetchedAlbumKey = cur.AlbumKey;
                    _lastFetchedTrackKey = cur.TrackKey;
                    _inFlightAlbumKey = string.Empty;
                    _inFlightTrackKey = string.Empty;
                    _isLoadingCritics = false;
                    PushFullState();

                    if (string.Equals(critics.FetchStatus, "network_error", StringComparison.OrdinalIgnoreCase))
                    {
                        PostToWeb("toast", new { message = "在线乐评拉取超时或网络异常，已展示离线库数据（可点右上角刷新重试）" });
                    }

                    // Re-try live Spotify/HDD match with resolved WikipediaTitle or newly enriched album name,
                    // without cancelling an already-in-flight live fetch for the exact same track unless album info actually changed.
                    var wikiCleanAlb = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(MetadataCleaner.StripWikipediaDisambiguation(critics.WikipediaTitle)));
                    var curCleanAlb = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(cur.Album));
                    bool wikiAddsNewAlbumTitle = !string.IsNullOrWhiteSpace(wikiCleanAlb) && !string.Equals(wikiCleanAlb, curCleanAlb, StringComparison.Ordinal);
                    bool sameTrackLiveInFlight = !string.IsNullOrWhiteSpace(cur.TrackKey)
                        && string.Equals(_liveMetricsInFlightTrackKey, cur.TrackKey, StringComparison.Ordinal);

                    var postGenre = !string.IsNullOrWhiteSpace(cur.Genre) ? cur.Genre : critics.PrimaryGenre;
                    var (postIsKorean, _) = _offline.DetectTrackEastAsianLanguage(cur.Artist, cur.Album, cur.Title, postGenre);
                    var postMelonId = !string.IsNullOrWhiteSpace(cur.Title) ? _offline.FindKnownMelonSongId(cur.Artist, cur.Title) : null;
                    var postSpoId = !string.IsNullOrWhiteSpace(cur.Title) ? _offline.FindSpotifyDailySummary(cur.Artist, cur.Title)?.TrackId : null;
                    bool needMelonAfterGenre = !sameTrackLiveInFlight
                        && postIsKorean
                        && !string.IsNullOrWhiteSpace(cur.Title)
                        && !_streamingHdd.HasCachedTrackCharts(cur.Artist, cur.Title, postSpoId, isKoreanTrack: true, knownMelonSongId: postMelonId);

                    if (needMelonAfterGenre
                        || ((albumNewlyResolved || (wikiAddsNewAlbumTitle && !sameTrackLiveInFlight) || (!sameTrackLiveInFlight && !string.IsNullOrWhiteSpace(critics.WikipediaTitle)))
                            && (_currentLiveMetrics == null
                                || _currentLiveMetrics.Spotify == null
                                || _currentLiveMetrics.Spotify.AlbumStreams == null)))
                    {
                        ScheduleLiveMetricsFetch(cur, delayMs: 100, wikipediaTitle: critics.WikipediaTitle);
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.Warn("MainWindow", $"Critic fetch failed for '{targetState.Artist} - {targetState.Album}': {ex.Message}");
                if (!cts.Token.IsCancellationRequested)
                {
                    _inFlightAlbumKey = string.Empty;
                    _inFlightTrackKey = string.Empty;
                    _isLoadingCritics = false;
                    PushFullState();
                    PostToWeb("toast", new { message = "在线数据获取失败，请检查网络后点击刷新重试" });
                }
            }
        }, cts.Token);
    }

    private void OnStatsUpdated(ListeningSnapshot snapshot)
    {
        PostToWeb("statsTick", new
        {
            stats = snapshot,
            positionSeconds = _currentState.PositionSeconds,
            durationSeconds = _currentState.DurationSeconds
        });
    }

    private async void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(type)) return;

            switch (type)
            {
                case "ready":
                    _webReady = true;
                    PushFullState();
                    break;

                case "startDrag":
                    CancelPendingCollapse(notifyWeb: true);
                    _dock.PinOpen();
                    _dock.Configure("floating", _settings.PanelWidth, _settings.AutoHideWhenAppleMusicClosed);
                    WindowDockService.BeginNativeDrag(this);
                    var snapped = _dock.CheckEdgeSnapAfterDrag();
                    if (snapped != null)
                    {
                        _settings.DockSide = snapped;
                        _db.SaveSettings(_settings);
                        _dock.Configure(snapped, _settings.PanelWidth, _settings.AutoHideWhenAppleMusicClosed);
                        PushFullState();
                        PostToWeb("toast", new { message = snapped == "right" ? "已吸附到右侧边缘" : "已吸附到左侧边缘" });
                    }
                    else
                    {
                        _settings.DockSide = "floating";
                        _db.SaveSettings(_settings);
                        _dock.ClampFloatingToWorkArea();
                        _dock.Configure("floating", _settings.PanelWidth, _settings.AutoHideWhenAppleMusicClosed);
                        PushFullState();
                    }
                    break;

                case "snapDock":
                    var snapSide = root.TryGetProperty("side", out var ssEl) ? ssEl.GetString() : "right";
                    snapSide = snapSide == "left" ? "left" : "right";
                    _settings.DockSide = snapSide;
                    _db.SaveSettings(_settings);
                    _dock.Configure(snapSide, _settings.PanelWidth, _settings.AutoHideWhenAppleMusicClosed);
                    _dock.SetCollapsed(false);
                    PushFullState();
                    PostToWeb("toast", new { message = "已贴靠到" + (snapSide == "left" ? "左侧" : "右侧") + "边缘" });
                    break;

                case "pinOpen":
                    CancelPendingCollapse(notifyWeb: true);
                    _dock.PinOpen();
                    PushFullState();
                    PostToWeb("toast", new { message = "已固定展开侧边栏" });
                    break;

                case "setInteractionHold":
                    var hold = root.TryGetProperty("active", out var actHoldEl) && actHoldEl.ValueKind == JsonValueKind.True;
                    _dock.SetHoldOpen(hold);
                    break;

                case "toggleCollapse":
                    if (_dock.IsCollapsed)
                    {
                        CancelPendingCollapse(notifyWeb: false);
                        PrepareAnimatedExpand();
                        _dock.SetCollapsed(false);
                    }
                    else
                    {
                        RequestAnimatedCollapse(fromAutoRetract: false);
                    }
                    break;

                case "collapseReady":
                    if (root.TryGetProperty("seq", out var seqEl) && seqEl.ValueKind == JsonValueKind.Number && seqEl.TryGetInt32(out var readySeq))
                    {
                        CommitAnimatedCollapse(readySeq);
                    }
                    break;

                case "cancelCollapse":
                    CancelPendingCollapse(notifyWeb: false);
                    break;

                case "hideWindow":
                    _dock.SetHiddenToTray(true);
                    break;

                case "mediaControl":
                    var action = root.TryGetProperty("action", out var actEl) ? actEl.GetString() : "";
                    if (action == "playPause") await _smtc.TogglePlayPauseAsync();
                    else if (action == "next") await _smtc.NextTrackAsync();
                    else if (action == "prev") await _smtc.PreviousTrackAsync();
                    break;

                case "saveRating":
                    HandleSaveRating(root);
                    break;

                case "refreshCritics":
                    if (_currentState.IsConnected)
                    {
                        _isLoadingCritics = true;
                        _streamingHdd.ClearNegativeCaches();
                        PushFullState();
                        ScheduleCriticFetch(_currentState, forceRefresh: true, manualQuery: null, delayMs: 0);
                        ScheduleLiveMetricsFetch(_currentState, delayMs: 50, wikipediaTitle: _currentCritics?.WikipediaTitle);
                    }
                    break;

                case "manualRematch":
                    var query = root.TryGetProperty("query", out var qEl) ? qEl.GetString() : null;
                    if (_currentState.IsConnected && !string.IsNullOrWhiteSpace(query))
                    {
                        _isLoadingCritics = true;
                        PushFullState();
                        ScheduleCriticFetch(_currentState, forceRefresh: true, manualQuery: query, delayMs: 0);
                    }
                    break;

                case "manualEditCritics":
                    HandleManualEditCritics(root);
                    break;

                case "importAotyList":
                    HandleImportAotyList(root);
                    break;

                case "importAotyFile":
                    HandleImportAotyFile(root);
                    break;

                case "importAotyClipboard":
                    HandleImportAotyClipboard(root);
                    break;

                case "clearAotyOverrides":
                    HandleClearAotyOverrides(root);
                    break;

                case "parseClipboardUserScores":
                    HandleParseClipboardUserScores();
                    break;

                case "copySyncUserscript":
                    HandleCopySyncUserscript();
                    break;

                case "openSyncUserscriptFolder":
                    HandleOpenSyncUserscriptFolder();
                    break;

                case "saveSettings":
                    HandleSaveSettings(root);
                    break;

                case "getArchive":
                    _tracker.Flush();
                    var archive = _db.GetArchivePayload();
                    PostToWeb("archive", archive);
                    break;

                case "exportArchive":
                    _tracker.Flush();
                    var fmt = root.TryGetProperty("format", out var fmtEl) ? fmtEl.GetString() ?? "json" : "json";
                    var path = _db.ExportArchiveToFile(fmt);
                    PostToWeb("toast", new { message = $"已导出备份至：{Path.GetFileName(path)}" });
                    AppLogger.SelectFileInExplorer(path);
                    break;

                case "hotBackupDatabase":
                    HandleHotBackupDatabase();
                    break;

                case "restoreDatabase":
                    HandleRestoreDatabase();
                    break;

                case "openLogsFolder":
                    AppLogger.OpenLogDirectory();
                    break;

                case "copyDiagnostics":
                    var diag = AppLogger.BuildDiagnosticSummary();
                    if (TrySetClipboardText(diag, out var diagErr))
                    {
                        PostToWeb("toast", new { message = "已复制运行诊断信息到剪贴板" });
                    }
                    else
                    {
                        PostToWeb("toast", new { message = $"复制诊断信息失败：{diagErr ?? "剪贴板被占用"}" });
                    }
                    break;

                case "checkForUpdates":
                    _ = RunUpdateCheckAsync(isManual: true, fromTray: false);
                    break;

                case "openUpdateRelease":
                    AppLogger.OpenExternalUrl(!string.IsNullOrWhiteSpace(_latestUpdateUrl)
                        ? _latestUpdateUrl
                        : UpdateCheckService.ReleasesPageUrl);
                    break;

                case "openUrl":
                    var url = root.TryGetProperty("url", out var urlEl) ? urlEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(url) && (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                    {
                        AppLogger.OpenExternalUrl(url);
                    }
                    break;

                case "copyText":
                    var copyVal = root.TryGetProperty("text", out var cpEl) ? cpEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(copyVal))
                    {
                        if (TrySetClipboardText(copyVal, out var copyErr))
                        {
                            PostToWeb("toast", new { message = $"已复制：{copyVal}" });
                        }
                        else
                        {
                            PostToWeb("toast", new { message = $"复制失败：{copyErr ?? "剪贴板被其他程序占用"}" });
                        }
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Bridge] Error: {ex.Message}");
        }
    }

    private void HandleSaveRating(JsonElement root)
    {
        var targetType = root.TryGetProperty("targetType", out var tt) ? tt.GetString() ?? "album" : "album";
        double? score = null;
        if (root.TryGetProperty("score", out var sEl) && sEl.ValueKind == JsonValueKind.Number)
        {
            score = sEl.GetDouble();
        }
        var note = root.TryGetProperty("note", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;

        string targetKey = root.TryGetProperty("targetKey", out var tkEl) ? tkEl.GetString() ?? string.Empty : string.Empty;
        string title = root.TryGetProperty("title", out var titleEl) ? titleEl.GetString() ?? _currentState.Title : _currentState.Title;
        string artist = root.TryGetProperty("artist", out var artEl) ? artEl.GetString() ?? _currentState.Artist : _currentState.Artist;
        string album = root.TryGetProperty("album", out var albEl) ? albEl.GetString() ?? _currentState.Album : _currentState.Album;

        if (string.IsNullOrWhiteSpace(targetKey))
        {
            targetKey = targetType == "track" ? _currentState.TrackKey : _currentState.AlbumKey;
        }
        if (string.IsNullOrWhiteSpace(targetKey)) return;

        _db.SaveUserRating(new UserRatingEntry
        {
            TargetType = targetType,
            TargetKey = targetKey,
            Title = targetType == "track" ? title : album,
            Artist = artist,
            Album = album,
            Score = score,
            Note = note
        });

        PushFullState();
        PostToWeb("toast", new { message = targetType == "album" ? "专辑评分与短评已保存" : "单曲评分与短评已保存" });
    }

    private void HandleManualEditCritics(JsonElement root)
    {
        if (!_currentState.IsConnected || string.IsNullOrWhiteSpace(_currentState.AlbumKey)) return;

        var critics = _currentCritics ?? new AlbumCritics
        {
            AlbumKey = _currentState.AlbumKey,
            MatchedAlbumTitle = _currentState.Album,
            MatchedArtist = _currentState.Artist,
            ReleaseYear = _currentState.ReleaseYear
        };

        if (root.TryGetProperty("payload", out var p))
        {
            critics.MetacriticScore = ReadNullableInt(p, "metacriticScore");
            critics.Rs500Rank = ReadNullableInt(p, "rs500Rank");
            if (critics.Rs500Rank.HasValue && string.IsNullOrWhiteSpace(critics.Rs500Edition))
                critics.Rs500Edition = "2023";
            critics.PitchforkScore = ReadNullableDouble(p, "pitchforkScore");
            critics.PitchforkBnm = p.TryGetProperty("pitchforkBnm", out var bnm) && bnm.ValueKind == JsonValueKind.True;
            critics.RollingStoneScore = ReadNullableDouble(p, "rollingStoneScore");
            critics.SlantScore = ReadNullableDouble(p, "slantScore");
            critics.RymScore = ReadNullableDouble(p, "rymScore");
            critics.AotyUserScore = ReadNullableInt(p, "aotyUserScore");
            critics.MusicBrainzScore = ReadNullableDouble(p, "musicBrainzScore");
            critics.AotyYearEndRank = ReadNullableInt(p, "aotyYearEndRank");
            critics.Aoty2010sRank = ReadNullableInt(p, "aoty2010sRank");
            critics.MtcYearEndRank = ReadNullableInt(p, "mtcYearEndRank");
            critics.Billboard200Peak = ReadNullableInt(p, "billboard200Peak");
            critics.GrammyWins = ReadNullableInt(p, "grammyWins");
            critics.GrammyNominations = ReadNullableInt(p, "grammyNominations");
            critics.GrammyAotyWin = p.TryGetProperty("grammyAotyWin", out var gaoty) && gaoty.ValueKind == JsonValueKind.True;
            critics.GmaCeremony = ReadNullableInt(p, "gmaCeremony");
            critics.GmaWins = ReadNullableInt(p, "gmaWins");
            critics.GmaNominations = ReadNullableInt(p, "gmaNominations");
            critics.GmaAlbumOfYearWin = p.TryGetProperty("gmaAlbumOfYearWin", out var gmaAoty) && gmaAoty.ValueKind == JsonValueKind.True;
            critics.GmaMandarinAlbumWin = p.TryGetProperty("gmaMandarinAlbumWin", out var gmaMandarin) && gmaMandarin.ValueKind == JsonValueKind.True;
            if (critics.GmaCeremony is >= 1 and <= 99)
            {
                int cer = critics.GmaCeremony.Value;
                critics.GmaYear = cer == 1 ? 1990 : cer <= 6 ? 1988 + cer : 1989 + cer;
            }
            else if (!critics.GmaCeremony.HasValue && (critics.GmaWins ?? 0) == 0 && (critics.GmaNominations ?? 0) == 0)
            {
                critics.GmaYear = null;
            }
            critics.GmaBestAlbumNom = critics.GmaBestAlbumNom || critics.GmaAlbumOfYearWin || critics.GmaMandarinAlbumWin;
            var cmEasM = ReadNullableDouble(p, "cmCspcMillions");
            var cmPureM = ReadNullableDouble(p, "cmPureSalesMillions");
            critics.CmCspcTotal = cmEasM is > 0 ? (long)Math.Round(cmEasM.Value * 1_000_000) : null;
            critics.CmPureSales = cmPureM is > 0 ? (long)Math.Round(cmPureM.Value * 1_000_000) : null;
            var bbWeekWan = ReadNullableDouble(p, "bb200PeakWeekWan");
            critics.Bb200PeakWeekUnits = bbWeekWan is > 0 ? (long)Math.Round(bbWeekWan.Value * 10_000) : null;
            if (critics.Bb200PeakWeekUnits.HasValue && string.IsNullOrWhiteSpace(critics.Bb200PeakWeekNote))
                critics.Bb200PeakWeekNote = "手动校对";
            if (p.TryGetProperty("primaryGenre", out var pgEl) && pgEl.ValueKind == JsonValueKind.String)
            {
                var pg = pgEl.GetString()?.Trim();
                critics.PrimaryGenre = string.IsNullOrWhiteSpace(pg) ? null : pg;
            }
            if (p.TryGetProperty("subgenres", out var sgEl))
            {
                var subs = new List<string>();
                if (sgEl.ValueKind == JsonValueKind.String)
                {
                    var rawSubs = sgEl.GetString() ?? string.Empty;
                    foreach (var part in Regex.Split(rawSubs, @"[,，、/·;]+"))
                    {
                        var trimmed = part.Trim();
                        if (!string.IsNullOrWhiteSpace(trimmed) && !subs.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                            subs.Add(trimmed);
                    }
                }
                else if (sgEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in sgEl.EnumerateArray())
                    {
                        var trimmed = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(trimmed) && !subs.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                            subs.Add(trimmed);
                    }
                }
                critics.Subgenres = subs.Take(6).ToList();
            }
            critics.MetacriticMustHear = critics.MetacriticScore.HasValue && critics.MetacriticScore.Value >= 81;
            critics.IsManualOverride = true;
            critics.CacheSchemaVersion = CriticAggregatorService.CurrentCacheSchemaVersion;
            critics.FetchedAt = DateTimeOffset.UtcNow;

            _db.SaveCachedCritics(critics);
            _currentCritics = critics;
            PushFullState();
            PostToWeb("toast", new { message = "乐评成绩已手动更新并保存" });
        }
    }

    private string? _lastImportPreview;

    private void HandleImportAotyList(JsonElement root)
    {
        var targetKind = root.TryGetProperty("targetKind", out var tk) ? tk.GetString() ?? "2010s" : "2010s";
        int? year = ReadNullableInt(root, "year");
        var rawText = root.TryGetProperty("rawText", out var rt) ? rt.GetString() ?? string.Empty : string.Empty;

        ProcessAotyImport(targetKind, year, rawText);
    }

    private void HandleImportAotyFile(JsonElement root)
    {
        var targetKind = root.TryGetProperty("targetKind", out var tk) ? tk.GetString() ?? "2010s" : "2010s";
        int? year = ReadNullableInt(root, "year");

        // Defer OpenFileDialog outside CoreWebView2.WebMessageReceived to avoid COM re-entrancy freeze
        Dispatcher.BeginInvoke(() =>
        {
            string? selectedPath = null;
            try
            {
                _dock.SetModalDialogOpen(true);
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择从官网保存的榜单网页或文本/CSV文件",
                    Filter = "榜单网页或文本 (*.html;*.htm;*.txt;*.csv;*.tsv)|*.html;*.htm;*.txt;*.csv;*.tsv|所有文件 (*.*)|*.*",
                    CheckFileExists = true
                };

                if (dlg.ShowDialog(this) == true)
                {
                    selectedPath = dlg.FileName;
                }
            }
            catch (Exception ex)
            {
                PostToWeb("toast", new { message = $"打开文件框失败：{ex.Message}" });
                PostToWeb("importResult", new { success = false, imported = 0, targetKind });
                return;
            }
            finally
            {
                _dock.SetModalDialogOpen(false);
            }

            if (string.IsNullOrWhiteSpace(selectedPath)) return;

            string rawText;
            try
            {
                rawText = ReadTextFileSafely(selectedPath);
            }
            catch (Exception ex)
            {
                PostToWeb("toast", new { message = $"读取文件失败：{ex.Message}" });
                PostToWeb("importResult", new { success = false, imported = 0, targetKind });
                return;
            }

            ProcessAotyImport(targetKind, year, rawText);
        });
    }

    private void HandleImportAotyClipboard(JsonElement root)
    {
        var targetKind = root.TryGetProperty("targetKind", out var tk) ? tk.GetString() ?? "2010s" : "2010s";
        int? year = ReadNullableInt(root, "year");

        if (!TryGetClipboardText(out var text, out var clipErr))
        {
            PostToWeb("toast", new { message = $"读取剪贴板失败：{clipErr ?? "剪贴板被占用，请重试"}" });
            PostToWeb("importResult", new { success = false, imported = 0, targetKind });
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            PostToWeb("toast", new { message = "剪贴板为空，请先在榜单网页按 Ctrl+A、Ctrl+C" });
            PostToWeb("importResult", new { success = false, imported = 0, targetKind });
            return;
        }

        ProcessAotyImport(targetKind, year, text);
    }

    private void HandleClearAotyOverrides(JsonElement root)
    {
        var scope = root.TryGetProperty("scope", out var scEl) ? scEl.GetString() ?? "all" : "all";
        int? year = ReadNullableInt(root, "year");

        var (removed, label) = _offline.ClearCustomOverrides(scope, year);
        _lastImportPreview = null;

        if (_currentCritics != null && _currentState.IsConnected)
        {
            _critics.ApplyOfflineRankings(
                _currentCritics,
                _currentState.Artist,
                _currentState.Album,
                _currentCritics.WikipediaTitle,
                _settings.UseVerifiedUserScoreSnapshot,
                forceRefreshImported: true);
            _db.SaveCachedCritics(_currentCritics);
        }

        PushFullState();
        PostToWeb("toast", new
        {
            message = removed > 0 ? $"已清空 {label}（{removed} 条）" : $"当前没有可清空的{label}"
        });
    }

    private static string ReadTextFileSafely(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0) return string.Empty;

        // Detect BOM (UTF-8 / UTF-16 LE / UTF-16 BE)
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return System.Text.Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return System.Text.Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            var strictUtf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            return strictUtf8.GetString(bytes);
        }
        catch (System.Text.DecoderFallbackException)
        {
            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                return System.Text.Encoding.GetEncoding("GB18030").GetString(bytes);
            }
            catch
            {
                return System.Text.Encoding.UTF8.GetString(bytes);
            }
        }
    }

    private void ProcessAotyImport(string targetKind, int? year, string rawText)
    {
        var (imported, preview) = _offline.ImportAotyListText(targetKind, year, rawText);
        if (imported > 0)
        {
            if (_currentCritics != null && _currentState.IsConnected)
            {
                _critics.ApplyOfflineRankings(
                    _currentCritics,
                    _currentState.Artist,
                    _currentState.Album,
                    _currentCritics.WikipediaTitle,
                    _settings.UseVerifiedUserScoreSnapshot,
                    forceRefreshImported: true);
                _db.SaveCachedCritics(_currentCritics);
            }
            var label = targetKind switch
            {
                "2010s" => "AOTY 2010s 十年榜",
                "rym_chart" => "RYM 官方评分榜",
                "aoty_users" => "AOTY 官方用户评分榜",
                "cm_sales" => "ChartMasters 全球销量",
                _ => $"AOTY {year} 年终榜"
            };
            var previewStr = preview.Count > 0 ? string.Join(" · ", preview) : "";
            _lastImportPreview = string.IsNullOrEmpty(previewStr) ? null : $"{label}（{imported}条）：{previewStr}";
            PushFullState();
            PostToWeb("importResult", new { success = true, imported, targetKind, preview });
            var toastMsg = string.IsNullOrEmpty(previewStr)
                ? $"已导入 {label}（{imported} 条）"
                : $"已导入 {label}（{imported}条）：{previewStr}";
            PostToWeb("toast", new { message = toastMsg });
        }
        else
        {
            bool looksCloudflare = rawText.Contains("Just a moment...", StringComparison.OrdinalIgnoreCase)
                || rawText.Contains("Checking your browser", StringComparison.OrdinalIgnoreCase)
                || rawText.Contains("cf-browser-verification", StringComparison.OrdinalIgnoreCase)
                || rawText.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase);

            var msg = looksCloudflare
                ? "检测到 Cloudflare 验证页，请等榜单完全加载后再保存网页或全选复制"
                : "未识别到榜单条目，请确认下拉框所选榜单类型与网页/文本/CSV内容匹配";

            PostToWeb("importResult", new { success = false, imported = 0, targetKind });
            PostToWeb("toast", new { message = msg });
        }
    }

    private void HandleParseClipboardUserScores()
    {
        if (!_currentState.IsConnected || string.IsNullOrWhiteSpace(_currentState.AlbumKey))
        {
            PostToWeb("toast", new { message = "当前没有正在播放的专辑" });
            return;
        }

        TryGetClipboardText(out var text, out _);

        if (string.IsNullOrWhiteSpace(text))
        {
            PostToWeb("toast", new { message = "剪贴板为空，请先在 RYM 或 AOTY 专辑页全选复制" });
            return;
        }

        var critics = _currentCritics ?? new AlbumCritics
        {
            AlbumKey = _currentState.AlbumKey,
            MatchedAlbumTitle = _currentState.Album,
            MatchedArtist = _currentState.Artist,
            ReleaseYear = _currentState.ReleaseYear
        };

        var found = new List<string>();

        // 1. Parse RYM Rating (e.g., "RYM Rating\n3.84 / 5.0 from 12,450 ratings" or "3.84 / 5")
        var rymMatch = Regex.Match(text, @"(?:RYM\s+Rating[\s\r\n]{0,20})?([0-4]\.\d{2}|5\.00)\s*/\s*5(?:\.0)?", RegexOptions.IgnoreCase);
        if (rymMatch.Success && double.TryParse(rymMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rymVal) && rymVal is >= 0.5 and <= 5.0)
        {
            critics.RymScore = Math.Round(rymVal, 2);
            found.Add($"RYM {critics.RymScore:0.00}");
        }

        var rymRankMatch = Regex.Match(text, @"#(\d{1,5})\s+overall", RegexOptions.IgnoreCase);
        if (rymRankMatch.Success && int.TryParse(rymRankMatch.Groups[1].Value, out var rRank) && rRank is >= 1 and <= 5000)
        {
            critics.RymRank = rRank;
        }

        // 2. Parse AOTY User Score (supports both "USER SCORE\n86" and "86\nUSER SCORE")
        var aotyUserAfter = Regex.Match(text, @"USER\s+SCORE[\s\r\n:]{1,20}(\d{1,3})\b(?:[\s\S]{0,80}?(?:Based\s+on\s+)?([\d,]+)\s+ratings)?", RegexOptions.IgnoreCase);
        var aotyUserBefore = Regex.Match(text, @"\b(\d{1,3})\s*[\r\n]{1,6}USER\s+SCORE\b(?:[\s\S]{0,80}?(?:Based\s+on\s+)?([\d,]+)\s+ratings)?", RegexOptions.IgnoreCase);
        var aotyUserMatch = aotyUserAfter.Success ? aotyUserAfter : aotyUserBefore;
        if (aotyUserMatch.Success && int.TryParse(aotyUserMatch.Groups[1].Value, out var aotyVal) && aotyVal is >= 1 and <= 100)
        {
            critics.AotyUserScore = aotyVal;
            if (aotyUserMatch.Groups[2].Success && int.TryParse(aotyUserMatch.Groups[2].Value.Replace(",", ""), out var cnt))
            {
                critics.AotyUserRatingCount = cnt;
            }
            found.Add($"AOTY {aotyVal}");
        }

        // 3. Optional AOTY Critic Score fallback if Metacritic is missing
        if (!critics.MetacriticScore.HasValue)
        {
            var criticMatch = Regex.Match(text, @"CRITIC\s+SCORE[\s\r\n]{1,20}(\d{1,3})\b", RegexOptions.IgnoreCase);
            if (criticMatch.Success && int.TryParse(criticMatch.Groups[1].Value, out var cVal) && cVal is >= 1 and <= 100)
            {
                critics.MetacriticScore = cVal;
                found.Add($"乐评 {cVal}");
            }
        }

        // 4. Optional ChartMasters CSPC / EAS sales detection
        var cmMatch = Regex.Match(text, @"(?:CSPC|Total\s+EAS|EAS)[\s\r\n:=]{1,14}([\d,.]+)\s*(million|mil|m|k)?\b", RegexOptions.IgnoreCase);
        if (cmMatch.Success && double.TryParse(cmMatch.Groups[1].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var cmVal) && cmVal > 0)
        {
            var unit = cmMatch.Groups[2].Value.ToLowerInvariant();
            long units = unit switch
            {
                "million" or "mil" or "m" => (long)Math.Round(cmVal * 1_000_000),
                "k" => (long)Math.Round(cmVal * 1_000),
                _ => cmVal >= 10_000 ? (long)Math.Round(cmVal) : 0
            };
            if (units is >= 10_000 and < 500_000_000)
            {
                critics.CmCspcTotal = units;
                found.Add($"CM {units / 1_000_000.0:0.0}M");
            }
        }

        if (found.Count == 0)
        {
            PostToWeb("toast", new { message = "未识别到 RYM/AOTY 评分，请在专辑页按 Ctrl+A、Ctrl+C 后再点" });
            return;
        }

        critics.IsManualOverride = true;
        critics.CacheSchemaVersion = CriticAggregatorService.CurrentCacheSchemaVersion;
        critics.FetchedAt = DateTimeOffset.UtcNow;
        _db.SaveCachedCritics(critics);
        _currentCritics = critics;
        PushFullState();
        PostToWeb("toast", new { message = $"已自动识别并保存：{string.Join(" · ", found)}" });
    }

    private static bool IsLaunchAtStartupRegistered()
    {
        try
        {
            const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: false);
            var val = key?.GetValue("SleeveNote") as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyLaunchAtStartup(bool enabled)
    {
        try
        {
            const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true);
            if (key == null) return;

            if (enabled)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath) && exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    key.DeleteValue("AppleMusicCompanion", throwOnMissingValue: false);
                    key.DeleteValue("MusicCompanion", throwOnMissingValue: false);
                    key.SetValue("SleeveNote", $"\"{exePath}\" --startup");
                    AppLogger.Info("Startup", $"Enabled Windows launch-at-startup: \"{exePath}\" --startup");
                }
            }
            else
            {
                key.DeleteValue("SleeveNote", throwOnMissingValue: false);
                key.DeleteValue("MusicCompanion", throwOnMissingValue: false);
                key.DeleteValue("AppleMusicCompanion", throwOnMissingValue: false);
                AppLogger.Info("Startup", "Disabled Windows launch-at-startup.");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("Startup", $"Failed to update Windows startup registry: {ex.Message}");
        }
    }

    public void SetLaunchAtStartupFromTray(bool enabled)
    {
        _settings.LaunchAtStartup = enabled;
        _db.SaveSettings(_settings);
        ApplyLaunchAtStartup(enabled);
        PushFullState();
        PostToWeb("toast", new { message = enabled ? "已开启 Windows 开机自启（后台托盘）" : "已关闭 Windows 开机自启" });
    }

    private void HandleSaveSettings(JsonElement root)
    {
        if (!root.TryGetProperty("settings", out var sEl)) return;
        var updated = JsonSerializer.Deserialize<AppSettings>(sEl.GetRawText(), JsonOpts);
        if (updated == null) return;

        updated.Thresholds ??= new DisplayThresholds();
        updated.SectionOrder = AppSettings.NormalizeSectionOrder(updated.SectionOrder);
        _settings = updated;
        _db.SaveSettings(_settings);
        ApplyLaunchAtStartup(_settings.LaunchAtStartup);
        bool isDark = _settings.Theme != "light";
        Background = isDark
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(28, 28, 30))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 255, 255));
        WindowDockService.ApplyDwmTheme(this, isDark);
        _dock.Configure(_settings.DockSide, _settings.PanelWidth, _settings.AutoHideWhenAppleMusicClosed);
        if (_currentCritics != null && _currentState.IsConnected)
        {
            _critics.ApplyOfflineRankings(_currentCritics, _currentState.Artist, _currentState.Album, _currentCritics.WikipediaTitle, _settings.UseVerifiedUserScoreSnapshot);
        }
        PushFullState();
        PostToWeb("toast", new { message = "设置已保存" });
    }

    private static int? ReadNullableInt(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var ns)) return ns;
        return null;
    }

    private static double? ReadNullableDouble(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el)) return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var n)) return n;
        if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var ns)) return ns;
        return null;
    }

    private void OnLocalSyncReceived(LocalSyncEvent ev)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_currentCritics != null && _currentState.IsConnected)
            {
                _critics.ApplyOfflineRankings(
                    _currentCritics,
                    _currentState.Artist,
                    _currentState.Album,
                    _currentCritics.WikipediaTitle,
                    _settings.UseVerifiedUserScoreSnapshot,
                    forceRefreshImported: true);
                _db.SaveCachedCritics(_currentCritics);
            }

            var label = ev.Source switch
            {
                "rym_album" => "RYM 专辑页",
                "rym_chart" => "RYM 榜单",
                "aoty_album" => "AOTY 专辑页",
                "aoty_users" => "AOTY 用户榜",
                "2010s" => "AOTY 2010s 十年榜",
                "chartmasters" => "ChartMasters 全球销量",
                "cm_sales" => "ChartMasters 全球销量",
                _ => "浏览器同步"
            };
            var previewStr = ev.PreviewTop3.Count > 0 ? string.Join(" · ", ev.PreviewTop3) : "";
            _lastImportPreview = string.IsNullOrEmpty(previewStr)
                ? $"已同步 {label}（{ev.Count} 条）"
                : $"{label}（{ev.Count}条）：{previewStr}";

            PushFullState();
            PostToWeb("toast", new
            {
                message = string.IsNullOrEmpty(previewStr)
                    ? $"已从 {label} 自动同步 {ev.Count} 条"
                    : $"已同步 {label}（{ev.Count}条）：{previewStr}"
            });
        });
    }

    private void HandleCopySyncUserscript()
    {
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "Data", "apple_music_companion_sync.user.js");
        if (!File.Exists(scriptPath))
        {
            PostToWeb("toast", new { message = "未找到内置同步脚本文件" });
            return;
        }
        try
        {
            var code = File.ReadAllText(scriptPath, System.Text.Encoding.UTF8);
            if (TrySetClipboardText(code, out var clipErr))
            {
                PostToWeb("toast", new { message = "已复制油猴脚本！打开 Tampermonkey 新建脚本粘贴保存即可" });
            }
            else
            {
                PostToWeb("toast", new { message = $"剪贴板暂时被占用（{clipErr}），可点右侧「定位脚本文件」直接打开" });
            }
        }
        catch (Exception ex)
        {
            PostToWeb("toast", new { message = $"复制失败：{ex.Message}" });
        }
    }

    private bool TrySetClipboardText(string text, out string? error)
    {
        error = null;
        if (string.IsNullOrEmpty(text)) return true;

        try
        {
            System.Windows.Forms.Clipboard.SetDataObject(text, copy: true, retryTimes: 12, retryDelay: 40);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        // Fallback: direct Win32 OpenClipboard + CF_UNICODETEXT (avoids OLE clipboard contention)
        var hwnd = new WindowInteropHelper(this).Handle;
        if (TrySetClipboardTextWin32(hwnd, text) || TrySetClipboardTextWin32(IntPtr.Zero, text))
        {
            error = null;
            return true;
        }

        return false;
    }

    private static bool TrySetClipboardTextWin32(IntPtr ownerHwnd, string text)
    {
        const uint CF_UNICODETEXT = 13;
        const uint GMEM_MOVEABLE = 0x0002;

        for (int attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(ownerHwnd))
            {
                IntPtr hGlobal = IntPtr.Zero;
                try
                {
                    if (!EmptyClipboard()) return false;
                    int byteCount = (text.Length + 1) * 2;
                    hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)byteCount);
                    if (hGlobal == IntPtr.Zero) return false;

                    IntPtr target = GlobalLock(hGlobal);
                    if (target == IntPtr.Zero) return false;
                    try
                    {
                        Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                        Marshal.WriteInt16(target, text.Length * 2, 0);
                    }
                    finally
                    {
                        GlobalUnlock(hGlobal);
                    }

                    if (SetClipboardData(CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
                    {
                        return false;
                    }

                    hGlobal = IntPtr.Zero; // Ownership transferred to Windows
                    return true;
                }
                finally
                {
                    if (hGlobal != IntPtr.Zero) GlobalFree(hGlobal);
                    CloseClipboard();
                }
            }

            Thread.Sleep(35);
        }

        return false;
    }

    private static bool TryGetClipboardText(out string text, out string? error)
    {
        text = string.Empty;
        error = null;

        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (System.Windows.Forms.Clipboard.ContainsText())
                {
                    text = System.Windows.Forms.Clipboard.GetText() ?? string.Empty;
                    return true;
                }
                if (System.Windows.Clipboard.ContainsText())
                {
                    text = System.Windows.Clipboard.GetText() ?? string.Empty;
                    return true;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Thread.Sleep(35);
            }
        }

        return false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    private void HandleOpenSyncUserscriptFolder()
    {
        var scriptPath = Path.Combine(AppContext.BaseDirectory, "Data", "apple_music_companion_sync.user.js");
        if (!File.Exists(scriptPath))
        {
            PostToWeb("toast", new { message = "未找到内置同步脚本文件" });
            return;
        }
        try
        {
            AppLogger.SelectFileInExplorer(scriptPath);
        }
        catch { }
    }

    private void HandleHotBackupDatabase()
    {
        _ = Task.Run(() =>
        {
            try
            {
                _tracker.Flush();
                var backupPath = _db.BackupDatabaseToFile();
                PostToWeb("toast", new { message = $"已热备份数据库：{Path.GetFileName(backupPath)}" });
                AppLogger.SelectFileInExplorer(backupPath);
            }
            catch (Exception ex)
            {
                AppLogger.Error("Database", "Hot backup failed", ex);
                PostToWeb("toast", new { message = $"热备份数据库失败：{ex.Message}" });
            }
        });
    }

    private void HandleRestoreDatabase()
    {
        Dispatcher.BeginInvoke(() =>
        {
            string? selectedPath = null;
            try
            {
                _dock.SetModalDialogOpen(true);
                var backupDir = Path.Combine(_db.DatabaseDirectory, "Backups");
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "选择要恢复的 Sleeve Note 数据库备份",
                    Filter = "SQLite 数据库备份 (*.db;*.bak)|*.db;*.bak|所有文件 (*.*)|*.*",
                    InitialDirectory = Directory.Exists(backupDir) ? backupDir : _db.DatabaseDirectory,
                    CheckFileExists = true
                };

                if (dlg.ShowDialog(this) != true)
                {
                    return;
                }
                selectedPath = dlg.FileName;

                var confirm = System.Windows.MessageBox.Show(
                    $"确定要从以下备份恢复数据库吗？\n\n{selectedPath}\n\n恢复前会自动校验数据库完整性，并将当前 companion.db 备份为 .bak 文件，不会直接覆盖丢失。",
                    "Sleeve Note - 从备份恢复数据库",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (confirm != MessageBoxResult.Yes)
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Database", "Failed to open restore dialog", ex);
                PostToWeb("toast", new { message = $"打开恢复对话框失败：{ex.Message}" });
                return;
            }
            finally
            {
                _dock.SetModalDialogOpen(false);
            }

            if (string.IsNullOrWhiteSpace(selectedPath)) return;

            try
            {
                _tracker.Flush();
                var safetyBak = _db.RestoreDatabaseFromFile(selectedPath);

                _settings = _db.LoadSettings();
                _dock.Configure(_settings.DockSide, _settings.PanelWidth, _settings.AutoHideWhenAppleMusicClosed);
                WindowDockService.ApplyDwmTheme(this, _settings.Theme != "light");

                if (_currentState.IsConnected && !string.IsNullOrWhiteSpace(_currentState.AlbumKey))
                {
                    var reloaded = _db.GetCachedCritics(_currentState.AlbumKey);
                    if (reloaded != null)
                    {
                        _critics.ApplyOfflineRankings(reloaded, _currentState.Artist, _currentState.Album, reloaded.WikipediaTitle, _settings.UseVerifiedUserScoreSnapshot);
                        _currentCritics = reloaded;
                    }
                }

                PushFullState();
                PostToWeb("archive", _db.GetArchivePayload());
                PostToWeb("toast", new { message = $"已从备份恢复（原库已存为 {Path.GetFileName(safetyBak)}）" });
            }
            catch (Exception ex)
            {
                AppLogger.Error("Database", $"Restore database failed from '{selectedPath}'", ex);
                PostToWeb("toast", new { message = $"恢复数据库失败：{ex.Message}" });
            }
        });
    }

    private void PushFullState()
    {
        var stats = _tracker.GetCurrentSnapshot();
        var albumRating = string.IsNullOrWhiteSpace(_currentState.AlbumKey)
            ? null
            : _db.GetUserRating("album", _currentState.AlbumKey);
        var trackRating = string.IsNullOrWhiteSpace(_currentState.TrackKey)
            ? null
            : _db.GetUserRating("track", _currentState.TrackKey);
        var effectiveGenre = !string.IsNullOrWhiteSpace(_currentState.Genre)
            ? _currentState.Genre
            : _currentCritics?.PrimaryGenre;
        var trackAccolades = _currentState.IsConnected && !string.IsNullOrWhiteSpace(_currentState.Title)
            ? _offline.FindTrackChartAccolades(_currentState.Artist, _currentState.Title, _currentState.Album, effectiveGenre)
            : null;

        PostToWeb("state", new
        {
            nowPlaying = _currentState,
            critics = _currentCritics,
            liveMetrics = _currentLiveMetrics,
            trackAccolades,
            isLoadingCritics = _isLoadingCritics,
            stats,
            albumRating,
            trackRating,
            settings = _settings,
            overridesSummary = _offline.GetOverridesSummary(),
            lastImportPreview = _lastImportPreview,
            syncServer = new
            {
                isRunning = _syncServer.IsRunning,
                port = _syncServer.Port
            },
            appInfo = new
            {
                version = AppLogger.AppVersion,
                buildTimestamp = AppLogger.BuildTimestamp,
                webView2Version = AppLogger.DetectedWebView2Version ?? "未知"
            },
            updateInfo = new
            {
                status = _updateStatus,
                currentVersion = AppLogger.AppVersion,
                latestVersion = _latestUpdateVersion,
                latestTag = _latestUpdateTag,
                releaseUrl = _latestUpdateUrl ?? UpdateCheckService.ReleasesPageUrl
            },
            dock = new
            {
                isDrawerMode = _dock.IsDrawerMode,
                isCollapsed = _dock.IsCollapsed,
                isHoverPeek = _dock.IsHoverPeek,
                side = _settings.DockSide
            }
        });
    }

    private void PostToWeb(string type, object payload)
    {
        if (!_webReady) return;
        var msg = JsonSerializer.Serialize(new { type, payload }, JsonOpts);
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                WebView.CoreWebView2?.PostWebMessageAsJson(msg);
            }
            catch { }
        });
    }

    private void PrepareAnimatedExpand()
    {
        if (_webReady && _dock.IsCollapsed)
        {
            PostToWeb("prepareExpand", new { side = _settings.DockSide });
        }
    }

    private void RequestAnimatedCollapse(bool fromAutoRetract)
    {
        if (_dock.IsCollapsed)
        {
            _dock.ClearPendingAutoRetract();
            return;
        }

        if (!_webReady)
        {
            if (fromAutoRetract) _dock.CommitAutoRetractCollapse();
            else _dock.SetCollapsed(true);
            PushFullState();
            return;
        }

        _collapseFallbackCts?.Cancel();
        _collapseFallbackCts?.Dispose();
        var cts = new CancellationTokenSource();
        _collapseFallbackCts = cts;

        int seq = Interlocked.Increment(ref _collapseSeq);
        _pendingCollapseFromAutoRetract = fromAutoRetract;

        PostToWeb("prepareCollapse", new
        {
            seq,
            side = _settings.DockSide
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(210, cts.Token);
                if (!cts.Token.IsCancellationRequested)
                {
                    _ = Dispatcher.BeginInvoke(() => CommitAnimatedCollapse(seq));
                }
            }
            catch (OperationCanceledException) { }
        }, cts.Token);
    }

    private void CommitAnimatedCollapse(int seq)
    {
        if (seq != Volatile.Read(ref _collapseSeq) || _dock.IsCollapsed) return;

        _collapseFallbackCts?.Cancel();
        _collapseFallbackCts?.Dispose();
        _collapseFallbackCts = null;

        bool fromAuto = _pendingCollapseFromAutoRetract;
        _pendingCollapseFromAutoRetract = false;

        if (fromAuto) _dock.CommitAutoRetractCollapse();
        else _dock.SetCollapsed(true);
        PushFullState();
    }

    private void CancelPendingCollapse(bool notifyWeb)
    {
        Interlocked.Increment(ref _collapseSeq);
        _pendingCollapseFromAutoRetract = false;
        _collapseFallbackCts?.Cancel();
        _collapseFallbackCts?.Dispose();
        _collapseFallbackCts = null;
        _dock.ClearPendingAutoRetract();
        if (notifyWeb && _webReady)
        {
            PostToWeb("cancelCollapse", new { });
        }
    }

    public void ShowAndFocusFromTray()
    {
        CancelPendingCollapse(notifyWeb: true);
        bool wasCollapsed = _dock.IsCollapsed;
        _dock.SetHiddenToTray(false);
        _dock.SetForceVisible(true);
        if (wasCollapsed) PrepareAnimatedExpand();
        _dock.SetCollapsed(false);
        Show();
        Activate();
        if (!wasCollapsed) PushFullState();
    }

    public void ToggleCollapseFromTray()
    {
        if (_dock.IsHiddenToTray || !IsVisible)
        {
            CancelPendingCollapse(notifyWeb: true);
            bool wasCollapsed = _dock.IsCollapsed;
            _dock.SetHiddenToTray(false);
            _dock.SetForceVisible(true);
            if (wasCollapsed) PrepareAnimatedExpand();
            _dock.SetCollapsed(false);
            Show();
            Activate();
            if (!wasCollapsed) PushFullState();
        }
        else if (_dock.IsCollapsed)
        {
            CancelPendingCollapse(notifyWeb: false);
            PrepareAnimatedExpand();
            _dock.SetCollapsed(false);
        }
        else
        {
            RequestAnimatedCollapse(fromAutoRetract: false);
        }
    }

    public void SetDockSideFromTray(string side)
    {
        _settings.DockSide = side;
        _db.SaveSettings(_settings);
        _dock.Configure(_settings.DockSide, _settings.PanelWidth, _settings.AutoHideWhenAppleMusicClosed);
        ShowAndFocusFromTray();
    }

    private void ScheduleSilentUpdateCheck()
    {
        if (_silentUpdateCheckStarted) return;
        _silentUpdateCheckStarted = true;

        _updateCts?.Cancel();
        _updateCts?.Dispose();
        var cts = new CancellationTokenSource();
        _updateCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(6), cts.Token);
                if (cts.Token.IsCancellationRequested) return;
                await RunUpdateCheckAsync(isManual: false, fromTray: false, cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.Warn("UpdateCheck", $"Background update check error: {ex.Message}");
            }
        }, cts.Token);
    }

    public void TriggerUpdateCheckFromTray()
    {
        _ = RunUpdateCheckAsync(isManual: true, fromTray: true);
    }

    private async Task RunUpdateCheckAsync(bool isManual, bool fromTray, CancellationToken ct = default)
    {
        if (isManual)
        {
            _updateStatus = "checking";
            PushFullState();
        }

        var result = await _updateChecker.CheckLatestAsync(AppLogger.AppVersion, ct);
        if (ct.IsCancellationRequested) return;

        if (!result.Success)
        {
            if (isManual)
            {
                _updateStatus = "failed";
                PushFullState();
                if (fromTray && (_dock.IsHiddenToTray || !IsVisible))
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        System.Windows.MessageBox.Show(
                            "检查更新失败，请检查网络连接后重试。",
                            "Sleeve Note - 检查更新",
                            MessageBoxButton.OK,
                            MessageBoxImage.Warning);
                    });
                }
                else
                {
                    PostToWeb("toast", new { message = "检查更新失败，请稍后重试" });
                }
            }
            return;
        }

        _latestUpdateVersion = result.LatestVersion;
        _latestUpdateTag = result.LatestTag;
        _latestUpdateUrl = result.ReleaseUrl;

        if (result.HasUpdate)
        {
            _updateStatus = "available";
            PushFullState();

            var verLabel = !string.IsNullOrWhiteSpace(result.LatestTag) ? result.LatestTag : $"v{result.LatestVersion}";
            if (isManual)
            {
                if (fromTray && (_dock.IsHiddenToTray || !IsVisible))
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        var choice = System.Windows.MessageBox.Show(
                            $"发现新版本 {verLabel}（当前版本 v{AppLogger.AppVersion}）。\n\n是否立即打开下载页面？",
                            "Sleeve Note - 发现新版本",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Information);
                        if (choice == MessageBoxResult.Yes)
                        {
                            AppLogger.OpenExternalUrl(_latestUpdateUrl ?? UpdateCheckService.ReleasesPageUrl);
                        }
                    });
                }
                else
                {
                    PostToWeb("toast", new { message = $"发现新版本 {verLabel}，可在设置中点击前往下载" });
                }
            }
            else if (!_silentUpdateNotified)
            {
                _silentUpdateNotified = true;
                PostToWeb("toast", new { message = $"发现新版本 {verLabel}，可在设置中前往下载" });
            }
        }
        else
        {
            _updateStatus = "latest";
            PushFullState();

            if (isManual)
            {
                if (fromTray && (_dock.IsHiddenToTray || !IsVisible))
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        System.Windows.MessageBox.Show(
                            $"当前已是最新版本 v{AppLogger.AppVersion}。",
                            "Sleeve Note - 检查更新",
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    });
                }
                else
                {
                    PostToWeb("toast", new { message = $"当前已是最新 v{AppLogger.AppVersion}" });
                }
            }
        }
    }

    public void ShutdownServices()
    {
        _fetchCts?.Cancel();
        _fetchCts?.Dispose();
        _liveMetricsCts?.Cancel();
        _liveMetricsCts?.Dispose();
        _updateCts?.Cancel();
        _updateCts?.Dispose();
        _collapseFallbackCts?.Cancel();
        _collapseFallbackCts?.Dispose();
        _syncServer.Dispose();
        _dock.Dispose();
        _tracker.Dispose();
        _smtc.Dispose();
        _critics.Dispose();
        _streamingHdd.Dispose();
        _updateChecker.Dispose();
    }
}
