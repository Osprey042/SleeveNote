using System.Text.Json.Serialization;

namespace AppleMusicCompanion.Models;

public sealed class NowPlayingState
{
    public bool IsConnected { get; set; }
    public bool IsPlaying { get; set; }
    public string Status { get; set; } = "Idle";
    public string TrackKey { get; set; } = string.Empty;
    public string AlbumKey { get; set; } = string.Empty;
    public string ArtistKey { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string RawAlbum { get; set; } = string.Empty;
    public int? ReleaseYear { get; set; }
    public string? Genre { get; set; }
    public int? AlbumTrackCount { get; set; }

    public string? ArtworkDataUrl { get; set; }
    public string? ArtworkRemoteUrl { get; set; }

    public double PositionSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public string? SourceAppId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class AlbumCritics
{
    public string AlbumKey { get; set; } = string.Empty;
    public string MatchedAlbumTitle { get; set; } = string.Empty;
    public string MatchedArtist { get; set; } = string.Empty;
    public int? ReleaseYear { get; set; }
    public string? PrimaryGenre { get; set; }
    public List<string> Subgenres { get; set; } = new();
    public string? WikipediaTitle { get; set; }
    public string? WikipediaUrl { get; set; }
    public string? AotyUrl { get; set; }
    public string? RymUrl { get; set; }

    // 1. Metacritic (0-100)
    public int? MetacriticScore { get; set; }
    public int? MetacriticReviewCount { get; set; }
    public bool MetacriticMustHear { get; set; }

    // 2. Rolling Stone 500 Greatest Albums (1-500)
    public int? Rs500Rank { get; set; }
    public string? Rs500Edition { get; set; }

    // 3. Pitchfork (0.0-10.0)
    public double? PitchforkScore { get; set; }
    public bool PitchforkBnm { get; set; }
    public bool PitchforkBnr { get; set; }

    // 4. Rolling Stone rating (0.0-5.0 stars)
    public double? RollingStoneScore { get; set; }

    // 5. Slant Magazine rating (0.0-5.0 stars)
    public double? SlantScore { get; set; }

    // 6. RYM, AOTY & MusicBrainz User Scores
    public double? RymScore { get; set; }
    public int? RymRank { get; set; }
    public int? RymRatingCount { get; set; }
    public int? AotyUserScore { get; set; }
    public int? AotyUserRatingCount { get; set; }
    public double? MusicBrainzScore { get; set; }
    public int? MusicBrainzVotes { get; set; }
    public string? MusicBrainzUrl { get; set; }

    // 7. MTC / AOTY Year-End & Decade Ranks
    public int? AotyYearEndRank { get; set; }
    public int? AotyYearEndYear { get; set; }
    public int? MtcYearEndRank { get; set; }
    public int? MtcYearEndYear { get; set; }
    public int? Aoty2010sRank { get; set; }
    public int? Aoty2010sPoints { get; set; }
    public int? Aoty2010sListsCount { get; set; }
    public int? Mtc2000sRank { get; set; }
    public int? Mtc2010sRank { get; set; }
    public int? Mtc2010sPoints { get; set; }
    public int? Mtc2010sListsCount { get; set; }
    public List<DecadeListEntry> Decade2010sLists { get; set; } = new();
    public List<YearEndEntry> YearEndLists { get; set; } = new();

    // 8. Billboard 200 Peak Position (1-200), Historical Trajectory & Year-End Ranks
    public int? Billboard200Peak { get; set; }
    public int? Billboard200WeeksAtNo1 { get; set; }
    public long? Bb200PeakWeekUnits { get; set; }
    public string? Bb200PeakWeekNote { get; set; }
    public Bb200ChartRun? Bb200Run { get; set; }
    public List<BbYearEndRankItem> Bb200YearEndRanks { get; set; } = new();

    // 8.1 Oricon Weekly Albums Chart & RIAJ Japan Certification
    public int? OriconPeak { get; set; }
    public int? OriconWeeksAtNo1 { get; set; }
    public long? OriconPeakWeeklySales { get; set; }
    public string? RiajAward { get; set; }
    public long? RiajUnits { get; set; }
    public string? RiajCertDate { get; set; }
    public bool IsJapaneseAlbum { get; set; }

    // 8.2 IFPI Official Global Album Year-End Ranks
    public List<IfpiAlbumRankEntry> IfpiAlbumRanks { get; set; } = new();

    // 8.5 ChartMasters (CSPC) Global Sales, Official RIAA & Wikipedia Certified Sales Fallback
    public long? CmCspcTotal { get; set; }
    public long? CmPureSales { get; set; }
    public string? CmUrl { get; set; }
    public string? RiaaAward { get; set; }
    public long? RiaaUnits { get; set; }
    public string? RiaaCertDate { get; set; }
    public string? RiaaUrl { get; set; }
    public long? CertifiedSalesUnits { get; set; }
    public int? CertifiedSalesRegions { get; set; }
    public string? CertifiedUsAward { get; set; }
    public long? UsReportedSales { get; set; }
    public List<RegionCertification> CertifiedSalesBreakdown { get; set; } = new();

    // 9. Grammy Awards
    public int? GrammyWins { get; set; }
    public int? GrammyNominations { get; set; }
    public int? GrammyCeremony { get; set; }
    public int? GrammyYear { get; set; }
    public bool GrammyAotyWin { get; set; }
    public bool GrammyAotyNom { get; set; }
    public List<string> GrammyHighlights { get; set; } = new();
    public List<GrammyEntry> GrammyEntries { get; set; } = new();

    // 9.5 Golden Melody Awards (台湾金曲奖)
    public int? GmaWins { get; set; }
    public int? GmaNominations { get; set; }
    public int? GmaCeremony { get; set; }
    public int? GmaYear { get; set; }
    public bool GmaAlbumOfYearWin { get; set; }
    public bool GmaMandarinAlbumWin { get; set; }
    public bool GmaBestAlbumNom { get; set; }
    public List<GmaEntry> GmaEntries { get; set; } = new();

    // 9.6 Korean Music Awards (KMA / MMA / MAMA / GDA)
    public int? KrAwardWins { get; set; }
    public int? KrAwardNominations { get; set; }
    public bool KrAwardMajorWin { get; set; }
    public List<RegionalAwardEntry> KrAwardEntries { get; set; } = new();

    // 9.7 Japanese Music Awards (CDSA / JRA / MAJ)
    public int? JpAwardWins { get; set; }
    public int? JpAwardNominations { get; set; }
    public bool JpAwardMajorWin { get; set; }
    public List<RegionalAwardEntry> JpAwardEntries { get; set; } = new();

    public DateTimeOffset FetchedAt { get; set; } = DateTimeOffset.UtcNow;
    public bool IsManualOverride { get; set; }
    public int CacheSchemaVersion { get; set; }
    public string? FetchStatus { get; set; }
}

public sealed class RegionCertification
{
    public string Region { get; set; } = string.Empty;
    public string Award { get; set; } = string.Empty;
    public long Units { get; set; }
}

public sealed class SpotifyStreamMetrics
{
    public string? ArtistId { get; set; }
    public string? TrackId { get; set; }
    public long? AlbumStreams { get; set; }
    public long? AlbumDaily { get; set; }
    public string? MatchedAlbumName { get; set; }
    public long? TrackStreams { get; set; }
    public long? TrackDaily { get; set; }
    public string? MatchedTrackName { get; set; }
    public string? KworbAlbumsUrl { get; set; }
    public string? KworbSongsUrl { get; set; }
}

public sealed class HddWeeklyMetrics
{
    public int Rank { get; set; }
    public int? LastWeek { get; set; }
    public long Activity { get; set; }
    public long? PureAlbums { get; set; }
    public long? Tea { get; set; }
    public long? Sea { get; set; }
    public string? ChangePct { get; set; }
    public string? ChartDate { get; set; }
}

public sealed class HddYtdMetrics
{
    public int Rank { get; set; }
    public long Activity { get; set; }
    public long? PureAlbums { get; set; }
    public long? AudioStreams { get; set; }
    public string? ChartDate { get; set; }
}

public sealed class MelonLiveRankMetrics
{
    public string ChartType { get; set; } = "TOP100"; // "TOP100", "HOT100", or "DAILY"
    public int Rank { get; set; }
    public string ChangeType { get; set; } = "static"; // "up", "down", "new", "static"
    public int? Change { get; set; }
    public string? ChartDate { get; set; } // "YYYY-MM-DD"
    public string? ChartTime { get; set; } // "HH:00"
    public string? SongId { get; set; }
    public string? SongUrl { get; set; }
    public string? MatchedTitle { get; set; }
    public string? MatchedArtist { get; set; }
}

public sealed class AppleMusicRealtimeRankMetrics
{
    public int Rank { get; set; }
    public string ChangeType { get; set; } = "static"; // "up", "down", "new", "static"
    public int? Change { get; set; }
    public string? UpdatedLabel { get; set; } // e.g. "09:32 EST" or "2027-01-02 14:38 UTC"
    public string? AppleMusicUrl { get; set; }
    public string? MatchedTitle { get; set; }
    public string? MatchedArtist { get; set; }
    public string Source { get; set; } = "kworb"; // "kworb" or "apple_rss"
}

public sealed class AppleMusicGlobalDailyMetrics
{
    public int Rank { get; set; }
    public string ChangeType { get; set; } = "static"; // "up", "down", "new", "static"
    public int? Change { get; set; }
    public int? UsRank { get; set; }
    public int Days { get; set; }
    public int Peak { get; set; }
    public int? DaysAtPeak { get; set; }
    public string? ChartDate { get; set; } // "YYYY-MM-DD"
    public string? MatchedTitle { get; set; }
    public string? MatchedArtist { get; set; }
}

public sealed class LiveCommercialMetrics
{
    public string AlbumKey { get; set; } = string.Empty;
    public string TrackKey { get; set; } = string.Empty;
    public SpotifyStreamMetrics? Spotify { get; set; }
    public HddWeeklyMetrics? HddWeekly { get; set; }
    public HddYtdMetrics? HddYtd { get; set; }
    public UkSinglesChartRun? UkSinglesRun { get; set; }
    public SpotifyDailyChartRun? SpotifyDailyRun { get; set; }
    public MelonLiveRankMetrics? MelonRealtime { get; set; }
    public MelonLiveRankMetrics? MelonDaily { get; set; }
    public AppleMusicRealtimeRankMetrics? AppleMusicUsSongRealtime { get; set; }
    public AppleMusicGlobalDailyMetrics? AppleMusicGlobalSongDaily { get; set; }
    public AppleMusicRealtimeRankMetrics? AppleMusicUsAlbumRealtime { get; set; }
    public AppleMusicGlobalDailyMetrics? AppleMusicGlobalAlbumDaily { get; set; }
}

public sealed class YearEndEntry
{
    public string Publication { get; set; } = string.Empty;
    public int Year { get; set; }
    public int Rank { get; set; }
}

public sealed class DecadeListEntry
{
    [JsonPropertyName("publication")]
    public string Publication { get; set; } = string.Empty;

    [JsonPropertyName("rank")]
    public int Rank { get; set; }
}

public sealed class Decade2010sListsOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("lists")]
    public List<DecadeListEntry> Lists { get; set; } = new();
}

