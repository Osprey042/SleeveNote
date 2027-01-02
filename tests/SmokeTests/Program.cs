using System.IO;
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

Console.WriteLine($"SmokeTests summary: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;
