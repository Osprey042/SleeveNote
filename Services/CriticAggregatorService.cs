using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using AppleMusicCompanion.Models;

namespace AppleMusicCompanion.Services;

public sealed partial class CriticAggregatorService : IDisposable
{
    private readonly DatabaseService _db;
    private readonly OfflineRankingsService _offline;
    private readonly HttpClient _http;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<RiaaAlbumOfflineRecord>> _liveRiaaCache = new(StringComparer.Ordinal);

    public const int CurrentCacheSchemaVersion = 31;

    private static readonly SemaphoreSlim MbRateGate = new(1, 1);
    private static DateTime _lastMbRequestUtc = DateTime.MinValue;
    private static readonly SemaphoreSlim WikiRateGate = new(1, 1);
    private static DateTime _lastWikiRequestUtc = DateTime.MinValue;

    public sealed record MusicBrainzResult(double? Score, int? Votes, string? Url, List<string> Genres);

    private static readonly Dictionary<string, int> PublicationOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Pitchfork"] = 1,
        ["Rolling Stone"] = 2,
        ["NPR Music"] = 3,
        ["The Guardian"] = 4,
        ["NME"] = 5,
        ["Slant Magazine"] = 6,
        ["Stereogum"] = 7,
        ["Billboard"] = 8,
        ["SPIN"] = 9,
        ["Consequence"] = 10,
        ["Paste"] = 11,
        ["Uncut"] = 12,
        ["Mojo"] = 13,
        ["The Quietus"] = 14,
        ["The Wire"] = 15,
        ["PopMatters"] = 16,
        ["The A.V. Club"] = 17,
        ["The Independent"] = 18,
        ["The Times"] = 19,
        ["Entertainment Weekly"] = 20,
        ["UPROXX Critics Poll"] = 21,
        ["UPROXX"] = 22,
        ["The FADER"] = 23,
        ["Complex"] = 24,
        ["Rough Trade"] = 25,
        ["BrooklynVegan"] = 26,
        ["Crack Magazine"] = 27,
        ["Clash"] = 28,
        ["Exclaim!"] = 29,
        ["Under the Radar"] = 30,
        ["The Line of Best Fit"] = 31,
        ["Resident Advisor"] = 32,
        ["Decibel"] = 33,
        ["The Ringer"] = 34,
        ["Dazed"] = 35,
        ["musicOMH"] = 36,
        ["DIY"] = 37,
        ["Dork"] = 38,
        ["Loud and Quiet"] = 39,
        ["Gorilla vs. Bear"] = 40,
        ["Treble"] = 41,
        ["Beats Per Minute"] = 42,
        ["The Skinny"] = 43,
        ["Les Inrocks"] = 44,
        ["Robert Christgau"] = 45,
        ["Anthony Fantano"] = 46
    };

    private static int GetPubOrder(string pub) => PublicationOrder.TryGetValue(pub, out var o) ? o : 99;

    private static void NormalizeAndSortYearEndLists(AlbumCritics critics)
    {
        if (critics.YearEndLists == null || critics.YearEndLists.Count == 0) return;
        critics.YearEndLists = critics.YearEndLists
            .GroupBy(x => $"{x.Publication.ToLowerInvariant()}|{x.Year}")
            .Select(g => g.OrderBy(x => x.Rank).First())
            .OrderBy(x => x.Rank)
            .ThenBy(x => GetPubOrder(x.Publication))
            .ThenByDescending(x => x.Year)
            .Take(48)
            .ToList();
    }

    public CriticAggregatorService(DatabaseService db, OfflineRankingsService offline)
    {
        _db = db;
        _offline = offline;

        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(AppLogger.HttpUserAgent);
    }

    public async Task<(NowPlayingState EnrichedState, AlbumCritics Critics)> FetchForTrackAsync(
        NowPlayingState state,
        bool forceRefresh = false,
        string? manualQuery = null,
        bool allowBuiltInUserScoreEstimates = false,
        CancellationToken ct = default)
    {
        var enriched = new NowPlayingState
        {
            IsConnected = state.IsConnected,
            IsPlaying = state.IsPlaying,
            Status = state.Status,
            TrackKey = state.TrackKey,
            AlbumKey = state.AlbumKey,
            ArtistKey = state.ArtistKey,
            Title = state.Title,
            Artist = state.Artist,
            Album = state.Album,
            RawAlbum = state.RawAlbum,
            ReleaseYear = state.ReleaseYear,
            Genre = state.Genre,
            AlbumTrackCount = state.AlbumTrackCount,
            ArtworkDataUrl = state.ArtworkDataUrl,
            ArtworkRemoteUrl = state.ArtworkRemoteUrl,
            PositionSeconds = state.PositionSeconds,
            DurationSeconds = state.DurationSeconds,
            SourceAppId = state.SourceAppId,
            UpdatedAt = state.UpdatedAt
        };

        // 1. Enrich missing metadata from iTunes Search API (strict album matching so reissues don't corrupt unrelated albums)
        var itunesInfo = await QueryItunesAsync(enriched.Artist, enriched.Album, enriched.Title, ct);
        if (itunesInfo != null)
        {
            if (string.IsNullOrWhiteSpace(enriched.Album) && !string.IsNullOrWhiteSpace(itunesInfo.CleanAlbum))
            {
                enriched.Album = itunesInfo.CleanAlbum;
                enriched.AlbumKey = MetadataCleaner.BuildAlbumKey(enriched.Artist, enriched.Album);
            }
            enriched.ReleaseYear ??= itunesInfo.ReleaseYear;
            enriched.Genre ??= itunesInfo.Genre;
            enriched.AlbumTrackCount ??= itunesInfo.TrackCount;
            enriched.ArtworkRemoteUrl ??= itunesInfo.ArtworkUrl;

            if (string.IsNullOrWhiteSpace(enriched.ArtworkDataUrl) && !string.IsNullOrWhiteSpace(enriched.ArtworkRemoteUrl))
            {
                enriched.ArtworkDataUrl = await DownloadImageAsDataUrlAsync(enriched.ArtworkRemoteUrl, ct);
            }

            if (!string.IsNullOrWhiteSpace(enriched.AlbumKey) && enriched.AlbumTrackCount.HasValue)
            {
                _db.UpdateAlbumTrackTotal(enriched.AlbumKey, enriched.AlbumTrackCount.Value);
            }
        }

        var albumKey = enriched.AlbumKey;
        if (string.IsNullOrWhiteSpace(albumKey))
        {
            return (enriched, new AlbumCritics
            {
                MatchedAlbumTitle = enriched.Title,
                MatchedArtist = enriched.Artist,
                FetchStatus = "no_album"
            });
        }

        // 2. Check cache unless forcing refresh, manual rematch, or outdated parser schema
        AlbumCritics? existingManual = null;
        if (!forceRefresh && string.IsNullOrWhiteSpace(manualQuery))
        {
            var cached = _db.GetCachedCritics(albumKey);
            if (cached != null && cached.CacheSchemaVersion >= CurrentCacheSchemaVersion)
            {
                ApplyOfflineRankings(cached, enriched.Artist, enriched.Album, cached.WikipediaTitle, allowBuiltInUserScoreEstimates);
                if (!cached.IsManualOverride && string.IsNullOrWhiteSpace(cached.PrimaryGenre) && !string.IsNullOrWhiteSpace(enriched.Genre))
                {
                    var (resolvedPrimary, resolvedSubs) = ResolveGenreHierarchy(enriched.Genre, cached.Subgenres, null);
                    cached.PrimaryGenre = resolvedPrimary;
                    cached.Subgenres = resolvedSubs;
                }
                if (cached.ReleaseYear.HasValue) enriched.ReleaseYear = cached.ReleaseYear;
                return (enriched, cached);
            }
            if (cached != null && cached.IsManualOverride)
            {
                existingManual = cached;
            }
        }

        var globalArtist = OfflineRankingsService.ResolvePreferredGlobalArtistName(enriched.Artist);
        var critics = new AlbumCritics
        {
            AlbumKey = albumKey,
            MatchedAlbumTitle = enriched.Album,
            MatchedArtist = MetadataCleaner.ExtractPrimaryArtist(globalArtist),
            ReleaseYear = enriched.ReleaseYear,
            FetchedAt = DateTimeOffset.UtcNow,
            IsManualOverride = !string.IsNullOrWhiteSpace(manualQuery),
            CacheSchemaVersion = CurrentCacheSchemaVersion,
            FetchStatus = "ok"
        };

        // 3. Query Wikipedia & official MusicBrainz API concurrently (without cross-thread mutation of critics)
        var wikiTask = Task.Run(async () =>
        {
            try
            {
                await EnrichFromWikipediaAsync(critics, manualQuery ?? existingManual?.WikipediaTitle, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                critics.FetchStatus = "network_error";
                AppLogger.Warn("Wikipedia", $"Fetch failed for '{critics.MatchedArtist} - {critics.MatchedAlbumTitle}': {ex.Message}");
            }
        }, ct);

        using var mbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        mbCts.CancelAfter(7500);
        var mbTask = QueryMusicBrainzSafelyAsync(critics.MatchedArtist, critics.MatchedAlbumTitle, mbCts.Token, ct);

        // Live RIAA fallback only when offline RIAA snapshot does not already contain this album
        var offlineRiaaPrecheck = _offline.FindRiaaAlbum(critics.MatchedArtist, critics.MatchedAlbumTitle);
        Task<RiaaAlbumOfflineRecord?> riaaTask = offlineRiaaPrecheck != null
            ? Task.FromResult<RiaaAlbumOfflineRecord?>(offlineRiaaPrecheck)
            : QueryRiaaAlbumSafelyAsync(critics.MatchedArtist, critics.MatchedAlbumTitle, ct);

        await Task.WhenAll(wikiTask, mbTask, riaaTask);

        var mbResult = mbTask.Result;
        if (mbResult != null)
        {
            critics.MusicBrainzScore = mbResult.Score;
            critics.MusicBrainzVotes = mbResult.Votes;
            critics.MusicBrainzUrl = mbResult.Url;
        }

        var riaaResult = riaaTask.Result;
        if (riaaResult != null && riaaResult.Units > 0)
        {
            ApplyRiaaRecord(critics, riaaResult);
        }

        // 4. Apply calibrated offline rankings (using both Apple Music album title AND resolved Wikipedia title)
        ApplyOfflineRankings(critics, critics.MatchedArtist, critics.MatchedAlbumTitle, critics.WikipediaTitle, allowBuiltInUserScoreEstimates);

        // 4.5 Resolve normalized PrimaryGenre + Subgenres (iTunes primary + Wikipedia Infobox + RYM/AOTY snapshot + MusicBrainz + offline fallback)
        var snapshotUs = _offline.FindUserScores(critics.MatchedArtist, critics.MatchedAlbumTitle, allowBuiltInUserScoreEstimates)
            ?? (!string.IsNullOrWhiteSpace(critics.WikipediaTitle)
                ? _offline.FindUserScores(critics.MatchedArtist, MetadataCleaner.StripWikipediaDisambiguation(critics.WikipediaTitle) ?? string.Empty, allowBuiltInUserScoreEstimates)
                : null);
        var rawGenresForMerge = critics.Subgenres.Count > 0
            ? critics.Subgenres
            : (snapshotUs?.Genres is { Count: > 0 } ? snapshotUs.Genres : (mbResult?.Genres ?? new List<string>()));
        string? offlineGenre = _offline.FindMtc2000s(critics.MatchedArtist, critics.MatchedAlbumTitle)?.Genre
            ?? (!string.IsNullOrWhiteSpace(critics.WikipediaTitle)
                ? _offline.FindMtc2000s(critics.MatchedArtist, MetadataCleaner.StripWikipediaDisambiguation(critics.WikipediaTitle) ?? string.Empty)?.Genre
                : null);
        var (primaryGenre, subgenres) = ResolveGenreHierarchy(enriched.Genre, rawGenresForMerge, offlineGenre);
        critics.PrimaryGenre = primaryGenre;
        critics.Subgenres = subgenres;
        UpdateJapaneseAlbumFlag(critics, critics.MatchedArtist, critics.MatchedAlbumTitle);

        // 4.8 Non-destructive merge when upgrading a stale IsManualOverride entry to CurrentCacheSchemaVersion
        if (existingManual != null)
        {
            MergeManualOverrideOntoFresh(existingManual, critics);
        }

        // Prefer authoritative Wikipedia/offline original release year over iTunes reissue year
        if (critics.ReleaseYear.HasValue)
        {
            enriched.ReleaseYear = critics.ReleaseYear;
        }

        // 5. Deduplicate and sort year-end list entries
        NormalizeAndSortYearEndLists(critics);

        // Avoid poisoning SQLite cache with transient network failures unless preserving a manual override
        if (!string.Equals(critics.FetchStatus, "network_error", StringComparison.OrdinalIgnoreCase) || existingManual != null)
        {
            _db.SaveCachedCritics(critics);
        }
        return (enriched, critics);
    }

    internal static void MergeManualOverrideOntoFresh(AlbumCritics manual, AlbumCritics fresh)
    {
        if (manual.MetacriticScore.HasValue) fresh.MetacriticScore = manual.MetacriticScore;
        if (manual.MetacriticMustHear) fresh.MetacriticMustHear = true;
        if (manual.PitchforkScore.HasValue) fresh.PitchforkScore = manual.PitchforkScore;
        if (manual.PitchforkBnm) fresh.PitchforkBnm = true;
        if (manual.RollingStoneScore.HasValue) fresh.RollingStoneScore = manual.RollingStoneScore;
        if (manual.SlantScore.HasValue) fresh.SlantScore = manual.SlantScore;
        if (manual.RymScore.HasValue) fresh.RymScore = manual.RymScore;
        if (manual.RymRank.HasValue) fresh.RymRank = manual.RymRank;
        if (manual.RymRatingCount.HasValue) fresh.RymRatingCount = manual.RymRatingCount;
        if (manual.AotyUserScore.HasValue) fresh.AotyUserScore = manual.AotyUserScore;
        if (manual.AotyUserRatingCount.HasValue) fresh.AotyUserRatingCount = manual.AotyUserRatingCount;
        if (manual.AotyYearEndRank.HasValue)
        {
            fresh.AotyYearEndRank = manual.AotyYearEndRank;
            fresh.AotyYearEndYear = manual.AotyYearEndYear ?? fresh.AotyYearEndYear;
        }
        if (manual.MtcYearEndRank.HasValue)
        {
            fresh.MtcYearEndRank = manual.MtcYearEndRank;
            fresh.MtcYearEndYear = manual.MtcYearEndYear ?? fresh.MtcYearEndYear;
        }
        if (manual.Aoty2010sRank.HasValue) fresh.Aoty2010sRank = manual.Aoty2010sRank;
        if (manual.Billboard200Peak.HasValue) fresh.Billboard200Peak = manual.Billboard200Peak;
        if (manual.CmCspcTotal.HasValue) fresh.CmCspcTotal = manual.CmCspcTotal;
        if (manual.CmPureSales.HasValue) fresh.CmPureSales = manual.CmPureSales;
        if (manual.Bb200PeakWeekUnits.HasValue)
        {
            fresh.Bb200PeakWeekUnits = manual.Bb200PeakWeekUnits;
            if (!string.IsNullOrWhiteSpace(manual.Bb200PeakWeekNote))
                fresh.Bb200PeakWeekNote = manual.Bb200PeakWeekNote;
        }
        if (!string.IsNullOrWhiteSpace(manual.PrimaryGenre)) fresh.PrimaryGenre = manual.PrimaryGenre;
        if (manual.Subgenres != null && manual.Subgenres.Count > 0) fresh.Subgenres = manual.Subgenres;
        if ((manual.GrammyWins ?? 0) > 0 || (manual.GrammyNominations ?? 0) > 0)
        {
            fresh.GrammyWins = manual.GrammyWins;
            fresh.GrammyNominations = manual.GrammyNominations;
            fresh.GrammyCeremony ??= manual.GrammyCeremony;
            fresh.GrammyYear ??= manual.GrammyYear;
            fresh.GrammyAotyWin = manual.GrammyAotyWin || fresh.GrammyAotyWin;
            fresh.GrammyAotyNom = manual.GrammyAotyNom || fresh.GrammyAotyNom;
            if (manual.GrammyHighlights != null && manual.GrammyHighlights.Count > 0)
                fresh.GrammyHighlights = manual.GrammyHighlights;
            if (manual.GrammyEntries != null && manual.GrammyEntries.Count > 0)
                fresh.GrammyEntries = MergeGrammyEntries(manual.GrammyEntries, fresh.GrammyEntries, fresh.MatchedAlbumTitle);
        }
        if ((manual.GmaWins ?? 0) > 0 || (manual.GmaNominations ?? 0) > 0 || manual.GmaCeremony.HasValue || manual.GmaAlbumOfYearWin || manual.GmaMandarinAlbumWin)
        {
            fresh.GmaWins = manual.GmaWins;
            fresh.GmaNominations = manual.GmaNominations;
            fresh.GmaCeremony = manual.GmaCeremony ?? fresh.GmaCeremony;
            fresh.GmaYear = manual.GmaYear ?? fresh.GmaYear;
            fresh.GmaAlbumOfYearWin = manual.GmaAlbumOfYearWin || fresh.GmaAlbumOfYearWin;
            fresh.GmaMandarinAlbumWin = manual.GmaMandarinAlbumWin || fresh.GmaMandarinAlbumWin;
            fresh.GmaBestAlbumNom = manual.GmaBestAlbumNom || fresh.GmaBestAlbumNom || fresh.GmaAlbumOfYearWin || fresh.GmaMandarinAlbumWin;
            if (manual.GmaEntries != null && manual.GmaEntries.Count > 0)
                fresh.GmaEntries = manual.GmaEntries;
        }
        if ((manual.KrAwardWins ?? 0) > 0 || (manual.KrAwardNominations ?? 0) > 0 || (manual.KrAwardEntries != null && manual.KrAwardEntries.Count > 0))
        {
            fresh.KrAwardWins = manual.KrAwardWins ?? fresh.KrAwardWins;
            fresh.KrAwardNominations = manual.KrAwardNominations ?? fresh.KrAwardNominations;
            fresh.KrAwardMajorWin = manual.KrAwardMajorWin || fresh.KrAwardMajorWin;
            if (manual.KrAwardEntries != null && manual.KrAwardEntries.Count > 0)
                fresh.KrAwardEntries = manual.KrAwardEntries;
        }
        if ((manual.JpAwardWins ?? 0) > 0 || (manual.JpAwardNominations ?? 0) > 0 || (manual.JpAwardEntries != null && manual.JpAwardEntries.Count > 0))
        {
            fresh.JpAwardWins = manual.JpAwardWins ?? fresh.JpAwardWins;
            fresh.JpAwardNominations = manual.JpAwardNominations ?? fresh.JpAwardNominations;
            fresh.JpAwardMajorWin = manual.JpAwardMajorWin || fresh.JpAwardMajorWin;
            if (manual.JpAwardEntries != null && manual.JpAwardEntries.Count > 0)
                fresh.JpAwardEntries = manual.JpAwardEntries;
        }
        // Only keep manual RS500 if already on the 2023 edition; otherwise let fresh 2023 lookup win
        if (manual.Rs500Rank.HasValue && string.Equals(manual.Rs500Edition, "2023", StringComparison.OrdinalIgnoreCase))
        {
            fresh.Rs500Rank = manual.Rs500Rank;
            fresh.Rs500Edition = "2023";
        }
        if (manual.YearEndLists != null && manual.YearEndLists.Count > 0 && fresh.YearEndLists.Count == 0)
        {
            fresh.YearEndLists = manual.YearEndLists;
        }
        if (!fresh.MusicBrainzScore.HasValue && manual.MusicBrainzScore.HasValue)
        {
            fresh.MusicBrainzScore = manual.MusicBrainzScore;
            fresh.MusicBrainzVotes = manual.MusicBrainzVotes;
        }
        fresh.IsManualOverride = true;
        fresh.CacheSchemaVersion = CurrentCacheSchemaVersion;
    }

    /// <summary>
    /// Fast (&lt;5ms) synchronous offline critic builder for instant progressive paint before Wikipedia returns.
    /// </summary>
    public AlbumCritics BuildPreliminaryOfflineCritics(NowPlayingState state, bool allowBuiltInUserScoreEstimates)
    {
        var critics = new AlbumCritics
        {
            AlbumKey = state.AlbumKey,
            MatchedAlbumTitle = state.Album,
            MatchedArtist = MetadataCleaner.ExtractPrimaryArtist(state.Artist),
            ReleaseYear = state.ReleaseYear,
            FetchStatus = "offline_preliminary"
        };
        ApplyOfflineRankings(critics, critics.MatchedArtist, critics.MatchedAlbumTitle, null, allowBuiltInUserScoreEstimates);
        string? offlineGenre = _offline.FindMtc2000s(critics.MatchedArtist, critics.MatchedAlbumTitle)?.Genre;
        var (primaryGenre, subgenres) = ResolveGenreHierarchy(state.Genre, critics.Subgenres, offlineGenre);
        critics.PrimaryGenre = primaryGenre;
        critics.Subgenres = subgenres;
        UpdateJapaneseAlbumFlag(critics, critics.MatchedArtist, critics.MatchedAlbumTitle);
        NormalizeAndSortYearEndLists(critics);
        return critics;
    }

    public void ApplyOfflineRankings(AlbumCritics critics, string artist, string album, string? wikipediaTitle = null, bool allowBuiltInUserScoreEstimates = false, bool forceRefreshImported = false)
    {
        var candidateAlbums = new List<string>();
        if (!string.IsNullOrWhiteSpace(album)) candidateAlbums.Add(album);

        var wikiClean = MetadataCleaner.StripWikipediaDisambiguation(wikipediaTitle);
        if (!string.IsNullOrWhiteSpace(wikiClean) && !candidateAlbums.Any(a => a.Equals(wikiClean, StringComparison.OrdinalIgnoreCase)))
        {
            candidateAlbums.Add(wikiClean);
        }

        // Always clear legacy mislabeled MTC 2010s fields (the built-in 2010s aggregate chart is AOTY 2010s)
        critics.Mtc2010sRank = null;
        critics.Mtc2010sPoints = null;
        critics.Mtc2010sListsCount = null;

        // Always refresh calibrated RS500 (2023), AOTY year-end, 2010s decade & user scores unless manually edited on this album (or forced after import/clear)
        if (!critics.IsManualOverride || forceRefreshImported)
        {
            critics.Rs500Rank = null;
            critics.Rs500Edition = null;
            critics.AotyYearEndRank = null;
            critics.AotyYearEndYear = null;
            critics.MtcYearEndRank = null;
            critics.MtcYearEndYear = null;
            critics.Aoty2010sRank = null;
            critics.Aoty2010sPoints = null;
            critics.Aoty2010sListsCount = null;
            critics.Mtc2000sRank = null;
            critics.RymScore = null;
            critics.RymRank = null;
            critics.RymRatingCount = null;
            critics.AotyUserScore = null;
            critics.AotyUserRatingCount = null;
            critics.Bb200Run = null;
            critics.Bb200YearEndRanks.Clear();
            critics.OriconWeeksAtNo1 = null;
            critics.OriconPeakWeeklySales = null;
            critics.IfpiAlbumRanks.Clear();
            critics.CmCspcTotal = null;
            critics.CmPureSales = null;
            critics.CmUrl = null;
            critics.GmaWins = null;
            critics.GmaNominations = null;
            critics.GmaCeremony = null;
            critics.GmaYear = null;
            critics.GmaAlbumOfYearWin = false;
            critics.GmaMandarinAlbumWin = false;
            critics.GmaBestAlbumNom = false;
            critics.GmaEntries.Clear();
            critics.KrAwardWins = null;
            critics.KrAwardNominations = null;
            critics.KrAwardMajorWin = false;
            critics.KrAwardEntries.Clear();
            critics.JpAwardWins = null;
            critics.JpAwardNominations = null;
            critics.JpAwardMajorWin = false;
            critics.JpAwardEntries.Clear();
        }

        foreach (var cand in candidateAlbums)
        {
            var rs = _offline.FindRs500(artist, cand);
            if (rs != null)
            {
                critics.Rs500Rank ??= rs.Rank;
                critics.Rs500Edition ??= rs.Edition;
                if (!critics.ReleaseYear.HasValue || critics.ReleaseYear.Value > rs.Year)
                    critics.ReleaseYear = rs.Year;
            }

            var customYe = _offline.FindCustomYearEnd(artist, cand);
            if (customYe != null && critics.AotyYearEndRank == null)
            {
                critics.AotyYearEndRank = customYe.Rank;
                critics.AotyYearEndYear = customYe.Year;
            }

            var builtInAotyYe = _offline.FindBuiltInAotyYearEnd(artist, cand);
            if (builtInAotyYe != null && critics.AotyYearEndRank == null && !_offline.HasCustomYearEndForYear(builtInAotyYe.Year))
            {
                critics.AotyYearEndRank = builtInAotyYe.Rank;
                critics.AotyYearEndYear = builtInAotyYe.Year;
            }

            var ye = _offline.FindYearEnd(artist, cand);
            if (ye != null)
            {
                if (critics.AotyYearEndRank == null && !_offline.HasCustomYearEndForYear(ye.Year))
                {
                    critics.AotyYearEndRank = ye.AotyRank;
                    if (ye.AotyRank.HasValue) critics.AotyYearEndYear = ye.Year;
                }
                critics.MtcYearEndRank ??= ye.MtcRank;
                if (ye.MtcRank.HasValue) critics.MtcYearEndYear ??= ye.Year;

                foreach (var entry in ye.Lists)
                {
                    if (!critics.YearEndLists.Any(x => x.Publication.Equals(entry.Publication, StringComparison.OrdinalIgnoreCase) && x.Year == entry.Year))
                    {
                        critics.YearEndLists.Add(new YearEndEntry
                        {
                            Publication = entry.Publication,
                            Year = entry.Year,
                            Rank = entry.Rank
                        });
                    }
                }
            }

            var decade2010s = _offline.FindAoty2010s(artist, cand);
            if (decade2010s != null)
            {
                critics.Aoty2010sRank ??= decade2010s.Rank;
                critics.Aoty2010sPoints ??= decade2010s.Points;
                critics.Aoty2010sListsCount ??= decade2010s.ListsCount;
            }

            var decade2000s = _offline.FindMtc2000s(artist, cand);
            if (decade2000s != null)
            {
                critics.Mtc2000sRank ??= decade2000s.Rank;
                if (decade2000s.Year > 0 && (!critics.ReleaseYear.HasValue || critics.ReleaseYear.Value > decade2000s.Year))
                    critics.ReleaseYear = decade2000s.Year;
            }

            var decLists = _offline.FindDecade2010sLists(artist, cand);
            if (decLists != null && decLists.Lists != null && decLists.Lists.Count > 0 && critics.Decade2010sLists.Count == 0)
            {
                critics.Decade2010sLists = decLists.Lists
                    .Where(x => !string.IsNullOrWhiteSpace(x.Publication) && x.Rank >= 1)
                    .GroupBy(x => x.Publication.ToLowerInvariant())
                    .Select(g => g.OrderBy(x => x.Rank).First())
                    .OrderBy(x => x.Rank)
                    .ThenBy(x => GetPubOrder(x.Publication))
                    .ToList();
            }

            var us = _offline.FindUserScores(artist, cand, allowBuiltInUserScoreEstimates);
            if (us != null)
            {
                critics.RymScore ??= us.Rym;
                critics.RymRank ??= us.RymRank;
                critics.RymRatingCount ??= us.RymCount;
                critics.AotyUserScore ??= us.Aoty;
                critics.AotyUserRatingCount ??= us.AotyCount;
                if (!string.IsNullOrWhiteSpace(us.AotyUrl))
                {
                    critics.AotyUrl = us.AotyUrl;
                }
            }

            var gr = _offline.FindGrammy(artist, cand);
            if (gr != null)
            {
                var offlineEntries = BuildEntriesFromOfflineGrammy(gr);
                if (!critics.IsManualOverride)
                {
                    // Explicit 0W/0N record guards against Wikipedia prose noise (e.g. Blonde, After Hours, Born to Die)
                    critics.GrammyWins = gr.Wins;
                    critics.GrammyNominations = gr.Noms;
                    critics.GrammyCeremony = gr.Ceremony ?? (gr.Wins == 0 && gr.Noms == 0 ? null : critics.GrammyCeremony);
                    critics.GrammyYear = gr.Year ?? (gr.Wins == 0 && gr.Noms == 0 ? null : critics.GrammyYear);
                    critics.GrammyAotyWin = gr.AotyWin;
                    critics.GrammyAotyNom = gr.AotyNom;
                    critics.GrammyHighlights.Clear();
                    if (gr.Highlights.Count > 0)
                    {
                        critics.GrammyHighlights.AddRange(gr.Highlights);
                    }
                    if (gr.Wins == 0 && gr.Noms == 0)
                    {
                        critics.GrammyEntries.Clear();
                    }
                    else if (offlineEntries.Count > 0)
                    {
                        // When offline record already carries complete verified entries matching exact wins/noms,
                        // use them directly so noisy/partial Wikipedia album-page prose never duplicates or skews them.
                        bool isCompleteOffline = offlineEntries.Count == gr.Noms
                            && offlineEntries.Count(e => e.Won) == gr.Wins;
                        critics.GrammyEntries = isCompleteOffline
                            ? offlineEntries
                            : MergeGrammyEntries(offlineEntries, critics.GrammyEntries, critics.MatchedAlbumTitle);
                    }
                }
                else
                {
                    critics.GrammyWins ??= gr.Wins;
                    critics.GrammyNominations ??= gr.Noms;
                    critics.GrammyCeremony ??= gr.Ceremony;
                    critics.GrammyYear ??= gr.Year;
                    critics.GrammyAotyWin = critics.GrammyAotyWin || gr.AotyWin;
                    critics.GrammyAotyNom = critics.GrammyAotyNom || gr.AotyNom;
                    if (critics.GrammyHighlights.Count == 0 && gr.Highlights.Count > 0)
                    {
                        critics.GrammyHighlights.AddRange(gr.Highlights);
                    }
                    if (offlineEntries.Count > 0)
                    {
                        critics.GrammyEntries = MergeGrammyEntries(offlineEntries, critics.GrammyEntries, critics.MatchedAlbumTitle);
                    }
                }
            }
            else if (critics.GrammyEntries.Count > 0)
            {
                critics.GrammyEntries = MergeGrammyEntries(critics.GrammyEntries, null, critics.MatchedAlbumTitle);
            }

            var gma = _offline.FindGma(artist, cand);
            if (gma != null)
            {
                if (!critics.IsManualOverride)
                {
                    if (critics.GmaEntries.Count == 0 && (critics.GmaNominations ?? 0) == 0)
                    {
                        critics.GmaWins = gma.Wins;
                        critics.GmaNominations = gma.Noms;
                        critics.GmaCeremony = gma.Ceremony > 0 ? gma.Ceremony : null;
                        critics.GmaYear = gma.Year > 0 ? gma.Year : null;
                        critics.GmaAlbumOfYearWin = gma.AlbumOfYearWin;
                        critics.GmaMandarinAlbumWin = gma.MandarinAlbumWin;
                        critics.GmaBestAlbumNom = gma.BestAlbumNom;
                        if (gma.Entries != null && gma.Entries.Count > 0)
                        {
                            critics.GmaEntries = gma.Entries
                                .Where(e => !string.IsNullOrWhiteSpace(e.Category))
                                .Select(e => new GmaEntry
                                {
                                    Category = e.Category.Trim(),
                                    Work = string.IsNullOrWhiteSpace(e.Work) ? null : e.Work.Trim(),
                                    Recipient = string.IsNullOrWhiteSpace(e.Recipient) ? null : e.Recipient.Trim(),
                                    Won = e.Won
                                })
                                .ToList();
                        }
                    }
                }
                else
                {
                    critics.GmaWins ??= gma.Wins;
                    critics.GmaNominations ??= gma.Noms;
                    critics.GmaCeremony ??= gma.Ceremony > 0 ? gma.Ceremony : null;
                    critics.GmaYear ??= gma.Year > 0 ? gma.Year : null;
                    critics.GmaAlbumOfYearWin = critics.GmaAlbumOfYearWin || gma.AlbumOfYearWin;
                    critics.GmaMandarinAlbumWin = critics.GmaMandarinAlbumWin || gma.MandarinAlbumWin;
                    critics.GmaBestAlbumNom = critics.GmaBestAlbumNom || gma.BestAlbumNom;
                    if (critics.GmaEntries.Count == 0 && gma.Entries != null && gma.Entries.Count > 0)
                    {
                        critics.GmaEntries = gma.Entries
                            .Where(e => !string.IsNullOrWhiteSpace(e.Category))
                            .Select(e => new GmaEntry
                            {
                                Category = e.Category.Trim(),
                                Work = string.IsNullOrWhiteSpace(e.Work) ? null : e.Work.Trim(),
                                Recipient = string.IsNullOrWhiteSpace(e.Recipient) ? null : e.Recipient.Trim(),
                                Won = e.Won
                            })
                            .ToList();
                    }
                }
            }

            var kr = _offline.FindKrAlbumAwards(artist, cand);
            if (kr != null && (critics.KrAwardEntries.Count == 0 && (critics.KrAwardNominations ?? 0) == 0))
            {
                critics.KrAwardWins = kr.Wins;
                critics.KrAwardNominations = kr.Noms;
                critics.KrAwardMajorWin = kr.MajorWin;
                if (kr.Entries != null && kr.Entries.Count > 0)
                {
                    critics.KrAwardEntries = kr.Entries.ToList();
                }
            }

            var jp = _offline.FindJpAlbumAwards(artist, cand);
            if (jp != null && (critics.JpAwardEntries.Count == 0 && (critics.JpAwardNominations ?? 0) == 0))
            {
                critics.JpAwardWins = jp.Wins;
                critics.JpAwardNominations = jp.Noms;
                critics.JpAwardMajorWin = jp.MajorWin;
                if (jp.Entries != null && jp.Entries.Count > 0)
                {
                    critics.JpAwardEntries = jp.Entries.ToList();
                }
            }

            var bbRun = _offline.FindBb200Run(artist, cand);
            if (bbRun != null && critics.Bb200Run == null)
            {
                critics.Bb200Run = bbRun;
                if (!critics.IsManualOverride)
                {
                    critics.Billboard200Peak = bbRun.Peak;
                }
                else
                {
                    critics.Billboard200Peak = critics.Billboard200Peak.HasValue
                        ? Math.Min(critics.Billboard200Peak.Value, bbRun.Peak)
                        : bbRun.Peak;
                }
                critics.Billboard200WeeksAtNo1 = bbRun.WeeksAtNo1 > 0 ? bbRun.WeeksAtNo1 : null;
            }

            var oricon = _offline.FindOriconAlbum(artist, cand);
            if (oricon != null)
            {
                critics.OriconPeak = 1;
                critics.OriconWeeksAtNo1 = oricon.WeeksAtNo1 > 0 ? oricon.WeeksAtNo1 : (critics.OriconWeeksAtNo1 ?? 1);
                if (oricon.PeakWeeklySales is > 0)
                    critics.OriconPeakWeeklySales = Math.Max(critics.OriconPeakWeeklySales ?? 0, oricon.PeakWeeklySales.Value);
            }

            var cm = _offline.FindCmSales(artist, cand);
            if (cm != null && (critics.CmCspcTotal == null || critics.CmPureSales == null))
            {
                if (critics.CmCspcTotal == null && cm.CspcEas.HasValue)
                    critics.CmCspcTotal = cm.CspcEas;
                if (critics.CmPureSales == null && cm.PureSales.HasValue)
                    critics.CmPureSales = cm.PureSales;
                if (string.IsNullOrWhiteSpace(critics.CmUrl) && !string.IsNullOrWhiteSpace(cm.SourceUrl))
                {
                    critics.CmUrl = cm.SourceUrl;
                }
            }

            var bbYe = _offline.FindBb200YearEnd(artist, cand);
            if (bbYe != null && bbYe.Ranks != null && bbYe.Ranks.Count > 0 && critics.Bb200YearEndRanks.Count == 0)
            {
                critics.Bb200YearEndRanks = bbYe.Ranks
                    .GroupBy(x => x.Year)
                    .Select(g => g.OrderBy(x => x.Rank).First())
                    .OrderBy(x => x.Year)
                    .ToList();
            }

            var ifpiAlb = _offline.FindIfpiAlbum(artist, cand);
            if (ifpiAlb != null && ifpiAlb.Entries != null && ifpiAlb.Entries.Count > 0 && critics.IfpiAlbumRanks.Count == 0)
            {
                critics.IfpiAlbumRanks = ifpiAlb.Entries
                    .OrderBy(x => x.Year)
                    .ThenBy(x => x.Chart == "global_album" ? 0 : 1)
                    .ThenBy(x => x.Rank)
                    .ToList();
            }

            var riaa = _offline.FindRiaaAlbum(artist, cand);
            if (riaa != null && riaa.Units > 0)
            {
                ApplyRiaaRecord(critics, riaa);
            }
        }

        ReconcileRiaaIntoCertifiedSales(critics);
        UpdateJapaneseAlbumFlag(critics, artist, album);

        NormalizeAndSortYearEndLists(critics);

        // Direct quick-open URLs for RYM, AOTY, ChartMasters and RIAA
        var primaryAlbum = !string.IsNullOrWhiteSpace(wikiClean) ? wikiClean : MetadataCleaner.CleanAlbumTitle(album);
        var primaryArtist = MetadataCleaner.ExtractPrimaryArtist(artist);
        var cleanQuery = $"{primaryArtist} {primaryAlbum}".Trim();
        if (!string.IsNullOrWhiteSpace(cleanQuery))
        {
            critics.RymUrl ??= $"https://rateyourmusic.com/search?searchterm={Uri.EscapeDataString(cleanQuery)}&searchtype=l";
            critics.AotyUrl ??= $"https://www.albumoftheyear.org/search/albums/?q={Uri.EscapeDataString(cleanQuery)}";
            critics.CmUrl ??= $"https://chartmasters.org/?s={Uri.EscapeDataString(cleanQuery)}";
            if (critics.RiaaUnits is > 0 && string.IsNullOrWhiteSpace(critics.RiaaUrl))
            {
                critics.RiaaUrl = $"https://www.riaa.com/gold-platinum/?tab_active=default-award&ar={Uri.EscapeDataString(primaryArtist)}&ti={Uri.EscapeDataString(primaryAlbum)}&format=Album&adv=SEARCH";
            }
        }
    }

    private void UpdateJapaneseAlbumFlag(AlbumCritics critics, string artist, string album)
    {
        bool isJp = _offline.DetectTrackEastAsianLanguage(artist, album, string.Empty, critics.PrimaryGenre).IsJapanese
            || (critics.JpAwardWins ?? 0) > 0
            || (critics.JpAwardNominations ?? 0) > 0
            || (critics.JpAwardEntries != null && critics.JpAwardEntries.Count > 0);
        critics.IsJapaneseAlbum = isJp;
    }

    private static string LocalizeRiaaAward(string rawAward, long units)
    {
        var a = (rawAward ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(a))
        {
            if (units >= 10_000_000 && units % 10_000_000 == 0)
                return units == 10_000_000 ? "钻石" : $"{units / 10_000_000}× 钻石";
            if (units >= 1_000_000)
                return units == 1_000_000 ? "白金" : $"{units / 1_000_000}× 白金";
            if (units >= 500_000) return "金唱片";
            return a;
        }
        var mDiam = Regex.Match(a, @"^(\d+)?\s*[xX×]?\s*Diamond", RegexOptions.IgnoreCase);
        if (mDiam.Success)
        {
            int mult = mDiam.Groups[1].Success && int.TryParse(mDiam.Groups[1].Value, out var d) ? Math.Max(1, d) : 1;
            return mult > 1 ? $"{mult}× 钻石" : "钻石";
        }
        var mPlat = Regex.Match(a, @"^(\d+)\s*[xX×]\s*(?:Multi-)?Platinum", RegexOptions.IgnoreCase);
        if (mPlat.Success && int.TryParse(mPlat.Groups[1].Value, out var p) && p > 0)
        {
            if (p == 10) return "钻石";
            if (p > 10 && p % 10 == 0) return $"{p / 10}× 钻石";
            return p == 1 ? "白金" : $"{p}× 白金";
        }
        if (a.Contains("Platino", StringComparison.OrdinalIgnoreCase))
        {
            var mp = Regex.Match(a, @"^(\d+)");
            return mp.Success ? $"拉丁 {mp.Groups[1].Value}× 白金" : "拉丁白金";
        }
        if (a.Contains("Oro", StringComparison.OrdinalIgnoreCase)) return "拉丁金唱片";
        if (a.Contains("Platinum", StringComparison.OrdinalIgnoreCase)) return "白金";
        if (a.Contains("Gold", StringComparison.OrdinalIgnoreCase)) return "金唱片";
        return a;
    }

    private static void ApplyRiaaRecord(AlbumCritics critics, RiaaAlbumOfflineRecord rec)
    {
        if (rec == null || rec.Units <= 0) return;
        if (critics.RiaaUnits.HasValue && critics.RiaaUnits.Value > rec.Units) return;

        critics.RiaaUnits = rec.Units;
        critics.RiaaAward = LocalizeRiaaAward(rec.Award, rec.Units);
        if (!string.IsNullOrWhiteSpace(rec.Date))
        {
            critics.RiaaCertDate = rec.Date;
        }
    }

    private static void ReconcileRiaaIntoCertifiedSales(AlbumCritics critics)
    {
        if (critics.RiaaUnits is not > 0 || string.IsNullOrWhiteSpace(critics.RiaaAward)) return;

        long riaaUnits = critics.RiaaUnits.Value;
        critics.CertifiedUsAward = $"US {critics.RiaaAward}";

        critics.CertifiedSalesBreakdown ??= new List<RegionCertification>();
        var usEntry = critics.CertifiedSalesBreakdown.FirstOrDefault(x =>
            x.Region.Equals("United States", StringComparison.OrdinalIgnoreCase)
            || x.Region.StartsWith("United States (", StringComparison.OrdinalIgnoreCase));

        bool upgraded = false;
        if (usEntry != null)
        {
            if (riaaUnits > usEntry.Units)
            {
                usEntry.Units = riaaUnits;
                usEntry.Award = $"RIAA {critics.RiaaAward}";
                upgraded = true;
            }
        }
        else if (critics.CertifiedSalesBreakdown.Count > 0)
        {
            critics.CertifiedSalesBreakdown.Add(new RegionCertification
            {
                Region = "United States",
                Award = $"RIAA {critics.RiaaAward}",
                Units = riaaUnits
            });
            upgraded = true;
        }

        if (upgraded)
        {
            critics.CertifiedSalesBreakdown = critics.CertifiedSalesBreakdown
                .OrderByDescending(x => x.Units)
                .ToList();
            critics.CertifiedSalesUnits = critics.CertifiedSalesBreakdown.Sum(x => x.Units);
            critics.CertifiedSalesRegions = critics.CertifiedSalesBreakdown.Count;
        }
    }

    private async Task<RiaaAlbumOfflineRecord?> QueryRiaaAlbumSafelyAsync(string artist, string album, CancellationToken outerCt)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album)) return null;
        try
        {
            var primaryArtist = MetadataCleaner.ExtractPrimaryArtist(artist);
            var artistKey = MetadataCleaner.NormalizeForMatch(primaryArtist);
            if (string.IsNullOrWhiteSpace(artistKey)) return null;

            List<RiaaAlbumOfflineRecord>? artistRecords;
            if (!_liveRiaaCache.TryGetValue(artistKey, out artistRecords))
            {
                using var riaaCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
                riaaCts.CancelAfter(5000);

                var url = $"https://www.riaa.com/gold-platinum/?tab_active=default-award&ar={Uri.EscapeDataString(primaryArtist)}&ti=&lab=&genre=&format=Album&date_option=release&from=&to=&award=&type=&category=&adv=SEARCH";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
                using var resp = await _http.SendAsync(req, riaaCts.Token);
                if (!resp.IsSuccessStatusCode) return null;

                var html = await resp.Content.ReadAsStringAsync(riaaCts.Token);
                artistRecords = ParseLiveRiaaAlbumsHtml(html);
                _liveRiaaCache[artistKey] = artistRecords;
            }

            if (artistRecords == null || artistRecords.Count == 0) return null;

            var targetNorm = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(album));
            var targetCompact = targetNorm.Replace(" ", "");
            if (string.IsNullOrEmpty(targetNorm)) return null;

            RiaaAlbumOfflineRecord? best = null;
            foreach (var rec in artistRecords)
            {
                var recNorm = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(rec.Album));
                if (string.IsNullOrEmpty(recNorm)) continue;
                var recCompact = recNorm.Replace(" ", "");

                bool match = recNorm == targetNorm
                    || recCompact == targetCompact
                    || (targetNorm.Length >= 5 && recNorm.Length >= 5
                        && (recNorm.StartsWith(targetNorm, StringComparison.Ordinal) || targetNorm.StartsWith(recNorm, StringComparison.Ordinal)));

                if (match && (best == null || rec.Units > best.Units))
                {
                    best = rec;
                }
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    private static List<RiaaAlbumOfflineRecord> ParseLiveRiaaAlbumsHtml(string html)
    {
        var list = new List<RiaaAlbumOfflineRecord>();
        if (string.IsNullOrWhiteSpace(html)) return list;

        var rows = Regex.Matches(html, @"<tr[^>]*class=""[^""]*table_award_row[^""]*""[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        foreach (Match row in rows)
        {
            var h = row.Groups[1].Value;
            var awardM = Regex.Match(h, @"title=""([^""]+)""");
            var rawAward = awardM.Success ? WebUtility.HtmlDecode(awardM.Groups[1].Value).Trim() : string.Empty;
            bool badgeIsLatin = Regex.IsMatch(h, @"alt=""badge\s+LT\b", RegexOptions.IgnoreCase);
            var tds = Regex.Matches(h, @"<td[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
            if (tds.Count < 6) continue;

            static string CleanTd(string raw) =>
                Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(raw, "<[^>]+>", " ")), @"\s+", " ").Trim();

            var ar = CleanTd(tds[1].Groups[1].Value);
            var al = CleanTd(tds[2].Groups[1].Value);
            var fmt = CleanTd(tds[4].Groups[1].Value);
            var dt = CleanTd(tds[5].Groups[1].Value);

            if (string.IsNullOrWhiteSpace(ar) || string.IsNullOrWhiteSpace(al)) continue;
            if (!string.IsNullOrWhiteSpace(fmt)
                && !fmt.Contains("ALBUM", StringComparison.OrdinalIgnoreCase)
                && !fmt.Contains("EP", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long units = ParseRiaaUnits(rawAward, fmt, badgeIsLatin);
            if (units <= 0) continue;

            list.Add(new RiaaAlbumOfflineRecord
            {
                Artist = ar,
                Album = al,
                Award = badgeIsLatin && !rawAward.Contains("Platino", StringComparison.OrdinalIgnoreCase) && !rawAward.Contains("Oro", StringComparison.OrdinalIgnoreCase)
                    ? rawAward.Replace("Platinum", "Platino", StringComparison.OrdinalIgnoreCase).Replace("Gold", "Oro", StringComparison.OrdinalIgnoreCase)
                    : rawAward,
                Units = units,
                Date = dt
            });
        }
        return list;
    }

    private static long ParseRiaaUnits(string rawAward, string format, bool badgeIsLatin = false)
    {
        bool isLatin = badgeIsLatin
            || Regex.IsMatch(rawAward, @"\b(?:Latin|Platino|Oro|Diamante)\b", RegexOptions.IgnoreCase)
            || Regex.IsMatch(format, @"\bLatin\b", RegexOptions.IgnoreCase);
        long goldUnit = isLatin ? 30_000L : 500_000L;
        long platUnit = isLatin ? 60_000L : 1_000_000L;

        var mDiam = Regex.Match(rawAward, @"(\d+)?\s*[xX]?\s*Diamond", RegexOptions.IgnoreCase);
        if (mDiam.Success)
        {
            int mult = mDiam.Groups[1].Success && int.TryParse(mDiam.Groups[1].Value, out var d) ? Math.Max(1, d) : 1;
            return mult * 10L * platUnit;
        }
        var mPlat = Regex.Match(rawAward, @"(\d+)\s*[xX]\s*(?:Multi-)?Platin(?:um|o)", RegexOptions.IgnoreCase);
        if (mPlat.Success && int.TryParse(mPlat.Groups[1].Value, out var p) && p > 0)
            return p * platUnit;
        if (rawAward.Contains("Platinum", StringComparison.OrdinalIgnoreCase) || rawAward.Contains("Platino", StringComparison.OrdinalIgnoreCase))
            return platUnit;
        if (rawAward.Contains("Gold", StringComparison.OrdinalIgnoreCase) || rawAward.Contains("Oro", StringComparison.OrdinalIgnoreCase))
            return goldUnit;
        return 0;
    }

    private sealed class ItunesMetadata
    {
        public string? CleanAlbum { get; set; }
        public int? ReleaseYear { get; set; }
        public string? Genre { get; set; }
        public int? TrackCount { get; set; }
        public string? ArtworkUrl { get; set; }
    }

    private async Task<MusicBrainzResult?> QueryMusicBrainzSafelyAsync(string artist, string album, CancellationToken mbCt, CancellationToken outerCt)
    {
        try
        {
            return await QueryMusicBrainzAsync(artist, album, mbCt);
        }
        catch (OperationCanceledException) when (!outerCt.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine("[MusicBrainz] Timed out (7.5s cap) without delaying critic card.");
            return null;
        }
    }

    public async Task<MusicBrainzResult?> QueryMusicBrainzAsync(string artist, string album, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(album) || string.IsNullOrWhiteSpace(artist)) return null;

        try
        {
            var primaryArtist = MetadataCleaner.ExtractPrimaryArtist(artist);
            var cleanAlbum = MetadataCleaner.CleanAlbumTitle(album);
            var escapedAlbum = cleanAlbum.Replace("\"", "");
            var escapedArtist = primaryArtist.Replace("\"", "");
            var query = $"releasegroup:\"{escapedAlbum}\" AND artist:\"{escapedArtist}\"";
            var searchUrl = $"https://musicbrainz.org/ws/2/release-group?query={Uri.EscapeDataString(query)}&limit=5&fmt=json";

            using var searchJson = await FetchMusicBrainzJsonAsync(searchUrl, ct);
            if (searchJson == null || !searchJson.RootElement.TryGetProperty("release-groups", out var groups))
                return null;

            var targetAlbumNorm = MetadataCleaner.NormalizeForMatch(cleanAlbum);
            var targetArtistNorm = MetadataCleaner.NormalizeForMatch(primaryArtist);

            string? bestId = null;
            int bestScore = -1;

            foreach (var rg in groups.EnumerateArray())
            {
                var id = rg.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                var title = rg.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                var pType = rg.TryGetProperty("primary-type", out var ptEl) ? ptEl.GetString() ?? "" : "";
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;

                var titleNorm = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(title));
                bool albumMatch = titleNorm == targetAlbumNorm
                    || (targetAlbumNorm.Length >= 4 && (titleNorm.Contains(targetAlbumNorm, StringComparison.Ordinal) || targetAlbumNorm.Contains(titleNorm, StringComparison.Ordinal)));
                if (!albumMatch) continue;

                bool artistMatch = false;
                if (rg.TryGetProperty("artist-credit", out var credits) && credits.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ac in credits.EnumerateArray())
                    {
                        var acName = ac.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        var acNorm = MetadataCleaner.NormalizeForMatch(acName);
                        if (!string.IsNullOrEmpty(targetArtistNorm)
                            && (acNorm == targetArtistNorm || acNorm.Contains(targetArtistNorm, StringComparison.Ordinal) || targetArtistNorm.Contains(acNorm, StringComparison.Ordinal)))
                        {
                            artistMatch = true;
                            break;
                        }
                    }
                }
                if (!artistMatch) continue;

                int score = 0;
                if (titleNorm == targetAlbumNorm) score += 10;
                else score += 5;

                if (pType.Equals("Album", StringComparison.OrdinalIgnoreCase)) score += 6;
                else if (pType.Equals("EP", StringComparison.OrdinalIgnoreCase)) score += 2;
                else if (pType.Equals("Single", StringComparison.OrdinalIgnoreCase)) continue; // Avoid matching single of same title

                if (rg.TryGetProperty("secondary-types", out var st) && st.ValueKind == JsonValueKind.Array && st.GetArrayLength() == 0)
                    score += 3;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestId = id;
                }
            }

            if (string.IsNullOrWhiteSpace(bestId)) return null;

            var detailUrl = $"https://musicbrainz.org/ws/2/release-group/{bestId}?inc=ratings+genres&fmt=json";
            using var detailJson = await FetchMusicBrainzJsonAsync(detailUrl, ct);
            if (detailJson == null) return null;

            double? ratingScore = null;
            int? votes = null;
            if (detailJson.RootElement.TryGetProperty("rating", out var rEl) && rEl.ValueKind == JsonValueKind.Object)
            {
                int vc = rEl.TryGetProperty("votes-count", out var vcEl) && vcEl.ValueKind == JsonValueKind.Number ? vcEl.GetInt32() : 0;
                if (vc >= 3 && rEl.TryGetProperty("value", out var vEl) && vEl.ValueKind == JsonValueKind.Number)
                {
                    var rv = vEl.GetDouble();
                    if (rv is >= 0.5 and <= 5.0)
                    {
                        ratingScore = Math.Round(rv, 2);
                        votes = vc;
                    }
                }
            }

            var genres = new List<string>();
            if (detailJson.RootElement.TryGetProperty("genres", out var gArr) && gArr.ValueKind == JsonValueKind.Array)
            {
                var ranked = gArr.EnumerateArray()
                    .Select(g => new
                    {
                        Name = g.TryGetProperty("name", out var gn) ? gn.GetString() ?? "" : "",
                        Count = g.TryGetProperty("count", out var gc) && gc.ValueKind == JsonValueKind.Number ? gc.GetInt32() : 0
                    })
                    .Where(x => !string.IsNullOrWhiteSpace(x.Name))
                    .OrderByDescending(x => x.Count)
                    .Take(6);

                foreach (var g in ranked)
                {
                    genres.Add(NormalizeGenreDisplay(g.Name));
                }
            }

            if (!ratingScore.HasValue && genres.Count == 0) return null;

            return new MusicBrainzResult(
                ratingScore,
                votes,
                $"https://musicbrainz.org/release-group/{bestId}",
                genres);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MusicBrainz] Error: {ex.Message}");
            return null;
        }
    }

    private async Task<JsonDocument?> FetchMusicBrainzJsonAsync(string url, CancellationToken ct)
    {
        int nextDelayMs = 0;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            await MbRateGate.WaitAsync(ct);
            try
            {
                var elapsed = (DateTime.UtcNow - _lastMbRequestUtc).TotalMilliseconds;
                int baseWait = attempt == 0
                    ? (int)Math.Max(0, 1450 - elapsed)
                    : (nextDelayMs > 0 ? nextDelayMs : (attempt == 1 ? 2200 : 3800));
                int waitMs = Math.Clamp(baseWait, 0, 5000);
                if (waitMs > 0)
                {
                    await Task.Delay(waitMs, ct);
                }

                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd(AppLogger.HttpUserAgent);
                req.Headers.Accept.ParseAdd("application/json");

                using var resp = await _http.SendAsync(req, ct);
                _lastMbRequestUtc = DateTime.UtcNow;

                if (resp.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests)
                {
                    if (resp.Headers.RetryAfter?.Delta is TimeSpan delta && delta.TotalMilliseconds > 0)
                    {
                        nextDelayMs = (int)Math.Clamp(delta.TotalMilliseconds, 1500, 5000);
                    }
                    else
                    {
                        nextDelayMs = attempt == 0 ? 2200 : 3800;
                    }
                    if (attempt < 2) continue;
                    return null;
                }
                if (!resp.IsSuccessStatusCode) return null;

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            }
            finally
            {
                MbRateGate.Release();
            }
        }
        return null;
    }

    private async Task<ItunesMetadata?> QueryItunesAsync(string artist, string album, string title, CancellationToken ct)
    {
        try
        {
            var primaryArtist = MetadataCleaner.ExtractPrimaryArtist(artist);
            bool hasAlbum = !string.IsNullOrWhiteSpace(album);
            var term = hasAlbum ? $"{primaryArtist} {album}" : $"{primaryArtist} {MetadataCleaner.CleanTrackTitle(title)}";
            var entity = hasAlbum ? "album" : "song";
            var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(term)}&entity={entity}&limit=6&country=US";

            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0)
            {
                return null;
            }

            var targetArtistNorm = MetadataCleaner.NormalizeForMatch(primaryArtist);
            var targetAlbumNorm = MetadataCleaner.NormalizeForMatch(album);
            var targetTrackNorm = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanTrackTitle(title));

            JsonElement? best = null;
            int bestScore = -1;

            foreach (var item in results.EnumerateArray())
            {
                var itemArtist = item.TryGetProperty("artistName", out var aProp) ? aProp.GetString() ?? "" : "";
                var itemAlbum = item.TryGetProperty("collectionName", out var cProp) ? cProp.GetString() ?? "" : "";
                var itemTrack = item.TryGetProperty("trackName", out var tProp) ? tProp.GetString() ?? "" : "";
                var itemArtistNorm = MetadataCleaner.NormalizeForMatch(itemArtist);
                var itemAlbumNorm = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(itemAlbum));
                var itemTrackNorm = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanTrackTitle(itemTrack));

                int score = 0;
                if (!string.IsNullOrEmpty(targetArtistNorm) && (itemArtistNorm == targetArtistNorm || itemArtistNorm.Contains(targetArtistNorm) || targetArtistNorm.Contains(itemArtistNorm)))
                    score += 3;

                if (hasAlbum && !string.IsNullOrEmpty(targetAlbumNorm))
                {
                    if (itemAlbumNorm == targetAlbumNorm) score += 8;
                    else if (itemAlbumNorm.Contains(targetAlbumNorm) || targetAlbumNorm.Contains(itemAlbumNorm)) score += 5;
                    else continue; // Reject unrelated album by the same artist (prevents wrong year/trackCount!)
                }
                else if (!hasAlbum && !string.IsNullOrEmpty(targetTrackNorm))
                {
                    if (itemTrackNorm == targetTrackNorm) score += 6;
                    else if (!string.IsNullOrEmpty(itemTrackNorm) && (itemTrackNorm.Contains(targetTrackNorm) || targetTrackNorm.Contains(itemTrackNorm))) score += 3;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = item;
                }
            }

            if (best == null || bestScore < (hasAlbum ? 7 : 3)) return null;

            var chosen = best.Value;
            int? year = null;
            if (chosen.TryGetProperty("releaseDate", out var rd) && rd.GetString() is string rdStr && rdStr.Length >= 4 && int.TryParse(rdStr[..4], out var parsedYear))
            {
                year = parsedYear;
            }

            string? artUrl = null;
            if (chosen.TryGetProperty("artworkUrl100", out var art) && art.GetString() is string artStr)
            {
                artUrl = artStr.Replace("100x100bb", "600x600bb");
            }

            return new ItunesMetadata
            {
                CleanAlbum = chosen.TryGetProperty("collectionName", out var cn) ? MetadataCleaner.CleanAlbumTitle(cn.GetString()) : null,
                ReleaseYear = year,
                Genre = chosen.TryGetProperty("primaryGenreName", out var g) ? g.GetString() : null,
                TrackCount = chosen.TryGetProperty("trackCount", out var tc) && tc.TryGetInt32(out var tcVal) ? tcVal : null,
                ArtworkUrl = artUrl
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendWikipediaGetAsync(string url, CancellationToken ct, bool allowRateLimitRetry = true)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            await WikiRateGate.WaitAsync(ct);
            try
            {
                var elapsed = DateTime.UtcNow - _lastWikiRequestUtc;
                var minGap = TimeSpan.FromMilliseconds(350);
                if (elapsed < minGap)
                {
                    await Task.Delay(minGap - elapsed, ct);
                }
                _lastWikiRequestUtc = DateTime.UtcNow;
            }
            finally
            {
                WikiRateGate.Release();
            }

            var resp = await _http.GetAsync(url, ct);
            if (!allowRateLimitRetry
                || attempt == 1
                || (resp.StatusCode != HttpStatusCode.TooManyRequests && resp.StatusCode != HttpStatusCode.ServiceUnavailable))
            {
                return resp;
            }

            int delayMs = 1800;
            if (resp.Headers.RetryAfter?.Delta is TimeSpan delta)
            {
                delayMs = (int)Math.Clamp(delta.TotalMilliseconds, 1200, 4000);
            }
            resp.Dispose();
            await Task.Delay(delayMs, ct);
        }

        throw new InvalidOperationException("Unreachable Wikipedia retry state");
    }

    private async Task EnrichFromWikipediaAsync(AlbumCritics critics, string? manualQuery, CancellationToken ct)
    {
        var searchQueries = new List<string>();
        var searchAlbum = critics.MatchedAlbumTitle
            .Replace("•", "")
            .Replace("·", "")
            .Replace("∙", "")
            .Trim();
        if (searchAlbum.Contains(" / "))
        {
            searchAlbum = searchAlbum.Split(" / ")[0].Trim();
        }

        var globalArtist = OfflineRankingsService.ResolvePreferredGlobalArtistName(critics.MatchedArtist);
        if (!string.IsNullOrWhiteSpace(manualQuery))
        {
            searchQueries.Add(manualQuery.Trim());
        }
        else
        {
            searchQueries.Add($"\"{searchAlbum}\" \"{globalArtist}\" album");
            searchQueries.Add($"{searchAlbum} {globalArtist} album");
            searchQueries.Add($"{searchAlbum} {globalArtist}");
            if (searchAlbum != critics.MatchedAlbumTitle)
            {
                searchQueries.Add($"{critics.MatchedAlbumTitle} {globalArtist} album");
            }
        }

        string? selectedTitle = null;
        var runnerUpTitles = new List<(string Title, int Score)>();
        var normAlbum = MetadataCleaner.NormalizeForMatch(searchAlbum);
        var normArtist = MetadataCleaner.NormalizeForMatch(globalArtist);
        var albumTokens = normAlbum.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).ToArray();

        foreach (var q in searchQueries)
        {
            var searchUrl = $"https://en.wikipedia.org/w/api.php?action=query&list=search&srsearch={Uri.EscapeDataString(q)}&srlimit=6&format=json";
            using var resp = await SendWikipediaGetAsync(searchUrl, ct);
            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Wikipedia search returned HTTP {(int)resp.StatusCode}");
            }

            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("query", out var queryEl) || !queryEl.TryGetProperty("search", out var searchArr))
            {
                continue;
            }

            int bestScore = 0;
            foreach (var hit in searchArr.EnumerateArray())
            {
                var title = hit.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                var snippet = hit.TryGetProperty("snippet", out var sEl) ? sEl.GetString() ?? "" : "";
                var lowerTitle = title.ToLowerInvariant();
                var lowerSnippet = snippet.ToLowerInvariant();

                if (lowerTitle.Contains("(song)") || lowerTitle.Contains("(film)") || lowerTitle.Contains("discography") || lowerTitle.Contains("tour)"))
                {
                    continue;
                }

                var normHitTitle = MetadataCleaner.NormalizeForMatch(MetadataCleaner.StripWikipediaDisambiguation(title));

                // Re-recordings (e.g. "1989 (Taylor's Version)") and originals are separate albums with separate Wikipedia articles
                if (string.IsNullOrWhiteSpace(manualQuery)
                    && MetadataCleaner.IsReRecording(title) != MetadataCleaner.IsReRecording(searchAlbum))
                {
                    continue;
                }

                // Guardrail: prevent matching artist's self-titled debut album (e.g. "Taylor Swift (album)") when searching for a different album ("Red")
                if (string.IsNullOrWhiteSpace(manualQuery) && !string.IsNullOrEmpty(normAlbum))
                {
                    bool titleMatchesAlbum = normHitTitle == normAlbum
                        || normHitTitle.Contains(normAlbum)
                        || normAlbum.Contains(normHitTitle)
                        || (albumTokens.Length > 0 && albumTokens.Any(tok => normHitTitle.Contains(tok)));

                    if (!titleMatchesAlbum)
                    {
                        continue;
                    }
                }

                int score = 0;
                if (!string.IsNullOrWhiteSpace(manualQuery))
                {
                    score += 8;
                }
                else
                {
                    if (normHitTitle == normAlbum) score += 12;
                    else if (normHitTitle.Contains(normAlbum) || normAlbum.Contains(normHitTitle)) score += 7;
                    else score += 3;
                }

                if (lowerTitle.Contains("album") || lowerTitle.Contains("(ep)")) score += 5;
                if (lowerSnippet.Contains("studio album") || lowerSnippet.Contains("debut album") || lowerSnippet.Contains("album by")
                    || lowerSnippet.Contains("extended play") || lowerSnippet.Contains("ep by")) score += 4;
                if (!string.IsNullOrEmpty(normArtist) && (MetadataCleaner.NormalizeForMatch(title).Contains(normArtist) || MetadataCleaner.NormalizeForMatch(snippet).Contains(normArtist)))
                    score += 4;

                if (score >= 9 && !string.IsNullOrEmpty(normAlbum) && normHitTitle.StartsWith(normAlbum, StringComparison.Ordinal))
                {
                    runnerUpTitles.Add((title, score));
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    selectedTitle = title;
                }
            }

            if (selectedTitle != null && bestScore >= 9)
            {
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(selectedTitle)) return;

        // Fetch article wikitext first (serialized to avoid triggering Wikipedia HTTP 429 burst limits)
        var contentUrl = $"https://en.wikipedia.org/w/api.php?action=query&prop=revisions&rvprop=content&rvslots=main&titles={Uri.EscapeDataString(selectedTitle)}&redirects=1&format=json&formatversion=2";
        using var pageResp = await SendWikipediaGetAsync(contentUrl, ct);
        if (!pageResp.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Wikipedia content returned HTTP {(int)pageResp.StatusCode}");
        }

        using var pageStream = await pageResp.Content.ReadAsStreamAsync(ct);
        using var pageDoc = await JsonDocument.ParseAsync(pageStream, cancellationToken: ct);
        if (!pageDoc.RootElement.TryGetProperty("query", out var pq) || !pq.TryGetProperty("pages", out var pages) || pages.GetArrayLength() == 0)
        {
            return;
        }

        var page = pages[0];
        var resolvedTitle = page.TryGetProperty("title", out var rt) ? rt.GetString() ?? selectedTitle : selectedTitle;
        if (!page.TryGetProperty("revisions", out var revs) || revs.GetArrayLength() == 0) return;

        var wikitext = revs[0].GetProperty("slots").GetProperty("main").GetProperty("content").GetString();
        if (string.IsNullOrWhiteSpace(wikitext)) return;

        if (!wikitext.Contains("Infobox album", StringComparison.OrdinalIgnoreCase)
            && !wikitext.Contains("Album ratings", StringComparison.OrdinalIgnoreCase)
            && !wikitext.Contains("Music ratings", StringComparison.OrdinalIgnoreCase)
            && !wikitext.Contains("Album reviews", StringComparison.OrdinalIgnoreCase)
            && !wikitext.Contains("Professional reviews", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(manualQuery))
        {
            return;
        }

        critics.WikipediaTitle = resolvedTitle;
        critics.WikipediaUrl = $"https://en.wikipedia.org/wiki/{Uri.EscapeDataString(resolvedTitle.Replace(' ', '_'))}";

        ParseWikipediaWikitext(wikitext, critics);

        // Companion / re-recording article fallback:
        // Some albums have a studio re-recording or expanded companion Wikipedia page (e.g. "Twin Fantasy" (2011 demo, no reviews)
        // linking to "Twin Fantasy (Face to Face)" (2018 studio album, MC 87 / Pitchfork 8.6)).
        // When the initially selected Wikipedia article yields zero critic scores, check closely-named companion album articles.
        if (string.IsNullOrWhiteSpace(manualQuery)
            && critics.MetacriticScore == null
            && critics.PitchforkScore == null
            && critics.RollingStoneScore == null
            && critics.SlantScore == null)
        {
            var companionCandidates = new List<string>();
            var baseResolved = MetadataCleaner.StripWikipediaDisambiguation(resolvedTitle);
            if (!string.IsNullOrWhiteSpace(baseResolved))
            {
                var linkRx = new Regex(
                    @"\[\[\s*(" + Regex.Escape(baseResolved) + @"\s*\([^\]|]{2,45}\))(?:\|[^\]]+)?\]\]",
                    RegexOptions.IgnoreCase);
                foreach (Match lm in linkRx.Matches(wikitext))
                {
                    var cand = lm.Groups[1].Value.Trim();
                    var lc = cand.ToLowerInvariant();
                    if (lc.Contains("(song)") || lc.Contains("(single)") || lc.Contains("(film)")
                        || lc.Contains("(band)") || lc.Contains("(tour)") || lc.Contains("(novel)")
                        || lc.Contains("(tv series)") || lc.Contains("(disambiguation)")
                        || string.Equals(cand, resolvedTitle, StringComparison.OrdinalIgnoreCase)
                        || MetadataCleaner.IsReRecording(cand) != MetadataCleaner.IsReRecording(resolvedTitle))
                        continue;
                    if (!companionCandidates.Contains(cand, StringComparer.OrdinalIgnoreCase))
                        companionCandidates.Add(cand);
                }
            }

            foreach (var ru in runnerUpTitles.OrderByDescending(x => x.Score).Select(x => x.Title))
            {
                if (!string.Equals(ru, resolvedTitle, StringComparison.OrdinalIgnoreCase)
                    && MetadataCleaner.IsReRecording(ru) == MetadataCleaner.IsReRecording(resolvedTitle)
                    && !companionCandidates.Contains(ru, StringComparer.OrdinalIgnoreCase))
                {
                    companionCandidates.Add(ru);
                }
            }

            foreach (var candTitle in companionCandidates.Take(2))
            {
                try
                {
                    var compUrl = $"https://en.wikipedia.org/w/api.php?action=query&prop=revisions&rvprop=content&rvslots=main&titles={Uri.EscapeDataString(candTitle)}&redirects=1&format=json&formatversion=2";
                    using var compResp = await SendWikipediaGetAsync(compUrl, ct, allowRateLimitRetry: false);
                    if (!compResp.IsSuccessStatusCode) continue;

                    using var compStream = await compResp.Content.ReadAsStreamAsync(ct);
                    using var compDoc = await JsonDocument.ParseAsync(compStream, cancellationToken: ct);
                    if (!compDoc.RootElement.TryGetProperty("query", out var cq)
                        || !cq.TryGetProperty("pages", out var cPages)
                        || cPages.GetArrayLength() == 0)
                        continue;

                    var cPage = cPages[0];
                    if (!cPage.TryGetProperty("revisions", out var cRevs) || cRevs.GetArrayLength() == 0) continue;
                    var compWiki = cRevs[0].GetProperty("slots").GetProperty("main").GetProperty("content").GetString();
                    if (string.IsNullOrWhiteSpace(compWiki)) continue;

                    // Verify companion article actually belongs to the same artist
                    if (!string.IsNullOrEmpty(normArtist)
                        && !MetadataCleaner.NormalizeForMatch(compWiki[..Math.Min(3500, compWiki.Length)]).Contains(normArtist, StringComparison.Ordinal))
                        continue;

                    var probe = new AlbumCritics
                    {
                        AlbumKey = critics.AlbumKey,
                        MatchedAlbumTitle = critics.MatchedAlbumTitle,
                        MatchedArtist = critics.MatchedArtist
                    };
                    ParseWikipediaWikitext(compWiki, probe);

                    if (probe.MetacriticScore != null || probe.PitchforkScore != null || probe.RollingStoneScore != null || probe.SlantScore != null)
                    {
                        var compResolved = cPage.TryGetProperty("title", out var crt) ? crt.GetString() ?? candTitle : candTitle;
                        resolvedTitle = compResolved;
                        wikitext = compWiki;
                        critics.WikipediaTitle = compResolved;
                        critics.WikipediaUrl = $"https://en.wikipedia.org/wiki/{Uri.EscapeDataString(compResolved.Replace(' ', '_'))}";
                        ParseWikipediaWikitext(compWiki, critics);
                        break;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
        }

        // Dual-engine certification upgrade: merge Lua-rendered HTML certification tables (60+ countries & exact historical thresholds)
        if (wikitext.Contains("Certification Table", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(wikitext, @"^==+\s*Certifications?\b", RegexOptions.IgnoreCase | RegexOptions.Multiline))
        {
            using var certCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            certCts.CancelAfter(5500);
            try
            {
                var renderedRows = await FetchRenderedWikipediaCertTableAsync(resolvedTitle, null, certCts.Token);
                if (renderedRows.Count > 0)
                {
                    MergeRenderedCertRowsIntoCritics(renderedRows, critics);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[CertParse] Rendered cert fetch skipped: {ex.Message}");
            }
        }
    }

    internal static void ParseWikipediaWikitext(string wiki, AlbumCritics critics)
    {
        // 0. Parse original release year & genres from {{Infobox album ...}}
        var infobox = ExtractTemplateBlock(wiki, "Infobox album");
        if (!string.IsNullOrWhiteSpace(infobox))
        {
            var relMatch = Regex.Match(infobox, @"^\s*\|\s*released\s*=\s*([^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline);
            if (relMatch.Success)
            {
                var relVal = relMatch.Groups[1].Value;
                var startDate = Regex.Match(relVal, @"\{\{\s*Start date\s*\|\s*(\d{4})\b", RegexOptions.IgnoreCase);
                if (startDate.Success && int.TryParse(startDate.Groups[1].Value, out var sdYear) && sdYear is >= 1940 and <= 2030)
                {
                    critics.ReleaseYear = sdYear;
                }
                else
                {
                    var anyYear = Regex.Match(relVal, @"\b(19[4-9]\d|20[0-3]\d)\b");
                    if (anyYear.Success && int.TryParse(anyYear.Groups[1].Value, out var yVal))
                    {
                        critics.ReleaseYear = yVal;
                    }
                }
            }

            var parsedGenres = ParseWikipediaGenres(infobox);
            if (parsedGenres.Count > 0)
            {
                critics.Subgenres = parsedGenres;
            }
        }

        // 1. Parse all {{Album ratings}} / {{Music ratings}} / {{Album reviews}} / {{Professional reviews}} templates
        // Classic albums (e.g. Bjork's Post / Homogenic) split Contemporary and Retrospective reviews into two separate boxes;
        // processing all blocks in order lets Contemporary take precedence while Retrospective fills missing publications (e.g. Pitchfork / Slant).
        var ratingBlocks = ExtractAllTemplateBlocks(
            wiki,
            "Album ratings",
            "Music ratings",
            "Album reviews",
            "Professional reviews",
            "Infobox album ratings");
        foreach (var ratingsBlock in ratingBlocks)
        {
            var templateParams = ParseTopLevelTemplateParameters(ratingsBlock);

            // Metacritic from | MC = ... or | aggN = Metacritic + | aggNScore = ...
            if (critics.MetacriticScore == null && templateParams.TryGetValue("mc", out var mcRaw))
            {
                var mcClean = Regex.Replace(mcRaw, @"<!--[\s\S]*?-->|<ref\b[^>]*>[\s\S]*?</ref>|<ref\b[^/>]*/>", " ", RegexOptions.IgnoreCase);
                var mcMatch = Regex.Match(mcClean, @"\b(\d{1,3})\s*(?:/\s*100)?\b");
                if (mcMatch.Success && int.TryParse(mcMatch.Groups[1].Value, out var mcScore) && mcScore is >= 0 and <= 100)
                {
                    critics.MetacriticScore = mcScore;
                }
            }

            if (critics.MetacriticScore == null)
            {
                foreach (var (k, v) in templateParams)
                {
                    var aggM = Regex.Match(k, @"^agg(\d+)$", RegexOptions.IgnoreCase);
                    if (!aggM.Success || !v.Contains("metacritic", StringComparison.OrdinalIgnoreCase)) continue;
                    var idx = aggM.Groups[1].Value;
                    if (templateParams.TryGetValue($"agg{idx}score", out var aggScoreRaw)
                        || templateParams.TryGetValue($"agg{idx}_score", out aggScoreRaw))
                    {
                        var aggClean = Regex.Replace(aggScoreRaw, @"<!--[\s\S]*?-->|<ref\b[^>]*>[\s\S]*?</ref>|<ref\b[^/>]*/>", " ", RegexOptions.IgnoreCase);
                        var mAgg = Regex.Match(aggClean, @"\b(\d{1,3})\s*(?:/\s*100)?\b");
                        if (mAgg.Success && int.TryParse(mAgg.Groups[1].Value, out var aggMc) && aggMc is >= 0 and <= 100)
                        {
                            critics.MetacriticScore = aggMc;
                            break;
                        }
                    }
                }
            }

            if (critics.MetacriticScore == null)
            {
                var inlineMc = Regex.Match(ratingsBlock, @"Metacritic\s*=\s*(\d{1,3})\s*(?:/\s*100)?", RegexOptions.IgnoreCase);
                if (inlineMc.Success && int.TryParse(inlineMc.Groups[1].Value, out var inlineScore) && inlineScore is >= 0 and <= 100)
                {
                    critics.MetacriticScore = inlineScore;
                }
            }

            var revNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var revScores = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (k, v) in templateParams)
            {
                var rn = Regex.Match(k, @"^rev(\d+)$", RegexOptions.IgnoreCase);
                if (rn.Success)
                {
                    revNames[rn.Groups[1].Value] = v;
                    continue;
                }
                var rs = Regex.Match(k, @"^rev(\d+)_?score$", RegexOptions.IgnoreCase);
                if (rs.Success)
                {
                    revScores[rs.Groups[1].Value] = v;
                }
            }

            foreach (var (idx, pubRaw) in revNames)
            {
                if (!revScores.TryGetValue(idx, out var scoreRaw)) continue;
                var pub = pubRaw.ToLowerInvariant();

                if (pub.Contains("pitchfork") && critics.PitchforkScore == null)
                {
                    critics.PitchforkScore = ParseTenPointScore(scoreRaw);
                }
                else if (pub.Contains("rolling stone") && !pub.Contains("australia") && !pub.Contains("germany") && !pub.Contains("france") && critics.RollingStoneScore == null)
                {
                    critics.RollingStoneScore = ParseFiveStarScore(scoreRaw);
                }
                else if (pub.Contains("slant") && critics.SlantScore == null)
                {
                    critics.SlantScore = ParseFiveStarScore(scoreRaw);
                }
            }
        }

        // 2. Fallback Metacritic score & review count from article prose (handles all 3 Wikipedia phrasings)
        var proseWiki = Regex.Replace(wiki, @"<ref\b[^>]*>[\s\S]*?</ref>|<ref\b[^/>]*/>|<!--[\s\S]*?-->", " ", RegexOptions.IgnoreCase);
        proseWiki = Regex.Replace(proseWiki, @"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", "$1");

        // Pattern A: "At Metacritic, which assigns a normalized rating out of 100 ..., received an average score of 86, based on 41 reviews"
        var mcProse = Regex.Match(proseWiki,
            @"Metacritic[^\.\n]{0,260}?(?:(?:weighted\s+)?(?:average|aggregate)\s+(?:score|rating)\s+of|score\s+of|rating\s+of|average\s+of)\s*(\d{1,3})(?:\s*(?:out\s+of\s+100|/\s*100))?(?:[^\.\n]{0,120}?based\s+on\s+(\d{1,3})\s+(?:critic\s+|professional\s+)?reviews?)?",
            RegexOptions.IgnoreCase);
        if (mcProse.Success
            && (mcProse.Groups[2].Success || mcProse.Value.Contains("100", StringComparison.Ordinal))
            && int.TryParse(mcProse.Groups[1].Value, out var proseMcA) && proseMcA is >= 0 and <= 100)
        {
            critics.MetacriticScore ??= proseMcA;
            if (mcProse.Groups[2].Success && int.TryParse(mcProse.Groups[2].Value, out var revCountA))
            {
                critics.MetacriticReviewCount ??= revCountA;
            }
        }

        // Pattern B: "holds a score of 86 out of 100 on the review aggregation website Metacritic, based on 41 reviews"
        if (critics.MetacriticScore == null || critics.MetacriticReviewCount == null)
        {
            var mcRevProse = Regex.Match(proseWiki,
                @"(?:(?:weighted\s+)?(?:average|aggregate)\s+(?:score|rating)\s+of|score\s+of|rating\s+of|average\s+of)\s*(\d{1,3})\s*(?:out\s+of\s+100|/\s*100)[^\.\n]{0,140}?Metacritic(?:[^\.\n]{0,120}?based\s+on\s+(\d{1,3})\s+(?:critic\s+|professional\s+)?reviews?)?",
                RegexOptions.IgnoreCase);
            if (mcRevProse.Success && int.TryParse(mcRevProse.Groups[1].Value, out var proseMcB) && proseMcB is >= 0 and <= 100)
            {
                critics.MetacriticScore ??= proseMcB;
                if (mcRevProse.Groups[2].Success && int.TryParse(mcRevProse.Groups[2].Value, out var revCountB))
                {
                    critics.MetacriticReviewCount ??= revCountB;
                }
            }
        }

        // Pattern C: "Metacritic ... 86/100 ... based on 41 reviews"
        if (critics.MetacriticScore == null || critics.MetacriticReviewCount == null)
        {
            var mcSlashProse = Regex.Match(proseWiki,
                @"Metacritic[^\.\n]{0,140}?\b(\d{1,3})\s*/\s*100\b(?:[^\.\n]{0,120}?based\s+on\s+(\d{1,3})\s+(?:critic\s+|professional\s+)?reviews?)?",
                RegexOptions.IgnoreCase);
            if (mcSlashProse.Success && int.TryParse(mcSlashProse.Groups[1].Value, out var proseMcC) && proseMcC is >= 0 and <= 100)
            {
                critics.MetacriticScore ??= proseMcC;
                if (mcSlashProse.Groups[2].Success && int.TryParse(mcSlashProse.Groups[2].Value, out var revCountC))
                {
                    critics.MetacriticReviewCount ??= revCountC;
                }
            }
        }

        if (critics.MetacriticScore.HasValue && critics.MetacriticScore.Value >= 81)
        {
            if (!critics.MetacriticReviewCount.HasValue || critics.MetacriticReviewCount.Value >= 15)
            {
                critics.MetacriticMustHear = true;
            }
        }

        // 3. Pitchfork Best New Music / Best New Reissue detection (tightened regex to avoid mentioning prior albums)
        if (critics.PitchforkScore.HasValue)
        {
            if (critics.PitchforkScore.Value >= 8.2
                && Regex.IsMatch(wiki, @"Pitchfork[^\n]{0,260}Best New Music|Best New Music[^\n]{0,200}Pitchfork|\|\s*rev\d+Score\s*=[^\r\n]*Best New Music", RegexOptions.IgnoreCase))
            {
                critics.PitchforkBnm = true;
            }
            if (Regex.IsMatch(wiki, @"Pitchfork[^\n]{0,260}Best New Reissue|Best New Reissue[^\n]{0,200}Pitchfork", RegexOptions.IgnoreCase))
            {
                critics.PitchforkBnr = true;
            }
        }

        // 4. Billboard 200 Peak Position, Peak Single-Week Units & Oricon Weekly Album Peak
        critics.Billboard200Peak ??= ParseBillboard200Peak(wiki);
        ParseBillboard200PeakWeekUnits(wiki, critics);
        critics.OriconPeak ??= ParseOriconAlbumPeak(wiki);

        // 4.5 Prose fallback for Slant Magazine
        if (critics.SlantScore == null)
        {
            var slantProse = Regex.Match(wiki, @"Slant Magazine[^\.\n]{0,140}?(\d(?:\.\d)?)\s*(?:out\s+of\s+5|/5|stars)", RegexOptions.IgnoreCase);
            if (slantProse.Success && double.TryParse(slantProse.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var slVal) && slVal is >= 0 and <= 5)
            {
                critics.SlantScore = Math.Round(slVal * 2.0, MidpointRounding.AwayFromZero) / 2.0;
            }
        }

        // 5. Year-end critic lists (strictly excluding commercial Charts / Year-end charts & decade lists!)
        ParseWikipediaYearEndLists(wiki, critics);

        // 6. Grammy Awards parsing
        ParseWikipediaGrammyAwards(wiki, critics);

        // 7. Certified global album sales fallback (for when ChartMasters CSPC is not yet synced)
        ParseWikipediaCertifiedSales(wiki, critics);
    }

    private static readonly Dictionary<string, (long Silver, long Gold, long Platinum, long Diamond)> AlbumCertThresholds =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["United States"] = (0, 500_000, 1_000_000, 10_000_000),
            ["United Kingdom"] = (60_000, 100_000, 300_000, 0),
            ["Canada"] = (0, 40_000, 80_000, 800_000),
            ["Australia"] = (0, 35_000, 70_000, 500_000),
            ["Germany"] = (0, 100_000, 200_000, 750_000),
            ["France"] = (0, 50_000, 100_000, 500_000),
            ["Japan"] = (0, 100_000, 250_000, 1_000_000),
            ["Brazil"] = (0, 20_000, 40_000, 160_000),
            ["Italy"] = (0, 25_000, 50_000, 500_000),
            ["Spain"] = (0, 20_000, 40_000, 0),
            ["New Zealand"] = (0, 7_500, 15_000, 0),
            ["Denmark"] = (0, 10_000, 20_000, 0),
            ["Poland"] = (0, 10_000, 20_000, 100_000),
            ["Netherlands"] = (0, 20_000, 40_000, 0),
            ["Switzerland"] = (0, 10_000, 20_000, 0),
            ["Austria"] = (0, 7_500, 15_000, 0),
            ["Belgium"] = (0, 10_000, 20_000, 0),
            ["Sweden"] = (0, 15_000, 30_000, 0),
            ["Norway"] = (0, 10_000, 20_000, 0),
            ["Mexico"] = (0, 30_000, 60_000, 300_000),
            ["Ireland"] = (0, 7_500, 15_000, 0),
            ["South Korea"] = (0, 0, 250_000, 1_000_000),
            ["Portugal"] = (0, 7_500, 15_000, 0),
            ["Hungary"] = (0, 2_000, 4_000, 0),
            ["Singapore"] = (0, 5_000, 10_000, 0),
            ["Argentina"] = (0, 20_000, 40_000, 250_000),
            ["Hong Kong"] = (0, 10_000, 20_000, 0),
            ["Iceland"] = (0, 2_500, 5_000, 0),
            ["Finland"] = (0, 10_000, 20_000, 0),
            ["Greece"] = (0, 3_000, 6_000, 0),
            ["Chile"] = (0, 5_000, 10_000, 0),
            ["Colombia"] = (0, 10_000, 20_000, 0),
            ["Czech Republic"] = (0, 5_000, 10_000, 0),
            ["Slovakia"] = (0, 2_000, 4_000, 0),
            ["South Africa"] = (0, 15_000, 30_000, 0),
            ["Russia"] = (0, 10_000, 20_000, 0),
            ["Taiwan"] = (0, 15_000, 30_000, 0),
            ["India"] = (0, 75_000, 150_000, 0),
            ["Malaysia"] = (0, 5_000, 10_000, 0),
            ["Philippines"] = (0, 7_500, 15_000, 0),
            ["Thailand"] = (0, 10_000, 20_000, 0),
            ["Indonesia"] = (0, 35_000, 75_000, 0),
            ["Turkey"] = (0, 50_000, 100_000, 0),
            ["Israel"] = (0, 15_000, 30_000, 0),
            ["Uruguay"] = (0, 2_000, 4_000, 0),
            ["Venezuela"] = (0, 5_000, 10_000, 0),
            ["Romania"] = (0, 2_000, 4_000, 0),
            ["China"] = (0, 0, 0, 0),
        };

    internal sealed record RawCertEntry(string Key, string RegionBase, string RegionLabel, string AwardLabel, long Units, bool IsUs);

    private static bool IsSummaryOrInvalidCertRegion(string region)
    {
        if (string.IsNullOrWhiteSpace(region)) return true;
        return Regex.IsMatch(region, @"^(?:worldwide|global|europe|ifpi\s*europe|summaries|streaming|total|sales|region|international|latin\s+america)\b", RegexOptions.IgnoreCase);
    }

    private static string NormalizeCertRegion(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = WebUtility.HtmlDecode(raw);
        s = Regex.Replace(s, @"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", "$1");
        s = Regex.Replace(s, @"\[[0-9a-zA-Z\s]+\]", "");
        s = Regex.Replace(s, @"\s*\([^)]*\)", "");
        s = Regex.Replace(s, @"\s*[""“][^""”]*[""”]\s*$", "");
        s = Regex.Replace(s, @"\s+\b(?:deluxe|special|expanded|reissue|edition|version|complete|collector|anniversary)\b.*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bsales\s+as\s+of\b.*$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\s+", " ").Trim().Trim(',', ';', ':', '-', '—');

        if (s.Equals("UK", StringComparison.OrdinalIgnoreCase) || s.Equals("Great Britain", StringComparison.OrdinalIgnoreCase))
            return "United Kingdom";
        if (s.Equals("US", StringComparison.OrdinalIgnoreCase) || s.Equals("U.S.", StringComparison.OrdinalIgnoreCase) || s.Equals("USA", StringComparison.OrdinalIgnoreCase))
            return "United States";
        if (s.Equals("Korea", StringComparison.OrdinalIgnoreCase) || s.Equals("Republic of Korea", StringComparison.OrdinalIgnoreCase))
            return "South Korea";
        if (s.Equals("Czechia", StringComparison.OrdinalIgnoreCase))
            return "Czech Republic";
        if (s.Equals("Hong Kong SAR", StringComparison.OrdinalIgnoreCase))
            return "Hong Kong";
        if (s.Equals("Slovak Republic", StringComparison.OrdinalIgnoreCase))
            return "Slovakia";
        return s;
    }

    internal static string FormatRiajAwardZh(string rawAward, int mult = 1)
    {
        if (string.IsNullOrWhiteSpace(rawAward)) return string.Empty;
        var aw = rawAward.ToLowerInvariant();
        var xm = Regex.Match(aw, @"(\d+)\s*[×x]");
        if (xm.Success && int.TryParse(xm.Groups[1].Value, out var parsed) && parsed >= 1)
            mult = parsed;

        if (aw.Contains("million") || aw.Contains("diamond"))
            return mult > 1 ? $"{mult}× 百万" : "百万";
        if (aw.Contains("platinum"))
            return mult > 1 ? $"{mult}× 白金" : "白金";
        if (aw.Contains("gold"))
            return mult > 1 ? $"{mult}× 金唱片" : "金唱片";
        return string.Empty;
    }

    private static string FormatCertAwardZh(string rawAward, int mult = 1, bool fromSalesOnly = false, bool isJapan = false)
    {
        if (fromSalesOnly || string.IsNullOrWhiteSpace(rawAward) || rawAward is "—" or "-" or "–")
            return "实销";
        if (isJapan)
        {
            var riajLabel = FormatRiajAwardZh(rawAward, mult);
            if (!string.IsNullOrEmpty(riajLabel)) return riajLabel;
        }
        var aw = rawAward.ToLowerInvariant();
        var xm = Regex.Match(aw, @"(\d+)\s*[×x]");
        if (xm.Success && int.TryParse(xm.Groups[1].Value, out var parsed) && parsed >= 1)
            mult = parsed;

        if (aw.Contains("diamond") && aw.Contains("platinum"))
            return mult > 1 ? $"{mult}× 钻石+白金" : "钻石+白金";
        if (aw.Contains("platinum") && aw.Contains("gold"))
            return mult > 1 ? $"{mult}× 白金+金" : "白金+金";
        if (aw.Contains("diamond") || aw.Contains("million"))
            return mult > 1 ? $"{mult}× 钻石" : "钻石";
        if (aw.Contains("platinum"))
            return mult > 1 ? $"{mult}× 白金" : "白金";
        if (aw.Contains("gold"))
            return mult > 1 ? $"{mult}× 金唱片" : "金唱片";
        if (aw.Contains("silver"))
            return mult > 1 ? $"{mult}× 银唱片" : "银唱片";
        return "实销";
    }

    private static string FormatUsAwardZh(string rawAward, int mult = 1)
    {
        var label = FormatCertAwardZh(rawAward, mult, false);
        return label == "实销" ? string.Empty : $"US {label}";
    }

    private static string NormalizeEditionTag(string? note, bool isDigital)
    {
        var raw = (note ?? string.Empty).Trim().Trim('"', '\'', '“', '”');
        if (string.IsNullOrWhiteSpace(raw))
            return isDigital ? "Digital" : string.Empty;
        if (Regex.IsMatch(raw, @"deluxe|special|expanded|reissue|edition|version|complete|platinum|collector|digital|anniversary", RegexOptions.IgnoreCase))
        {
            var shortTag = Regex.Replace(raw, @"\s+", " ");
            return shortTag.Length > 28 ? shortTag[..28].Trim() : shortTag;
        }
        return string.Empty;
    }

    private static void UpsertCertEntry(Dictionary<string, RawCertEntry> map, RawCertEntry candidate)
    {
        if (candidate.Units <= 0 || IsSummaryOrInvalidCertRegion(candidate.RegionBase)) return;
        if (!map.TryGetValue(candidate.Key, out var prev))
        {
            map[candidate.Key] = candidate;
            return;
        }
        var bestUnits = Math.Max(prev.Units, candidate.Units);
        var bestAward = prev.AwardLabel;
        if (candidate.Units > prev.Units && candidate.AwardLabel != "实销")
            bestAward = candidate.AwardLabel;
        else if (candidate.Units == prev.Units && prev.AwardLabel == "实销" && candidate.AwardLabel != "实销")
            bestAward = candidate.AwardLabel;
        map[candidate.Key] = prev with { Units = bestUnits, AwardLabel = bestAward };
    }

    private static void FinalizeCertSales(Dictionary<string, RawCertEntry> merged, string? usAward, AlbumCritics critics)
    {
        var breakdown = merged.Values
            .OrderByDescending(x => x.Units)
            .Select(x => new RegionCertification
            {
                Region = x.RegionLabel,
                Award = x.AwardLabel,
                Units = x.Units
            })
            .ToList();

        long total = breakdown.Sum(x => x.Units);
        if (total >= 10_000)
        {
            critics.CertifiedSalesUnits = total;
            critics.CertifiedSalesRegions = merged.Values
                .Select(x => x.RegionBase)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Count();
            critics.CertifiedUsAward = string.IsNullOrWhiteSpace(usAward) ? null : usAward;
            critics.CertifiedSalesBreakdown = breakdown;
        }
    }

    internal sealed record RawRiajCert(string AwardLabel, long Units, string? CertDate);

    internal static void ParseWikipediaCertifiedSales(string wiki, AlbumCritics critics)
    {
        var entries = ParseWikipediaCertifiedSalesFromWikitext(wiki, out var usAward, out var usReportedSales, out var riaj);
        if (usReportedSales is >= 10_000) critics.UsReportedSales = usReportedSales;
        if (riaj != null && (critics.RiajUnits == null || riaj.Units >= critics.RiajUnits.Value))
        {
            critics.RiajAward = riaj.AwardLabel;
            critics.RiajUnits = riaj.Units;
            critics.RiajCertDate = riaj.CertDate ?? critics.RiajCertDate;
        }
        FinalizeCertSales(entries, usAward, critics);
    }

    internal static Dictionary<string, RawCertEntry> ParseWikipediaCertifiedSalesFromWikitext(string wiki, out string? usAward, out long? usReportedSales)
        => ParseWikipediaCertifiedSalesFromWikitext(wiki, out usAward, out usReportedSales, out _);

    internal static Dictionary<string, RawCertEntry> ParseWikipediaCertifiedSalesFromWikitext(string wiki, out string? usAward, out long? usReportedSales, out RawRiajCert? riajCert)
    {
        var map = new Dictionary<string, RawCertEntry>(StringComparer.OrdinalIgnoreCase);
        usAward = null;
        usReportedSales = null;
        riajCert = null;
        RawRiajCert? bestRiajPhysical = null;
        RawRiajCert? bestRiajDigital = null;
        if (string.IsNullOrWhiteSpace(wiki)) return map;

        int pos = 0;
        while (pos < wiki.Length)
        {
            var entryIdx = wiki.IndexOf("{{Certification Table Entry", pos, StringComparison.OrdinalIgnoreCase);
            if (entryIdx < 0) break;
            var endIdx = FindMatchingTemplateEnd(wiki, entryIdx);
            if (endIdx <= entryIdx) break;

            var entry = wiki[entryIdx..endIdx];
            pos = endIdx;

            var typeVal = GetTemplateParam(entry, "type");
            if (!string.IsNullOrWhiteSpace(typeVal)
                && Regex.IsMatch(typeVal, @"single|song|video|dvd|ringtone|stream", RegexOptions.IgnoreCase))
            {
                continue;
            }

            var rawRegion = GetTemplateParam(entry, "region");
            var region = NormalizeCertRegion(rawRegion ?? string.Empty);
            if (IsSummaryOrInvalidCertRegion(region)) continue;

            var noteVal = GetTemplateParam(entry, "note");
            var digitalVal = GetTemplateParam(entry, "digital");
            bool isDigital = string.Equals(digitalVal, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(digitalVal, "yes", StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(noteVal) && noteVal.Contains("digital", StringComparison.OrdinalIgnoreCase));
            var edTag = NormalizeEditionTag(noteVal, isDigital);
            var key = string.IsNullOrEmpty(edTag) ? region : $"{region}|{edTag}";
            var regionLabel = string.IsNullOrEmpty(edTag) ? region : $"{region} ({edTag})";

            var award = GetTemplateParam(entry, "award")?.Trim() ?? string.Empty;
            var numStr = GetTemplateParam(entry, "number")?.Trim();
            int mult = 1;
            if (!string.IsNullOrWhiteSpace(numStr) && int.TryParse(numStr, out var parsedNum) && parsedNum is >= 1 and <= 100)
            {
                mult = parsedNum;
            }

            bool isJapan = region.Equals("Japan", StringComparison.OrdinalIgnoreCase);
            int? certYear = null;
            int? certMonth = null;
            if (isJapan)
            {
                var cyStr = GetTemplateParam(entry, "certyear")?.Trim();
                var cmStr = GetTemplateParam(entry, "certmonth")?.Trim();
                if (int.TryParse(cyStr, out var cy) && cy is >= 1989 and <= 2035) certYear = cy;
                if (int.TryParse(cmStr, out var cm) && cm is >= 1 and <= 12) certMonth = cm;
            }

            long units = 0;
            if (isJapan && !string.IsNullOrWhiteSpace(award))
            {
                var aw = award.ToLowerInvariant();
                bool isPreJuly2003 = certYear.HasValue && (certYear.Value < 2003 || (certYear.Value == 2003 && certMonth.HasValue && certMonth.Value < 7));
                long riajGold = isPreJuly2003 ? 200_000 : 100_000;
                long riajPlat = isPreJuly2003 ? 400_000 : 250_000;
                long riajMill = 1_000_000;
                long riajUnits = 0;
                if (aw.Contains("million") || aw.Contains("diamond"))
                    riajUnits = riajMill * mult;
                else if (aw.Contains("platinum"))
                    riajUnits = riajPlat * mult;
                else if (aw.Contains("gold"))
                    riajUnits = riajGold * mult;

                if (riajUnits > 0)
                {
                    units = riajUnits;
                    var riajAwardLabel = FormatRiajAwardZh(award, mult);
                    if (!string.IsNullOrEmpty(riajAwardLabel))
                    {
                        string? certDate = certYear.HasValue
                            ? (certMonth.HasValue ? $"{certYear.Value:D4}-{certMonth.Value:D2}" : $"{certYear.Value:D4}")
                            : null;
                        var candidateRiaj = new RawRiajCert(riajAwardLabel, riajUnits, certDate);
                        if (isDigital)
                        {
                            if (bestRiajDigital == null || riajUnits > bestRiajDigital.Units)
                                bestRiajDigital = candidateRiaj;
                        }
                        else
                        {
                            if (bestRiajPhysical == null || riajUnits > bestRiajPhysical.Units)
                                bestRiajPhysical = candidateRiaj;
                        }
                    }
                }
            }
            else if (AlbumCertThresholds.TryGetValue(region, out var th) && !string.IsNullOrWhiteSpace(award))
            {
                var aw = award.ToLowerInvariant();
                if (aw.Contains("diamond") && aw.Contains("platinum") && th.Diamond > 0)
                    units = th.Diamond * mult + th.Platinum;
                else if (aw.Contains("platinum") && aw.Contains("gold") && th.Platinum > 0)
                    units = th.Platinum * mult + th.Gold;
                else if ((aw.Contains("diamond") || aw.Contains("million")) && th.Diamond > 0)
                    units = th.Diamond * mult;
                else if (aw.Contains("platinum") && th.Platinum > 0)
                    units = th.Platinum * mult;
                else if (aw.Contains("gold") && th.Gold > 0)
                    units = th.Gold * mult;
                else if (aw.Contains("silver") && th.Silver > 0)
                    units = th.Silver * mult;
            }

            var salesStr = GetTemplateParam(entry, "salesamount");
            long reportedSalesUnits = 0;
            if (!string.IsNullOrWhiteSpace(salesStr))
            {
                var cleanedSales = Regex.Replace(salesStr, @"<[^>]+>|\{\{[^{}]*\}\}", "");
                foreach (Match sm in Regex.Matches(cleanedSales, @"\b(\d{1,3}(?:,\d{3})+|\d{4,9})\b"))
                {
                    if (long.TryParse(sm.Groups[1].Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var exactUnits)
                        && exactUnits < 200_000_000)
                    {
                        if (exactUnits > reportedSalesUnits) reportedSalesUnits = exactUnits;
                        if (exactUnits > units) units = exactUnits;
                    }
                }
            }

            var awardLabel = FormatCertAwardZh(award, mult, string.IsNullOrWhiteSpace(award), isJapan);
            bool isUs = region.Equals("United States", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(edTag);
            if (isUs && reportedSalesUnits >= 10_000)
            {
                usReportedSales = Math.Max(usReportedSales ?? 0, reportedSalesUnits);
            }
            if (units > 0)
            {
                UpsertCertEntry(map, new RawCertEntry(key, region, regionLabel, awardLabel, units, isUs));
            }

            if (isUs && !string.IsNullOrWhiteSpace(award))
            {
                var formattedUs = FormatUsAwardZh(award, mult);
                if (!string.IsNullOrEmpty(formattedUs)) usAward = formattedUs;
            }
        }

        riajCert = bestRiajPhysical ?? bestRiajDigital;
        return map;
    }

    private async Task<string?> FetchCertSectionIndexSafeAsync(string sectionsUrl, CancellationToken ct)
    {
        try
        {
            using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            localCts.CancelAfter(5000);
            using var secResp = await SendWikipediaGetAsync(sectionsUrl, localCts.Token, allowRateLimitRetry: false);
            if (!secResp.IsSuccessStatusCode) return null;

            using var secStream = await secResp.Content.ReadAsStreamAsync(localCts.Token);
            using var secDoc = await JsonDocument.ParseAsync(secStream, cancellationToken: localCts.Token);
            if (!secDoc.RootElement.TryGetProperty("parse", out var pEl) || !pEl.TryGetProperty("sections", out var secArr))
                return null;

            foreach (var sec in secArr.EnumerateArray())
            {
                var line = sec.TryGetProperty("line", out var lEl) ? lEl.GetString() ?? "" : "";
                if (Regex.IsMatch(line, @"\bcertif", RegexOptions.IgnoreCase)
                    && !Regex.IsMatch(line, @"\b(?:single|song|track|video)\b", RegexOptions.IgnoreCase))
                {
                    return sec.TryGetProperty("index", out var iEl) ? iEl.ToString() : null;
                }
            }
        }
        catch { }
        return null;
    }

    private async Task<List<RawCertEntry>> FetchRenderedWikipediaCertTableAsync(string pageTitle, string? prefetchedCertIdx, CancellationToken ct)
    {
        var results = new List<RawCertEntry>();
        var certIdx = prefetchedCertIdx;
        if (string.IsNullOrWhiteSpace(certIdx))
        {
            var sectionsUrl = $"https://en.wikipedia.org/w/api.php?action=parse&page={Uri.EscapeDataString(pageTitle)}&prop=sections&format=json&redirects=1";
            certIdx = await FetchCertSectionIndexSafeAsync(sectionsUrl, ct);
        }
        if (string.IsNullOrWhiteSpace(certIdx)) return results;

        var parseUrl = $"https://en.wikipedia.org/w/api.php?action=parse&page={Uri.EscapeDataString(pageTitle)}&prop=text&section={Uri.EscapeDataString(certIdx)}&format=json&redirects=1";
        using var htmlResp = await SendWikipediaGetAsync(parseUrl, ct, allowRateLimitRetry: false);
        if (!htmlResp.IsSuccessStatusCode) return results;

        using var htmlStream = await htmlResp.Content.ReadAsStreamAsync(ct);
        using var htmlDoc = await JsonDocument.ParseAsync(htmlStream, cancellationToken: ct);
        if (!htmlDoc.RootElement.TryGetProperty("parse", out var hpEl)
            || !hpEl.TryGetProperty("text", out var txtEl)
            || !txtEl.TryGetProperty("*", out var starEl))
        {
            return results;
        }

        var html = starEl.GetString() ?? string.Empty;
        return ParseRenderedCertTableHtml(html);
    }

    internal static List<RawCertEntry> ParseRenderedCertTableHtml(string html)
    {
        var results = new List<RawCertEntry>();
        if (string.IsNullOrWhiteSpace(html)) return results;

        foreach (Match tbl in Regex.Matches(html, @"<table\b[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase))
        {
            var tableHtml = tbl.Groups[1].Value;
            var capMatch = Regex.Match(tableHtml, @"<caption\b[^>]*>([\s\S]*?)</caption>", RegexOptions.IgnoreCase);
            if (capMatch.Success)
            {
                var cap = Regex.Replace(WebUtility.HtmlDecode(capMatch.Groups[1].Value), @"<[^>]+>", "");
                if (Regex.IsMatch(cap, @"\b(?:single|song|track|video)\b", RegexOptions.IgnoreCase))
                    continue;
            }

            bool looksLikeCertTable = Regex.IsMatch(tableHtml, @"Certified\s+units|Certification", RegexOptions.IgnoreCase);
            if (!looksLikeCertTable) continue;

            bool inNonAlbumSubsection = false;
            foreach (Match rm in Regex.Matches(tableHtml, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase))
            {
                var rowHtml = rm.Groups[1].Value;
                if (Regex.IsMatch(rowHtml, @"colspan\s*=", RegexOptions.IgnoreCase))
                {
                    var subHeader = CleanHtmlCellText(rowHtml);
                    if (Regex.IsMatch(subHeader, @"^(?:video|videos|dvd|dvds|music\s+video|single|singles|song|songs|ringtone|streaming)\b", RegexOptions.IgnoreCase))
                    {
                        inNonAlbumSubsection = true;
                    }
                    else if (Regex.IsMatch(subHeader, @"^(?:album|albums|lp|summaries)\b", RegexOptions.IgnoreCase))
                    {
                        inNonAlbumSubsection = false;
                    }
                    continue;
                }
                if (inNonAlbumSubsection) continue;

                var cells = Regex.Matches(rowHtml, @"<t[dh]\b[^>]*>([\s\S]*?)</t[dh]>", RegexOptions.IgnoreCase);
                if (cells.Count < 3) continue;

                var c0Raw = CleanHtmlCellText(cells[0].Groups[1].Value);
                var c1Raw = CleanHtmlCellText(cells[1].Groups[1].Value);
                var c2Raw = CleanHtmlCellText(cells[2].Groups[1].Value);

                if (string.IsNullOrWhiteSpace(c0Raw) || c0Raw.Equals("Region", StringComparison.OrdinalIgnoreCase))
                    continue;

                // Extract optional edition subtitle after the org parentheses (e.g. "Brazil (Pro-Música Brasil) Deluxe")
                string? edNote = null;
                var afterParen = Regex.Match(c0Raw, @"\)\s*(.+)$");
                if (afterParen.Success)
                {
                    var tail = afterParen.Groups[1].Value.Trim().Trim('"', '\'', '“', '”');
                    if (Regex.IsMatch(tail, @"deluxe|special|expanded|reissue|edition|version|complete|collector|digital|anniversary", RegexOptions.IgnoreCase))
                        edNote = tail.Length > 28 ? tail[..28].Trim() : tail;
                }

                var regionBase = NormalizeCertRegion(c0Raw);
                if (IsSummaryOrInvalidCertRegion(regionBase)) continue;

                long maxUnits = 0;
                foreach (Match nm in Regex.Matches(c2Raw, @"\b(\d{1,3}(?:,\d{3})+|\d{4,9})\b"))
                {
                    if (long.TryParse(nm.Groups[1].Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val)
                        && val > maxUnits && val < 200_000_000)
                    {
                        maxUnits = val;
                    }
                }
                if (maxUnits < 1_000) continue;

                var key = string.IsNullOrEmpty(edNote) ? regionBase : $"{regionBase}|{edNote}";
                var regionLabel = string.IsNullOrEmpty(edNote) ? regionBase : $"{regionBase} ({edNote})";
                var awardLabel = FormatCertAwardZh(c1Raw, 1, string.IsNullOrWhiteSpace(c1Raw) || c1Raw is "—" or "-" or "–", regionBase.Equals("Japan", StringComparison.OrdinalIgnoreCase));
                bool isUs = regionBase.Equals("United States", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(edNote);

                results.Add(new RawCertEntry(key, regionBase, regionLabel, awardLabel, maxUnits, isUs));
            }
        }

        return results;
    }

    private static string CleanHtmlCellText(string htmlCell)
    {
        var s = Regex.Replace(htmlCell, @"<sup\b[^>]*>[\s\S]*?</sup>", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<br\s*/?>", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "");
        s = WebUtility.HtmlDecode(s);
        s = Regex.Replace(s, @"\[[0-9a-zA-Z\s]+\]", "");
        s = s.Replace("‡", "").Replace("*", "").Replace("^", "").Replace("†", "");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    internal static void MergeRenderedCertRowsIntoCritics(List<RawCertEntry> renderedRows, AlbumCritics critics)
    {
        var merged = new Dictionary<string, RawCertEntry>(StringComparer.OrdinalIgnoreCase);
        string? usAward = critics.CertifiedUsAward;

        // Seed from existing wikitext breakdown (preserving multi-edition entries & award multipliers)
        if (critics.CertifiedSalesBreakdown != null)
        {
            foreach (var b in critics.CertifiedSalesBreakdown)
            {
                var baseReg = NormalizeCertRegion(b.Region);
                var paren = Regex.Match(b.Region, @"\(([^)]+)\)\s*$");
                var ed = paren.Success ? paren.Groups[1].Value.Trim() : string.Empty;
                var key = string.IsNullOrEmpty(ed) ? baseReg : $"{baseReg}|{ed}";
                bool isUs = baseReg.Equals("United States", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(ed);
                UpsertCertEntry(merged, new RawCertEntry(key, baseReg, b.Region, b.Award, b.Units, isUs));
            }
        }

        // Merge Lua-rendered HTML rows (exact historical thresholds + 60+ regions), taking MAX units per (region, edition)
        foreach (var r in renderedRows)
        {
            // Match case-insensitively by exact key; if edition differs only by formatting, keep clean key
            UpsertCertEntry(merged, r);
            if (r.IsUs && string.IsNullOrWhiteSpace(usAward) && r.AwardLabel != "实销")
            {
                usAward = $"US {r.AwardLabel}";
            }
        }

        FinalizeCertSales(merged, usAward, critics);

        if (critics.RiajUnits == null)
        {
            var jpRow = renderedRows
                .Where(r => r.RegionBase.Equals("Japan", StringComparison.OrdinalIgnoreCase) && r.AwardLabel != "实销" && r.Units > 0)
                .OrderBy(r => r.RegionLabel.Contains("Digital", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(r => r.Units)
                .FirstOrDefault();
            if (jpRow != null)
            {
                critics.RiajAward = jpRow.AwardLabel.Replace("钻石", "百万");
                critics.RiajUnits = jpRow.Units;
            }
        }
    }

    private static string? GetTemplateParam(string template, string paramName)
    {
        if (string.IsNullOrEmpty(template) || string.IsNullOrEmpty(paramName)) return null;
        int start = template.StartsWith("{{", StringComparison.Ordinal) ? 2 : 0;
        int end = template.EndsWith("}}", StringComparison.Ordinal) ? template.Length - 2 : template.Length;

        int braceDepth = 0;
        int bracketDepth = 0;
        int segStart = -1;

        for (int i = start; i <= end; i++)
        {
            bool atEnd = i == end;
            if (!atEnd)
            {
                if (i + 1 < end && template[i] == '{' && template[i + 1] == '{') { braceDepth++; i++; continue; }
                if (i + 1 < end && template[i] == '}' && template[i + 1] == '}') { if (braceDepth > 0) braceDepth--; i++; continue; }
                if (i + 1 < end && template[i] == '[' && template[i + 1] == '[') { bracketDepth++; i++; continue; }
                if (i + 1 < end && template[i] == ']' && template[i + 1] == ']') { if (bracketDepth > 0) bracketDepth--; i++; continue; }
            }

            if (atEnd || (braceDepth == 0 && bracketDepth == 0 && template[i] == '|'))
            {
                if (segStart >= 0 && i > segStart)
                {
                    var seg = template[segStart..i];
                    var eq = seg.IndexOf('=');
                    if (eq > 0)
                    {
                        var k = seg[..eq].Trim();
                        if (k.Equals(paramName, StringComparison.OrdinalIgnoreCase))
                        {
                            return seg[(eq + 1)..].Trim();
                        }
                    }
                }
                segStart = i + 1;
            }
        }

        return null;
    }

    private static readonly HashSet<string> TopLevelGenres = new(StringComparer.OrdinalIgnoreCase)
    {
        "Hip-Hop", "Rock", "Pop", "Electronic", "Alternative", "R&B / Soul", "R&B", "Soul",
        "Jazz", "Folk", "Country", "Metal", "Classical", "Blues", "Reggae", "Latin", "Punk",
        "Soundtrack", "Indie", "Experimental", "Ambient", "Funk", "Gospel", "World"
    };

    private static readonly (string Pattern, string Normalized)[] GenreCasingRules =
    {
        ("r&b/soul", "R&B / Soul"),
        ("r&b / soul", "R&B / Soul"),
        ("r&b", "R&B"),
        ("rhythm and blues", "R&B"),
        ("hip-hop/rap", "Hip-Hop"),
        ("hip hop", "Hip-Hop"),
        ("hip-hop", "Hip-Hop"),
        ("idm", "IDM"),
        ("edm", "EDM"),
        ("ebm", "EBM"),
        ("mpb", "MPB"),
        ("uk garage", "UK Garage"),
        ("uk drill", "UK Drill"),
        ("uk bass", "UK Bass"),
        ("g-funk", "G-Funk"),
        ("p-funk", "P-Funk"),
        ("lo-fi", "Lo-Fi"),
        ("hi-nrg", "Hi-NRG"),
        ("k-pop", "K-Pop"),
        ("j-pop", "J-Pop"),
        ("c-pop", "C-Pop"),
        ("synth-pop", "Synth-Pop"),
        ("synthpop", "Synth-Pop"),
        ("post-punk", "Post-Punk"),
        ("post-rock", "Post-Rock"),
        ("post-hardcore", "Post-Hardcore"),
        ("post-bop", "Post-Bop"),
        ("post-disco", "Post-Disco"),
        ("neo-soul", "Neo-Soul"),
        ("neo soul", "Neo-Soul"),
        ("alt-country", "Alt-Country"),
        ("trip hop", "Trip-Hop"),
        ("trip-hop", "Trip-Hop"),
        ("nu-disco", "Nu-Disco"),
        ("nu jazz", "Nu Jazz"),
        ("nu metal", "Nu Metal"),
        ("dj", "DJ"),
        ("dnb", "Drum & Bass"),
        ("drum and bass", "Drum & Bass"),
        ("drum & bass", "Drum & Bass"),
        ("singer/songwriter", "Singer-Songwriter"),
        ("afropop", "Afropop"),
        ("afrobeat", "Afrobeat"),
        ("afrobeats", "Afrobeats"),
        ("bossa nova", "Bossa Nova"),
        ("shoegaze", "Shoegaze"),
        ("dream pop", "Dream Pop"),
        ("jazz rap", "Jazz Rap"),
        ("conscious hip hop", "Conscious Hip-Hop"),
        ("conscious hip-hop", "Conscious Hip-Hop")
    };

    public static List<string> ParseWikipediaGenres(string infobox)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(infobox)) return results;

        var rawField = ExtractInfoboxField(infobox, "genre");
        if (string.IsNullOrWhiteSpace(rawField)) return results;

        // 1. Strip HTML comments and <ref> tags
        var text = Regex.Replace(rawField, @"<!--[\s\S]*?-->", " ");
        text = Regex.Replace(text, @"<ref\b[^>]*/>", " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<ref\b[^>]*>[\s\S]*?</ref>", " ", RegexOptions.IgnoreCase);

        // 2. Strip citation/note templates recursively (handles nested {{cite web|...}})
        text = StripNamedTemplates(text, new[] { "sfn", "efn", "refn", "cn", "citation needed", "cite", "cite web", "cite news", "cite book", "cite magazine", "cite journal", "notetag", "better source", "verify", "disputed" });

        // 3. Unwrap list & formatting templates (flatlist, hlist, ubl, plainlist, etc.)
        text = UnwrapListTemplates(text);

        // 4. Replace remaining stray templates like {{small|...}} or drop empty {{...}}
        text = Regex.Replace(text, @"\{\{[^{}]*\}\}", " ");

        // 5. Convert wiki links [[Target|Display]] -> Display, [[Target]] -> Target
        text = Regex.Replace(text, @"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", "$1");

        // 6. Strip HTML tags (preserving <br> as delimiter) & decode entities
        text = Regex.Replace(text, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);

        // 7. Split by list markers & common separators
        text = text.Replace("''", "").Replace("\r\n", "\n").Replace('\r', '\n');
        var rawTokens = Regex.Split(text, @"(?:\n\s*[\*•·]\s*|\n+|[\|•·;,]|(?<!\bR)\s*/\s*)");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tok in rawTokens)
        {
            var cleaned = CleanGenreToken(tok);
            if (string.IsNullOrWhiteSpace(cleaned)) continue;

            var compact = CanonicalGenreKey(cleaned);
            if (string.IsNullOrEmpty(compact) || !seen.Add(compact)) continue;

            results.Add(NormalizeGenreDisplay(cleaned));
        }

        return results;
    }

    public static (string? Primary, List<string> Subgenres) ResolveGenreHierarchy(
        string? itunesGenre,
        IReadOnlyList<string>? rawGenres,
        string? offlineGenre = null)
    {
        string? primary = NormalizeItunesGenre(itunesGenre);
        var candidates = new List<string>();

        if (rawGenres != null && rawGenres.Count > 0)
        {
            foreach (var g in rawGenres)
            {
                var c = CleanGenreToken(g);
                if (!string.IsNullOrWhiteSpace(c)) candidates.Add(NormalizeGenreDisplay(c));
            }
        }
        else if (!string.IsNullOrWhiteSpace(offlineGenre))
        {
            foreach (var part in Regex.Split(offlineGenre, @"[/,、]+"))
            {
                var c = part.Trim();
                if (!string.IsNullOrWhiteSpace(c)) candidates.Add(c);
            }
        }

        // Deduplicate candidates
        var deduped = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            var key = CanonicalGenreKey(c);
            if (!string.IsNullOrEmpty(key) && seen.Add(key))
            {
                deduped.Add(c);
            }
        }

        // If no iTunes primary genre, infer from Wikipedia list or deterministic parent-genre map
        if (string.IsNullOrWhiteSpace(primary) && deduped.Count > 0)
        {
            var firstTop = deduped.FirstOrDefault(x => TopLevelGenres.Contains(x));
            if (firstTop != null)
            {
                primary = firstTop;
            }
            else
            {
                primary = InferParentGenre(deduped[0]) ?? deduped[0];
            }
        }

        var subgenres = new List<string>();
        var primaryKey = string.IsNullOrWhiteSpace(primary) ? string.Empty : CanonicalGenreKey(primary);
        foreach (var item in deduped)
        {
            var key = CanonicalGenreKey(item);
            if (!string.IsNullOrEmpty(primaryKey) && IsSameGenreBucket(primaryKey, key))
            {
                continue;
            }
            subgenres.Add(item);
            if (subgenres.Count >= 6) break;
        }

        return (primary, subgenres);
    }

    private static string? NormalizeItunesGenre(string? itunesGenre)
    {
        if (string.IsNullOrWhiteSpace(itunesGenre)) return null;
        var g = itunesGenre.Trim();
        if (g.Equals("Music", StringComparison.OrdinalIgnoreCase)
            || g.Equals("Worldwide", StringComparison.OrdinalIgnoreCase)
            || g.Equals("Undefined", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return NormalizeGenreDisplay(g);
    }

    private static bool IsSameGenreBucket(string primaryKey, string itemKey)
    {
        if (primaryKey == itemKey) return true;
        if (primaryKey == "hiphop" && itemKey is "hiphoprap" or "rap" or "hiphopmusic") return true;
        if (primaryKey == "rbsoul" && itemKey is "rb" or "rhythmblues" or "rhythmandblues") return true;
        if (primaryKey == "alternative" && itemKey is "alt" or "alternativemusic") return true;
        return false;
    }

    private static string? InferParentGenre(string subgenre)
    {
        var lower = subgenre.ToLowerInvariant();
        if (lower.Contains("hip-hop") || lower.Contains("hip hop") || lower.Contains("rap") || lower.Contains("trap") || lower.Contains("boom bap") || lower.Contains("drill"))
            return "Hip-Hop";
        if (lower.Contains("neo-soul") || lower.Contains("soul") || lower.Contains("funk") || lower.Contains("r&b") || lower.Contains("motown") || lower.Contains("quiet storm"))
            return "R&B / Soul";
        if (lower.Contains("idm") || lower.Contains("ambient") || lower.Contains("house") || lower.Contains("techno") || lower.Contains("dubstep") || lower.Contains("garage") || lower.Contains("drum & bass") || lower.Contains("drum and bass") || lower.Contains("electron") || lower.Contains("microsound") || lower.Contains("plunderphonics") || lower.Contains("trip-hop") || lower.Contains("synthwave") || lower.Contains("trance") || lower.Contains("electro"))
            return "Electronic";
        if (lower.Contains("metal"))
            return "Metal";
        if (lower.Contains("jazz") || lower.Contains("bebop") || lower.Contains("bossa nova"))
            return "Jazz";
        if (lower.Contains("folk") || lower.Contains("americana"))
            return "Folk";
        if (lower.Contains("country"))
            return "Country";
        if (lower.Contains("pop"))
            return "Pop";
        if (lower.Contains("rock") || lower.Contains("punk") || lower.Contains("shoegaze") || lower.Contains("grunge") || lower.Contains("krautrock"))
            return "Rock";
        if (lower.Contains("classical") || lower.Contains("minimalism") || lower.Contains("orchestral"))
            return "Classical";
        if (lower.Contains("reggae") || lower.Contains("dub") || lower.Contains("dancehall") || lower.Contains("ska"))
            return "Reggae";
        if (lower.Contains("latin") || lower.Contains("salsa") || lower.Contains("reggaeton") || lower.Contains("mpb"))
            return "Latin";
        return null;
    }

    private static string CleanGenreToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = raw.Trim();
        // Remove leading bullets/list parameters
        s = Regex.Replace(s, @"^[\*\-•·\s]+", "");
        // Skip template key=value params such as "class=nowrap", "list_style=...", "indent=1"
        if (Regex.IsMatch(s, @"^(class|style|title|indent|list_style|content_style|header|collapsed|1|2)\s*=", RegexOptions.IgnoreCase))
            return string.Empty;
        // Strip trailing parenthetical qualifiers like "(early)", "(later)", "(disputed)"
        s = Regex.Replace(s, @"\s*\([^)]{1,28}\)\s*$", "").Trim();
        s = s.Trim(' ', '.', ',', ';', ':', '-', '–', '—', '"', '\'', '(', ')', '[', ']');
        s = Regex.Replace(s, @"\s+", " ");
        if (s.Length < 2 || s.Length > 38) return string.Empty;
        if (Regex.IsMatch(s, @"^\d+$")) return string.Empty;
        if (Regex.IsMatch(s, @"^(etc|various|none|unknown|see text|n/a|music)$", RegexOptions.IgnoreCase)) return string.Empty;
        return s;
    }

    private static string CanonicalGenreKey(string s)
    {
        return Regex.Replace(s.ToLowerInvariant(), @"[\s\-/&]+", "");
    }

    private static string NormalizeGenreDisplay(string s)
    {
        var lower = s.Trim().ToLowerInvariant();
        foreach (var (pattern, normalized) in GenreCasingRules)
        {
            if (lower == pattern) return normalized;
        }
        // Preserve strings containing non-ASCII (e.g. Chinese genres from mtc_2000s.json)
        if (s.Any(ch => ch > 127)) return s.Trim();

        // Title-case Latin words while preserving known uppercase acronyms and hyphenated words
        var parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = TitleCaseSegment(parts[i], isFirst: i == 0);
        }
        return string.Join(' ', parts);
    }

    private static string TitleCaseSegment(string word, bool isFirst)
    {
        if (word.Contains('-'))
        {
            return string.Join('-', word.Split('-').Select((sub, idx) => TitleCaseWord(sub, isFirst && idx == 0)));
        }
        return TitleCaseWord(word, isFirst);
    }

    private static string TitleCaseWord(string word, bool isFirst)
    {
        if (string.IsNullOrEmpty(word)) return word;
        var lower = word.ToLowerInvariant();
        if (lower is "r&b" or "idm" or "edm" or "ebm" or "mpb" or "uk" or "us" or "dj" or "mc" or "ny" or "la" or "dnb" or "ska")
            return word.ToUpperInvariant();
        if (!isFirst && lower is "and" or "of" or "the" or "in" or "on" or "to")
            return lower;
        if (char.IsLetter(word[0]))
            return char.ToUpperInvariant(word[0]) + (word.Length > 1 ? word[1..].ToLowerInvariant() : string.Empty);
        return word;
    }

    private static string? ExtractInfoboxField(string infobox, string fieldName)
    {
        var m = Regex.Match(infobox, @"^\s*\|\s*" + Regex.Escape(fieldName) + @"\s*=", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        if (!m.Success) return null;

        int start = m.Index + m.Length;
        int braceDepth = 0;
        int bracketDepth = 0;

        for (int i = start; i < infobox.Length; i++)
        {
            char ch = infobox[i];
            char next = i + 1 < infobox.Length ? infobox[i + 1] : '\0';

            if (ch == '{' && next == '{') { braceDepth++; i++; continue; }
            if (ch == '}' && next == '}')
            {
                if (braceDepth == 0) return infobox[start..i];
                braceDepth--;
                i++;
                continue;
            }
            if (ch == '[' && next == '[') { bracketDepth++; i++; continue; }
            if (ch == ']' && next == ']') { if (bracketDepth > 0) bracketDepth--; i++; continue; }

            if (ch == '\n' && braceDepth == 0 && bracketDepth == 0)
            {
                int k = i + 1;
                while (k < infobox.Length && (infobox[k] == ' ' || infobox[k] == '\t' || infobox[k] == '\r')) k++;
                if (k < infobox.Length && infobox[k] == '|')
                {
                    return infobox[start..i];
                }
            }
        }
        return infobox[start..];
    }

    private static string StripNamedTemplates(string input, string[] names)
    {
        var sb = new System.Text.StringBuilder(input.Length);
        int i = 0;
        while (i < input.Length)
        {
            if (i + 1 < input.Length && input[i] == '{' && input[i + 1] == '{')
            {
                int j = i + 2;
                while (j < input.Length && char.IsWhiteSpace(input[j])) j++;
                int nameEnd = j;
                while (nameEnd < input.Length && input[nameEnd] != '|' && input[nameEnd] != '}' && input[nameEnd] != '\n') nameEnd++;
                var name = input[j..nameEnd].Trim().ToLowerInvariant();
                if (names.Any(n => name == n || name.StartsWith(n + " ", StringComparison.Ordinal)))
                {
                    int end = FindMatchingTemplateEnd(input, i);
                    if (end > i)
                    {
                        sb.Append(' ');
                        i = end;
                        continue;
                    }
                }
            }
            sb.Append(input[i]);
            i++;
        }
        return sb.ToString();
    }

    private static string UnwrapListTemplates(string input)
    {
        var listNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "flatlist", "hlist", "plainlist", "ubl", "unbulleted list", "bulleted list",
            "collapsible list", "nowrap", "small", "lang", "cslist", "comma separated entries"
        };

        string current = input;
        for (int pass = 0; pass < 4; pass++)
        {
            bool changed = false;
            var sb = new System.Text.StringBuilder(current.Length);
            int i = 0;
            while (i < current.Length)
            {
                if (i + 1 < current.Length && current[i] == '{' && current[i + 1] == '{')
                {
                    int j = i + 2;
                    while (j < current.Length && char.IsWhiteSpace(current[j])) j++;
                    int nameEnd = j;
                    while (nameEnd < current.Length && current[nameEnd] != '|' && current[nameEnd] != '}' && current[nameEnd] != '\n') nameEnd++;
                    var name = current[j..nameEnd].Trim();
                    if (listNames.Contains(name))
                    {
                        int end = FindMatchingTemplateEnd(current, i);
                        if (end > i)
                        {
                            int pipeIdx = current.IndexOf('|', nameEnd);
                            if (pipeIdx > i && pipeIdx < end - 2)
                            {
                                sb.Append('\n');
                                sb.Append(current[(pipeIdx + 1)..(end - 2)]);
                                sb.Append('\n');
                            }
                            else
                            {
                                sb.Append(' ');
                            }
                            i = end;
                            changed = true;
                            continue;
                        }
                    }
                }
                sb.Append(current[i]);
                i++;
            }
            current = sb.ToString();
            if (!changed) break;
        }
        return current;
    }

    private static int FindMatchingTemplateEnd(string s, int startIdx)
    {
        int depth = 0;
        for (int i = startIdx; i < s.Length - 1; i++)
        {
            if (s[i] == '{' && s[i + 1] == '{') { depth++; i++; }
            else if (s[i] == '}' && s[i + 1] == '}')
            {
                depth--;
                i++;
                if (depth == 0) return i + 1;
            }
        }
        return -1;
    }

    private static string? ExtractTemplateBlock(string wiki, string templateName)
    {
        var blocks = ExtractAllTemplateBlocks(wiki, templateName);
        return blocks.Count > 0 ? blocks[0] : null;
    }

    internal static List<string> ExtractAllTemplateBlocks(string wiki, params string[] templateNames)
    {
        var results = new List<string>();
        if (string.IsNullOrEmpty(wiki) || templateNames.Length == 0) return results;

        var escaped = templateNames.Select(n => Regex.Escape(n).Replace(@"\ ", @"[\s_]+"));
        var pattern = @"\{\{\s*(?:" + string.Join("|", escaped) + @")\b";
        var regex = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
        int searchFrom = 0;

        while (searchFrom < wiki.Length)
        {
            var m = regex.Match(wiki, searchFrom);
            if (!m.Success) break;

            int idx = m.Index;
            int depth = 0;
            int endIdx = -1;
            for (int i = idx; i < wiki.Length - 1; i++)
            {
                if (wiki[i] == '{' && wiki[i + 1] == '{')
                {
                    depth++;
                    i++;
                }
                else if (wiki[i] == '}' && wiki[i + 1] == '}')
                {
                    depth--;
                    i++;
                    if (depth == 0)
                    {
                        endIdx = i;
                        break;
                    }
                }
            }

            if (endIdx < 0) break;
            results.Add(wiki.Substring(idx, endIdx - idx + 1));
            searchFrom = endIdx + 1;
        }

        return results;
    }

    private static Dictionary<string, string> ParseTopLevelTemplateParameters(string templateBlock)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (templateBlock.Length < 4) return result;

        // Strip outer {{ ... }}
        int start = templateBlock.StartsWith("{{") ? 2 : 0;
        int end = templateBlock.EndsWith("}}") ? templateBlock.Length - 2 : templateBlock.Length;

        var segments = new List<string>();
        int braceDepth = 0;
        int bracketDepth = 0;
        int segStart = start;

        for (int i = start; i < end; i++)
        {
            if (i + 1 < end && templateBlock[i] == '{' && templateBlock[i + 1] == '{')
            {
                braceDepth++;
                i++;
            }
            else if (i + 1 < end && templateBlock[i] == '}' && templateBlock[i + 1] == '}')
            {
                braceDepth = Math.Max(0, braceDepth - 1);
                i++;
            }
            else if (i + 1 < end && templateBlock[i] == '[' && templateBlock[i + 1] == '[')
            {
                bracketDepth++;
                i++;
            }
            else if (i + 1 < end && templateBlock[i] == ']' && templateBlock[i + 1] == ']')
            {
                bracketDepth = Math.Max(0, bracketDepth - 1);
                i++;
            }
            else if (templateBlock[i] == '|' && braceDepth == 0 && bracketDepth == 0)
            {
                segments.Add(templateBlock[segStart..i]);
                segStart = i + 1;
            }
        }
        if (segStart < end)
        {
            segments.Add(templateBlock[segStart..end]);
        }

        // Skip segments[0] (template name)
        for (int s = 1; s < segments.Count; s++)
        {
            var seg = segments[s];
            int eq = seg.IndexOf('=');
            if (eq <= 0) continue;
            var key = seg[..eq].Trim();
            var val = seg[(eq + 1)..].Trim();
            if (!string.IsNullOrEmpty(key) && !result.ContainsKey(key))
            {
                result[key] = val;
            }
        }

        return result;
    }

    private static double? ParseTenPointScore(string raw)
    {
        var m = Regex.Match(raw, @"(\d{1,2}(?:\.\d+)?)\s*(?:/|\||out\s+of\s+)\s*10", RegexOptions.IgnoreCase);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val is >= 0 and <= 10)
        {
            return Math.Round(val, 1);
        }
        return null;
    }

    private static double? ParseFiveStarScore(string raw)
    {
        var m = Regex.Match(raw, @"(\d(?:\.\d)?)\s*(?:/|\||out\s+of\s+)\s*5", RegexOptions.IgnoreCase);
        if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) && val is >= 0 and <= 5)
        {
            return Math.Round(val * 2.0, MidpointRounding.AwayFromZero) / 2.0;
        }

        var ten = ParseTenPointScore(raw);
        if (ten.HasValue)
        {
            return Math.Round(ten.Value, MidpointRounding.AwayFromZero) / 2.0;
        }

        return null;
    }

    internal static int? ParseOriconAlbumPeak(string wiki)
    {
        if (string.IsNullOrWhiteSpace(wiki)) return null;

        // Strip HTML comments and <ref> citations before scanning chart templates/tables
        var clean = Regex.Replace(wiki, @"<!--[\s\S]*?-->|<ref\b[^>]*>[\s\S]*?</ref>|<ref\b[^/>]*/>", "", RegexOptions.IgnoreCase);

        string weeklyScope = clean;
        var cutMatch = Regex.Match(clean, @"^==+?\s*(?:Monthly\s+charts|Year-end\s+charts|Decade-end\s+charts|All-time\s+charts)\s*==+?", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        if (cutMatch.Success)
        {
            weeklyScope = clean[..cutMatch.Index];
        }

        // Pattern 1: {{Album chart|Oricon|2|...}} or {{Album chart|Japan|2|...}}
        var tmpl = Regex.Match(weeklyScope, @"\{\{\s*Album chart\s*\|\s*(?:Oricon|Japan)\s*\|\s*(\d{1,3})\b", RegexOptions.IgnoreCase);
        if (tmpl.Success && int.TryParse(tmpl.Groups[1].Value, out var peak1) && peak1 is >= 1 and <= 300)
            return peak1;

        // Pattern 2: Wikitable weekly row for Oricon physical albums (reject daily/monthly/yearly/digital/combined/western/international)
        foreach (Match rowM in Regex.Matches(weeklyScope, @"(?:^|\n)[!|][^\r\n]*Oricon[^\r\n]*\r?\n\s*\|(?:[^\r\n|]*\|)?\s*(\d{1,3})\b", RegexOptions.IgnoreCase))
        {
            var headerLine = rowM.Value.TrimStart('\r', '\n').Split('\n')[0].Trim();
            if (Regex.IsMatch(headerLine, @"\b(?:daily|monthly|yearly|year-end|digital|combined|western|international|single|singles|dvd|blu-ray|video)\b", RegexOptions.IgnoreCase))
                continue;

            bool matchesPhysical =
                Regex.IsMatch(headerLine, @"Japanese\s+(?:Weekly\s+)?(?:Albums|LPs)\s*\([^)]*Oricon[^)]*\)", RegexOptions.IgnoreCase)
                || Regex.IsMatch(headerLine, @"Japan(?:ese)?\s+(?:''|\[\[)*Oricon(?:\]\]|'')*\s+weekly\s+albums", RegexOptions.IgnoreCase)
                || Regex.IsMatch(headerLine, @"Japan\s*\([^)]*Oricon[^)]*\)", RegexOptions.IgnoreCase);
            if (!matchesPhysical) continue;

            if (int.TryParse(rowM.Groups[1].Value, out var peak2) && peak2 is >= 1 and <= 300)
                return peak2;
        }

        // Pattern 3: Combined Albums fallback when no physical row exists
        var comb = Regex.Match(weeklyScope, @"Japanese\s+Combined\s+Albums\s*\([^)]*Oricon[^)]*\)[^\r\n]*\r?\n\s*\|(?:[^\r\n|]*\|)?\s*(\d{1,3})\b", RegexOptions.IgnoreCase);
        if (comb.Success && int.TryParse(comb.Groups[1].Value, out var peak3) && peak3 is >= 1 and <= 300)
            return peak3;

        // Pattern 4: Prose fallback strictly inside lead section, ==Charts==, or ==Commercial performance==
        var wordToNum = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5,
            ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10
        };
        var proseSections = new List<string>();
        var firstH2 = Regex.Match(clean, @"^==[^=]", RegexOptions.Multiline);
        proseSections.Add(firstH2.Success ? clean[..firstH2.Index] : clean);
        var secs = Regex.Matches(clean, @"^==+?\s*([^\r\n=]+?)\s*==+?", RegexOptions.Multiline);
        for (int i = 0; i < secs.Count; i++)
        {
            var title = secs[i].Groups[1].Value.Trim();
            if (!Regex.IsMatch(title, @"^(?:charts?|commercial\s+performance|sales|chart\s+performance)$", RegexOptions.IgnoreCase))
                continue;
            int start = secs[i].Index + secs[i].Length;
            int end = (i + 1 < secs.Count) ? secs[i + 1].Index : clean.Length;
            if (end > start) proseSections.Add(clean[start..end]);
        }

        foreach (var sec in proseSections)
        {
            var plainSec = Regex.Replace(sec, @"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", "$1").Replace("''", "");
            foreach (Match pm in Regex.Matches(plainSec, @"(?:debuted|peaked|reached|entered|charted)\s+at\s+(?:number\s+|#)(one|two|three|four|five|six|seven|eight|nine|ten|\d{1,3})\s+on\s+(?:the\s+)?(?:Japanese\s+)?Oricon(?:'s)?\s+(?:Weekly\s+)?Albums?\s+Chart", RegexOptions.IgnoreCase))
            {
                if (Regex.IsMatch(pm.Value, @"\b(?:daily|monthly|year-end|yearly)\b", RegexOptions.IgnoreCase))
                    continue;
                var tok = pm.Groups[1].Value;
                if (wordToNum.TryGetValue(tok, out var wn)) return wn;
                if (int.TryParse(tok, out var pn) && pn is >= 1 and <= 300) return pn;
            }
        }

        return null;
    }

    private static int? ParseBillboard200Peak(string wiki)
    {
        string weeklyScope = wiki;
        var yearEndCharts = Regex.Match(wiki, @"^==+?\s*(?:Year-end charts|Decade-end charts|All-time charts)\s*==+?", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        if (yearEndCharts.Success && yearEndCharts.Index > 200)
        {
            weeklyScope = wiki[..yearEndCharts.Index];
        }

        var tmpl = Regex.Match(weeklyScope, @"\{\{\s*Album chart\s*\|\s*Billboard200\s*\|\s*(\d{1,3})\b", RegexOptions.IgnoreCase);
        if (tmpl.Success && int.TryParse(tmpl.Groups[1].Value, out var peak1) && peak1 is >= 1 and <= 200)
        {
            return peak1;
        }

        var row = Regex.Match(weeklyScope, @"US\s+(?:'{0,2}\[\[Billboard 200(?:\|[^\]]+)?\]\]'{0,2}|''Billboard''\s*200)[^\n]*\r?\n\s*\|(?:[^\r\n|]*\|)?\s*(\d{1,3})\b", RegexOptions.IgnoreCase);
        if (row.Success && int.TryParse(row.Groups[1].Value, out var peak2) && peak2 is >= 1 and <= 200)
        {
            return peak2;
        }

        var wordToNum = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5,
            ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10
        };

        var prosePeak = Regex.Match(weeklyScope, @"(?:debuted|peaked|reached|entered)\s+at\s+(?:number\s+|#)(one|two|three|four|five|six|seven|eight|nine|ten|\d{1,3})\s+on\s+the\s+(?:US\s+)?(?:'{0,2}\[\[Billboard 200(?:\|[^\]]+)?\]\]'{0,2}|''Billboard''\s*200|Billboard 200)", RegexOptions.IgnoreCase);
        if (prosePeak.Success)
        {
            var token = prosePeak.Groups[1].Value;
            if (wordToNum.TryGetValue(token, out var wNum)) return wNum;
            if (int.TryParse(token, out var peak3) && peak3 is >= 1 and <= 200) return peak3;
        }

        return null;
    }

    internal static void ParseBillboard200PeakWeekUnits(string wiki, AlbumCritics critics)
    {
        if (string.IsNullOrWhiteSpace(wiki)) return;

        // Collect strictly lead section + Commercial performance / Reception / Sales prose (exclude Charts tables & References)
        var sections = new List<string>();
        var firstHeading = Regex.Match(wiki, @"^==[^=]", RegexOptions.Multiline);
        if (firstHeading.Success)
        {
            sections.Add(wiki[..firstHeading.Index]);
        }
        else
        {
            sections.Add(wiki);
        }

        var secMatches = Regex.Matches(wiki, @"^==+?\s*([^\r\n=]+?)\s*==+?", RegexOptions.Multiline);
        for (int i = 0; i < secMatches.Count; i++)
        {
            var title = secMatches[i].Groups[1].Value.Trim();
            if (!Regex.IsMatch(title, @"\b(?:commercial\s+performance|sales|chart\s+performance|commercial\s+reception)\b", RegexOptions.IgnoreCase))
                continue;
            int start = secMatches[i].Index + secMatches[i].Length;
            int end = (i + 1 < secMatches.Count) ? secMatches[i + 1].Index : wiki.Length;
            if (end > start) sections.Add(wiki[start..end]);
        }

        // Clean wikitext markup while preserving sentence boundaries
        var cleaned = string.Join("\n\n", sections);
        cleaned = Regex.Replace(cleaned, @"<!--[\s\S]*?-->", " ");
        cleaned = Regex.Replace(cleaned, @"<ref\b[^>]*>[\s\S]*?</ref>", " ", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"<ref\b[^/>]*/>", " ", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\{\{\s*nbsp\s*\}\}", " ", RegexOptions.IgnoreCase);
        cleaned = cleaned.Replace("&nbsp;", " ").Replace("&#160;", " ");
        cleaned = StripNamedTemplates(cleaned, new[] { "cite web", "cite news", "cite magazine", "cite book", "efn", "sfn", "cn", "citation needed", "as of" });
        cleaned = Regex.Replace(cleaned, @"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", "$1");
        cleaned = cleaned.Replace("'''", "").Replace("''", "");
        cleaned = Regex.Replace(cleaned, @"\{\{[^{}]*\}\}", " ");
        cleaned = Regex.Replace(cleaned, @"[ \t]+", " ");

        // Split into sentences while skipping abbreviations like "U.S." or decimals like "1.578"
        var sentences = Regex.Split(cleaned, @"(?<=[.!?])\s+(?=[A-Z""'])|\r?\n\r?\n")
            .Select(s => s.Trim())
            .Where(s => s.Length > 10)
            .ToList();

        long bestUnits = 0;
        string bestNote = "单周最高";

        for (int i = 0; i < sentences.Count; i++)
        {
            if (!Regex.IsMatch(sentences[i], @"Billboard\s*200", RegexOptions.IgnoreCase))
                continue;

            var window = sentences[i];
            if (i + 1 < sentences.Count && sentences[i + 1].Length < 360)
            {
                // Include next sentence only if it continues talking about the same US Billboard 200 opening/weekly units
                if (Regex.IsMatch(sentences[i + 1], @"first[\s-]week|opening[\s-]week|album-equivalent|second\s+week|chart\s+dated", RegexOptions.IgnoreCase)
                    && !Regex.IsMatch(sentences[i + 1], @"^(?:In|On\s+the)\s+(?:the\s+)?(?:UK|United Kingdom|Canada|Australia|Japan|Europe)", RegexOptions.IgnoreCase))
                {
                    window = window + " " + sentences[i + 1];
                }
            }

            // Cut off trailing clauses switching to non-US, worldwide, or cumulative lifetime totals
            var cutMatch = Regex.Match(window, @"(?:;\s*|\bwhile\s+|\band\s+in\s+|,\s*(?:eventually|later|subsequently|ultimately|having|going\s+on\s+to|bringing|pushing|totaling|reaching)\b.{0,30}\b(?:sold|selling|sales|copies|units)\b|\bby\s+(?:January|February|March|April|May|June|July|August|September|October|November|December)\s+\d{4}\b|\bas\s+of\s+(?:January|February|March|April|May|June|July|August|September|October|November|December|\d{4})\b|\bin\s+the\s+(?:UK|United\s+Kingdom)\b|\bin\s+Canada\b|\bin\s+Australia\b|\bin\s+Japan\b|\bworldwide\b|\bglobally\b|\bCanadian\s+Albums\b|\bUK\s+Albums\b)", RegexOptions.IgnoreCase);
            var usPart = (cutMatch.Success && cutMatch.Index > window.IndexOf("Billboard", StringComparison.OrdinalIgnoreCase))
                ? window[..cutMatch.Index]
                : window;
            // Also trim leading non-US clauses before the Billboard 200 mention if preceded by a UK/Canada sentence fragment
            var bbIdx = usPart.IndexOf("Billboard 200", StringComparison.OrdinalIgnoreCase);
            if (bbIdx > 0)
            {
                var beforePart = usPart[..bbIdx];
                var nonUsBefore = Regex.Match(beforePart, @"(?:UK\s+Albums|United\s+Kingdom|in\s+the\s+UK|Canadian\s+Albums|in\s+Canada)[^,.;]*[.;]\s*", RegexOptions.IgnoreCase);
                if (nonUsBefore.Success)
                {
                    usPart = usPart[(nonUsBefore.Index + nonUsBefore.Length)..];
                }
            }

            // Require clear single-week context
            bool hasWeekCtx = Regex.IsMatch(usPart,
                @"first[\s-]week|opening[\s-]week|debut\s+week|second\s+week|third\s+week|single\s+week|one\s+week|album-equivalent\s+unit|equivalent\s+album\s+unit|chart\s+dated|(?:debuted|bowed|opened|entered|peaked|climbed|rose).{0,90}(?:with|earning|selling|sold|moving|moved|recording|recorded)",
                RegexOptions.IgnoreCase);
            if (!hasWeekCtx) continue;

            // Remove parenthetical sub-breakdowns when picking primary headline unit count, but capture pure sales sub-figure separately
            long pureSubUnits = 0;
            var subMatch = Regex.Match(usPart, @"(?:including|consisting\s+of|of\s+which)\s+(?:(\d+(?:\.\d+)?)\s*million|(\d{1,3}(?:,\d{3})+))\s*(?:copies\s+in\s+|in\s+)?(?:pure\s+(?:album\s+)?sales|traditional\s+album\s+sales|copies\s+sold|sales|copies)", RegexOptions.IgnoreCase);
            if (subMatch.Success)
            {
                if (subMatch.Groups[1].Success && double.TryParse(subMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pm))
                    pureSubUnits = (long)Math.Round(pm * 1_000_000);
                else if (subMatch.Groups[2].Success && long.TryParse(subMatch.Groups[2].Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pc))
                    pureSubUnits = pc;
            }

            var windowUnits = new List<long>();

            // Million numbers (e.g., 1.578 million, 1.287 million)
            foreach (Match mm in Regex.Matches(usPart, @"(?<![\d.])(\d+(?:\.\d+)?)\s*million\b", RegexOptions.IgnoreCase))
            {
                var after = usPart.Substring(mm.Index + mm.Length, Math.Min(32, usPart.Length - (mm.Index + mm.Length)));
                if (Regex.IsMatch(after, @"^\s*(?:on-demand\s+|audio\s+|video\s+)?(?:streams?|views?|dollars?|clicks?|worldwide|globally|in\s+total|certif)", RegexOptions.IgnoreCase))
                    continue;
                var before = usPart.Substring(Math.Max(0, mm.Index - 32), Math.Min(32, mm.Index));
                if (Regex.IsMatch(before, @"(?:certified|total\s+of|over\s+one\s+million\s+copies|sold\s+over)\s*$", RegexOptions.IgnoreCase))
                    continue;
                if (double.TryParse(mm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var mv))
                {
                    long u = (long)Math.Round(mv * 1_000_000);
                    if (u is >= 5_000 and <= 4_500_000) windowUnits.Add(u);
                }
            }

            // Comma-formatted integers (e.g., 324,000, 104,000, 276,000, 207,000)
            foreach (Match cm in Regex.Matches(usPart, @"\b(\d{1,3}(?:,\d{3})+)\b"))
            {
                var after = usPart.Substring(cm.Index + cm.Length, Math.Min(38, usPart.Length - (cm.Index + cm.Length)));
                var before = usPart.Substring(Math.Max(0, cm.Index - 38), Math.Min(38, cm.Index));
                if (Regex.IsMatch(after, @"^\s*(?:on-demand\s+|audio\s+|video\s+)?(?:streams?|views?|dollars?|tickets?|likes?|downloads?)", RegexOptions.IgnoreCase))
                    continue;
                if (!Regex.IsMatch(after + " " + before, @"unit|cop(?:y|ies)|album|sales|sold|earning|first[\s-]week|opening[\s-]week", RegexOptions.IgnoreCase))
                    continue;
                if (long.TryParse(cm.Groups[1].Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out var cv))
                {
                    if (cv is >= 5_000 and <= 4_500_000) windowUnits.Add(cv);
                }
            }

            if (windowUnits.Count == 0) continue;
            long winMax = windowUnits.Max();
            if (winMax > bestUnits)
            {
                bestUnits = winMax;
                bool isFirstWeek = Regex.IsMatch(usPart, @"first[\s-]week|opening[\s-]week|debut(?:ed|s)?|bowed|chart\s+dated", RegexOptions.IgnoreCase);
                bool isEquiv = Regex.IsMatch(usPart, @"album-equivalent|equivalent\s+album|\bunits\b", RegexOptions.IgnoreCase);
                if (pureSubUnits >= 5_000 && pureSubUnits < winMax)
                {
                    bestNote = $"{(isFirstWeek ? "首周" : "单周")} · 含纯销 {FormatCompactWan(pureSubUnits)}";
                }
                else if (isFirstWeek && isEquiv)
                {
                    bestNote = "首周等效销量";
                }
                else if (isFirstWeek)
                {
                    bestNote = "首周销量";
                }
                else
                {
                    bestNote = "单周最高";
                }
            }
        }

        if (bestUnits >= 5_000)
        {
            critics.Bb200PeakWeekUnits = bestUnits;
            critics.Bb200PeakWeekNote = bestNote;
        }
    }

    private static string FormatCompactWan(long units)
    {
        double wan = units / 10_000.0;
        return wan >= 100 ? $"{wan:0.#} 万" : $"{wan:0.0} 万";
    }

    private static void ParseWikipediaYearEndLists(string wiki, AlbumCritics critics)
    {
        // Strip out commercial Charts / Personnel / Track listing sections so commercial Billboard Year-End sales charts
        // are NEVER misread as critic year-end lists!
        string searchScope = wiki;
        var chartsSection = Regex.Match(wiki, @"^==+?\s*(?:Charts|Commercial performance|Certifications|Track listing|Personnel|Year-end charts)\s*==+?", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        if (chartsSection.Success && chartsSection.Index > 300)
        {
            searchScope = wiki[..chartsSection.Index];
        }

        // Strip HTML comments and <ref> citations before slicing rows so long references never cause valid rows to be skipped
        searchScope = Regex.Replace(searchScope, @"<!--[\s\S]*?-->", " ");
        searchScope = Regex.Replace(searchScope, @"<ref\b[^>]*>[\s\S]*?</ref>", " ", RegexOptions.IgnoreCase);
        searchScope = Regex.Replace(searchScope, @"<ref\b[^/>]*/>", " ", RegexOptions.IgnoreCase);

        var knownPubs = new[]
        {
            "Pitchfork", "Rolling Stone", "NME", "Slant Magazine", "Stereogum",
            "The Guardian", "Billboard", "Paste", "Consequence", "Exclaim!",
            "Complex", "TIME", "NPR", "Uncut", "Mojo", "The Quietus", "PopMatters",
            "The A.V. Club", "The Wire", "Spin", "Resident Advisor", "Village Voice",
            "Pazz & Jop", "AllMusic", "The Fader", "Rough Trade", "Q", "Melody Maker",
            "Drowned in Sound"
        };

        // Split into lines/table-aware blocks while tracking rowspan on the publication cell
        string? carriedPub = null;
        int carriedPubRowsLeft = 0;

        var tableSplit = Regex.Split(searchScope, @"(?=\n\{\||\|\})");
        foreach (var chunk in tableSplit)
        {
            carriedPub = null;
            carriedPubRowsLeft = 0;

            var rowBlocks = chunk.Split("\n|-", StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawBlock in rowBlocks)
            {
                var block = rawBlock;
                if (block.Contains("{|"))
                {
                    carriedPub = null;
                    carriedPubRowsLeft = 0;
                    continue;
                }
                if (block.Length > 1200) continue;

                // Exclude decade lists, all-time lists, and commercial chart rows
                if (Regex.IsMatch(block, @"decade|1980s|1990s|2000s|2010s|2020s|all[\s-]time|greatest\s+of\s+all\s+time|500\s+greatest|top\s+(?:r&b|rap|dance|country|rock|alternative|album\s+sales)|billboard\s*200|top\s+album\s+sales|\baria\b|ultratop|official\s+charts", RegexOptions.IgnoreCase))
                {
                    if (carriedPubRowsLeft > 0) carriedPubRowsLeft--;
                    continue;
                }

                string? matchedPub = null;
                foreach (var pub in knownPubs)
                {
                    // Avoid false single-letter match on "Q" unless explicitly framed as ''Q'' or [[Q (magazine)]]
                    if (pub == "Q")
                    {
                        if (Regex.IsMatch(block, @"(?:''Q''|\[\[Q\s*\(magazine\))", RegexOptions.IgnoreCase))
                        {
                            matchedPub = "Q";
                            break;
                        }
                        continue;
                    }
                    if (block.Contains(pub, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedPub = pub;
                        break;
                    }
                }

                if (matchedPub != null)
                {
                    var rsMatch = Regex.Match(block, @"rowspan\s*=\s*""?(\d{1,2})""?", RegexOptions.IgnoreCase);
                    if (rsMatch.Success && int.TryParse(rsMatch.Groups[1].Value, out var span) && span > 1)
                    {
                        carriedPub = matchedPub;
                        carriedPubRowsLeft = span - 1;
                    }
                    else
                    {
                        carriedPub = null;
                        carriedPubRowsLeft = 0;
                    }
                }
                else if (carriedPub != null && carriedPubRowsLeft > 0)
                {
                    matchedPub = carriedPub;
                    carriedPubRowsLeft--;
                }

                if (matchedPub == null) continue;

                var yearMatch = Regex.Match(block, @"\b(19[6-9]\d|20[0-2]\d)\b");
                if (!yearMatch.Success || !int.TryParse(yearMatch.Groups[1].Value, out var year)) continue;

                // Critic year-end list must be within [releaseYear, releaseYear + 1] when release year is known
                if (critics.ReleaseYear.HasValue && (year < critics.ReleaseYear.Value || year > critics.ReleaseYear.Value + 1))
                {
                    continue;
                }

                if (!block.Contains("Best", StringComparison.OrdinalIgnoreCase)
                    && !block.Contains("Top", StringComparison.OrdinalIgnoreCase)
                    && !block.Contains("Album", StringComparison.OrdinalIgnoreCase)
                    && !block.Contains("Year", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Unwrap common table templates & bold markers before extracting rank
                var unwrapped = Regex.Replace(block, @"\{\{\s*(?:center|nowrap)\s*\|\s*([^{}]+?)\s*\}\}", "$1", RegexOptions.IgnoreCase);
                unwrapped = Regex.Replace(unwrapped, @"\{\{\s*sort\s*\|[^|{}]*\|\s*([^{}]+?)\s*\}\}", "$1", RegexOptions.IgnoreCase);
                unwrapped = unwrapped.Replace("'''", "");

                var rankMatch = Regex.Match(unwrapped, @"(?:\|\||\n\|)[^\n|]{0,40}?\b(\d{1,2})(?:st|nd|rd|th)?\s*(?:\r?\n|\|\||$)", RegexOptions.IgnoreCase);
                if (rankMatch.Success && int.TryParse(rankMatch.Groups[1].Value, out var rank) && rank is >= 1 and <= 50)
                {
                    critics.YearEndLists.Add(new YearEndEntry
                    {
                        Publication = matchedPub,
                        Year = year,
                        Rank = rank
                    });
                }
            }
        }
    }

    private static readonly Dictionary<string, string> GrammyCategoryZhMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Album of the Year"] = "年度专辑",
        ["Record of the Year"] = "年度制作",
        ["Song of the Year"] = "年度歌曲",
        ["Best New Artist"] = "最佳新人",
        ["Best Pop Vocal Album"] = "最佳流行演唱专辑",
        ["Best Pop Album"] = "最佳流行专辑",
        ["Best Pop Solo Performance"] = "最佳流行独唱表演",
        ["Best Pop Duo/Group Performance"] = "最佳流行组合/合唱表演",
        ["Best Female Pop Vocal Performance"] = "最佳流行女歌手",
        ["Best Male Pop Vocal Performance"] = "最佳流行男歌手",
        ["Best Traditional Pop Vocal Album"] = "最佳传统流行演唱专辑",
        ["Best Dance/Electronic Album"] = "最佳舞曲/电子专辑",
        ["Best Dance/Electronica Album"] = "最佳舞曲/电子专辑",
        ["Best Dance/Electronic Recording"] = "最佳舞曲/电子制作",
        ["Best Dance Recording"] = "最佳舞曲制作",
        ["Best Dance Pop Recording"] = "最佳舞曲流行制作",
        ["Best Rock Album"] = "最佳摇滚专辑",
        ["Best Rock Performance"] = "最佳摇滚表演",
        ["Best Male Rock Vocal Performance"] = "最佳摇滚男歌手",
        ["Best Female Rock Vocal Performance"] = "最佳摇滚女歌手",
        ["Best Rock Song"] = "最佳摇滚歌曲",
        ["Best Hard Rock Performance"] = "最佳硬摇滚表演",
        ["Best Metal Performance"] = "最佳金属表演",
        ["Best Alternative Music Album"] = "最佳另类音乐专辑",
        ["Best Alternative Music Performance"] = "最佳另类音乐表演",
        ["Best R&B Album"] = "最佳 R&B 专辑",
        ["Best Progressive R&B Album"] = "最佳前卫 R&B 专辑",
        ["Best Urban Contemporary Album"] = "最佳当代都市专辑",
        ["Best R&B Performance"] = "最佳 R&B 表演",
        ["Best Traditional R&B Performance"] = "最佳传统 R&B 表演",
        ["Best Male R&B Vocal Performance"] = "最佳 R&B 男歌手",
        ["Best Female R&B Vocal Performance"] = "最佳 R&B 女歌手",
        ["Best R&B Song"] = "最佳 R&B 歌曲",
        ["Best Rap Album"] = "最佳说唱专辑",
        ["Best Rap Performance"] = "最佳说唱表演",
        ["Best Melodic Rap Performance"] = "最佳旋律说唱表演",
        ["Best Rap/Sung Collaboration"] = "最佳说唱/演唱合作",
        ["Best Rap/Sung Performance"] = "最佳说唱/演唱合作",
        ["Best Rap Song"] = "最佳说唱歌曲",
        ["Best Country Album"] = "最佳乡村专辑",
        ["Best Country Solo Performance"] = "最佳乡村独唱表演",
        ["Best Country Duo/Group Performance"] = "最佳乡村组合/合唱表演",
        ["Best Country Song"] = "最佳乡村歌曲",
        ["Best Música Urbana Album"] = "最佳拉丁都市专辑",
        ["Best Latin Rock or Alternative Album"] = "最佳拉丁摇滚/另类专辑",
        ["Best Latin Pop Album"] = "最佳拉丁流行专辑",
        ["Best Jazz Vocal Album"] = "最佳爵士演唱专辑",
        ["Best Jazz Instrumental Album"] = "最佳爵士器乐专辑",
        ["Best Americana Album"] = "最佳美式根源专辑",
        ["Best Folk Album"] = "最佳民谣专辑",
        ["Best Music Video"] = "最佳音乐录影带",
        ["Best Short Form Music Video"] = "最佳短篇音乐录影带",
        ["Best Music Film"] = "最佳音乐电影",
        ["Best Engineered Album, Non-Classical"] = "最佳非古典工程专辑",
        ["Best Recording Package"] = "最佳唱片包装",
        ["Best Boxed or Special Limited Edition Package"] = "最佳限量包装",
        ["Best Album Cover"] = "最佳专辑封面",
        ["Best Score Soundtrack for Visual Media"] = "最佳视觉媒体配乐专辑",
        ["Best Song Written for Visual Media"] = "最佳视觉媒体歌曲",
        ["Best Remixed Recording"] = "最佳混音制作",
        ["Producer of the Year, Non-Classical"] = "年度非古典制作人",
        ["Best Producer of the Year"] = "年度制作人",
        ["Best Arrangement Accompanying Vocalist(s) or Instrumentalist(s)"] = "最佳伴唱/伴奏编曲",
        ["Best Arrangement of Voices"] = "最佳人声编曲",
        ["Best Contemporary Group Performance (Vocal or Instrumental)"] = "最佳当代组合表演",
        ["Best Contemporary Vocal Performance by a Duo, Group or Chorus"] = "最佳当代人声组合表演",
        ["Best Global Musical Performance"] = "最佳全球音乐表演",
        ["Best Inspirational Performance"] = "最佳励志表演",
        ["Best Instrumental Composition"] = "最佳器乐作曲",
        ["Best Original Score Written for A Motion Picture or A Television Special"] = "最佳电影/电视原创配乐",
        ["Best Pop Performance By a Duo or Group"] = "最佳流行组合/合唱表演",
        ["Best Pop Vocal Performance by a Duo or Group"] = "最佳流行组合/合唱表演",
        ["Best Recording for Children"] = "最佳儿童唱片",
        ["Best Urban/Alternative Performance"] = "最佳都市/另类表演"
    };

    private static string TranslateGrammyCategory(string rawEnglish)
    {
        var cleaned = Regex.Replace(rawEnglish ?? string.Empty, @"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", "$1");
        cleaned = Regex.Replace(cleaned, @"^Grammy Award for\s+", "", RegexOptions.IgnoreCase);
        cleaned = Regex.Replace(cleaned, @"\s*\([^)]*\)\s*$", "");
        cleaned = Regex.Replace(cleaned, @"\s+", " ").Trim();
        if (string.IsNullOrEmpty(cleaned)) return string.Empty;
        return GrammyCategoryZhMap.TryGetValue(cleaned, out var zh) ? zh : cleaned;
    }

    private static int GetGrammyBigFourPriority(string category)
    {
        if (category.Contains("年度专辑", StringComparison.Ordinal)) return 0;
        if (category.Contains("年度制作", StringComparison.Ordinal)) return 1;
        if (category.Contains("年度歌曲", StringComparison.Ordinal)) return 2;
        if (category.Contains("最佳新人", StringComparison.Ordinal)) return 3;
        return 10;
    }

    private static List<GrammyEntry> BuildEntriesFromOfflineGrammy(GrammyOfflineRecord gr)
    {
        if (gr.Entries != null && gr.Entries.Count > 0)
        {
            return gr.Entries
                .Where(e => !string.IsNullOrWhiteSpace(e.Category))
                .Select(e => new GrammyEntry
                {
                    Category = e.Category.Trim(),
                    Work = string.IsNullOrWhiteSpace(e.Work) ? null : e.Work.Trim(),
                    Won = e.Won
                })
                .ToList();
        }

        var list = new List<GrammyEntry>();
        if (gr.Highlights != null)
        {
            foreach (var h in gr.Highlights)
            {
                var m = Regex.Match(h, @"^(.+?)\s*\((获奖|提名)\)\s*$");
                if (m.Success)
                {
                    list.Add(new GrammyEntry
                    {
                        Category = m.Groups[1].Value.Trim(),
                        Won = m.Groups[2].Value == "获奖"
                    });
                }
            }
        }
        return list;
    }

    private static string NormalizeGrammyCategoryKey(string category)
    {
        var s = (category ?? string.Empty).Trim().ToLowerInvariant();
        s = Regex.Replace(s, @"\s*/\s*", "/");
        s = Regex.Replace(s, @"\s+", " ");
        return s;
    }

    internal static List<GrammyEntry> MergeGrammyEntries(
        List<GrammyEntry>? primary,
        List<GrammyEntry>? secondary,
        string? albumTitle = null)
    {
        var albumNorm = string.IsNullOrWhiteSpace(albumTitle)
            ? string.Empty
            : MetadataCleaner.NormalizeForMatch(albumTitle);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pass1 = new List<(string NormCat, string NormWork, GrammyEntry Entry)>();

        void AddRange(List<GrammyEntry>? src)
        {
            if (src == null) return;
            foreach (var e in src)
            {
                if (e == null || string.IsNullOrWhiteSpace(e.Category)) continue;
                var cleanCat = e.Category.Trim();
                var normCat = NormalizeGrammyCategoryKey(cleanCat);
                var rawWork = string.IsNullOrWhiteSpace(e.Work) ? null : e.Work.Trim();
                var normWork = rawWork != null ? MetadataCleaner.NormalizeForMatch(rawWork) : string.Empty;
                if (!string.IsNullOrEmpty(albumNorm) && normWork == albumNorm)
                {
                    rawWork = null;
                    normWork = string.Empty;
                }

                var key = $"{normCat}|{normWork}";
                if (seen.Add(key))
                {
                    pass1.Add((normCat, normWork, new GrammyEntry
                    {
                        Category = cleanCat,
                        Work = rawWork,
                        Won = e.Won
                    }));
                }
            }
        }

        AddRange(primary);
        AddRange(secondary);

        // Pass 2: drop workless entries when the same (category, won) already has a specific-work entry
        var categoriesWithSpecificWork = new HashSet<(string NormCat, bool Won)>();
        foreach (var item in pass1)
        {
            if (!string.IsNullOrEmpty(item.NormWork))
            {
                categoriesWithSpecificWork.Add((item.NormCat, item.Entry.Won));
            }
        }

        return pass1
            .Where(item => !string.IsNullOrEmpty(item.NormWork)
                || !categoriesWithSpecificWork.Contains((item.NormCat, item.Entry.Won)))
            .Select(item => item.Entry)
            .OrderByDescending(x => x.Won)
            .ThenBy(x => GetGrammyBigFourPriority(x.Category))
            .Take(15)
            .ToList();
    }

    private static bool IsFutureUnawardedGrammy(int? ceremony, int? year)
    {
        int? effectiveYear = year ?? (ceremony.HasValue && ceremony.Value >= 3 ? 1958 + ceremony.Value : null);
        if (!effectiveYear.HasValue) return false;
        var now = DateTime.UtcNow;
        if (effectiveYear.Value > now.Year) return true;
        if (effectiveYear.Value == now.Year && now.Month == 1 && now.Day < 25) return true;
        return false;
    }

    private static string ExtractGrammySafeProse(string wiki)
    {
        var safeSections = new List<string>();
        var firstH = Regex.Match(wiki, @"^==[^=]", RegexOptions.Multiline);
        safeSections.Add(firstH.Success ? wiki[..firstH.Index] : wiki);
        var hMatches = Regex.Matches(wiki, @"^==+?\s*([^\r\n=]+?)\s*==+?", RegexOptions.Multiline);
        for (int hi = 0; hi < hMatches.Count; hi++)
        {
            var hTitle = hMatches[hi].Groups[1].Value.Trim();
            if (!Regex.IsMatch(hTitle, @"\b(?:accolades?|awards?|recognition|critical\s+reception)\b", RegexOptions.IgnoreCase)) continue;
            int sIdx = hMatches[hi].Index + hMatches[hi].Length;
            int eIdx = (hi + 1 < hMatches.Count) ? hMatches[hi + 1].Index : wiki.Length;
            if (eIdx > sIdx) safeSections.Add(wiki[sIdx..eIdx]);
        }
        return string.Join("\n", safeSections);
    }

    private static void ParseWikipediaGrammyAwards(string wiki, AlbumCritics critics)
    {
        if (!wiki.Contains("Grammy", StringComparison.OrdinalIgnoreCase)) return;

        int tableWins = 0;
        int tableNoms = 0;
        int? ceremony = null;
        int? year = null;
        bool foundAotyWin = false;
        bool foundAotyNom = false;
        var highlights = new List<string>();
        var entries = new List<GrammyEntry>();

        var albumNorm = MetadataCleaner.NormalizeForMatch(critics.MatchedAlbumTitle);
        int grammyRowspanRemaining = 0;
        int? blockCeremony = null;
        int? blockYear = null;

        var rows = wiki.Split("\n|-", StringSplitOptions.RemoveEmptyEntries);
        foreach (var row in rows)
        {
            if (row.Length > 1800) continue;

            // Strictly exclude Latin Grammy and non-competitive Grammy honors (Hall of Fame / Lifetime Achievement / Museum)
            bool rowMentionsNonUsGrammy = Regex.IsMatch(row,
                @"\b(?:Latin\s+Grammy|Grammy\s+Hall\s+of\s+Fame|Grammy\s+Lifetime\s+Achievement|Grammy\s+Trustees|Grammy\s+Legend|Grammy\s+Museum)\b",
                RegexOptions.IgnoreCase);
            bool rowMentionsUsGrammy = !rowMentionsNonUsGrammy && Regex.IsMatch(row,
                @"(?<!Latin\s+)\b(?:(?:\d{1,2}(?:st|nd|rd|th)\s+Annual\s+)?Grammy\s+Awards?|Grammy\s+Award\s+for)\b",
                RegexOptions.IgnoreCase);
            bool rowMentionsOtherAward = !rowMentionsUsGrammy && (rowMentionsNonUsGrammy || Regex.IsMatch(row,
                @"\b(?:Academy\s+of\s+Country\s+Music|ACM\s+Award|Country\s+Music\s+Association|CMA\s+Award|Juno\s+Award|Billboard\s+Music|American\s+Music\s+Award|MTV\s+(?:Video|Europe)|Brit\s+Award|People'?s\s+Choice|iHeartRadio|Japan\s+Gold\s+Disc|NME\s+Award|BET\s+Award|Soul\s+Train|ARIA\s+Music|Mercury\s+Prize|Premios|LOS40|UK\s+Music\s+Video|Nickelodeon|Teen\s+Choice|Golden\s+Globe|Academy\s+Award|Emmy\s+Award)\b",
                RegexOptions.IgnoreCase));

            if (rowMentionsOtherAward)
            {
                grammyRowspanRemaining = 0;
                blockCeremony = null;
                blockYear = null;
                continue;
            }

            bool insideGrammyBlock = rowMentionsUsGrammy || grammyRowspanRemaining > 0;
            if (!insideGrammyBlock) continue;

            if (rowMentionsUsGrammy)
            {
                blockCeremony = null;
                blockYear = null;

                // Strict rowspan isolation: only follow rowspan if it sits on a US Grammy cell (never Latin Grammy / Hall of Fame)
                var rsGrammy = Regex.Match(row, @"rowspan\s*=\s*""?(\d+)""?[^|\n]*\|\s*(?:\[\[)?([^|\n\]]*Grammy[^|\n\]]*)", RegexOptions.IgnoreCase);
                if (rsGrammy.Success
                    && !Regex.IsMatch(rsGrammy.Groups[2].Value, @"\b(?:Latin|Hall\s+of\s+Fame|Lifetime|Trustees|Legend|Museum)\b", RegexOptions.IgnoreCase)
                    && int.TryParse(rsGrammy.Groups[1].Value, out var span) && span > 1)
                {
                    grammyRowspanRemaining = Math.Min(span - 1, 20);
                }
                else
                {
                    grammyRowspanRemaining = 0;
                }
            }
            else if (grammyRowspanRemaining > 0)
            {
                grammyRowspanRemaining--;
            }

            // Capture ceremony number & year scoped to the current US Grammy block
            var cerMatch = Regex.Match(row, @"(?<!Latin\s+)(\d{1,2})(?:st|nd|rd|th)\s+Annual\s+Grammy\s+Awards", RegexOptions.IgnoreCase);
            if (cerMatch.Success && int.TryParse(cerMatch.Groups[1].Value, out var cNum) && cNum is >= 1 and <= 99)
            {
                blockCeremony = cNum;
            }
            var yrMatch = Regex.Match(row, @"\|\s*(?:\{\{[^|}]+\|)?(?:\[\[[^\]]*\|)?(19[5-9]\d|20[0-2]\d)\b");
            if (yrMatch.Success && int.TryParse(yrMatch.Groups[1].Value, out var yNum))
            {
                blockYear = yNum;
            }

            bool isPending = Regex.IsMatch(row, @"\{\{\s*(?:pending|tba)\s*(?:\|[^}]*)?\}\}|\|\s*(?:Pending|TBA)\b", RegexOptions.IgnoreCase);
            bool isWin = !isPending && Regex.IsMatch(row, @"\{\{\s*won\s*(?:\|[^}]*)?\}\}|\|\s*Won\b", RegexOptions.IgnoreCase);
            bool isNom = isPending || Regex.IsMatch(row, @"\{\{\s*nom\s*(?:\|[^}]*)?\}\}|\|\s*Nominated\b", RegexOptions.IgnoreCase);
            if (!isWin && !isNom) continue;

            // Hard safety guard: future unawarded Grammy ceremonies (e.g. 69th / 2027) can NEVER be marked as Won
            bool isFutureCeremony = IsFutureUnawardedGrammy(blockCeremony, blockYear);
            if (isFutureCeremony)
            {
                isWin = false;
                isNom = true;
            }

            ceremony ??= blockCeremony;
            year ??= blockYear ?? (blockCeremony.HasValue && blockCeremony.Value >= 3 ? 1958 + blockCeremony.Value : null);

            tableNoms++;
            if (isWin) tableWins++;

            string? rawCategory = null;
            var catMatch = Regex.Match(row, @"(?<!Latin\s+)Grammy Award for\s+([^|\]]+)", RegexOptions.IgnoreCase);
            if (catMatch.Success)
            {
                rawCategory = catMatch.Groups[1].Value.Trim();
            }
            else if (Regex.IsMatch(row, @"\bAlbum of the Year\b", RegexOptions.IgnoreCase))
            {
                rawCategory = "Album of the Year";
            }
            else if (Regex.IsMatch(row, @"\bRecord of the Year\b", RegexOptions.IgnoreCase))
            {
                rawCategory = "Record of the Year";
            }
            else if (Regex.IsMatch(row, @"\bSong of the Year\b", RegexOptions.IgnoreCase))
            {
                rawCategory = "Song of the Year";
            }
            else if (Regex.IsMatch(row, @"\bBest New Artist\b", RegexOptions.IgnoreCase))
            {
                rawCategory = "Best New Artist";
            }

            string? zhCategory = !string.IsNullOrWhiteSpace(rawCategory) ? TranslateGrammyCategory(rawCategory) : null;
            if (!string.IsNullOrWhiteSpace(zhCategory))
            {
                // Extract quoted song/work title if it's distinct from the album title itself
                string? workTitle = null;
                var wMatch = Regex.Match(row, @"\|\s*(?:\[\[[^|\]]*\|)?""([^""]{2,60})""");
                if (wMatch.Success)
                {
                    var candWork = Regex.Replace(wMatch.Groups[1].Value, @"\[\[|\]\]", "").Trim();
                    var workNorm = MetadataCleaner.NormalizeForMatch(candWork);
                    if (!string.IsNullOrEmpty(workNorm) && workNorm != albumNorm && !candWork.Equals("Nominee", StringComparison.OrdinalIgnoreCase))
                    {
                        workTitle = candWork;
                    }
                }

                entries.Add(new GrammyEntry
                {
                    Category = zhCategory,
                    Work = workTitle,
                    Won = isWin
                });

                if (zhCategory == "年度专辑")
                {
                    foundAotyNom = true;
                    if (isWin)
                    {
                        foundAotyWin = true;
                        highlights.Insert(0, "年度专辑 (获奖)");
                    }
                    else
                    {
                        highlights.Add("年度专辑 (提名)");
                    }
                }
                else if (isWin)
                {
                    highlights.Add($"{zhCategory} (获奖)");
                }
            }
        }

        // Prose fallback for ceremony number / year (restricted to safe sections, strictly excluding Latin Grammy)
        var safeProseRaw = ExtractGrammySafeProse(wiki);
        if ((tableWins > 0 || tableNoms > 0) && !ceremony.HasValue)
        {
            var pCer = Regex.Match(safeProseRaw, @"(?<!Latin\s+)(\d{1,2})(?:st|nd|rd|th)\s+Annual\s+Grammy\s+Awards", RegexOptions.IgnoreCase);
            if (pCer.Success && int.TryParse(pCer.Groups[1].Value, out var pc) && pc is >= 1 and <= 99)
                ceremony = pc;
        }
        if ((tableWins > 0 || tableNoms > 0) && !year.HasValue)
        {
            var pYr = Regex.Match(safeProseRaw, @"at\s+the\s+(?:\[\[[^|\]]*\|)?(19[5-9]\d|20[0-2]\d)\s+(?!Latin\s+)Grammy\s+Awards", RegexOptions.IgnoreCase);
            if (pYr.Success && int.TryParse(pYr.Groups[1].Value, out var py))
                year = py;
            else if (ceremony.HasValue && ceremony.Value >= 3)
                year = 1958 + ceremony.Value;
        }

        bool isOverallFutureCeremony = IsFutureUnawardedGrammy(ceremony, year);

        // Fallback: [[Category:Grammy Award for ...]] album-level wins when no awards table exists (never for future ceremonies)
        if (!isOverallFutureCeremony)
        {
            foreach (Match cm in Regex.Matches(wiki, @"\[\[Category:Grammy Award for ([^\]|]+)\]\]", RegexOptions.IgnoreCase))
            {
                var zhCat = TranslateGrammyCategory(cm.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(zhCat) && !entries.Any(e => e.Category.Equals(zhCat, StringComparison.OrdinalIgnoreCase)))
                {
                    entries.Add(new GrammyEntry { Category = zhCat, Won = true });
                    if (zhCat == "年度专辑")
                    {
                        foundAotyWin = true;
                        foundAotyNom = true;
                    }
                }
            }
        }

        // Strict Album of the Year WIN detection: ONLY from Wikipedia category/navbox tags directly on THIS album page (never for future ceremonies)
        if (!isOverallFutureCeremony && !foundAotyWin && Regex.IsMatch(wiki, @"\[\[\s*Category\s*:\s*Grammy Award for Album of the Year\b|\{\{\s*Grammy Award for Album of the Year\s*\}\}", RegexOptions.IgnoreCase))
        {
            foundAotyWin = true;
            foundAotyNom = true;
            if (tableWins == 0) tableWins = 1;
            if (tableNoms == 0) tableNoms = 1;
            highlights.Insert(0, "年度专辑 (获奖)");
            if (!entries.Any(e => e.Category == "年度专辑"))
                entries.Insert(0, new GrammyEntry { Category = "年度专辑", Won = true });
        }
        else if (!foundAotyNom)
        {
            // Restrict nomination prose fallback strictly to Lead + Accolades/Awards/Reception (never Background/Legacy or Latin Grammy!)
            var prose = safeProseRaw;
            prose = Regex.Replace(prose, @"<ref\b[^>]*>[\s\S]*?</ref>|<ref\b[^/>]*/>", " ", RegexOptions.IgnoreCase);
            prose = Regex.Replace(prose, @"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]", "$1");
            prose = prose.Replace("'''", "").Replace("''", "");

            foreach (var sent in Regex.Split(prose, @"(?<=[.!?])\s+"))
            {
                if (!Regex.IsMatch(sent, @"(?<!Latin\s+)\bGrammy\b", RegexOptions.IgnoreCase)) continue;
                if (!Regex.IsMatch(sent, @"\bnominated\s+for\b[^.]{0,120}\bAlbum\s+of\s+the\s+Year\b", RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(sent, @"\b(?:Latin\s+Grammy|lack\s+of|snub|failed|not\s+nominated|previous\s+album|prior\s+album|predecessor|following\s+album|Academy\s+of\s+Country|Country\s+Music\s+Association|Juno\s+Award|People'?s\s+Choice|iHeartRadio|Japan\s+Gold\s+Disc)\b", RegexOptions.IgnoreCase))
                    continue;
                foundAotyNom = true;
                if (tableNoms == 0) tableNoms = 1;
                highlights.Add("年度专辑 (提名)");
                if (!entries.Any(e => e.Category == "年度专辑"))
                    entries.Add(new GrammyEntry { Category = "年度专辑", Won = false });
                if (!ceremony.HasValue)
                {
                    var sCer = Regex.Match(sent, @"(?<!Latin\s+)(\d{1,2})(?:st|nd|rd|th)\s+Annual\s+Grammy\s+Awards", RegexOptions.IgnoreCase);
                    if (sCer.Success && int.TryParse(sCer.Groups[1].Value, out var sc) && sc is >= 1 and <= 99)
                    {
                        ceremony = sc;
                        year ??= sc >= 3 ? 1958 + sc : null;
                    }
                }
                break;
            }
        }

        // Final post-parse safety enforcement for unawarded future ceremonies
        if (IsFutureUnawardedGrammy(ceremony, year))
        {
            tableWins = 0;
            foundAotyWin = false;
            foreach (var e in entries)
            {
                e.Won = false;
            }
            for (int hi = 0; hi < highlights.Count; hi++)
            {
                highlights[hi] = highlights[hi].Replace("(获奖)", "(提名)");
            }
        }

        if (entries.Count > 0)
        {
            entries = MergeGrammyEntries(entries, null, critics.MatchedAlbumTitle);
            if (tableWins == 0 && !IsFutureUnawardedGrammy(ceremony, year)) tableWins = entries.Count(x => x.Won);
            if (tableNoms == 0) tableNoms = entries.Count;
        }

        if (tableWins > 0 || tableNoms > 0)
        {
            critics.GrammyWins ??= tableWins;
            critics.GrammyNominations ??= Math.Max(tableNoms, tableWins);
            critics.GrammyCeremony ??= ceremony;
            critics.GrammyYear ??= year;
            critics.GrammyAotyWin = critics.GrammyAotyWin || foundAotyWin;
            critics.GrammyAotyNom = critics.GrammyAotyNom || foundAotyNom;
            if (critics.GrammyHighlights.Count == 0 && highlights.Count > 0)
            {
                critics.GrammyHighlights.AddRange(highlights.Distinct().Take(3));
            }
            if (entries.Count > 0)
            {
                critics.GrammyEntries = MergeGrammyEntries(critics.GrammyEntries, entries, critics.MatchedAlbumTitle);
            }
        }
    }

    private async Task<string?> DownloadImageAsDataUrlAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length == 0) return null;
            var mime = (bytes.Length >= 4 && bytes[0] == 0x89 && bytes[1] == 0x50) ? "image/png" : "image/jpeg";
            return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
        }
        catch
        {
            return null;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