public sealed class DisplayThresholds
{
    public int MinMetacritic { get; set; } = 75;
    public double MinPitchfork { get; set; } = 7.5;
    public double MinRollingStone { get; set; } = 3.5;
    public double MinSlant { get; set; } = 3.5;
    public double MinRym { get; set; } = 3.50;
    public int MinAotyUser { get; set; } = 75;
    public double MinMusicBrainz { get; set; } = 3.50;
    public int MaxYearEndRank { get; set; } = 50;
    public int MaxAoty2010sRank { get; set; } = 100;
    public int MaxBillboard200Peak { get; set; } = 20;
    public double MinCmSalesMillions { get; set; } = 0.5;
    public bool ShowRymScore { get; set; } = false;
    public bool ShowCertifiedSalesFallback { get; set; } = false;
    public bool ShowGrammyNominations { get; set; } = true;
    public bool ShowGmaNominations { get; set; } = true;
    public bool ShowEastAsianAwardNominations { get; set; } = true;
}

public sealed class AppSettings
{
    /// <summary>
    /// "right", "left", or "floating"
    /// </summary>
    public string DockSide { get; set; } = "right";

    /// <summary>
    /// "dark", "light", or "auto"
    /// </summary>
    public string Theme { get; set; } = "dark";

    public bool ShowHiddenByDefault { get; set; } = false;
    public bool AutoHideWhenAppleMusicClosed { get; set; } = true;
    public bool LaunchAtStartup { get; set; } = false;
    public bool UseBuiltInUserScoreEstimates { get; set; } = false;
    public bool UseVerifiedUserScoreSnapshot { get; set; } = true;
    public bool ShowAlbumGenres { get; set; } = true;
    public double PanelWidth { get; set; } = 368;
    public static readonly string[] DefaultSectionOrder =
    {
        "critics", "awards", "commercial", "single", "rating", "stats"
    };
    public List<string> SectionOrder { get; set; } = new(DefaultSectionOrder);
    public bool PrioritizeCommercialForMainstreamPop { get; set; } = true;
    public DisplayThresholds Thresholds { get; set; } = new();

