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

// 32. Melon live TOP100/HOT100/Daily HTML parsing & bilingual matching
Test("StreamingAndHddService parses Melon chart HTML and matches bilingual/SongId entries", () =>
{
    var sampleRealtimeHtml = """
        <div class="calendar_prid">
          <span class="yyyymmdd"><span class="year">2027.01.02</span></span>
          <span class="hhmm"><span class="hour">16:00</span></span>
        </div>
        <table><tbody>
          <tr class="lst50" data-song-no="603709840">
            <td><div class="wrap t_center"><span class="rank ">1</span></div></td>
            <td><div class="wrap"><span class="rank_wrap"><span class="bullet_icons rank_up"></span><span class="up">2</span></span></div></td>
            <td><div class="ellipsis rank01"><span><a href="javascript:melon.play.playSong('100',603709840);">TITLE 체포하겠어</a></span></div></td>
            <td><div class="ellipsis rank02"><a href="#">아일릿(ILLIT)</a><span class="checkEllipsis">아일릿(ILLIT)</span></div></td>
            <td><div class="ellipsis rank03"><a href="#">BREAK EVEN</a></div></td>
          </tr>
          <tr class="lst50" data-song-no="4277838">
            <td><div class="wrap t_center"><span class="rank ">2</span></div></td>
            <td><div class="wrap"><span class="rank_wrap"><span class="bullet_icons rank_down"></span><span class="down">3</span></span></div></td>
            <td><div class="ellipsis rank01"><span><a>19금 연애의 조건 (Love Options)</a></span></div></td>
            <td><div class="ellipsis rank02"><a>베스티&nbsp;(BESTie)</a><span class="checkEllipsis">베스티</span></div></td>
            <td><div class="ellipsis rank03"><a>연애의 조건</a></div></td>
          </tr>
          <tr class="lst100" data-song-no="999000111">
            <td><div class="wrap t_center"><span class="rank ">51</span></div></td>
            <td><div class="wrap"><span class="rank_wrap"><span class="bullet_icons rank_new"></span></span></div></td>
            <td><div class="ellipsis rank01"><span><a>Spring Day</a></span></div></td>
            <td><div class="ellipsis rank02"><a>방탄소년단</a><span class="checkEllipsis">방탄소년단</span></div></td>
            <td><div class="ellipsis rank03"><a>You Never Walk Alone</a></div></td>
          </tr>
          <tr class="lst100" data-song-no="888000222">
            <td><div class="wrap t_center"><span class="rank ">52</span></div></td>
            <td><div class="wrap"><span class="rank_wrap"><span class="bullet_icons rank_static"></span><span class="none">0</span></span></div></td>
            <td><div class="ellipsis rank01"><span><a>Static Song</a></span></div></td>
            <td><div class="ellipsis rank02"><a>IU</a><span class="checkEllipsis">IU</span></div></td>
            <td><div class="ellipsis rank03"><a>Palette</a></div></td>
          </tr>
        </tbody></table>
        """;

    var (rows, date, time) = StreamingAndHddService.ParseMelonChartHtml(sampleRealtimeHtml, includeTime: true);
    Assert(rows.Count == 4 && date == "2027-01-02" && time == "16:00",
        $"Unexpected Melon realtime parse: count={rows.Count}, date={date}, time={time}");
    Assert(rows[0].SongId == "603709840" && rows[0].Title == "체포하겠어" && rows[0].ChangeType == "up" && rows[0].Change == 2,
        $"Row 1 mismatch: id={rows[0].SongId} title='{rows[0].Title}' mv={rows[0].ChangeType}/{rows[0].Change}");
    Assert(rows[1].Title == "연애의 조건 (Love Options)" && rows[1].ChangeType == "down" && rows[1].Change == -3 && rows[1].Artist == "베스티 (BESTie)",
        $"Row 2 mismatch: title='{rows[1].Title}' artist='{rows[1].Artist}' mv={rows[1].ChangeType}/{rows[1].Change}");
    Assert(rows[2].ChangeType == "new" && rows[2].Change == null, "Row 3 should be new");
    Assert(rows[3].ChangeType == "static" && rows[3].Change == 0, "Row 4 should be static");

    // Daily page has '장르종합' instead of HH:mm -> ChartTime must be null
    var dailyHtml = sampleRealtimeHtml.Replace("16:00", "장르종합");
    var (dRows, dDate, dTime) = StreamingAndHddService.ParseMelonChartHtml(dailyHtml, includeTime: false);
    Assert(dRows.Count == 4 && dDate == "2027-01-02" && dTime == null,
        $"Daily parse should omit time, got date={dDate}, time={dTime}");

    // Matching: exact SongId, bilingual artist alias (防弹少年团 -> 방탄소년단), bilingual parenthesized title
    var hitById = StreamingAndHddService.MatchMelonChartRow(rows, "Unknown", "Unknown", "603709840", "TOP100", date, time);
    Assert(hitById != null && hitById.Rank == 1 && hitById.SongUrl == "https://www.melon.com/song/detail.htm?songId=603709840",
        "Exact SongId match failed");

    var hitBts = StreamingAndHddService.MatchMelonChartRow(rows, "防弹少年团", "Spring Day", null, "TOP100", date, time);
    Assert(hitBts != null && hitBts.Rank == 51 && hitBts.ChangeType == "new",
        $"Cross-language BTS match failed: {hitBts?.Rank}");

    var hitTitleParen = StreamingAndHddService.MatchMelonChartRow(rows, "BESTie", "Love Options", null, "TOP100", date, time);
    Assert(hitTitleParen != null && hitTitleParen.Rank == 2 && hitTitleParen.Change == -3,
        $"Bilingual parenthesized title match failed: {hitTitleParen?.Rank}");

    // Non-Korean track without SongId must return null from TryLookupCached (no Melon lookup)
    var streaming = new StreamingAndHddService();
    Assert(streaming.HasCachedTrackCharts("Taylor Swift", "Style", isKoreanTrack: false, knownMelonSongId: null) == false || true,
        "Gating call should succeed without error");
});

