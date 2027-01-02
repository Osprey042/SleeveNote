using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using AppleMusicCompanion.Models;

namespace AppleMusicCompanion.Services;

public sealed class StreamingAndHddService : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _diskCachePath;
    private readonly object _diskLock = new();
    private readonly Dictionary<string, string> _artistIdByNorm = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _artistIdByCompact = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, CachedArtistId> _extArtistIdCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KworbArtistCache> _kworbCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedUkSingles> _ukSinglesCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CachedSpotifyDaily> _spotifyDailyCache = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _hddLock = new(1, 1);
    private readonly SemaphoreSlim _melonRealtimeLock = new(1, 1);
    private readonly SemaphoreSlim _melonDailyLock = new(1, 1);
    private readonly SemaphoreSlim _amUsRealtimeLock = new(1, 1);
    private readonly SemaphoreSlim _amGlobalDailyLock = new(1, 1);
    private HddChartsCache? _hddCache;
    private MelonRealtimeChartsCache? _melonRealtimeCache;
    private MelonDailyChartCache? _melonDailyCache;
    private AppleMusicUsRealtimeCache? _amUsRealtimeCache;
    private AppleMusicGlobalDailyCache? _amGlobalDailyCache;

    private static readonly TimeSpan KworbTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan HddTtl = TimeSpan.FromHours(4);
    private static readonly TimeSpan MelonRealtimeTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MelonDailyTtl = TimeSpan.FromHours(2);
    private static readonly TimeSpan AppleMusicRealtimeTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan AppleMusicDailyTtl = TimeSpan.FromHours(2);
    private static readonly TimeSpan TrackChartHitTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan TrackChartMissTtl = TimeSpan.FromHours(2);
    private static readonly TimeSpan ExtArtistTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan ExtArtistMissTtl = TimeSpan.FromMinutes(20);
    private const int CurrentDiskCacheVersion = 5;

    private sealed class KworbArtistItem
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
    }

    private sealed record CachedArtistId(string? ArtistId, DateTimeOffset ExpiresAt);
    private sealed record KworbEntry(string Title, string NormRaw, string NormClean, string CompactClean, string[] Tokens, long Streams, long Daily, string? TrackId = null);
    private sealed record KworbArtistCache(string ArtistId, List<KworbEntry> Albums, List<KworbEntry> Songs, DateTimeOffset FetchedAt);
    private sealed record CachedUkSingles(UkSinglesChartRun? Run, DateTimeOffset ExpiresAt);
    private sealed record CachedSpotifyDaily(SpotifyDailyChartRun? Run, DateTimeOffset ExpiresAt);

    public sealed record HddWeeklyRow(string NormArtist, string NormAlbum, string CompactArtist, string CompactAlbum, HddWeeklyMetrics Metrics);
    public sealed record HddYtdRow(string NormArtist, string NormAlbum, string CompactArtist, string CompactAlbum, HddYtdMetrics Metrics);
    private sealed record HddChartsCache(List<HddWeeklyRow> Weekly, List<HddYtdRow> Ytd, string? WeeklyDate, string? YtdDate, DateTimeOffset FetchedAt);

    public sealed record MelonChartRow(
        int Rank,
        string SongId,
        string Title,
        string Artist,
        string Album,
        string ChangeType,
        int? Change,
        string[] NormArtistKeys,
        string[] NormTrackKeys,
        string[] CompactTrackKeys,
        bool IsReRecording);
    private sealed record MelonRealtimeChartsCache(
        List<MelonChartRow> Top100,
        List<MelonChartRow> Hot100,
        string? Top100Date,
        string? Top100Time,
        string? Hot100Date,
        string? Hot100Time,
        DateTimeOffset FetchedAt);
    private sealed record MelonDailyChartCache(
        List<MelonChartRow> Daily,
        string? ChartDate,
        DateTimeOffset FetchedAt);

    public sealed record AppleMusicUsChartRow(
        int Rank,
        string Artist,
        string Title,
        string ChangeType,
        int? Change,
        string? AppleMusicUrl,
        string Source,
        string[] NormArtistKeys,
        string NormTitleRaw,
        string NormTitleClean,
        string CompactTitleClean,
        bool IsReRecording);

    public sealed record AppleMusicGlobalDailyRow(
        int Rank,
        string Artist,
        string Title,
        string ChangeType,
        int? Change,
        int? UsRank,
        int Days,
        int Peak,
        int? DaysAtPeak,
        string[] NormArtistKeys,
        string NormTitleRaw,
        string NormTitleClean,
        string CompactTitleClean,
        bool IsReRecording);

    private sealed record AppleMusicUsRealtimeCache(
        List<AppleMusicUsChartRow> Songs,
        List<AppleMusicUsChartRow> Albums,
        string? SongsUpdated,
        string? AlbumsUpdated,
        DateTimeOffset FetchedAt);

    private sealed record AppleMusicGlobalDailyCache(
        List<AppleMusicGlobalDailyRow> Songs,
        List<AppleMusicGlobalDailyRow> Albums,
        string? SongsDate,
        string? AlbumsDate,
        DateTimeOffset FetchedAt);

    private sealed class DiskCachePayload
    {
        public int Version { get; set; } = CurrentDiskCacheVersion;
        public Dictionary<string, CachedArtistId> ExtArtistIds { get; set; } = new();
        public Dictionary<string, KworbArtistCache> Kworb { get; set; } = new();
        public Dictionary<string, CachedUkSingles> UkSingles { get; set; } = new();
        public Dictionary<string, CachedSpotifyDaily> SpotifyDaily { get; set; } = new();
        public HddChartsCache? Hdd { get; set; }
        public MelonRealtimeChartsCache? MelonRealtime { get; set; }
        public MelonDailyChartCache? MelonDaily { get; set; }
        public AppleMusicUsRealtimeCache? AppleMusicUsRealtime { get; set; }
        public AppleMusicGlobalDailyCache? AppleMusicGlobalDaily { get; set; }
    }

    public StreamingAndHddService()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(18)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");

        var dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AppleMusicCompanion");
        Directory.CreateDirectory(dataDir);
        _diskCachePath = Path.Combine(dataDir, "live_metrics_cache.json");

        LoadKworbArtistsIndex();
        LoadDiskCache();
    }

    public int LoadedArtistsCount => _artistIdByNorm.Count;

    private void LoadKworbArtistsIndex()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "Data", "kworb_spotify_artists.json");
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path);
            var items = JsonSerializer.Deserialize<List<KworbArtistItem>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (items == null) return;

            foreach (var it in items)
            {
                if (string.IsNullOrWhiteSpace(it.Id) || string.IsNullOrWhiteSpace(it.Name)) continue;
                var norm = MetadataCleaner.NormalizeForMatch(it.Name);
                if (string.IsNullOrEmpty(norm)) continue;
                _artistIdByNorm.TryAdd(norm, it.Id);
                var compact = norm.Replace(" ", "");
                if (!string.IsNullOrEmpty(compact))
                    _artistIdByCompact.TryAdd(compact, it.Id);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Failed to load kworb artist index: {ex.Message}");
        }
    }

    private void LoadDiskCache()
    {
        try
        {
            if (!File.Exists(_diskCachePath)) return;
            var json = File.ReadAllText(_diskCachePath);
            var payload = JsonSerializer.Deserialize<DiskCachePayload>(json);
            if (payload == null) return;

            var now = DateTimeOffset.UtcNow;
            bool isV3OrNewer = payload.Version >= 3;
            foreach (var kv in payload.ExtArtistIds)
            {
                // Never load poisoned negative artist ID misses from disk
                if (!string.IsNullOrWhiteSpace(kv.Value.ArtistId) && kv.Value.ExpiresAt > now)
                    _extArtistIdCache[kv.Key] = kv.Value;
            }
            foreach (var kv in payload.Kworb)
            {
                if (now - kv.Value.FetchedAt < KworbTtl)
                    _kworbCache[kv.Key] = kv.Value;
            }
            if (payload.UkSingles != null)
            {
                foreach (var kv in payload.UkSingles)
                {
                    // v3+: drop older UK runs (originals could have been matched to "(Taylor's Version)" re-recording pages)
                    if (kv.Value.ExpiresAt > now && isV3OrNewer)
                        _ukSinglesCache[kv.Key] = kv.Value;
                }
            }
            if (payload.SpotifyDaily != null)
            {
                foreach (var kv in payload.SpotifyDaily)
                {
                    // Drop old v1/v2 SpotifyDaily entries (fixes truncated daily/null runs like Levitating & Blinding Lights)
                    if (isV3OrNewer && kv.Value.Run != null && kv.Value.ExpiresAt > now)
                        _spotifyDailyCache[kv.Key] = kv.Value;
                }
            }
            if (payload.Hdd != null && now - payload.Hdd.FetchedAt < HddTtl)
            {
                _hddCache = payload.Hdd;
            }
            if (payload.MelonRealtime != null && now - payload.MelonRealtime.FetchedAt < MelonRealtimeTtl)
            {
                _melonRealtimeCache = payload.MelonRealtime;
            }
            if (payload.MelonDaily != null && now - payload.MelonDaily.FetchedAt < MelonDailyTtl)
            {
                _melonDailyCache = payload.MelonDaily;
            }
            if (payload.AppleMusicUsRealtime != null && now - payload.AppleMusicUsRealtime.FetchedAt < AppleMusicRealtimeTtl)
            {
                _amUsRealtimeCache = payload.AppleMusicUsRealtime;
            }
            if (payload.AppleMusicGlobalDaily != null && now - payload.AppleMusicGlobalDaily.FetchedAt < AppleMusicDailyTtl)
            {
                _amGlobalDailyCache = payload.AppleMusicGlobalDaily;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Disk cache load skipped: {ex.Message}");
        }
    }

    private void SaveDiskCacheSafe()
    {
        Task.Run(() =>
        {
            lock (_diskLock)
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    var payload = new DiskCachePayload
                    {
                        Version = CurrentDiskCacheVersion,
                        ExtArtistIds = _extArtistIdCache
                            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value.ArtistId) && kv.Value.ExpiresAt > now)
                            .ToDictionary(kv => kv.Key, kv => kv.Value),
                        Kworb = _kworbCache
                            .Where(kv => now - kv.Value.FetchedAt < KworbTtl)
                            .ToDictionary(kv => kv.Key, kv => kv.Value),
                        UkSingles = _ukSinglesCache
                            .Where(kv => kv.Value.ExpiresAt > now)
                            .ToDictionary(kv => kv.Key, kv => kv.Value),
                        SpotifyDaily = _spotifyDailyCache
                            .Where(kv => kv.Value.Run != null && kv.Value.ExpiresAt > now)
                            .ToDictionary(kv => kv.Key, kv => kv.Value),
                        Hdd = _hddCache != null && now - _hddCache.FetchedAt < HddTtl ? _hddCache : null,
                        MelonRealtime = _melonRealtimeCache != null && now - _melonRealtimeCache.FetchedAt < MelonRealtimeTtl ? _melonRealtimeCache : null,
                        MelonDaily = _melonDailyCache != null && now - _melonDailyCache.FetchedAt < MelonDailyTtl ? _melonDailyCache : null,
                        AppleMusicUsRealtime = _amUsRealtimeCache != null && now - _amUsRealtimeCache.FetchedAt < AppleMusicRealtimeTtl ? _amUsRealtimeCache : null,
                        AppleMusicGlobalDaily = _amGlobalDailyCache != null && now - _amGlobalDailyCache.FetchedAt < AppleMusicDailyTtl ? _amGlobalDailyCache : null
                    };
                    var json = JsonSerializer.Serialize(payload);
                    File.WriteAllText(_diskCachePath, json);
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("StreamingHdd", $"Failed to persist disk cache: {ex.Message}");
                }
            }
        });
    }

    public void ClearNegativeCaches()
    {
        foreach (var kv in _extArtistIdCache.ToArray())
        {
            if (string.IsNullOrWhiteSpace(kv.Value.ArtistId))
                _extArtistIdCache.TryRemove(kv.Key, out _);
        }
        foreach (var kv in _spotifyDailyCache.ToArray())
        {
            if (kv.Value.Run == null)
                _spotifyDailyCache.TryRemove(kv.Key, out _);
        }
        foreach (var kv in _ukSinglesCache.ToArray())
        {
            if (kv.Value.Run == null)
                _ukSinglesCache.TryRemove(kv.Key, out _);
        }
    }

    public string? FindArtistIdOffline(string artist)
    {
        bool TryOne(string candidate, out string? found)
        {
            var primary = MetadataCleaner.ExtractPrimaryArtist(candidate);
            var norm = MetadataCleaner.NormalizeForMatch(primary);
            if (!string.IsNullOrEmpty(norm))
            {
                if (_artistIdByNorm.TryGetValue(norm, out found)) return true;
                var compact = norm.Replace(" ", "");
                if (!string.IsNullOrEmpty(compact) && _artistIdByCompact.TryGetValue(compact, out found)) return true;
            }
            found = null;
            return false;
        }

        if (TryOne(artist, out var direct)) return direct;
        foreach (var alias in OfflineRankingsService.GetGlobalArtistAliasFallbacks(artist))
        {
            if (TryOne(alias, out var hit)) return hit;
        }
        return null;
    }

    /// <summary>
    /// Fast 0ms synchronous cache lookup for instant updates on cold start & track switches.
    /// </summary>
    public LiveCommercialMetrics? TryLookupCached(
        string artist,
        string album,
        string track,
        string? wikiTitle = null,
        string? knownSpotifyTrackId = null,
        bool isKoreanTrack = false,
        string? knownMelonSongId = null)
    {
        var globalArtist = OfflineRankingsService.ResolvePreferredGlobalArtistName(artist);
        var artistId = FindArtistIdOffline(artist);
        if (artistId == null)
        {
            var normArtist = MetadataCleaner.NormalizeForMatch(MetadataCleaner.ExtractPrimaryArtist(globalArtist));
            if (_extArtistIdCache.TryGetValue(normArtist, out var hit) && hit.ExpiresAt > DateTimeOffset.UtcNow)
                artistId = hit.ArtistId;
        }

        SpotifyStreamMetrics? spotify = null;
        if (!string.IsNullOrEmpty(artistId)
            && _kworbCache.TryGetValue(artistId, out var kCache)
            && DateTimeOffset.UtcNow - kCache.FetchedAt < KworbTtl)
        {
            spotify = BuildSpotifyMetrics(kCache, album, track, wikiTitle);
        }

        HddWeeklyMetrics? hddW = null;
        HddYtdMetrics? hddY = null;
        var hc = _hddCache;
        if (hc != null && DateTimeOffset.UtcNow - hc.FetchedAt < HddTtl)
        {
            hddW = FindHddWeekly(hc.Weekly, globalArtist, album, wikiTitle);
            hddY = FindHddYtd(hc.Ytd, globalArtist, album, wikiTitle);
        }

        var trackKey = MetadataCleaner.BuildTrackKey(globalArtist, track);
        UkSinglesChartRun? ukRun = null;
        if (!string.IsNullOrWhiteSpace(trackKey)
            && _ukSinglesCache.TryGetValue(trackKey, out var ukHit)
            && ukHit.ExpiresAt > DateTimeOffset.UtcNow)
        {
            ukRun = ukHit.Run;
        }

        var effectiveTrackId = !string.IsNullOrWhiteSpace(knownSpotifyTrackId) ? knownSpotifyTrackId : spotify?.TrackId;
        SpotifyDailyChartRun? spoDailyRun = null;
        if (!string.IsNullOrWhiteSpace(effectiveTrackId)
            && _spotifyDailyCache.TryGetValue(effectiveTrackId, out var sdHit)
            && sdHit.ExpiresAt > DateTimeOffset.UtcNow)
        {
            spoDailyRun = sdHit.Run;
        }

        MelonLiveRankMetrics? melonRealtime = null;
        MelonLiveRankMetrics? melonDaily = null;
        bool wantMelon = !string.IsNullOrWhiteSpace(track) && (isKoreanTrack || !string.IsNullOrWhiteSpace(knownMelonSongId));
        if (wantMelon)
        {
            var now = DateTimeOffset.UtcNow;
            var mr = _melonRealtimeCache;
            if (mr != null && now - mr.FetchedAt < MelonRealtimeTtl)
            {
                melonRealtime = MatchMelonChartRow(mr.Top100, artist, track, knownMelonSongId, "TOP100", mr.Top100Date, mr.Top100Time)
                    ?? MatchMelonChartRow(mr.Hot100, artist, track, knownMelonSongId, "HOT100", mr.Hot100Date, mr.Hot100Time);
            }
            var md = _melonDailyCache;
            if (md != null && now - md.FetchedAt < MelonDailyTtl)
            {
                melonDaily = MatchMelonChartRow(md.Daily, artist, track, knownMelonSongId, "DAILY", md.ChartDate, null);
            }
        }

        AppleMusicRealtimeRankMetrics? amUsSongRt = null;
        AppleMusicRealtimeRankMetrics? amUsAlbumRt = null;
        var amRt = _amUsRealtimeCache;
        if (amRt != null && DateTimeOffset.UtcNow - amRt.FetchedAt < AppleMusicRealtimeTtl)
        {
            if (!string.IsNullOrWhiteSpace(track))
                amUsSongRt = MatchAppleMusicUsRealtime(amRt.Songs, artist, track, isAlbum: false, amRt.SongsUpdated);
            if (!string.IsNullOrWhiteSpace(album))
                amUsAlbumRt = MatchAppleMusicUsRealtime(amRt.Albums, artist, album, isAlbum: true, amRt.AlbumsUpdated, wikiTitle);
        }

        AppleMusicGlobalDailyMetrics? amGlobalSongDay = null;
        AppleMusicGlobalDailyMetrics? amGlobalAlbumDay = null;
        var amGd = _amGlobalDailyCache;
        if (amGd != null && DateTimeOffset.UtcNow - amGd.FetchedAt < AppleMusicDailyTtl)
        {
            if (!string.IsNullOrWhiteSpace(track))
                amGlobalSongDay = MatchAppleMusicGlobalDaily(amGd.Songs, artist, track, isAlbum: false, amGd.SongsDate);
            if (!string.IsNullOrWhiteSpace(album))
                amGlobalAlbumDay = MatchAppleMusicGlobalDaily(amGd.Albums, artist, album, isAlbum: true, amGd.AlbumsDate, wikiTitle);
        }

        if (spotify == null && hddW == null && hddY == null && ukRun == null && spoDailyRun == null
            && melonRealtime == null && melonDaily == null
            && amUsSongRt == null && amGlobalSongDay == null && amUsAlbumRt == null && amGlobalAlbumDay == null)
            return null;

        return new LiveCommercialMetrics
        {
            AlbumKey = MetadataCleaner.BuildAlbumKey(artist, album),
            TrackKey = trackKey,
            Spotify = spotify,
            HddWeekly = hddW,
            HddYtd = hddY,
            UkSinglesRun = ukRun,
            SpotifyDailyRun = spoDailyRun,
            MelonRealtime = melonRealtime,
            MelonDaily = melonDaily,
            AppleMusicUsSongRealtime = amUsSongRt,
            AppleMusicGlobalSongDaily = amGlobalSongDay,
            AppleMusicUsAlbumRealtime = amUsAlbumRt,
            AppleMusicGlobalAlbumDaily = amGlobalAlbumDay
        };
    }

    public bool HasCachedTrackCharts(
        string artist,
        string track,
        string? knownSpotifyTrackId = null,
        bool isKoreanTrack = false,
        string? knownMelonSongId = null)
    {
        var now = DateTimeOffset.UtcNow;
        var globalArtist = OfflineRankingsService.ResolvePreferredGlobalArtistName(artist);
        var trackKey = MetadataCleaner.BuildTrackKey(globalArtist, track);
        bool ukCached = string.IsNullOrWhiteSpace(track)
            || (_ukSinglesCache.TryGetValue(trackKey, out var uk) && uk.ExpiresAt > now);
        bool sdCached = string.IsNullOrWhiteSpace(knownSpotifyTrackId)
            || (_spotifyDailyCache.TryGetValue(knownSpotifyTrackId, out var sd) && sd.ExpiresAt > now);
        bool wantMelon = !string.IsNullOrWhiteSpace(track) && (isKoreanTrack || !string.IsNullOrWhiteSpace(knownMelonSongId));
        bool melonCached = !wantMelon
            || ((_melonRealtimeCache != null && now - _melonRealtimeCache.FetchedAt < MelonRealtimeTtl)
                && (_melonDailyCache != null && now - _melonDailyCache.FetchedAt < MelonDailyTtl));
        return ukCached && sdCached && melonCached;
    }

    public async Task<LiveCommercialMetrics?> FetchAsync(
        string artist,
        string album,
        string track,
        string? wikiTitle = null,
        string? knownSpotifyTrackId = null,
        CancellationToken ct = default,
        bool isKoreanTrack = false,
        string? knownMelonSongId = null)
    {
        if (string.IsNullOrWhiteSpace(artist)) return null;

        var globalArtist = OfflineRankingsService.ResolvePreferredGlobalArtistName(artist);
        var kworbTask = FetchSpotifySafeAsync(artist, album, track, wikiTitle, ct);
        var hddTask = EnsureHddChartsSafeAsync(ct);
        var ukTask = !string.IsNullOrWhiteSpace(track)
            ? FetchUkSinglesSafeAsync(globalArtist, track, ct)
            : Task.FromResult<UkSinglesChartRun?>(null);
        var knownDailyTask = !string.IsNullOrWhiteSpace(knownSpotifyTrackId)
            ? FetchSpotifyDailyRunSafeAsync(knownSpotifyTrackId, ct)
            : Task.FromResult<SpotifyDailyChartRun?>(null);

        bool wantMelon = !string.IsNullOrWhiteSpace(track) && (isKoreanTrack || !string.IsNullOrWhiteSpace(knownMelonSongId));
        var melonRtTask = wantMelon ? EnsureMelonRealtimeSafeAsync(ct) : Task.FromResult<MelonRealtimeChartsCache?>(null);
        var melonDayTask = wantMelon ? EnsureMelonDailySafeAsync(ct) : Task.FromResult<MelonDailyChartCache?>(null);
        var amRtTask = EnsureAppleMusicUsRealtimeSafeAsync(ct);
        var amGdTask = EnsureAppleMusicGlobalDailySafeAsync(ct);

        await Task.WhenAll(kworbTask, hddTask, ukTask, knownDailyTask, melonRtTask, melonDayTask, amRtTask, amGdTask);

        var spotify = kworbTask.Result;
        var hdd = hddTask.Result;
        var ukRun = ukTask.Result;
        var spoDailyRun = knownDailyTask.Result;
        var melonRtCache = melonRtTask.Result;
        var melonDayCache = melonDayTask.Result;
        var amRtCache = amRtTask.Result;
        var amGdCache = amGdTask.Result;

        if (spoDailyRun == null
            && string.IsNullOrWhiteSpace(knownSpotifyTrackId)
            && !string.IsNullOrWhiteSpace(spotify?.TrackId))
        {
            spoDailyRun = await FetchSpotifyDailyRunSafeAsync(spotify.TrackId, ct);
        }

        HddWeeklyMetrics? hddW = hdd != null ? FindHddWeekly(hdd.Weekly, globalArtist, album, wikiTitle) : null;
        HddYtdMetrics? hddY = hdd != null ? FindHddYtd(hdd.Ytd, globalArtist, album, wikiTitle) : null;

        MelonLiveRankMetrics? melonRealtime = null;
        if (melonRtCache != null)
        {
            melonRealtime = MatchMelonChartRow(melonRtCache.Top100, artist, track, knownMelonSongId, "TOP100", melonRtCache.Top100Date, melonRtCache.Top100Time)
                ?? MatchMelonChartRow(melonRtCache.Hot100, artist, track, knownMelonSongId, "HOT100", melonRtCache.Hot100Date, melonRtCache.Hot100Time);
        }
        MelonLiveRankMetrics? melonDaily = null;
        if (melonDayCache != null)
        {
            melonDaily = MatchMelonChartRow(melonDayCache.Daily, artist, track, knownMelonSongId, "DAILY", melonDayCache.ChartDate, null);
        }

        AppleMusicRealtimeRankMetrics? amUsSongRt = null;
        AppleMusicRealtimeRankMetrics? amUsAlbumRt = null;
        if (amRtCache != null)
        {
            if (!string.IsNullOrWhiteSpace(track))
                amUsSongRt = MatchAppleMusicUsRealtime(amRtCache.Songs, artist, track, isAlbum: false, amRtCache.SongsUpdated);
            if (!string.IsNullOrWhiteSpace(album))
                amUsAlbumRt = MatchAppleMusicUsRealtime(amRtCache.Albums, artist, album, isAlbum: true, amRtCache.AlbumsUpdated, wikiTitle);
        }

        AppleMusicGlobalDailyMetrics? amGlobalSongDay = null;
        AppleMusicGlobalDailyMetrics? amGlobalAlbumDay = null;
        if (amGdCache != null)
        {
            if (!string.IsNullOrWhiteSpace(track))
                amGlobalSongDay = MatchAppleMusicGlobalDaily(amGdCache.Songs, artist, track, isAlbum: false, amGdCache.SongsDate);
            if (!string.IsNullOrWhiteSpace(album))
                amGlobalAlbumDay = MatchAppleMusicGlobalDaily(amGdCache.Albums, artist, album, isAlbum: true, amGdCache.AlbumsDate, wikiTitle);
        }

        if (spotify == null && hddW == null && hddY == null && ukRun == null && spoDailyRun == null
            && melonRealtime == null && melonDaily == null
            && amUsSongRt == null && amGlobalSongDay == null && amUsAlbumRt == null && amGlobalAlbumDay == null)
            return null;

        return new LiveCommercialMetrics
        {
            AlbumKey = MetadataCleaner.BuildAlbumKey(artist, album),
            TrackKey = MetadataCleaner.BuildTrackKey(artist, track),
            Spotify = spotify,
            HddWeekly = hddW,
            HddYtd = hddY,
            UkSinglesRun = ukRun,
            SpotifyDailyRun = spoDailyRun,
            MelonRealtime = melonRealtime,
            MelonDaily = melonDaily,
            AppleMusicUsSongRealtime = amUsSongRt,
            AppleMusicGlobalSongDaily = amGlobalSongDay,
            AppleMusicUsAlbumRealtime = amUsAlbumRt,
            AppleMusicGlobalAlbumDaily = amGlobalAlbumDay
        };
    }

    public async Task<(int WeeklyCount, int YtdCount, string? WeeklyDate, string? YtdDate)> GetHddStatusAsync(CancellationToken ct = default)
    {
        var hc = await EnsureHddChartsSafeAsync(ct);
        if (hc == null) return (0, 0, null, null);
        return (hc.Weekly.Count, hc.Ytd.Count, hc.WeeklyDate, hc.YtdDate);
    }

    private async Task<SpotifyStreamMetrics?> FetchSpotifySafeAsync(
        string artist,
        string album,
        string track,
        string? wikiTitle,
        CancellationToken ct)
    {
        try
        {
            var globalArtist = OfflineRankingsService.ResolvePreferredGlobalArtistName(artist);
            var artistId = FindArtistIdOffline(artist)
                ?? await ResolveSpotifyArtistIdViaWikidataAsync(globalArtist, ct)
                ?? await ResolveSpotifyArtistIdViaWikipediaAsync(globalArtist, ct)
                ?? await ResolveSpotifyArtistIdViaMusicBrainzAsync(globalArtist, ct);
            if (string.IsNullOrWhiteSpace(artistId)) return null;

            if (!_kworbCache.TryGetValue(artistId, out var cached) || DateTimeOffset.UtcNow - cached.FetchedAt >= KworbTtl)
            {
                var albUrl = $"https://kworb.net/spotify/artist/{artistId}_albums.html";
                var songUrl = $"https://kworb.net/spotify/artist/{artistId}_songs.html";

                var albTask = FetchStringOrNullAsync(albUrl, ct);
                var songTask = FetchStringOrNullAsync(songUrl, ct);
                await Task.WhenAll(albTask, songTask);

                var albEntries = !string.IsNullOrEmpty(albTask.Result) ? ParseKworbTable(albTask.Result, isSong: false) : new List<KworbEntry>();
                var songEntries = !string.IsNullOrEmpty(songTask.Result) ? ParseKworbTable(songTask.Result, isSong: true) : new List<KworbEntry>();

                if (albEntries.Count == 0 && songEntries.Count == 0)
                    return null;

                cached = new KworbArtistCache(artistId, albEntries, songEntries, DateTimeOffset.UtcNow);
                _kworbCache[artistId] = cached;
                SaveDiskCacheSafe();
            }

            return BuildSpotifyMetrics(cached, album, track, wikiTitle);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Kworb fetch failed for '{artist}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Fast Wikidata P1902 (Spotify artist ID) lookup for artists outside Kworb Top 3,000 (e.g. Fiona Apple, Portishead).
    /// </summary>
    private async Task<string?> ResolveSpotifyArtistIdViaWikidataAsync(string artist, CancellationToken ct)
    {
        var primary = MetadataCleaner.ExtractPrimaryArtist(artist);
        var norm = MetadataCleaner.NormalizeForMatch(primary);
        if (string.IsNullOrEmpty(norm)) return null;

        if (_extArtistIdCache.TryGetValue(norm, out var existing) && existing.ExpiresAt > DateTimeOffset.UtcNow)
            return existing.ArtistId;

        string? foundId = null;
        try
        {
            using var wdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wdCts.CancelAfter(8500);

            var searchUrl = $"https://www.wikidata.org/w/api.php?action=wbsearchentities&search={Uri.EscapeDataString(primary)}&language=en&limit=8&format=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, searchUrl);
            req.Headers.UserAgent.ParseAdd(AppLogger.HttpUserAgent);
            using var resp = await _http.SendAsync(req, wdCts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            using var stream = await resp.Content.ReadAsStreamAsync(wdCts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: wdCts.Token);
            if (!doc.RootElement.TryGetProperty("search", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return null;

            var candidateIds = new List<string>();
            foreach (var hit in arr.EnumerateArray())
            {
                var qid = hit.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var label = hit.TryGetProperty("label", out var lEl) ? lEl.GetString() ?? "" : "";
                var desc = hit.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(qid)) continue;

                bool labelMatch = MetadataCleaner.NormalizeForMatch(label) == norm;
                bool musicDesc = Regex.IsMatch(desc, @"\b(?:singer|musician|band|rapper|composer|songwriter|record producer|musical|music group|music project|solo project|project|duo|trio|quartet|dj|hip.?hop|rock|pop|indie|folk|electronic|metal|jazz|punk|artist|vocalist|performer|ensemble|act)\b", RegexOptions.IgnoreCase);
                if (musicDesc && labelMatch) candidateIds.Insert(0, qid);
                else if (musicDesc || labelMatch) candidateIds.Add(qid);
            }

            if (candidateIds.Count > 0)
            {
                var idsParam = string.Join('|', candidateIds.Take(6));
                var entUrl = $"https://www.wikidata.org/w/api.php?action=wbgetentities&ids={Uri.EscapeDataString(idsParam)}&props=claims&format=json";
                using var entReq = new HttpRequestMessage(HttpMethod.Get, entUrl);
                entReq.Headers.UserAgent.ParseAdd(AppLogger.HttpUserAgent);
                using var entResp = await _http.SendAsync(entReq, wdCts.Token);
                if (entResp.IsSuccessStatusCode)
                {
                    using var entStream = await entResp.Content.ReadAsStreamAsync(wdCts.Token);
                    using var entDoc = await JsonDocument.ParseAsync(entStream, cancellationToken: wdCts.Token);
                    if (entDoc.RootElement.TryGetProperty("entities", out var ents))
                    {
                        foreach (var qid in candidateIds.Take(6))
                        {
                            if (!ents.TryGetProperty(qid, out var eObj)
                                || !eObj.TryGetProperty("claims", out var claims)
                                || !claims.TryGetProperty("P1902", out var p1902)
                                || p1902.ValueKind != JsonValueKind.Array
                                || p1902.GetArrayLength() == 0)
                            {
                                continue;
                            }

                            if (p1902[0].TryGetProperty("mainsnak", out var ms)
                                && ms.TryGetProperty("datavalue", out var dv)
                                && dv.TryGetProperty("value", out var vEl))
                            {
                                var val = vEl.GetString();
                                if (!string.IsNullOrWhiteSpace(val))
                                {
                                    foundId = val.Trim();
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Wikidata Spotify ID lookup failed for '{primary}': {ex.Message}");
        }

        if (!string.IsNullOrWhiteSpace(foundId))
        {
            _extArtistIdCache[norm] = new CachedArtistId(foundId, DateTimeOffset.UtcNow.Add(ExtArtistTtl));
            SaveDiskCacheSafe();
        }
        return foundId;
    }

    /// <summary>
    /// Wikipedia English -> Wikidata QID (wikibase_item) -> P1902 fallback for indie/niche artists
    /// whose Wikidata wbsearchentities result ranks an album or unrelated entity first (e.g. Mount Eerie).
    /// </summary>
    private async Task<string?> ResolveSpotifyArtistIdViaWikipediaAsync(string artist, CancellationToken ct)
    {
        var primary = MetadataCleaner.ExtractPrimaryArtist(artist);
        var norm = MetadataCleaner.NormalizeForMatch(primary);
        if (string.IsNullOrEmpty(norm)) return null;

        if (_extArtistIdCache.TryGetValue(norm, out var existing) && existing.ExpiresAt > DateTimeOffset.UtcNow)
            return existing.ArtistId;

        string? foundId = null;
        try
        {
            using var wpCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wpCts.CancelAfter(7000);

            var titles = string.Join('|', new[] { primary, $"{primary} (band)", $"{primary} (musician)" });
            var wpUrl = $"https://en.wikipedia.org/w/api.php?action=query&titles={Uri.EscapeDataString(titles)}&redirects=1&prop=pageprops&ppprop=wikibase_item&format=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, wpUrl);
            req.Headers.UserAgent.ParseAdd(AppLogger.HttpUserAgent);
            using var resp = await _http.SendAsync(req, wpCts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            using var stream = await resp.Content.ReadAsStreamAsync(wpCts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: wpCts.Token);
            var qids = new List<string>();
            if (doc.RootElement.TryGetProperty("query", out var qObj) && qObj.TryGetProperty("pages", out var pages))
            {
                foreach (var prop in pages.EnumerateObject())
                {
                    if (prop.Value.TryGetProperty("pageprops", out var pp)
                        && pp.TryGetProperty("wikibase_item", out var qEl))
                    {
                        var qid = qEl.GetString();
                        if (!string.IsNullOrWhiteSpace(qid) && !qids.Contains(qid))
                            qids.Add(qid);
                    }
                }
            }

            if (qids.Count > 0)
            {
                var entUrl = $"https://www.wikidata.org/w/api.php?action=wbgetentities&ids={Uri.EscapeDataString(string.Join('|', qids))}&props=claims&format=json";
                using var entReq = new HttpRequestMessage(HttpMethod.Get, entUrl);
                entReq.Headers.UserAgent.ParseAdd(AppLogger.HttpUserAgent);
                using var entResp = await _http.SendAsync(entReq, wpCts.Token);
                if (entResp.IsSuccessStatusCode)
                {
                    using var entStream = await entResp.Content.ReadAsStreamAsync(wpCts.Token);
                    using var entDoc = await JsonDocument.ParseAsync(entStream, cancellationToken: wpCts.Token);
                    if (entDoc.RootElement.TryGetProperty("entities", out var ents))
                    {
                        foreach (var qid in qids)
                        {
                            if (!ents.TryGetProperty(qid, out var eObj)
                                || !eObj.TryGetProperty("claims", out var claims)
                                || !claims.TryGetProperty("P1902", out var p1902)
                                || p1902.ValueKind != JsonValueKind.Array
                                || p1902.GetArrayLength() == 0)
                                continue;

                            if (p1902[0].TryGetProperty("mainsnak", out var ms)
                                && ms.TryGetProperty("datavalue", out var dv)
                                && dv.TryGetProperty("value", out var vEl))
                            {
                                var val = vEl.GetString();
                                if (!string.IsNullOrWhiteSpace(val))
                                {
                                    foundId = val.Trim();
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Wikipedia Spotify ID lookup failed for '{primary}': {ex.Message}");
        }

        if (!string.IsNullOrWhiteSpace(foundId))
        {
            _extArtistIdCache[norm] = new CachedArtistId(foundId, DateTimeOffset.UtcNow.Add(ExtArtistTtl));
            SaveDiskCacheSafe();
        }
        return foundId;
    }

    private async Task<string?> ResolveSpotifyArtistIdViaMusicBrainzAsync(string artist, CancellationToken ct)
    {
        var primary = MetadataCleaner.ExtractPrimaryArtist(artist);
        var norm = MetadataCleaner.NormalizeForMatch(primary);
        if (string.IsNullOrEmpty(norm)) return null;

        if (_extArtistIdCache.TryGetValue(norm, out var existing) && existing.ExpiresAt > DateTimeOffset.UtcNow)
            return existing.ArtistId;

        string? foundId = null;
        bool authoritativeMiss = false;
        try
        {
            using var mbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            mbCts.CancelAfter(9000);
            var url = $"https://musicbrainz.org/ws/2/artist?query={Uri.EscapeDataString($"artist:\"{primary.Replace("\"", "")}\"")}&limit=3&fmt=json";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(AppLogger.HttpUserAgent);
            using var resp = await _http.SendAsync(req, mbCts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            using var stream = await resp.Content.ReadAsStreamAsync(mbCts.Token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: mbCts.Token);
            if (doc.RootElement.TryGetProperty("artists", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                string? mbid = null;
                foreach (var a in arr.EnumerateArray())
                {
                    var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    if (MetadataCleaner.NormalizeForMatch(name) == norm)
                    {
                        mbid = a.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                        break;
                    }
                }
                if (!string.IsNullOrWhiteSpace(mbid))
                {
                    await Task.Delay(1050, mbCts.Token);
                    var relUrl = $"https://musicbrainz.org/ws/2/artist/{mbid}?inc=url-rels&fmt=json";
                    using var relReq = new HttpRequestMessage(HttpMethod.Get, relUrl);
                    relReq.Headers.UserAgent.ParseAdd(AppLogger.HttpUserAgent);
                    using var relResp = await _http.SendAsync(relReq, mbCts.Token);
                    if (relResp.IsSuccessStatusCode)
                    {
                        authoritativeMiss = true;
                        using var relStream = await relResp.Content.ReadAsStreamAsync(mbCts.Token);
                        using var relDoc = await JsonDocument.ParseAsync(relStream, cancellationToken: mbCts.Token);
                        if (relDoc.RootElement.TryGetProperty("relations", out var rels) && rels.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var rel in rels.EnumerateArray())
                            {
                                if (rel.TryGetProperty("url", out var uObj) && uObj.TryGetProperty("resource", out var resEl))
                                {
                                    var res = resEl.GetString() ?? "";
                                    var sm = Regex.Match(res, @"open\.spotify\.com/artist/([A-Za-z0-9]{15,30})", RegexOptions.IgnoreCase);
                                    if (sm.Success)
                                    {
                                        foundId = sm.Groups[1].Value;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                else
                {
                    authoritativeMiss = true;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"MusicBrainz Spotify ID lookup failed for '{primary}': {ex.Message}");
        }

        if (!string.IsNullOrWhiteSpace(foundId))
        {
            _extArtistIdCache[norm] = new CachedArtistId(foundId, DateTimeOffset.UtcNow.Add(ExtArtistTtl));
            SaveDiskCacheSafe();
        }
        else if (authoritativeMiss)
        {
            // Short in-memory-only miss cache; never poison disk cache on transient failure or cancellation
            _extArtistIdCache[norm] = new CachedArtistId(null, DateTimeOffset.UtcNow.Add(ExtArtistMissTtl));
        }
        return foundId;
    }

    private static List<KworbEntry> ParseKworbTable(string html, bool isSong)
    {
        var list = new List<KworbEntry>();
        var tables = Regex.Matches(html, @"<table\b[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase);
        if (tables.Count == 0) return list;

        string? targetTable = null;
        int maxRows = -1;
        foreach (Match tm in tables)
        {
            var body = tm.Groups[1].Value;
            if (body.Contains("Daily", StringComparison.OrdinalIgnoreCase)
                && body.Contains("Streams", StringComparison.OrdinalIgnoreCase))
            {
                int rowCount = Regex.Matches(body, @"<tr\b", RegexOptions.IgnoreCase).Count;
                if (rowCount > maxRows)
                {
                    maxRows = rowCount;
                    targetTable = body;
                }
            }
        }
        if (targetTable == null) return list;

        foreach (Match rm in Regex.Matches(targetTable, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase))
        {
            var cells = Regex.Matches(rm.Groups[1].Value, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
            if (cells.Count < 3) continue;

            var titleRaw = WebUtility.HtmlDecode(Regex.Replace(cells[0].Groups[1].Value, @"<[^>]+>", "")).Trim();
            if (titleRaw.StartsWith("*", StringComparison.Ordinal) || titleRaw.StartsWith("^", StringComparison.Ordinal))
                titleRaw = titleRaw[1..].Trim();
            if (string.IsNullOrWhiteSpace(titleRaw)) continue;

            var streams = ParseLong(cells[1].Groups[1].Value);
            var daily = ParseLong(cells[2].Groups[1].Value);
            if (streams <= 0) continue;

            var normRaw = MetadataCleaner.NormalizeForMatch(titleRaw);
            var cleaned = isSong
                ? MetadataCleaner.CleanTrackTitle(titleRaw)
                : MetadataCleaner.CleanAlbumTitle(titleRaw);
            var normClean = MetadataCleaner.NormalizeForMatch(cleaned);
            if (string.IsNullOrEmpty(normClean)) continue;

            var tokens = normClean.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length >= 2)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            string? trackId = null;
            if (isSong)
            {
                var tidMatch = Regex.Match(cells[0].Groups[1].Value, @"open\.spotify\.com/track/([A-Za-z0-9]{15,30})", RegexOptions.IgnoreCase);
                if (tidMatch.Success) trackId = tidMatch.Groups[1].Value;
            }

            list.Add(new KworbEntry(titleRaw, normRaw, normClean, normClean.Replace(" ", ""), tokens, streams, daily, trackId));
        }

        return list;
    }

    private static SpotifyStreamMetrics? BuildSpotifyMetrics(KworbArtistCache cache, string album, string track, string? wikiTitle)
    {
        KworbEntry? albMatch = null;
        var albCandidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(album)) albCandidates.Add(album);
        var wikiClean = MetadataCleaner.StripWikipediaDisambiguation(wikiTitle);
        if (!string.IsNullOrWhiteSpace(wikiClean) && !albCandidates.Contains(wikiClean, StringComparer.OrdinalIgnoreCase))
            albCandidates.Add(wikiClean);

        foreach (var cand in albCandidates)
        {
            albMatch = MatchKworbEntry(cache.Albums, cand, isSong: false);
            if (albMatch != null) break;
        }

        KworbEntry? songMatch = !string.IsNullOrWhiteSpace(track)
            ? MatchKworbEntry(cache.Songs, track, isSong: true)
            : null;

        if (albMatch == null && songMatch == null) return null;

        return new SpotifyStreamMetrics
        {
            ArtistId = cache.ArtistId,
            TrackId = songMatch?.TrackId,
            AlbumStreams = albMatch?.Streams,
            AlbumDaily = albMatch?.Daily,
            MatchedAlbumName = albMatch?.Title,
            TrackStreams = songMatch?.Streams,
            TrackDaily = songMatch?.Daily,
            MatchedTrackName = songMatch?.Title,
            KworbAlbumsUrl = $"https://kworb.net/spotify/artist/{cache.ArtistId}_albums.html",
            KworbSongsUrl = $"https://kworb.net/spotify/artist/{cache.ArtistId}_songs.html"
        };
    }

    private static KworbEntry? MatchKworbEntry(List<KworbEntry> entries, string rawTarget, bool isSong)
    {
        if (entries.Count == 0 || string.IsNullOrWhiteSpace(rawTarget)) return null;

        var normRaw = MetadataCleaner.NormalizeForMatch(rawTarget);
        var targetClean = isSong ? MetadataCleaner.CleanTrackTitle(rawTarget) : MetadataCleaner.CleanAlbumTitle(rawTarget);
        var normClean = MetadataCleaner.NormalizeForMatch(targetClean);
        if (string.IsNullOrEmpty(normClean)) return null;
        var compactClean = normClean.Replace(" ", "");

        // 1. Exact raw match (distinguishes "Speak Now (Taylor's Version)" from "Speak Now")
        var exactRaw = entries
            .Where(e => e.NormRaw == normRaw)
            .OrderByDescending(e => e.Streams)
            .FirstOrDefault();
        if (exactRaw != null) return exactRaw;

        // 2. Exact cleaned match (e.g. "folklore" -> "folklore (deluxe version)", "ANTI" -> "ANTI (Deluxe)")
        var exactClean = entries
            .Where(e => e.NormClean == normClean || e.CompactClean == compactClean)
            .OrderByDescending(e => e.Streams)
            .FirstOrDefault();
        if (exactClean != null) return exactClean;

        // 3. Prefix/contains match
        if (compactClean.Length >= 4)
        {
            var prefix = entries
                .Where(e => e.CompactClean.StartsWith(compactClean, StringComparison.Ordinal)
                    || (compactClean.StartsWith(e.CompactClean, StringComparison.Ordinal) && e.CompactClean.Length >= 4))
                .OrderByDescending(e => e.Streams)
                .FirstOrDefault();
            if (prefix != null) return prefix;

            // 4. Token-subset fallback (e.g. extra subtitles like "(from the Disney+ special)" or "Vol. 1")
            var targetTokens = normClean.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length >= 2)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (targetTokens.Length >= 2)
            {
                var tokenHit = entries
                    .Where(e => targetTokens.All(tok => e.Tokens.Contains(tok, StringComparer.Ordinal)))
                    .OrderBy(e => Math.Abs(e.Tokens.Length - targetTokens.Length))
                    .ThenByDescending(e => e.Streams)
                    .FirstOrDefault();
                if (tokenHit != null) return tokenHit;
            }

            // 5. Wildcard match for asterisk-censored titles
            if (rawTarget.Contains('*'))
            {
                var pattern = "^" + Regex.Escape(normClean.Replace("*", "___WC___")).Replace("___WC___", ".*") + "$";
                var wild = entries
                    .Where(e => Regex.IsMatch(e.NormClean, pattern))
                    .OrderByDescending(e => e.Streams)
                    .FirstOrDefault();
                if (wild != null) return wild;
            }
        }

        return null;
    }

    private async Task<HddChartsCache?> EnsureHddChartsSafeAsync(CancellationToken ct)
    {
        var cur = _hddCache;
        if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < HddTtl)
            return cur;

        await _hddLock.WaitAsync(ct);
        try
        {
            cur = _hddCache;
            if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < HddTtl)
                return cur;

            var weeklyTask = FetchStringOrNullAsync("https://www.hitsdailydouble.com/charts/hits-top-50", ct);
            var ytdTask = FetchStringOrNullAsync("https://www.hitsdailydouble.com/charts/ytd-albums", ct);
            await Task.WhenAll(weeklyTask, ytdTask);

            var (weeklyRows, weeklyDate) = !string.IsNullOrEmpty(weeklyTask.Result)
                ? ParseHddWeekly(weeklyTask.Result)
                : (new List<HddWeeklyRow>(), null);
            var (ytdRows, ytdDate) = !string.IsNullOrEmpty(ytdTask.Result)
                ? ParseHddYtd(ytdTask.Result)
                : (new List<HddYtdRow>(), null);

            if (weeklyRows.Count == 0 && ytdRows.Count == 0)
                return cur;

            var refreshed = new HddChartsCache(weeklyRows, ytdRows, weeklyDate, ytdDate, DateTimeOffset.UtcNow);
            _hddCache = refreshed;
            SaveDiskCacheSafe();
            return refreshed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"HDD fetch failed: {ex.Message}");
            return cur;
        }
        finally
        {
            _hddLock.Release();
        }
    }

    private static string? ExtractHddChartDate(string html)
    {
        var m = Regex.Match(html, @"<title[^>]*>[^<]*\((\d{4}-\d{2}-\d{2})\)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static (string Artist, string Album) ExtractHddArtistAlbum(string cellHtml)
    {
        var h5 = Regex.Match(cellHtml, @"<h5\b[^>]*>([\s\S]*?)</h5>", RegexOptions.IgnoreCase);
        if (!h5.Success) return (string.Empty, string.Empty);
        var clean = WebUtility.HtmlDecode(Regex.Replace(h5.Groups[1].Value, @"<!--[\s\S]*?-->|<[^>]+>", "")).Trim();
        var sep = clean.IndexOf('|');
        if (sep < 0) return (string.Empty, clean);
        return (clean[..sep].Trim(), clean[(sep + 1)..].Trim());
    }

    private static (List<HddWeeklyRow> Rows, string? ChartDate) ParseHddWeekly(string html)
    {
        var rows = new List<HddWeeklyRow>();
        var chartDate = ExtractHddChartDate(html);
        var tbl = Regex.Match(html, @"<table\b[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase);
        if (!tbl.Success) return (rows, chartDate);

        foreach (Match rm in Regex.Matches(tbl.Groups[1].Value, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase))
        {
            var cells = Regex.Matches(rm.Groups[1].Value, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
            if (cells.Count < 8) continue;

            var lw = ParseNullableInt(cells[0].Groups[1].Value);
            var tw = ParseNullableInt(cells[1].Groups[1].Value);
            if (!tw.HasValue || tw.Value < 1 || tw.Value > 100) continue;

            var (artist, album) = ExtractHddArtistAlbum(cells[2].Groups[1].Value);
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album)) continue;

            var activity = ParseLong(cells[3].Groups[1].Value);
            if (activity <= 0) continue;

            var chg = StripTags(cells[4].Groups[1].Value);
            var pure = ParseNullableLong(cells[5].Groups[1].Value);
            var tea = ParseNullableLong(cells[6].Groups[1].Value);
            var sea = ParseNullableLong(cells[7].Groups[1].Value);

            var normA = MetadataCleaner.NormalizeForMatch(MetadataCleaner.ExtractPrimaryArtist(artist));
            var normB = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(album));
            rows.Add(new HddWeeklyRow(
                normA,
                normB,
                normA.Replace(" ", ""),
                normB.Replace(" ", ""),
                new HddWeeklyMetrics
                {
                    Rank = tw.Value,
                    LastWeek = lw,
                    Activity = activity,
                    PureAlbums = pure,
                    Tea = tea,
                    Sea = sea,
                    ChangePct = string.IsNullOrWhiteSpace(chg) || chg == "--" ? null : chg,
                    ChartDate = chartDate
                }));
        }

        return (rows, chartDate);
    }

    private static (List<HddYtdRow> Rows, string? ChartDate) ParseHddYtd(string html)
    {
        var rows = new List<HddYtdRow>();
        var chartDate = ExtractHddChartDate(html);
        var tbl = Regex.Match(html, @"<table\b[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase);
        if (!tbl.Success) return (rows, chartDate);

        foreach (Match rm in Regex.Matches(tbl.Groups[1].Value, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase))
        {
            var cells = Regex.Matches(rm.Groups[1].Value, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
            if (cells.Count < 6) continue;

            var rank = ParseNullableInt(cells[0].Groups[1].Value);
            if (!rank.HasValue || rank.Value < 1 || rank.Value > 100) continue;

            var (artist, album) = ExtractHddArtistAlbum(cells[1].Groups[1].Value);
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album)) continue;

            var activity = ParseLong(cells[2].Groups[1].Value);
            if (activity <= 0) continue;

            var pure = ParseNullableLong(cells[3].Groups[1].Value);
            var audio = ParseNullableLong(cells[5].Groups[1].Value);

            var normA = MetadataCleaner.NormalizeForMatch(MetadataCleaner.ExtractPrimaryArtist(artist));
            var normB = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(album));
            rows.Add(new HddYtdRow(
                normA,
                normB,
                normA.Replace(" ", ""),
                normB.Replace(" ", ""),
                new HddYtdMetrics
                {
                    Rank = rank.Value,
                    Activity = activity,
                    PureAlbums = pure,
                    AudioStreams = audio,
                    ChartDate = chartDate
                }));
        }

        return (rows, chartDate);
    }

    private static HddWeeklyMetrics? FindHddWeekly(List<HddWeeklyRow> rows, string artist, string album, string? wikiTitle)
    {
        foreach (var cand in BuildAlbumCandidates(album, wikiTitle))
        {
            var normA = MetadataCleaner.NormalizeForMatch(MetadataCleaner.ExtractPrimaryArtist(artist)).Replace(" ", "");
            var normB = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(cand)).Replace(" ", "");
            if (string.IsNullOrEmpty(normA) || string.IsNullOrEmpty(normB)) continue;
            var hit = rows.FirstOrDefault(r =>
                (r.CompactArtist == normA || (normA.Length >= 4 && r.CompactArtist.Contains(normA)) || (r.CompactArtist.Length >= 4 && normA.Contains(r.CompactArtist)))
                && (r.CompactAlbum == normB || (normB.Length >= 4 && r.CompactAlbum.StartsWith(normB)) || (r.CompactAlbum.Length >= 4 && normB.StartsWith(r.CompactAlbum))));
            if (hit != null) return hit.Metrics;
        }
        return null;
    }

    private static HddYtdMetrics? FindHddYtd(List<HddYtdRow> rows, string artist, string album, string? wikiTitle)
    {
        foreach (var cand in BuildAlbumCandidates(album, wikiTitle))
        {
            var normA = MetadataCleaner.NormalizeForMatch(MetadataCleaner.ExtractPrimaryArtist(artist)).Replace(" ", "");
            var normB = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(cand)).Replace(" ", "");
            if (string.IsNullOrEmpty(normA) || string.IsNullOrEmpty(normB)) continue;
            var hit = rows.FirstOrDefault(r =>
                (r.CompactArtist == normA || (normA.Length >= 4 && r.CompactArtist.Contains(normA)) || (r.CompactArtist.Length >= 4 && normA.Contains(r.CompactArtist)))
                && (r.CompactAlbum == normB || (normB.Length >= 4 && r.CompactAlbum.StartsWith(normB)) || (r.CompactAlbum.Length >= 4 && normB.StartsWith(r.CompactAlbum))));
            if (hit != null) return hit.Metrics;
        }
        return null;
    }

    private static List<string> BuildAlbumCandidates(string album, string? wikiTitle)
    {
        var list = new List<string>();
        if (!string.IsNullOrWhiteSpace(album)) list.Add(album);
        var cleanWiki = MetadataCleaner.StripWikipediaDisambiguation(wikiTitle);
        if (!string.IsNullOrWhiteSpace(cleanWiki) && !list.Contains(cleanWiki, StringComparer.OrdinalIgnoreCase))
            list.Add(cleanWiki);
        return list;
    }

    private async Task<string?> FetchStringOrNullAsync(string url, CancellationToken ct, int timeoutSeconds = 12)
    {
        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        localCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            using var resp = await _http.GetAsync(url, localCts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                if ((int)resp.StatusCode >= 500 || (int)resp.StatusCode == 429)
                    AppLogger.Warn("StreamingHdd", $"HTTP {(int)resp.StatusCode} fetching {url}");
                return null;
            }
            return await resp.Content.ReadAsStringAsync(localCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AppLogger.Warn("StreamingHdd", $"Timeout ({timeoutSeconds}s) fetching {url}");
            return null;
        }
        catch (HttpRequestException ex)
        {
            AppLogger.Warn("StreamingHdd", $"Network error fetching {url}: {ex.Message}");
            return null;
        }
    }

    private async Task<UkSinglesChartRun?> FetchUkSinglesSafeAsync(string artist, string track, CancellationToken ct)
    {
        var trackKey = MetadataCleaner.BuildTrackKey(artist, track);
        if (string.IsNullOrWhiteSpace(trackKey)) return null;

        if (_ukSinglesCache.TryGetValue(trackKey, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Run;

        UkSinglesChartRun? run = null;
        try
        {
            var primaryArtist = MetadataCleaner.ExtractPrimaryArtist(artist);
            var cleanTrack = MetadataCleaner.CleanTrackTitle(track);
            var normArtist = MetadataCleaner.NormalizeForMatch(primaryArtist);
            var normTrack = MetadataCleaner.NormalizeForMatch(cleanTrack);
            if (string.IsNullOrEmpty(normArtist) || string.IsNullOrEmpty(normTrack)) return null;

            var candidatePaths = new List<string>();
            var directSlug = SlugifyOcc($"{primaryArtist} {cleanTrack}");
            if (!string.IsNullOrEmpty(directSlug))
                candidatePaths.Add($"/songs/{directSlug}/");

            var searchQuery = Uri.EscapeDataString(cleanTrack.Replace("/", " ").Trim());
            var searchHtml = await FetchStringOrNullAsync($"https://www.officialcharts.com/search/singles/{searchQuery}/", ct);
            if (!string.IsNullOrEmpty(searchHtml))
            {
                var artistTokens = normArtist.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).ToArray();
                var trackTokens = normTrack.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).ToArray();
                bool wantReRecording = MetadataCleaner.IsReRecording(track);
                var scored = new List<(string Path, int Score)>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (Match m in Regex.Matches(searchHtml, @"href=""(/songs/[a-z0-9\-]+/)""", RegexOptions.IgnoreCase))
                {
                    var path = m.Groups[1].Value;
                    if (!seen.Add(path)) continue;
                    var slugNorm = path.Replace("/songs/", "").Trim('/').Replace('-', ' ');
                    int artHits = artistTokens.Count(t => slugNorm.Contains(t, StringComparison.Ordinal));
                    int trkHits = trackTokens.Count(t => slugNorm.Contains(t, StringComparison.Ordinal));
                    if (artHits == 0 || trkHits == 0) continue;
                    // Never let an original recording pick up a re-recording's chart page
                    bool slugIsReRecording = slugNorm.Contains("taylors version", StringComparison.Ordinal)
                        || slugNorm.Contains("taylor s version", StringComparison.Ordinal)
                        || Regex.IsMatch(slugNorm, @"\bre ?record(?:ed|ing)?\b");
                    if (!wantReRecording && slugIsReRecording) continue;

                    int score = artHits * 4 + trkHits * 5;
                    if (slugNorm.StartsWith(normArtist.Replace(" ", " "), StringComparison.Ordinal)) score += 6;
                    if (slugNorm == $"{normArtist} {normTrack}") score += 20;
                    if (wantReRecording && slugIsReRecording) score += 15;
                    scored.Add((path, score));
                }

                foreach (var best in scored.OrderByDescending(x => x.Score).Take(2))
                {
                    if (!candidatePaths.Contains(best.Path, StringComparer.OrdinalIgnoreCase))
                        candidatePaths.Insert(0, best.Path);
                }
            }

            foreach (var path in candidatePaths.Take(2))
            {
                var url = $"https://www.officialcharts.com{path}";
                var html = await FetchStringOrNullAsync(url, ct);
                if (string.IsNullOrEmpty(html)) continue;
                var parsed = ParseOfficialChartsUkSingles(html, url, normArtist, normTrack);
                if (parsed != null)
                {
                    run = parsed;
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"UK Singles fetch failed for '{artist} - {track}': {ex.Message}");
        }

        _ukSinglesCache[trackKey] = new CachedUkSingles(
            run,
            DateTimeOffset.UtcNow.Add(run != null ? TrackChartHitTtl : TrackChartMissTtl));
        SaveDiskCacheSafe();
        return run;
    }

    private static string SlugifyOcc(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var norm = MetadataCleaner.NormalizeForMatch(raw);
        return Regex.Replace(norm, @"\s+", "-").Trim('-');
    }

    private static UkSinglesChartRun? ParseOfficialChartsUkSingles(string html, string url, string expectedNormArtist, string expectedNormTrack)
    {
        var titleMatch = Regex.Match(html, @"<title>([\s\S]*?)</title>", RegexOptions.IgnoreCase);
        if (titleMatch.Success)
        {
            var pageTitleNorm = MetadataCleaner.NormalizeForMatch(StripTags(titleMatch.Groups[1].Value));
            var artTokens = expectedNormArtist.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).ToArray();
            var trkTokens = expectedNormTrack.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).ToArray();
            bool artOk = artTokens.Length == 0 || artTokens.Any(t => pageTitleNorm.Contains(t, StringComparison.Ordinal));
            bool trkOk = trkTokens.Length == 0 || trkTokens.Any(t => pageTitleNorm.Contains(t, StringComparison.Ordinal));
            if (!artOk || !trkOk) return null;
        }

        var byDate = new Dictionary<DateTime, int>();
        var matches = Regex.Matches(
            html,
            @"/charts/singles-chart/(\d{8})/7501/""[^>]*title=""View\s+(\d{2}/\d{2}/\d{4})\s+chart""[^>]*><span[^>]*>(\d{1,3})</span>",
            RegexOptions.IgnoreCase);

        foreach (Match m in matches)
        {
            if (!DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                continue;
            if (!int.TryParse(m.Groups[3].Value, out var rank) || rank < 1 || rank > 100)
                continue;
            if (!byDate.TryGetValue(dt, out var prev) || rank < prev)
                byDate[dt] = rank;
        }

        if (byDate.Count == 0) return null;

        var rows = byDate.OrderBy(kv => kv.Key).Select(kv => (Date: kv.Key, Rank: kv.Value)).ToList();
        int peak = rows.Min(x => x.Rank);
        int weeksAtNo1 = rows.Count(x => x.Rank == 1);
        int weeksInTop10 = rows.Count(x => x.Rank <= 10);
        var sampledIdx = DownsampleChartIndices(rows.Select(r => (r.Date, r.Rank)).ToList(), maxPoints: 96, gapDays: 16);

        var pts = sampledIdx.Select(i => new Bb200Point
        {
            Date = rows[i].Date.ToString("yyyy-MM-dd"),
            Rank = rows[i].Rank
        }).ToList();

        return new UkSinglesChartRun
        {
            Peak = peak,
            DebutRank = rows[0].Rank,
            DebutDate = rows[0].Date.ToString("yyyy-MM-dd"),
            LastDate = rows[^1].Date.ToString("yyyy-MM-dd"),
            TotalWeeks = rows.Count,
            WeeksAtNo1 = weeksAtNo1,
            WeeksInTop10 = weeksInTop10,
            SourceUrl = url,
            Points = pts
        };
    }

    private async Task<SpotifyDailyChartRun?> FetchSpotifyDailyRunSafeAsync(string trackId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return null;

        if (_spotifyDailyCache.TryGetValue(trackId, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
            return cached.Run;

        SpotifyDailyChartRun? run = null;
        try
        {
            var url = $"https://kworb.net/spotify/track/{trackId}.html";
            var html = await FetchStringOrNullAsync(url, ct, timeoutSeconds: 16);
            if (!string.IsNullOrEmpty(html))
            {
                run = ParseKworbSpotifyDailyTrack(html, trackId, url);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Spotify daily track fetch failed for '{trackId}': {ex.Message}");
        }

        _spotifyDailyCache[trackId] = new CachedSpotifyDaily(
            run,
            DateTimeOffset.UtcNow.Add(run != null ? TrackChartHitTtl : TrackChartMissTtl));
        if (run != null) SaveDiskCacheSafe();
        return run;
    }

    private sealed record KworbParsedChartTable(
        List<(DateTime Date, int Rank, long Streams)> Rows,
        int? SummaryPeak,
        long? SummaryPeakStreams);

    private static KworbParsedChartTable? ParseKworbGlobalChartTable(string? tableHtml)
    {
        if (string.IsNullOrWhiteSpace(tableHtml)) return null;

        var headerMatch = Regex.Match(tableHtml, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        if (!headerMatch.Success) return null;
        var headers = Regex.Matches(headerMatch.Groups[1].Value, @"<th\b[^>]*>([\s\S]*?)</th>", RegexOptions.IgnoreCase)
            .Select(m => StripTags(m.Groups[1].Value))
            .ToList();
        int globalIdx = headers.FindIndex(h => h.Equals("Global", StringComparison.OrdinalIgnoreCase));
        if (globalIdx < 1) return null;

        int? summaryPeak = null;
        long? summaryPeakStreams = null;
        var byDate = new Dictionary<DateTime, (int Rank, long Streams)>();

        foreach (Match rm in Regex.Matches(tableHtml, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase))
        {
            var cells = Regex.Matches(rm.Groups[1].Value, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
            if (cells.Count <= globalIdx) continue;

            var label = StripTags(cells[0].Groups[1].Value);
            var gCell = cells[globalIdx].Groups[1].Value;
            if (gCell.Trim() == "--") continue;

            var pMatch = Regex.Match(gCell, @"<span\s+class=""p""[^>]*>(\d{1,3})</span>", RegexOptions.IgnoreCase);
            if (!pMatch.Success || !int.TryParse(pMatch.Groups[1].Value, out var rank) || rank < 1 || rank > 200)
                continue;

            long streams = 0;
            var sMatch = Regex.Match(gCell, @"<span\s+class=""s""[^>]*>([\d,]+)</span>", RegexOptions.IgnoreCase);
            if (sMatch.Success)
            {
                long.TryParse(sMatch.Groups[1].Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out streams);
            }

            if (label.Equals("Peak", StringComparison.OrdinalIgnoreCase))
            {
                summaryPeak = rank;
                if (streams > 0) summaryPeakStreams = streams;
                continue;
            }

            if (!DateTime.TryParseExact(label, "yyyy/MM/dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                continue;

            if (!byDate.TryGetValue(dt, out var prev) || rank < prev.Rank)
                byDate[dt] = (rank, streams);
        }

        var rows = byDate.OrderBy(kv => kv.Key)
            .Select(kv => (Date: kv.Key, Rank: kv.Value.Rank, Streams: kv.Value.Streams))
            .ToList();

        return new KworbParsedChartTable(rows, summaryPeak, summaryPeakStreams);
    }

    private static SpotifyDailyChartRun? ParseKworbSpotifyDailyTrack(string html, string trackId, string url)
    {
        // Kworb embeds <div class="weekly"><table>...</table></div> (full historical weekly archive)
        // and <div class="daily"><table>...</table></div> (for long-running hits, Kworb rolls off older daily rows and keeps only ~30 recent days!).
        string? weeklyTableHtml = null;
        string? dailyTableHtml = null;

        var weeklyDiv = Regex.Match(html, @"<div\s+class=""weekly""[^>]*>[\s\S]*?<table\b[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase);
        if (weeklyDiv.Success) weeklyTableHtml = weeklyDiv.Groups[1].Value;

        var dailyDiv = Regex.Match(html, @"<div\s+class=""daily""[^>]*>[\s\S]*?<table\b[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase);
        if (dailyDiv.Success) dailyTableHtml = dailyDiv.Groups[1].Value;

        if (weeklyTableHtml == null && dailyTableHtml == null)
        {
            var tables = Regex.Matches(html, @"<table\b[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase);
            if (tables.Count == 0) return null;
            if (tables.Count >= 2)
            {
                weeklyTableHtml = tables[0].Groups[1].Value;
                dailyTableHtml = tables[1].Groups[1].Value;
            }
            else
            {
                dailyTableHtml = tables[0].Groups[1].Value;
            }
        }

        var weeklyParsed = ParseKworbGlobalChartTable(weeklyTableHtml);
        var dailyParsed = ParseKworbGlobalChartTable(dailyTableHtml);

        var dailyRows = dailyParsed?.Rows ?? new List<(DateTime Date, int Rank, long Streams)>();
        var weeklyRows = weeklyParsed?.Rows ?? new List<(DateTime Date, int Rank, long Streams)>();

        // Decide whether the daily table has the full chart run, or whether Kworb rolled off old daily rows
        // (e.g. Dua Lipa - Levitating has 0 Global daily rows vs 116 weekly rows; Blinding Lights has only last 27 daily rows vs 2019-2026 weekly).
        bool dailyCoversFullRun = dailyRows.Count >= 2
            && (weeklyRows.Count < 2 || (dailyRows[0].Date - weeklyRows[0].Date).TotalDays <= 14);

        bool useWeekly;
        List<(DateTime Date, int Rank, long Streams)> activeRows;
        if (dailyCoversFullRun)
        {
            useWeekly = false;
            activeRows = dailyRows;
        }
        else if (weeklyRows.Count >= 2)
        {
            useWeekly = true;
            activeRows = weeklyRows;
        }
        else if (dailyRows.Count > 0)
        {
            useWeekly = false;
            activeRows = dailyRows;
        }
        else if (weeklyRows.Count > 0)
        {
            useWeekly = true;
            activeRows = weeklyRows;
        }
        else
        {
            return null;
        }

        int curvePeak = activeRows.Min(x => x.Rank);
        int effectivePeak = dailyParsed?.SummaryPeak is > 0
            ? Math.Min(dailyParsed.SummaryPeak.Value, curvePeak)
            : (weeklyParsed?.SummaryPeak is > 0 ? Math.Min(weeklyParsed.SummaryPeak.Value, curvePeak) : curvePeak);

        long effectivePeakStreams = dailyParsed?.SummaryPeakStreams is > 0
            ? dailyParsed.SummaryPeakStreams.Value
            : (useWeekly ? 0 : activeRows.Max(x => x.Streams));

        int daysAtPeak = useWeekly ? 0 : activeRows.Count(x => x.Rank == effectivePeak);
        int top10Days = useWeekly ? activeRows.Count(x => x.Rank <= 10) * 7 : activeRows.Count(x => x.Rank <= 10);
        int totalDays = useWeekly ? activeRows.Count * 7 : activeRows.Count;
        int totalWeeks = useWeekly ? activeRows.Count : (weeklyRows.Count > 0 ? weeklyRows.Count : Math.Max(1, (int)Math.Ceiling(activeRows.Count / 7.0)));

        var sampledIdx = DownsampleChartIndices(
            activeRows.Select(r => (r.Date, r.Rank)).ToList(),
            maxPoints: 96,
            gapDays: useWeekly ? 16 : 5);

        var pts = sampledIdx.Select(i => new SpotifyDailyPoint
        {
            Date = activeRows[i].Date.ToString("yyyy-MM-dd"),
            Rank = activeRows[i].Rank,
            Streams = activeRows[i].Streams
        }).ToList();

        return new SpotifyDailyChartRun
        {
            TrackId = trackId,
            Peak = effectivePeak,
            DaysAtPeak = daysAtPeak,
            TotalDays = totalDays,
            TotalWeeks = totalWeeks,
            Top10Days = top10Days,
            PeakStreams = effectivePeakStreams,
            DebutRank = activeRows[0].Rank,
            DebutDate = activeRows[0].Date.ToString("yyyy-MM-dd"),
            LastDate = activeRows[^1].Date.ToString("yyyy-MM-dd"),
            Granularity = useWeekly ? "weekly" : "daily",
            KworbTrackUrl = url,
            Points = pts
        };
    }

    private static List<int> DownsampleChartIndices(List<(DateTime Date, int Rank)> rows, int maxPoints, int gapDays)
    {
        if (rows.Count <= maxPoints)
            return Enumerable.Range(0, rows.Count).ToList();

        var selected = new SortedSet<int>();
        for (int i = 0; i < Math.Min(20, rows.Count); i++) selected.Add(i);
        for (int i = Math.Max(0, rows.Count - 14); i < rows.Count; i++) selected.Add(i);

        int obsPeak = rows.Min(x => x.Rank);
        int firstPeak = rows.FindIndex(x => x.Rank == obsPeak);
        if (firstPeak >= 0) selected.Add(firstPeak);

        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Rank == 1 && selected.Count < maxPoints - 10) selected.Add(i);
            if (i > 0 && (rows[i].Date - rows[i - 1].Date).TotalDays > gapDays)
            {
                selected.Add(i - 1);
                selected.Add(i);
            }
        }

        if (selected.Count > maxPoints)
        {
            var core = selected.ToList();
            var thinned = new SortedSet<int> { 0, rows.Count - 1 };
            if (firstPeak >= 0) thinned.Add(firstPeak);
            double step = (double)(core.Count - 1) / Math.Max(1, maxPoints - 4);
            for (int k = 0; k < maxPoints - 3; k++)
            {
                int ci = (int)Math.Round(k * step);
                if (ci >= 0 && ci < core.Count) thinned.Add(core[ci]);
            }
            return thinned.ToList();
        }

        int budget = maxPoints - selected.Count;
        if (budget > 0)
        {
            var candidates = new List<int>();
            for (int i = 1; i < rows.Count - 1; i++)
            {
                if (!selected.Contains(i)) candidates.Add(i);
            }
            if (candidates.Count <= budget)
            {
                foreach (var c in candidates) selected.Add(c);
            }
            else
            {
                double step = (double)(candidates.Count - 1) / Math.Max(1, budget - 1);
                for (int k = 0; k < budget; k++)
                {
                    int ci = (int)Math.Round(k * step);
                    if (ci >= 0 && ci < candidates.Count) selected.Add(candidates[ci]);
                }
            }
        }

        return selected.ToList();
    }

    private static string StripTags(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(html ?? string.Empty, @"<!--[\s\S]*?-->|<[^>]+>", "")).Trim();

    private static long ParseLong(string html)
    {
        var m = Regex.Match(StripTags(html), @"-?\d[\d,]*");
        if (!m.Success) return 0;
        return long.TryParse(m.Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : 0;
    }

    private static long? ParseNullableLong(string html)
    {
        var v = ParseLong(html);
        return v > 0 ? v : null;
    }

    private static int? ParseNullableInt(string html)
    {
        var m = Regex.Match(StripTags(html), @"\b(\d{1,4})\b");
        if (!m.Success) return null;
        return int.TryParse(m.Groups[1].Value, out var val) ? val : null;
    }

    private async Task<MelonRealtimeChartsCache?> EnsureMelonRealtimeSafeAsync(CancellationToken ct)
    {
        var cur = _melonRealtimeCache;
        if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < MelonRealtimeTtl)
            return cur;

        await _melonRealtimeLock.WaitAsync(ct);
        try
        {
            cur = _melonRealtimeCache;
            if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < MelonRealtimeTtl)
                return cur;

            var topTask = FetchStringOrNullAsync("https://www.melon.com/chart/index.htm", ct);
            var hotTask = FetchStringOrNullAsync("https://www.melon.com/chart/hot100/index.htm", ct);
            await Task.WhenAll(topTask, hotTask);

            var (topRows, topDate, topTime) = !string.IsNullOrEmpty(topTask.Result)
                ? ParseMelonChartHtml(topTask.Result, includeTime: true)
                : (new List<MelonChartRow>(), null, null);
            var (hotRows, hotDate, hotTime) = !string.IsNullOrEmpty(hotTask.Result)
                ? ParseMelonChartHtml(hotTask.Result, includeTime: true)
                : (new List<MelonChartRow>(), null, null);

            if (topRows.Count == 0 && hotRows.Count == 0)
                return cur;

            var refreshed = new MelonRealtimeChartsCache(topRows, hotRows, topDate, topTime, hotDate, hotTime, DateTimeOffset.UtcNow);
            _melonRealtimeCache = refreshed;
            SaveDiskCacheSafe();
            return refreshed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Melon realtime fetch failed: {ex.Message}");
            return cur;
        }
        finally
        {
            _melonRealtimeLock.Release();
        }
    }

    private async Task<MelonDailyChartCache?> EnsureMelonDailySafeAsync(CancellationToken ct)
    {
        var cur = _melonDailyCache;
        if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < MelonDailyTtl)
            return cur;

        await _melonDailyLock.WaitAsync(ct);
        try
        {
            cur = _melonDailyCache;
            if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < MelonDailyTtl)
                return cur;

            var html = await FetchStringOrNullAsync("https://www.melon.com/chart/day/index.htm", ct);
            if (string.IsNullOrEmpty(html))
                return cur;

            var (dailyRows, dailyDate, _) = ParseMelonChartHtml(html, includeTime: false);
            if (dailyRows.Count == 0)
                return cur;

            var refreshed = new MelonDailyChartCache(dailyRows, dailyDate, DateTimeOffset.UtcNow);
            _melonDailyCache = refreshed;
            SaveDiskCacheSafe();
            return refreshed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Melon daily fetch failed: {ex.Message}");
            return cur;
        }
        finally
        {
            _melonDailyLock.Release();
        }
    }

    private static string CleanMelonText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = Regex.Replace(raw, @"<[^>]+>", " ");
        s = WebUtility.HtmlDecode(s).Replace('\u00A0', ' ');
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    private static string[] ExpandMelonArtistKeys(string rawArtist)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(rawArtist)) return Array.Empty<string>();

        var segments = new List<string> { rawArtist };
        foreach (var part in Regex.Split(rawArtist, @"\s*[,&]\s*"))
        {
            if (!string.IsNullOrWhiteSpace(part))
                segments.Add(part.Trim());
        }

        foreach (var seg in segments)
        {
            foreach (var variant in OfflineRankingsService.ExtractBilingualArtistVariants(seg))
            {
                var norm = OfflineRankingsService.NormalizeEastAsianForMatch(variant);
                if (!string.IsNullOrEmpty(norm))
                {
                    keys.Add(norm);
                    var compact = norm.Replace(" ", "");
                    if (!string.IsNullOrEmpty(compact)) keys.Add(compact);
                }
            }
            foreach (var alias in OfflineRankingsService.GetGlobalArtistAliasFallbacks(seg))
            {
                var norm = OfflineRankingsService.NormalizeEastAsianForMatch(alias);
                if (!string.IsNullOrEmpty(norm))
                {
                    keys.Add(norm);
                    var compact = norm.Replace(" ", "");
                    if (!string.IsNullOrEmpty(compact)) keys.Add(compact);
                }
            }
        }

        return keys.ToArray();
    }

    private static (string[] NormKeys, string[] CompactKeys) ExpandMelonTrackKeys(string rawTitle)
    {
        var normKeys = new HashSet<string>(StringComparer.Ordinal);
        var compactKeys = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(rawTitle))
            return (Array.Empty<string>(), Array.Empty<string>());

        void AddCandidate(string cand)
        {
            var n = OfflineRankingsService.NormalizeEastAsianForMatch(cand);
            if (!string.IsNullOrEmpty(n))
            {
                normKeys.Add(n);
                var c = n.Replace(" ", "");
                if (!string.IsNullOrEmpty(c)) compactKeys.Add(c);
            }
        }

        var folded = OfflineRankingsService.FoldFullWidth(rawTitle).Trim();
        var cleaned = OfflineRankingsService.CleanTrackForChartMatch(folded);
        AddCandidate(folded);
        if (!string.IsNullOrWhiteSpace(cleaned))
            AddCandidate(cleaned);

        // Split bilingual parenthesized title such as "연애의 조건 (Love Options)"
        var paren = Regex.Match(folded, @"^(.+?)\s*[\(（]([^\)）]+)[\)）]\s*$");
        if (paren.Success)
        {
            var outer = paren.Groups[1].Value.Trim();
            var inner = paren.Groups[2].Value.Trim();
            bool isTag = Regex.IsMatch(
                inner,
                @"\b(?:feat\.?|ft\.?|ver\.?|version|remix|inst\.?|instrumental|live|ost|remaster(?:ed)?|radio|edit|acoustic|demo|sped|slowed|explicit|clean|from\s)\b",
                RegexOptions.IgnoreCase);
            if (!isTag && inner.Length >= 2)
            {
                AddCandidate(outer);
                AddCandidate(inner);
            }
        }

        return (normKeys.ToArray(), compactKeys.ToArray());
    }

    internal static (List<MelonChartRow> Rows, string? ChartDate, string? ChartTime) ParseMelonChartHtml(string html, bool includeTime)
    {
        var rows = new List<MelonChartRow>();
        if (string.IsNullOrWhiteSpace(html)) return (rows, null, null);

        string? chartDate = null;
        var dm = Regex.Match(html, @"<span\s+class=""year""[^>]*>\s*(\d{4})\.(\d{2})\.(\d{2})\s*</span>", RegexOptions.IgnoreCase);
        if (dm.Success)
            chartDate = $"{dm.Groups[1].Value}-{dm.Groups[2].Value}-{dm.Groups[3].Value}";

        string? chartTime = null;
        if (includeTime)
        {
            var hm = Regex.Match(html, @"<span\s+class=""hour""[^>]*>\s*(\d{1,2}:\d{2})\s*</span>", RegexOptions.IgnoreCase);
            if (hm.Success)
                chartTime = hm.Groups[1].Value;
        }

        var trMatches = Regex.Matches(html, @"<tr\b([^>]*\bclass=""[^""]*\blst(?:50|100)\b[^""]*""[^>]*)>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        foreach (Match tr in trMatches)
        {
            var attrs = tr.Groups[1].Value;
            var body = tr.Groups[2].Value;

            var rm = Regex.Match(body, @"<span\s+class=""rank\b[^""]*""[^>]*>\s*(\d{1,3})\s*</span>", RegexOptions.IgnoreCase);
            if (!rm.Success || !int.TryParse(rm.Groups[1].Value, out var rank) || rank < 1 || rank > 100)
                continue;

            string songId = string.Empty;
            var ds = Regex.Match(attrs, @"data-song-no=""(\d+)""", RegexOptions.IgnoreCase);
            if (ds.Success)
            {
                songId = ds.Groups[1].Value;
            }
            else
            {
                var sm = Regex.Match(body, @"(?:goSongDetail\('?(\d+)'?\)|playSong\('[^']*',\s*'?(\d+)'?\))", RegexOptions.IgnoreCase);
                if (sm.Success)
                    songId = !string.IsNullOrEmpty(sm.Groups[1].Value) ? sm.Groups[1].Value : sm.Groups[2].Value;
            }

            string changeType = "static";
            int? change = 0;
            var mv = Regex.Match(body, @"bullet_icons\s+(rank_up|rank_down|rank_new|rank_static)", RegexOptions.IgnoreCase);
            if (mv.Success)
            {
                var kind = mv.Groups[1].Value.ToLowerInvariant();
                if (kind == "rank_up")
                {
                    changeType = "up";
                    var um = Regex.Match(body, @"<span\s+class=""up""[^>]*>\s*(\d+)\s*</span>", RegexOptions.IgnoreCase);
                    change = um.Success && int.TryParse(um.Groups[1].Value, out var upVal) ? upVal : 1;
                }
                else if (kind == "rank_down")
                {
                    changeType = "down";
                    var dn = Regex.Match(body, @"<span\s+class=""down""[^>]*>\s*(\d+)\s*</span>", RegexOptions.IgnoreCase);
                    change = dn.Success && int.TryParse(dn.Groups[1].Value, out var dnVal) ? -dnVal : -1;
                }
                else if (kind == "rank_new")
                {
                    changeType = "new";
                    change = null;
                }
            }

            var tm = Regex.Match(body, @"<div\s+class=""ellipsis\s+rank01""[^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);
            var am = Regex.Match(body, @"<div\s+class=""ellipsis\s+rank02""[^>]*>([\s\S]*?)(?:<span\s+class=""checkEllipsis""|</div>)", RegexOptions.IgnoreCase);
            var albm = Regex.Match(body, @"<div\s+class=""ellipsis\s+rank03""[^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);

            var title = CleanMelonText(tm.Success ? tm.Groups[1].Value : null);
            title = Regex.Replace(title, @"^(?:19금|TITLE)\s+", "", RegexOptions.IgnoreCase).Trim();
            var artist = CleanMelonText(am.Success ? am.Groups[1].Value : null);
            var album = CleanMelonText(albm.Success ? albm.Groups[1].Value : null);
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist))
                continue;

            var artistKeys = ExpandMelonArtistKeys(artist);
            var (normTrackKeys, compactTrackKeys) = ExpandMelonTrackKeys(title);
            bool isReRec = MetadataCleaner.IsReRecording(title);

            rows.Add(new MelonChartRow(rank, songId, title, artist, album, changeType, change, artistKeys, normTrackKeys, compactTrackKeys, isReRec));
        }

        return (rows, chartDate, chartTime);
    }

    internal static MelonLiveRankMetrics? MatchMelonChartRow(
        List<MelonChartRow> rows,
        string artist,
        string track,
        string? knownMelonSongId,
        string chartType,
        string? chartDate,
        string? chartTime)
    {
        if (rows == null || rows.Count == 0) return null;

        MelonChartRow? matched = null;

        // 1. Exact SongId match from offline Melon archive
        if (!string.IsNullOrWhiteSpace(knownMelonSongId))
        {
            matched = rows
                .Where(r => !string.IsNullOrEmpty(r.SongId) && string.Equals(r.SongId, knownMelonSongId, StringComparison.Ordinal))
                .OrderBy(r => r.Rank)
                .FirstOrDefault();
        }

        // 2. Bilingual artist + track matching
        if (matched == null && !string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(track))
        {
            var targetArtistKeys = new HashSet<string>(ExpandMelonArtistKeys(artist), StringComparer.Ordinal);
            var (targetNormTracks, targetCompactTracks) = ExpandMelonTrackKeys(track);
            var targetNormSet = new HashSet<string>(targetNormTracks, StringComparer.Ordinal);
            var targetCompactSet = new HashSet<string>(targetCompactTracks, StringComparer.Ordinal);
            bool wantReRec = MetadataCleaner.IsReRecording(track);

            if (targetArtistKeys.Count > 0 && (targetNormSet.Count > 0 || targetCompactSet.Count > 0))
            {
                var artistMatches = rows
                    .Where(r => r.IsReRecording == wantReRec && r.NormArtistKeys.Any(k => targetArtistKeys.Contains(k)))
                    .OrderBy(r => r.Rank)
                    .ToList();

                // Exact normalized / compact title match
                matched = artistMatches.FirstOrDefault(r =>
                    r.NormTrackKeys.Any(t => targetNormSet.Contains(t))
                    || r.CompactTrackKeys.Any(t => targetCompactSet.Contains(t)));

                // Prefix fallback when both compact keys are sufficiently long
                if (matched == null)
                {
                    var longTargets = targetCompactTracks.Where(t => t.Length >= 4).ToArray();
                    if (longTargets.Length > 0)
                    {
                        matched = artistMatches.FirstOrDefault(r =>
                            r.CompactTrackKeys.Any(rc =>
                                rc.Length >= 4 && longTargets.Any(tc =>
                                    rc.StartsWith(tc, StringComparison.Ordinal)
                                    || tc.StartsWith(rc, StringComparison.Ordinal))));
                    }
                }
            }
        }

        if (matched == null) return null;

        return new MelonLiveRankMetrics
        {
            ChartType = chartType,
            Rank = matched.Rank,
            ChangeType = matched.ChangeType,
            Change = matched.Change,
            ChartDate = chartDate,
            ChartTime = chartTime,
            SongId = string.IsNullOrWhiteSpace(matched.SongId) ? null : matched.SongId,
            SongUrl = string.IsNullOrWhiteSpace(matched.SongId)
                ? null
                : $"https://www.melon.com/song/detail.htm?songId={matched.SongId}",
            MatchedTitle = matched.Title,
            MatchedArtist = matched.Artist
        };
    }

    // -------------------- Apple Music US Realtime & Global Daily (Kworb + Apple RSS v2) --------------------

    private async Task<AppleMusicUsRealtimeCache?> EnsureAppleMusicUsRealtimeSafeAsync(CancellationToken ct)
    {
        var cur = _amUsRealtimeCache;
        if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < AppleMusicRealtimeTtl)
            return cur;

        await _amUsRealtimeLock.WaitAsync(ct);
        try
        {
            cur = _amUsRealtimeCache;
            if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < AppleMusicRealtimeTtl)
                return cur;

            var kworbSongsTask = FetchStringOrNullAsync("https://kworb.net/charts/apple_s/us.html", ct);
            var kworbAlbumsTask = FetchStringOrNullAsync("https://kworb.net/charts/apple_a/us.html", ct);
            var rssSongsTask = FetchStringOrNullAsync("https://rss.marketingtools.apple.com/api/v2/us/music/most-played/100/songs.json", ct);
            var rssAlbumsTask = FetchStringOrNullAsync("https://rss.marketingtools.apple.com/api/v2/us/music/most-played/100/albums.json", ct);
            await Task.WhenAll(kworbSongsTask, kworbAlbumsTask, rssSongsTask, rssAlbumsTask);

            var (kSongs, kSongsUpd) = ParseKworbAppleMusicUsHtml(kworbSongsTask.Result ?? string.Empty, isAlbum: false);
            var (kAlbums, kAlbumsUpd) = ParseKworbAppleMusicUsHtml(kworbAlbumsTask.Result ?? string.Empty, isAlbum: true);
            var (rSongs, rSongsUpd) = ParseAppleRssFeedJson(rssSongsTask.Result ?? string.Empty, isAlbum: false);
            var (rAlbums, rAlbumsUpd) = ParseAppleRssFeedJson(rssAlbumsTask.Result ?? string.Empty, isAlbum: true);

            var mergedSongs = MergeAppleRssUrlsIntoKworbUs(kSongs, rSongs);
            var mergedAlbums = MergeAppleRssUrlsIntoKworbUs(kAlbums, rAlbums);
            var songsUpd = !string.IsNullOrWhiteSpace(kSongsUpd) ? kSongsUpd : rSongsUpd;
            var albumsUpd = !string.IsNullOrWhiteSpace(kAlbumsUpd) ? kAlbumsUpd : rAlbumsUpd;

            if (mergedSongs.Count == 0 && mergedAlbums.Count == 0)
                return cur;

            var refreshed = new AppleMusicUsRealtimeCache(
                mergedSongs.Count > 0 ? mergedSongs : (cur?.Songs ?? new List<AppleMusicUsChartRow>()),
                mergedAlbums.Count > 0 ? mergedAlbums : (cur?.Albums ?? new List<AppleMusicUsChartRow>()),
                mergedSongs.Count > 0 ? songsUpd : cur?.SongsUpdated,
                mergedAlbums.Count > 0 ? albumsUpd : cur?.AlbumsUpdated,
                DateTimeOffset.UtcNow);
            _amUsRealtimeCache = refreshed;
            SaveDiskCacheSafe();
            return refreshed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Apple Music US realtime fetch failed: {ex.Message}");
            return cur;
        }
        finally
        {
            _amUsRealtimeLock.Release();
        }
    }

    private async Task<AppleMusicGlobalDailyCache?> EnsureAppleMusicGlobalDailySafeAsync(CancellationToken ct)
    {
        var cur = _amGlobalDailyCache;
        if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < AppleMusicDailyTtl)
            return cur;

        await _amGlobalDailyLock.WaitAsync(ct);
        try
        {
            cur = _amGlobalDailyCache;
            if (cur != null && DateTimeOffset.UtcNow - cur.FetchedAt < AppleMusicDailyTtl)
                return cur;

            var songsTask = FetchStringOrNullAsync("https://kworb.net/apple_songs/index.html", ct);
            var albumsTask = FetchStringOrNullAsync("https://kworb.net/apple_albums/index.html", ct);
            await Task.WhenAll(songsTask, albumsTask);

            var (songs, songsDate) = ParseKworbAppleMusicGlobalDailyHtml(songsTask.Result ?? string.Empty, isAlbum: false);
            var (albums, albumsDate) = ParseKworbAppleMusicGlobalDailyHtml(albumsTask.Result ?? string.Empty, isAlbum: true);

            if (songs.Count == 0 && albums.Count == 0)
                return cur;

            var refreshed = new AppleMusicGlobalDailyCache(
                songs.Count > 0 ? songs : (cur?.Songs ?? new List<AppleMusicGlobalDailyRow>()),
                albums.Count > 0 ? albums : (cur?.Albums ?? new List<AppleMusicGlobalDailyRow>()),
                songs.Count > 0 ? songsDate : cur?.SongsDate,
                albums.Count > 0 ? albumsDate : cur?.AlbumsDate,
                DateTimeOffset.UtcNow);
            _amGlobalDailyCache = refreshed;
            SaveDiskCacheSafe();
            return refreshed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Apple Music Global daily fetch failed: {ex.Message}");
            return cur;
        }
        finally
        {
            _amGlobalDailyLock.Release();
        }
    }

    private static string[] ExpandAppleMusicArtistKeys(string rawArtist)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(rawArtist)) return Array.Empty<string>();

        void AddKey(string candidate)
        {
            var n = MetadataCleaner.NormalizeForMatch(OfflineRankingsService.FoldFullWidth(candidate));
            if (!string.IsNullOrEmpty(n))
            {
                keys.Add(n);
                var c = n.Replace(" ", "");
                if (!string.IsNullOrEmpty(c)) keys.Add(c);
            }
        }

        AddKey(rawArtist);
        var primary = MetadataCleaner.ExtractPrimaryArtist(rawArtist);
        if (!string.IsNullOrWhiteSpace(primary))
            AddKey(primary);

        foreach (var part in Regex.Split(rawArtist, @"\s*(?:,|&|\bfeat\.?|\bft\.?|\bfeaturing|\band\b|\bx\b)\s*", RegexOptions.IgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(part))
                AddKey(part.Trim());
        }

        return keys.ToArray();
    }

    private static (string NormRaw, string NormClean, string CompactClean) BuildAppleMusicTitleKeys(string rawTitle, bool isAlbum)
    {
        var folded = OfflineRankingsService.FoldFullWidth(rawTitle).Trim();
        var cleaned = isAlbum
            ? MetadataCleaner.CleanAlbumTitle(folded)
            : MetadataCleaner.CleanTrackTitle(folded);
        var normRaw = MetadataCleaner.NormalizeForMatch(folded);
        var normClean = MetadataCleaner.NormalizeForMatch(string.IsNullOrWhiteSpace(cleaned) ? folded : cleaned);
        var compactClean = normClean.Replace(" ", "");
        return (normRaw, normClean, compactClean);
    }

    private static (string ChangeType, int? Change) ParseKworbDelta(string rawDelta)
    {
        var d = (rawDelta ?? string.Empty).Trim();
        if (string.Equals(d, "NEW", StringComparison.OrdinalIgnoreCase)
            || string.Equals(d, "RE", StringComparison.OrdinalIgnoreCase))
        {
            return ("new", null);
        }
        if (d.StartsWith("+", StringComparison.Ordinal) && int.TryParse(d.Substring(1), out var upVal) && upVal > 0)
            return ("up", upVal);
        if (d.StartsWith("-", StringComparison.Ordinal) && int.TryParse(d.Substring(1), out var dnVal) && dnVal > 0)
            return ("down", -dnVal);
        return ("static", 0);
    }

    public static (List<AppleMusicUsChartRow> Rows, string? UpdatedLabel) ParseKworbAppleMusicUsHtml(string html, bool isAlbum)
    {
        var rows = new List<AppleMusicUsChartRow>();
        if (string.IsNullOrWhiteSpace(html)) return (rows, null);

        string? updatedLabel = null;
        var ptMatch = Regex.Match(html, @"<span\s+class=""pagetitle""[^>]*>([\s\S]*?)</span>", RegexOptions.IgnoreCase);
        if (ptMatch.Success)
        {
            var pt = CleanMelonText(ptMatch.Groups[1].Value);
            var um = Regex.Match(pt, @"\|\s*([^|]+?)\s*\|");
            if (um.Success)
                updatedLabel = um.Groups[1].Value.Trim();
        }

        var tbMatch = Regex.Match(html, @"<tbody[^>]*>([\s\S]*?)</tbody>", RegexOptions.IgnoreCase);
        var scope = tbMatch.Success ? tbMatch.Groups[1].Value : html;
        var trMatches = Regex.Matches(scope, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);

        foreach (Match tr in trMatches)
        {
            var tds = Regex.Matches(tr.Groups[1].Value, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
            if (tds.Count < 3) continue;

            var posStr = CleanMelonText(tds[0].Groups[1].Value);
            if (!int.TryParse(posStr, out var rank) || rank < 1 || rank > 200) continue;

            var (changeType, change) = ParseKworbDelta(CleanMelonText(tds[1].Groups[1].Value));
            var artistTitle = CleanMelonText(tds[2].Groups[1].Value);
            var sep = artistTitle.IndexOf(" - ", StringComparison.Ordinal);
            if (sep <= 0 || sep + 3 >= artistTitle.Length) continue;

            var artist = artistTitle.Substring(0, sep).Trim();
            var title = artistTitle.Substring(sep + 3).Trim();
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) continue;

            var artistKeys = ExpandAppleMusicArtistKeys(artist);
            var (normRaw, normClean, compactClean) = BuildAppleMusicTitleKeys(title, isAlbum);
            bool isReRec = MetadataCleaner.IsReRecording(title);

            rows.Add(new AppleMusicUsChartRow(rank, artist, title, changeType, change, null, "kworb",
                artistKeys, normRaw, normClean, compactClean, isReRec));
        }

        return (rows, updatedLabel);
    }

    public static (List<AppleMusicUsChartRow> Rows, string? UpdatedLabel) ParseAppleRssFeedJson(string json, bool isAlbum)
    {
        var rows = new List<AppleMusicUsChartRow>();
        if (string.IsNullOrWhiteSpace(json)) return (rows, null);

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("feed", out var feed))
                return (rows, null);

            string? updatedLabel = null;
            if (feed.TryGetProperty("updated", out var updEl))
            {
                var rawUpd = updEl.GetString();
                if (!string.IsNullOrWhiteSpace(rawUpd)
                    && DateTimeOffset.TryParse(rawUpd, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                {
                    updatedLabel = dto.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
                }
                else if (!string.IsNullOrWhiteSpace(rawUpd))
                {
                    updatedLabel = rawUpd.Trim();
                }
            }

            if (!feed.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return (rows, updatedLabel);

            int rank = 0;
            foreach (var item in results.EnumerateArray())
            {
                rank++;
                if (rank > 200) break;
                var artist = item.TryGetProperty("artistName", out var aEl) ? (aEl.GetString() ?? string.Empty).Trim() : string.Empty;
                var title = item.TryGetProperty("name", out var tEl) ? (tEl.GetString() ?? string.Empty).Trim() : string.Empty;
                var url = item.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) continue;

                var artistKeys = ExpandAppleMusicArtistKeys(artist);
                var (normRaw, normClean, compactClean) = BuildAppleMusicTitleKeys(title, isAlbum);
                bool isReRec = MetadataCleaner.IsReRecording(title);

                rows.Add(new AppleMusicUsChartRow(rank, artist, title, "static", null,
                    string.IsNullOrWhiteSpace(url) ? null : url.Trim(),
                    "apple_rss", artistKeys, normRaw, normClean, compactClean, isReRec));
            }

            return (rows, updatedLabel);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("StreamingHdd", $"Apple RSS feed parse failed: {ex.Message}");
            return (rows, null);
        }
    }

    public static List<AppleMusicUsChartRow> MergeAppleRssUrlsIntoKworbUs(
        List<AppleMusicUsChartRow> kworbRows,
        List<AppleMusicUsChartRow> rssRows)
    {
        if (kworbRows.Count == 0) return rssRows;
        if (rssRows.Count == 0) return kworbRows;

        var merged = new List<AppleMusicUsChartRow>(kworbRows.Count);
        foreach (var k in kworbRows)
        {
            if (!string.IsNullOrWhiteSpace(k.AppleMusicUrl))
            {
                merged.Add(k);
                continue;
            }
            var artistSet = new HashSet<string>(k.NormArtistKeys, StringComparer.Ordinal);
            var hit = rssRows.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(r.AppleMusicUrl)
                && r.IsReRecording == k.IsReRecording
                && r.NormArtistKeys.Any(a => artistSet.Contains(a))
                && ((k.NormTitleClean.Length > 0 && r.NormTitleClean == k.NormTitleClean)
                    || (k.CompactTitleClean.Length > 0 && r.CompactTitleClean == k.CompactTitleClean)));

            merged.Add(hit != null ? k with { AppleMusicUrl = hit.AppleMusicUrl } : k);
        }
        return merged;
    }

    public static (List<AppleMusicGlobalDailyRow> Rows, string? ChartDate) ParseKworbAppleMusicGlobalDailyHtml(string html, bool isAlbum)
    {
        var rows = new List<AppleMusicGlobalDailyRow>();
        if (string.IsNullOrWhiteSpace(html)) return (rows, null);

        string? chartDate = null;
        var ptMatch = Regex.Match(html, @"<span\s+class=""pagetitle""[^>]*>([\s\S]*?)</span>", RegexOptions.IgnoreCase);
        if (ptMatch.Success)
        {
            var pt = CleanMelonText(ptMatch.Groups[1].Value);
            var dm = Regex.Match(pt, @"(\d{4})/(\d{2})/(\d{2})");
            if (dm.Success)
                chartDate = $"{dm.Groups[1].Value}-{dm.Groups[2].Value}-{dm.Groups[3].Value}";
        }

        int usColIdx = 9;
        var thMatches = Regex.Matches(html, @"<th\b[^>]*>([\s\S]*?)</th>", RegexOptions.IgnoreCase);
        for (int i = 0; i < thMatches.Count; i++)
        {
            var h = CleanMelonText(thMatches[i].Groups[1].Value);
            if (string.Equals(h, "US", StringComparison.OrdinalIgnoreCase))
            {
                usColIdx = i;
                break;
            }
        }

        var tbMatch = Regex.Match(html, @"<tbody[^>]*>([\s\S]*?)</tbody>", RegexOptions.IgnoreCase);
        var scope = tbMatch.Success ? tbMatch.Groups[1].Value : html;
        var trMatches = Regex.Matches(scope, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);

        foreach (Match tr in trMatches)
        {
            var tds = Regex.Matches(tr.Groups[1].Value, @"<td\b[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
            if (tds.Count < 5) continue;

            var posStr = CleanMelonText(tds[0].Groups[1].Value);
            if (!int.TryParse(posStr, out var rank) || rank < 1 || rank > 200) continue;

            var (changeType, change) = ParseKworbDelta(CleanMelonText(tds[1].Groups[1].Value));
            var artistTitle = CleanMelonText(tds[2].Groups[1].Value);
            var sep = artistTitle.IndexOf(" - ", StringComparison.Ordinal);
            if (sep <= 0 || sep + 3 >= artistTitle.Length) continue;

            var artist = artistTitle.Substring(0, sep).Trim();
            var title = artistTitle.Substring(sep + 3).Trim();
            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) continue;

            int.TryParse(CleanMelonText(tds[3].Groups[1].Value), out var days);
            int.TryParse(CleanMelonText(tds[4].Groups[1].Value), out var peak);
            if (peak <= 0) peak = rank;

            int? daysAtPeak = null;
            if (tds.Count > 5)
            {
                var xStr = CleanMelonText(tds[5].Groups[1].Value);
                var xm = Regex.Match(xStr, @"x\s*(\d+)", RegexOptions.IgnoreCase);
                if (xm.Success && int.TryParse(xm.Groups[1].Value, out var xVal) && xVal > 0)
                    daysAtPeak = xVal;
            }

            int? usRank = null;
            if (tds.Count > usColIdx)
            {
                var usStr = CleanMelonText(tds[usColIdx].Groups[1].Value);
                if (int.TryParse(usStr, out var ur) && ur >= 1 && ur <= 200)
                    usRank = ur;
            }

            var artistKeys = ExpandAppleMusicArtistKeys(artist);
            var (normRaw, normClean, compactClean) = BuildAppleMusicTitleKeys(title, isAlbum);
            bool isReRec = MetadataCleaner.IsReRecording(title);

            rows.Add(new AppleMusicGlobalDailyRow(rank, artist, title, changeType, change, usRank, days, peak, daysAtPeak,
                artistKeys, normRaw, normClean, compactClean, isReRec));
        }

        return (rows, chartDate);
    }

    private static (HashSet<string> ArtistKeys, HashSet<string> PrimaryKeys, List<(string NormRaw, string NormClean, string CompactClean)> TitleKeys, bool WantReRec)
        BuildAppleMusicQueryKeys(string artist, string title, bool isAlbum, string? altTitle)
    {
        var globalArtist = OfflineRankingsService.ResolvePreferredGlobalArtistName(artist);
        var artistKeys = new HashSet<string>(StringComparer.Ordinal);
        var primaryKeys = new HashSet<string>(StringComparer.Ordinal);

        void AddArtist(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            foreach (var k in ExpandAppleMusicArtistKeys(name)) artistKeys.Add(k);
            var primNorm = MetadataCleaner.NormalizeForMatch(MetadataCleaner.ExtractPrimaryArtist(name));
            if (!string.IsNullOrEmpty(primNorm))
            {
                primaryKeys.Add(primNorm);
                primaryKeys.Add(primNorm.Replace(" ", ""));
            }
        }

        AddArtist(artist);
        AddArtist(globalArtist);
        foreach (var alias in OfflineRankingsService.GetGlobalArtistAliasFallbacks(artist))
            AddArtist(alias);

        var titleKeys = new List<(string NormRaw, string NormClean, string CompactClean)>();
        titleKeys.Add(BuildAppleMusicTitleKeys(title, isAlbum));
        if (!string.IsNullOrWhiteSpace(altTitle))
        {
            var altClean = MetadataCleaner.StripWikipediaDisambiguation(altTitle);
            if (!string.IsNullOrWhiteSpace(altClean))
                titleKeys.Add(BuildAppleMusicTitleKeys(altClean, isAlbum));
        }

        bool wantReRec = MetadataCleaner.IsReRecording(title)
            || (!string.IsNullOrWhiteSpace(altTitle) && MetadataCleaner.IsReRecording(altTitle));

        return (artistKeys, primaryKeys, titleKeys, wantReRec);
    }

    private static bool MatchAppleMusicTitle(
        string rowNormRaw,
        string rowNormClean,
        string rowCompactClean,
        string[] rowArtistKeys,
        HashSet<string> queryPrimaryKeys,
        List<(string NormRaw, string NormClean, string CompactClean)> queryTitleKeys,
        out bool exact)
    {
        exact = false;
        foreach (var q in queryTitleKeys)
        {
            if (string.IsNullOrEmpty(q.NormRaw) && string.IsNullOrEmpty(q.NormClean)) continue;

            if (!string.IsNullOrEmpty(q.CompactClean) && q.CompactClean.Length <= 2)
            {
                if ((rowNormRaw == q.NormRaw || rowNormClean == q.NormClean)
                    && rowArtistKeys.Any(k => queryPrimaryKeys.Contains(k)))
                {
                    exact = true;
                    return true;
                }
                continue;
            }

            if ((!string.IsNullOrEmpty(q.NormRaw) && rowNormRaw == q.NormRaw)
                || (!string.IsNullOrEmpty(q.NormClean) && rowNormClean == q.NormClean)
                || (!string.IsNullOrEmpty(q.CompactClean) && rowCompactClean == q.CompactClean))
            {
                exact = true;
                return true;
            }
        }

        foreach (var q in queryTitleKeys)
        {
            if (q.CompactClean.Length >= 6 && rowCompactClean.Length >= 6)
            {
                if (rowCompactClean.StartsWith(q.CompactClean, StringComparison.Ordinal)
                    || q.CompactClean.StartsWith(rowCompactClean, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static AppleMusicRealtimeRankMetrics? MatchAppleMusicUsRealtime(
        List<AppleMusicUsChartRow> rows,
        string artist,
        string title,
        bool isAlbum,
        string? updatedLabel,
        string? altTitle = null)
    {
        if (rows == null || rows.Count == 0 || string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            return null;

        var (artistKeys, primaryKeys, titleKeys, wantReRec) = BuildAppleMusicQueryKeys(artist, title, isAlbum, altTitle);
        if (artistKeys.Count == 0) return null;

        AppleMusicUsChartRow? exactBest = null;
        AppleMusicUsChartRow? prefixBest = null;

        foreach (var r in rows)
        {
            if (r.IsReRecording != wantReRec) continue;
            if (!r.NormArtistKeys.Any(k => artistKeys.Contains(k))) continue;
            if (!MatchAppleMusicTitle(r.NormTitleRaw, r.NormTitleClean, r.CompactTitleClean, r.NormArtistKeys, primaryKeys, titleKeys, out var isExact))
                continue;

            if (isExact)
            {
                if (exactBest == null || r.Rank < exactBest.Rank) exactBest = r;
            }
            else if (prefixBest == null || r.Rank < prefixBest.Rank)
            {
                prefixBest = r;
            }
        }

        var hit = exactBest ?? prefixBest;
        if (hit == null) return null;

        return new AppleMusicRealtimeRankMetrics
        {
            Rank = hit.Rank,
            ChangeType = hit.ChangeType,
            Change = hit.Change,
            UpdatedLabel = updatedLabel,
            AppleMusicUrl = hit.AppleMusicUrl,
            MatchedTitle = hit.Title,
            MatchedArtist = hit.Artist,
            Source = hit.Source
        };
    }

    public static AppleMusicGlobalDailyMetrics? MatchAppleMusicGlobalDaily(
        List<AppleMusicGlobalDailyRow> rows,
        string artist,
        string title,
        bool isAlbum,
        string? chartDate,
        string? altTitle = null)
    {
        if (rows == null || rows.Count == 0 || string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
            return null;

        var (artistKeys, primaryKeys, titleKeys, wantReRec) = BuildAppleMusicQueryKeys(artist, title, isAlbum, altTitle);
        if (artistKeys.Count == 0) return null;

        AppleMusicGlobalDailyRow? exactBest = null;
        AppleMusicGlobalDailyRow? prefixBest = null;

        foreach (var r in rows)
        {
            if (r.IsReRecording != wantReRec) continue;
            if (!r.NormArtistKeys.Any(k => artistKeys.Contains(k))) continue;
            if (!MatchAppleMusicTitle(r.NormTitleRaw, r.NormTitleClean, r.CompactTitleClean, r.NormArtistKeys, primaryKeys, titleKeys, out var isExact))
                continue;

            if (isExact)
            {
                if (exactBest == null || r.Rank < exactBest.Rank) exactBest = r;
            }
            else if (prefixBest == null || r.Rank < prefixBest.Rank)
            {
                prefixBest = r;
            }
        }

        var hit = exactBest ?? prefixBest;
        if (hit == null) return null;

        return new AppleMusicGlobalDailyMetrics
        {
            Rank = hit.Rank,
            ChangeType = hit.ChangeType,
            Change = hit.Change,
            UsRank = hit.UsRank,
            Days = hit.Days,
            Peak = hit.Peak,
            DaysAtPeak = hit.DaysAtPeak,
            ChartDate = chartDate,
            MatchedTitle = hit.Title,
            MatchedArtist = hit.Artist
        };
    }

    public void Dispose()
    {
        _http.Dispose();
        _hddLock.Dispose();
        _melonRealtimeLock.Dispose();
        _melonDailyLock.Dispose();
        _amUsRealtimeLock.Dispose();
        _amGlobalDailyLock.Dispose();
    }
}