    public static List<string> NormalizeSectionOrder(IEnumerable<string>? raw)
    {
        var valid = new HashSet<string>(DefaultSectionOrder, StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(DefaultSectionOrder.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (raw != null)
        {
            foreach (var item in raw)
            {
                var key = (item ?? string.Empty).Trim().ToLowerInvariant();
                if (valid.Contains(key) && seen.Add(key))
                    result.Add(key);
            }
        }
        foreach (var def in DefaultSectionOrder)
        {
            if (seen.Add(def))
                result.Add(def);
        }
        return result;
    }
}

public sealed class ListeningSnapshot
{
    public int TrackPlayCount { get; set; }
    public long TrackListenSeconds { get; set; }
    public string? TrackFirstPlayedAt { get; set; }
    public string? TrackLastPlayedAt { get; set; }

    public int AlbumPlayCount { get; set; }
    public long AlbumListenSeconds { get; set; }
    public int AlbumTracksHeard { get; set; }
    public int? AlbumTotalTracks { get; set; }

    public int ArtistPlayCount { get; set; }
    public long ArtistListenSeconds { get; set; }

    public long TodayListenSeconds { get; set; }
    public long TotalListenSeconds { get; set; }
}

public sealed class UserRatingEntry
{
    public string TargetType { get; set; } = "album"; // "album" or "track"
    public string TargetKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public double? Score { get; set; } // 0.0 - 10.0
    public string Note { get; set; } = string.Empty;
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class TrackArchiveItem
{
    public string TrackKey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public int PlayCount { get; set; }
    public long ListenSeconds { get; set; }
    public double? UserScore { get; set; }
    public string? UserNote { get; set; }
    public string LastPlayedAt { get; set; } = string.Empty;
}

public sealed class AlbumArchiveItem
{
    public string AlbumKey { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public int PlayCount { get; set; }
    public long ListenSeconds { get; set; }
    public double? UserScore { get; set; }
    public string? UserNote { get; set; }
    public string UpdatedAt { get; set; } = string.Empty;
}

public sealed class ArchivePayload
{
    public long TotalListenSeconds { get; set; }
    public long TodayListenSeconds { get; set; }
    public long WeekListenSeconds { get; set; }
    public int TotalPlays { get; set; }
    public int UniqueTracksCount { get; set; }
    public int RatedAlbumsCount { get; set; }
    public int RatedTracksCount { get; set; }

    public List<TrackArchiveItem> TopTracks { get; set; } = new();
    public List<AlbumArchiveItem> TopAlbums { get; set; } = new();
    public List<AlbumArchiveItem> RatedAlbums { get; set; } = new();
    public List<TrackArchiveItem> RatedTracks { get; set; } = new();
}

public sealed class Rs500Entry
{
    [JsonPropertyName("rank")]
    public int Rank { get; set; }

    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("edition")]
    public string Edition { get; set; } = "2023";
}

public sealed class YearEndOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("aotyRank")]
    public int? AotyRank { get; set; }

    [JsonPropertyName("mtcRank")]
    public int? MtcRank { get; set; }

    [JsonPropertyName("lists")]
    public List<YearEndEntry> Lists { get; set; } = new();
}

public sealed class UserScoreOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("rym")]
    public double? Rym { get; set; }

    [JsonPropertyName("rymRank")]
    public int? RymRank { get; set; }

    [JsonPropertyName("rymCount")]
    public int? RymCount { get; set; }

    [JsonPropertyName("aoty")]
    public int? Aoty { get; set; }

    [JsonPropertyName("aotyCount")]
    public int? AotyCount { get; set; }

    [JsonPropertyName("aotyUrl")]
    public string? AotyUrl { get; set; }

    [JsonPropertyName("genres")]
    public List<string>? Genres { get; set; }
}

