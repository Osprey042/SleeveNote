param(
    [string]$OutPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\melon_charts.json'),
    [int]$YearEndFrom = 1990,
    [int]$YearEndTo = 2025
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$zipPath = Join-Path $env:TEMP 'ex3exp_kpop_melon_dataset.zip'
if (-not (Test-Path $zipPath) -or (Get-Item $zipPath).Length -lt 10000000) {
    Write-Host "Downloading Melon Monthly Chart archive (2000-2023) from EX3exp/Kpop-lyric-datasets ..."
    $wc = New-Object System.Net.WebClient
    $wc.Headers.Add('User-Agent', 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/126.0.0.0 Safari/537.36')
    $wc.DownloadFile('https://github.com/EX3exp/Kpop-lyric-datasets/archive/refs/heads/main.zip', $zipPath)
    $wc.Dispose()
    Write-Host ("Downloaded {0:N2} MB -> {1}" -f ((Get-Item $zipPath).Length / 1MB), $zipPath)
} else {
    Write-Host ("Reusing cached Melon Monthly zip ({0:N2} MB): {1}" -f ((Get-Item $zipPath).Length / 1MB), $zipPath)
}

$csharp = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

public static class MelonChartBuilder
{
    private sealed class SongAccum
    {
        public string SongId = "";
        public string Artist = "";
        public string Track = "";
        public Dictionary<int, int> Monthly = new Dictionary<int, int>(); // ymIndex = year*12 + (month-1) -> best rank
        public Dictionary<int, int> YearEnd = new Dictionary<int, int>(); // year -> best rank
    }

    private static string CleanHtml(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string s = Regex.Replace(raw, @"<[^>]+>", " ");
        s = WebUtility.HtmlDecode(s).Replace('\u00A0', ' ');
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s;
    }

    private static string NormKey(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Normalize(NormalizationForm.FormC).ToLowerInvariant();
        s = Regex.Replace(s, @"\s*\([^)]*\)\s*", " ");
        s = Regex.Replace(s, @"[^\p{L}\p{Nd}]+", "");
        return s;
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

    private static string ExtractJsonString(string json, string prop)
    {
        var m = Regex.Match(json, "\"" + prop + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
        if (!m.Success) return "";
        return Regex.Unescape(m.Groups[1].Value).Trim();
    }

    private static int ExtractJsonInt(string json, string prop)
    {
        var m = Regex.Match(json, "\"" + prop + "\"\\s*:\\s*(\\d+)");
        if (!m.Success) return 0;
        int v;
        return int.TryParse(m.Groups[1].Value, out v) ? v : 0;
    }

    public static string Build(string zipPath, int yeFrom, int yeTo, string outPath)
    {
        var bySongId = new Dictionary<string, SongAccum>(StringComparer.Ordinal);
        var byNormKey = new Dictionary<string, SongAccum>(StringComparer.Ordinal);

        Func<string, string, string, SongAccum> getOrAdd = (songId, artist, track) =>
        {
            SongAccum acc = null;
            if (!string.IsNullOrWhiteSpace(songId))
                bySongId.TryGetValue(songId, out acc);

            string nk = NormKey(artist) + "::" + NormKey(track);
            if (acc == null && nk.Length > 2)
                byNormKey.TryGetValue(nk, out acc);

            if (acc == null)
            {
                acc = new SongAccum { SongId = songId ?? "", Artist = artist ?? "", Track = track ?? "" };
            }
            else
            {
                if (string.IsNullOrWhiteSpace(acc.SongId) && !string.IsNullOrWhiteSpace(songId))
                    acc.SongId = songId;
                if (!string.IsNullOrWhiteSpace(artist) && artist.Length > acc.Artist.Length && artist.Contains("("))
                    acc.Artist = artist; // Prefer bilingual "TWS (투어스)" display when available
            }

            if (!string.IsNullOrWhiteSpace(acc.SongId)) bySongId[acc.SongId] = acc;
            if (nk.Length > 2) byNormKey[nk] = acc;
            return acc;
        };

        // 1. Parse Melon Monthly Chart (2000-2023) directly from ZipArchive
        int monthlyEntries = 0;
        using (var zip = ZipFile.OpenRead(zipPath))
        {
            foreach (var entry in zip.Entries)
            {
                if (!entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.FullName.IndexOf("/melon/monthly-chart/", StringComparison.OrdinalIgnoreCase) < 0) continue;

                string text;
                using (var sr = new StreamReader(entry.Open(), Encoding.UTF8))
                {
                    // Read only the metadata header (lyrics appear at the bottom, first 1200 chars suffice)
                    char[] buf = new char[1600];
                    int read = sr.Read(buf, 0, buf.Length);
                    text = new string(buf, 0, read);
                }

                int year = ExtractJsonInt(text, "year");
                int month = ExtractJsonInt(text, "month");
                int rank = ExtractJsonInt(text, "rank");
                if (year < 1990 || year > 2030 || month < 1 || month > 12 || rank < 1 || rank > 100) continue;

                string songId = ExtractJsonString(text, "song_id");
                string songName = ExtractJsonString(text, "song_name");
                string artist = ExtractJsonString(text, "artist");
                if (string.IsNullOrWhiteSpace(songName) || string.IsNullOrWhiteSpace(artist)) continue;

                var acc = getOrAdd(songId, artist, songName);
                int ym = year * 12 + (month - 1);
                int prev;
                if (!acc.Monthly.TryGetValue(ym, out prev) || rank < prev)
                    acc.Monthly[ym] = rank;
                monthlyEntries++;
            }
        }

        // 2. Fetch Official Melon Yearly Top 100 (KPOP domestic chart, 1990..2025) + Current Month
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(18) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/126.0.0.0 Safari/537.36");

        var yeResults = new ConcurrentBag<Tuple<int, string>>();
        var sem = new SemaphoreSlim(6, 6);
        var tasks = new List<Task>();
        for (int yr = yeFrom; yr <= yeTo; yr++)
        {
            int y = yr;
            tasks.Add(Task.Run(async () =>
            {
                await sem.WaitAsync();
                try
                {
                    string url = "https://www.melon.com/chart/age/list.htm?idx=1&chartType=YE&chartGenre=KPOP&chartDate=" + y + "&moved=Y";
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        bool ok = false;
                        try
                        {
                            var html = await http.GetStringAsync(url);
                            if (!string.IsNullOrEmpty(html) && html.Contains("lst50"))
                            {
                                yeResults.Add(Tuple.Create(y, html));
                                ok = true;
                            }
                        }
                        catch { }
                        if (ok) break;
                        await Task.Delay(400 * (attempt + 1));
                    }
                }
                finally { sem.Release(); }
            }));
        }
        Task.WaitAll(tasks.ToArray());

        int yeRows = 0;
        int yeYearsOk = 0;
        foreach (var item in yeResults.OrderBy(x => x.Item1))
        {
            int y = item.Item1;
            var trs = Regex.Matches(item.Item2, @"<tr\b[^>]*class=""lst(?:50|100)""[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
            if (trs.Count == 0) continue;
            yeYearsOk++;
            foreach (Match tr in trs)
            {
                string row = tr.Groups[1].Value;
                var rm = Regex.Match(row, @"<span\s+class=""rank[^""]*""[^>]*>(\d{1,3})</span>", RegexOptions.IgnoreCase);
                int rank;
                if (!rm.Success || !int.TryParse(rm.Groups[1].Value, out rank) || rank < 1 || rank > 100) continue;

                string songId = "";
                var sm = Regex.Match(row, @"(?:playSong\('[^']*',\s*'?(\d+)'?\)|goSongDetail\('?(\d+)'?\))", RegexOptions.IgnoreCase);
                if (sm.Success) songId = !string.IsNullOrEmpty(sm.Groups[1].Value) ? sm.Groups[1].Value : sm.Groups[2].Value;

                var tm = Regex.Match(row, @"ellipsis\s+rank01""[^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);
                var am = Regex.Match(row, @"ellipsis\s+rank02""[^>]*>([\s\S]*?)<span\s+class=""checkEllipsis""", RegexOptions.IgnoreCase);
                if (!am.Success) am = Regex.Match(row, @"ellipsis\s+rank02""[^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);
                string title = CleanHtml(tm.Success ? tm.Groups[1].Value : "");
                string artist = CleanHtml(am.Success ? am.Groups[1].Value : "");
                // Remove leading badge text like "19금" or "TITLE"
                title = Regex.Replace(title, @"^(?:19금|TITLE)\s+", "", RegexOptions.IgnoreCase).Trim();
                if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) continue;

                var acc = getOrAdd(songId, artist, title);
                int prev;
                if (!acc.YearEnd.TryGetValue(y, out prev) || rank < prev)
                    acc.YearEnd[y] = rank;
                yeRows++;
            }
        }

        // Also fetch current Melon Monthly Top 100
        try
        {
            var curMoHtml = http.GetStringAsync("https://www.melon.com/chart/month/index.htm").GetAwaiter().GetResult();
            var dm = Regex.Match(curMoHtml, @"<span\s+class=""year"">(\d{4})\.(\d{2})</span>", RegexOptions.IgnoreCase);
            if (dm.Success)
            {
                int cy = int.Parse(dm.Groups[1].Value);
                int cm = int.Parse(dm.Groups[2].Value);
                int ym = cy * 12 + (cm - 1);
                var trs = Regex.Matches(curMoHtml, @"<tr\b[^>]*class=""lst(?:50|100)""[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
                foreach (Match tr in trs)
                {
                    string row = tr.Groups[1].Value;
                    var rm = Regex.Match(row, @"<span\s+class=""rank[^""]*""[^>]*>(\d{1,3})</span>", RegexOptions.IgnoreCase);
                    int rank;
                    if (!rm.Success || !int.TryParse(rm.Groups[1].Value, out rank) || rank < 1 || rank > 100) continue;
                    string songId = "";
                    var sm = Regex.Match(row, @"(?:playSong\('[^']*',\s*'?(\d+)'?\)|goSongDetail\('?(\d+)'?\))", RegexOptions.IgnoreCase);
                    if (sm.Success) songId = !string.IsNullOrEmpty(sm.Groups[1].Value) ? sm.Groups[1].Value : sm.Groups[2].Value;
                    var tm = Regex.Match(row, @"ellipsis\s+rank01""[^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);
                    var am = Regex.Match(row, @"ellipsis\s+rank02""[^>]*>([\s\S]*?)<span\s+class=""checkEllipsis""", RegexOptions.IgnoreCase);
                    string title = Regex.Replace(CleanHtml(tm.Success ? tm.Groups[1].Value : ""), @"^(?:19금|TITLE)\s+", "", RegexOptions.IgnoreCase).Trim();
                    string artist = CleanHtml(am.Success ? am.Groups[1].Value : "");
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) continue;
                    var acc = getOrAdd(songId, artist, title);
                    int prev;
                    if (!acc.Monthly.TryGetValue(ym, out prev) || rank < prev)
                        acc.Monthly[ym] = rank;
                }
            }
        }
        catch { }

        http.Dispose();

        // Deduplicate all SongAccum objects
        var unique = new HashSet<SongAccum>();
        foreach (var v in bySongId.Values) unique.Add(v);
        foreach (var v in byNormKey.Values) unique.Add(v);

        var sorted = unique
            .Where(s => s.Monthly.Count > 0 || s.YearEnd.Count > 0)
            .OrderByDescending(s => s.Monthly.Count)
            .ThenByDescending(s => s.YearEnd.Count)
            .ToList();

        string dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

        var utf8NoBom = new UTF8Encoding(false);
        using (var sw = new StreamWriter(outPath, false, utf8NoBom))
        {
            sw.Write('[');
            bool first = true;
            foreach (var s in sorted)
            {
                if (!first) sw.Write(',');
                first = false;

                sw.Write("{\"a\":\""); sw.Write(JsonEsc(s.Artist));
                sw.Write("\",\"t\":\""); sw.Write(JsonEsc(s.Track));
                sw.Write('"');
                if (!string.IsNullOrWhiteSpace(s.SongId))
                {
                    sw.Write(",\"id\":\""); sw.Write(JsonEsc(s.SongId)); sw.Write('"');
                }

                if (s.Monthly.Count > 0)
                {
                    var pts = s.Monthly.OrderBy(kv => kv.Key).ToList();
                    int firstYm = pts[0].Key;
                    int lastYm = pts[pts.Count - 1].Key;
                    int peak = pts.Min(kv => kv.Value);
                    int debutRank = pts[0].Value;
                    int n1 = pts.Count(kv => kv.Value == 1);
                    int t10 = pts.Count(kv => kv.Value <= 10);

                    string debutStr = string.Format("{0:D4}-{1:D2}", firstYm / 12, (firstYm % 12) + 1);
                    string lastStr = string.Format("{0:D4}-{1:D2}", lastYm / 12, (lastYm % 12) + 1);

                    sw.Write(",\"p\":"); sw.Write(peak);
                    sw.Write(",\"d\":"); sw.Write(debutRank);
                    sw.Write(",\"s\":\""); sw.Write(debutStr); sw.Write('"');
                    sw.Write(",\"e\":\""); sw.Write(lastStr); sw.Write('"');
                    sw.Write(",\"m\":"); sw.Write(pts.Count);
                    sw.Write(",\"n1\":"); sw.Write(n1);
                    sw.Write(",\"t10\":"); sw.Write(t10);
                    sw.Write(",\"pt\":[");
                    for (int i = 0; i < pts.Count; i++)
                    {
                        if (i > 0) sw.Write(',');
                        sw.Write(pts[i].Key - firstYm);
                        sw.Write(',');
                        sw.Write(pts[i].Value);
                    }
                    sw.Write(']');
                }

                if (s.YearEnd.Count > 0)
                {
                    sw.Write(",\"ye\":[");
                    bool yFirst = true;
                    foreach (var ykv in s.YearEnd.OrderBy(x => x.Key))
                    {
                        if (!yFirst) sw.Write(',');
                        yFirst = false;
                        sw.Write("{\"year\":"); sw.Write(ykv.Key);
                        sw.Write(",\"rank\":"); sw.Write(ykv.Value);
                        sw.Write('}');
                    }
                    sw.Write(']');
                }

                sw.Write('}');
            }
            sw.Write(']');
        }

        return string.Format("Songs={0}, MonthlyRows={1}, YearEndYears={2}, YearEndRows={3}",
            sorted.Count, monthlyEntries, yeYearsOk, yeRows);
    }
}
'@

Add-Type -TypeDefinition $csharp -Language CSharp -ReferencedAssemblies System.Net.Http, System.IO.Compression, System.IO.Compression.FileSystem
$summary = [MelonChartBuilder]::Build($zipPath, $YearEndFrom, $YearEndTo, $OutPath)
$outMB = [Math]::Round((Get-Item $OutPath).Length / 1MB, 2)
Write-Host "Melon sync complete: $summary, Output=$outMB MB -> $OutPath"