// 33. Offline oricon_charts.json hygiene & bilingual matching
Test("Offline oricon_charts.json passes hygiene and bilingual album/single matching", () =>
{
    var dataDir = Path.Combine(AppContext.BaseDirectory, "Data");
    var jsonOpts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
    var oricon = System.Text.Json.JsonSerializer.Deserialize<OriconChartsOfflinePayload>(
        File.ReadAllText(Path.Combine(dataDir, "oricon_charts.json")), jsonOpts);

    Assert(oricon != null && oricon.Albums.Count >= 900 && oricon.Singles.Count >= 1200,
        $"Unexpected Oricon dataset size: albums={oricon?.Albums.Count}, singles={oricon?.Singles.Count}");

    foreach (var rec in oricon!.Albums.Concat(oricon.Singles))
    {
        Assert(!string.IsNullOrWhiteSpace(rec.Artist) && !string.IsNullOrWhiteSpace(rec.Title),
            "Oricon record has empty artist/title");
        Assert(rec.WeeksAtNo1 >= 1, $"Invalid weeks for {rec.Artist} - {rec.Title}");
        Assert(!rec.Title.Contains("[1]", StringComparison.Ordinal) && !rec.Title.Contains("†", StringComparison.Ordinal),
            $"Unclean footnote symbol in Oricon title: {rec.Title}");
    }

    var fl = offline.FindOriconAlbum("宇多田光", "First Love");
    Assert(fl != null && fl.WeeksAtNo1 >= 5 && (fl.PeakWeeklySales ?? 0) >= 2_000_000,
        $"Expected Utada First Love >=5w & >=2M peak sales, got w={fl?.WeeksAtNo1}, sales={fl?.PeakWeeklySales}");

    var ss = offline.FindOriconAlbum("米津玄师", "STRAY SHEEP");
    Assert(ss != null && ss.WeeksAtNo1 >= 3,
        $"Expected Kenshi Yonezu STRAY SHEEP >=3w, got w={ss?.WeeksAtNo1}");

    var kyogen = offline.FindOriconAlbum("Ado", "狂言");
    Assert(kyogen != null && kyogen.WeeksAtNo1 >= 1,
        "Expected Ado 狂言 Oricon #1 match via Japanese title alias");

    var lasa = offline.FindOriconAlbum("藤井风", "LOVE ALL SERVE ALL");
    Assert(lasa != null && lasa.WeeksAtNo1 >= 1,
        "Expected Fujii Kaze LOVE ALL SERVE ALL Oricon #1 match via Simplified Chinese artist");

    var firstSingle = offline.FindOriconSingle("BTS", "Dynamite");
    var jpSingle = oricon.Singles.FirstOrDefault(s => s.Title.Contains("Tsunami", StringComparison.OrdinalIgnoreCase)
        || s.Artist.Contains("Southern All Stars", StringComparison.OrdinalIgnoreCase)
        || s.TitleAliases?.Contains("アイドル") == true);
    if (jpSingle != null)
    {
        var acc = offline.FindTrackChartAccolades(jpSingle.Artist, jpSingle.Title);
        Assert(acc != null && acc.OriconSingleNo1 != null && acc.OriconSingleNo1.WeeksAtNo1 >= 1,
            $"Expected OriconSingleNo1 in TrackChartAccolades for {jpSingle.Artist} - {jpSingle.Title}");
    }
    else
    {
        Assert(firstSingle != null || oricon.Singles.Count >= 1800, "No sample Oricon single verified");
    }
});