public sealed class GrammyOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("wins")]
    public int Wins { get; set; }

    [JsonPropertyName("noms")]
    public int Noms { get; set; }

    [JsonPropertyName("aotyWin")]
    public bool AotyWin { get; set; }

    [JsonPropertyName("aotyNom")]
    public bool AotyNom { get; set; }

    [JsonPropertyName("highlights")]
    public List<string> Highlights { get; set; } = new();

    [JsonPropertyName("ceremony")]
    public int? Ceremony { get; set; }

    [JsonPropertyName("year")]
    public int? Year { get; set; }

    [JsonPropertyName("entries")]
    public List<GrammyEntry>? Entries { get; set; }
}

public sealed class GrammyEntry
{
    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("work")]
    public string? Work { get; set; }

    [JsonPropertyName("won")]
    public bool Won { get; set; }
}

public sealed class GmaOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("ceremony")]
    public int Ceremony { get; set; }

    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("wins")]
    public int Wins { get; set; }

    [JsonPropertyName("noms")]
    public int Noms { get; set; }

    [JsonPropertyName("albumOfYearWin")]
    public bool AlbumOfYearWin { get; set; }

    [JsonPropertyName("mandarinAlbumWin")]
    public bool MandarinAlbumWin { get; set; }

    [JsonPropertyName("bestAlbumNom")]
    public bool BestAlbumNom { get; set; }

    [JsonPropertyName("entries")]
    public List<GmaEntry> Entries { get; set; } = new();
}

