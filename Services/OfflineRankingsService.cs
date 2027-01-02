using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using AppleMusicCompanion.Models;

namespace AppleMusicCompanion.Services;

public sealed class OfflineRankingsService
{
    private readonly object _lock = new();
    private readonly string _overridesPath;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private sealed class IndexedRecord<T> where T : class
    {
        public required T Item { get; init; }
        public required string NormArtist { get; init; }
        public required string NormAlbum { get; init; }
        public required string CompactArtist { get; init; }
        public required string CompactAlbum { get; init; }
        public bool IsReRecording { get; init; }
    }

    private sealed class IndexedCatalog<T> where T : class
    {
        private readonly Dictionary<string, T> _byKey = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<IndexedRecord<T>>> _byCompactAlbum = new(StringComparer.Ordinal);
        private readonly List<IndexedRecord<T>> _all = new();

        public int Count => _all.Count;
        public IEnumerable<T> Items => _all.Select(x => x.Item);

        public void Clear()
        {
            _byKey.Clear();
            _byCompactAlbum.Clear();
            _all.Clear();
        }

        // Re-recordings (e.g. "(Taylor's Version)") get their own key space so they never collide with the original release
        private static string BuildVersionedKey(string artist, string album, bool isReRecording)
        {
            var key = MetadataCleaner.BuildAlbumKey(artist, album);
            return isReRecording ? key + "::rerecord" : key;
        }

        public void Add(T item, string artist, string album, bool overwriteKey = false)
        {
            var isReRecording = MetadataCleaner.IsReRecording(album);
            var key = BuildVersionedKey(artist, album, isReRecording);
            if (overwriteKey) _byKey[key] = item;
            else _byKey.TryAdd(key, item);

            var normArtist = MetadataCleaner.NormalizeForMatch(artist);
            var normAlbum = MetadataCleaner.NormalizeForMatch(album);
            var compactArtist = normArtist.Replace(" ", "");
            var compactAlbum = normAlbum.Replace(" ", "");

            var rec = new IndexedRecord<T>
            {
                Item = item,
                NormArtist = normArtist,
                NormAlbum = normAlbum,
                CompactArtist = compactArtist,
                CompactAlbum = compactAlbum,
                IsReRecording = isReRecording
            };
            _all.Add(rec);

            if (!string.IsNullOrEmpty(compactAlbum))
            {
                if (!_byCompactAlbum.TryGetValue(compactAlbum, out var bucket))
                {
                    bucket = new List<IndexedRecord<T>>();
                    _byCompactAlbum[compactAlbum] = bucket;
                }
                if (overwriteKey) bucket.Insert(0, rec);
                else bucket.Add(rec);
            }
        }

        public T? Find(string artist, string album)
        {
            if (string.IsNullOrWhiteSpace(album)) return null;

            var wantReRecording = MetadataCleaner.IsReRecording(album);
            var key = BuildVersionedKey(artist, album, wantReRecording);
            if (_byKey.TryGetValue(key, out var exact))
            {
                return exact;
            }

            var normArtist = MetadataCleaner.NormalizeForMatch(MetadataCleaner.ExtractPrimaryArtist(artist));
            var normAlbum = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(album));
            if (string.IsNullOrEmpty(normAlbum)) return null;

            var compactArtist = normArtist.Replace(" ", "");
            var compactAlbum = normAlbum.Replace(" ", "");

            if (_byCompactAlbum.TryGetValue(compactAlbum, out var bucket))
            {
                foreach (var rec in bucket)
                {
                    if (rec.IsReRecording != wantReRecording) continue;
                    bool artistOk = string.IsNullOrEmpty(normArtist)
                        || ArtistMatches(rec.NormArtist, normArtist)
                        || (!string.IsNullOrEmpty(compactArtist) && rec.CompactArtist == compactArtist);
                    if (artistOk) return rec.Item;
                }
            }

            // Prefix-match fallback on pre-normalized records (zero allocations)
            if (normAlbum.Length >= 5)
            {
                foreach (var rec in _all)
                {
                    if (rec.NormAlbum.Length < 5) continue;
                    if (rec.IsReRecording != wantReRecording) continue;
                    bool artistOk = string.IsNullOrEmpty(normArtist)
                        || ArtistMatches(rec.NormArtist, normArtist)
                        || (!string.IsNullOrEmpty(compactArtist) && rec.CompactArtist == compactArtist);
                    if (!artistOk) continue;

                    if (rec.NormAlbum.StartsWith(normAlbum, StringComparison.Ordinal)
                        || normAlbum.StartsWith(rec.NormAlbum, StringComparison.Ordinal))
                    {
                        return rec.Item;
                    }
                }
            }

            // Generic wildcard fallback for asterisk-masked words not yet in MetadataCleaner's dictionary
            if (album.Contains('*'))
            {
                var wildcardPattern = BuildWildcardAlbumRegex(MetadataCleaner.CleanAlbumTitle(album));
                if (wildcardPattern != null)
                {
                    foreach (var rec in _all)
                    {
                        if (rec.IsReRecording != wantReRecording) continue;
                        bool artistOk = string.IsNullOrEmpty(normArtist)
                            || ArtistMatches(rec.NormArtist, normArtist)
                            || (!string.IsNullOrEmpty(compactArtist) && rec.CompactArtist == compactArtist);
                        if (!artistOk) continue;

                        if (wildcardPattern.IsMatch(rec.NormAlbum))
                        {
                            return rec.Item;
                        }
                    }
                }
            }

            return null;
        }

        public List<T> FindAll(string artist, string album)
        {
            var results = new List<T>();
            if (string.IsNullOrWhiteSpace(album)) return results;
            var wantReRecording = MetadataCleaner.IsReRecording(album);

            var normArtist = MetadataCleaner.NormalizeForMatch(MetadataCleaner.ExtractPrimaryArtist(artist));
            var normAlbum = MetadataCleaner.NormalizeForMatch(MetadataCleaner.CleanAlbumTitle(album));
            if (string.IsNullOrEmpty(normAlbum)) return results;

            var compactArtist = normArtist.Replace(" ", "");
            var compactAlbum = normAlbum.Replace(" ", "");
            var seen = new HashSet<T>(ReferenceEqualityComparer.Instance);

            if (_byCompactAlbum.TryGetValue(compactAlbum, out var bucket))
            {
                foreach (var rec in bucket)
                {
                    if (rec.IsReRecording != wantReRecording) continue;
                    bool artistOk = string.IsNullOrEmpty(normArtist)
                        || ArtistMatches(rec.NormArtist, normArtist)
                        || (!string.IsNullOrEmpty(compactArtist) && rec.CompactArtist == compactArtist);
                    if (artistOk && seen.Add(rec.Item)) results.Add(rec.Item);
                }
            }

            if (results.Count == 0 && normAlbum.Length >= 5)
            {
                foreach (var rec in _all)
                {
                    if (rec.NormAlbum.Length < 5) continue;
                    if (rec.IsReRecording != wantReRecording) continue;
                    bool artistOk = string.IsNullOrEmpty(normArtist)
                        || ArtistMatches(rec.NormArtist, normArtist)
                        || (!string.IsNullOrEmpty(compactArtist) && rec.CompactArtist == compactArtist);
                    if (!artistOk) continue;

                    if ((rec.NormAlbum.StartsWith(normAlbum, StringComparison.Ordinal)
                         || normAlbum.StartsWith(rec.NormAlbum, StringComparison.Ordinal))
                        && seen.Add(rec.Item))
                    {
                        results.Add(rec.Item);
                    }
                }
            }

            return results;
        }