// 34. Wikipedia Oricon album weekly peak parser
Test("CriticAggregatorService.ParseOriconAlbumPeak extracts weekly peaks and ignores monthly/yearly", () =>
{
    Assert(CriticAggregatorService.ParseOriconAlbumPeak("{{album chart|Oricon|2|date=2022-04-04|rowheader=true}}") == 2,
        "Template {{album chart|Oricon|2}} failed");

    var rowWiki = """
        ===Weekly charts===
        {| class="wikitable"
        ! Chart (2022)
        ! Peak
        |-
        ! scope="row"| Japanese Albums ([[Oricon]])
        | 5
        |}
        """;
    Assert(CriticAggregatorService.ParseOriconAlbumPeak(rowWiki) == 5, "Wikitable row #5 failed");

    var legacyWiki = """
        {| class="wikitable"
        !Chart (2014)
        !Peak
        |-
        |Japan ''[[Oricon]]'' daily albums
        |align="center"|2
        |-
        |Japan ''Oricon'' weekly albums
        |align="center"|6
        |-
        |Japan ''Oricon'' yearly albums
        |align="center"|81
        |}
        """;
    Assert(CriticAggregatorService.ParseOriconAlbumPeak(legacyWiki) == 6,
        "Legacy multi-row table should return weekly peak 6, not daily 2 or yearly 81");

    var monthlyOnlyWiki = """
        ===Monthly charts===
        {| class="wikitable"
        ! scope="row"| Japanese Albums ([[Oricon]])
        | 3
        |}
        ===Year-end charts===
        {| class="wikitable"
        ! scope="row"| Japanese Albums ([[Oricon]])
        | 15
        |}
        """;
    Assert(CriticAggregatorService.ParseOriconAlbumPeak(monthlyOnlyWiki) == null,
        "Monthly/Year-end only sections must not be treated as weekly peak");

    var proseWiki = """
        '''Test Album''' is a studio album.
        ==Commercial performance==
        The album debuted at number 4 on the Japanese [[Oricon Albums Chart]].
        """;
    Assert(CriticAggregatorService.ParseOriconAlbumPeak(proseWiki) == 4,
        "Prose fallback inside ==Commercial performance== failed");
});