public sealed class GmaEntry
{
    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("work")]
    public string? Work { get; set; }

    [JsonPropertyName("recipient")]
    public string? Recipient { get; set; }

    [JsonPropertyName("won")]
    public bool Won { get; set; }
}

public sealed class DecadeRankRecord
{
    [JsonPropertyName("rank")]
    public int Rank { get; set; }

    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("points")]
    public int? Points { get; set; }

    [JsonPropertyName("firstPlaces")]
    public int? FirstPlaces { get; set; }

    [JsonPropertyName("listsCount")]
    public int? ListsCount { get; set; }

    [JsonPropertyName("genre")]
    public string? Genre { get; set; }

    [JsonPropertyName("blurb")]
    public string? Blurb { get; set; }
}

public sealed class Bb200Point
{
    public string Date { get; set; } = string.Empty;
    public int Rank { get; set; }
}

public sealed class Bb200ChartRun
{
    public int Peak { get; set; }
    public int DebutRank { get; set; }
    public string DebutDate { get; set; } = string.Empty;
    public string LastDate { get; set; } = string.Empty;
    public int TotalWeeks { get; set; }
    public int WeeksAtNo1 { get; set; }
    public int WeeksInTop10 { get; set; }
    public List<Bb200Point> Points { get; set; } = new();
}

public sealed class Bb200OfflineRecord
{
    [JsonPropertyName("a")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("b")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("p")]
    public int Peak { get; set; }

    [JsonPropertyName("d")]
    public int DebutRank { get; set; }

