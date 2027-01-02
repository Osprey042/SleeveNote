using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using AppleMusicCompanion.Models;
using AppleMusicCompanion.Services;

int passed = 0;
int failed = 0;

void Test(string name, Action body)
{
    try
    {
        body();
        Console.WriteLine($"[PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
        failed++;
    }
}

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// 1. MetadataCleaner re-recording & edition cleaning
Test("MetadataCleaner separates Taylor's Version from originals", () =>
{
    Assert(MetadataCleaner.IsReRecording("1989 (Taylor's Version)"), "Should detect TV album");
    Assert(MetadataCleaner.IsReRecording("Style (Taylor’s Version)"), "Should detect curly apostrophe TV track");
    Assert(!MetadataCleaner.IsReRecording("1989 (Deluxe)"), "Deluxe is not a re-recording");

    var origKey = MetadataCleaner.BuildAlbumKey("Taylor Swift", "1989 (Deluxe)");
    var tvKey = MetadataCleaner.BuildAlbumKey("Taylor Swift", "1989 (Taylor's Version)");
    Assert(origKey == "taylor swift::1989", $"Unexpected original key: {origKey}");
    Assert(tvKey != origKey && tvKey.Contains("taylor"), $"TV album key must differ from original: {tvKey}");
});

// 2. OfflineRankingsService Hot 100 & BB200 re-recording isolation
var offline = new OfflineRankingsService();

Test("Hot 100 Style original vs Taylor's Version", () =>
{
    var orig = offline.FindHot100Run("Taylor Swift", "Style");
    var tv = offline.FindHot100Run("Taylor Swift", "Style (Taylor's Version)");
    Assert(orig != null, "Original Style Hot 100 run missing");
    Assert(tv != null, "TV Style Hot 100 run missing");
    Assert(orig!.Peak == 6 && orig.DebutDate.StartsWith("2014-"), $"Expected 2014 Peak #6, got {orig.DebutDate} Peak #{orig.Peak}");
    Assert(tv!.Peak == 9 && tv.DebutDate.StartsWith("2023-"), $"Expected 2023 Peak #9, got {tv.DebutDate} Peak #{tv.Peak}");
});

Test("BB200 1989 original vs Taylor's Version", () =>
{
    var orig = offline.FindBb200Run("Taylor Swift", "1989");
    var tv = offline.FindBb200Run("Taylor Swift", "1989 (Taylor's Version)");
    Assert(orig != null, "Original 1989 BB200 run missing");
    Assert(tv != null, "TV 1989 BB200 run missing");
    Assert(orig!.DebutDate.StartsWith("2014-"), $"Expected 2014 debut, got {orig.DebutDate}");
    Assert(tv!.DebutDate.StartsWith("2023-"), $"Expected 2023 debut, got {tv.DebutDate}");
});

// 3. DatabaseService isolation & schema purge safety
var tempDbDir = Path.Combine(AppContext.BaseDirectory, $"_smoke_db_{Guid.NewGuid():N}");
try
{
    var db = new DatabaseService(tempDbDir);

    Test("DatabaseService keeps original & TV album stats separate", () =>
    {
        var origState = new NowPlayingState
        {
            TrackKey = MetadataCleaner.BuildTrackKey("Taylor Swift", "Style"),
            AlbumKey = MetadataCleaner.BuildAlbumKey("Taylor Swift", "1989"),
            ArtistKey = MetadataCleaner.BuildArtistKey("Taylor Swift"),
            Title = "Style",
            Artist = "Taylor Swift",
            Album = "1989"
        };
        var tvState = new NowPlayingState
        {
            TrackKey = MetadataCleaner.BuildTrackKey("Taylor Swift", "Style (Taylor's Version)"),
            AlbumKey = MetadataCleaner.BuildAlbumKey("Taylor Swift", "1989 (Taylor's Version)"),
            ArtistKey = MetadataCleaner.BuildArtistKey("Taylor Swift"),
            Title = "Style (Taylor's Version)",
            Artist = "Taylor Swift",
            Album = "1989 (Taylor's Version)"
        };

        db.AddListeningSeconds(origState, 120);
        db.AddListeningSeconds(tvState, 45);

        var origSnap = db.GetListeningSnapshot(origState.TrackKey, origState.AlbumKey, origState.ArtistKey);
        var tvSnap = db.GetListeningSnapshot(tvState.TrackKey, tvState.AlbumKey, tvState.ArtistKey);
        Assert(origSnap.AlbumListenSeconds == 120, $"Expected 120s for original 1989, got {origSnap.AlbumListenSeconds}");
        Assert(tvSnap.AlbumListenSeconds == 45, $"Expected 45s for TV 1989, got {tvSnap.AlbumListenSeconds}");
    });

    Test("DatabaseService PurgeOutdatedCriticCache preserves manual overrides", () =>
    {
        db.SaveCachedCritics(new AlbumCritics
        {
            AlbumKey = "artist::old-auto",
            MatchedArtist = "Artist",
            MatchedAlbumTitle = "Old Auto",
            CacheSchemaVersion = 1,
            IsManualOverride = false
        });
        db.SaveCachedCritics(new AlbumCritics
        {
            AlbumKey = "artist::old-manual",
            MatchedArtist = "Artist",
            MatchedAlbumTitle = "Old Manual",
            CacheSchemaVersion = 1,
            IsManualOverride = true,
            MetacriticScore = 95
        });

        int purged = db.PurgeOutdatedCriticCache(CriticAggregatorService.CurrentCacheSchemaVersion);
        Assert(purged == 1, $"Expected 1 purged entry, got {purged}");
        Assert(db.GetCachedCritics("artist::old-auto") == null, "Stale auto cache should be purged");
        var manual = db.GetCachedCritics("artist::old-manual");
        Assert(manual != null && manual.MetacriticScore == 95, "Manual override must survive schema purge");
    });
}
finally
{
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try { Directory.Delete(tempDbDir, recursive: true); } catch { }
}

// 4. Unified HTTP User-Agent check
Test("AppLogger HttpUserAgent is unified and clean", () =>
{
    var ua = AppLogger.HttpUserAgent;
    Assert(ua.StartsWith("SleeveNote/", StringComparison.Ordinal), $"Unexpected UA: {ua}");
    Assert(!ua.Contains("AppleMusicCompanion", StringComparison.OrdinalIgnoreCase), $"Legacy name in UA: {ua}");
    Assert(!ua.Contains("MusicCompanion", StringComparison.OrdinalIgnoreCase), $"Legacy name in UA: {ua}");
    Assert(!ua.Contains("github.com/local", StringComparison.OrdinalIgnoreCase), $"Placeholder URL in UA: {ua}");
});

// 5. LocalSyncServerService origin allowlist security check
Test("LocalSyncServerService rejects null origin and allows whitelisted hosts & extensions", () =>
{
    Assert(!LocalSyncServerService.IsAllowedOrigin("null"), "Literal 'null' origin must be rejected");
    Assert(!LocalSyncServerService.IsAllowedOrigin("NULL"), "Case-insensitive 'NULL' origin must be rejected");
    Assert(!LocalSyncServerService.IsAllowedOrigin(null), "Empty/null origin must be rejected");
    Assert(!LocalSyncServerService.IsAllowedOrigin("https://evil.example.com"), "Unlisted host must be rejected");
    Assert(!LocalSyncServerService.IsAllowedOrigin("https://rateyourmusic.com.evil.com"), "Suffix spoofing host must be rejected");

    Assert(LocalSyncServerService.IsAllowedOrigin("https://rateyourmusic.com"), "rateyourmusic.com should be allowed");
    Assert(LocalSyncServerService.IsAllowedOrigin("https://www.albumoftheyear.org"), "albumoftheyear.org subdomain should be allowed");
    Assert(LocalSyncServerService.IsAllowedOrigin("https://chartmasters.org"), "chartmasters.org should be allowed");
    Assert(LocalSyncServerService.IsAllowedOrigin("chrome-extension://dhdgffkkebhmkfjojejmpbldmpobfkfo"), "chrome-extension:// origin should be allowed");
    Assert(LocalSyncServerService.IsAllowedOrigin("moz-extension://12345678-1234-1234-1234-123456789abc"), "moz-extension:// origin should be allowed");
});

// 6. Spotify multi-artist & album key cleaning check
Test("MetadataCleaner normalizes typical Spotify multi-artist and album keys", () =>
{
    var (splitArtist, splitAlbum) = MetadataCleaner.SplitCompositeArtistAlbum("Taylor Swift, Bon Iver", "folklore (Deluxe)");
    Assert(splitArtist.Contains("Taylor Swift", StringComparison.OrdinalIgnoreCase), $"Unexpected split artist: {splitArtist}");
    Assert(!string.IsNullOrWhiteSpace(splitAlbum), "Split album should not be empty");

    var cleanAlbum = MetadataCleaner.CleanAlbumTitle(splitAlbum);
    Assert(cleanAlbum.Equals("folklore", StringComparison.OrdinalIgnoreCase), $"Expected clean album 'folklore', got '{cleanAlbum}'");

    var artistKey = MetadataCleaner.BuildArtistKey(splitArtist);
    var albumKey = MetadataCleaner.BuildAlbumKey(splitArtist, cleanAlbum);
    var trackKey = MetadataCleaner.BuildTrackKey(splitArtist, "exile");

    Assert(!string.IsNullOrWhiteSpace(artistKey) && artistKey.StartsWith("taylor swift", StringComparison.Ordinal),
        $"Unexpected Spotify multi-artist key: {artistKey}");
    Assert(albumKey.StartsWith("taylor swift", StringComparison.Ordinal)
        && albumKey.EndsWith("::folklore", StringComparison.Ordinal)
        && !albumKey.Contains("deluxe", StringComparison.OrdinalIgnoreCase),
        $"Unexpected Spotify album key: {albumKey}");
    Assert(trackKey.StartsWith("taylor swift", StringComparison.Ordinal)
        && trackKey.EndsWith("::exile", StringComparison.Ordinal),
        $"Unexpected Spotify track key: {trackKey}");

    var daftAlbumKey = MetadataCleaner.BuildAlbumKey("Daft Punk, Pharrell Williams", "Random Access Memories (Deluxe)");
    Assert(daftAlbumKey.StartsWith("daft punk", StringComparison.Ordinal)
        && daftAlbumKey.EndsWith("::random access memories", StringComparison.Ordinal)
        && !daftAlbumKey.Contains("deluxe", StringComparison.OrdinalIgnoreCase),
        $"Unexpected multi-artist album key: {daftAlbumKey}");
});

// 7. UpdateCheckService version parsing & comparison
Test("UpdateCheckService parses and compares versions accurately", () =>
{
    Assert(UpdateCheckService.TryParseVersion("v1.2.0", out var v120) && v120 == new Version(1, 2, 0, 0), "Should parse v1.2.0");
    Assert(UpdateCheckService.TryParseVersion("V1.10.0-beta.1+build42", out var v110) && v110 == new Version(1, 10, 0, 0), "Should ignore pre-release/build suffixes");
    Assert(UpdateCheckService.TryParseVersion("1.2", out var v12) && v12 == new Version(1, 2, 0, 0), "Should normalize 2-part version");

    Assert(UpdateCheckService.IsNewerVersion("v1.2.0", "1.1.1"), "v1.2.0 > 1.1.1");
    Assert(UpdateCheckService.IsNewerVersion("1.10.0", "1.2.0"), "1.10.0 > 1.2.0");
    Assert(!UpdateCheckService.IsNewerVersion("1.2.0", "1.2.0"), "1.2.0 == 1.2.0");
    Assert(!UpdateCheckService.IsNewerVersion("1.2", "1.2.0"), "1.2 == 1.2.0");
    Assert(!UpdateCheckService.IsNewerVersion("1.1.9", "1.2.0"), "1.1.9 < 1.2.0");
    Assert(UpdateCheckService.IsNewerVersion("v1.2.0-beta.1", "1.1.1"), "v1.2.0-beta.1 > 1.1.1");
    Assert(!UpdateCheckService.IsNewerVersion("v1.2.0+abc", "1.2.0"), "v1.2.0+abc == 1.2.0");

    foreach (var bad in new[] { "", " ", "abc", "v", "1..2", "-1.0.0", "1.2.3.4.5" })
    {
        Assert(!UpdateCheckService.TryParseVersion(bad, out _), $"Should reject invalid version '{bad}'");
        Assert(!UpdateCheckService.IsNewerVersion(bad, "1.0.0"), $"Should not report update for invalid tag '{bad}'");
    }
});

// 8. LocalSyncServerService real TCP loopback E2E test (isolated overrides directory)
Test("LocalSyncServerService handles loopback HTTP health, origin, JSON & sync E2E", () =>
{
    var tempOverridesDir = Path.Combine(AppContext.BaseDirectory, $"_smoke_sync_{Guid.NewGuid():N}");
    try
    {
        var isolatedOffline = new OfflineRankingsService(tempOverridesDir);
        using var server = new LocalSyncServerService(isolatedOffline);
        server.Start();
        Assert(server.IsRunning && server.Port >= 47832, $"Sync server failed to start (port={server.Port})");

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var baseUrl = $"http://127.0.0.1:{server.Port}";

        // GET /health -> 200
        var healthResp = client.GetAsync($"{baseUrl}/health").GetAwaiter().GetResult();
        var healthBody = healthResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        Assert(healthResp.StatusCode == HttpStatusCode.OK, $"Expected 200 from /health, got {healthResp.StatusCode}");
        Assert(healthBody.Contains("\"ok\":true", StringComparison.OrdinalIgnoreCase) && healthBody.Contains("SleeveNote", StringComparison.Ordinal),
            $"Unexpected /health body: {healthBody}");

        // Illegal Origin -> 403
        using (var evilReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/sync")
        {
            Content = new StringContent("{\"source\":\"aoty_album\",\"items\":[]}", Encoding.UTF8, "application/json")
        })
        {
            evilReq.Headers.TryAddWithoutValidation("Origin", "https://evil.example.com");
            var evilResp = client.SendAsync(evilReq).GetAwaiter().GetResult();
            Assert(evilResp.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 for evil Origin, got {evilResp.StatusCode}");
        }

        // Literal "null" Origin -> 403
        using (var nullReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/sync")
        {
            Content = new StringContent("{\"source\":\"aoty_album\",\"items\":[]}", Encoding.UTF8, "application/json")
        })
        {
            nullReq.Headers.TryAddWithoutValidation("Origin", "null");
            var nullResp = client.SendAsync(nullReq).GetAwaiter().GetResult();
            Assert(nullResp.StatusCode == HttpStatusCode.Forbidden, $"Expected 403 for null Origin, got {nullResp.StatusCode}");
        }

        // Invalid JSON -> 400
        using (var badJsonReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/sync")
        {
            Content = new StringContent("{not valid json", Encoding.UTF8, "application/json")
        })
        {
            badJsonReq.Headers.TryAddWithoutValidation("Origin", "https://www.albumoftheyear.org");
            var badJsonResp = client.SendAsync(badJsonReq).GetAwaiter().GetResult();
            Assert(badJsonResp.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for invalid JSON, got {badJsonResp.StatusCode}");
        }

        // Valid aoty_album payload -> 200 & persisted in isolated directory
        const string validPayload = """
            {"source":"aoty_album","items":[{"artist":"SmokeTest Artist","album":"SmokeTest Album","aoty":88,"aotyCount":1234}]}
            """;
        using (var okReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/sync")
        {
            Content = new StringContent(validPayload, Encoding.UTF8, "application/json")
        })
        {
            okReq.Headers.TryAddWithoutValidation("Origin", "https://www.albumoftheyear.org");
            var okResp = client.SendAsync(okReq).GetAwaiter().GetResult();
            var okBody = okResp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            Assert(okResp.StatusCode == HttpStatusCode.OK, $"Expected 200 for valid sync, got {okResp.StatusCode}");
            Assert(okBody.Contains("\"imported\":1", StringComparison.OrdinalIgnoreCase), $"Expected imported=1, got {okBody}");
        }

        var overridesFile = Path.Combine(tempOverridesDir, "aoty_overrides.json");
        Assert(File.Exists(overridesFile), "Expected aoty_overrides.json inside isolated directory");
        var synced = isolatedOffline.FindUserScores("SmokeTest Artist", "SmokeTest Album", allowBuiltInSnapshot: false);
        Assert(synced != null && synced.Aoty == 88 && synced.AotyCount == 1234, "Synced AOTY score not readable from isolated OfflineRankingsService");
    }
    finally
    {
        try { Directory.Delete(tempOverridesDir, recursive: true); } catch { }
    }
});

// 9. ListeningTrackerService state machine test (no Thread.Sleep)
Test("ListeningTrackerService tracks duration, play threshold, repeat-one & day rollover", () =>
{
    var tempTrackerDir = Path.Combine(AppContext.BaseDirectory, $"_smoke_tracker_{Guid.NewGuid():N}");
    try
    {
        var db = new DatabaseService(tempTrackerDir);
        var fakeNow = new DateTime(2027, 1, 2, 23, 55, 0);
        using var tracker = new ListeningTrackerService(db, () => fakeNow);

        var shortTrack = new NowPlayingState
        {
            IsConnected = true,
            IsPlaying = true,
            TrackKey = "artist::short",
            AlbumKey = "artist::album",
            ArtistKey = "artist",
            Title = "Short",
            Artist = "Artist",
            Album = "Album",
            DurationSeconds = 100, // min(60, 50% * 100) = 50s threshold
            PositionSeconds = 0
        };

        tracker.OnPlaybackStateUpdated(shortTrack);
        tracker.SimulateSecondTick(49);
        var snap49 = tracker.GetCurrentSnapshot();
        Assert(snap49.TrackListenSeconds == 49, $"Expected 49s listened, got {snap49.TrackListenSeconds}");
        Assert(snap49.TrackPlayCount == 0, $"Expected 0 plays at 49s, got {snap49.TrackPlayCount}");

        tracker.SimulateSecondTick(1);
        var snap50 = tracker.GetCurrentSnapshot();
        Assert(snap50.TrackListenSeconds == 50 && snap50.TrackPlayCount == 1 && snap50.AlbumPlayCount == 1,
            $"Expected 1 play at 50s, got sec={snap50.TrackListenSeconds}, trackPlays={snap50.TrackPlayCount}, albumPlays={snap50.AlbumPlayCount}");

        // Repeat-one loop from >=30s back to <8s should reset and count a 2nd play
        tracker.OnTimelineUpdated(2, 100);
        tracker.SimulateSecondTick(50);
        var snapLoop = tracker.GetCurrentSnapshot();
        Assert(snapLoop.TrackPlayCount == 2 && snapLoop.TrackListenSeconds == 100,
            $"Expected 2 plays & 100s after repeat-one, got plays={snapLoop.TrackPlayCount}, sec={snapLoop.TrackListenSeconds}");

        // Long track (240s -> min(60, 120) = 60s threshold)
        var longTrack = new NowPlayingState
        {
            IsConnected = true,
            IsPlaying = true,
            TrackKey = "artist::long",
            AlbumKey = "artist::album",
            ArtistKey = "artist",
            Title = "Long",
            Artist = "Artist",
            Album = "Album",
            DurationSeconds = 240,
            PositionSeconds = 0
        };
        tracker.OnPlaybackStateUpdated(longTrack);
        tracker.SimulateSecondTick(59);
        Assert(tracker.GetCurrentSnapshot().TrackPlayCount == 0, "240s track must not count play at 59s");
        tracker.SimulateSecondTick(1);
        Assert(tracker.GetCurrentSnapshot().TrackPlayCount == 1, "240s track must count play at 60s");

        // Day rollover clears TodayListenSeconds while retaining TotalListenSeconds
        fakeNow = fakeNow.AddDays(1);
        var rolled = tracker.GetCurrentSnapshot();
        Assert(rolled.TodayListenSeconds == 0, $"Expected TodayListenSeconds=0 after rollover, got {rolled.TodayListenSeconds}");
        Assert(rolled.TotalListenSeconds >= 160, $"Expected TotalListenSeconds>=160 after rollover, got {rolled.TotalListenSeconds}");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(tempTrackerDir, recursive: true); } catch { }
    }
});

// 10. MetadataCleaner edge cases
Test("MetadataCleaner handles profanity uncensoring, protected artists & QQ '/' splitting", () =>
{
    Assert(MetadataCleaner.UncensorProfanity("F**k") == "Fuck", "Expected 'Fuck'");
    Assert(MetadataCleaner.UncensorProfanity("F*CK LOVE") == "FUCK LOVE", "Expected 'FUCK LOVE'");
    Assert(MetadataCleaner.UncensorProfanity("s**t") == "shit", "Expected 'shit'");
    Assert(MetadataCleaner.UncensorProfanity("b***h") == "bitch", "Expected 'bitch'");
    Assert(MetadataCleaner.UncensorProfanity("Clean Title") == "Clean Title", "Clean title must remain unchanged");

    Assert(MetadataCleaner.ExtractPrimaryArtist("AC/DC") == "AC/DC", "AC/DC must not be split");
    Assert(MetadataCleaner.ExtractPrimaryArtist("AC/DC / Guest") == "AC/DC", "AC/DC collab should keep AC/DC");
    Assert(MetadataCleaner.ExtractPrimaryArtist("Tyler, The Creator") == "Tyler, The Creator", "Tyler, The Creator must not be split");
    Assert(MetadataCleaner.ExtractPrimaryArtist("Tyler, The Creator, Kali Uchis") == "Tyler, The Creator", "Tyler collab should keep Tyler, The Creator");
    Assert(MetadataCleaner.ExtractPrimaryArtist("Black Country, New Road") == "Black Country, New Road", "Black Country, New Road must not be split");

    Assert(MetadataCleaner.ExtractPrimaryArtist("Kendrick Lamar / SZA") == "Kendrick Lamar", "QQ '/' artist split failed");
    Assert(MetadataCleaner.ExtractPrimaryArtist("Taylor Swift/Post Malone") == "Taylor Swift", "Compact '/' artist split failed");
});

// 11. Multi-box Wikipedia ratings extraction regression (Bjork Post / Homogenic)
Test("CriticAggregatorService extracts both Contemporary and Retrospective rating boxes", () =>
{
    const string sampleWiki = """
        {{Music ratings
        | subtitle = Contemporary reviews
        | rev1 = [[AllMusic]]
        | rev1score = {{Rating|5|5}}
        | rev2 = ''[[Rolling Stone]]''
        | rev2score = {{Rating|4|5}}
        }}
        Some article prose between boxes.
        {{Music ratings
        | subtitle = Retrospective reviews
        | rev1 = ''[[Pitchfork (website)|Pitchfork]]''
        | rev1score = 10/10
        | rev2 = ''[[Slant Magazine]]''
        | rev2score = {{Rating|5|5}}
        }}
        """;
    var blocks = CriticAggregatorService.ExtractAllTemplateBlocks(sampleWiki, "Album ratings", "Music ratings");
    Assert(blocks.Count == 2, $"Expected 2 rating blocks, got {blocks.Count}");
    Assert(blocks[0].Contains("Contemporary reviews", StringComparison.Ordinal), "First block should be Contemporary");
    Assert(blocks[1].Contains("Retrospective reviews", StringComparison.Ordinal) && blocks[1].Contains("Pitchfork", StringComparison.Ordinal),
        "Second block should be Retrospective containing Pitchfork");

    var parsed = new AlbumCritics
    {
        AlbumKey = "bjork::post",
        MatchedArtist = "Björk",
        MatchedAlbumTitle = "Post"
    };
    CriticAggregatorService.ParseWikipediaWikitext(sampleWiki, parsed);
    Assert(parsed.RollingStoneScore == 4.0, $"Expected Rolling Stone 4.0 from Contemporary box, got {parsed.RollingStoneScore}");
    Assert(parsed.PitchforkScore == 10.0, $"Expected Pitchfork 10.0 from Retrospective box, got {parsed.PitchforkScore}");
    Assert(parsed.SlantScore == 5.0, $"Expected Slant 5.0 from Retrospective box, got {parsed.SlantScore}");
});

// 12. IFPI split alias deduplication regression
Test("OfflineRankingsService loads merged IFPI entries without upstream spelling splits", () =>
{
    var enhypen = offline.FindIfpiAlbum("ENHYPEN", "ROMANCE: UNTOLD");
    Assert(enhypen != null && enhypen.Entries.Count == 2, $"Expected 2 merged ENHYPEN entries, got {enhypen?.Entries.Count ?? 0}");
    Assert(enhypen!.Entries.Any(e => e.Chart == "album_sales" && e.Rank == 2) && enhypen.Entries.Any(e => e.Chart == "global_album" && e.Rank == 4),
        "ENHYPEN merged entries missing expected ranks");

    var laroi = offline.FindIfpiAlbum("The Kid LAROI", "F*CK LOVE");
    Assert(laroi != null && laroi.Entries.Count == 2, $"Expected 2 merged F*CK LOVE entries, got {laroi?.Entries.Count ?? 0}");
    Assert(laroi!.Entries.Any(e => e.Year == 2021 && e.Rank == 7) && laroi.Entries.Any(e => e.Year == 2022 && e.Rank == 19),
        "F*CK LOVE merged entries missing expected years/ranks");
});

// 13. SmtcService Soda/KuGou/KuWo detection & placeholder filtering
Test("SmtcService supports SodaMusic, KuGou, KuWo and filters idle placeholders", () =>
{
    Assert(SmtcService.IsSupportedSession("SodaMusic.exe"), "SodaMusic.exe should be supported");
    Assert(SmtcService.IsSupportedSession("Qishui.Desktop"), "Qishui should be supported");
    Assert(SmtcService.IsSupportedSession("com.luna.music"), "com.luna.music should be supported");
    Assert(SmtcService.IsSupportedSession("KuGou.exe"), "KuGou.exe should be supported");
    Assert(SmtcService.IsSupportedSession("kwmusic.exe"), "kwmusic.exe should be supported");
    Assert(SmtcService.IsSupportedSession("KuWoMusic"), "KuWoMusic should be supported");
    Assert(SmtcService.IsDomesticMusicSession("SodaMusic.exe"), "SodaMusic should be domestic");
    Assert(SmtcService.IsDomesticMusicSession("KuGou.exe"), "KuGou should be domestic");
    Assert(SmtcService.IsDomesticMusicSession("kwmusic.exe"), "kwmusic should be domestic");
    Assert(!SmtcService.IsDomesticMusicSession("Spotify.exe"), "Spotify is not domestic");
    Assert(!SmtcService.IsSupportedSession("chrome.exe"), "chrome.exe must not be supported");

    foreach (var idle in new[] { "酷狗音乐", "酷我音乐", "汽水音乐", "Soda Music", "KuGou", "KuWo", "正在播放", "广告", "" })
    {
        Assert(SmtcService.IsIdlePlaceholderTitle(idle), $"Should treat '{idle}' as idle placeholder");
    }
    Assert(!SmtcService.IsIdlePlaceholderTitle("Army of Me"), "Real song title must not be treated as placeholder");
});

// 14. Desktop window-title parsing across CloudMusic, KuGou, and KuWo
Test("SmtcService TryParseDesktopPlayerWindowTitle parses multi-player window titles safely", () =>
{
    Assert(SmtcService.TryParseDesktopPlayerWindowTitle("kugou", "Taylor Swift - Style - 酷狗音乐", out var kgTitle, out var kgArtist)
        && kgArtist == "Taylor Swift" && kgTitle == "Style",
        $"KuGou parse failed: artist='{kgArtist}', title='{kgTitle}'");

    Assert(SmtcService.TryParseDesktopPlayerWindowTitle("kuwo", "周杰伦 – 晴天 — 酷我音乐", out var kwTitle, out var kwArtist)
        && kwArtist == "周杰伦" && kwTitle == "晴天",
        $"KuWo parse failed: artist='{kwArtist}', title='{kwTitle}'");

    Assert(SmtcService.TryParseDesktopPlayerWindowTitle("cloudmusic", "Army of Me - Björk - 网易云音乐", out var ncmTitle, out var ncmArtist)
        && ncmTitle == "Army of Me" && ncmArtist == "Björk",
        $"CloudMusic parse failed: artist='{ncmArtist}', title='{ncmTitle}'");

    Assert(SmtcService.TryParseDesktopPlayerWindowTitle("kugou", "[正在播放] Daft Punk - Get Lucky - 酷狗音乐", out var tagTitle, out var tagArtist)
        && tagArtist == "Daft Punk" && tagTitle == "Get Lucky",
        $"Tagged KuGou parse failed: artist='{tagArtist}', title='{tagTitle}'");

    Assert(!SmtcService.TryParseDesktopPlayerWindowTitle("kugou", "酷狗音乐", out _, out _), "Brand-only title must fail");
    Assert(!SmtcService.TryParseDesktopPlayerWindowTitle("kuwo", "酷我音乐 - 正在播放", out _, out _), "Brand+idle title must fail");
    Assert(!SmtcService.TryParseDesktopPlayerWindowTitle("cloudmusic", "无分隔符标题", out _, out _), "Unparseable title must fail");
});

// 15. MetadataCleaner Chinese enumeration comma "、" splitting
Test("MetadataCleaner splits Chinese enumeration comma while protecting special artists", () =>
{
    Assert(MetadataCleaner.ExtractPrimaryArtist("Taylor Swift、Bon Iver") == "Taylor Swift", "Should split Taylor Swift、Bon Iver");
    Assert(MetadataCleaner.ExtractPrimaryArtist("周杰伦、张惠妹") == "周杰伦", "Should split 周杰伦、张惠妹");
    Assert(MetadataCleaner.ExtractPrimaryArtist("AC/DC") == "AC/DC", "AC/DC must stay protected");
    Assert(MetadataCleaner.ExtractPrimaryArtist("Tyler, The Creator") == "Tyler, The Creator", "Tyler, The Creator must stay protected");
    Assert(MetadataCleaner.ExtractPrimaryArtist("Tyler, The Creator、Frank Ocean") == "Tyler, The Creator", "Tyler, The Creator collab with 、 must stay protected");
    Assert(MetadataCleaner.ExtractPrimaryArtist("Black Country, New Road") == "Black Country, New Road", "Black Country, New Road must stay protected");
});

// 16. Grammy duplicate merging & workless absorption regression (Daft Punk RAM)
Test("CriticAggregatorService MergeGrammyEntries deduplicates workless highlights while keeping distinct songs", () =>
{
    var offlineEntries = new List<GrammyEntry>
    {
        new() { Category = "年度专辑", Won = true },
        new() { Category = "年度制作", Won = true },
        new() { Category = "最佳舞曲/电子专辑", Won = true },
        new() { Category = "最佳流行组合/合唱表演", Won = true },
        new() { Category = "最佳非古典工程专辑", Won = true }
    };
    var wikiEntries = new List<GrammyEntry>
    {
        new() { Category = "年度专辑", Work = "Random Access Memories", Won = true },
        new() { Category = "年度制作", Work = "Get Lucky", Won = true },
        new() { Category = "最佳舞曲/电子专辑", Won = true },
        new() { Category = "最佳流行组合/合唱表演", Work = "Get Lucky", Won = true },
        new() { Category = "最佳非古典工程专辑", Won = true }
    };

    var merged = CriticAggregatorService.MergeGrammyEntries(offlineEntries, wikiEntries, "Random Access Memories");
    Assert(merged.Count == 5, $"Expected exactly 5 deduplicated entries for RAM, got {merged.Count}");
    Assert(merged.Count(e => e.Won) == 5, $"Expected 5 winning entries, got {merged.Count(e => e.Won)}");
    Assert(merged.Count(e => e.Category == "年度制作") == 1, "Record of the Year must not duplicate");
    Assert(merged.First(e => e.Category == "年度制作").Work == "Get Lucky", "Record of the Year should preserve work 'Get Lucky'");
    Assert(merged.Count(e => e.Category == "最佳流行组合/合唱表演") == 1, "Best Pop Duo/Group must not duplicate");
    Assert(merged.First(e => e.Category == "最佳流行组合/合唱表演").Work == "Get Lucky", "Best Pop Duo/Group should preserve work 'Get Lucky'");
    Assert(merged.First(e => e.Category == "年度专辑").Work == null, "Album of the Year work matching album title should be cleared");

    // Distinct multi-song nominations in the same category must ALL be preserved
    var multiSong = new List<GrammyEntry>
    {
        new() { Category = "最佳说唱表演", Work = "Song A", Won = true },
        new() { Category = "最佳说唱表演", Work = "Song B", Won = false },
        new() { Category = "最佳流行独唱表演", Work = "Song C", Won = false },
        new() { Category = "最佳流行独唱表演", Work = "Song D", Won = false }
    };
    var mergedMulti = CriticAggregatorService.MergeGrammyEntries(multiSong, null, "Test Album");
    Assert(mergedMulti.Count == 4, $"Expected all 4 distinct multi-song entries preserved, got {mergedMulti.Count}");
});

// 17. Golden Melody Awards (台湾金曲奖) Simplified / Traditional / English matching
Test("OfflineRankingsService FindGma resolves Simplified, Traditional, and English Mandopop queries", () =>
{
    var jaySimp = offline.FindGma("周杰伦", "范特西");
    var jayTrad = offline.FindGma("周杰倫", "范特西");
    var jayEng = offline.FindGma("Jay Chou", "Fantasy");
    Assert(jaySimp != null && jayTrad != null && jayEng != null, "Jay Chou《范特西》should match across Simplified/Traditional/English");
    Assert(jaySimp!.Ceremony == 13 && jaySimp.Wins >= 5 && jaySimp.AlbumOfYearWin,
        $"Expected Jay Chou 范特西 ceremony 13 >=5W aoty=true, got c={jaySimp.Ceremony} w={jaySimp.Wins} aoty={jaySimp.AlbumOfYearWin}");
    Assert(jaySimp.Wins == jaySimp.Entries.Count(e => e.Won) && jaySimp.Noms == jaySimp.Entries.Count,
        "GMA wins/noms must match entries count exactly");

    var caoSimp = offline.FindGma("草东没有派对", "瓦合");
    var caoTrad = offline.FindGma("草東沒有派對", "瓦合");
    Assert(caoSimp != null && caoTrad != null && caoSimp.Ceremony == 35 && caoSimp.AlbumOfYearWin && caoSimp.MandarinAlbumWin,
        $"Expected 草东没有派对《瓦合》c=35 aoty=true mandarin=true, got c={caoSimp?.Ceremony} aoty={caoSimp?.AlbumOfYearWin} m={caoSimp?.MandarinAlbumWin}");

    var khalilSimp = offline.FindGma("方大同", "梦想家");
    var khalilEng = offline.FindGma("Khalil Fong", "夢想家 The Dreamer");
    Assert(khalilSimp != null && khalilEng != null && khalilSimp.Ceremony == 36,
        $"Expected 方大同《梦想家》c=36, got c={khalilSimp?.Ceremony}");

    var jolin = offline.FindGma("蔡依林", "Pleasure");
    Assert(jolin != null && jolin.Ceremony == 37 && jolin.AlbumOfYearWin,
        $"Expected 蔡依林《Pleasure》c=37 aoty=true, got c={jolin?.Ceremony} aoty={jolin?.AlbumOfYearWin}");
});

// 18. GMA member parenthetical merging regression
Test("GMA offline dataset merges band member parenthetical splits into single complete records", () =>
{
    var gmaPath = Path.Combine(AppContext.BaseDirectory, "Data", "gma_albums.json");
    Assert(File.Exists(gmaPath), "Data/gma_albums.json missing from output");
    var rawJson = File.ReadAllText(gmaPath);
    var doc = System.Text.Json.JsonSerializer.Deserialize<List<GmaOfflineRecord>>(rawJson,
        new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();

    var expected = new (string Artist, string Album, int Wins, int Noms)[]
    {
        ("落日飞车", "QUIT QUIETLY", 1, 3),
        ("顽童MJ116", "OGS", 0, 3),
        ("icyball冰球乐团", "我很抱歉", 1, 2),
        ("老王乐队", "暮夜徐行", 0, 2),
        ("凹与山", "Hidden Album", 0, 2),
        ("漂流出口", "Masonolay i Cepo'", 1, 3),
        ("CJ MiT", "我说", 0, 4)
    };

    foreach (var (artist, album, expW, expN) in expected)
    {
        var matches = doc.Where(r => r.Album.Equals(album, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert(matches.Count == 1, $"Expected exactly 1 merged GMA record for '{artist} - {album}', got {matches.Count}");
        var rec = matches[0];
        Assert(rec.Wins == expW && rec.Noms == expN && rec.Entries.Count == expN,
            $"Expected {expW}W/{expN}N for '{artist} - {album}', got {rec.Wins}W/{rec.Noms}N (entries={rec.Entries.Count})");
        Assert(!rec.Artist.Contains('(') && !rec.Artist.Contains('（'),
            $"Merged artist should not contain member parenthetical: '{rec.Artist}'");

        var lookup = offline.FindGma(artist, album);
        Assert(lookup != null && lookup.Wins == expW && lookup.Noms == expN,
            $"FindGma failed for merged record '{artist} - {album}'");
    }

    // Traditional & English query against merged Sunset Rollercoaster record
    var srTrad = offline.FindGma("落日飛車", "QUIT QUIETLY");
    var srEng = offline.FindGma("Sunset Rollercoaster", "QUIT QUIETLY");
    Assert(srTrad != null && srEng != null && srTrad.Wins == 1 && srTrad.Noms == 3,
        "Traditional/English lookup for merged 落日飞车《QUIT QUIETLY》failed");
});

// 19. RIAA offline dataset excludes singles
Test("RIAA offline dataset contains genuine albums and excludes single certifications", () =>
{
    var leakedSingles = new (string Artist, string Title)[]
    {
        ("Bruno Mars", "JUST THE WAY YOU ARE"),
        ("Drake", "GOD'S PLAN"),
        ("Mariah Carey", "ALL I WANT FOR CHRISTMAS IS YOU"),
        ("Eminem", "LOSE YOURSELF"),
        ("Post Malone", "SUNFLOWER"),
        ("Post Malone & Swae Lee", "SUNFLOWER (SPIDER-MAN: INTO THE SPIDER-VERSE)")
    };

    foreach (var (artist, title) in leakedSingles)
    {
        Assert(offline.FindRiaaAlbum(artist, title) == null,
            $"RIAA album dataset must not contain single '{artist} - {title}'");
    }

    var thriller = offline.FindRiaaAlbum("Michael Jackson", "Thriller");
    Assert(thriller != null && thriller.Units >= 30_000_000,
        $"Expected Michael Jackson - Thriller >=30M album cert, got {thriller?.Units}");
});

// 20. DatabaseService restore from backup validation & safety .bak creation
Test("DatabaseService RestoreDatabaseFromFile validates integrity, required tables and creates safety .bak", () =>
{
    var tempRestoreDir = Path.Combine(AppContext.BaseDirectory, $"_smoke_restore_{Guid.NewGuid():N}");
    try
    {
        var db = new DatabaseService(tempRestoreDir);
        var stateA = new NowPlayingState
        {
            TrackKey = "a::t1",
            AlbumKey = "a::alb1",
            ArtistKey = "a",
            Title = "T1",
            Artist = "A",
            Album = "Alb1"
        };
        db.AddListeningSeconds(stateA, 111);
        db.SaveUserRating(new UserRatingEntry { TargetType = "album", TargetKey = "a::alb1", Title = "Alb1", Artist = "A", Album = "Alb1", Score = 9.0, Note = "before" });
        var backupPath = db.BackupDatabaseToFile();

        // Mutate live DB after backup
        db.AddListeningSeconds(stateA, 222);
        db.SaveUserRating(new UserRatingEntry { TargetType = "album", TargetKey = "a::alb1", Title = "Alb1", Artist = "A", Album = "Alb1", Score = 5.0, Note = "after" });
        Assert(db.GetListeningSnapshot("a::t1", "a::alb1", "a").TrackListenSeconds == 333, "Expected mutated listen seconds=333");

        // Reject corrupt file
        var badFile = Path.Combine(tempRestoreDir, "corrupt.db");
        File.WriteAllText(badFile, "not a sqlite db");
        bool badRejected = false;
        try { db.RestoreDatabaseFromFile(badFile); } catch { badRejected = true; }
        Assert(badRejected, "Corrupt non-SQLite file must be rejected");
        Assert(db.GetListeningSnapshot("a::t1", "a::alb1", "a").TrackListenSeconds == 333, "Failed restore must not modify live DB");

        // Reject valid SQLite DB missing required tables
        var emptySqlite = Path.Combine(tempRestoreDir, "empty.db");
        using (var ec = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={emptySqlite};Pooling=false"))
        {
            ec.Open();
            using var cmd = ec.CreateCommand();
            cmd.CommandText = "CREATE TABLE unrelated (id INTEGER PRIMARY KEY);";
            cmd.ExecuteNonQuery();
            ec.Close();
        }
        bool missingTablesRejected = false;
        try { db.RestoreDatabaseFromFile(emptySqlite); } catch { missingTablesRejected = true; }
        Assert(missingTablesRejected, "SQLite DB missing core tables must be rejected");

        // Valid restore succeeds & saves safety .bak
        var safetyBak = db.RestoreDatabaseFromFile(backupPath);
        Assert(File.Exists(safetyBak) && safetyBak.EndsWith(".bak", StringComparison.OrdinalIgnoreCase),
            $"Expected safety .bak file created, got '{safetyBak}'");
        Assert(db.GetListeningSnapshot("a::t1", "a::alb1", "a").TrackListenSeconds == 111,
            "Restored DB should revert listen seconds to 111");
        Assert(db.GetUserRating("album", "a::alb1")?.Score == 9.0,
            "Restored DB should revert album rating to 9.0");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(tempRestoreDir, recursive: true); } catch { }
    }
});

// 21. Manual GMA override preservation
Test("CriticAggregatorService MergeManualOverrideOntoFresh preserves manual GMA edits", () =>
{
    var manual = new AlbumCritics
    {
        AlbumKey = "artist::test-gma",
        GmaCeremony = 36,
        GmaYear = 2025,
        GmaWins = 2,
        GmaNominations = 6,
        GmaAlbumOfYearWin = true,
        GmaMandarinAlbumWin = true,
        IsManualOverride = true
    };
    var fresh = new AlbumCritics
    {
        AlbumKey = "artist::test-gma",
        GmaWins = 0,
        GmaNominations = 0
    };
    CriticAggregatorService.MergeManualOverrideOntoFresh(manual, fresh);
    Assert(fresh.GmaCeremony == 36 && fresh.GmaYear == 2025 && fresh.GmaWins == 2 && fresh.GmaNominations == 6,
        $"Manual GMA counts/ceremony lost: c={fresh.GmaCeremony} y={fresh.GmaYear} w={fresh.GmaWins} n={fresh.GmaNominations}");
    Assert(fresh.GmaAlbumOfYearWin && fresh.GmaMandarinAlbumWin && fresh.GmaBestAlbumNom,
        "Manual GMA win flags should be preserved");
});

// 22. Korean album awards bilingual matching (KMA / MMA / MAMA / GDA)
Test("OfflineRankingsService matches Korean album awards across English and Hangul", () =>
{
    var bts = offline.FindKrAlbumAwards("방탄소년단", "Map of the Soul: 7");
    Assert(bts != null && bts.MajorWin && bts.Wins >= 3, $"Expected BTS MOTS:7 >=3 wins incl. major, got {bts?.Wins}/{bts?.Noms}");
    Assert(bts!.Entries.Any(e => e.Award == "GDA" && e.Won) && bts.Entries.Any(e => e.Award == "MMA" && e.Won) && bts.Entries.Any(e => e.Award == "MAMA" && e.Won),
        "BTS MOTS:7 should contain GDA, MMA, and MAMA wins");

    var iu = offline.FindKrAlbumAwards("아이유", "Lilac");
    Assert(iu != null && iu.MajorWin && iu.Entries.Any(e => e.Award == "KMA" && e.Won),
        $"Expected IU Lilac KMA+major win, got {iu?.Wins}/{iu?.Noms}");

    var nj = offline.FindKrAlbumAwards("뉴진스", "Get Up");
    Assert(nj != null && nj.Wins >= 1 && nj.Noms >= 3,
        $"Expected NewJeans Get Up >=1 win and >=3 noms, got {nj?.Wins}/{nj?.Noms}");

    var p250 = offline.FindKrAlbumAwards("250", "Ppong");
    Assert(p250 != null && p250.MajorWin && p250.Entries.Any(e => e.Award == "KMA" && e.Category == "年度专辑" && e.Won),
        "Expected 250 Ppong KMA Album of the Year win");
});

// 23. Korean single awards & cross-border MAJ matching via FindTrackChartAccolades
Test("OfflineRankingsService matches Korean single awards including cross-border MAJ", () =>
{
    var aespa = offline.FindTrackChartAccolades("에스파", "Supernova");
    Assert(aespa != null, "Expected accolades for aespa - Supernova");
    Assert(aespa!.KrSingleAwards.Any(e => e.Award == "KMA" && e.Won)
        && aespa.KrSingleAwards.Any(e => e.Award == "MMA" && e.Won)
        && aespa.KrSingleAwards.Any(e => e.Award == "MAMA" && e.Won)
        && aespa.KrSingleAwards.Any(e => e.Award == "GDA" && e.Won),
        $"aespa Supernova should hold KMA+MMA+MAMA+GDA wins, got {aespa.KrSingleAwards.Count} entries");
    Assert(aespa.JpSingleAwards.Any(e => e.Award == "MAJ" && e.Won),
        "aespa Supernova should also match MAJ Best Song of Asia win");

    var dynamite = offline.FindTrackChartAccolades("BTS", "Dynamite");
    Assert(dynamite != null && dynamite.KrSingleAwards.Count >= 3,
        $"Expected >=3 Korean single awards for BTS - Dynamite, got {dynamite?.KrSingleAwards.Count}");
});

// 24. Japanese album awards across Japanese, Simplified Chinese & Romaji
Test("OfflineRankingsService matches Japanese album awards across JP, SC and Romaji", () =>
{
    var yonezuCn = offline.FindJpAlbumAwards("米津玄师", "STRAY SHEEP");
    var yonezuEn = offline.FindJpAlbumAwards("Kenshi Yonezu", "STRAY SHEEP");
    Assert(yonezuCn != null && yonezuEn != null && yonezuCn.MajorWin,
        "Expected 米津玄師 STRAY SHEEP match via both Simplified Chinese and Romaji");
    Assert(yonezuCn!.Entries.Any(e => e.Award == "CDSA" && e.Won),
        "STRAY SHEEP should carry CDSA Grand Prize win");

    var kazeCn = offline.FindJpAlbumAwards("藤井风", "LOVE ALL SERVE ALL");
    Assert(kazeCn != null && kazeCn.MajorWin
        && kazeCn.Entries.Any(e => e.Award == "CDSA" && e.Won)
        && kazeCn.Entries.Any(e => e.Award == "MAJ" && e.Won),
        "LOVE ALL SERVE ALL should carry both CDSA and MAJ wins");

    var prema = offline.FindJpAlbumAwards("Fujii Kaze", "Prema");
    Assert(prema != null && prema.Wins >= 2
        && prema.Entries.Any(e => e.Award == "MAJ" && e.Won)
        && prema.Entries.Any(e => e.Award == "JRA" && e.Won),
        $"Prema should merge MAJ and JRA wins, got {prema?.Wins}/{prema?.Noms}");

    var utadaCn = offline.FindJpAlbumAwards("宇多田光", "HEART STATION");
    Assert(utadaCn != null && utadaCn.Entries.Any(e => e.Award == "CDSA"),
        "Expected 宇多田ヒカル HEART STATION CDSA entry via Simplified Chinese alias");
});

// 25. Japanese single awards via FindTrackChartAccolades
Test("OfflineRankingsService matches Japanese single awards (JRA / MAJ)", () =>
{
    var bbb = offline.FindTrackChartAccolades("Creepy Nuts", "Bling-Bang-Bang-Born");
    Assert(bbb != null
        && bbb.JpSingleAwards.Any(e => e.Award == "MAJ" && e.Won)
        && bbb.JpSingleAwards.Any(e => e.Award == "JRA"),
        "Expected Bling-Bang-Bang-Born to match MAJ + JRA");

    var que = offline.FindTrackChartAccolades("Mrs. GREEN APPLE", "ケセラセラ");
    Assert(que != null && que.JpSingleAwards.Any(e => e.Award == "JRA" && e.Won && e.Major),
        "Expected ケセラセラ JRA Grand Prix win");

    var idol = offline.FindTrackChartAccolades("YOASOBI", "アイドル");
    Assert(idol != null && idol.JpSingleAwards.Any(e => e.Award == "MAJ" && e.Won),
        "Expected YOASOBI アイドル MAJ win");
});

// 26. KR/JP award JSON dataset hygiene checks
Test("Offline kr_awards.json and jp_awards.json pass hygiene and dedup checks", () =>
{
    var dataDir = Path.Combine(AppContext.BaseDirectory, "Data");
    var jsonOpts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
    var kr = System.Text.Json.JsonSerializer.Deserialize<RegionalAwardsOfflinePayload>(
        File.ReadAllText(Path.Combine(dataDir, "kr_awards.json")), jsonOpts);
    var jp = System.Text.Json.JsonSerializer.Deserialize<RegionalAwardsOfflinePayload>(
        File.ReadAllText(Path.Combine(dataDir, "jp_awards.json")), jsonOpts);

    Assert(kr != null && kr.Albums.Count >= 200 && kr.Singles.Count >= 400,
        $"Unexpected KR dataset size: albums={kr?.Albums.Count}, singles={kr?.Singles.Count}");
    Assert(jp != null && jp.Albums.Count >= 150 && jp.Singles.Count >= 150,
        $"Unexpected JP dataset size: albums={jp?.Albums.Count}, singles={jp?.Singles.Count}");

    foreach (var rec in kr!.Albums.Concat(kr.Singles))
    {
        var work = rec.Album ?? rec.Track ?? "";
        Assert(!string.IsNullOrWhiteSpace(rec.Artist) && !string.IsNullOrWhiteSpace(work), "KR record has empty artist/work");
        Assert(!work.Contains("\" (", StringComparison.Ordinal), $"KR record has stray quote before annotation: {rec.Artist} - {work}");
        Assert(work.Count(c => c == '"') % 2 == 0, $"KR record has unbalanced quote: {rec.Artist} - {work}");
        Assert(!work.Contains("no award", StringComparison.OrdinalIgnoreCase), $"KR placeholder leaked: {work}");
    }

    foreach (var rec in jp!.Albums)
    {
        Assert(!string.IsNullOrWhiteSpace(rec.Artist) && !string.IsNullOrWhiteSpace(rec.Album), "JP album has empty artist/album");
        var cdsaWins = rec.Entries.Where(e => e.Award == "CDSA" && e.Won).Select(e => e.Ceremony).ToHashSet();
        Assert(!rec.Entries.Any(e => e.Award == "CDSA" && !e.Won && cdsaWins.Contains(e.Ceremony)),
            $"Redundant CDSA finalist for winner: {rec.Artist} - {rec.Album}");
        Assert(!rec.Entries.Any(e => e.Category.Contains("ロングヒット")),
            $"Untranslated katakana category in JP album: {rec.Artist} - {rec.Album}");
    }

    foreach (var rec in jp.Singles)
    {
        Assert(!string.IsNullOrWhiteSpace(rec.Artist) && !string.IsNullOrWhiteSpace(rec.Track), "JP single has empty artist/track");
        var jraWins = rec.Entries.Where(e => e.Award == "JRA" && e.Won).Select(e => e.Ceremony).ToHashSet();
        Assert(!rec.Entries.Any(e => e.Award == "JRA" && !e.Won && jraWins.Contains(e.Ceremony)),
            $"Redundant JRA Excellent Work for Grand Prix winner: {rec.Artist} - {rec.Track}");
    }
});

// 29. HTML structure sanity (balanced container tags & zero duplicate IDs)
Test("wwwroot/index.html has balanced layout tags and unique element IDs", () =>
{
    var htmlPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html");
    Assert(File.Exists(htmlPath), $"Missing index.html at {htmlPath}");
    var html = File.ReadAllText(htmlPath);
    foreach (var tag in new[] { "section", "div", "main", "header", "button" })
    {
        int opens = System.Text.RegularExpressions.Regex.Matches(html, $@"<{tag}\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
        int closes = System.Text.RegularExpressions.Regex.Matches(html, $@"</{tag}>", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Count;
        Assert(opens == closes, $"Unbalanced <{tag}> tags in index.html: open={opens}, close={closes}");
    }
    var idMatches = System.Text.RegularExpressions.Regex.Matches(html, @"\bid=""([^""]+)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    var seenIds = new HashSet<string>(StringComparer.Ordinal);
    var dupIds = new List<string>();
    foreach (System.Text.RegularExpressions.Match m in idMatches)
    {
        var id = m.Groups[1].Value;
        if (!seenIds.Add(id)) dupIds.Add(id);
    }
    Assert(dupIds.Count == 0, $"Duplicate IDs in index.html: {string.Join(", ", dupIds)}");
});

// 30. Localized East Asian artist alias resolution across global charts & Kworb
Test("OfflineRankingsService and StreamingAndHddService resolve localized East Asian artists on global charts", () =>
{
    var preferred = OfflineRankingsService.ResolvePreferredGlobalArtistName("防弹少年团");
    Assert(preferred == "BTS", $"Expected 'BTS' for '防弹少年团', got '{preferred}'");
    Assert(OfflineRankingsService.ResolvePreferredGlobalArtistName("Taylor Swift") == "Taylor Swift",
        "Western artist name must remain unchanged");

    var spo = offline.FindSpotifyDailySummary("防弹少年团", "SWIM");
    Assert(spo != null && spo.TrackId == "68lbSrXDORS51pmyjZv712" && spo.Peak == 1 && spo.DaysAtPeak >= 20 && spo.TotalDays >= 200,
        $"Expected BTS SWIM charting ID 68lbSrXDORS51pmyjZv712 (Peak #1, >=20d #1, >=200d total), got id={spo?.TrackId} p={spo?.Peak} px={spo?.DaysAtPeak} d={spo?.TotalDays}");

    var h100 = offline.FindHot100Run("防弹少年团", "SWIM");
    Assert(h100 != null && h100.Peak == 1 && h100.TotalWeeks >= 15,
        $"Expected BTS SWIM Hot 100 #1 (>=15w), got p={h100?.Peak} w={h100?.TotalWeeks}");

    var streaming = new StreamingAndHddService();
    var kworbId = streaming.FindArtistIdOffline("防弹少年团");
    Assert(kworbId == "3Nrfpe0tUJi4K4DXYWgMUX",
        $"Expected BTS Kworb artist ID 3Nrfpe0tUJi4K4DXYWgMUX, got '{kworbId}'");
});

// 31. Complete verified Grammy entries across all offline grammy_albums.json records
Test("Offline grammy_albums.json has complete verified entries matching exact wins/noms", () =>
{
    var grammyPath = Path.Combine(AppContext.BaseDirectory, "Data", "grammy_albums.json");
    var jsonOpts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
    var records = System.Text.Json.JsonSerializer.Deserialize<List<GrammyOfflineRecord>>(File.ReadAllText(grammyPath), jsonOpts);
    Assert(records != null && records.Count >= 90, $"Unexpected grammy_albums.json count: {records?.Count}");

    foreach (var rec in records!)
    {
        if (rec.Wins == 0 && rec.Noms == 0) continue;
        Assert(rec.Entries != null && rec.Entries.Count == rec.Noms,
            $"Incomplete Grammy entries for {rec.Artist} - {rec.Album}: {rec.Entries?.Count ?? 0}/{rec.Noms}");
        Assert(rec.Entries!.Count(e => e.Won) == rec.Wins,
            $"Mismatched Grammy wins for {rec.Artist} - {rec.Album}: {rec.Entries!.Count(e => e.Won)}/{rec.Wins}");
        Assert(rec.Entries!.All(e => !string.IsNullOrWhiteSpace(e.Category)),
            $"Empty Grammy category in {rec.Artist} - {rec.Album}");
    }

    var jlp = offline.FindGrammy("Alanis Morissette", "Jagged Little Pill");
    Assert(jlp != null && jlp.Wins == 4 && jlp.Noms == 6 && jlp.Entries.Count == 6 && jlp.Entries.Count(e => e.Won) == 4,
        $"Expected Jagged Little Pill 4W/6N with 6 entries, got {jlp?.Wins}W/{jlp?.Noms}N ({jlp?.Entries.Count})");
    Assert(jlp!.Entries.Any(e => e.Category == "年度专辑" && e.Won)
        && jlp.Entries.Any(e => e.Category == "最佳摇滚专辑" && e.Won)
        && jlp.Entries.Any(e => e.Category == "最佳摇滚女歌手" && e.Won && e.Work == "You Oughta Know")
        && jlp.Entries.Any(e => e.Category == "最佳摇滚歌曲" && e.Won && e.Work == "You Oughta Know"),
        "Jagged Little Pill should list all 4 verified wins including You Oughta Know categories");
});

Console.WriteLine($"SmokeTests summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