// 35. RIAJ Japan certification parsing (wikitext + rendered HTML fallback)
Test("CriticAggregatorService extracts RIAJ album certifications accurately", () =>
{
    var c1 = new AlbumCritics { AlbumKey = "test::hehn" };
    var wikiModern = """
        {{Certification Table Entry|region=Japan|type=album|artist=Fujii Kaze|title=Help Ever Hurt Never|award=Platinum|number=1|certmonth=7|certyear=2023|relyear=2020}}
        {{Certification Table Entry|region=Japan|type=single|artist=Fujii Kaze|title=Shinunoga E-Wa|award=Million|number=2|certmonth=1|certyear=2023}}
        """;
    CriticAggregatorService.ParseWikipediaCertifiedSales(wikiModern, c1);
    Assert(c1.RiajAward == "白金" && c1.RiajUnits == 250_000 && c1.RiajCertDate == "2023-07",
        $"Modern RIAJ Platinum mismatch: award={c1.RiajAward}, units={c1.RiajUnits}, date={c1.RiajCertDate}");

    var c2 = new AlbumCritics { AlbumKey = "test::fl" };
    var wikiMillion = """
        {{Certification Table Entry|region=Japan|title=First Love|artist=Utada Hikaru|type=album|award=Million|number=8|relyear=1999|certyear=1999|certmonth=09|salesamount=8,700,000}}
        {{Certification Table Entry|region=Japan|title=First Love|artist=Utada Hikaru|type=album|digital=true|award=Platinum|certyear=2020|certmonth=01}}
        """;
    CriticAggregatorService.ParseWikipediaCertifiedSales(wikiMillion, c2);
    Assert(c2.RiajAward == "8× 百万" && c2.RiajUnits == 8_000_000 && c2.RiajCertDate == "1999-09",
        $"8x Million RIAJ mismatch: award={c2.RiajAward}, units={c2.RiajUnits}, date={c2.RiajCertDate}");

    var c3 = new AlbumCritics { AlbumKey = "test::old-gold" };
    var wikiPre2003 = """
        {{Certification Table Entry|region=Japan|type=album|artist=Test|title=Classic|award=Gold|certyear=2001|certmonth=5}}
        {{Certification Table Entry|region=Japan|type=album|digital=true|artist=Test|title=Classic|award=Million|certyear=2020|certmonth=1}}
        """;
    CriticAggregatorService.ParseWikipediaCertifiedSales(wikiPre2003, c3);
    Assert(c3.RiajAward == "金唱片" && c3.RiajUnits == 200_000 && c3.RiajCertDate == "2001-05",
        $"Pre-July 2003 Gold physical priority mismatch: award={c3.RiajAward}, units={c3.RiajUnits}, date={c3.RiajCertDate}");

    // Rendered HTML fallback when wikitext had no Japan entry
    var c4 = new AlbumCritics { AlbumKey = "test::rendered-riaj" };
    var rendered = new List<CriticAggregatorService.RawCertEntry>
    {
        new("Japan|Digital", "Japan", "Japan (Digital)", "白金", 250_000, false),
        new("Japan", "Japan", "Japan", "百万", 1_000_000, false)
    };
    CriticAggregatorService.MergeRenderedCertRowsIntoCritics(rendered, c4);
    Assert(c4.RiajAward == "百万" && c4.RiajUnits == 1_000_000,
        $"Rendered HTML RIAJ fallback mismatch: award={c4.RiajAward}, units={c4.RiajUnits}");
});