    [JsonPropertyName("s")]
    public string DebutDate { get; set; } = string.Empty;

    [JsonPropertyName("e")]
    public string LastDate { get; set; } = string.Empty;

    [JsonPropertyName("w")]
    public int TotalWeeks { get; set; }

    [JsonPropertyName("n1")]
    public int WeeksAtNo1 { get; set; }

    [JsonPropertyName("t10")]
    public int WeeksInTop10 { get; set; }

    [JsonPropertyName("pt")]
    public List<int> Points { get; set; } = new();
}

public sealed class CmSalesOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("cspcEas")]
    public long? CspcEas { get; set; }

    [JsonPropertyName("pureSales")]
    public long? PureSales { get; set; }

    [JsonPropertyName("sourceUrl")]
    public string? SourceUrl { get; set; }
}

public sealed class AotyCustomOverrides
{
    public List<DecadeRankRecord> Decade2010s { get; set; } = new();
    public Dictionary<int, List<DecadeRankRecord>> YearEndByYear { get; set; } = new();
    public List<UserScoreOfflineRecord> CustomUserScores { get; set; } = new();
    public List<CmSalesOfflineRecord> CustomCmSales { get; set; } = new();
}

public sealed class BbYearEndRankItem
{
    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("rank")]
    public int Rank { get; set; }
}

public sealed class Bb200YearEndOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("ranks")]
    public List<BbYearEndRankItem> Ranks { get; set; } = new();
}

public sealed class Hot100YearEndOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("track")]
    public string Track { get; set; } = string.Empty;

    [JsonPropertyName("ranks")]
    public List<BbYearEndRankItem> Ranks { get; set; } = new();
}

public sealed class IfpiAlbumRankEntry
{
    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("rank")]
    public int Rank { get; set; }

    [JsonPropertyName("chart")]
    public string Chart { get; set; } = "global_album";

    [JsonPropertyName("units")]
    public string? Units { get; set; }
}

public sealed class IfpiAlbumOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("entries")]
    public List<IfpiAlbumRankEntry> Entries { get; set; } = new();
}

public sealed class IfpiSingleRankEntry
{
    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("rank")]
    public int Rank { get; set; }

    [JsonPropertyName("units")]
    public string? Units { get; set; }
}

public sealed class IfpiSingleOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("track")]
    public string Track { get; set; } = string.Empty;

    [JsonPropertyName("entries")]
    public List<IfpiSingleRankEntry> Entries { get; set; } = new();
}

public sealed class IfpiChartsOfflinePayload
{
    [JsonPropertyName("albums")]
    public List<IfpiAlbumOfflineRecord> Albums { get; set; } = new();

    [JsonPropertyName("singles")]
    public List<IfpiSingleOfflineRecord> Singles { get; set; } = new();
}

public sealed class RiaaAlbumOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("album")]
    public string Album { get; set; } = string.Empty;

    [JsonPropertyName("award")]
    public string Award { get; set; } = string.Empty;

    [JsonPropertyName("units")]
    public long Units { get; set; }

    [JsonPropertyName("date")]
    public string? Date { get; set; }
}

public sealed class Hot100RunOfflineRecord
{
    [JsonPropertyName("a")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("t")]
    public string Track { get; set; } = string.Empty;

    [JsonPropertyName("p")]
    public int Peak { get; set; }

    [JsonPropertyName("d")]
    public int DebutRank { get; set; }

    [JsonPropertyName("s")]
    public string DebutDate { get; set; } = string.Empty;

    [JsonPropertyName("e")]
    public string LastDate { get; set; } = string.Empty;

    [JsonPropertyName("w")]
    public int TotalWeeks { get; set; }

    [JsonPropertyName("n1")]
    public int WeeksAtNo1 { get; set; }

    [JsonPropertyName("t10")]
    public int WeeksInTop10 { get; set; }

    [JsonPropertyName("pt")]
    public List<int> Points { get; set; } = new();
}

