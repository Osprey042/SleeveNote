param(
    [string]$OutPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\oricon_charts.json'),
    [int]$AlbumYearFrom = 1991,
    [int]$SingleYearFrom = 1967,
    [int]$YearTo = 2026
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$csharp = @'
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

public static class OriconChartBuilder
{
    private const string UserAgent = "SleeveNote/1.6.0 (https://github.com/Osprey042/SleeveNote; data-sync)";

    private sealed class CellInfo
    {
        public string Tag = "";
        public string Html = "";
        public string Text = "";
    }

    private sealed class RawEntry
    {
        public string IssueDate = "";
        public string Title = "";
        public string Artist = "";
        public long? WeeklySales;
        public List<string> TitleWikiLinks = new List<string>();
        public List<string> ArtistWikiLinks = new List<string>();
    }

    private sealed class WorkAccum
    {
        public string Artist = "";
        public string Title = "";
        public HashSet<string> IssueDates = new HashSet<string>(StringComparer.Ordinal);
        public long? PeakSales;
        public string FirstDate = "";
        public HashSet<string> ArtistWikiLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> TitleWikiLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ArtistAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> TitleAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Dictionary<string, string> CanonicalArtists = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        { "utada hikaru", "Hikaru Utada" },
        { "yonezu kenshi", "Kenshi Yonezu" },
        { "mr. children", "Mr.Children" },
        { "mr children", "Mr.Children" },
        { "fujii kaze", "Fujii Kaze" },
        { "kaze fujii", "Fujii Kaze" },
        { "hoshino gen", "Gen Hoshino" },
        { "sheena ringo", "Ringo Sheena" },
        { "shiina ringo", "Ringo Sheena" },
        { "namie amuro", "Namie Amuro" },
        { "ayumi hamasaki", "Ayumi Hamasaki" },
        { "koda kumi", "Kumi Koda" },
        { "nakashima mika", "Mika Nakashima" },
        { "aiko", "Aiko" },
        { "exile", "EXILE" },
        { "b'z", "B'z" },
        { "smap", "SMAP" },
        { "arashi", "Arashi" },
        { "akb48", "AKB48" },
        { "ske48", "SKE48" },
        { "nmb48", "NMB48" },
        { "hkt48", "HKT48" },
        { "stu48", "STU48" },
        { "ngt48", "NGT48" },
        { "mrs. green apple", "Mrs. GREEN APPLE" },
        { "yoasobi", "YOASOBI" },
        { "bts", "BTS" },
        { "bangtan boys", "BTS" },
        { "twice", "TWICE" },
        { "seventeen", "SEVENTEEN" },
        { "stray kids", "Stray Kids" },
        { "blackpink", "BLACKPINK" },
        { "enhypen", "ENHYPEN" },
        { "tomorrow x together", "TOMORROW X TOGETHER" },
        { "le sserafim", "LE SSERAFIM" },
        { "newjeans", "NewJeans" },
        { "ive", "IVE" },
        { "aespa", "aespa" },
        { "nct 127", "NCT 127" },
        { "nct dream", "NCT DREAM" },
        { "red velvet", "Red Velvet" },
        { "shinee", "SHINee" },
        { "tvxq", "TVXQ" },
        { "tohoshinki", "TVXQ" },
        { "exo", "EXO" },
        { "bigbang", "BIGBANG" },
        { "boa", "BoA" },
        { "girls' generation", "Girls' Generation" },
        { "kara", "KARA" },
        { "sixtones", "SixTONES" },
        { "snow man", "Snow Man" },
        { "king & prince", "King & Prince" },
        { "jo1", "JO1" },
        { "ini", "INI" },
        { "be:first", "BE:FIRST" },
        { "niziu", "NiziU" },
        { "official hige dandism", "Official Hige Dandism" },
        { "glay", "GLAY" },
        { "trf", "TRF" },
        { "zard", "ZARD" },
        { "l'arc-en-ciel", "L'Arc-en-Ciel" },
        { "l'arc~en~ciel", "L'Arc-en-Ciel" },
        { "x japan", "X Japan" },
        { "sandaime j soul brothers", "Sandaime J Soul Brothers" },
        { "sandaime j soul brothers from exile tribe", "Sandaime J Soul Brothers" }
    };

    private static JavaScriptSerializer CreateSerializer()
    {
        return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };
    }

    private static string JsonEsc(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 4);
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 32) sb.AppendFormat("\\u{0:x4}", (int)c);
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string FoldFullWidth(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (ch == '\u3000') sb.Append(' ');
            else if (ch >= '\uFF01' && ch <= '\uFF5E') sb.Append((char)(ch - 0xFEE0));
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string CleanHtml(string html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        string t = html;
        t = Regex.Replace(t, @"<style\b[^>]*>[\s\S]*?</style>", " ", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"<script\b[^>]*>[\s\S]*?</script>", " ", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"<sup\b[^>]*>[\s\S]*?</sup>", "", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"<span\b[^>]*class=""[^""]*mw-editsection[^""]*""[^>]*>[\s\S]*?</span>", "", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"<br\s*/?>", " ", RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"<[^>]+>", "");
        t = WebUtility.HtmlDecode(t);
        t = t.Replace("\u200E", "").Replace("\u200F", "").Replace("\uFEFF", "").Replace("\u00A0", " ");
        t = Regex.Replace(t, @"\[[^\]]{1,10}\]", "");
        t = t.Replace("†", "").Replace("‡", "").Replace("*", "").Replace("※", "");
        t = Regex.Replace(t, @"\s+", " ").Trim();
        return FoldFullWidth(t);
    }

    private static string CleanTitle(string raw)
    {
        string s = (raw ?? "").Trim();
        s = Regex.Replace(s, @"\s*\([^)]*edition[^)]*\)\s*$", "", RegexOptions.IgnoreCase).Trim();
        s = s.Trim('"', '\'', '\u201C', '\u201D', '\u2018', '\u2019', ' ');
        if (s.Contains(" / "))
        {
            var parts = s.Split(new[] { " / " }, StringSplitOptions.None)
                .Select(p => p.Trim().Trim('"', '\'', '\u201C', '\u201D', ' '))
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToArray();
            if (parts.Length >= 2) s = string.Join(" / ", parts);
        }
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    private static string CleanArtist(string raw)
    {
        string s = (raw ?? "").Trim();
        s = s.Trim('"', '\'', ' ');
        s = Regex.Replace(s, @"\s+", " ").Trim();
        string mapped;
        if (CanonicalArtists.TryGetValue(s, out mapped)) return mapped;
        return s;
    }

    private static string NormKey(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        string k = FoldFullWidth(s).Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(k.Length);
        foreach (char ch in k)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        string r = sb.ToString().ToLowerInvariant();
        r = r.Replace("&", " and ");
        r = Regex.Replace(r, @"[^\p{L}\p{Nd}\s]", " ");
        r = Regex.Replace(r, @"\s+", " ").Trim();
        if (r.StartsWith("the ") && r.Length > 4) r = r.Substring(4);
        return r;
    }

    private static string StripJaDisambig(string jaTitle)
    {
        if (string.IsNullOrWhiteSpace(jaTitle)) return "";
        string s = FoldFullWidth(jaTitle).Trim();
        s = Regex.Replace(s, @"\s*\([^)]*(?:の)?(?:ミニ・?アルバム|ベスト・?アルバム|コンピレーション・?アルバム|ライブ・?アルバム|オリジナル・?アルバム|アルバム|デジタル・?シングル|シングル|楽曲|曲|EP|歌手|シンガーソングライター|シンガー|バンド|アイドルグループ|音楽グループ|音楽ユニット|ダンス&ボーカルグループ|グループ|ユニット|音楽家|ミュージシャン|アーティスト|アイドル|タレント|俳優|声優|ドラマー|ギタリスト|ラッパー|MC|DJ|作曲家|作詞家|プロデューサー|アニメ|映画|ドラマ|テレビドラマ|ゲーム|作品|シリーズ|小説|漫画)\s*\)\s*$", "");
        s = Regex.Replace(s, @"\s*\(\d{4}年[^)]*\)\s*$", "");
        s = s.Trim();
        return s;
    }

    private static List<string> ExtractWikiLinks(string cellHtml)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(cellHtml)) return list;
        string noSup = Regex.Replace(cellHtml, @"<sup\b[^>]*>[\s\S]*?</sup>", "", RegexOptions.IgnoreCase);
        foreach (Match m in Regex.Matches(noSup, @"<a\b[^>]*href=""/wiki/([^""#?]+)""[^>]*>", RegexOptions.IgnoreCase))
        {
            string tag = m.Value;
            if (tag.IndexOf("redlink=1", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (tag.IndexOf("class=\"new\"", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (tag.IndexOf("action=edit", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            string rawPath = m.Groups[1].Value;
            if (rawPath.StartsWith("File:", StringComparison.OrdinalIgnoreCase)
                || rawPath.StartsWith("Help:", StringComparison.OrdinalIgnoreCase)
                || rawPath.StartsWith("Special:", StringComparison.OrdinalIgnoreCase)
                || rawPath.StartsWith("Category:", StringComparison.OrdinalIgnoreCase)
                || rawPath.StartsWith("Template:", StringComparison.OrdinalIgnoreCase))
                continue;
            string decoded = Uri.UnescapeDataString(rawPath).Replace('_', ' ').Trim();
            if (!string.IsNullOrWhiteSpace(decoded) && !list.Contains(decoded, StringComparer.OrdinalIgnoreCase))
                list.Add(decoded);
        }
        return list;
    }

    private static List<List<CellInfo>> ExpandHtmlTable(string tableHtml)
    {
        var grid = new List<List<CellInfo>>();
        var rowMatches = Regex.Matches(tableHtml, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        int rowIdx = 0;
        foreach (Match rm in rowMatches)
        {
            while (grid.Count <= rowIdx) grid.Add(new List<CellInfo>());
            var curRow = grid[rowIdx];
            int colIdx = 0;
            var cellMatches = Regex.Matches(rm.Groups[1].Value, @"<(th|td)\b([^>]*)>([\s\S]*?)</\1>", RegexOptions.IgnoreCase);
            foreach (Match cm in cellMatches)
            {
                while (colIdx < curRow.Count && curRow[colIdx] != null) colIdx++;
                string attrs = cm.Groups[2].Value;
                string inner = cm.Groups[3].Value;
                int rs = 1, cs = 1;
                var rsM = Regex.Match(attrs, @"rowspan\s*=\s*[""']?(\d+)", RegexOptions.IgnoreCase);
                if (rsM.Success) rs = Math.Max(1, Math.Min(30, int.Parse(rsM.Groups[1].Value)));
                var csM = Regex.Match(attrs, @"colspan\s*=\s*[""']?(\d+)", RegexOptions.IgnoreCase);
                if (csM.Success) cs = Math.Max(1, Math.Min(12, int.Parse(csM.Groups[1].Value)));
                var cell = new CellInfo { Tag = cm.Groups[1].Value.ToLowerInvariant(), Html = inner, Text = CleanHtml(inner) };
                for (int r = 0; r < rs; r++)
                {
                    int tr = rowIdx + r;
                    while (grid.Count <= tr) grid.Add(new List<CellInfo>());
                    var tRow = grid[tr];
                    for (int c = 0; c < cs; c++)
                    {
                        int tc = colIdx + c;
                        while (tRow.Count <= tc) tRow.Add(null);
                        if (tRow[tc] == null) tRow[tc] = cell;
                    }
                }
                colIdx += cs;
            }
            rowIdx++;
        }
        return grid;
    }

    private static string ParseIssueDate(string text, int defaultYear)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        string s = Regex.Replace(text, @"\([^)]*\)", " ").Trim();
        s = Regex.Replace(s, @"[–—-]\s*\d+.*$", "").Trim();
        var m = Regex.Match(s, @"\b(January|February|March|April|May|June|July|August|September|October|November|December|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)\.?\s+(\d{1,2})(?:,?\s*(\d{4}))?\b", RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            var m2 = Regex.Match(s, @"\b(\d{1,2})\s+(January|February|March|April|May|June|July|August|September|October|November|December|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)\.?(?:,?\s*(\d{4}))?\b", RegexOptions.IgnoreCase);
            if (!m2.Success) return "";
            int yr2 = m2.Groups[3].Success ? int.Parse(m2.Groups[3].Value) : defaultYear;
            DateTime dt2;
            string mon2 = m2.Groups[2].Value.TrimEnd('.');
            if (mon2.Equals("Sept", StringComparison.OrdinalIgnoreCase)) mon2 = "Sep";
            string cand2 = m2.Groups[1].Value + " " + mon2 + " " + yr2;
            if (DateTime.TryParse(cand2, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt2))
                return dt2.ToString("yyyy-MM-dd");
            return "";
        }
        int yr = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : defaultYear;
        string mon = m.Groups[1].Value.TrimEnd('.');
        if (mon.Equals("Sept", StringComparison.OrdinalIgnoreCase)) mon = "Sep";
        string cand = mon + " " + m.Groups[2].Value + " " + yr;
        DateTime dt;
        if (DateTime.TryParse(cand, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
            return dt.ToString("yyyy-MM-dd");
        return "";
    }

    private static long? ParseSales(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string s = text.Trim();
        var m = Regex.Match(s, @"\b(\d{1,3}(?:,\d{3})+|\d{3,7})\b");
        if (!m.Success) return null;
        long val;
        if (!long.TryParse(m.Groups[1].Value.Replace(",", ""), NumberStyles.Integer, CultureInfo.InvariantCulture, out val))
            return null;
        if (val < 500 || val > 10000000) return null;
        return val;
    }

    private static string SelectTargetTableHtml(string html, bool isAlbum)
    {
        if (isAlbum)
        {
            // CRITICAL for 2018-2022 album pages: they have both Combined sales and Physical sales tables.
            // Parse ONLY the wikitable immediately following Physical_sales (before the next <h2>/<h3>).
            var physMatch = Regex.Match(html, @"(?:id=""Physical_sales""|<h3\b[^>]*>[\s\S]*?Physical\s+sales[\s\S]*?</h3>)", RegexOptions.IgnoreCase);
            if (physMatch.Success)
            {
                string after = html.Substring(physMatch.Index);
                var nextHeading = Regex.Match(after.Substring(Math.Min(after.Length, 20)), @"<h[23]\b", RegexOptions.IgnoreCase);
                string scope = nextHeading.Success ? after.Substring(0, 20 + nextHeading.Index) : after;
                var tblMatch = Regex.Match(scope, @"<table\b[^>]*class=""[^""]*wikitable[^""]*""[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase);
                if (tblMatch.Success)
                    return tblMatch.Groups[1].Value;
            }
        }

        var tables = Regex.Matches(html, @"<table\b[^>]*class=""[^""]*wikitable[^""]*""[^>]*>([\s\S]*?)</table>", RegexOptions.IgnoreCase);
        foreach (Match tm in tables)
        {
            string body = tm.Groups[1].Value;
            int trCount = Regex.Matches(body, @"<tr\b", RegexOptions.IgnoreCase).Count;
            if (trCount < 10) continue;
            var firstTr = Regex.Match(body, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
            if (!firstTr.Success) continue;
            string hdr = CleanHtml(firstTr.Groups[1].Value).ToLowerInvariant();
            bool hasIssue = hdr.Contains("issue") || hdr.Contains("date");
            bool hasWork = hdr.Contains("album") || hdr.Contains("song") || hdr.Contains("single") || hdr.Contains("title");
            if (hasIssue && hasWork)
                return body;
            // Fallback for headerless tables (e.g. Singles 1991 where row 0 is already "January 7 ...")
            if (!isAlbum && Regex.IsMatch(hdr, @"\b(?:january|february|march|april|may|june|july|august|september|october|november|december)\s+\d{1,2}\b"))
                return body;
        }
        return null;
    }

    private static List<RawEntry> ParsePageEntries(string html, int year, bool isAlbum)
    {
        var results = new List<RawEntry>();
        string tableBody = SelectTargetTableHtml(html, isAlbum);
        if (string.IsNullOrEmpty(tableBody)) return results;

        var grid = ExpandHtmlTable(tableBody);
        if (grid.Count < 2) return results;

        int dateCol = -1, workCol = -1, artistCol = -1, salesCol = -1;
        int headerRowIdx = -1;
        for (int r = 0; r < Math.Min(3, grid.Count); r++)
        {
            var row = grid[r];
            int d = -1, w = -1, a = -1, sa = -1;
            for (int c = 0; c < row.Count; c++)
            {
                if (row[c] == null) continue;
                string h = row[c].Text.ToLowerInvariant();
                if (d < 0 && (h.Contains("issue") || h.Contains("date"))) d = c;
                else if (w < 0 && (h.Contains("album") || h.Contains("song") || h.Contains("single") || h.Contains("title"))) w = c;
                else if (a < 0 && h.Contains("artist")) a = c;
                else if (sa < 0 && (h.Contains("sales") || h.Contains("copies"))) sa = c;
            }
            if (d >= 0 && w >= 0 && a >= 0)
            {
                dateCol = d; workCol = w; artistCol = a; salesCol = sa;
                headerRowIdx = r;
                break;
            }
        }
        if (headerRowIdx < 0)
        {
            // Headerless fallback (e.g. Singles 1991: col0=date, col1=title, col2=artist)
            if (grid[0].Count >= 3 && grid[0][0] != null && !string.IsNullOrEmpty(ParseIssueDate(grid[0][0].Text, year)))
            {
                dateCol = 0; workCol = 1; artistCol = 2; salesCol = -1;
                headerRowIdx = -1;
            }
            else
            {
                return results;
            }
        }

        for (int r = headerRowIdx + 1; r < grid.Count; r++)
        {
            var row = grid[r];
            if (row.Count <= Math.Max(dateCol, Math.Max(workCol, artistCol))) continue;
            var dateCell = row[dateCol];
            var workCell = row[workCol];
            var artistCell = row[artistCol];
            if (dateCell == null || workCell == null || artistCell == null) continue;

            string rawDate = dateCell.Text;
            string rawWork = workCell.Text;
            string rawArtist = artistCell.Text;
            if (string.IsNullOrWhiteSpace(rawWork) || string.IsNullOrWhiteSpace(rawArtist)) continue;
            if (Regex.IsMatch(rawWork, @"^(?:no\s+chart|no\s+issue|\(no\s+information\)|none|—|–|-|\?|\s*)$", RegexOptions.IgnoreCase)) continue;
            if (Regex.IsMatch(rawArtist, @"^(?:no\s+chart|no\s+issue|\(no\s+information\)|none|—|–|-|\?|\s*)$", RegexOptions.IgnoreCase)) continue;

            string issueDate = ParseIssueDate(rawDate, year);
            if (string.IsNullOrEmpty(issueDate)) continue;

            string title = CleanTitle(rawWork);
            string artist = CleanArtist(rawArtist);
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) continue;

            long? sales = null;
            if (salesCol >= 0 && salesCol < row.Count && row[salesCol] != null)
                sales = ParseSales(row[salesCol].Text);

            results.Add(new RawEntry
            {
                IssueDate = issueDate,
                Title = title,
                Artist = artist,
                WeeklySales = sales,
                TitleWikiLinks = ExtractWikiLinks(workCell.Html),
                ArtistWikiLinks = ExtractWikiLinks(artistCell.Html)
            });
        }
        return results;
    }

    private static async Task<string> FetchJsonWithRetryAsync(HttpClient http, string url)
    {
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            bool retry = false;
            try
            {
                using (var resp = await http.GetAsync(url))
                {
                    if (resp.StatusCode == (HttpStatusCode)429 || (int)resp.StatusCode >= 500)
                    {
                        retry = true;
                    }
                    else if (!resp.IsSuccessStatusCode)
                    {
                        return null;
                    }
                    else
                    {
                        return await resp.Content.ReadAsStringAsync();
                    }
                }
            }
            catch
            {
                if (attempt == 5) return null;
                retry = true;
            }
            if (retry && attempt < 5)
            {
                await Task.Delay(attempt * 2000);
            }
        }
        return null;
    }

    private static Dictionary<string, object> AsDict(object o)
    {
        return o as Dictionary<string, object>;
    }

    private static IList AsList(object o)
    {
        return o as IList;
    }

    private static string AsStr(Dictionary<string, object> d, string key)
    {
        object val;
        if (d != null && d.TryGetValue(key, out val) && val != null) return val.ToString();
        return null;
    }

    private static async Task<Dictionary<string, string>> FetchJaLangLinksAsync(HttpClient http, IEnumerable<string> enTitles)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unique = enTitles.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        const int chunkSize = 45;
        var chunks = new List<List<string>>();
        for (int i = 0; i < unique.Count; i += chunkSize)
            chunks.Add(unique.Skip(i).Take(chunkSize).ToList());

        var sem = new SemaphoreSlim(3, 3);
        var bag = new ConcurrentBag<KeyValuePair<string, string>>();
        int done = 0;

        var tasks = chunks.Select(chunk => Task.Run(async () =>
        {
            await sem.WaitAsync();
            try
            {
                await Task.Delay(120);
                string titlesParam = string.Join("|", chunk);
                string url = "https://en.wikipedia.org/w/api.php?action=query&titles="
                    + Uri.EscapeDataString(titlesParam)
                    + "&redirects=1&prop=langlinks&lllang=ja&lllimit=500&format=json&formatversion=2";
                string json = await FetchJsonWithRetryAsync(http, url);
                if (string.IsNullOrEmpty(json)) return;

                var ser = CreateSerializer();
                var root = AsDict(ser.DeserializeObject(json));
                object queryObj;
                if (root == null || !root.TryGetValue("query", out queryObj)) return;
                var query = AsDict(queryObj);
                if (query == null) return;

                var normMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                Action<string, string> addAlias = (fromTitle, toTitle) =>
                {
                    if (string.IsNullOrEmpty(fromTitle) || string.IsNullOrEmpty(toTitle)) return;
                    List<string> list;
                    if (!normMap.TryGetValue(toTitle, out list))
                    {
                        list = new List<string>();
                        normMap[toTitle] = list;
                    }
                    if (!list.Contains(fromTitle, StringComparer.OrdinalIgnoreCase))
                        list.Add(fromTitle);
                };

                object normObj;
                if (query.TryGetValue("normalized", out normObj) && AsList(normObj) != null)
                {
                    foreach (var item in AsList(normObj))
                    {
                        var nd = AsDict(item);
                        addAlias(AsStr(nd, "from"), AsStr(nd, "to"));
                    }
                }
                object redirObj;
                if (query.TryGetValue("redirects", out redirObj) && AsList(redirObj) != null)
                {
                    foreach (var item in AsList(redirObj))
                    {
                        var rd = AsDict(item);
                        addAlias(AsStr(rd, "from"), AsStr(rd, "to"));
                    }
                }

                object pagesObj;
                if (!query.TryGetValue("pages", out pagesObj) || AsList(pagesObj) == null) return;
                foreach (var pItem in AsList(pagesObj))
                {
                    var pd = AsDict(pItem);
                    if (pd == null) continue;
                    object llsObj;
                    if (!pd.TryGetValue("langlinks", out llsObj)) continue;
                    var lls = AsList(llsObj);
                    if (lls == null || lls.Count == 0) continue;
                    var ll0 = AsDict(lls[0]);
                    string jaTitle = AsStr(ll0, "title");
                    string cleanJa = StripJaDisambig(jaTitle);
                    if (string.IsNullOrWhiteSpace(cleanJa)) continue;

                    string pageTitle = AsStr(pd, "title");
                    if (string.IsNullOrWhiteSpace(pageTitle)) continue;
                    bag.Add(new KeyValuePair<string, string>(pageTitle, cleanJa));

                    var queue = new Queue<string>();
                    var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { pageTitle };
                    queue.Enqueue(pageTitle);
                    while (queue.Count > 0)
                    {
                        string cur = queue.Dequeue();
                        List<string> origins;
                        if (!normMap.TryGetValue(cur, out origins)) continue;
                        foreach (var orig in origins)
                        {
                            if (visited.Add(orig))
                            {
                                bag.Add(new KeyValuePair<string, string>(orig, cleanJa));
                                queue.Enqueue(orig);
                            }
                        }
                    }
                }
            }
            catch { }
            finally
            {
                sem.Release();
                int d = Interlocked.Increment(ref done);
                if (d % 20 == 0 || d == chunks.Count)
                    Console.WriteLine(string.Format("  JA langlink progress: {0}/{1}", d, chunks.Count));
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        foreach (var kv in bag)
        {
            if (!map.ContainsKey(kv.Key))
                map[kv.Key] = kv.Value;
        }
        return map;
    }

    private static List<WorkAccum> Aggregate(List<RawEntry> rawEntries, bool isAlbum)
    {
        var map = new Dictionary<string, WorkAccum>(StringComparer.Ordinal);
        foreach (var e in rawEntries)
        {
            string key = NormKey(e.Artist) + "::" + NormKey(e.Title);
            if (key.Length <= 2) continue;

            WorkAccum acc;
            if (!map.TryGetValue(key, out acc))
            {
                acc = new WorkAccum
                {
                    Artist = e.Artist,
                    Title = e.Title,
                    FirstDate = e.IssueDate
                };
                map[key] = acc;
            }
            else if (string.Compare(e.IssueDate, acc.FirstDate, StringComparison.Ordinal) < 0)
            {
                acc.FirstDate = e.IssueDate;
            }

            acc.IssueDates.Add(e.IssueDate);
            if (e.WeeklySales.HasValue && (!acc.PeakSales.HasValue || e.WeeklySales.Value > acc.PeakSales.Value))
                acc.PeakSales = e.WeeklySales.Value;
            foreach (var al in e.ArtistWikiLinks) acc.ArtistWikiLinks.Add(al);
            foreach (var tl in e.TitleWikiLinks) acc.TitleWikiLinks.Add(tl);

            if (!isAlbum && e.Title.Contains(" / "))
            {
                var sides = e.Title.Split(new[] { " / " }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim())
                    .Where(s => s.Length >= 2);
                foreach (var side in sides)
                    acc.TitleAliases.Add(side);
            }
        }

        return map.Values
            .OrderByDescending(x => x.FirstDate)
            .ThenByDescending(x => x.IssueDates.Count)
            .ToList();
    }

    private static void WriteJsonArray(StreamWriter sw, List<WorkAccum> items, Dictionary<string, string> jaMap)
    {
        sw.Write('[');
        bool first = true;
        foreach (var item in items)
        {
            if (!first) sw.Write(',');
            first = false;

            var artAliases = new HashSet<string>(item.ArtistAliases, StringComparer.OrdinalIgnoreCase);
            foreach (var link in item.ArtistWikiLinks)
            {
                string ja;
                if (jaMap.TryGetValue(link, out ja) && !string.IsNullOrWhiteSpace(ja) && !ja.Equals(item.Artist, StringComparison.OrdinalIgnoreCase))
                    artAliases.Add(ja);
            }

            var ttlAliases = new HashSet<string>(item.TitleAliases, StringComparer.OrdinalIgnoreCase);
            foreach (var link in item.TitleWikiLinks)
            {
                string ja;
                if (jaMap.TryGetValue(link, out ja) && !string.IsNullOrWhiteSpace(ja) && !ja.Equals(item.Title, StringComparison.OrdinalIgnoreCase))
                    ttlAliases.Add(ja);
            }

            sw.Write("{\"artist\":\""); sw.Write(JsonEsc(item.Artist)); sw.Write('"');
            if (artAliases.Count > 0)
            {
                sw.Write(",\"artistAliases\":[");
                bool af = true;
                foreach (var a in artAliases.OrderBy(x => x, StringComparer.Ordinal))
                {
                    if (!af) sw.Write(',');
                    af = false;
                    sw.Write('"'); sw.Write(JsonEsc(a)); sw.Write('"');
                }
                sw.Write(']');
            }
            sw.Write(",\"title\":\""); sw.Write(JsonEsc(item.Title)); sw.Write('"');
            if (ttlAliases.Count > 0)
            {
                sw.Write(",\"titleAliases\":[");
                bool tf = true;
                foreach (var t in ttlAliases.OrderBy(x => x, StringComparer.Ordinal))
                {
                    if (!tf) sw.Write(',');
                    tf = false;
                    sw.Write('"'); sw.Write(JsonEsc(t)); sw.Write('"');
                }
                sw.Write(']');
            }
            sw.Write(",\"weeks\":"); sw.Write(item.IssueDates.Count);
            if (item.PeakSales.HasValue)
            {
                sw.Write(",\"peakSales\":"); sw.Write(item.PeakSales.Value);
            }
            sw.Write(",\"firstDate\":\""); sw.Write(JsonEsc(item.FirstDate)); sw.Write("\"}");
        }
        sw.Write(']');
    }

    public static string Build(int albFrom, int sglFrom, int yearTo, string outPath)
    {
        return BuildAsync(albFrom, sglFrom, yearTo, outPath).GetAwaiter().GetResult();
    }

    private static async Task<string> BuildAsync(int albFrom, int sglFrom, int yearTo, string outPath)
    {
        ServicePointManager.DefaultConnectionLimit = 16;
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        using (var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) })
        {
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);

            var albEntries = new ConcurrentBag<RawEntry>();
            var sglEntries = new ConcurrentBag<RawEntry>();
            int albOkYears = 0, albFailYears = 0;
            int sglOkYears = 0, sglFailYears = 0;

            var sem = new SemaphoreSlim(3, 3);
            var jobs = new List<Tuple<bool, int>>();
            for (int y = albFrom; y <= yearTo; y++) jobs.Add(Tuple.Create(true, y));
            for (int y = sglFrom; y <= yearTo; y++) jobs.Add(Tuple.Create(false, y));

            Console.WriteLine(string.Format("Fetching {0} Wikipedia Oricon #1 pages ({1} albums, {2} singles)...",
                jobs.Count, yearTo - albFrom + 1, yearTo - sglFrom + 1));

            int done = 0;
            var tasks = jobs.Select(job => Task.Run(async () =>
            {
                bool isAlb = job.Item1;
                int yr = job.Item2;
                await sem.WaitAsync();
                try
                {
                    await Task.Delay(120);
                    string pageTitle = isAlb
                        ? "List_of_Oricon_number-one_albums_of_" + yr
                        : "List_of_Oricon_number-one_singles_of_" + yr;
                    string url = "https://en.wikipedia.org/w/api.php?action=parse&page="
                        + Uri.EscapeDataString(pageTitle)
                        + "&prop=text&format=json&redirects=1";
                    string json = await FetchJsonWithRetryAsync(http, url);
                    if (string.IsNullOrEmpty(json))
                    {
                        if (isAlb) Interlocked.Increment(ref albFailYears);
                        else Interlocked.Increment(ref sglFailYears);
                        return;
                    }

                    var ser = CreateSerializer();
                    var root = AsDict(ser.DeserializeObject(json));
                    if (root == null || root.ContainsKey("error"))
                    {
                        if (isAlb) Interlocked.Increment(ref albFailYears);
                        else Interlocked.Increment(ref sglFailYears);
                        return;
                    }

                    object parseObj, textObj, starObj;
                    if (!root.TryGetValue("parse", out parseObj)) return;
                    var parseDict = AsDict(parseObj);
                    if (parseDict == null || !parseDict.TryGetValue("text", out textObj)) return;
                    var textDict = AsDict(textObj);
                    if (textDict == null || !textDict.TryGetValue("*", out starObj) || starObj == null) return;

                    var rows = ParsePageEntries(starObj.ToString(), yr, isAlb);
                    if (rows.Count > 0)
                    {
                        if (isAlb)
                        {
                            Interlocked.Increment(ref albOkYears);
                            foreach (var r in rows) albEntries.Add(r);
                        }
                        else
                        {
                            Interlocked.Increment(ref sglOkYears);
                            foreach (var r in rows) sglEntries.Add(r);
                        }
                    }
                    else
                    {
                        if (isAlb) Interlocked.Increment(ref albFailYears);
                        else Interlocked.Increment(ref sglFailYears);
                        Console.WriteLine(string.Format("  [WARN] 0 rows parsed for {0} {1}", isAlb ? "ALB" : "SGL", yr));
                    }
                }
                catch (Exception ex)
                {
                    if (isAlb) Interlocked.Increment(ref albFailYears);
                    else Interlocked.Increment(ref sglFailYears);
                    Console.WriteLine(string.Format("  [ERR] {0} {1}: {2}", isAlb ? "ALB" : "SGL", yr, ex.Message));
                }
                finally
                {
                    sem.Release();
                    int d = Interlocked.Increment(ref done);
                    if (d % 20 == 0 || d == jobs.Count)
                        Console.WriteLine(string.Format("  Fetch progress: {0}/{1}", d, jobs.Count));
                }
            })).ToArray();

            await Task.WhenAll(tasks);

            var albums = Aggregate(albEntries.ToList(), isAlbum: true);
            var singles = Aggregate(sglEntries.ToList(), isAlbum: false);
            Console.WriteLine(string.Format("Aggregated: {0} albums ({1}y ok, {2}y miss), {3} singles ({4}y ok, {5}y miss)",
                albums.Count, albOkYears, albFailYears, singles.Count, sglOkYears, sglFailYears));

            var allLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in albums)
            {
                foreach (var l in a.ArtistWikiLinks) allLinks.Add(l);
                foreach (var l in a.TitleWikiLinks) allLinks.Add(l);
            }
            foreach (var s in singles)
            {
                foreach (var l in s.ArtistWikiLinks) allLinks.Add(l);
                foreach (var l in s.TitleWikiLinks) allLinks.Add(l);
            }

            Console.WriteLine(string.Format("Resolving Japanese langlinks for {0} unique Wikipedia titles...", allLinks.Count));
            var jaMap = await FetchJaLangLinksAsync(http, allLinks);
            Console.WriteLine(string.Format("Resolved {0} Japanese langlinks.", jaMap.Count));

            string dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            var utf8NoBom = new UTF8Encoding(false);
            using (var sw = new StreamWriter(outPath, false, utf8NoBom))
            {
                sw.Write("{\"albums\":");
                WriteJsonArray(sw, albums, jaMap);
                sw.Write(",\"singles\":");
                WriteJsonArray(sw, singles, jaMap);
                sw.Write('}');
            }

            return string.Format("Albums={0} ({1}y ok), Singles={2} ({3}y ok), JaLinks={4}",
                albums.Count, albOkYears, singles.Count, sglOkYears, jaMap.Count);
        }
    }
}
'@

Add-Type -TypeDefinition $csharp -Language CSharp -ReferencedAssemblies System.Net.Http, System.Web.Extensions
$summary = [OriconChartBuilder]::Build($AlbumYearFrom, $SingleYearFrom, $YearTo, $OutPath)
$kb = [Math]::Round((Get-Item $OutPath).Length / 1KB, 1)
Write-Host "Oricon sync complete: $summary, Output=$kb KB -> $OutPath"