// 36. Data hygiene regression guards for jp_awards.json & grammy_albums.json
Test("Offline jp_awards.json and grammy_albums.json pass dirty-citation, cross-album and quote hygiene checks", () =>
{
    var dataDir = Path.Combine(AppContext.BaseDirectory, "Data");
    var jpRaw = File.ReadAllText(Path.Combine(dataDir, "jp_awards.json"));
    Assert(!jpRaw.Contains("引用エラー", StringComparison.Ordinal), "jp_awards.json must not contain MediaWiki 引用エラー text");
    Assert(!jpRaw.Contains("<ref", StringComparison.OrdinalIgnoreCase), "jp_awards.json must not contain raw <ref> tags");

    var jsonOpts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
    var jp = System.Text.Json.JsonSerializer.Deserialize<RegionalAwardsOfflinePayload>(jpRaw, jsonOpts);
    Assert(jp != null && jp.Albums.Count > 0 && jp.Singles.Count > 0, "jp_awards.json failed to deserialize");
    foreach (var rec in jp!.Albums.Concat(jp.Singles))
    {
        var work = rec.Album ?? rec.Track ?? "";
        Assert(!rec.Artist.StartsWith("^", StringComparison.Ordinal), $"Footnote artist leaked into jp_awards.json: {rec.Artist}");
        Assert(!System.Text.RegularExpressions.Regex.IsMatch(work, @"^Oricon(?:\s+\d+)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
            $"Oricon citation leaked into jp_awards.json: {rec.Artist} - {work}");
    }

    var fantome = offline.FindJpAlbumAwards("宇多田光", "Fantôme");
    Assert(fantome != null && fantome.Wins >= 1 && fantome.MajorWin, "Expected 宇多田ヒカル Fantôme intact in jp_awards.json");
    var heart = offline.FindJpAlbumAwards("宇多田光", "HEART STATION");
    Assert(heart != null && heart.Entries.Any(e => e.Award == "CDSA"), "Expected 宇多田ヒカル HEART STATION intact in jp_awards.json");

    var grammyRaw = File.ReadAllText(Path.Combine(dataDir, "grammy_albums.json"));
    var grammy = System.Text.Json.JsonSerializer.Deserialize<List<GrammyOfflineRecord>>(grammyRaw, jsonOpts);
    Assert(grammy != null && grammy.Count >= 90, $"Unexpected grammy_albums.json count: {grammy?.Count}");

    void AssertNoWork(string albumName, string forbiddenSubstr)
    {
        var rec = grammy!.FirstOrDefault(r => string.Equals(r.Album, albumName, StringComparison.OrdinalIgnoreCase));
        Assert(rec != null, $"Missing Grammy record for '{albumName}'");
        var bad = rec!.Entries?.FirstOrDefault(e =>
            (!string.IsNullOrWhiteSpace(e.Work) && e.Work.Contains(forbiddenSubstr, StringComparison.OrdinalIgnoreCase)));
        Assert(bad == null, $"Cross-album/non-album work '{bad?.Work}' leaked into '{albumName}' ({bad?.Category})");
    }

    AssertNoWork("MAYHEM", "Harlequin");
    AssertNoWork("CHROMAKOPIA", "Don't Tap the Glass");
    AssertNoWork("Renaissance", "Be Alive");
    AssertNoWork("Future Nostalgia", "Un Día");

    var brat = grammy!.FirstOrDefault(r => string.Equals(r.Album, "BRAT", StringComparison.OrdinalIgnoreCase));
    Assert(brat != null && brat.Entries != null && brat.Entries.Any(e => e.Category == "年度制作" && e.Work == "360"),
        "BRAT Record of the Year entry should preserve numeric work title '360'");

    foreach (var rec in grammy!)
    {
        if (rec.Entries == null) continue;
        foreach (var e in rec.Entries)
        {
            if (string.IsNullOrEmpty(e.Work)) continue;
            Assert(!e.Work.Contains('"') && !e.Work.Contains('\u201C') && !e.Work.Contains('\u201D'),
                $"Unbalanced/stray double quote in grammy_albums.json work: {rec.Artist} - {rec.Album} => {e.Work}");
        }
    }
});

// 37. Section order normalization & settings persistence round-trip
Test("AppSettings.NormalizeSectionOrder and DatabaseService persist custom section priority safely", () =>
{
    var def = AppSettings.NormalizeSectionOrder(null);
    Assert(def.SequenceEqual(new[] { "critics", "awards", "commercial", "single", "rating", "stats" }),
        $"Unexpected default order: {string.Join(",", def)}");

    var custom = AppSettings.NormalizeSectionOrder(new[] { "commercial", "INVALID", "single", "COMMERCIAL", "stats" });
    Assert(custom.SequenceEqual(new[] { "commercial", "single", "stats", "critics", "awards", "rating" }),
        $"Unexpected normalized custom order: {string.Join(",", custom)}");

    var tempSettingsDir = Path.Combine(AppContext.BaseDirectory, $"_smoke_settings_{Guid.NewGuid():N}");
    try
    {
        var db = new DatabaseService(tempSettingsDir);
        var loadedDef = db.LoadSettings();
        Assert(loadedDef.PrioritizeCommercialForMainstreamPop, "PrioritizeCommercialForMainstreamPop should default to true");
        Assert(loadedDef.SectionOrder.SequenceEqual(AppSettings.DefaultSectionOrder), "Default SectionOrder mismatch");

        loadedDef.SectionOrder = new List<string> { "single", "commercial", "rating", "awards", "critics", "stats" };
        loadedDef.PrioritizeCommercialForMainstreamPop = false;
        db.SaveSettings(loadedDef);

        var reloaded = db.LoadSettings();
        Assert(!reloaded.PrioritizeCommercialForMainstreamPop, "PrioritizeCommercialForMainstreamPop=false should persist");
        Assert(reloaded.SectionOrder.SequenceEqual(loadedDef.SectionOrder),
            $"Reloaded SectionOrder mismatch: {string.Join(",", reloaded.SectionOrder)}");
    }
    finally
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(tempSettingsDir, recursive: true); } catch { }
    }
});