public sealed class SpotifyDailyOfflineRecord
{
    [JsonPropertyName("a")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("t")]
    public string Track { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string TrackId { get; set; } = string.Empty;

    [JsonPropertyName("p")]
    public int Peak { get; set; }

    [JsonPropertyName("px")]
    public int DaysAtPeak { get; set; }

    [JsonPropertyName("d")]
    public int TotalDays { get; set; }

    [JsonPropertyName("t10")]
    public int Top10Days { get; set; }

    [JsonPropertyName("ps")]
    public long PeakStreams { get; set; }

    [JsonPropertyName("ts")]
    public long TotalChartStreams { get; set; }
}

public sealed class SpotifyDailySummary
{
    public string TrackId { get; set; } = string.Empty;
    public int Peak { get; set; }
    public int DaysAtPeak { get; set; }
    public int TotalDays { get; set; }
    public int Top10Days { get; set; }
    public long PeakStreams { get; set; }
    public long TotalChartStreams { get; set; }
    public string? KworbTrackUrl { get; set; }
}

public sealed class SpotifyDailyPoint
{
    public string Date { get; set; } = string.Empty;
    public int Rank { get; set; }
    public long Streams { get; set; }
}

public sealed class SpotifyDailyChartRun
{
    public string TrackId { get; set; } = string.Empty;
    public int Peak { get; set; }
    public int DaysAtPeak { get; set; }
    public int TotalDays { get; set; }
    public int TotalWeeks { get; set; }
    public int Top10Days { get; set; }
    public long PeakStreams { get; set; }
    public int DebutRank { get; set; }
    public string DebutDate { get; set; } = string.Empty;
    public string LastDate { get; set; } = string.Empty;
    public string Granularity { get; set; } = "daily"; // "daily" or "weekly"
    public string? KworbTrackUrl { get; set; }
    public List<SpotifyDailyPoint> Points { get; set; } = new();
}

public sealed class UkSinglesChartRun
{
    public int Peak { get; set; }
    public int DebutRank { get; set; }
    public string DebutDate { get; set; } = string.Empty;
    public string LastDate { get; set; } = string.Empty;
    public int TotalWeeks { get; set; }
    public int WeeksAtNo1 { get; set; }
    public int WeeksInTop10 { get; set; }
    public string? SourceUrl { get; set; }
    public List<Bb200Point> Points { get; set; } = new();
}

public sealed class MelonOfflineRecord
{
    [JsonPropertyName("a")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("t")]
    public string Track { get; set; } = string.Empty;

    [JsonPropertyName("id")]
    public string? SongId { get; set; }

    [JsonPropertyName("g")]
    public string? Granularity { get; set; } // "w" (weekly) or "m" (monthly fallback)

    [JsonPropertyName("p")]
    public int Peak { get; set; }

    [JsonPropertyName("d")]
    public int DebutRank { get; set; }

    [JsonPropertyName("s")]
    public string DebutMonth { get; set; } = string.Empty; // "YYYY-MM-DD" for weekly, "YYYY-MM" for monthly

    [JsonPropertyName("e")]
    public string LastMonth { get; set; } = string.Empty;

    [JsonPropertyName("w")]
    public int TotalWeeks { get; set; }

    [JsonPropertyName("m")]
    public int TotalMonths { get; set; }

    [JsonPropertyName("n1")]
    public int MonthsAtNo1 { get; set; }

    [JsonPropertyName("t10")]
    public int MonthsInTop10 { get; set; }

    [JsonPropertyName("pt")]
    public List<int>? Points { get; set; }