        private static Regex? BuildWildcardAlbumRegex(string rawAlbum)
        {
            if (string.IsNullOrWhiteSpace(rawAlbum) || !rawAlbum.Contains('*')) return null;

            var s = rawAlbum.ToLowerInvariant()
                .Replace("•", "")
                .Replace("·", "")
                .Replace("∙", "")
                .Replace("&", " and ")
                .Replace("’", "'")
                .Replace("‘", "'");

            s = Regex.Replace(s, @"[^\p{L}\p{Nd}\*\s]", " ");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            if (s.StartsWith("the ", StringComparison.Ordinal) && s.Length > 4)
            {
                s = s[4..];
            }
            if (!s.Contains('*')) return null;

            // Avoid overly broad patterns made only of wildcards
            var nonWildcardChars = s.Count(c => c != '*' && c != ' ');
            if (nonWildcardChars < 2) return null;

            var parts = Regex.Matches(s, @"\*+|[^\*]+");
            var pattern = new System.Text.StringBuilder("^");
            foreach (Match m in parts)
            {
                var val = m.Value;
                if (val[0] == '*')
                {
                    pattern.Append(val.Length == 1 ? @"[\p{L}\p{Nd}]+" : $@"[\p{{L}}\p{{Nd}}]{{{val.Length}}}");
                }
                else
                {
                    pattern.Append(Regex.Escape(val));
                }
            }
            pattern.Append('$');
            return new Regex(pattern.ToString(), RegexOptions.Compiled);
        }
    }

    private readonly IndexedCatalog<Rs500Entry> _rs500 = new();
    private readonly IndexedCatalog<YearEndOfflineRecord> _yearEnd = new();
    private readonly IndexedCatalog<DecadeRankRecord> _aoty2010s = new();
    private readonly IndexedCatalog<DecadeRankRecord> _aotyYearEnd = new();
    private readonly IndexedCatalog<DecadeRankRecord> _mtc2000s = new();
    private readonly IndexedCatalog<Decade2010sListsOfflineRecord> _decade2010sLists = new();
    private readonly IndexedCatalog<UserScoreOfflineRecord> _builtInUserScores = new();
    private readonly IndexedCatalog<GrammyOfflineRecord> _grammy = new();
    private readonly IndexedCatalog<GmaOfflineRecord> _gma = new();
    private readonly IndexedCatalog<RegionalAwardOfflineRecord> _krAlbumAwards = new();
    private readonly IndexedCatalog<RegionalAwardOfflineRecord> _krSingleAwards = new();
    private readonly IndexedCatalog<RegionalAwardOfflineRecord> _jpAlbumAwards = new();
    private readonly IndexedCatalog<RegionalAwardOfflineRecord> _jpSingleAwards = new();
    private readonly IndexedCatalog<Bb200OfflineRecord> _bb200Runs = new();
    private readonly IndexedCatalog<Hot100RunOfflineRecord> _hot100Runs = new();
    private readonly IndexedCatalog<SpotifyDailyOfflineRecord> _spotifyDaily = new();
    private readonly IndexedCatalog<Bb200YearEndOfflineRecord> _bb200YearEnd = new();
    private readonly IndexedCatalog<Hot100YearEndOfflineRecord> _hot100YearEnd = new();
    private readonly IndexedCatalog<IfpiAlbumOfflineRecord> _ifpiAlbums = new();
    private readonly IndexedCatalog<IfpiSingleOfflineRecord> _ifpiSingles = new();
    private readonly IndexedCatalog<RiaaAlbumOfflineRecord> _riaaAlbums = new();
    private readonly IndexedCatalog<CmSalesOfflineRecord> _builtInCmSales = new();
    private readonly IndexedCatalog<MelonOfflineRecord> _melonCharts = new();
    private readonly IndexedCatalog<Hot100RunOfflineRecord> _bbJapanRuns = new();
    private readonly IndexedCatalog<Hot100YearEndOfflineRecord> _bbJapanYearEnd = new();
    private readonly IndexedCatalog<OriconNo1OfflineRecord> _oriconAlbums = new();
    private readonly IndexedCatalog<OriconNo1OfflineRecord> _oriconSingles = new();

    private readonly HashSet<string> _knownKoreanArtists = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownJapaneseArtists = new(StringComparer.Ordinal);
    private int _gmaUniqueCount;
    private int _krAwardsAlbumUniqueCount;
    private int _krAwardsSingleUniqueCount;
    private int _jpAwardsAlbumUniqueCount;
    private int _jpAwardsSingleUniqueCount;
    private int _melonUniqueCount;
    private int _bbJapanRunsUniqueCount;
    private int _bbJapanYearEndUniqueCount;
    private int _oriconAlbumUniqueCount;
    private int _oriconSingleUniqueCount;

    private int _decade2010sPubCount;
    private int _yearEndPubCount;
    private int _yearEndEntryCount;
    private int _yearEndMinYear;
    private int _yearEndMaxYear;
    private int _aotyYearEndMinYear;
    private int _aotyYearEndMaxYear;
    private int _aotyYearEndYearCount;
    private int _builtInRymCount;
    private int _builtInAotyCount;

    private AotyCustomOverrides _customOverrides = new();
    private readonly IndexedCatalog<DecadeRankRecord> _custom2010s = new();
    private readonly IndexedCatalog<DecadeRankRecord> _customYearEnd = new();
    private readonly IndexedCatalog<UserScoreOfflineRecord> _customUserScores = new();
    private readonly IndexedCatalog<CmSalesOfflineRecord> _customCmSales = new();

    public OfflineRankingsService(string? customOverridesDirectory = null)
    {
        var dataDir = string.IsNullOrWhiteSpace(customOverridesDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AppleMusicCompanion")
            : customOverridesDirectory;
        Directory.CreateDirectory(dataDir);
        _overridesPath = Path.Combine(dataDir, "aoty_overrides.json");
        LoadData();
    }

    private void LoadData()
    {
        lock (_lock)
        {
            var baseDir = AppContext.BaseDirectory;

            LoadList(Path.Combine(baseDir, "Data", "rs500_albums.json"), _rs500, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "yearend_lists.json"), _yearEnd, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "aoty_2010s.json"), _aoty2010s, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "aoty_yearend.json"), _aotyYearEnd, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "mtc_2000s.json"), _mtc2000s, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "decade_2010s_lists.json"), _decade2010sLists, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "user_scores_snapshot.json"), _builtInUserScores, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "grammy_albums.json"), _grammy, x => x.Artist, x => x.Album);
            LoadGmaAwards(Path.Combine(baseDir, "Data", "gma_albums.json"));
            LoadRegionalAwards(Path.Combine(baseDir, "Data", "kr_awards.json"), _krAlbumAwards, _krSingleAwards, out _krAwardsAlbumUniqueCount, out _krAwardsSingleUniqueCount);
            LoadRegionalAwards(Path.Combine(baseDir, "Data", "jp_awards.json"), _jpAlbumAwards, _jpSingleAwards, out _jpAwardsAlbumUniqueCount, out _jpAwardsSingleUniqueCount);
            LoadList(Path.Combine(baseDir, "Data", "bb200_runs.json"), _bb200Runs, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "hot100_runs.json"), _hot100Runs, x => x.Artist, x => x.Track);
            LoadList(Path.Combine(baseDir, "Data", "spotify_daily_totals.json"), _spotifyDaily, x => x.Artist, x => x.Track);
            LoadList(Path.Combine(baseDir, "Data", "bb200_yearend.json"), _bb200YearEnd, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "hot100_yearend.json"), _hot100YearEnd, x => x.Artist, x => x.Track);
            LoadList(Path.Combine(baseDir, "Data", "riaa_albums.json"), _riaaAlbums, x => x.Artist, x => x.Album);
            LoadList(Path.Combine(baseDir, "Data", "cm_sales.json"), _builtInCmSales, x => x.Artist, x => x.Album);
            LoadIfpiCharts(Path.Combine(baseDir, "Data", "ifpi_global_charts.json"));
            SeedCuratedEastAsianArtists();
            LoadMelonCharts(Path.Combine(baseDir, "Data", "melon_charts.json"));
            LoadBbJapanRuns(Path.Combine(baseDir, "Data", "bbjapan_runs.json"));
            LoadBbJapanYearEnd(Path.Combine(baseDir, "Data", "bbjapan_yearend.json"));
            LoadOriconCharts(Path.Combine(baseDir, "Data", "oricon_charts.json"));

            var decPubs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rec in _decade2010sLists.Items)
            {
                if (rec.Lists == null) continue;
                foreach (var le in rec.Lists)
                    if (!string.IsNullOrWhiteSpace(le.Publication)) decPubs.Add(le.Publication);
            }
            _decade2010sPubCount = decPubs.Count;

            // Compute built-in year-end coverage summary once at load time
            var pubs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int entries = 0;
            int minYr = int.MaxValue;
            int maxYr = 0;
            foreach (var rec in _yearEnd.Items)
            {
                if (rec.Lists == null) continue;
                foreach (var le in rec.Lists)
                {
                    entries++;
                    if (!string.IsNullOrWhiteSpace(le.Publication)) pubs.Add(le.Publication);
                    if (le.Year > 0)
                    {
                        if (le.Year < minYr) minYr = le.Year;
                        if (le.Year > maxYr) maxYr = le.Year;
                    }
                }
            }
            _yearEndPubCount = pubs.Count;
            _yearEndEntryCount = entries;
            _yearEndMinYear = minYr == int.MaxValue ? 0 : minYr;
            _yearEndMaxYear = maxYr;

            var aotyYears = new HashSet<int>();
            int aotyMinYr = int.MaxValue;
            int aotyMaxYr = 0;
            foreach (var rec in _aotyYearEnd.Items)
            {
                if (rec.Year > 0)
                {
                    aotyYears.Add(rec.Year);
                    if (rec.Year < aotyMinYr) aotyMinYr = rec.Year;
                    if (rec.Year > aotyMaxYr) aotyMaxYr = rec.Year;
                }
            }
            _aotyYearEndYearCount = aotyYears.Count;
            _aotyYearEndMinYear = aotyMinYr == int.MaxValue ? 0 : aotyMinYr;
            _aotyYearEndMaxYear = aotyMaxYr;

            int rymCnt = 0, aotyCnt = 0;
            foreach (var us in _builtInUserScores.Items)
            {
                if (us.Rym.HasValue) rymCnt++;
                if (us.Aoty.HasValue) aotyCnt++;
            }
            _builtInRymCount = rymCnt;
            _builtInAotyCount = aotyCnt;

            LoadCustomOverridesLocked();
        }
    }

    private void LoadCustomOverridesLocked()
    {
        _custom2010s.Clear();
        _customYearEnd.Clear();
        _customUserScores.Clear();
        _customCmSales.Clear();

        if (!File.Exists(_overridesPath)) return;

        try
        {
            var loaded = JsonSerializer.Deserialize<AotyCustomOverrides>(File.ReadAllText(_overridesPath), JsonOpts);
            if (loaded == null) return;
            _customOverrides = loaded;
            _customOverrides.Decade2010s ??= new();
            _customOverrides.YearEndByYear ??= new();
            _customOverrides.CustomUserScores ??= new();
            _customOverrides.CustomCmSales ??= new();

            bool cleaned = SanitizeLoadedOverridesLocked();
            if (cleaned)
            {
                try { SaveOverridesLocked(); } catch { }
            }

            foreach (var item in _customOverrides.Decade2010s)
            {
                _custom2010s.Add(item, item.Artist, item.Album);
            }

            foreach (var (yr, list) in _customOverrides.YearEndByYear)
            {
                foreach (var item in list)
                {
                    item.Year = yr;
                    _customYearEnd.Add(item, item.Artist, item.Album);
                }
            }

            foreach (var us in _customOverrides.CustomUserScores)
            {
                _customUserScores.Add(us, us.Artist, us.Album, overwriteKey: true);
            }

            foreach (var cm in _customOverrides.CustomCmSales)
            {
                _customCmSales.Add(cm, cm.Artist, cm.Album, overwriteKey: true);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OfflineRankings] Failed to load overrides: {ex.Message}");
        }
    }

    private bool SanitizeLoadedOverridesLocked()
    {
        bool changed = false;

        // Detect and drop historically corrupted decade2010s batches (e.g. "2Kanye West", "3Beyoncé")
        if (_customOverrides.Decade2010s.Count > 0)
        {
            int gluedCount = _customOverrides.Decade2010s.Count(x => HasGluedLeadingRank(x.Artist));
            if (gluedCount > _customOverrides.Decade2010s.Count / 2)
            {
                _customOverrides.Decade2010s.Clear();
                changed = true;
            }
            else
            {
                int before = _customOverrides.Decade2010s.Count;
                _customOverrides.Decade2010s.RemoveAll(x => IsNoiseArtistOrAlbum(x.Artist, x.Album));
                if (_customOverrides.Decade2010s.Count != before) changed = true;
            }
        }

        foreach (var yr in _customOverrides.YearEndByYear.Keys.ToList())
        {
            var list = _customOverrides.YearEndByYear[yr];
            int before = list.Count;
            list.RemoveAll(x => IsNoiseArtistOrAlbum(x.Artist, x.Album));
            if (list.Count != before) changed = true;
            if (list.Count == 0)
            {
                _customOverrides.YearEndByYear.Remove(yr);
                changed = true;
            }
        }

        if (_customOverrides.CustomUserScores.Count > 0)
        {
            int before = _customOverrides.CustomUserScores.Count;
            _customOverrides.CustomUserScores.RemoveAll(x => IsNoiseArtistOrAlbum(x.Artist, x.Album));
            if (_customOverrides.CustomUserScores.Count != before) changed = true;
        }

        if (_customOverrides.CustomCmSales.Count > 0)
        {
            int before = _customOverrides.CustomCmSales.Count;
            _customOverrides.CustomCmSales.RemoveAll(x => IsNoiseArtistOrAlbum(x.Artist, x.Album) || ((x.CspcEas ?? 0) <= 0 && (x.PureSales ?? 0) <= 0));
            if (_customOverrides.CustomCmSales.Count != before) changed = true;
        }

        return changed;
    }

    public (int Removed, string Label) ClearCustomOverrides(string scope, int? year)
    {
        lock (_lock)
        {
            int removed = 0;
            string label;

            switch ((scope ?? "all").ToLowerInvariant())
            {
                case "rym_chart":
                case "aoty_users":
                case "users":
                    removed = _customOverrides.CustomUserScores.Count;
                    _customOverrides.CustomUserScores.Clear();
                    label = "自定义用户评分";
                    break;
                case "cm_sales":
                case "chartmasters":
                    removed = _customOverrides.CustomCmSales.Count;
                    _customOverrides.CustomCmSales.Clear();
                    label = "ChartMasters 销量导入数据";
                    break;
                case "2010s":
                    removed = _customOverrides.Decade2010s.Count;
                    _customOverrides.Decade2010s.Clear();
                    label = "AOTY 2010s 导入数据";
                    break;
                case "yearend" when year.HasValue:
                    if (_customOverrides.YearEndByYear.TryGetValue(year.Value, out var list))
                    {
                        removed = list.Count;
                        _customOverrides.YearEndByYear.Remove(year.Value);
                    }
                    label = $"AOTY {year.Value} 年终榜导入数据";
                    break;
                default:
                    removed = _customOverrides.Decade2010s.Count
                        + _customOverrides.CustomUserScores.Count
                        + _customOverrides.CustomCmSales.Count
                        + _customOverrides.YearEndByYear.Values.Sum(l => l.Count);
                    _customOverrides.Decade2010s.Clear();
                    _customOverrides.CustomUserScores.Clear();
                    _customOverrides.CustomCmSales.Clear();
                    _customOverrides.YearEndByYear.Clear();
                    label = "全部已导入自定义榜单";
                    break;
            }

            SaveOverridesLocked();
            LoadCustomOverridesLocked();
            return (removed, label);
        }
    }

    public (int Count, List<string> PreviewTop3) ImportAotyListText(string targetKind, int? year, string rawText)
    {
        if (targetKind.Equals("rym_chart", StringComparison.OrdinalIgnoreCase))
        {
            var parsedRym = ParseRymChartContent(rawText);
            int count = MergeCustomUserScores(parsedRym);
            var preview = parsedRym
                .Take(3)
                .Select(x => x.RymRank.HasValue
                    ? $"#{x.RymRank} {x.Artist} - {x.Album} ({x.Rym:0.00})"
                    : $"{x.Artist} - {x.Album} ({x.Rym:0.00})")
                .ToList();
            return (count, preview);
        }

        if (targetKind.Equals("cm_sales", StringComparison.OrdinalIgnoreCase)
            || targetKind.Equals("chartmasters", StringComparison.OrdinalIgnoreCase))
        {
            var parsedCm = ParseCmSalesContent(rawText);
            return MergeSyncedCmSales(parsedCm);
        }

        if (targetKind.Equals("aoty_users", StringComparison.OrdinalIgnoreCase))
        {
            var parsedAotyUsers = ParseAotyUserRatingsContent(rawText);
            int count = MergeCustomUserScores(parsedAotyUsers);
            var preview = parsedAotyUsers
                .Take(3)
                .Select(x => $"{x.Artist} - {x.Album} ({x.Aoty})")
                .ToList();
            return (count, preview);
        }

        var parsed = ParseAotyListContent(rawText, year ?? 2010);
        if (parsed.Count == 0) return (0, new List<string>());

        lock (_lock)
        {
            if (targetKind.Equals("2010s", StringComparison.OrdinalIgnoreCase))
            {
                _customOverrides.Decade2010s = parsed;
            }
            else if (year.HasValue && year.Value is >= 1960 and <= 2035)
            {
                foreach (var p in parsed) p.Year = year.Value;
                _customOverrides.YearEndByYear[year.Value] = parsed;
            }
            else
            {
                return (0, new List<string>());
            }

            SaveOverridesLocked();
            LoadCustomOverridesLocked();
        }

        var listPreview = parsed
            .Take(3)
            .Select(x => $"#{x.Rank} {x.Artist} - {x.Album}")
            .ToList();
        return (parsed.Count, listPreview);
    }

    public (int Count, List<string> PreviewTop3) MergeSyncedUserScores(IEnumerable<UserScoreOfflineRecord> records)
    {
        var valid = new List<UserScoreOfflineRecord>();
        foreach (var raw in records)
        {
            if (raw == null) continue;
            var artist = (raw.Artist ?? string.Empty).Trim();
            var album = (raw.Album ?? string.Empty).Trim();
            if (IsNoiseArtistOrAlbum(artist, album)) continue;

            double? rym = raw.Rym is >= 0.5 and <= 5.0 ? Math.Round(raw.Rym.Value, 2) : null;
            int? rymRank = raw.RymRank is >= 1 and <= 5000 ? raw.RymRank : null;
            int? aoty = raw.Aoty is >= 1 and <= 100 ? raw.Aoty : null;
            int? aotyCount = raw.AotyCount is >= 1 and <= 5000000 ? raw.AotyCount : null;

            if (!rym.HasValue && !aoty.HasValue) continue;

            valid.Add(new UserScoreOfflineRecord
            {
                Artist = artist,
                Album = album,
                Rym = rym,
                RymRank = rymRank,
                Aoty = aoty,
                AotyCount = aotyCount
            });
        }

        if (valid.Count == 0) return (0, new List<string>());

        int count = MergeCustomUserScores(valid);
        var preview = valid
            .Take(3)
            .Select(x => x.Rym.HasValue
                ? $"{x.Artist} - {x.Album} (RYM {x.Rym:0.00})"
                : $"{x.Artist} - {x.Album} (AOTY {x.Aoty})")
            .ToList();
        return (count, preview);
    }

    public (int Count, List<string> PreviewTop3) MergeSyncedListItems(string targetKind, int? year, IEnumerable<DecadeRankRecord> records)
    {
        var valid = new List<DecadeRankRecord>();
        foreach (var raw in records)
        {
            if (raw == null) continue;
            var artist = (raw.Artist ?? string.Empty).Trim();
            var album = (raw.Album ?? string.Empty).Trim();
            if (raw.Rank is < 1 or > 500) continue;
            if (IsNoiseArtistOrAlbum(artist, album)) continue;

            valid.Add(new DecadeRankRecord
            {
                Rank = raw.Rank,
                Artist = artist,
                Album = album,
                Year = year ?? raw.Year
            });
        }

        if (valid.Count == 0) return (0, new List<string>());
        var deduped = DeduplicateByRank(valid);

        lock (_lock)
        {
            if (targetKind.Equals("2010s", StringComparison.OrdinalIgnoreCase))
            {
                _customOverrides.Decade2010s = deduped;
            }
            else if (year.HasValue && year.Value is >= 1960 and <= 2035)
            {
                foreach (var p in deduped) p.Year = year.Value;
                _customOverrides.YearEndByYear[year.Value] = deduped;
            }
            else
            {
                return (0, new List<string>());
            }

            SaveOverridesLocked();
            LoadCustomOverridesLocked();
        }

        var preview = deduped.Take(3).Select(x => $"#{x.Rank} {x.Artist} - {x.Album}").ToList();
        return (deduped.Count, preview);
    }

    private int MergeCustomUserScores(List<UserScoreOfflineRecord> incoming)
    {
        if (incoming.Count == 0) return 0;

        lock (_lock)
        {
            var map = new Dictionary<string, UserScoreOfflineRecord>(StringComparer.Ordinal);
            foreach (var existing in _customOverrides.CustomUserScores)
            {
                map[MetadataCleaner.BuildAlbumKey(existing.Artist, existing.Album)] = existing;
            }

            foreach (var item in incoming)
            {
                var key = MetadataCleaner.BuildAlbumKey(item.Artist, item.Album);
                if (map.TryGetValue(key, out var prev))
                {
                    if (item.Rym.HasValue) prev.Rym = item.Rym;
                    if (item.RymRank.HasValue) prev.RymRank = item.RymRank;
                    if (item.Aoty.HasValue) prev.Aoty = item.Aoty;
                    if (item.AotyCount.HasValue) prev.AotyCount = item.AotyCount;
                }
                else
                {
                    map[key] = item;
                }
            }

            _customOverrides.CustomUserScores = map.Values.ToList();
            SaveOverridesLocked();
            LoadCustomOverridesLocked();
        }

        return incoming.Count;
    }

    private void SaveOverridesLocked()
    {
        File.WriteAllText(_overridesPath, JsonSerializer.Serialize(_customOverrides, JsonOpts));
    }

    public object GetOverridesSummary()
    {
        lock (_lock)
        {
            return new
            {
                decade2010sCount = _customOverrides.Decade2010s.Count,
                customUserScoresCount = _customOverrides.CustomUserScores.Count,
                customCmSalesCount = _customOverrides.CustomCmSales.Count,
                yearEndYears = _customOverrides.YearEndByYear
                    .OrderByDescending(kv => kv.Key)
                    .Select(kv => new { year = kv.Key, count = kv.Value.Count })
                    .ToList(),
                builtInSummary = new
                {
                    rs500Count = _rs500.Count,
                    mtc2000sCount = _mtc2000s.Count,
                    aoty2010sCount = _aoty2010s.Count,
                    decade2010sPubs = _decade2010sPubCount,
                    decade2010sAlbums = _decade2010sLists.Count,
                    grammyCount = _grammy.Count,
                    gmaCount = _gmaUniqueCount,
                    krAwardsAlbumCount = _krAwardsAlbumUniqueCount,
                    krAwardsSingleCount = _krAwardsSingleUniqueCount,
                    jpAwardsAlbumCount = _jpAwardsAlbumUniqueCount,
                    jpAwardsSingleCount = _jpAwardsSingleUniqueCount,
                    bb200Count = _bb200Runs.Count,
                    hot100RunsCount = _hot100Runs.Count,
                    spotifyDailyCount = _spotifyDaily.Count,
                    bb200YearEndCount = _bb200YearEnd.Count,
                    hot100YearEndCount = _hot100YearEnd.Count,
                    ifpiAlbumsCount = _ifpiAlbums.Count,
                    ifpiSinglesCount = _ifpiSingles.Count,
                    riaaCount = _riaaAlbums.Count,
                    cmSalesCount = _builtInCmSales.Count,
                    melonCount = _melonUniqueCount,
                    bbJapanRunsCount = _bbJapanRunsUniqueCount,
                    bbJapanYearEndCount = _bbJapanYearEndUniqueCount,
                    oriconAlbumsCount = _oriconAlbumUniqueCount,
                    oriconSinglesCount = _oriconSingleUniqueCount,
                    yearEndAlbums = _yearEnd.Count,
                    yearEndEntries = _yearEndEntryCount,
                    yearEndPublications = _yearEndPubCount,
                    yearEndMinYear = _yearEndMinYear,
                    yearEndMaxYear = _yearEndMaxYear,
                    aotyYearEndCount = _aotyYearEnd.Count,
                    aotyYearEndMinYear = _aotyYearEndMinYear,
                    aotyYearEndMaxYear = _aotyYearEndMaxYear,
                    aotyYearEndYearsCount = _aotyYearEndYearCount,
                    userScoreTotalCount = _builtInUserScores.Count,
                    userScoreRymCount = _builtInRymCount,
                    userScoreAotyCount = _builtInAotyCount
                }
            };
        }
    }

    private static readonly string[] DigitArtistPrefixes =
    {
        "2pac", "2 chainz", "2ne1", "2pm", "2am", "21 savage", "22-20s", "2814", "2unlimited", "2 unlimited",
        "3oh!3", "3 doors down", "311", "360", "38 special", "4 non blondes", "4hero", "40 below summer",
        "5 seconds of summer", "50 cent", "5000 volts", "6lack", "6ix9ine", "702", "808 state", "8ball",
        "98 degrees", "10cc", "10,000 maniacs", "100 gecs", "1000 homo djs", "12 rods", "13th floor elevators",
        "16 horsepower", "1975", "1990s", "20/20", "30 seconds to mars", "65daysofstatic", "88rising", "999"
    };

    private static bool StartsWithKnownDigitArtist(string text)
    {
        var lower = text.TrimStart().ToLowerInvariant();
        foreach (var prefix in DigitArtistPrefixes)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
            {
                if (lower.Length == prefix.Length) return true;
                char next = lower[prefix.Length];
                if (next is ' ' or '-' or '–' or '—' or ',' or '&' or '/' or '(' or '.')
                    return true;
            }
        }
        return false;
    }

    private static bool HasGluedLeadingRank(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return false;
        var trimmed = artist.Trim();
        if (StartsWithKnownDigitArtist(trimmed)) return false;
        return Regex.IsMatch(trimmed, @"^\d{1,3}[A-ZÀ-ÖØ-Þ]");
    }

    private static bool TryStripGluedRankPrefix(string text, out int rank, out string remainder)
    {
        rank = 0;
        remainder = text;
        var trimmed = text.Trim();
        if (StartsWithKnownDigitArtist(trimmed)) return false;

        var m = Regex.Match(trimmed, @"^(\d{1,3})([A-ZÀ-ÖØ-Þ][^\r\n]{2,})$");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var r) && r is >= 1 and <= 500)
        {
            rank = r;
            remainder = m.Groups[2].Value.Trim();
            return true;
        }
        return false;
    }

    private static string StripLeadingRankPrefix(string text)
    {
        var trimmed = text.Trim();
        var explicitMatch = Regex.Match(trimmed, @"^#?(\d{1,4})\s*[\.\):]\s*(.+)$");
        if (explicitMatch.Success)
        {
            return explicitMatch.Groups[2].Value.Trim();
        }
        if (TryStripGluedRankPrefix(trimmed, out _, out var stripped))
        {
            return stripped;
        }
        return trimmed;
    }

    private static bool IsNoiseArtistOrAlbum(string? artist, string? album)
    {
        var a = (artist ?? string.Empty).Trim();
        var al = (album ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(al)) return true;

        var combined = $"{a} - {al}".ToLowerInvariant();
        string[] noiseTokens =
        {
            "album of the year", "best albums", "commentslast", "view more", "show more", "load more",
            "sign in", "log in", "create account", "privacy policy", "terms of service", "cookie",
            "user score", "critic score", "filter by", "sort by", "rate your music", "sonemic",
            "metacritic", "all rights reserved", "follow us", "copyright", "newsletter"
        };
        foreach (var tok in noiseTokens)
        {
            if (combined.Contains(tok, StringComparison.Ordinal)) return true;
        }
        if (a.Equals("comments", StringComparison.OrdinalIgnoreCase)
            || al.Equals("view more", StringComparison.OrdinalIgnoreCase)
            || Regex.IsMatch(a, @"^comments\s*last\s*\d+", RegexOptions.IgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static bool IsLikelyScoreOrMetaLine(string line)
    {
        return Regex.IsMatch(line,
            @"^(\d+\s*(pts|points|lists?|ratings?|reviews?|comments?)|critic\s*score|user\s*score|based\s+on\b|view\s+more|comments\s*last|last\s*\d+|show\s+more|load\s+more|\(\d[\d,]*\)|must\s*hear|\[?list\]?|\d{1,3})$",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// Parses Ctrl+S HTML, Ctrl+A / Ctrl+C plain text, or CSV/TSV from RateYourMusic Charts pages
    /// (e.g. https://rateyourmusic.com/charts/top/album/all-time/ or /2020s/ or /2010s/)
    /// </summary>
    public static List<UserScoreOfflineRecord> ParseRymChartContent(string raw)
    {
        var results = new List<UserScoreOfflineRecord>();
        if (string.IsNullOrWhiteSpace(raw)) return results;

        // Pattern A: Saved RYM Charts HTML file (split per chart item block, never cross-row regex)
        if (raw.Contains("page_charts_section_charts_item", StringComparison.OrdinalIgnoreCase))
        {
            var blocks = SplitRymItemBlocks(raw);
            int autoRank = 1;
            foreach (var block in blocks)
            {
                if (!block.Contains("page_charts_section_charts_item_details_average_num", StringComparison.OrdinalIgnoreCase))
                    continue;

                var scoreMatch = Regex.Match(
                    block,
                    @"page_charts_section_charts_item_details_average_num[^>]*>\s*([0-4]\.\d{2}|5\.00)\s*<",
                    RegexOptions.IgnoreCase);
                if (!scoreMatch.Success || !double.TryParse(scoreMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rymScore))
                    continue;
                if (rymScore is < 0.5 or > 5.0) continue;

                int? parsedRank = autoRank;
                var posMatch = Regex.Match(block, @"\bid\s*=\s*""pos(\d{1,5})""", RegexOptions.IgnoreCase);
                if (posMatch.Success && int.TryParse(posMatch.Groups[1].Value, out var posVal) && posVal is >= 1 and <= 10000)
                {
                    parsedRank = posVal;
                }
                else
                {
                    var topLine = ExtractBalancedInnerHtml(block, "page_charts_section_charts_item_top_line");
                    if (!string.IsNullOrEmpty(topLine))
                    {
                        var rm = Regex.Match(StripHtml(topLine), @"\b#?(\d{1,5})\.?\b");
                        if (rm.Success && int.TryParse(rm.Groups[1].Value, out var rVal) && rVal is >= 1 and <= 10000)
                            parsedRank = rVal;
                    }
                }

                string album = ExtractRymTitle(block);
                string artist = ExtractRymArtist(block);
                if (IsNoiseArtistOrAlbum(artist, album)) continue;

                results.Add(new UserScoreOfflineRecord
                {
                    Artist = artist,
                    Album = album,
                    Rym = Math.Round(rymScore, 2),
                    RymRank = parsedRank <= 5000 ? parsedRank : null
                });
                autoRank++;
            }

            if (results.Count > 0)
            {
                return DeduplicateUserScores(results);
            }
        }

        // Pattern B: CSV / TSV import
        var delimited = TryParseDelimitedUserScores(raw, isRym: true);
        if (delimited.Count > 0)
        {
            return DeduplicateUserScores(delimited);
        }

        // Pattern C: Plain text copied (Ctrl+A, Ctrl+C) from RYM Charts
        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToList();

        for (int i = 0; i < lines.Count; i++)
        {
            // Single-line tab-separated row: "1\tAlbum\tArtist\t...\t4.39"
            if (lines[i].Contains('\t'))
            {
                var cols = lines[i].Split('\t').Select(c => c.Trim()).Where(c => c.Length > 0).ToArray();
                if (cols.Length >= 4 && Regex.IsMatch(cols[0], @"^#?(\d{1,5})\.?$"))
                {
                    int.TryParse(Regex.Match(cols[0], @"\d+").Value, out var tRank);
                    double? tScore = null;
                    for (int c = 3; c < cols.Length; c++)
                    {
                        var sm = Regex.Match(cols[c], @"^([0-4]\.\d{2}|5\.00)(?:\s*/\s*5(?:\.0)?)?$");
                        if (sm.Success && double.TryParse(sm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sv) && sv is >= 0.5 and <= 5.0)
                        {
                            tScore = sv;
                            break;
                        }
                    }
                    if (tScore.HasValue && !IsNoiseArtistOrAlbum(cols[2], cols[1]))
                    {
                        results.Add(new UserScoreOfflineRecord
                        {
                            Artist = cols[2],
                            Album = cols[1],
                            Rym = Math.Round(tScore.Value, 2),
                            RymRank = tRank is >= 1 and <= 5000 ? tRank : null
                        });
                        continue;
                    }
                }
            }

            if (i >= lines.Count - 3) break;
            var rankLine = Regex.Match(lines[i], @"^#?(\d{1,5})\.?$");
            if (!rankLine.Success) continue;
            if (!int.TryParse(rankLine.Groups[1].Value, out var rank) || rank < 1 || rank > 10000) continue;

            var album = lines[i + 1];
            var artist = lines[i + 2];
            if (album.Length > 160 || artist.Length > 120
                || Regex.IsMatch(album, @"^#?\d+\.?$")
                || Regex.IsMatch(artist, @"^#?\d+\.?$")
                || IsNoiseArtistOrAlbum(artist, album))
            {
                continue;
            }

            for (int j = i + 3; j <= Math.Min(i + 22, lines.Count - 1); j++)
            {
                // Stop if we hit the next rank marker so we don't steal its score
                if (Regex.IsMatch(lines[j], @"^#?\d{1,5}\.?$") && j + 2 < lines.Count
                    && !Regex.IsMatch(lines[j + 1], @"^\d") && !IsLikelyScoreOrMetaLine(lines[j + 1]))
                {
                    break;
                }

                var scoreMatch = Regex.Match(lines[j], @"^([0-4]\.\d{2}|5\.00)(?:\s*/\s*5(?:\.0)?|\s+[\d,]+|\t[\d,]+|\s*$)");
                if (scoreMatch.Success && double.TryParse(scoreMatch.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rymScore) && rymScore is >= 0.5 and <= 5.0)
                {
                    results.Add(new UserScoreOfflineRecord
                    {
                        Artist = artist,
                        Album = album,
                        Rym = Math.Round(rymScore, 2),
                        RymRank = rank <= 5000 ? rank : null
                    });
                    i = j;
                    break;
                }
            }
        }

        return DeduplicateUserScores(results);
    }

    private static List<string> SplitRymItemBlocks(string raw)
    {
        var blocks = new List<string>();
        var matches = Regex.Matches(raw, @"<div\b[^>]*(?:\bid\s*=\s*""pos\d+""|class\s*=\s*""[^""]*\bpage_charts_section_charts_item_wrapper\b[^""]*"")", RegexOptions.IgnoreCase);
        if (matches.Count == 0)
        {
            matches = Regex.Matches(raw, @"<div\b[^>]*class\s*=\s*""[^""]*\bpage_charts_section_charts_item\b[^""]*""", RegexOptions.IgnoreCase);
        }

        for (int i = 0; i < matches.Count; i++)
        {
            int start = matches[i].Index;
            int end = (i + 1 < matches.Count) ? matches[i + 1].Index : Math.Min(raw.Length, start + 18000);
            blocks.Add(raw[start..end]);
        }
        return blocks;
    }

    private static string ExtractRymTitle(string block)
    {
        var linkMatch = Regex.Match(block, @"<a\b[^>]*class\s*=\s*""[^""]*\bpage_charts_section_charts_item_link\b[^""]*""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase);
        if (linkMatch.Success)
        {
            return ExtractPreferredLocaleText(linkMatch.Groups[1].Value);
        }

        var titleHtml = ExtractBalancedInnerHtml(block, "page_charts_section_charts_item_title");
        if (!string.IsNullOrEmpty(titleHtml))
        {
            var innerA = Regex.Match(titleHtml, @"<a\b[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase);
            return ExtractPreferredLocaleText(innerA.Success ? innerA.Groups[1].Value : titleHtml);
        }
        return string.Empty;
    }

    private static string ExtractRymArtist(string block)
    {
        var primaryHtml = ExtractBalancedInnerHtml(block, "page_charts_section_charts_item_credited_links_primary");
        if (string.IsNullOrEmpty(primaryHtml)) return string.Empty;

        var artistLinks = Regex.Matches(primaryHtml, @"<a\b[^>]*class\s*=\s*""[^""]*\bartist\b[^""]*""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase);
        if (artistLinks.Count > 0)
        {
            var names = new List<string>();
            foreach (Match am in artistLinks)
            {
                var name = ExtractPreferredLocaleText(am.Groups[1].Value);
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
            if (names.Count > 0) return string.Join(" & ", names);
        }

        return ExtractPreferredLocaleText(primaryHtml);
    }

    private static string ExtractPreferredLocaleText(string htmlFragment)
    {
        var origMatch = Regex.Match(htmlFragment, @"<span\b[^>]*class\s*=\s*""[^""]*\bui_name_locale_original\b[^""]*""[^>]*>([\s\S]*?)</span>", RegexOptions.IgnoreCase);
        if (origMatch.Success)
        {
            var origText = StripHtml(origMatch.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(origText)) return origText;
        }
        var cleaned = Regex.Replace(htmlFragment, @"<span\b[^>]*class\s*=\s*""[^""]*\bui_name_locale_language\b[^""]*""[^>]*>[\s\S]*?</span>", " ", RegexOptions.IgnoreCase);
        return StripHtml(cleaned);
    }

    /// <summary>
    /// Parses Ctrl+S HTML, Ctrl+A / Ctrl+C plain text, or CSV/TSV from AlbumOfTheYear User Highest Rated pages
    /// (e.g. https://www.albumoftheyear.org/ratings/user-highest-rated/all/ or /2024/)
    /// </summary>
    public static List<UserScoreOfflineRecord> ParseAotyUserRatingsContent(string raw)
    {
        var results = new List<UserScoreOfflineRecord>();
        if (string.IsNullOrWhiteSpace(raw)) return results;

        // Pattern A: Saved AOTY HTML file (row-by-row isolation so CRITIC SCORE is never confused with USER SCORE)
        if (raw.Contains("albumListTitle", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("albumBlock", StringComparison.OrdinalIgnoreCase))
        {
            var blocks = SplitAotyItemBlocks(raw);
            foreach (var block in blocks)
            {
                if (!ExtractAotyTitleArtistAlbum(block, out _, out var artist, out var album))
                    continue;
                if (IsNoiseArtistOrAlbum(artist, album)) continue;

                int? userScore = ExtractAotyUserScoreFromBlock(block);
                if (!userScore.HasValue) continue;

                results.Add(new UserScoreOfflineRecord
                {
                    Artist = artist,
                    Album = album,
                    Aoty = userScore.Value
                });
            }

            if (results.Count > 0)
            {
                return DeduplicateUserScores(results);
            }
        }

        // Pattern B: CSV / TSV import
        var delimited = TryParseDelimitedUserScores(raw, isRym: false);
        if (delimited.Count > 0)
        {
            return DeduplicateUserScores(delimited);
        }

        // Pattern C: Plain text copied (Ctrl+A, Ctrl+C) from AOTY ratings page
        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToList();

        for (int i = 0; i < lines.Count; i++)
        {
            if (!TryParsePlainAotyTitleLine(lines[i], out _, out var artist, out var album))
                continue;
            if (IsNoiseArtistOrAlbum(artist, album)) continue;

            // 1. Determine isolated slice [i + 1 .. endIdx] belonging strictly to this album row
            int endIdx = i;
            int maxScan = Math.Min(i + 16, lines.Count - 1);
            for (int k = i + 1; k <= maxScan; k++)
            {
                if (TryParsePlainAotyTitleLine(lines[k], out _, out var nextArt, out var nextAlb)
                    && !IsNoiseArtistOrAlbum(nextArt, nextAlb))
                {
                    break;
                }
                if (Regex.IsMatch(lines[k], @"^#?\d{1,4}\.?$")
                    && k + 1 < lines.Count
                    && TryParsePlainAotyTitleLine(lines[k + 1], out var lookRank, out var lookArt, out var lookAlb)
                    && !lookRank.HasValue
                    && !IsNoiseArtistOrAlbum(lookArt, lookAlb))
                {
                    break;
                }
                endIdx = k;
            }

            // 2. Search within [i + 1 .. endIdx] in strict priority order
            int? foundScore = null;
            int userLabelIdx = -1;

            // Priority 1: Inline "USER SCORE 95" or "USER SCORE: 95"
            for (int j = i + 1; j <= endIdx; j++)
            {
                var inlineUser = Regex.Match(lines[j], @"USER\s+SCORE\s*[:\-]?\s*(\d{1,3})\b", RegexOptions.IgnoreCase);
                if (inlineUser.Success && int.TryParse(inlineUser.Groups[1].Value, out var iu) && iu is >= 1 and <= 100)
                {
                    foundScore = iu;
                    break;
                }
                if (userLabelIdx < 0 && lines[j].Equals("USER SCORE", StringComparison.OrdinalIgnoreCase))
                {
                    userLabelIdx = j;
                }
            }

            // Priority 2: Explicit standalone "USER SCORE" label
            if (!foundScore.HasValue && userLabelIdx >= 0)
            {
                // Layout 1 (label above value): CRITIC SCORE / 96 / USER SCORE / 95
                if (userLabelIdx + 1 <= endIdx
                    && int.TryParse(lines[userLabelIdx + 1], out var uAfter)
                    && uAfter is >= 1 and <= 100)
                {
                    foundScore = uAfter;
                }
                // Layout 2 (label below value): 88 / CRITIC SCORE / 94 / USER SCORE
                else if (userLabelIdx - 1 > i
                    && int.TryParse(lines[userLabelIdx - 1], out var uBefore)
                    && uBefore is >= 1 and <= 100)
                {
                    foundScore = uBefore;
                }
            }

            // Priority 3: Only if no "USER SCORE" label exists, fallback to compact "95" followed by "ratings"
            if (!foundScore.HasValue && userLabelIdx < 0)
            {
                for (int j = i + 1; j <= endIdx; j++)
                {
                    if (int.TryParse(lines[j], out var compactScore) && compactScore is >= 1 and <= 100
                        && j + 1 <= endIdx
                        && lines[j + 1].Contains("rating", StringComparison.OrdinalIgnoreCase)
                        && !lines[j + 1].Contains("review", StringComparison.OrdinalIgnoreCase)
                        && (j == i + 1 || !lines[j - 1].Contains("CRITIC SCORE", StringComparison.OrdinalIgnoreCase)))
                    {
                        foundScore = compactScore;
                        break;
                    }
                }
            }

            if (foundScore.HasValue)
            {
                results.Add(new UserScoreOfflineRecord
                {
                    Artist = artist,
                    Album = album,
                    Aoty = foundScore.Value
                });
                i = endIdx;
            }
        }

        return DeduplicateUserScores(results);
    }

    private static int? ExtractAotyUserScoreFromBlock(string block)
    {
        // Inspect every ratingRow / ratingBlock independently so we never mistake CRITIC SCORE for USER SCORE
        var rowMatches = Regex.Matches(block, @"<(?:div|span)\b[^>]*class\s*=\s*""[^""]*\b(?:ratingRow|ratingBlock)\b[^""]*""", RegexOptions.IgnoreCase);
        if (rowMatches.Count > 0)
        {
            int? fallbackRatingsScore = null;
            for (int i = 0; i < rowMatches.Count; i++)
            {
                var segment = ExtractBalancedElementAt(block, rowMatches[i].Index);
                if (string.IsNullOrEmpty(segment))
                {
                    int end = (i + 1 < rowMatches.Count) ? rowMatches[i + 1].Index : Math.Min(block.Length, rowMatches[i].Index + 1200);
                    segment = block[rowMatches[i].Index..end];
                }

                bool isUser = Regex.IsMatch(segment, @"user[\s_-]*score", RegexOptions.IgnoreCase);
                bool isCritic = Regex.IsMatch(segment, @"critic[\s_-]*score", RegexOptions.IgnoreCase);
                if (isCritic && !isUser) continue;

                int? score = ExtractNumericScoreFromAotyFragment(segment);
                if (!score.HasValue) continue;

                if (isUser) return score;

                if (!isCritic
                    && segment.Contains("rating", StringComparison.OrdinalIgnoreCase)
                    && !segment.Contains("review", StringComparison.OrdinalIgnoreCase))
                {
                    fallbackRatingsScore ??= score;
                }
            }
            if (fallbackRatingsScore.HasValue) return fallbackRatingsScore;
        }

        // Direct fallback patterns inside the isolated item block
        var userBefore = Regex.Match(block, @"user[\s_-]*score[\s\S]{0,160}?>\s*(\d{1,3})\s*<", RegexOptions.IgnoreCase);
        if (userBefore.Success && int.TryParse(userBefore.Groups[1].Value, out var u1) && u1 is >= 1 and <= 100)
            return u1;

        var userAfter = Regex.Match(block, @">\s*(\d{1,3})\s*<[\s\S]{0,200}?user[\s_-]*score", RegexOptions.IgnoreCase);
        if (userAfter.Success && int.TryParse(userAfter.Groups[1].Value, out var u2) && u2 is >= 1 and <= 100)
            return u2;

        return null;
    }

    private static int? ExtractNumericScoreFromAotyFragment(string fragment)
    {
        var sv = Regex.Match(fragment, @"class\s*=\s*""[^""]*\b(?:scoreValue|rating)\b[^""]*""[^>]*>\s*(\d{1,3})\s*<", RegexOptions.IgnoreCase);
        if (sv.Success && int.TryParse(sv.Groups[1].Value, out var v1) && v1 is >= 1 and <= 100)
            return v1;

        var plain = StripHtml(fragment);
        var m = Regex.Match(plain, @"\b(\d{1,3})\b");
        if (m.Success && int.TryParse(m.Groups[1].Value, out var v2) && v2 is >= 1 and <= 100)
            return v2;
        return null;
    }

    public static List<DecadeRankRecord> ParseAotyListContent(string raw, int defaultYear)
    {
        var results = new List<DecadeRankRecord>();
        if (string.IsNullOrWhiteSpace(raw)) return results;

        // Pattern A: Saved AOTY HTML (row-by-row isolation so rank N never pairs with title N+1)
        if (raw.Contains("albumListRow", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("albumListTitle", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("albumBlock", StringComparison.OrdinalIgnoreCase))
        {
            var blocks = SplitAotyItemBlocks(raw);
            foreach (var block in blocks)
            {
                if (!ExtractAotyTitleArtistAlbum(block, out var parsedRank, out var artist, out var album))
                    continue;
                if (!parsedRank.HasValue || parsedRank.Value < 1 || parsedRank.Value > 500)
                    continue;
                if (IsNoiseArtistOrAlbum(artist, album))
                    continue;

                results.Add(new DecadeRankRecord
                {
                    Rank = parsedRank.Value,
                    Artist = artist,
                    Album = album,
                    Year = defaultYear
                });
            }

            if (results.Count > 0)
            {
                return DeduplicateByRank(results);
            }
        }

        // Pattern B: CSV / TSV import
        var delimited = TryParseDelimitedList(raw, defaultYear);
        if (delimited.Count > 0)
        {
            return DeduplicateByRank(delimited);
        }

        // Pattern C: Plain text copied (Ctrl+A, Ctrl+C) from AOTY summary pages
        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToList();

        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];

            // Inline: "1. Artist - Album", "1 Artist - Album", or glued "2Kanye West - MBDTF"
            if (TryParsePlainAotyTitleLine(line, out var inlineRank, out var artist, out var album) && inlineRank.HasValue)
            {
                if (!IsNoiseArtistOrAlbum(artist, album))
                {
                    results.Add(new DecadeRankRecord { Rank = inlineRank.Value, Artist = artist, Album = album, Year = defaultYear });
                }
                continue;
            }

            // Standalone rank line: "1" or "1." or "#1"
            var rankOnly = Regex.Match(line, @"^#?(\d{1,3})\.?$");
            if (rankOnly.Success && int.TryParse(rankOnly.Groups[1].Value, out var rank) && rank is >= 1 and <= 500)
            {
                for (int look = 1; look <= 4 && i + look < lines.Count; look++)
                {
                    var candidate = lines[i + look];

                    // Stop if we hit another standalone rank line
                    if (Regex.IsMatch(candidate, @"^#?\d{1,3}\.?$"))
                        break;

                    // If the line carries its own glued rank (e.g. "2Kanye West - ..."), stop instead of stealing it as `rank`
                    if (TryStripGluedRankPrefix(candidate, out var gluedRank, out _) && gluedRank != rank)
                        break;

                    if (IsLikelyScoreOrMetaLine(candidate)) continue;

                    if (TryParsePlainAotyTitleLine(candidate, out var candRank, out var candArtist, out var candAlbum))
                    {
                        if (!IsNoiseArtistOrAlbum(candArtist, candAlbum))
                        {
                            results.Add(new DecadeRankRecord
                            {
                                Rank = candRank ?? rank,
                                Artist = candArtist,
                                Album = candAlbum,
                                Year = defaultYear
                            });
                            i += look;
                        }
                        break;
                    }
                }
            }
        }

        return DeduplicateByRank(results);
    }

    private static List<string> SplitAotyItemBlocks(string raw)
    {
        var blocks = new List<string>();
        var rowMatches = Regex.Matches(raw, @"<div\b[^>]*class\s*=\s*""[^""]*\b(?:albumListRow|albumBlock)\b[^""]*""", RegexOptions.IgnoreCase);
        if (rowMatches.Count > 0)
        {
            for (int i = 0; i < rowMatches.Count; i++)
            {
                int start = rowMatches[i].Index;
                int end = (i + 1 < rowMatches.Count) ? rowMatches[i + 1].Index : Math.Min(raw.Length, start + 14000);
                blocks.Add(raw[start..end]);
            }
            return blocks;
        }

        var titleMatches = Regex.Matches(raw, @"<(?:h2|h3|div)\b[^>]*class\s*=\s*""[^""]*\balbumListTitle\b[^""]*""", RegexOptions.IgnoreCase);
        for (int i = 0; i < titleMatches.Count; i++)
        {
            int start = titleMatches[i].Index;
            int end = (i + 1 < titleMatches.Count) ? titleMatches[i + 1].Index : Math.Min(raw.Length, start + 6000);
            blocks.Add(raw[start..end]);
        }
        return blocks;
    }

    private static bool ExtractAotyTitleArtistAlbum(string block, out int? rank, out string artist, out string album)
    {
        rank = null;
        artist = string.Empty;
        album = string.Empty;

        // 1. Extract explicit rank inside this isolated row
        var rankInner = ExtractBalancedInnerHtml(block, "albumListRank");
        if (!string.IsNullOrEmpty(rankInner))
        {
            var rm = Regex.Match(StripHtml(rankInner), @"#?(\d{1,4})");
            if (rm.Success && int.TryParse(rm.Groups[1].Value, out var rVal) && rVal is >= 1 and <= 1000)
                rank = rVal;
        }

        // 2. Try albumListTitle first (removing any embedded albumListRank span/div before stripping tags!)
        var titleInner = ExtractBalancedInnerHtml(block, "albumListTitle");
        if (!string.IsNullOrEmpty(titleInner))
        {
            // Prefer the /album/ anchor text if present
            var withoutRank = Regex.Replace(
                titleInner,
                @"<(?:span|div)\b[^>]*class\s*=\s*""[^""]*\balbumListRank\b[^""]*""[^>]*>[\s\S]*?</(?:span|div)>",
                " ",
                RegexOptions.IgnoreCase);

            var cleanTitle = StripHtml(withoutRank);
            if (!rank.HasValue && TryStripGluedRankPrefix(cleanTitle, out var gluedR, out var restAfterGlued))
            {
                rank = gluedR;
                cleanTitle = restAfterGlued;
            }
            else if (!rank.HasValue)
            {
                var inlineRm = Regex.Match(cleanTitle, @"^#?(\d{1,4})\s*[\.\):]\s*(.+)$");
                if (inlineRm.Success && int.TryParse(inlineRm.Groups[1].Value, out var ir) && ir is >= 1 and <= 1000)
                {
                    rank = ir;
                    cleanTitle = inlineRm.Groups[2].Value.Trim();
                }
            }
            else
            {
                cleanTitle = StripLeadingRankPrefix(cleanTitle);
            }

            if (TrySplitArtistAlbum(cleanTitle, out artist, out album))
                return true;

            // Fallback: anchor text inside albumListTitle
            var anchor = Regex.Match(withoutRank, @"<a\b[^>]*href\s*=\s*""[^""]*/album/[^""]*""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase);
            if (anchor.Success)
            {
                var anchorText = StripLeadingRankPrefix(StripHtml(anchor.Groups[1].Value));
                if (TrySplitArtistAlbum(anchorText, out artist, out album))
                    return true;
            }
        }

        // 3. Separate artistTitle + albumTitle elements (AOTY grid/albumBlock layout)
        var artistInner = ExtractBalancedInnerHtml(block, "artistTitle");
        var albumInner = ExtractBalancedInnerHtml(block, "albumTitle");
        if (!string.IsNullOrEmpty(artistInner) && !string.IsNullOrEmpty(albumInner))
        {
            artist = StripLeadingRankPrefix(StripHtml(artistInner));
            album = StripHtml(albumInner);
            if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(album))
                return true;
        }

        return false;
    }

    private static bool TryParsePlainAotyTitleLine(string line, out int? rank, out string artist, out string album)
    {
        rank = null;
        artist = string.Empty;
        album = string.Empty;
        if (string.IsNullOrWhiteSpace(line) || line.Length < 4 || line.Length > 220) return false;

        // 1. Explicit delimiter: "1. Artist - Album", "#1) Artist - Album"
        var mPunct = Regex.Match(line, @"^#?(\d{1,4})\s*[\.\):]\s*(.+)$");
        if (mPunct.Success && int.TryParse(mPunct.Groups[1].Value, out var r1) && r1 is >= 1 and <= 500)
        {
            if (TrySplitArtistAlbum(mPunct.Groups[2].Value.Trim(), out artist, out album))
            {
                rank = r1;
                return true;
            }
        }

        // 2. Whitespace delimiter: "1 Artist - Album" (skip known digit-starting artists like "21 Savage - ...")
        if (!StartsWithKnownDigitArtist(line))
        {
            var mSpace = Regex.Match(line, @"^#?(\d{1,4})[\t ]+(.+)$");
            if (mSpace.Success && int.TryParse(mSpace.Groups[1].Value, out var r2) && r2 is >= 1 and <= 500)
            {
                if (TrySplitArtistAlbum(mSpace.Groups[2].Value.Trim(), out artist, out album))
                {
                    rank = r2;
                    return true;
                }
            }
        }

        // 3. Glued rank: "2Kanye West - My Beautiful Dark Twisted Fantasy"
        if (TryStripGluedRankPrefix(line, out var r3, out var rest3))
        {
            if (TrySplitArtistAlbum(rest3, out artist, out album))
            {
                rank = r3;
                return true;
            }
        }

        // 4. Plain "Artist - Album" without rank
        return TrySplitArtistAlbum(line, out artist, out album);
    }

    private static List<DecadeRankRecord> TryParseDelimitedList(string raw, int defaultYear)
    {
        var results = new List<DecadeRankRecord>();
        if (raw.Contains("<div", StringComparison.OrdinalIgnoreCase) || raw.Contains("<html", StringComparison.OrdinalIgnoreCase))
            return results;

        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();
        if (lines.Count < 1) return results;

        char delim = DetectDelimiter(lines);
        if (delim == '\0') return results;

        int rankCol = -1, artistCol = -1, albumCol = -1, yearCol = -1;
        int startIdx = 0;

        var firstCols = ParseDelimitedLine(lines[0], delim);
        if (firstCols.Count >= 2 && IsHeaderRow(firstCols))
        {
            for (int c = 0; c < firstCols.Count; c++)
            {
                var h = firstCols[c].Trim().ToLowerInvariant();
                if (rankCol < 0 && (h is "rank" or "#" or "no" or "pos" or "排名" or "名次")) rankCol = c;
                else if (albumCol < 0 && (h.Contains("album") || h.Contains("release") || h.Contains("title") || h.Contains("专辑"))) albumCol = c;
                else if (artistCol < 0 && (h.Contains("artist") || h.Contains("艺人") || h.Contains("歌手"))) artistCol = c;
                else if (yearCol < 0 && (h.Contains("year") || h.Contains("年份"))) yearCol = c;
            }
            startIdx = 1;
        }

        for (int i = startIdx; i < lines.Count; i++)
        {
            var cols = ParseDelimitedLine(lines[i], delim);
            if (cols.Count < 2) continue;

            int? rank = null;
            string artist = string.Empty;
            string album = string.Empty;
            int yr = defaultYear;

            if (rankCol >= 0 && albumCol >= 0 && artistCol >= 0
                && rankCol < cols.Count && albumCol < cols.Count && artistCol < cols.Count)
            {
                if (int.TryParse(Regex.Match(cols[rankCol], @"\d+").Value, out var rr)) rank = rr;
                artist = cols[artistCol].Trim();
                album = cols[albumCol].Trim();
                if (yearCol >= 0 && yearCol < cols.Count && int.TryParse(Regex.Match(cols[yearCol], @"\b(19|20)\d{2}\b").Value, out var yv))
                    yr = yv;
            }
            else if (cols.Count >= 3 && int.TryParse(cols[0].Trim().TrimStart('#').TrimEnd('.'), out var r0) && r0 is >= 1 and <= 500)
            {
                rank = r0;
                artist = cols[1].Trim();
                album = cols[2].Trim();
            }
            else if (cols.Count == 2 && int.TryParse(cols[0].Trim().TrimStart('#').TrimEnd('.'), out var r2) && r2 is >= 1 and <= 500)
            {
                if (TrySplitArtistAlbum(cols[1].Trim(), out var a2, out var al2))
                {
                    rank = r2;
                    artist = a2;
                    album = al2;
                }
            }

            if (rank.HasValue && rank.Value is >= 1 and <= 500 && !IsNoiseArtistOrAlbum(artist, album))
            {
                results.Add(new DecadeRankRecord
                {
                    Rank = rank.Value,
                    Artist = artist,
                    Album = album,
                    Year = yr
                });
            }
        }

        return results;
    }

    private static List<UserScoreOfflineRecord> TryParseDelimitedUserScores(string raw, bool isRym)
    {
        var results = new List<UserScoreOfflineRecord>();
        if (raw.Contains("<div", StringComparison.OrdinalIgnoreCase) || raw.Contains("<html", StringComparison.OrdinalIgnoreCase))
            return results;

        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();
        if (lines.Count < 1) return results;

        char delim = DetectDelimiter(lines);
        if (delim == '\0') return results;

        int rankCol = -1, artistCol = -1, albumCol = -1, scoreCol = -1;
        int startIdx = 0;

        var firstCols = ParseDelimitedLine(lines[0], delim);
        if (firstCols.Count >= 3 && IsHeaderRow(firstCols))
        {
            for (int c = 0; c < firstCols.Count; c++)
            {
                var h = firstCols[c].Trim().ToLowerInvariant();
                if (rankCol < 0 && (h is "rank" or "#" or "no" or "pos" or "排名" or "名次")) rankCol = c;
                else if (albumCol < 0 && (h.Contains("album") || h.Contains("release") || h.Contains("title") || h.Contains("专辑"))) albumCol = c;
                else if (artistCol < 0 && (h.Contains("artist") || h.Contains("艺人") || h.Contains("歌手"))) artistCol = c;
                else if (scoreCol < 0 && (h.Contains("score") || h.Contains("rating") || h.Contains("avg") || h.Contains("rym") || h.Contains("aoty") || h.Contains("分"))) scoreCol = c;
            }
            startIdx = 1;
        }

        for (int i = startIdx; i < lines.Count; i++)
        {
            var cols = ParseDelimitedLine(lines[i], delim);
            if (cols.Count < 3) continue;

            int? rank = null;
            string artist = string.Empty;
            string album = string.Empty;
            string scoreStr = string.Empty;

            if (artistCol >= 0 && albumCol >= 0 && scoreCol >= 0
                && artistCol < cols.Count && albumCol < cols.Count && scoreCol < cols.Count)
            {
                if (rankCol >= 0 && rankCol < cols.Count && int.TryParse(Regex.Match(cols[rankCol], @"\d+").Value, out var rr))
                    rank = rr;
                artist = cols[artistCol].Trim();
                album = cols[albumCol].Trim();
                scoreStr = cols[scoreCol].Trim();
            }
            else if (cols.Count >= 4 && int.TryParse(cols[0].Trim().TrimStart('#').TrimEnd('.'), out var r0) && r0 is >= 1 and <= 5000)
            {
                rank = r0;
                if (isRym)
                {
                    album = cols[1].Trim();
                    artist = cols[2].Trim();
                }
                else
                {
                    artist = cols[1].Trim();
                    album = cols[2].Trim();
                }
                scoreStr = cols[3].Trim();
            }
            else if (cols.Count == 3)
            {
                artist = cols[0].Trim();
                album = cols[1].Trim();
                scoreStr = cols[2].Trim();
            }
            else
            {
                continue;
            }

            if (IsNoiseArtistOrAlbum(artist, album)) continue;

            if (isRym)
            {
                var sm = Regex.Match(scoreStr, @"^([0-4]\.\d{1,2}|5\.0{1,2})(?:\s*/\s*5(?:\.0)?)?$");
                if (sm.Success && double.TryParse(sm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rymVal) && rymVal is >= 0.5 and <= 5.0)
                {
                    results.Add(new UserScoreOfflineRecord
                    {
                        Artist = artist,
                        Album = album,
                        Rym = Math.Round(rymVal, 2),
                        RymRank = rank is >= 1 and <= 5000 ? rank : null
                    });
                }
            }
            else
            {
                var sm = Regex.Match(scoreStr, @"^(\d{1,3})$");
                if (sm.Success && int.TryParse(sm.Groups[1].Value, out var aotyVal) && aotyVal is >= 1 and <= 100)
                {
                    results.Add(new UserScoreOfflineRecord
                    {
                        Artist = artist,
                        Album = album,
                        Aoty = aotyVal
                    });
                }
            }
        }

        return results;
    }

    private static char DetectDelimiter(List<string> lines)
    {
        int sample = Math.Min(lines.Count, 8);
        int tabLines = 0, commaLines = 0;
        for (int i = 0; i < sample; i++)
        {
            if (lines[i].Contains('\t')) tabLines++;
            if (lines[i].Contains(',')) commaLines++;
        }
        if (tabLines >= Math.Max(1, sample / 2)) return '\t';
        if (commaLines >= Math.Max(1, sample / 2))
        {
            var first = ParseDelimitedLine(lines[0], ',');
            if (first.Count >= 2) return ',';
        }
        return '\0';
    }

    private static bool IsHeaderRow(List<string> cols)
    {
        int hits = 0;
        foreach (var c in cols)
        {
            var h = c.Trim().ToLowerInvariant();
            if (h is "rank" or "#" or "no" or "pos" or "album" or "artist" or "title" or "year" or "score" or "rating" or "avg" or "user score" or "rym" or "aoty"
                or "排名" or "名次" or "专辑" or "艺人" or "歌手" or "年份" or "评分" or "分数")
            {
                hits++;
            }
        }
        return hits >= 2;
    }

    private static List<string> ParseDelimitedLine(string line, char delim)
    {
        var fields = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        sb.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }
            else
            {
                if (ch == '"' && sb.Length == 0)
                {
                    inQuotes = true;
                }
                else if (ch == delim)
                {
                    fields.Add(sb.ToString());
                    sb.Clear();
                }
                else
                {
                    sb.Append(ch);
                }
            }
        }
        fields.Add(sb.ToString());
        return fields;
    }

    private static string ExtractBalancedInnerHtml(string html, string classToken)
    {
        var m = Regex.Match(html, $@"<(div|span|h1|h2|h3|h4|a)\b[^>]*class\s*=\s*""[^""]*\b{Regex.Escape(classToken)}\b[^""]*""[^>]*>", RegexOptions.IgnoreCase);
        if (!m.Success) return string.Empty;

        string tag = m.Groups[1].Value;
        int contentStart = m.Index + m.Length;
        int depth = 1;
        int pos = contentStart;
        var tagRegex = new Regex($@"<(/)?{Regex.Escape(tag)}\b[^>]*>", RegexOptions.IgnoreCase);

        while (pos < html.Length)
        {
            var tm = tagRegex.Match(html, pos);
            if (!tm.Success) break;
            if (tm.Groups[1].Success)
            {
                depth--;
                if (depth == 0) return html[contentStart..tm.Index];
            }
            else if (!tm.Value.EndsWith("/>", StringComparison.Ordinal))
            {
                depth++;
            }
            pos = tm.Index + tm.Length;
        }
        return string.Empty;
    }

    private static string ExtractBalancedElementAt(string html, int startIndex)
    {
        var open = Regex.Match(html[startIndex..Math.Min(html.Length, startIndex + 400)], @"^<(div|span)\b[^>]*>", RegexOptions.IgnoreCase);
        if (!open.Success) return string.Empty;

        string tag = open.Groups[1].Value;
        int depth = 1;
        int pos = startIndex + open.Length;
        var tagRegex = new Regex($@"<(/)?{Regex.Escape(tag)}\b[^>]*>", RegexOptions.IgnoreCase);

        while (pos < html.Length && pos - startIndex < 4000)
        {
            var tm = tagRegex.Match(html, pos);
            if (!tm.Success) break;
            if (tm.Groups[1].Success)
            {
                depth--;
                if (depth == 0) return html[startIndex..(tm.Index + tm.Length)];
            }
            else if (!tm.Value.EndsWith("/>", StringComparison.Ordinal))
            {
                depth++;
            }
            pos = tm.Index + tm.Length;
        }
        return string.Empty;
    }

    private static string StripHtml(string html)
    {
        var noTags = Regex.Replace(html, @"<[^>]+>", " ");
        var decoded = WebUtility.HtmlDecode(noTags);
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }

    private static List<DecadeRankRecord> DeduplicateByRank(List<DecadeRankRecord> items)
    {
        return items
            .GroupBy(x => x.Rank)
            .Select(g => g.First())
            .OrderBy(x => x.Rank)
            .ToList();
    }

    private static List<UserScoreOfflineRecord> DeduplicateUserScores(List<UserScoreOfflineRecord> items)
    {
        var map = new Dictionary<string, UserScoreOfflineRecord>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = MetadataCleaner.BuildAlbumKey(item.Artist, item.Album);
            if (!map.ContainsKey(key)) map[key] = item;
        }
        return map.Values.ToList();
    }

    private static bool TrySplitArtistAlbum(string text, out string artist, out string album)
    {
        artist = string.Empty;
        album = string.Empty;

        var cleaned = Regex.Replace(text, @"\s*\|\s*.*$", "").Trim();
        if (cleaned.Length < 4 || cleaned.Length > 200) return false;

        var separators = new[] { " - ", " – ", " — " };
        foreach (var sep in separators)
        {
            var idx = cleaned.IndexOf(sep, StringComparison.Ordinal);
            if (idx > 0 && idx + sep.Length < cleaned.Length)
            {
                artist = cleaned[..idx].Trim();
                album = cleaned[(idx + sep.Length)..].Trim();
                if (artist.Length >= 1 && album.Length >= 1 && !IsNoiseArtistOrAlbum(artist, album))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void LoadList<T>(
        string path,
        IndexedCatalog<T> catalog,
        Func<T, string> getArtist,
        Func<T, string> getAlbum) where T : class
    {
        if (!File.Exists(path)) return;
        try
        {
            var items = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), JsonOpts);
            if (items == null) return;
            foreach (var item in items)
            {
                catalog.Add(item, getArtist(item), getAlbum(item));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OfflineRankings] Failed to load {Path.GetFileName(path)}: {ex.Message}");
        }
    }

    private static bool IsPureLatinArtistAlias(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        bool hasLatin = false;
        foreach (var ch in s)
        {
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z')) hasLatin = true;
            if ((ch >= '\u3040' && ch <= '\u30FF') || (ch >= '\u3400' && ch <= '\u9FFF')
                || (ch >= '\uAC00' && ch <= '\uD7A3') || (ch >= '\u1100' && ch <= '\u11FF') || (ch >= '\u3130' && ch <= '\u318F'))
                return false;
        }
        return hasLatin;
    }

    private static bool HasEastAsianScript(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (var ch in s)
        {
            if ((ch >= '\u3040' && ch <= '\u30FF') || (ch >= '\u3400' && ch <= '\u9FFF')
                || (ch >= '\uAC00' && ch <= '\uD7A3') || (ch >= '\u1100' && ch <= '\u11FF') || (ch >= '\u3130' && ch <= '\u318F'))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns curated cross-language alias fallbacks (ASCII/Latin canonical names prioritized first)
    /// when an artist name matches an East Asian / Mandopop alias group (e.g. "防弹少年团" -> "BTS", "방탄소년단").
    /// Returns empty immediately for Western artists not present in those alias maps.
    /// </summary>
    public static IEnumerable<string> GetGlobalArtistAliasFallbacks(string? rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist)) return Array.Empty<string>();
        var primary = MetadataCleaner.ExtractPrimaryArtist(FoldFullWidth(rawArtist)).Trim();
        if (string.IsNullOrWhiteSpace(primary)) return Array.Empty<string>();

        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var form in new[] { primary, ToSimplifiedChinese(primary), NormalizeJapaneseKanjiToSimplified(primary) })
        {
            var n = NormalizeEastAsianForMatch(form);
            if (!string.IsNullOrEmpty(n))
            {
                keys.Add(n);
                keys.Add(n.Replace(" ", ""));
            }
        }

        var collected = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rawArtist.Trim(), primary };

        void CollectFrom(Dictionary<string, string[]> map)
        {
            foreach (var k in keys)
            {
                if (map.TryGetValue(k, out var grp))
                {
                    foreach (var alias in grp)
                    {
                        var trimmed = alias?.Trim();
                        if (!string.IsNullOrWhiteSpace(trimmed) && seen.Add(trimmed))
                            collected.Add(trimmed);
                    }
                }
            }
        }

        CollectFrom(EastAsianAliasMap);
        CollectFrom(MandopopAliasMap);
        if (collected.Count == 0) return Array.Empty<string>();

        // Prioritize pure-Latin canonical names first (e.g. "BTS" before "방탄소년단")
        return collected.OrderBy(a => IsPureLatinArtistAlias(a) ? 0 : 1).ToList();
    }

    /// <summary>
    /// Resolves localized CJK/Hangul/Kana artist names to their canonical Latin name when known
    /// (e.g. "防弹少年团" -> "BTS", "뉴진스" -> "NewJeans", "宇多田光" -> "Hikaru Utada").
    /// Leaves Latin/Western artist names untouched.
    /// </summary>
    public static string ResolvePreferredGlobalArtistName(string? rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist) || !HasEastAsianScript(rawArtist))
            return rawArtist ?? string.Empty;

        foreach (var alias in GetGlobalArtistAliasFallbacks(rawArtist))
        {
            if (IsPureLatinArtistAlias(alias))
                return alias;
        }
        return rawArtist;
    }

    private static T? FindAcrossArtistAliases<T>(IndexedCatalog<T> catalog, string artist, string work) where T : class
    {
        if (string.IsNullOrWhiteSpace(work)) return null;
        var hit = catalog.Find(artist, work);
        if (hit != null) return hit;

        foreach (var alias in GetGlobalArtistAliasFallbacks(artist))
        {
            hit = catalog.Find(alias, work);
            if (hit != null) return hit;
        }
        return null;
    }

    private static List<T> FindAllAcrossArtistAliases<T>(IndexedCatalog<T> catalog, string artist, string work) where T : class
    {
        var results = new List<T>();
        if (string.IsNullOrWhiteSpace(work)) return results;

        foreach (var m in catalog.FindAll(artist, work))
        {
            if (!results.Contains(m)) results.Add(m);
        }
        foreach (var alias in GetGlobalArtistAliasFallbacks(artist))
        {
            foreach (var m in catalog.FindAll(alias, work))
            {
                if (!results.Contains(m)) results.Add(m);
            }
        }
        return results;
    }

    public Rs500Entry? FindRs500(string artist, string album)
    {
        lock (_lock) return FindAcrossArtistAliases(_rs500, artist, album);
    }

    public YearEndOfflineRecord? FindYearEnd(string artist, string album)
    {
        lock (_lock) return FindAcrossArtistAliases(_yearEnd, artist, album);
    }

    public DecadeRankRecord? FindCustomYearEnd(string artist, string album)
    {
        lock (_lock) return FindAcrossArtistAliases(_customYearEnd, artist, album);
    }

    public bool HasCustomYearEndForYear(int year)
    {
        lock (_lock) return _customOverrides.YearEndByYear.TryGetValue(year, out var list) && list.Count > 0;
    }

    public DecadeRankRecord? FindBuiltInAotyYearEnd(string artist, string album)
    {
        lock (_lock)
        {
            var hit = FindAcrossArtistAliases(_aotyYearEnd, artist, album);
            if (hit != null) return hit;

            // Artist alias fallbacks
            var normArtist = MetadataCleaner.NormalizeForMatch(artist);
            if (normArtist.Contains("antony and the johnsons", StringComparison.Ordinal))
            {
                hit = _aotyYearEnd.Find("ANOHNI and the Johnsons", album);
                if (hit != null) return hit;
            }
            else if (normArtist.Contains("anohni and the johnsons", StringComparison.Ordinal))
            {
                hit = _aotyYearEnd.Find("Antony and the Johnsons", album);
                if (hit != null) return hit;
            }
            else if (normArtist.Contains("british sea power", StringComparison.Ordinal))
            {
                hit = _aotyYearEnd.Find("Sea Power", album);
                if (hit != null) return hit;
            }
            else if (normArtist.Contains("sigur ros", StringComparison.Ordinal))
            {
                var normAlb = MetadataCleaner.NormalizeForMatch(album);
                if (normAlb.Contains("med sud i eyrum", StringComparison.Ordinal))
                {
                    hit = _aotyYearEnd.Find("Sigur Rós", "Með suð í eyrum við spilum endalaust");
                    if (hit != null) return hit;
                }
            }

            return null;
        }
    }

    public DecadeRankRecord? FindAoty2010s(string artist, string album)
    {
        lock (_lock)
        {
            var catalog = _custom2010s.Count > 0 ? _custom2010s : _aoty2010s;
            if (album?.Trim() == "★")
            {
                var hit = FindAcrossArtistAliases(catalog, artist, "Blackstar");
                if (hit != null) return hit;
            }
            return FindAcrossArtistAliases(catalog, artist, album ?? string.Empty);
        }
    }

    public DecadeRankRecord? FindMtc2000s(string artist, string album)
    {
        lock (_lock) return FindAcrossArtistAliases(_mtc2000s, artist, album);
    }

    public UserScoreOfflineRecord? FindUserScores(string artist, string album, bool allowBuiltInSnapshot)
    {
        lock (_lock)
        {
            var custom = FindAcrossArtistAliases(_customUserScores, artist, album);
            var builtIn = allowBuiltInSnapshot ? FindAcrossArtistAliases(_builtInUserScores, artist, album) : null;

            if (custom == null) return builtIn;
            if (builtIn == null) return custom;

            // Merge: custom/synced fields take precedence, built-in fills missing platform fields & direct URLs/genres
            return new UserScoreOfflineRecord
            {
                Artist = custom.Artist,
                Album = custom.Album,
                Rym = custom.Rym ?? builtIn.Rym,
                RymRank = custom.RymRank ?? builtIn.RymRank,
                RymCount = custom.RymCount ?? builtIn.RymCount,
                Aoty = custom.Aoty ?? builtIn.Aoty,
                AotyCount = custom.AotyCount ?? builtIn.AotyCount,
                AotyUrl = !string.IsNullOrWhiteSpace(custom.AotyUrl) ? custom.AotyUrl : builtIn.AotyUrl,
                Genres = (custom.Genres != null && custom.Genres.Count > 0) ? custom.Genres : builtIn.Genres
            };
        }
    }

    public (int Count, List<string> PreviewTop3) MergeSyncedCmSales(IEnumerable<CmSalesOfflineRecord> records)
    {
        var valid = new List<CmSalesOfflineRecord>();
        foreach (var raw in records)
        {
            if (raw == null) continue;
            var artist = (raw.Artist ?? string.Empty).Trim();
            var album = (raw.Album ?? string.Empty).Trim();
            if (IsNoiseArtistOrAlbum(artist, album)) continue;

            long? eas = raw.CspcEas is > 0 and < 500_000_000 ? raw.CspcEas : null;
            long? pure = raw.PureSales is > 0 and < 500_000_000 ? raw.PureSales : null;
            if (!eas.HasValue && !pure.HasValue) continue;

            valid.Add(new CmSalesOfflineRecord
            {
                Artist = artist,
                Album = album,
                CspcEas = eas,
                PureSales = pure,
                SourceUrl = string.IsNullOrWhiteSpace(raw.SourceUrl) ? null : raw.SourceUrl.Trim()
            });
        }

        if (valid.Count == 0) return (0, new List<string>());

        lock (_lock)
        {
            var map = new Dictionary<string, CmSalesOfflineRecord>(StringComparer.Ordinal);
            foreach (var existing in _customOverrides.CustomCmSales)
            {
                map[MetadataCleaner.BuildAlbumKey(existing.Artist, existing.Album)] = existing;
            }
            foreach (var item in valid)
            {
                var key = MetadataCleaner.BuildAlbumKey(item.Artist, item.Album);
                if (map.TryGetValue(key, out var prev))
                {
                    if (item.CspcEas.HasValue) prev.CspcEas = item.CspcEas;
                    if (item.PureSales.HasValue) prev.PureSales = item.PureSales;
                    if (!string.IsNullOrWhiteSpace(item.SourceUrl)) prev.SourceUrl = item.SourceUrl;
                }
                else
                {
                    map[key] = item;
                }
            }
            _customOverrides.CustomCmSales = map.Values.ToList();
            SaveOverridesLocked();
            LoadCustomOverridesLocked();
        }

        var preview = valid.Take(3)
            .Select(x => $"{x.Artist} - {x.Album} ({FormatSalesShort(x.CspcEas ?? x.PureSales ?? 0)})")
            .ToList();
        return (valid.Count, preview);
    }

    private static string FormatSalesShort(long units)
    {
        if (units >= 1_000_000) return $"{units / 1_000_000.0:0.0}M";
        if (units >= 10_000) return $"{Math.Round(units / 10_000.0)}万";
        return units.ToString("N0", CultureInfo.InvariantCulture);
    }

    private static List<CmSalesOfflineRecord> ParseCmCmdtHtml(string html)
    {
        var byKey = new Dictionary<string, (CmSalesOfflineRecord Rec, bool AuthoritativeEas)>(StringComparer.Ordinal);
        string fallbackArtist = string.Empty;
        var h1Match = Regex.Match(html, @"<h1[^>]*>([\s\S]*?)</h1>", RegexOptions.IgnoreCase);
        if (h1Match.Success)
        {
            var rawH1 = WebUtility.HtmlDecode(Regex.Replace(h1Match.Groups[1].Value, @"<[^>]+>", " "));
            rawH1 = Regex.Replace(rawH1, @"\s+", " ").Trim();
            if (!Regex.IsMatch(rawH1, @"^(?:top[-\s]selling|best[-\s]selling|most[-\s]streamed|all[-\s]time|chartmasters)", RegexOptions.IgnoreCase))
            {
                var cleaned = Regex.Replace(rawH1, @"\b(?:CSPC|albums?\s+and\s+songs?\s+sales|albums?\s+sales|discography|data|analysis|popularity\s+analysis|updated.*|chartmasters)\b.*", "", RegexOptions.IgnoreCase);
                cleaned = Regex.Replace(cleaned, @"^CSPC\s*[:\-–—]\s*", "", RegexOptions.IgnoreCase).Trim(' ', ':', '-', '–', '—', '|');
                if (cleaned.Length is >= 2 and <= 60) fallbackArtist = cleaned;
            }
        }

        foreach (Match tm in Regex.Matches(html, @"<table\b[^>]*class=""[^""]*cmdt-table[^""]*""[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase))
        {
            var tbody = tm.Groups[1].Value;
            // Skip singles/tracks tables
            var headRow = Regex.Match(tbody, @"<thead[^>]*>[\s\S]*?<tr[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
            if (!headRow.Success) headRow = Regex.Match(tbody, @"<tr[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
            if (headRow.Success)
            {
                var heads = Regex.Matches(headRow.Groups[1].Value, @"<t[hd][^>]*>([\s\S]*?)</t[hd]>", RegexOptions.IgnoreCase)
                    .Select(m => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, @"<[^>]+>", " ")), @"\s+", " ").Trim().ToLowerInvariant())
                    .ToList();
                if (heads.Any(h => h is "single" or "singles" or "track" or "tracks" or "song" or "songs"))
                    continue;
            }

            foreach (Match rm in Regex.Matches(tbody, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase))
            {
                if (rm.Value.Contains("cmdt-detail-row", StringComparison.OrdinalIgnoreCase)) continue;
                var rowHtml = rm.Groups[1].Value;
                var albTd = Regex.Match(rowHtml, @"<td\b[^>]*data-key=""album""[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
                if (!albTd.Success) continue;

                var albInner = albTd.Groups[1].Value;
                var bMatch = Regex.Match(albInner, @"<(?:b|strong)[^>]*>([\s\S]*?)</(?:b|strong)>", RegexOptions.IgnoreCase);
                string album = bMatch.Success
                    ? Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(bMatch.Groups[1].Value, @"<[^>]+>", " ")), @"\s+", " ").Trim()
                    : string.Empty;

                var artMatch = Regex.Match(albInner, @"<a\b[^>]*class=['""][^'""]*styledLink[^'""]*['""][^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase);
                string artist = artMatch.Success
                    ? Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(artMatch.Groups[1].Value, @"<[^>]+>", " ")), @"\s+", " ").Trim()
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(artist) && bMatch.Success)
                {
                    var rem = Regex.Replace(albInner, @"<(?:b|strong)[^>]*>[\s\S]*?</(?:b|strong)>|<a\b[^>]*edit-album[\s\S]*?</a>|<noscript[\s\S]*?</noscript>|<[^>]+>", " ", RegexOptions.IgnoreCase);
                    rem = Regex.Replace(WebUtility.HtmlDecode(rem), @"\s+", " ").Trim();
                    if (!string.IsNullOrWhiteSpace(rem) && !rem.Equals(album, StringComparison.OrdinalIgnoreCase) && rem.Length <= 60)
                        artist = rem;
                }
                if (string.IsNullOrWhiteSpace(artist)) artist = fallbackArtist;

                if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album)) continue;
                if (IsNoiseArtistOrAlbum(artist, album)) continue;

                long? eas = ExtractCmdtSortUnits(rowHtml, "cspc") ?? ExtractCmdtSortUnits(rowHtml, "eas");
                long? pure = ExtractCmdtSortUnits(rowHtml, "studio") ?? ExtractCmdtSortUnits(rowHtml, "sales");
                if (!eas.HasValue && !pure.HasValue) continue;

                var key = MetadataCleaner.BuildAlbumKey(artist, album);
                bool authEas = eas.HasValue;
                if (!byKey.TryGetValue(key, out var prev))
                {
                    byKey[key] = (new CmSalesOfflineRecord
                    {
                        Artist = artist,
                        Album = album,
                        CspcEas = eas,
                        PureSales = pure
                    }, authEas);
                }
                else
                {
                    if (authEas)
                    {
                        prev.Rec.CspcEas = eas;
                        prev = (prev.Rec, true);
                    }
                    if (pure.HasValue && (!prev.Rec.PureSales.HasValue || authEas))
                        prev.Rec.PureSales = pure;
                    byKey[key] = prev;
                }
            }
        }

        return byKey.Values.Select(x => x.Rec).ToList();
    }

    private static long? ExtractCmdtSortUnits(string rowHtml, string dataKey)
    {
        var m = Regex.Match(rowHtml, $@"<td\b[^>]*data-key=""{dataKey}""[^>]*data-sort=""(\d+)""", RegexOptions.IgnoreCase);
        if (m.Success && long.TryParse(m.Groups[1].Value, out var v) && v is >= 10_000 and < 500_000_000)
            return v;
        return null;
    }

    public static List<CmSalesOfflineRecord> ParseCmSalesContent(string rawText)
    {
        var results = new List<CmSalesOfflineRecord>();
        if (string.IsNullOrWhiteSpace(rawText)) return results;

        if (rawText.Contains("cmdt-table", StringComparison.OrdinalIgnoreCase))
        {
            var cmdt = ParseCmCmdtHtml(rawText);
            if (cmdt.Count > 0) return cmdt;
        }

        var text = rawText;
        if (text.Contains("<tr", StringComparison.OrdinalIgnoreCase) && text.Contains("<td", StringComparison.OrdinalIgnoreCase))
        {
            text = Regex.Replace(text, @"</tr>", "\n", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"</t[dh]>", "\t", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"<[^>]+>", " ");
            text = WebUtility.HtmlDecode(text);
        }

        var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length < 4) continue;
            if (Regex.IsMatch(line, @"^(artist|album|title|rank|#)\b", RegexOptions.IgnoreCase)
                && Regex.IsMatch(line, @"(cspc|eas|sales|total)", RegexOptions.IgnoreCase))
                continue;

            string artist = string.Empty;
            string album = string.Empty;
            long? eas = null;
            long? pure = null;

            string[] cols;
            if (line.Contains('\t'))
            {
                cols = line.Split('\t').Select(c => c.Trim()).Where(c => c.Length > 0).ToArray();
            }
            else if (line.Contains(','))
            {
                cols = SplitCsvLineSafe(line).Select(c => c.Trim()).ToArray();
            }
            else
            {
                cols = Array.Empty<string>();
            }

            if (cols.Length >= 3)
            {
                int startIdx = 0;
                if (Regex.IsMatch(cols[0], @"^#?\d{1,4}\.?$")) startIdx = 1;
                if (cols.Length - startIdx >= 3)
                {
                    // Check if col[startIdx] looks like "Artist - Album"
                    if (TrySplitArtistAlbum(cols[startIdx], out var sa, out var sb))
                    {
                        artist = sa;
                        album = sb;
                        var nums = new List<long>();
                        for (int i = startIdx + 1; i < cols.Length; i++)
                        {
                            var u = ParseSalesUnitsToken(cols[i], allowSmallMillion: true);
                            if (u.HasValue) nums.Add(u.Value);
                        }
                        if (nums.Count >= 1) eas = nums[0];
                        if (nums.Count >= 2) pure = nums[1];
                    }
                    else
                    {
                        artist = cols[startIdx];
                        album = cols[startIdx + 1];
                        var nums = new List<long>();
                        for (int i = startIdx + 2; i < cols.Length; i++)
                        {
                            var u = ParseSalesUnitsToken(cols[i], allowSmallMillion: true);
                            if (u.HasValue) nums.Add(u.Value);
                        }
                        if (nums.Count >= 1) eas = nums[0];
                        if (nums.Count >= 2) pure = nums[1];
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album) || (!eas.HasValue && !pure.HasValue))
            {
                // Fallback: "Artist - Album   14.25M   4.1M" or "Artist - Album  14,250,000"
                var numMatches = Regex.Matches(line, @"\b(\d{1,3}(?:,\d{3}){1,2}|\d+(?:\.\d+)?\s*(?:million|mil|m|k|万|亿))\b", RegexOptions.IgnoreCase);
                if (numMatches.Count >= 1)
                {
                    var head = line[..numMatches[0].Index].Trim(' ', '-', '–', '—', '\t', ',');
                    if (TrySplitArtistAlbum(head, out var pa, out var pb))
                    {
                        artist = pa;
                        album = pb;
                        eas = ParseSalesUnitsToken(numMatches[0].Value, allowSmallMillion: false);
                        if (numMatches.Count >= 2)
                            pure = ParseSalesUnitsToken(numMatches[1].Value, allowSmallMillion: false);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album) || IsNoiseArtistOrAlbum(artist, album))
                continue;
            if (!eas.HasValue && !pure.HasValue) continue;
            if (Regex.IsMatch(album, @"^(total|studio albums?|compilations?|greatest hits? sum|others?)$", RegexOptions.IgnoreCase))
                continue;

            results.Add(new CmSalesOfflineRecord
            {
                Artist = artist,
                Album = album,
                CspcEas = eas ?? pure,
                PureSales = pure
            });
        }

        return results;
    }

    private static List<string> SplitCsvLineSafe(string line)
    {
        var cols = new List<string>();
        var sb = new System.Text.StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else
            {
                if (c == ',') { cols.Add(sb.ToString()); sb.Clear(); }
                else if (c == '"') inQuotes = true;
                else sb.Append(c);
            }
        }
        cols.Add(sb.ToString());
        return cols;
    }

    private static long? ParseSalesUnitsToken(string raw, bool allowSmallMillion)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().Replace(" ", "");
        // Ignore pure years (1950-2035)
        if (Regex.IsMatch(s, @"^(19[5-9]\d|20[0-3]\d)$")) return null;

        var mUnit = Regex.Match(s, @"^(\d+(?:\.\d+)?)(million|mil|m|k|万|亿)$", RegexOptions.IgnoreCase);
        if (mUnit.Success && double.TryParse(mUnit.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
        {
            var u = mUnit.Groups[2].Value.ToLowerInvariant();
            double mult = u switch
            {
                "亿" => 100_000_000,
                "million" or "mil" or "m" => 1_000_000,
                "万" => 10_000,
                "k" => 1_000,
                _ => 1
            };
            var units = (long)Math.Round(val * mult);
            return units is >= 10_000 and < 500_000_000 ? units : null;
        }

        var cleanNum = s.Replace(",", "");
        if (long.TryParse(cleanNum, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rawLong))
        {
            if (rawLong is >= 10_000 and < 500_000_000) return rawLong;
            if (allowSmallMillion && rawLong is >= 1 and <= 200) return rawLong * 1_000_000;
            return null;
        }

        if (allowSmallMillion && double.TryParse(cleanNum, NumberStyles.Float, CultureInfo.InvariantCulture, out var smallDec))
        {
            if (smallDec is >= 0.05 and <= 200.0) return (long)Math.Round(smallDec * 1_000_000);
        }

        return null;
    }

    public Bb200ChartRun? FindBb200Run(string artist, string album)
    {
        lock (_lock)
        {
            var rec = FindAcrossArtistAliases(_bb200Runs, artist, album);
            if (rec == null) return null;

            DateTime debut;
            if (!DateTime.TryParseExact(rec.DebutDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out debut))
                return null;

            var pts = new List<Bb200Point>(rec.Points.Count / 2);
            for (int i = 0; i + 1 < rec.Points.Count; i += 2)
            {
                var dt = debut.AddDays(rec.Points[i] * 7);
                pts.Add(new Bb200Point
                {
                    Date = dt.ToString("yyyy-MM-dd"),
                    Rank = rec.Points[i + 1]
                });
            }

            return new Bb200ChartRun
            {
                Peak = rec.Peak,
                DebutRank = rec.DebutRank,
                DebutDate = rec.DebutDate,
                LastDate = rec.LastDate,
                TotalWeeks = rec.TotalWeeks,
                WeeksAtNo1 = rec.WeeksAtNo1,
                WeeksInTop10 = rec.WeeksInTop10,
                Points = pts
            };
        }
    }

    public CmSalesOfflineRecord? FindCmSales(string artist, string album)
    {
        lock (_lock)
        {
            // Runtime aoty_overrides.json takes priority over built-in cm_sales.json
            var custom = FindAcrossArtistAliases(_customCmSales, artist, album);
            var builtIn = FindAcrossArtistAliases(_builtInCmSales, artist, album);
            if (custom == null) return builtIn;
            if (builtIn == null) return custom;
            return new CmSalesOfflineRecord
            {
                Artist = custom.Artist,
                Album = custom.Album,
                CspcEas = custom.CspcEas ?? builtIn.CspcEas,
                PureSales = custom.PureSales ?? builtIn.PureSales,
                SourceUrl = !string.IsNullOrWhiteSpace(custom.SourceUrl) ? custom.SourceUrl : builtIn.SourceUrl
            };
        }
    }

    public GrammyOfflineRecord? FindGrammy(string artist, string album)
    {
        lock (_lock) return FindAcrossArtistAliases(_grammy, artist, album);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int LCMapStringEx(
        string? lpLocaleName,
        uint dwMapFlags,
        string lpSrcStr,
        int cchSrc,
        char[]? lpDestStr,
        int cchDest,
        IntPtr lpVersionInformation,
        IntPtr lpReserved,
        IntPtr sortHandle);

    internal static string ToSimplifiedChinese(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        const uint LCMAP_SIMPLIFIED_CHINESE = 0x02000000u;
        try
        {
            int len = LCMapStringEx(null, LCMAP_SIMPLIFIED_CHINESE, input, input.Length, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (len <= 0) return input;
            var buf = new char[len];
            int written = LCMapStringEx(null, LCMAP_SIMPLIFIED_CHINESE, input, input.Length, buf, len, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            return written > 0 ? new string(buf, 0, written) : input;
        }
        catch
        {
            return input;
        }
    }

    private static readonly string[][] MandopopArtistAliasGroups =
    [
        ["周杰伦", "Jay Chou"],
        ["王菲", "Faye Wong"],
        ["陈奕迅", "Eason Chan"],
        ["蔡依林", "Jolin Tsai", "JOLIN蔡依林", "JOLIN"],
        ["林俊杰", "JJ Lin"],
        ["张惠妹", "A-Mei", "aMEI", "阿密特", "AMIT"],
        ["方大同", "Khalil Fong"],
        ["草东没有派对", "No Party For Cao Dong"],
        ["落日飞车", "Sunset Rollercoaster"],
        ["五月天", "Mayday"],
        ["苏打绿", "Sodagreen", "鱼丁糸", "oaeen"],
        ["陶喆", "David Tao"],
        ["蔡健雅", "Tanya Chua"],
        ["邓紫棋", "G.E.M.", "GEM"],
        ["魏如萱", "Waa Wei"],
        ["林忆莲", "Sandy Lam"],
        ["莫文蔚", "Karen Mok"],
        ["孙燕姿", "Stefanie Sun"],
        ["王力宏", "Leehom Wang", "Wang Leehom"],
        ["田馥甄", "Hebe Tien", "Hebe"],
        ["徐佳莹", "Lala Hsu", "LaLa徐佳莹"],
        ["林宥嘉", "Yoga Lin"],
        ["卢广仲", "Crowd Lu"],
        ["陈绮贞", "Cheer Chen"],
        ["张悬", "安溥", "焦安溥", "Deserts Chang", "anpu"],
        ["张震岳", "Chang Chen-yue", "A-Yue"],
        ["伍佰", "Wu Bai", "伍佰 & China Blue"],
        ["杨乃文", "Faith Yang"],
        ["戴佩妮", "Penny Tai"],
        ["孙盛希", "Shi Shi"],
        ["MC HotDog", "热狗", "MC HotDog 热狗"],
        ["蛋堡", "Soft Lipa"],
        ["张学友", "Jacky Cheung"],
        ["李荣浩", "Li Ronghao"],
        ["韦礼安", "WeiBird"],
        ["吴青峰", "Wu Qing-feng", "Qing-feng Wu"],
        ["萧敬腾", "Jam Hsiao"],
        ["萧煌奇", "Ricky Hsiao"],
        ["陈珊妮", "Sandee Chan"],
        ["艾怡良", "Eve Ai"],
        ["彭佳慧", "Julia Peng"],
        ["梁静茹", "Fish Leong"],
        ["杨丞琳", "Rainie Yang"],
        ["范晓萱", "Mavis Fan"],
        ["郑宜农", "Enno Cheng"],
        ["大象体操", "Elephant Gym"],
        ["告五人", "Accusefive"],
        ["茄子蛋", "EggPlantEgg"],
        ["宇宙人", "Cosmos People"],
        ["阿爆", "ABAO", "阿爆(阿仍仍)"],
        ["庾澄庆", "Harlem Yu"],
        ["罗大佑", "Lo Ta-yu"],
        ["李宗盛", "Jonathan Lee"],
        ["周华健", "Wakin Chau"],
        ["那英", "Na Ying"],
        ["单依纯", "Shan Yichun"],
        ["袁娅维", "Tia Ray"],
        ["郭顶", "Guo Ding"],
        ["许钧", "Xu Jun"],
        ["裘德", "Jude Chiu"],
        ["洪佩瑜", "Pei-Yu Hung"],
        ["吕士轩", "Trout Fresh"],
        ["黄宣", "YELLOW", "YELLOW黄宣"],
        ["9m88"],
        ["ØZI", "OZI"],
        ["生祥乐队", "林生祥"],
        ["李竺芯", "Siri Lee"],
        ["岑宁儿", "Yoyo Sham"],
        ["林家谦", "Terence Lam"],
        ["谢安琪", "Kay Tse"],
        ["卢凯彤", "Ellen Loo"],
        ["张信哲", "Jeff Chang"],
        ["刘若英", "Rene Liu"],
        ["许哲珮", "Peggy Hsu"],
        ["万芳", "Wanfang"],
        ["陈升", "Bobby Chen"],
        ["陈建骐", "George Chen"],
        ["李泉", "James Li"],
        ["崔健", "Cui Jian"],
        ["窦靖童", "Leah Dou"],
        ["周深", "Zhou Shen"],
        ["华晨宇", "Hua Chenyu"],
        ["毛不易", "Mao Buyi"],
        ["薛之谦", "Joker Xue"],
        ["朴树", "Pu Shu"],
        ["陈粒", "Chen Li"],
        ["新裤子", "New Pants"],
        ["痛仰", "Miserable Faith"],
        ["万能青年旅店", "Omnipotent Youth Society"],
        ["宋冬野", "Song Dongye"],
        ["张楚", "Zhang Chu"],
        ["汪峰", "Wang Feng"],
        ["胡彦斌", "Tiger Hu"],
        ["常石磊", "Shilei Chang"],
        ["顺子", "Shunza"],
        ["A-Lin", "黄丽玲"],
        ["戴爱玲", "Ailing Tai"],
        ["家家", "JiaJia"],
        ["徐怀钰", "Yuki Hsu"],
        ["王心凌", "Cyndi Wang"],
        ["张韶涵", "Angela Chang"],
        ["吴克群", "Kenji Wu"],
        ["光良", "Michael Wong"],
        ["品冠", "Victor Wong"],
        ["动力火车", "Power Station"],
        ["S.H.E", "SHE"],
        ["信乐团", "Shin"],
        ["苏见信", "Shin"],
        ["林志炫", "Terry Lin"],
        ["齐秦", "Chyi Chin"],
        ["齐豫", "Chyi Yu"],
        ["赵传", "Chief Chao"],
        ["黄立行", "Stanley Huang"],
        ["热狗", "MC HotDog"],
        ["熊仔", "Kumachan"],
        ["杜振熙", "蛋堡", "Soft Lipa"],
        ["葛仲珊", "Miss Ko"],
        ["顽童MJ116", "MJ116"],
        ["瘦子E.SO", "E.SO"],
        ["灭火器", "Fire EX."],
        ["闪灵", "Chthonic"],
        ["拍谢少年", "Sorry Youth"],
        ["血肉果汁机", "Flesh Juicer"],
        ["麋先生", "Mixer"],
        ["草蜢", "Grasshopper"],
        ["黄耀明", "Anthony Wong"],
        ["林二汶", "Eman Lam"],
        ["卫兰", "Janice Vidal"],
        ["王若琳", "Joanna Wang"],
        ["曲婉婷", "Wanting"],
        ["郁可唯", "Yisa Yu"],
        ["谭维维", "Sitar Tan"],
        ["张靓颖", "Jane Zhang"],
        ["李宇春", "Chris Lee"],
        ["尚雯婕", "Laure Shang"],
        ["周笔畅", "Bibi Zhou"]
    ];

    private static readonly Dictionary<string, string[]> MandopopAliasMap = BuildMandopopAliasMap();

    private static Dictionary<string, string[]> BuildMandopopAliasMap()
    {
        var map = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var grp in MandopopArtistAliasGroups)
        {
            foreach (var raw in grp)
            {
                var norm = NormalizeEastAsianForMatch(ToSimplifiedChinese(raw));
                if (string.IsNullOrEmpty(norm)) continue;
                if (map.TryGetValue(norm, out var existing))
                {
                    map[norm] = existing.Concat(grp).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                }
                else
                {
                    map[norm] = grp;
                }
                var compact = norm.Replace(" ", "");
                if (compact != norm && !map.ContainsKey(compact))
                {
                    map[compact] = map[norm];
                }
            }
        }
        return map;
    }

    private static readonly Dictionary<string, string[]> MandopopAlbumAliasMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["fantasy"] = ["范特西"],
        ["yeh hui mei"] = ["叶惠美"],
        ["common jasmin orange"] = ["七里香"],
        ["novembers chopin"] = ["十一月的萧邦"],
        ["still fantasy"] = ["依然范特西"],
        ["capricorn"] = ["魔杰座"],
        ["the era"] = ["跨时代"],
        ["jay"] = ["杰伦"],
        ["eight dimensions"] = ["八度空间"],
        ["fable"] = ["寓言"],
        ["to love"] = ["将爱"],
        ["the dreamer"] = ["梦想家"],
        ["the servile"] = ["丑奴儿"],
        ["the clod"] = ["瓦合"],
        ["autobiography"] = ["自传"],
        ["second round"] = ["第二人生"],
        ["winter endless"] = ["冬 未了"]
    };

    private static bool HasCjk(string s)
    {
        foreach (var ch in s)
        {
            if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF'))
                return true;
        }
        return false;
    }

    private static IEnumerable<string> ExpandMandopopArtistVariants(string rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist)) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> EmitWithAliases(string candidate)
        {
            var simp = ToSimplifiedChinese(FoldFullWidth(candidate)).Trim();
            if (string.IsNullOrWhiteSpace(simp)) yield break;
            if (seen.Add(simp)) yield return simp;

            var norm = NormalizeEastAsianForMatch(simp);
            var compact = norm.Replace(" ", "");
            if (MandopopAliasMap.TryGetValue(norm, out var grp) || MandopopAliasMap.TryGetValue(compact, out grp))
            {
                foreach (var alias in grp)
                {
                    var sAlias = ToSimplifiedChinese(FoldFullWidth(alias)).Trim();
                    if (!string.IsNullOrWhiteSpace(sAlias) && seen.Add(sAlias)) yield return sAlias;
                }
            }
        }

        var folded = FoldFullWidth(rawArtist).Trim();
        foreach (var v in EmitWithAliases(folded)) yield return v;

        var primary = MetadataCleaner.ExtractPrimaryArtist(folded);
        foreach (var v in EmitWithAliases(primary)) yield return v;

        var paren = Regex.Match(folded, @"^(.+?)\s*[\(（]([^\)）]+)[\)）]\s*$");
        if (paren.Success)
        {
            foreach (var v in EmitWithAliases(paren.Groups[1].Value)) yield return v;
            foreach (var v in EmitWithAliases(paren.Groups[2].Value)) yield return v;
        }

        if (folded.Contains('、') || folded.Contains('/'))
        {
            foreach (var part in folded.Split(new[] { '、', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Length >= 2)
                {
                    foreach (var v in EmitWithAliases(part)) yield return v;
                }
            }
        }
    }

    private static IEnumerable<string> ExpandMandopopAlbumVariants(string rawAlbum)
    {
        if (string.IsNullOrWhiteSpace(rawAlbum)) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var cleaned = MetadataCleaner.CleanAlbumTitle(FoldFullWidth(rawAlbum)).Trim();
        var simpFull = ToSimplifiedChinese(cleaned).Trim();
        if (!string.IsNullOrWhiteSpace(simpFull) && seen.Add(simpFull)) yield return simpFull;

        var rawSimp = ToSimplifiedChinese(FoldFullWidth(rawAlbum)).Trim();
        if (!string.IsNullOrWhiteSpace(rawSimp) && seen.Add(rawSimp)) yield return rawSimp;

        // Check English->Chinese album title alias map
        var normAlbum = NormalizeEastAsianForMatch(simpFull);
        if (MandopopAlbumAliasMap.TryGetValue(normAlbum, out var aliases))
        {
            foreach (var al in aliases)
            {
                var sal = ToSimplifiedChinese(al).Trim();
                if (!string.IsNullOrWhiteSpace(sal) && seen.Add(sal)) yield return sal;
            }
        }

        // Bilingual CJK + Latin split (e.g. "梦想家 The Dreamer" -> "梦想家" & "The Dreamer")
        if (HasCjk(simpFull) && Regex.IsMatch(simpFull, @"[A-Za-z]"))
        {
            var cjkPart = Regex.Replace(simpFull, @"[A-Za-z0-9'\-.,:&!?/()]+", " ");
            cjkPart = Regex.Replace(cjkPart, @"\s+", " ").Trim();
            if (cjkPart.Length >= 2 && HasCjk(cjkPart) && seen.Add(cjkPart))
            {
                yield return cjkPart;
            }

            var latinPart = Regex.Replace(simpFull, @"[\u4E00-\u9FFF\u3400-\u4DBF]+", " ");
            latinPart = Regex.Replace(latinPart, @"\s+", " ").Trim();
            if (latinPart.Length >= 4 && seen.Add(latinPart))
            {
                yield return latinPart;
                var normLat = NormalizeEastAsianForMatch(latinPart);
                if (MandopopAlbumAliasMap.TryGetValue(normLat, out var latAliases))
                {
                    foreach (var al in latAliases)
                    {
                        var sal = ToSimplifiedChinese(al).Trim();
                        if (!string.IsNullOrWhiteSpace(sal) && seen.Add(sal)) yield return sal;
                    }
                }
            }
        }
    }

    private void LoadGmaAwards(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var items = JsonSerializer.Deserialize<List<GmaOfflineRecord>>(File.ReadAllText(path), JsonOpts);
            if (items == null) return;
            _gmaUniqueCount = items.Count;

            foreach (var rec in items)
            {
                if (string.IsNullOrWhiteSpace(rec.Artist) || string.IsNullOrWhiteSpace(rec.Album)) continue;
                var artistVariants = ExpandMandopopArtistVariants(rec.Artist).ToList();
                var albumVariants = ExpandMandopopAlbumVariants(rec.Album).ToList();
                foreach (var av in artistVariants)
                {
                    foreach (var bv in albumVariants)
                    {
                        _gma.Add(rec, av, bv);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OfflineRankings", $"Failed to load GMA awards: {ex.Message}");
        }
    }

    private static readonly Dictionary<char, char> JapaneseShinjitaiToSimplified = new()
    {
        ['楽'] = '乐', ['桜'] = '樱', ['沢'] = '泽', ['浜'] = '滨', ['広'] = '广', ['恵'] = '惠',
        ['黒'] = '黑', ['聴'] = '听', ['読'] = '读', ['売'] = '卖', ['変'] = '变', ['気'] = '气',
        ['絵'] = '绘', ['続'] = '续', ['総'] = '总', ['絶'] = '绝', ['経'] = '经', ['緑'] = '绿',
        ['転'] = '转', ['軽'] = '轻', ['辺'] = '边', ['遅'] = '迟', ['酔'] = '醉', ['鉄'] = '铁',
        ['録'] = '录', ['闘'] = '斗', ['騒'] = '骚', ['験'] = '验', ['髪'] = '发', ['鳴'] = '鸣',
        ['歳'] = '岁', ['満'] = '满', ['滝'] = '瀑', ['渋'] = '涩', ['涙'] = '泪', ['焼'] = '烧',
        ['煙'] = '烟', ['獣'] = '兽', ['発'] = '发', ['県'] = '县', ['芸'] = '艺',
        ['薬'] = '药', ['処'] = '处', ['蛍'] = '萤', ['覚'] = '觉', ['観'] = '观', ['訳'] = '译',
        ['証'] = '证', ['豊'] = '丰', ['賛'] = '赞', ['郷'] = '乡', ['釈'] = '释', ['鋭'] = '锐',
        ['鍵'] = '键', ['閲'] = '阅', ['隠'] = '隐', ['雑'] = '杂', ['霊'] = '灵',
        ['響'] = '响', ['頼'] = '赖', ['顔'] = '颜', ['顕'] = '显', ['類'] = '类', ['駆'] = '驱',
        ['鶏'] = '鸡', ['黙'] = '默', ['齢'] = '龄', ['風'] = '风', ['師'] = '师', ['華'] = '华',
        ['愛'] = '爱', ['嵐'] = '岚', ['夢'] = '梦', ['駅'] = '站', ['図'] = '图',
        ['学'] = '学', ['声'] = '声', ['恋'] = '恋', ['実'] = '实', ['伝'] = '传',
        ['仮'] = '假', ['価'] = '价', ['優'] = '优', ['団'] = '团', ['円'] = '圆', ['双'] = '双',
        ['単'] = '单', ['厳'] = '严', ['暁'] = '晓', ['栄'] = '荣', ['糸'] = '丝', ['純'] = '纯',
        ['紅'] = '红', ['銀'] = '银', ['長'] = '长', ['門'] = '门', ['陽'] = '阳',
        ['龍'] = '龙', ['櫻'] = '樱', ['欅'] = '榉', ['達'] = '达', ['輝'] = '辉', ['聖'] = '圣',
        ['麗'] = '丽', ['瀧'] = '泷', ['凜'] = '凛', ['斉'] = '齐', ['斎'] = '斋',
        ['髙'] = '高', ['﨑'] = '崎', ['邉'] = '边', ['邊'] = '边', ['澤'] = '泽',
        ['濱'] = '滨', ['廣'] = '广', ['國'] = '国', ['體'] = '体', ['號'] = '号', ['當'] = '当',
        ['齒'] = '齿', ['歲'] = '岁', ['殘'] = '残', ['戰'] = '战', ['點'] = '点', ['萬'] = '万',
        ['與'] = '与', ['爲'] = '为', ['對'] = '对', ['專'] = '专', ['東'] = '东', ['兩'] = '两',
        ['書'] = '书', ['亞'] = '亚', ['會'] = '会', ['來'] = '来', ['倉'] = '仓', ['傳'] = '传',
        ['島'] = '岛', ['鳥'] = '鸟', ['馬'] = '马', ['魚'] = '鱼', ['雲'] = '云', ['電'] = '电',
        ['頭'] = '头', ['飛'] = '飞', ['鷗'] = '鸥'
    };

    internal static string NormalizeJapaneseKanjiToSimplified(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var folded = FoldFullWidth(input);
        var sb = new System.Text.StringBuilder(folded.Length);
        foreach (var ch in folded)
        {
            sb.Append(JapaneseShinjitaiToSimplified.TryGetValue(ch, out var mapped) ? mapped : ch);
        }
        return ToSimplifiedChinese(sb.ToString());
    }

    private static IEnumerable<string> ExpandRegionalAwardArtistVariants(string rawArtist, List<string>? aliases = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> Emit(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) yield break;
            var folded = FoldFullWidth(candidate).Trim();
            if (seen.Add(folded)) yield return folded;

            var simp = NormalizeJapaneseKanjiToSimplified(folded).Trim();
            if (!string.IsNullOrWhiteSpace(simp) && seen.Add(simp)) yield return simp;

            foreach (var v in ExtractBilingualArtistVariants(folded))
            {
                var vt = v.Trim();
                if (!string.IsNullOrWhiteSpace(vt) && seen.Add(vt)) yield return vt;
                var vs = NormalizeJapaneseKanjiToSimplified(vt).Trim();
                if (!string.IsNullOrWhiteSpace(vs) && seen.Add(vs)) yield return vs;
            }
        }

        foreach (var v in Emit(rawArtist)) yield return v;
        if (aliases != null)
        {
            foreach (var al in aliases)
            {
                foreach (var v in Emit(al)) yield return v;
            }
        }
    }

    private static IEnumerable<string> ExpandRegionalAwardWorkVariants(string rawWork, List<string>? aliases, bool isAlbum)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> Emit(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) yield break;
            var folded = FoldFullWidth(candidate).Trim();
            var cleaned = isAlbum
                ? MetadataCleaner.CleanAlbumTitle(folded).Trim()
                : MetadataCleaner.CleanTrackTitle(folded).Trim();

            foreach (var s in new[] { cleaned, folded })
            {
                if (string.IsNullOrWhiteSpace(s)) continue;
                if (seen.Add(s)) yield return s;
                var simp = NormalizeJapaneseKanjiToSimplified(s).Trim();
                if (!string.IsNullOrWhiteSpace(simp) && seen.Add(simp)) yield return simp;
            }

            // Split bilingual "Native (English)" or "English (Native)"
            var paren = Regex.Match(cleaned, @"^(.+?)\s*[\(（]([^\)）]+)[\)）]\s*$");
            if (paren.Success)
            {
                var outer = paren.Groups[1].Value.Trim();
                var inner = paren.Groups[2].Value.Trim();
                if (outer.Length >= 2)
                {
                    if (seen.Add(outer)) yield return outer;
                    var os = NormalizeJapaneseKanjiToSimplified(outer).Trim();
                    if (!string.IsNullOrWhiteSpace(os) && seen.Add(os)) yield return os;
                }
                if (inner.Length >= 2 && !Regex.IsMatch(inner, @"^(?:ep|album|single|ost|live|remix|ver\.?|version|deluxe|edition|part\s*\d+|pt\.?\s*\d+)$", RegexOptions.IgnoreCase))
                {
                    if (seen.Add(inner)) yield return inner;
                    var ins = NormalizeJapaneseKanjiToSimplified(inner).Trim();
                    if (!string.IsNullOrWhiteSpace(ins) && seen.Add(ins)) yield return ins;
                }
            }
        }

        foreach (var v in Emit(rawWork)) yield return v;
        if (aliases != null)
        {
            foreach (var al in aliases)
            {
                foreach (var v in Emit(al)) yield return v;
            }
        }
    }

    private void LoadRegionalAwards(
        string path,
        IndexedCatalog<RegionalAwardOfflineRecord> albumCatalog,
        IndexedCatalog<RegionalAwardOfflineRecord> singleCatalog,
        out int albumUniqueCount,
        out int singleUniqueCount)
    {
        albumUniqueCount = 0;
        singleUniqueCount = 0;
        if (!File.Exists(path)) return;
        try
        {
            var payload = JsonSerializer.Deserialize<RegionalAwardsOfflinePayload>(File.ReadAllText(path), JsonOpts);
            if (payload == null) return;

            if (payload.Albums != null)
            {
                albumUniqueCount = payload.Albums.Count;
                foreach (var rec in payload.Albums)
                {
                    if (string.IsNullOrWhiteSpace(rec.Artist) || string.IsNullOrWhiteSpace(rec.Album)) continue;
                    var aVars = ExpandRegionalAwardArtistVariants(rec.Artist, rec.ArtistAliases).ToList();
                    var wVars = ExpandRegionalAwardWorkVariants(rec.Album, rec.TitleAliases, isAlbum: true).ToList();
                    foreach (var av in aVars)
                    {
                        foreach (var wv in wVars)
                        {
                            albumCatalog.Add(rec, av, wv);
                        }
                    }
                }
            }

            if (payload.Singles != null)
            {
                singleUniqueCount = payload.Singles.Count;
                foreach (var rec in payload.Singles)
                {
                    if (string.IsNullOrWhiteSpace(rec.Artist) || string.IsNullOrWhiteSpace(rec.Track)) continue;
                    var aVars = ExpandRegionalAwardArtistVariants(rec.Artist, rec.ArtistAliases).ToList();
                    var wVars = ExpandRegionalAwardWorkVariants(rec.Track, rec.TitleAliases, isAlbum: false).ToList();
                    foreach (var av in aVars)
                    {
                        foreach (var wv in wVars)
                        {
                            singleCatalog.Add(rec, av, wv);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("OfflineRankings", $"Failed to load regional awards from '{Path.GetFileName(path)}': {ex.Message}");
        }
    }

    private static RegionalAwardOfflineRecord? FindInRegionalCatalog(
        IndexedCatalog<RegionalAwardOfflineRecord> catalog,
        string artist,
        string work,
        bool isAlbum)
    {
        if (string.IsNullOrWhiteSpace(work)) return null;
        var aVars = ExpandRegionalAwardArtistVariants(artist).ToList();
        var wVars = ExpandRegionalAwardWorkVariants(work, null, isAlbum).ToList();
        foreach (var av in aVars)
        {
            foreach (var wv in wVars)
            {
                var hit = catalog.Find(av, wv);
                if (hit != null) return hit;
            }
        }
        return null;
    }

    public RegionalAwardOfflineRecord? FindKrAlbumAwards(string artist, string album)
    {
        lock (_lock) return FindInRegionalCatalog(_krAlbumAwards, artist, album, isAlbum: true);
    }

    public RegionalAwardOfflineRecord? FindKrSingleAwards(string artist, string track)
    {
        lock (_lock) return FindInRegionalCatalog(_krSingleAwards, artist, track, isAlbum: false);
    }

    public RegionalAwardOfflineRecord? FindJpAlbumAwards(string artist, string album)
    {
        lock (_lock) return FindInRegionalCatalog(_jpAlbumAwards, artist, album, isAlbum: true);
    }

    public RegionalAwardOfflineRecord? FindJpSingleAwards(string artist, string track)
    {
        lock (_lock) return FindInRegionalCatalog(_jpSingleAwards, artist, track, isAlbum: false);
    }

    public GmaOfflineRecord? FindGma(string artist, string album)
    {
        if (string.IsNullOrWhiteSpace(album)) return null;
        lock (_lock)
        {
            var artistVariants = ExpandMandopopArtistVariants(artist).ToList();
            var albumVariants = ExpandMandopopAlbumVariants(album).ToList();
            foreach (var av in artistVariants)
            {
                foreach (var bv in albumVariants)
                {
                    var hit = _gma.Find(av, bv);
                    if (hit != null) return hit;
                }
            }
            return null;
        }
    }

    public Decade2010sListsOfflineRecord? FindDecade2010sLists(string artist, string album)
    {
        lock (_lock) return FindAcrossArtistAliases(_decade2010sLists, artist, album);
    }

    public RiaaAlbumOfflineRecord? FindRiaaAlbum(string artist, string album)
    {
        lock (_lock) return FindAcrossArtistAliases(_riaaAlbums, artist, album);
    }

    public Bb200YearEndOfflineRecord? FindBb200YearEnd(string artist, string album)
    {
        lock (_lock)
        {
            var matches = FindAllAcrossArtistAliases(_bb200YearEnd, artist, album);
            if (matches.Count == 0) return null;
            if (matches.Count == 1) return matches[0];
            var merged = matches
                .SelectMany(m => m.Ranks ?? Enumerable.Empty<BbYearEndRankItem>())
                .GroupBy(x => x.Year)
                .Select(g => g.OrderBy(x => x.Rank).First())
                .OrderBy(x => x.Year)
                .ToList();
            return new Bb200YearEndOfflineRecord { Artist = matches[0].Artist, Album = matches[0].Album, Ranks = merged };
        }
    }

    public IfpiAlbumOfflineRecord? FindIfpiAlbum(string artist, string album)
    {
        lock (_lock)
        {
            var matches = FindAllAcrossArtistAliases(_ifpiAlbums, artist, album);
            if (matches.Count == 0) return null;
            if (matches.Count == 1) return matches[0];
            var merged = matches
                .SelectMany(m => m.Entries ?? Enumerable.Empty<IfpiAlbumRankEntry>())
                .GroupBy(x => (x.Year, x.Chart))
                .Select(g => g.OrderBy(x => x.Rank).First())
                .OrderBy(x => x.Year)
                .ThenBy(x => x.Chart == "global_album" ? 0 : 1)
                .ToList();
            return new IfpiAlbumOfflineRecord { Artist = matches[0].Artist, Album = matches[0].Album, Entries = merged };
        }
    }

    public Hot100YearEndOfflineRecord? FindHot100YearEnd(string artist, string track)
    {
        if (string.IsNullOrWhiteSpace(track)) return null;
        var cleanTrack = CleanTrackForChartMatch(track);
        lock (_lock)
        {
            var matches = FindAllAcrossArtistAliases(_hot100YearEnd, artist, track);
            if (!string.Equals(cleanTrack, track, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var m in FindAllAcrossArtistAliases(_hot100YearEnd, artist, cleanTrack))
                {
                    if (!matches.Contains(m)) matches.Add(m);
                }
            }
            if (matches.Count == 0) return null;
            if (matches.Count == 1) return matches[0];
            var merged = matches
                .SelectMany(m => m.Ranks ?? Enumerable.Empty<BbYearEndRankItem>())
                .GroupBy(x => x.Year)
                .Select(g => g.OrderBy(x => x.Rank).First())
                .OrderBy(x => x.Year)
                .ToList();
            return new Hot100YearEndOfflineRecord { Artist = matches[0].Artist, Track = matches[0].Track, Ranks = merged };
        }
    }

    public IfpiSingleOfflineRecord? FindIfpiSingle(string artist, string track)
    {
        if (string.IsNullOrWhiteSpace(track)) return null;
        var cleanTrack = CleanTrackForChartMatch(track);
        lock (_lock)
        {
            var matches = FindAllAcrossArtistAliases(_ifpiSingles, artist, track);
            if (!string.Equals(cleanTrack, track, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var m in FindAllAcrossArtistAliases(_ifpiSingles, artist, cleanTrack))
                {
                    if (!matches.Contains(m)) matches.Add(m);
                }
            }
            if (matches.Count == 0) return null;
            if (matches.Count == 1) return matches[0];
            var merged = matches
                .SelectMany(m => m.Entries ?? Enumerable.Empty<IfpiSingleRankEntry>())
                .GroupBy(x => x.Year)
                .Select(g => g.OrderBy(x => x.Rank).First())
                .OrderBy(x => x.Year)
                .ToList();
            return new IfpiSingleOfflineRecord { Artist = matches[0].Artist, Track = matches[0].Track, Entries = merged };
        }
    }

    public Bb200ChartRun? FindHot100Run(string artist, string track)
    {
        if (string.IsNullOrWhiteSpace(track)) return null;
        var cleanTrack = CleanTrackForChartMatch(track);
        lock (_lock)
        {
            var rec = FindAcrossArtistAliases(_hot100Runs, artist, track);
            if (rec == null && !string.Equals(cleanTrack, track, StringComparison.OrdinalIgnoreCase))
            {
                rec = FindAcrossArtistAliases(_hot100Runs, artist, cleanTrack);
            }
            if (rec == null || rec.Points == null || rec.Points.Count < 2) return null;
            if (!DateTime.TryParseExact(rec.DebutDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var debut))
                return null;

            var pts = new List<Bb200Point>(rec.Points.Count / 2);
            for (int i = 0; i + 1 < rec.Points.Count; i += 2)
            {
                var dt = debut.AddDays(rec.Points[i] * 7);
                pts.Add(new Bb200Point
                {
                    Date = dt.ToString("yyyy-MM-dd"),
                    Rank = rec.Points[i + 1]
                });
            }

            return new Bb200ChartRun
            {
                Peak = rec.Peak,
                DebutRank = rec.DebutRank,
                DebutDate = rec.DebutDate,
                LastDate = rec.LastDate,
                TotalWeeks = rec.TotalWeeks,
                WeeksAtNo1 = rec.WeeksAtNo1,
                WeeksInTop10 = rec.WeeksInTop10,
                Points = pts
            };
        }
    }

    public SpotifyDailySummary? FindSpotifyDailySummary(string artist, string track)
    {
        if (string.IsNullOrWhiteSpace(track)) return null;
        var cleanTrack = CleanTrackForChartMatch(track);
        lock (_lock)
        {
            var rec = FindAcrossArtistAliases(_spotifyDaily, artist, track);
            if (rec == null && !string.Equals(cleanTrack, track, StringComparison.OrdinalIgnoreCase))
            {
                rec = FindAcrossArtistAliases(_spotifyDaily, artist, cleanTrack);
            }
            if (rec == null || rec.Peak <= 0 || rec.TotalDays <= 0) return null;

            return new SpotifyDailySummary
            {
                TrackId = rec.TrackId,
                Peak = rec.Peak,
                DaysAtPeak = rec.DaysAtPeak,
                TotalDays = rec.TotalDays,
                Top10Days = rec.Top10Days,
                PeakStreams = rec.PeakStreams,
                TotalChartStreams = rec.TotalChartStreams,
                KworbTrackUrl = string.IsNullOrWhiteSpace(rec.TrackId)
                    ? null
                    : $"https://kworb.net/spotify/track/{rec.TrackId}.html"
            };
        }
    }

    public TrackChartAccolades? FindTrackChartAccolades(string artist, string track, string? album = null, string? genre = null)
    {
        if (string.IsNullOrWhiteSpace(track)) return null;
        var h100Run = FindHot100Run(artist, track);
        var spoDaily = FindSpotifyDailySummary(artist, track);
        var h100 = FindHot100YearEnd(artist, track);
        var ifpi = FindIfpiSingle(artist, track);

        var (isKorean, isJapanese) = DetectTrackEastAsianLanguage(artist, album, track, genre);
        MelonWeeklyChartRun? melonWeeklyRun = null;
        MelonMonthlyChartRun? melonMonthlyRun = null;
        List<BbYearEndRankItem>? melonYe = null;
        if (isKorean)
        {
            (melonWeeklyRun, melonMonthlyRun, melonYe) = FindMelonTrackCharts(artist, track);
        }

        Bb200ChartRun? bbjRun = null;
        List<BbYearEndRankItem>? bbjYe = null;
        if (isJapanese)
        {
            bbjRun = FindBbJapanRun(artist, track);
            bbjYe = FindBbJapanYearEnd(artist, track);
        }

        var krSingle = FindKrSingleAwards(artist, track);
        var jpSingle = FindJpSingleAwards(artist, track);
        var oriconSingle = FindOriconSingle(artist, track);

        if (h100Run == null && spoDaily == null && h100 == null && ifpi == null
            && melonWeeklyRun == null && melonMonthlyRun == null && (melonYe == null || melonYe.Count == 0)
            && bbjRun == null && (bbjYe == null || bbjYe.Count == 0)
            && oriconSingle == null
            && krSingle == null && jpSingle == null)
            return null;

        return new TrackChartAccolades
        {
            Hot100Run = h100Run,
            SpotifyDaily = spoDaily,
            Hot100YearEndRanks = h100?.Ranks?.OrderBy(x => x.Year).ToList() ?? new List<BbYearEndRankItem>(),
            IfpiSingleRanks = ifpi?.Entries?.OrderBy(x => x.Year).ToList() ?? new List<IfpiSingleRankEntry>(),
            MelonWeeklyRun = melonWeeklyRun,
            MelonMonthlyRun = melonMonthlyRun,
            MelonYearEndRanks = melonYe ?? new List<BbYearEndRankItem>(),
            BbJapanRun = bbjRun,
            BbJapanYearEndRanks = bbjYe ?? new List<BbYearEndRankItem>(),
            OriconSingleNo1 = oriconSingle != null
                ? new OriconSingleNo1Summary
                {
                    WeeksAtNo1 = oriconSingle.WeeksAtNo1,
                    PeakWeeklySales = oriconSingle.PeakWeeklySales,
                    FirstDate = oriconSingle.FirstDate
                }
                : null,
            IsKoreanTrack = isKorean,
            IsJapaneseTrack = isJapanese,
            KrSingleAwards = krSingle?.Entries?.ToList() ?? new List<RegionalAwardEntry>(),
            JpSingleAwards = jpSingle?.Entries?.ToList() ?? new List<RegionalAwardEntry>()
        };
    }

    private static readonly string[][] EastAsianArtistAliasGroups =
    {
        // Korean artists (English / Hangul / Simplified Chinese / common variants)
        new[] { "BTS", "방탄소년단", "Bangtan Sonyeondan", "防弹少年团" },
        new[] { "IU", "아이유" },
        new[] { "BLACKPINK", "블랙핑크" },
        new[] { "NewJeans", "뉴진스", "NJZ" },
        new[] { "aespa", "에스파" },
        new[] { "TWICE", "트와이스" },
        new[] { "SEVENTEEN", "세븐틴" },
        new[] { "EXO", "엑소" },
        new[] { "BIGBANG", "빅뱅" },
        new[] { "Girls' Generation", "소녀시대", "SNSD", "少女时代" },
        new[] { "Red Velvet", "레드벨벳" },
        new[] { "IVE", "아이브" },
        new[] { "LE SSERAFIM", "르세라핌" },
        new[] { "ILLIT", "아일릿" },
        new[] { "TWS", "투어스" },
        new[] { "(G)I-DLE", "i-dle", "여자아이들", "아이들", "G-IDLE" },
        new[] { "TAEYEON", "태연" },
        new[] { "G-DRAGON", "지드래곤" },
        new[] { "SHINee", "샤이니" },
        new[] { "2NE1", "투애니원" },
        new[] { "Stray Kids", "스트레이 키즈" },
        new[] { "TOMORROW X TOGETHER", "TXT", "투모로우바이투게더" },
        new[] { "ENHYPEN", "엔하이픈" },
        new[] { "ITZY", "있지" },
        new[] { "STAYC", "스테이씨" },
        new[] { "NMIXX", "엔믹스" },
        new[] { "BABYMONSTER", "베이비몬스터" },
        new[] { "KISS OF LIFE", "키스오브라이프" },
        new[] { "RIIZE", "라이즈" },
        new[] { "BOYNEXTDOOR", "보이넥스트도어" },
        new[] { "ZEROBASEONE", "제로베이스원", "ZB1" },
        new[] { "DAY6", "데이식스" },
        new[] { "MAMAMOO", "마마무" },
        new[] { "OH MY GIRL", "오마이걸" },
        new[] { "AKMU", "악뮤", "악동뮤지션" },
        new[] { "BOL4", "볼빨간사춘기" },
        new[] { "PSY", "싸이" },
        new[] { "ZICO", "지코" },
        new[] { "Heize", "헤이즈" },
        new[] { "BIBI", "비비" },
        new[] { "JENNIE", "제니" },
        new[] { "JISOO", "지수" },
        new[] { "ROSÉ", "ROSE", "로제" },
        new[] { "LISA", "리사" },
        new[] { "Jung Kook", "Jungkook", "정국" },
        new[] { "Jimin", "지민" },
        new[] { "V", "뷔" },
        new[] { "SUNMI", "선미" },
        new[] { "CHUNG HA", "청하" },
        new[] { "Younha", "윤하" },
        new[] { "10CM", "십센치" },
        new[] { "JANNABI", "잔나비" },
        new[] { "Lim Young Woong", "임영웅" },
        new[] { "Lee Mujin", "이무진" },
        new[] { "Paul Kim", "폴킴" },
        new[] { "Sung Si Kyung", "성시경" },
        new[] { "Park Hyo Shin", "박효신" },
        new[] { "Baek Yerin", "백예린", "Yerin Baek" },
        new[] { "Busker Busker", "버스커 버스커" },
        new[] { "WINNER", "위너" },
        new[] { "iKON", "아이콘" },
        new[] { "BTOB", "비투비" },
        new[] { "DEAN", "딘" },
        new[] { "Crush", "크러쉬" },
        new[] { "FIFTY FIFTY", "피프티피프티" },
        new[] { "QWER" },
        new[] { "Davichi", "다비치" },
        new[] { "MeloMance", "멜로망스" },
        new[] { "Highlight", "BEAST", "하이라이트", "비스트" },
        new[] { "INFINITE", "인피니트" },
        new[] { "SISTAR", "씨스타" },
        new[] { "Apink", "에이핑크" },
        new[] { "GFRIEND", "여자친구" },
        new[] { "Wanna One", "워너원" },
        new[] { "IZ*ONE", "아이즈원" },
        new[] { "NCT DREAM", "엔시티 드림" },
        new[] { "NCT 127", "엔시티 127" },
        new[] { "SUPER JUNIOR", "슈퍼주니어" },
        new[] { "TVXQ!", "동방신기" },
        new[] { "BoA", "보아" },
        new[] { "Wonder Girls", "원더걸스" },
        new[] { "KARA", "카라" },
        new[] { "T-ara", "티아라" },
        new[] { "Brown Eyed Girls", "브라운아이드걸스" },
        new[] { "Epik High", "에픽하이" },
        new[] { "Dynamic Duo", "다이나믹 듀오" },
        new[] { "Jay Park", "박재범" },
        new[] { "Lee Hi", "이하이" },
        new[] { "Ailee", "에일리" },
        new[] { "K.Will", "케이윌" },
        new[] { "SG Wannabe", "SG 워너비" },
        new[] { "MC the Max", "엠씨더맥스" },
        new[] { "NELL", "넬" },
        new[] { "HYUKOH", "혁오" },
        new[] { "SE SO NEON", "새소년" },
        new[] { "Silica Gel", "실리카겔" },
        new[] { "250", "이오공" },
        new[] { "Beenzino", "빈지노" },
        new[] { "Lee Chan-hyuk", "이찬혁" },
        new[] { "The Black Skirts", "검정치마" },
        new[] { "Jaurim", "자우림", "紫雨林" },
        new[] { "Kiha & The Faces", "장기하와 얼굴들", "张基河与脸孔们" },
        new[] { "Lang Lee", "이랑" },
        new[] { "Mid-Air Thief", "공중도둑" },
        new[] { "Sunwoo Jung-a", "선우정아" },
        new[] { "f(x)", "에프엑스" },
        new[] { "Kim Sawol", "김사월" },
        new[] { "Chudahye Chagis", "추다혜차지스" },
        new[] { "Danpyunsun and the Moments Ensemble", "단편선" },
        new[] { "Lee Jin-ah", "이진아" },
        new[] { "John Park", "존박" },
        new[] { "Parannoul", "파란노을" },
        new[] { "ATEEZ", "에이티즈" },
        new[] { "PLAVE", "플레이브" },

        // Japanese artists (Japanese / English / Romaji / Simplified Chinese variants)
        new[] { "米津玄師", "米津玄师", "Kenshi Yonezu", "Yonezu Kenshi" },
        new[] { "宇多田ヒカル", "宇多田光", "Hikaru Utada", "Utada Hikaru" },
        new[] { "藤井 風", "藤井風", "藤井风", "Fujii Kaze", "Kaze Fujii" },
        new[] { "あいみょん", "Aimyon", "爱缪" },
        new[] { "Official髭男dism", "Official HIGE DANdism", "Official Hige Dandism" },
        new[] { "Mrs. GREEN APPLE", "Mrs.GREEN APPLE" },
        new[] { "YOASOBI" },
        new[] { "Ado" },
        new[] { "Vaundy" },
        new[] { "King Gnu" },
        new[] { "Creepy Nuts" },
        new[] { "星野源", "星野 源", "Gen Hoshino", "Hoshino Gen" },
        new[] { "椎名林檎", "Sheena Ringo", "Ringo Sheena" },
        new[] { "東京事変", "东京事变", "Tokyo Incidents", "Tokyo Jihen" },
        new[] { "優里", "Yuuri" },
        new[] { "RADWIMPS" },
        new[] { "ONE OK ROCK" },
        new[] { "back number" },
        new[] { "LiSA" },
        new[] { "Aimer" },
        new[] { "milet" },
        new[] { "ヨルシカ", "Yorushika" },
        new[] { "ずっと真夜中でいいのに。", "ZUTOMAYO" },
        new[] { "緑黄色社会", "绿黄色社会", "Ryokuoushoku Shakai" },
        new[] { "スピッツ", "Spitz" },
        new[] { "サザンオールスターズ", "Southern All Stars", "南天群星" },
        new[] { "嵐", "ARASHI" },
        new[] { "Mr.Children" },
        new[] { "B'z" },
        new[] { "BUMP OF CHICKEN" },
        new[] { "SEKAI NO OWARI" },
        new[] { "サカナクション", "Sakanaction" },
        new[] { "菅田将暉", "菅田将晖", "Masaki Suda" },
        new[] { "中島みゆき", "中岛美雪", "Miyuki Nakajima" },
        new[] { "山下達郎", "山下达郎", "Tatsuro Yamashita" },
        new[] { "竹内まりや", "竹内玛莉亚", "Mariya Takeuchi" },
        new[] { "松任谷由実", "松任谷由实", "Yumi Matsutoya", "荒井由実", "Yumi Arai" },
        new[] { "坂本龍一", "坂本龙一", "Ryuichi Sakamoto" },
        new[] { "青葉市子", "青叶市子", "Ichiko Aoba" },
        new[] { "安室奈美恵", "安室奈美惠", "Namie Amuro" },
        new[] { "浜崎あゆみ", "滨崎步", "Ayumi Hamasaki" },
        new[] { "西野カナ", "西野加奈", "Kana Nishino" },
        new[] { "乃木坂46", "Nogizaka46" },
        new[] { "AKB48" },
        new[] { "櫻坂46", "Sakurazaka46", "欅坂46", "Keyakizaka46" },
        new[] { "日向坂46", "Hinatazaka46" },
        new[] { "Perfume" },
        new[] { "BABYMETAL" },
        new[] { "きゃりーぱみゅぱみゅ", "Kyary Pamyu Pamyu" },
        new[] { "マカロニえんぴつ", "Macaroni Empitsu" },
        new[] { "Saucy Dog" },
        new[] { "Novelbright" },
        new[] { "SUPER BEAVER" },
        new[] { "UVERworld" },
        new[] { "Eve" },
        new[] { "yama" },
        new[] { "imase" },
        new[] { "tuki." },
        new[] { "Omoinotake" },
        new[] { "なとり", "Natori" },
        new[] { "こっちのけんと", "Kocchi no Kento" },
        new[] { "幾田りら", "Lilas Ikuta" },
        new[] { "キタニタツヤ", "Tatsuya Kitani" },
        new[] { "羊文学", "Hitsujibungaku" },
        new[] { "カネコアヤノ", "Ayano Kaneko" },
        new[] { "Snow Man" },
        new[] { "SixTONES" },
        new[] { "King & Prince" },
        new[] { "なにわ男子", "Naniwa Danshi" },
        new[] { "Number_i" },
        new[] { "BE:FIRST" },
        new[] { "NiziU" },
        new[] { "JO1" },
        new[] { "INI" },
        new[] { "M!LK" },
        new[] { "FRUITS ZIPPER" },
        new[] { "CUTIE STREET" },
        new[] { "ano" },
        new[] { "Awich" },
        new[] { "ちゃんみな", "Chanmina" },
        new[] { "瑛人", "Eito" },
        new[] { "DISH//" },
        new[] { "Da-iCE" },
        new[] { "Tani Yuuki" },
        new[] { "Ayumu Imazu" },
        new[] { "XG" },
        new[] { "aiko" },
        new[] { "YUI" },
        new[] { "Superfly" },
        new[] { "MISIA" },
        new[] { "いきものがかり", "Ikimonogakari" },
        new[] { "ゆず", "Yuzu" },
        new[] { "コブクロ", "Kobukuro" },
        new[] { "GReeeeN", "GRe4N BOYZ" },
        new[] { "ポルノグラフィティ", "Porno Graffitti" },
        new[] { "L'Arc~en~Ciel", "L'Arc-en-Ciel", "L'Arc〜en〜Ciel" },
        new[] { "ASIAN KUNG-FU GENERATION" },
        new[] { "KANA-BOON" },
        new[] { "MAN WITH A MISSION" },
        new[] { "星街すいせい", "Suisei Hoshimachi" },
        new[] { "福山雅治", "Masaharu Fukuyama" },
        new[] { "平井堅", "Ken Hirai" },
        new[] { "秦基博", "Motohiro Hata" },
        new[] { "大貫妙子", "Taeko Onuki" },
        new[] { "杏里", "Anri" },
        new[] { "松原みき", "Miki Matsubara" },
        new[] { "Fishmans", "フィッシュマンズ" },
        new[] { "Lamp" },
        new[] { "Nujabes" },
        new[] { "相対性理論", "相对性理论", "Soutaiseiriron" },
        new[] { "折坂悠太", "Yuta Orisaka" },
        new[] { "坂本慎太郎", "Shintaro Sakamoto" },
        new[] { "くるり", "Quruli" },
        new[] { "Yellow Magic Orchestra", "YMO" },
        new[] { "細野晴臣", "细野晴臣", "Haruomi Hosono" },
        new[] { "大瀧詠一", "大泷咏一", "Eiichi Ohtaki" },
        new[] { "松田聖子", "松田圣子", "Seiko Matsuda" },
        new[] { "中森明菜", "Akina Nakamori" },
        new[] { "尾崎豊", "尾崎丰", "Yutaka Ozaki" },
        new[] { "玉置浩二", "Koji Tamaki" },
        new[] { "安全地帯", "安全地带" },
        new[] { "EXILE" },
        new[] { "GLAY" },
        new[] { "DREAMS COME TRUE" },
        new[] { "倖田來未", "幸田来未", "Koda Kumi" },
        new[] { "倉木麻衣", "仓木麻衣", "Mai Kuraki" },
        new[] { "Suchmos" },
        new[] { "水曜日のカンパネラ", "Wednesday Campanella" },
        new[] { "ナンバーガール", "Number Girl" },
        new[] { "君島大空", "Ohzora Kimishima" },
        new[] { "柴田聡子", "Satoko Shibata" },
        new[] { "HANA" },
        new[] { "クリープハイプ", "CreepHyp" },
        new[] { "ゲスの極み乙女" }
    };

    private static readonly Dictionary<string, string[]> EastAsianAliasMap = BuildEastAsianAliasMap();

    private static Dictionary<string, string[]> BuildEastAsianAliasMap()
    {
        var map = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var grp in EastAsianArtistAliasGroups)
        {
            foreach (var name in grp)
            {
                var norm = NormalizeEastAsianForMatch(name);
                if (!string.IsNullOrEmpty(norm))
                {
                    map[norm] = grp;
                    var compact = norm.Replace(" ", "");
                    if (!string.IsNullOrEmpty(compact)) map[compact] = grp;
                }
            }
        }
        return map;
    }

    private static readonly HashSet<string> WesternArtistExclusionSet = new(StringComparer.Ordinal)
    {
        "taylor swift", "ed sheeran", "justin bieber", "bruno mars", "coldplay", "charlie puth",
        "dua lipa", "billie eilish", "adele", "the weeknd", "weeknd", "ariana grande", "lady gaga",
        "katy perry", "rihanna", "beyonce", "drake", "post malone", "eminem", "kendrick lamar",
        "kanye west", "travis scott", "sza", "frank ocean", "lana del rey", "olivia rodrigo",
        "sabrina carpenter", "mariah carey", "maroon 5", "imagine dragons", "sam smith", "sia",
        "anne marie", "lauv", "christopher", "shawn mendes", "camila cabello", "harry styles",
        "doja cat", "bad bunny", "troye sivan", "honne", "keshi", "jeremy zucker", "conan gray",
        "halsey", "selena gomez", "nicki minaj", "cardi b", "david guetta", "calvin harris",
        "the chainsmokers", "chainsmokers", "alan walker", "marshmello", "avicii", "zedd",
        "michael jackson", "queen", "beatles", "elton john", "whitney houston", "celine dion",
        "oasis", "radiohead", "nirvana", "linkin park", "green day", "red hot chili peppers",
        "backstreet boys", "westlife", "britney spears", "beyoncé", "pink", "charli xcx",
        "chappell roan", "benson boone", "teddy swims", "hozier", "lorde", "florence the machine",
        "perfume genius", "arctic monkeys", "tame impala", "daft punk", "gorillaz"
    };

    private static bool HasHangul(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char c in s)
        {
            if ((c >= '\uAC00' && c <= '\uD7A3')
                || (c >= '\u1100' && c <= '\u11FF')
                || (c >= '\u3130' && c <= '\u318F'))
                return true;
        }
        return false;
    }

    private static bool HasJapaneseKana(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (char c in s)
        {
            if ((c >= '\u3040' && c <= '\u309F')
                || (c >= '\u30A0' && c <= '\u30FF')
                || (c >= '\u31F0' && c <= '\u31FF')
                || (c >= '\uFF66' && c <= '\uFF9F'))
                return true;
        }
        return false;
    }

    internal static string FoldFullWidth(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c == '\u3000') sb.Append(' ');
            else if (c >= '\uFF01' && c <= '\uFF5E') sb.Append((char)(c - 0xFEE0));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    internal static string NormalizeEastAsianForMatch(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        return MetadataCleaner.NormalizeForMatch(FoldFullWidth(input));
    }

    internal static IEnumerable<string> ExtractBilingualArtistVariants(string rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist)) yield break;
        var folded = FoldFullWidth(rawArtist).Trim();
        yield return folded;

        // Split parenthesized bilingual names like "TWS (투어스)" or "i-dle (아이들)"
        var paren = Regex.Match(folded, @"^(.+?)\s*[\(（]([^\)）]+)[\)）]\s*$");
        if (paren.Success)
        {
            var outer = paren.Groups[1].Value.Trim();
            var inner = paren.Groups[2].Value.Trim();
            if (!string.IsNullOrWhiteSpace(outer)) yield return outer;
            if (!string.IsNullOrWhiteSpace(inner)) yield return inner;
        }

        // Expand curated K-Pop / J-Pop alias group
        var primary = MetadataCleaner.ExtractPrimaryArtist(folded);
        var norm = NormalizeEastAsianForMatch(primary);
        if (EastAsianAliasMap.TryGetValue(norm, out var grp) || EastAsianAliasMap.TryGetValue(norm.Replace(" ", ""), out grp))
        {
            foreach (var alias in grp) yield return alias;
        }
        if (paren.Success)
        {
            var nOuter = NormalizeEastAsianForMatch(paren.Groups[1].Value);
            if (EastAsianAliasMap.TryGetValue(nOuter, out var grp2))
            {
                foreach (var alias in grp2) yield return alias;
            }
            var nInner = NormalizeEastAsianForMatch(paren.Groups[2].Value);
            if (EastAsianAliasMap.TryGetValue(nInner, out var grp3))
            {
                foreach (var alias in grp3) yield return alias;
            }
        }
    }

    private void SeedCuratedEastAsianArtists()
    {
        // First 95 groups in EastAsianArtistAliasGroups are Korean; remainder are Japanese
        bool inJapaneseSection = false;
        foreach (var grp in EastAsianArtistAliasGroups)
        {
            if (grp.Length > 0 && grp[0] == "米津玄師") inJapaneseSection = true;
            var target = inJapaneseSection ? _knownJapaneseArtists : _knownKoreanArtists;
            foreach (var name in grp)
            {
                var norm = NormalizeEastAsianForMatch(name);
                if (!string.IsNullOrEmpty(norm))
                {
                    target.Add(norm);
                    target.Add(norm.Replace(" ", ""));
                }
            }
        }
    }

    private void LoadMelonCharts(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var items = JsonSerializer.Deserialize<List<MelonOfflineRecord>>(File.ReadAllText(path), JsonOpts);
            if (items == null) return;
            _melonUniqueCount = items.Count;

            foreach (var rec in items)
            {
                if (string.IsNullOrWhiteSpace(rec.Artist) || string.IsNullOrWhiteSpace(rec.Track)) continue;

                var variants = ExtractBilingualArtistVariants(rec.Artist)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var trackFolded = FoldFullWidth(rec.Track);

                foreach (var av in variants)
                {
                    _melonCharts.Add(rec, av, trackFolded);
                }

                // Register Korean domestic artists (from Melon KPOP Yearly chart or Hangul artist names),
                // excluding multi-artist collabs and mainstream Western artists
                bool isDomesticKpop = (rec.YearEndRanks != null && rec.YearEndRanks.Count > 0) || HasHangul(rec.Artist);
                bool looksSingleAct = !rec.Artist.Contains(',') && !rec.Artist.Contains('&')
                    && !rec.Artist.Contains("feat.", StringComparison.OrdinalIgnoreCase)
                    && !rec.Artist.Contains("ft.", StringComparison.OrdinalIgnoreCase);

                if (isDomesticKpop && looksSingleAct)
                {
                    foreach (var av in variants)
                    {
                        var na = NormalizeEastAsianForMatch(av);
                        if (string.IsNullOrEmpty(na) || WesternArtistExclusionSet.Contains(na) || _knownJapaneseArtists.Contains(na))
                            continue;
                        _knownKoreanArtists.Add(na);
                        _knownKoreanArtists.Add(na.Replace(" ", ""));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OfflineRankings] Failed to load Melon charts: {ex.Message}");
        }
    }

    private void LoadBbJapanRuns(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var items = JsonSerializer.Deserialize<List<Hot100RunOfflineRecord>>(File.ReadAllText(path), JsonOpts);
            if (items == null) return;
            _bbJapanRunsUniqueCount = items.Count;

            foreach (var rec in items)
            {
                if (string.IsNullOrWhiteSpace(rec.Artist) || string.IsNullOrWhiteSpace(rec.Track)) continue;
                var trackFolded = FoldFullWidth(rec.Track);
                var variants = ExtractBilingualArtistVariants(rec.Artist)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                foreach (var av in variants)
                {
                    _bbJapanRuns.Add(rec, av, trackFolded);
                }

                // Register Japanese artists whose chart artist name itself contains Japanese Kana
                if (HasJapaneseKana(rec.Artist))
                {
                    foreach (var av in variants)
                    {
                        var na = NormalizeEastAsianForMatch(av);
                        if (!string.IsNullOrEmpty(na) && !WesternArtistExclusionSet.Contains(na) && !_knownKoreanArtists.Contains(na))
                        {
                            _knownJapaneseArtists.Add(na);
                            _knownJapaneseArtists.Add(na.Replace(" ", ""));
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OfflineRankings] Failed to load Billboard Japan runs: {ex.Message}");
        }
    }

    private void LoadBbJapanYearEnd(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var items = JsonSerializer.Deserialize<List<Hot100YearEndOfflineRecord>>(File.ReadAllText(path), JsonOpts);
            if (items == null) return;
            _bbJapanYearEndUniqueCount = items.Count;

            foreach (var rec in items)
            {
                if (string.IsNullOrWhiteSpace(rec.Artist) || string.IsNullOrWhiteSpace(rec.Track)) continue;
                var trackFolded = FoldFullWidth(rec.Track);
                var variants = ExtractBilingualArtistVariants(rec.Artist)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                foreach (var av in variants)
                {
                    _bbJapanYearEnd.Add(rec, av, trackFolded);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OfflineRankings] Failed to load Billboard Japan year-end: {ex.Message}");
        }
    }

    public (bool IsKorean, bool IsJapanese) DetectTrackEastAsianLanguage(string artist, string? album, string track, string? genre)
    {
        bool titleHangul = HasHangul(track);
        bool titleKana = HasJapaneseKana(track);
        bool artistHangul = HasHangul(artist);
        bool artistKana = HasJapaneseKana(artist);
        bool albumHangul = HasHangul(album);
        bool albumKana = HasJapaneseKana(album);

        var g = (genre ?? string.Empty).ToLowerInvariant();
        bool genreKorean = g.Contains("k-pop") || g.Contains("kpop") || g.Contains("korean")
            || g.Contains("k-indie") || g.Contains("k-rap") || g.Contains("k-r&b")
            || g.Contains("韩语") || g.Contains("韩国");
        bool genreJapanese = g.Contains("j-pop") || g.Contains("jpop") || g.Contains("j-rock")
            || g.Contains("japanese") || g.Contains("kayokyoku") || g.Contains("enka")
            || g.Contains("anime") || g.Contains("日语") || g.Contains("日本") || g.Contains("动漫");

        // Explicit version hints in track title (e.g. "(Japanese ver.)" or "(Korean Ver.)")
        bool titleExplicitJp = Regex.IsMatch(track ?? "", @"\b(?:japanese|jpn?|jp)\s*(?:ver\.?|version)\b|日本語", RegexOptions.IgnoreCase);
        bool titleExplicitKr = Regex.IsMatch(track ?? "", @"\b(?:korean|kor|kr)\s*(?:ver\.?|version)\b|한국어", RegexOptions.IgnoreCase);

        bool artistKnownKorean = false;
        bool artistKnownJapanese = false;
        var primaryArtist = MetadataCleaner.ExtractPrimaryArtist(artist);
        var normPrimary = NormalizeEastAsianForMatch(primaryArtist);

        if (!string.IsNullOrEmpty(normPrimary) && !WesternArtistExclusionSet.Contains(normPrimary))
        {
            foreach (var av in ExtractBilingualArtistVariants(primaryArtist))
            {
                var na = NormalizeEastAsianForMatch(av);
                var ca = na.Replace(" ", "");
                if (_knownKoreanArtists.Contains(na) || _knownKoreanArtists.Contains(ca))
                    artistKnownKorean = true;
                if (_knownJapaneseArtists.Contains(na) || _knownJapaneseArtists.Contains(ca))
                    artistKnownJapanese = true;
            }
        }

        // Strict priority rules:
        // 1) Explicit script / version tag in track title wins cleanly
        if (titleHangul || titleExplicitKr) return (true, false);
        if (titleKana || titleExplicitJp) return (false, true);

        // 2) Genre + artist/album script + curated domestic artist sets
        bool isKorean = artistHangul || albumHangul || genreKorean || artistKnownKorean;
        bool isJapanese = artistKana || albumKana || genreJapanese || artistKnownJapanese;

        // Avoid showing both unless genuinely ambiguous; prefer script/genre over artist fallback
        if (isKorean && isJapanese)
        {
            if (genreKorean && !genreJapanese) return (true, false);
            if (genreJapanese && !genreKorean) return (false, true);
            if (artistHangul && !artistKana) return (true, false);
            if (artistKana && !artistHangul) return (false, true);
        }

        return (isKorean, isJapanese);
    }

    private (MelonWeeklyChartRun? WeeklyRun, MelonMonthlyChartRun? MonthlyRun, List<BbYearEndRankItem> YearEnd) FindMelonTrackCharts(string artist, string track)
    {
        var emptyYe = new List<BbYearEndRankItem>();
        if (string.IsNullOrWhiteSpace(track)) return (null, null, emptyYe);

        var trackCands = new List<string> { FoldFullWidth(track) };
        var cleanTrack = FoldFullWidth(CleanTrackForChartMatch(track));
        if (!string.IsNullOrWhiteSpace(cleanTrack) && !trackCands.Contains(cleanTrack, StringComparer.OrdinalIgnoreCase))
            trackCands.Add(cleanTrack);

        var artistCands = ExtractBilingualArtistVariants(artist)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var matches = new List<MelonOfflineRecord>();
        var seen = new HashSet<MelonOfflineRecord>(ReferenceEqualityComparer.Instance);
        lock (_lock)
        {
            foreach (var ac in artistCands)
            {
                foreach (var tc in trackCands)
                {
                    foreach (var m in _melonCharts.FindAll(ac, tc))
                    {
                        if (seen.Add(m)) matches.Add(m);
                    }
                }
            }
        }

        if (matches.Count == 0) return (null, null, emptyYe);

        static bool IsWeeklyRecord(MelonOfflineRecord m) =>
            string.Equals(m.Granularity, "w", StringComparison.OrdinalIgnoreCase)
            || (m.TotalWeeks > 0 && m.DebutMonth.Length == 10);

        // Prefer the richest official weekly run; fall back to monthly archive for pre-2008 classics
        var bestWeeklyRec = matches
            .Where(m => IsWeeklyRecord(m) && m.Peak > 0 && m.TotalWeeks > 0)
            .OrderByDescending(m => m.TotalWeeks)
            .ThenBy(m => m.Peak)
            .FirstOrDefault();

        MelonWeeklyChartRun? weeklyRun = null;
        if (bestWeeklyRec != null)
        {
            var pts = new List<Bb200Point>();
            if (bestWeeklyRec.Points != null && bestWeeklyRec.Points.Count >= 2
                && DateTime.TryParseExact(bestWeeklyRec.DebutMonth, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var debutDt))
            {
                for (int i = 0; i + 1 < bestWeeklyRec.Points.Count; i += 2)
                {
                    var dt = debutDt.AddDays(bestWeeklyRec.Points[i] * 7);
                    pts.Add(new Bb200Point
                    {
                        Date = dt.ToString("yyyy-MM-dd"),
                        Rank = bestWeeklyRec.Points[i + 1]
                    });
                }
            }

            weeklyRun = new MelonWeeklyChartRun
            {
                SongId = bestWeeklyRec.SongId,
                Peak = bestWeeklyRec.Peak,
                DebutRank = bestWeeklyRec.DebutRank,
                DebutDate = bestWeeklyRec.DebutMonth,
                LastDate = bestWeeklyRec.LastMonth,
                TotalWeeks = bestWeeklyRec.TotalWeeks,
                WeeksAtNo1 = bestWeeklyRec.MonthsAtNo1,
                WeeksInTop10 = bestWeeklyRec.MonthsInTop10,
                Points = pts
            };
        }

        MelonMonthlyChartRun? monthlyRun = null;
        if (weeklyRun == null)
        {
            var bestMonthlyRec = matches
                .Where(m => !IsWeeklyRecord(m) && m.Peak > 0 && m.TotalMonths > 0)
                .OrderByDescending(m => m.TotalMonths)
                .ThenBy(m => m.Peak)
                .FirstOrDefault();

            if (bestMonthlyRec != null)
            {
                var pts = new List<Bb200Point>();
                if (bestMonthlyRec.Points != null && bestMonthlyRec.Points.Count >= 2
                    && DateTime.TryParseExact(bestMonthlyRec.DebutMonth + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var debutDt))
                {
                    for (int i = 0; i + 1 < bestMonthlyRec.Points.Count; i += 2)
                    {
                        var dt = debutDt.AddMonths(bestMonthlyRec.Points[i]);
                        pts.Add(new Bb200Point
                        {
                            Date = dt.ToString("yyyy-MM"),
                            Rank = bestMonthlyRec.Points[i + 1]
                        });
                    }
                }

                monthlyRun = new MelonMonthlyChartRun
                {
                    SongId = bestMonthlyRec.SongId,
                    Peak = bestMonthlyRec.Peak,
                    DebutRank = bestMonthlyRec.DebutRank,
                    DebutMonth = bestMonthlyRec.DebutMonth,
                    LastMonth = bestMonthlyRec.LastMonth,
                    TotalMonths = bestMonthlyRec.TotalMonths,
                    MonthsAtNo1 = bestMonthlyRec.MonthsAtNo1,
                    MonthsInTop10 = bestMonthlyRec.MonthsInTop10,
                    Points = pts
                };
            }
        }

        var mergedYe = matches
            .Where(m => m.YearEndRanks != null && m.YearEndRanks.Count > 0)
            .SelectMany(m => m.YearEndRanks!)
            .GroupBy(x => x.Year)
            .Select(g => g.OrderBy(x => x.Rank).First())
            .OrderBy(x => x.Year)
            .ToList();

        return (weeklyRun, monthlyRun, mergedYe);
    }

    private Bb200ChartRun? FindBbJapanRun(string artist, string track)
    {
        if (string.IsNullOrWhiteSpace(track)) return null;
        var trackCands = new List<string> { FoldFullWidth(track) };
        var cleanTrack = FoldFullWidth(CleanTrackForChartMatch(track));
        if (!string.IsNullOrWhiteSpace(cleanTrack) && !trackCands.Contains(cleanTrack, StringComparer.OrdinalIgnoreCase))
            trackCands.Add(cleanTrack);

        var artistCands = ExtractBilingualArtistVariants(artist)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Hot100RunOfflineRecord? rec = null;
        lock (_lock)
        {
            foreach (var ac in artistCands)
            {
                foreach (var tc in trackCands)
                {
                    var hit = _bbJapanRuns.Find(ac, tc);
                    if (hit != null && (rec == null || hit.TotalWeeks > rec.TotalWeeks))
                        rec = hit;
                }
            }
        }

        if (rec == null || rec.Peak <= 0) return null;
        if (!DateTime.TryParseExact(rec.DebutDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var debut))
            return null;

        var pts = new List<Bb200Point>();
        if (rec.Points != null)
        {
            for (int i = 0; i + 1 < rec.Points.Count; i += 2)
            {
                var dt = debut.AddDays(rec.Points[i] * 7);
                pts.Add(new Bb200Point
                {
                    Date = dt.ToString("yyyy-MM-dd"),
                    Rank = rec.Points[i + 1]
                });
            }
        }

        return new Bb200ChartRun
        {
            Peak = rec.Peak,
            DebutRank = rec.DebutRank,
            DebutDate = rec.DebutDate,
            LastDate = rec.LastDate,
            TotalWeeks = rec.TotalWeeks,
            WeeksAtNo1 = rec.WeeksAtNo1,
            WeeksInTop10 = rec.WeeksInTop10,
            Points = pts
        };
    }

    private List<BbYearEndRankItem> FindBbJapanYearEnd(string artist, string track)
    {
        var empty = new List<BbYearEndRankItem>();
        if (string.IsNullOrWhiteSpace(track)) return empty;

        var trackCands = new List<string> { FoldFullWidth(track) };
        var cleanTrack = FoldFullWidth(CleanTrackForChartMatch(track));
        if (!string.IsNullOrWhiteSpace(cleanTrack) && !trackCands.Contains(cleanTrack, StringComparer.OrdinalIgnoreCase))
            trackCands.Add(cleanTrack);

        var artistCands = ExtractBilingualArtistVariants(artist)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var matches = new List<Hot100YearEndOfflineRecord>();
        var seen = new HashSet<Hot100YearEndOfflineRecord>(ReferenceEqualityComparer.Instance);
        lock (_lock)
        {
            foreach (var ac in artistCands)
            {
                foreach (var tc in trackCands)
                {
                    foreach (var m in _bbJapanYearEnd.FindAll(ac, tc))
                    {
                        if (seen.Add(m)) matches.Add(m);
                    }
                }
            }
        }

        if (matches.Count == 0) return empty;
        return matches
            .SelectMany(m => m.Ranks ?? Enumerable.Empty<BbYearEndRankItem>())
            .GroupBy(x => x.Year)
            .Select(g => g.OrderBy(x => x.Rank).First())
            .OrderBy(x => x.Year)
            .ToList();
    }

    private void LoadIfpiCharts(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var payload = JsonSerializer.Deserialize<IfpiChartsOfflinePayload>(File.ReadAllText(path), JsonOpts);
            if (payload == null) return;
            if (payload.Albums != null)
            {
                foreach (var a in payload.Albums)
                {
                    if (!string.IsNullOrWhiteSpace(a.Artist) && !string.IsNullOrWhiteSpace(a.Album))
                        _ifpiAlbums.Add(a, a.Artist, a.Album);
                }
            }
            if (payload.Singles != null)
            {
                foreach (var s in payload.Singles)
                {
                    if (!string.IsNullOrWhiteSpace(s.Artist) && !string.IsNullOrWhiteSpace(s.Track))
                        _ifpiSingles.Add(s, s.Artist, s.Track);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OfflineRankings] Failed to load IFPI charts: {ex.Message}");
        }
    }

    private void LoadOriconCharts(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var payload = JsonSerializer.Deserialize<OriconChartsOfflinePayload>(File.ReadAllText(path), JsonOpts);
            if (payload == null) return;

            if (payload.Albums != null)
            {
                _oriconAlbumUniqueCount = payload.Albums.Count;
                foreach (var rec in payload.Albums)
                {
                    if (string.IsNullOrWhiteSpace(rec.Artist) || string.IsNullOrWhiteSpace(rec.Title)) continue;
                    var aVars = ExpandRegionalAwardArtistVariants(rec.Artist, rec.ArtistAliases).ToList();
                    var wVars = ExpandRegionalAwardWorkVariants(rec.Title, rec.TitleAliases, isAlbum: true).ToList();
                    foreach (var av in aVars)
                    {
                        foreach (var wv in wVars)
                            _oriconAlbums.Add(rec, av, wv);
                    }
                }
            }

            if (payload.Singles != null)
            {
                _oriconSingleUniqueCount = payload.Singles.Count;
                foreach (var rec in payload.Singles)
                {
                    if (string.IsNullOrWhiteSpace(rec.Artist) || string.IsNullOrWhiteSpace(rec.Title)) continue;
                    var aVars = ExpandRegionalAwardArtistVariants(rec.Artist, rec.ArtistAliases).ToList();
                    var wVars = ExpandRegionalAwardWorkVariants(rec.Title, rec.TitleAliases, isAlbum: false).ToList();
                    foreach (var av in aVars)
                    {
                        foreach (var wv in wVars)
                            _oriconSingles.Add(rec, av, wv);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[OfflineRankings] Failed to load Oricon charts: {ex.Message}");
        }
    }

    public OriconNo1OfflineRecord? FindOriconAlbum(string artist, string album)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album)) return null;
        var aVars = ExpandRegionalAwardArtistVariants(artist).ToList();
        var wVars = ExpandRegionalAwardWorkVariants(album, null, isAlbum: true).ToList();
        var matches = new List<OriconNo1OfflineRecord>();
        var seen = new HashSet<OriconNo1OfflineRecord>(ReferenceEqualityComparer.Instance);
        lock (_lock)
        {
            foreach (var av in aVars)
            {
                foreach (var wv in wVars)
                {
                    foreach (var hit in _oriconAlbums.FindAll(av, wv))
                    {
                        if (seen.Add(hit)) matches.Add(hit);
                    }
                }
            }
        }
        if (matches.Count == 0) return null;
        return matches
            .OrderByDescending(m => m.WeeksAtNo1)
            .ThenByDescending(m => m.PeakWeeklySales ?? 0)
            .FirstOrDefault();
    }

    public OriconNo1OfflineRecord? FindOriconSingle(string artist, string track)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(track)) return null;
        var aVars = ExpandRegionalAwardArtistVariants(artist).ToList();
        var wVars = ExpandRegionalAwardWorkVariants(track, null, isAlbum: false).ToList();
        var matches = new List<OriconNo1OfflineRecord>();
        var seen = new HashSet<OriconNo1OfflineRecord>(ReferenceEqualityComparer.Instance);
        lock (_lock)
        {
            foreach (var av in aVars)
            {
                foreach (var wv in wVars)
                {
                    foreach (var hit in _oriconSingles.FindAll(av, wv))
                    {
                        if (seen.Add(hit)) matches.Add(hit);
                    }
                }
            }
        }
        if (matches.Count == 0) return null;
        return matches
            .OrderByDescending(m => m.WeeksAtNo1)
            .ThenByDescending(m => m.PeakWeeklySales ?? 0)
            .FirstOrDefault();
    }

    public string? FindKnownMelonSongId(string artist, string track)
    {
        if (string.IsNullOrWhiteSpace(track)) return null;
        var trackCands = new List<string> { FoldFullWidth(track) };
        var cleanTrack = FoldFullWidth(CleanTrackForChartMatch(track));
        if (!string.IsNullOrWhiteSpace(cleanTrack) && !trackCands.Contains(cleanTrack, StringComparer.OrdinalIgnoreCase))
            trackCands.Add(cleanTrack);

        var artistCands = ExtractBilingualArtistVariants(artist)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var matches = new List<MelonOfflineRecord>();
        var seen = new HashSet<MelonOfflineRecord>(ReferenceEqualityComparer.Instance);
        lock (_lock)
        {
            foreach (var ac in artistCands)
            {
                foreach (var tc in trackCands)
                {
                    foreach (var m in _melonCharts.FindAll(ac, tc))
                    {
                        if (!string.IsNullOrWhiteSpace(m.SongId) && seen.Add(m))
                            matches.Add(m);
                    }
                }
            }
        }

        return matches
            .OrderByDescending(m => m.TotalWeeks > 0 ? m.TotalWeeks : m.TotalMonths)
            .ThenBy(m => m.Peak > 0 ? m.Peak : 999)
            .Select(m => m.SongId)
            .FirstOrDefault();
    }

    internal static string CleanTrackForChartMatch(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var s = Regex.Replace(raw, @"\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring|with|remaster(?:ed)?|radio\s+edit|album\s+version|explicit|clean|bonus\s+track|from\s+""?[^)\]]+)[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase).Trim();
        return string.IsNullOrWhiteSpace(s) ? raw.Trim() : s;
    }

    private static bool ArtistMatches(string a, string b)
    {
        if (a == b) return true;
        if (a.Length >= 4 && b.Length >= 4 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal)))
        {
            return true;
        }
        // Handle duet/collab separator variants ("lady gaga and bruno mars" vs "lady gaga bruno mars")
        var aNoAnd = Regex.Replace(Regex.Replace(a, @"\band\b", " "), @"\s+", " ").Trim();
        var bNoAnd = Regex.Replace(Regex.Replace(b, @"\band\b", " "), @"\s+", " ").Trim();
        if (aNoAnd == bNoAnd) return true;
        if (aNoAnd.Length >= 4 && bNoAnd.Length >= 4
            && (aNoAnd.Contains(bNoAnd, StringComparison.Ordinal) || bNoAnd.Contains(aNoAnd, StringComparison.Ordinal)))
        {
            return true;
        }
        return false;
    }
}