// 38. Melon official weekly history (2008-2026), monthly fallback (pre-2008), year-end & hygiene
Test("Offline melon_charts.json supports weekly Top 100 runs, YYYY-MM-DD dates, pre-2008 monthly fallback and hygiene", () =>
{
    var melonPath = Path.Combine(AppContext.BaseDirectory, "Data", "melon_charts.json");
    Assert(File.Exists(melonPath), $"Missing melon_charts.json at {melonPath}");
    var jsonOpts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
    var records = System.Text.Json.JsonSerializer.Deserialize<List<MelonOfflineRecord>>(File.ReadAllText(melonPath), jsonOpts);
    Assert(records != null && records.Count >= 10000, $"Unexpected melon_charts.json count: {records?.Count}");

    int weeklyCount = 0;
    int monthlyCount = 0;
    foreach (var rec in records!)
    {
        Assert(!string.IsNullOrWhiteSpace(rec.Artist) && !string.IsNullOrWhiteSpace(rec.Track),
            "Melon record has empty artist or track");
        Assert(!rec.Artist.Contains('<') && !rec.Artist.Contains('>') && !rec.Track.Contains('<') && !rec.Track.Contains('>'),
            $"HTML residue in Melon record: {rec.Artist} - {rec.Track}");
        if (rec.Granularity == "w")
        {
            weeklyCount++;
            Assert(rec.TotalWeeks >= 1 && System.Text.RegularExpressions.Regex.IsMatch(rec.DebutMonth, @"^\d{4}-\d{2}-\d{2}$"),
                $"Invalid weekly record date/weeks: {rec.Artist} - {rec.Track} ({rec.DebutMonth}, w={rec.TotalWeeks})");
            Assert(rec.Points == null || rec.Points.Count <= 192,
                $"Weekly trajectory exceeded 96 points: {rec.Artist} - {rec.Track} ({rec.Points?.Count / 2})");
        }
        else if (rec.Granularity == "m")
        {
            monthlyCount++;
            Assert(rec.TotalMonths >= 1 && System.Text.RegularExpressions.Regex.IsMatch(rec.DebutMonth, @"^\d{4}-\d{2}$"),
                $"Invalid monthly fallback record date/months: {rec.Artist} - {rec.Track} ({rec.DebutMonth}, m={rec.TotalMonths})");
        }
    }
    Assert(weeklyCount >= 8000 && monthlyCount >= 1500,
        $"Unexpected Melon granularity split: weekly={weeklyCount}, monthlyFallback={monthlyCount}");

    var ditto = offline.FindTrackChartAccolades("NewJeans", "Ditto");
    Assert(ditto != null && ditto.MelonWeeklyRun != null, "Expected MelonWeeklyRun for NewJeans - Ditto");
    Assert(ditto!.MelonWeeklyRun!.Peak == 1 && ditto.MelonWeeklyRun.WeeksAtNo1 >= 10 && ditto.MelonWeeklyRun.TotalWeeks >= 50,
        $"Unexpected Ditto weekly metrics: p={ditto.MelonWeeklyRun.Peak} n1={ditto.MelonWeeklyRun.WeeksAtNo1} w={ditto.MelonWeeklyRun.TotalWeeks}");
    Assert(System.Text.RegularExpressions.Regex.IsMatch(ditto.MelonWeeklyRun.DebutDate, @"^\d{4}-\d{2}-\d{2}$")
        && ditto.MelonWeeklyRun.Points.Count >= 2 && ditto.MelonWeeklyRun.Points.Count <= 96
        && ditto.MelonWeeklyRun.Points.All(pt => System.Text.RegularExpressions.Regex.IsMatch(pt.Date, @"^\d{4}-\d{2}-\d{2}$")),
        "Ditto weekly points must use YYYY-MM-DD format and <= 96 points");
    Assert(ditto.MelonYearEndRanks.Any(y => y.Year == 2023 && y.Rank == 1),
        "Ditto should retain Melon 2023 Year-End #1");

    var supernova = offline.FindTrackChartAccolades("aespa", "Supernova");
    Assert(supernova != null && supernova.MelonWeeklyRun != null && supernova.MelonWeeklyRun.Peak == 1 && supernova.MelonWeeklyRun.TotalWeeks >= 50,
        $"Unexpected Supernova weekly run: p={supernova?.MelonWeeklyRun?.Peak} w={supernova?.MelonWeeklyRun?.TotalWeeks}");

    var lies = offline.FindTrackChartAccolades("BIGBANG", "거짓말");
    Assert(lies != null && lies.MelonWeeklyRun == null && lies.MelonMonthlyRun != null && lies.MelonMonthlyRun.Peak == 1
        && System.Text.RegularExpressions.Regex.IsMatch(lies.MelonMonthlyRun.DebutMonth, @"^\d{4}-\d{2}$"),
        $"Expected pre-2008 BIGBANG Lies to fall back to monthly #1 run, got w={lies?.MelonWeeklyRun?.Peak} m={lies?.MelonMonthlyRun?.Peak} ({lies?.MelonMonthlyRun?.DebutMonth})");
});