    [JsonPropertyName("ye")]
    public List<BbYearEndRankItem>? YearEndRanks { get; set; }
}

public sealed class MelonWeeklyChartRun
{
    public string? SongId { get; set; }
    public int Peak { get; set; }
    public int DebutRank { get; set; }
    public string DebutDate { get; set; } = string.Empty;
    public string LastDate { get; set; } = string.Empty;
    public int TotalWeeks { get; set; }
    public int WeeksAtNo1 { get; set; }
    public int WeeksInTop10 { get; set; }
    public List<Bb200Point> Points { get; set; } = new();
}

public sealed class MelonMonthlyChartRun
{
    public string? SongId { get; set; }
    public int Peak { get; set; }
    public int DebutRank { get; set; }
    public string DebutMonth { get; set; } = string.Empty;
    public string LastMonth { get; set; } = string.Empty;
    public int TotalMonths { get; set; }
    public int MonthsAtNo1 { get; set; }
    public int MonthsInTop10 { get; set; }
    public List<Bb200Point> Points { get; set; } = new();
}

public sealed class OriconNo1OfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("artistAliases")]
    public List<string>? ArtistAliases { get; set; }

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("titleAliases")]
    public List<string>? TitleAliases { get; set; }

    [JsonPropertyName("weeks")]
    public int WeeksAtNo1 { get; set; }

    [JsonPropertyName("peakSales")]
    public long? PeakWeeklySales { get; set; }

    [JsonPropertyName("firstDate")]
    public string? FirstDate { get; set; }
}

public sealed class OriconChartsOfflinePayload
{
    [JsonPropertyName("albums")]
    public List<OriconNo1OfflineRecord> Albums { get; set; } = new();

    [JsonPropertyName("singles")]
    public List<OriconNo1OfflineRecord> Singles { get; set; } = new();
}

public sealed class OriconSingleNo1Summary
{
    public int WeeksAtNo1 { get; set; }
    public long? PeakWeeklySales { get; set; }
    public string? FirstDate { get; set; }
}

public sealed class TrackChartAccolades
{
    public Bb200ChartRun? Hot100Run { get; set; }
    public SpotifyDailySummary? SpotifyDaily { get; set; }
    public List<BbYearEndRankItem> Hot100YearEndRanks { get; set; } = new();
    public List<IfpiSingleRankEntry> IfpiSingleRanks { get; set; } = new();
    public MelonWeeklyChartRun? MelonWeeklyRun { get; set; }
    public MelonMonthlyChartRun? MelonMonthlyRun { get; set; }
    public List<BbYearEndRankItem> MelonYearEndRanks { get; set; } = new();
    public Bb200ChartRun? BbJapanRun { get; set; }
    public List<BbYearEndRankItem> BbJapanYearEndRanks { get; set; } = new();
    public OriconSingleNo1Summary? OriconSingleNo1 { get; set; }
    public bool IsKoreanTrack { get; set; }
    public bool IsJapaneseTrack { get; set; }
    public List<RegionalAwardEntry> KrSingleAwards { get; set; } = new();
    public List<RegionalAwardEntry> JpSingleAwards { get; set; } = new();
}

public sealed class RegionalAwardEntry
{
    [JsonPropertyName("award")]
    public string Award { get; set; } = string.Empty;

    [JsonPropertyName("ceremony")]
    public int Ceremony { get; set; }

    [JsonPropertyName("year")]
    public int Year { get; set; }

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("won")]
    public bool Won { get; set; }

    [JsonPropertyName("major")]
    public bool Major { get; set; }
}

public sealed class RegionalAwardOfflineRecord
{
    [JsonPropertyName("artist")]
    public string Artist { get; set; } = string.Empty;

    [JsonPropertyName("artistAliases")]
    public List<string>? ArtistAliases { get; set; }

    [JsonPropertyName("album")]
    public string? Album { get; set; }

    [JsonPropertyName("track")]
    public string? Track { get; set; }

    [JsonPropertyName("titleAliases")]
    public List<string>? TitleAliases { get; set; }

    [JsonPropertyName("wins")]
    public int Wins { get; set; }

    [JsonPropertyName("noms")]
    public int Noms { get; set; }

    [JsonPropertyName("majorWin")]
    public bool MajorWin { get; set; }

    [JsonPropertyName("entries")]
    public List<RegionalAwardEntry> Entries { get; set; } = new();
}

public sealed class RegionalAwardsOfflinePayload
{
    [JsonPropertyName("albums")]
    public List<RegionalAwardOfflineRecord> Albums { get; set; } = new();

    [JsonPropertyName("singles")]
    public List<RegionalAwardOfflineRecord> Singles { get; set; } = new();
}