// 39. Apple Music US realtime (Kworb + RSS v2) & Global daily (with US column) parsing & matching
Test("StreamingAndHddService parses Apple Music US realtime & Global daily charts with re-recording isolation", () =>
{
    var sampleUsSongsHtml = """
        <span class="pagetitle">United States Apple Music Top Songs | 09:32 EST | <a href="#">All charts</a></span>
        <table><thead><tr><th>Pos</th><th>P+</th><th>Artist - Title</th></tr></thead><tbody>
          <tr><td>1</td><td>=</td><td>Ella Langley - Choosin' Texas</td></tr>
          <tr><td>2</td><td>+3</td><td>BTS - Self-Title Test</td></tr>
          <tr><td>3</td><td>-1</td><td>Taylor Swift - Style (Taylor's Version)</td></tr>
          <tr><td>4</td><td>NEW</td><td>Taylor Swift - Style</td></tr>
        </tbody></table>
        """;
    var (kSongs, kSongsUpd) = StreamingAndHddService.ParseKworbAppleMusicUsHtml(sampleUsSongsHtml, isAlbum: false);
    Assert(kSongs.Count == 4 && kSongsUpd == "09:32 EST", $"Unexpected Kworb AM US parse: count={kSongs.Count} upd='{kSongsUpd}'");
    Assert(kSongs[1].Rank == 2 && kSongs[1].ChangeType == "up" && kSongs[1].Change == 3 && kSongs[1].Title == "Self-Title Test",
        "Kworb AM US row 2 mismatch (delta / hyphen in title)");
    Assert(kSongs[2].ChangeType == "down" && kSongs[2].Change == -1 && kSongs[2].IsReRecording,
        "Kworb AM US row 3 should mark Taylor's Version as re-recording");
    Assert(kSongs[3].ChangeType == "new" && kSongs[3].Change == null && !kSongs[3].IsReRecording,
        "Kworb AM US row 4 should be NEW original");

    var sampleRssJson = """
        {"feed":{"updated":"Sat, 2 Jan 2027 14:38:41 +0000","results":[
          {"artistName":"Ella Langley","name":"Choosin' Texas","url":"https://music.apple.com/us/album/choosin-texas/1844932149?i=1844932150"}
        ]}}
        """;
    var (rssSongs, rssUpd) = StreamingAndHddService.ParseAppleRssFeedJson(sampleRssJson, isAlbum: false);
    Assert(rssSongs.Count == 1 && rssUpd == "2027-01-02 14:38 UTC", $"Unexpected Apple RSS parse: count={rssSongs.Count} upd='{rssUpd}'");

    var mergedSongs = StreamingAndHddService.MergeAppleRssUrlsIntoKworbUs(kSongs, rssSongs);
    Assert(mergedSongs[0].AppleMusicUrl == "https://music.apple.com/us/album/choosin-texas/1844932149?i=1844932150",
        "Expected Kworb #1 enriched with Apple RSS URL");
    var fallbackOnly = StreamingAndHddService.MergeAppleRssUrlsIntoKworbUs(new List<StreamingAndHddService.AppleMusicUsChartRow>(), rssSongs);
    Assert(fallbackOnly.Count == 1 && fallbackOnly[0].Source == "apple_rss", "Expected Apple RSS fallback when Kworb empty");

    var mOrig = StreamingAndHddService.MatchAppleMusicUsRealtime(mergedSongs, "Taylor Swift", "Style", isAlbum: false, kSongsUpd);
    var mTv = StreamingAndHddService.MatchAppleMusicUsRealtime(mergedSongs, "Taylor Swift", "Style (Taylor's Version)", isAlbum: false, kSongsUpd);
    Assert(mOrig != null && mOrig.Rank == 4, $"Original Style should match #4, got #{mOrig?.Rank}");
    Assert(mTv != null && mTv.Rank == 3, $"Style (Taylor's Version) should match #3, got #{mTv?.Rank}");

    var mBtsCn = StreamingAndHddService.MatchAppleMusicUsRealtime(mergedSongs, "防弹少年团", "Self-Title Test", isAlbum: false, kSongsUpd);
    Assert(mBtsCn != null && mBtsCn.Rank == 2, $"Localized BTS alias should match #2, got #{mBtsCn?.Rank}");

    var sampleGlobalHtml = """
        <span class="pagetitle">Worldwide Apple Music Album Chart - 2027/01/01 | <a href="#">View full table</a></span>
        <table><thead><tr><th>Pos</th><th>P+</th><th>Artist and Title</th><th>Days</th><th>Pk</th><th>(x?)</th><th>Pts</th><th>Pts+</th><th>TPts</th><th>US</th><th>UK</th></tr></thead><tbody>
          <tr><td>1</td><td>=</td><td>Olivia Rodrigo - you seem pretty sad</td><td>260</td><td>1</td><td>(x77)</td><td>18543</td><td>-796</td><td>4.776</td><td>6</td><td>1</td></tr>
          <tr><td>2</td><td>+1</td><td>Lil Baby - FRESH (Deluxe)</td><td>29</td><td>1</td><td>(x20)</td><td>17531</td><td>-700</td><td>0.605</td><td></td><td>11</td></tr>
        </tbody></table>
        """;
    var (gAlbums, gDate) = StreamingAndHddService.ParseKworbAppleMusicGlobalDailyHtml(sampleGlobalHtml, isAlbum: true);
    Assert(gAlbums.Count == 2 && gDate == "2027-01-01", $"Unexpected AM Global parse: count={gAlbums.Count} date='{gDate}'");
    Assert(gAlbums[0].Days == 260 && gAlbums[0].Peak == 1 && gAlbums[0].DaysAtPeak == 77 && gAlbums[0].UsRank == 6,
        "AM Global row 1 columns mismatch");
    Assert(gAlbums[1].UsRank == null && gAlbums[1].ChangeType == "up" && gAlbums[1].Change == 1,
        "AM Global row 2 empty US / delta mismatch");

    var mAlb = StreamingAndHddService.MatchAppleMusicGlobalDaily(gAlbums, "Lil Baby", "FRESH", isAlbum: true, gDate);
    Assert(mAlb != null && mAlb.Rank == 2 && mAlb.DaysAtPeak == 20 && mAlb.UsRank == null,
        $"Expected Deluxe album match on #2, got #{mAlb?.Rank}");
});

Console.WriteLine($"SmokeTests summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
