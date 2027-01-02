param(
    [string]$OutPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\melon_charts.json'),
    [string]$CacheDir = (Join-Path $env:TEMP 'sleevenote_melon_weekly_cache'),
    [int]$YearEndFrom = 1990,
    [int]$YearEndTo = 2026,
    [switch]$Incremental,
    [switch]$ForceRefresh
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$zipPath = Join-Path $env:TEMP 'ex3exp_kpop_melon_dataset.zip'
if (-not (Test-Path $zipPath) -or (Get-Item $zipPath).Length -lt 10000000) {
    Write-Host "Downloading Melon Monthly Chart archive (2000-2023) for pre-2008 fallback ..."
    $wc = New-Object System.Net.WebClient
    $wc.Headers.Add('User-Agent', 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36')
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
    private sealed class ChartRow
    {
        public int Rank;
        public string SongId = "";
        public string Artist = "";
        public string Title = "";
    }

    private sealed class WeekJob
    {
        public DateTime Start;
        public DateTime End;
        public string PrimaryClassCd = "GN0000";
        public bool RefreshCache;
    }

    private sealed class SongAccum
    {
        public string SongId = "";
        public string Artist = "";
        public string Track = "";
        public Dictionary<DateTime, int> Weekly = new Dictionary<DateTime, int>(); // weekStartDate -> best rank
        public Dictionary<int, int> Monthly = new Dictionary<int, int>(); // ymIndex = year*12 + (month-1) -> best rank
        public Dictionary<int, int> YearEnd = new Dictionary<int, int>(); // year -> best rank
    }

    private static readonly DateTime FirstWeeklyStart = new DateTime(2008, 7, 27);   // Sun-Sat (DP0000)
    private static readonly DateTime LastSunWeeklyStart = new DateTime(2012, 8, 5);  // Sun-Sat (2012-08-05 ~ 2012-08-11)
    private static readonly DateTime FirstMonWeeklyStart = new DateTime(2012, 8, 13); // Mon-Sun (DP0000)
    private static readonly DateTime FirstGn0000Start = new DateTime(2016, 2, 15);    // Mon-Sun (GN0000)
    private static readonly int WeeklyCutoffYm = 2008 * 12 + 6; // 2008-07 (0-indexed month 6)

    private static string CleanHtml(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        string s = Regex.Replace(raw, @"<[^>]+>", " ");
        s = WebUtility.HtmlDecode(s).Replace('\u00A0', ' ');
        s = Regex.Replace(s, @"\s+", " ").Trim();
        s = Regex.Replace(s, @"\s+,\s+", ", ");
        return s;
    }

    private static string SanitizeTsvField(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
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
        try { return Regex.Unescape(m.Groups[1].Value).Trim(); }
        catch { return m.Groups[1].Value.Trim(); }
    }

    private static int ExtractJsonInt(string json, string prop)
    {
        var m = Regex.Match(json, "\"" + prop + "\"\\s*:\\s*(\\d+)");
        if (!m.Success) return 0;
        int v;
        return int.TryParse(m.Groups[1].Value, out v) ? v : 0;
    }

    private static List<ChartRow> ParseMelonRows(string html)
    {
        var rows = new List<ChartRow>(100);
        if (string.IsNullOrEmpty(html)) return rows;
        var trs = Regex.Matches(html, @"<tr\b([^>]*)class=""[^""]*\blst(?:50|100)\b[^""]*""([^>]*)>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        foreach (Match tr in trs)
        {
            string attrs = tr.Groups[1].Value + " " + tr.Groups[2].Value;
            string body = tr.Groups[3].Value;

            var rm = Regex.Match(body, @"<span\s+class=""rank[^""]*""[^>]*>\s*(\d{1,3})\s*</span>", RegexOptions.IgnoreCase);
            int rank;
            if (!rm.Success || !int.TryParse(rm.Groups[1].Value, out rank) || rank < 1 || rank > 100) continue;

            string songId = "";
            var dm = Regex.Match(attrs, @"data-song-no=""(\d+)""", RegexOptions.IgnoreCase);
            if (dm.Success) songId = dm.Groups[1].Value;
            if (string.IsNullOrEmpty(songId))
            {
                var sm = Regex.Match(body, @"(?:playSong\('[^']*',\s*'?(\d+)'?\)|goSongDetail\('?(\d+)'?\))", RegexOptions.IgnoreCase);
                if (sm.Success) songId = !string.IsNullOrEmpty(sm.Groups[1].Value) ? sm.Groups[1].Value : sm.Groups[2].Value;
            }

            var tm = Regex.Match(body, @"ellipsis\s+rank01""[^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);
            var am = Regex.Match(body, @"ellipsis\s+rank02""[^>]*>([\s\S]*?)<span\s+class=""checkEllipsis""", RegexOptions.IgnoreCase);
            if (!am.Success) am = Regex.Match(body, @"ellipsis\s+rank02""[^>]*>([\s\S]*?)</div>", RegexOptions.IgnoreCase);

            string title = CleanHtml(tm.Success ? tm.Groups[1].Value : "");
            string artist = CleanHtml(am.Success ? am.Groups[1].Value : "");
            title = Regex.Replace(title, @"^(?:19금|TITLE|HOT|HOLD)\s+", "", RegexOptions.IgnoreCase).Trim();

            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) continue;
            if (title.IndexOf('<') >= 0 || title.IndexOf('>') >= 0 || artist.IndexOf('<') >= 0 || artist.IndexOf('>') >= 0) continue;

            rows.Add(new ChartRow { Rank = rank, SongId = songId, Artist = artist, Title = title });
        }
        return rows;
    }

    private static List<ChartRow> LoadTsvCache(string path)
    {
        var list = new List<ChartRow>(100);
        if (!File.Exists(path)) return list;
        try
        {
            foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('\t');
                if (parts.Length < 4) continue;
                int rank;
                if (!int.TryParse(parts[0], out rank) || rank < 1 || rank > 100) continue;
                string songId = parts[1].Trim();
                string artist = parts[2].Trim();
                string title = parts[3].Trim();
                if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title)) continue;
                list.Add(new ChartRow { Rank = rank, SongId = songId, Artist = artist, Title = title });
            }
        }
        catch { return new List<ChartRow>(); }
        return list;
    }

    private static void SaveTsvCache(string path, List<ChartRow> rows)
    {
        string tmp = path + ".tmp";
        using (var sw = new StreamWriter(tmp, false, new UTF8Encoding(false)))
        {
            foreach (var r in rows)
            {
                sw.Write(r.Rank);
                sw.Write('\t');
                sw.Write(SanitizeTsvField(r.SongId));
                sw.Write('\t');
                sw.Write(SanitizeTsvField(r.Artist));
                sw.Write('\t');
                sw.Write(SanitizeTsvField(r.Title));
                sw.Write('\n');
            }
        }
        if (File.Exists(path)) File.Delete(path);
        File.Move(tmp, path);
    }

    private static List<int> DownsampleWeeklyIndices(List<KeyValuePair<DateTime, int>> rows, int maxPoints)
    {
        if (rows.Count <= maxPoints)
            return Enumerable.Range(0, rows.Count).ToList();

        var selected = new SortedSet<int>();
        for (int i = 0; i < Math.Min(16, rows.Count); i++) selected.Add(i);
        for (int i = Math.Max(0, rows.Count - 10); i < rows.Count; i++) selected.Add(i);

        int peak = rows.Min(x => x.Value);
        int firstPeak = rows.FindIndex(x => x.Value == peak);
        if (firstPeak >= 0) selected.Add(firstPeak);

        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Value == 1 && selected.Count < maxPoints - 8) selected.Add(i);
            if (i > 0 && (rows[i].Key - rows[i - 1].Key).TotalDays > 16)
            {
                selected.Add(i - 1);
                selected.Add(i);
            }
        }

        int budget = maxPoints - selected.Count;
        if (budget > 0)
        {
            var cands = new List<int>();
            for (int i = 1; i < rows.Count - 1; i++)
                if (!selected.Contains(i)) cands.Add(i);

            if (cands.Count <= budget)
            {
                foreach (var c in cands) selected.Add(c);
            }
            else
            {
                double step = (double)(cands.Count - 1) / Math.Max(1, budget - 1);
                for (int k = 0; k < budget; k++)
                {
                    int ci = (int)Math.Round(k * step);
                    if (ci >= 0 && ci < cands.Count) selected.Add(cands[ci]);
                }
            }
        }

        return selected.ToList();
    }

    public static string Build(string zipPath, string cacheDir, int yeFrom, int yeTo, bool incremental, bool forceRefresh, string outPath)
    {
        ServicePointManager.DefaultConnectionLimit = 16;
        if (!Directory.Exists(cacheDir)) Directory.CreateDirectory(cacheDir);

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "ko-KR,ko;q=0.9,en-US;q=0.8");

        // 0. Detect latest official weekly chart range from live /chart/week/index.htm
        DateTime latestStart;
        DateTime today = DateTime.Today;
        int daysSinceMon = ((int)today.DayOfWeek + 6) % 7;
        DateTime fallbackStart = today.AddDays(-daysSinceMon - 7); // last completed Mon-Sun
        latestStart = fallbackStart;
        try
        {
            string curHtml = http.GetStringAsync("https://www.melon.com/chart/week/index.htm").GetAwaiter().GetResult();
            var dm = Regex.Match(curHtml, @"<span\s+class=""yyyymmdd"">\s*(\d{4})\.(\d{2})\.(\d{2})\s*~\s*(\d{4})\.(\d{2})\.(\d{2})\s*</span>", RegexOptions.IgnoreCase);
            if (dm.Success)
            {
                latestStart = new DateTime(int.Parse(dm.Groups[1].Value), int.Parse(dm.Groups[2].Value), int.Parse(dm.Groups[3].Value));
                Console.WriteLine(string.Format("Detected latest Melon weekly chart: {0:yyyy-MM-dd} ~ {1:yyyy-MM-dd}",
                    latestStart, latestStart.AddDays(6)));
            }
            else
            {
                Console.WriteLine(string.Format("Could not parse latest week header; using fallback {0:yyyy-MM-dd}", latestStart));
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(string.Format("Warning: latest week detect failed ({0}); using fallback {1:yyyy-MM-dd}", ex.Message, latestStart));
        }

        // 1. Build weekly schedule (Sun-Sat 2008-07-27..2012-08-05, Mon-Sun 2012-08-13..latestStart)
        var jobs = new List<WeekJob>();
        for (DateTime d = FirstWeeklyStart; d <= LastSunWeeklyStart; d = d.AddDays(7))
        {
            jobs.Add(new WeekJob { Start = d, End = d.AddDays(6), PrimaryClassCd = "DP0000" });
        }
        for (DateTime d = FirstMonWeeklyStart; d <= latestStart; d = d.AddDays(7))
        {
            jobs.Add(new WeekJob
            {
                Start = d,
                End = d.AddDays(6),
                PrimaryClassCd = d >= FirstGn0000Start ? "GN0000" : "DP0000"
            });
        }
        for (int i = 0; i < jobs.Count; i++)
        {
            jobs[i].RefreshCache = forceRefresh || (incremental && i >= jobs.Count - 2);
        }

        Console.WriteLine(string.Format("Scheduled {0} weekly charts ({1:yyyy-MM-dd} ~ {2:yyyy-MM-dd}) | cache={3}",
            jobs.Count, jobs[0].Start, jobs[jobs.Count - 1].End, cacheDir));

        // 2. Fetch or load weekly charts with concurrency 5, jittered throttle 220-320ms, exponential backoff
        var weekResults = new ConcurrentDictionary<DateTime, List<ChartRow>>();
        var sem = new SemaphoreSlim(5, 5);
        int doneCount = 0;
        int cacheHits = 0;
        int fetchedCount = 0;
        int failedCount = 0;
        int totalJobs = jobs.Count;
        var rngLock = new object();
        var rng = new Random(20270102);

        Func<int> nextJitterMs = () =>
        {
            lock (rngLock) { return rng.Next(220, 321); }
        };

        var tasks = jobs.Select(job => Task.Run(async () =>
        {
            string cacheFile = Path.Combine(cacheDir, string.Format("{0:yyyyMMdd}_{1:yyyyMMdd}.tsv", job.Start, job.End));
            if (!job.RefreshCache && File.Exists(cacheFile))
            {
                var cached = LoadTsvCache(cacheFile);
                if (cached.Count >= 50)
                {
                    weekResults[job.Start] = cached;
                    Interlocked.Increment(ref cacheHits);
                    int c = Interlocked.Increment(ref doneCount);
                    if (c % 100 == 0 || c == totalJobs)
                        Console.WriteLine(string.Format("  Progress: {0}/{1} (cache={2}, fetched={3}, failed={4})", c, totalJobs, cacheHits, fetchedCount, failedCount));
                    return;
                }
            }

            await sem.WaitAsync();
            try
            {
                string sDay = job.Start.ToString("yyyyMMdd");
                string eDay = job.End.ToString("yyyyMMdd");
                List<ChartRow> parsed = null;
                string[] classTryOrder = job.PrimaryClassCd == "GN0000" ? new[] { "GN0000", "DP0000" } : new[] { "DP0000" };

                foreach (var cls in classTryOrder)
                {
                    string url = "https://www.melon.com/chart/week/index.htm?classCd=" + cls + "&moved=Y&startDay=" + sDay + "&endDay=" + eDay;
                    for (int attempt = 0; attempt < 4; attempt++)
                    {
                        try
                        {
                            await Task.Delay(nextJitterMs());
                            var html = await http.GetStringAsync(url);
                            var rows = ParseMelonRows(html);
                            if (rows.Count >= 50)
                            {
                                parsed = rows;
                                break;
                            }
                            if (attempt >= 1 && rows.Count > 0 && cls == classTryOrder[classTryOrder.Length - 1])
                            {
                                parsed = rows;
                                break;
                            }
                        }
                        catch
                        {
                            // Retry with exponential backoff
                        }
                        await Task.Delay(500 * (1 << attempt));
                    }
                    if (parsed != null && parsed.Count >= 50) break;
                }

                if (parsed != null && parsed.Count > 0)
                {
                    weekResults[job.Start] = parsed;
                    if (parsed.Count >= 50) SaveTsvCache(cacheFile, parsed);
                    Interlocked.Increment(ref fetchedCount);
                }
                else
                {
                    Interlocked.Increment(ref failedCount);
                    Console.WriteLine(string.Format("  WARN: No chart rows for {0}~{1}", sDay, eDay));
                }
            }
            finally
            {
                sem.Release();
                int c = Interlocked.Increment(ref doneCount);
                if (c % 100 == 0 || c == totalJobs)
                    Console.WriteLine(string.Format("  Progress: {0}/{1} (cache={2}, fetched={3}, failed={4})", c, totalJobs, cacheHits, fetchedCount, failedCount));
            }
        })).ToArray();
        Task.WaitAll(tasks);

        // 3. Aggregate songs: Weekly first, Monthly fallback for pre-2008, Year-End 1990..YearEndTo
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

        int weeklyRowTotal = 0;
        int weeksOk = 0;
        DateTime minWeekOk = DateTime.MaxValue;
        DateTime maxWeekOk = DateTime.MinValue;
        foreach (var kv in weekResults.OrderBy(x => x.Key))
        {
            weeksOk++;
            if (kv.Key < minWeekOk) minWeekOk = kv.Key;
            if (kv.Key > maxWeekOk) maxWeekOk = kv.Key;
            foreach (var r in kv.Value)
            {
                var acc = getOrAdd(r.SongId, r.Artist, r.Title);
                int prev;
                if (!acc.Weekly.TryGetValue(kv.Key, out prev) || r.Rank < prev)
                    acc.Weekly[kv.Key] = r.Rank;
                weeklyRowTotal++;
            }
        }

        // Monthly archive (2000-2023) strictly as fallback for pre-2008 / un-covered classic songs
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

        // 4. Official Melon Yearly Top 100 (KPOP domestic chart, yeFrom..yeTo)
        var yeResults = new ConcurrentBag<Tuple<int, string>>();
        var yeSem = new SemaphoreSlim(6, 6);
        var yeTasks = new List<Task>();
        for (int yr = yeFrom; yr <= yeTo; yr++)
        {
            int y = yr;
            yeTasks.Add(Task.Run(async () =>
            {
                await yeSem.WaitAsync();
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
                finally { yeSem.Release(); }
            }));
        }
        Task.WaitAll(yeTasks.ToArray());
        http.Dispose();

        int yeRows = 0;
        int yeYearsOk = 0;
        foreach (var item in yeResults.OrderBy(x => x.Item1))
        {
            int y = item.Item1;
            var rows = ParseMelonRows(item.Item2);
            if (rows.Count == 0) continue;
            yeYearsOk++;
            foreach (var r in rows)
            {
                var acc = getOrAdd(r.SongId, r.Artist, r.Title);
                int prev;
                if (!acc.YearEnd.TryGetValue(y, out prev) || r.Rank < prev)
                    acc.YearEnd[y] = r.Rank;
                yeRows++;
            }
        }

        // 5. Deduplicate & write compact JSON
        var unique = new HashSet<SongAccum>();
        foreach (var v in bySongId.Values) unique.Add(v);
        foreach (var v in byNormKey.Values) unique.Add(v);

        var sorted = unique
            .Where(s => s.Weekly.Count > 0 || s.Monthly.Count > 0 || s.YearEnd.Count > 0)
            .OrderByDescending(s => s.Weekly.Count)
            .ThenByDescending(s => s.Monthly.Count)
            .ThenByDescending(s => s.YearEnd.Count)
            .ToList();

        string dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

        int weeklySongs = 0;
        int monthlyFallbackSongs = 0;
        int yeOnlySongs = 0;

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

                bool hasPreWeeklyMonthlyRun = s.Monthly.Count > 0 && s.Monthly.Keys.Min() < WeeklyCutoffYm;
                bool weeklyTruncatesPeak = hasPreWeeklyMonthlyRun && s.Weekly.Count > 0
                    && s.Monthly.Values.Min() < s.Weekly.Values.Min();
                bool useWeekly = s.Weekly.Count > 0 && !weeklyTruncatesPeak && !(hasPreWeeklyMonthlyRun && s.Monthly.Count >= 2 && s.Weekly.Count < 2);

                if (useWeekly)
                {
                    weeklySongs++;
                    var pts = s.Weekly.OrderBy(kv => kv.Key).ToList();
                    var keptIdx = DownsampleWeeklyIndices(pts, 96);

                    DateTime firstDt = pts[0].Key;
                    DateTime lastDt = pts[pts.Count - 1].Key;
                    int peak = pts.Min(kv => kv.Value);
                    int debutRank = pts[0].Value;
                    int n1 = pts.Count(kv => kv.Value == 1);
                    int t10 = pts.Count(kv => kv.Value <= 10);

                    sw.Write(",\"g\":\"w\"");
                    sw.Write(",\"p\":"); sw.Write(peak);
                    sw.Write(",\"d\":"); sw.Write(debutRank);
                    sw.Write(",\"s\":\""); sw.Write(firstDt.ToString("yyyy-MM-dd")); sw.Write('"');
                    sw.Write(",\"e\":\""); sw.Write(lastDt.ToString("yyyy-MM-dd")); sw.Write('"');
                    sw.Write(",\"w\":"); sw.Write(pts.Count);
                    sw.Write(",\"n1\":"); sw.Write(n1);
                    sw.Write(",\"t10\":"); sw.Write(t10);
                    sw.Write(",\"pt\":[");
                    for (int i = 0; i < keptIdx.Count; i++)
                    {
                        if (i > 0) sw.Write(',');
                        var kp = pts[keptIdx[i]];
                        int weekOff = (int)Math.Round((kp.Key - firstDt).TotalDays / 7.0);
                        sw.Write(weekOff);
                        sw.Write(',');
                        sw.Write(kp.Value);
                    }
                    sw.Write(']');
                }
                else if (s.Monthly.Count > 0)
                {
                    monthlyFallbackSongs++;
                    var pts = s.Monthly.OrderBy(kv => kv.Key).ToList();
                    int firstYm = pts[0].Key;
                    int lastYm = pts[pts.Count - 1].Key;
                    int peak = pts.Min(kv => kv.Value);
                    int debutRank = pts[0].Value;
                    int n1 = pts.Count(kv => kv.Value == 1);
                    int t10 = pts.Count(kv => kv.Value <= 10);

                    string debutStr = string.Format("{0:D4}-{1:D2}", firstYm / 12, (firstYm % 12) + 1);
                    string lastStr = string.Format("{0:D4}-{1:D2}", lastYm / 12, (lastYm % 12) + 1);

                    sw.Write(",\"g\":\"m\"");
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
                else
                {
                    yeOnlySongs++;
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

        return string.Format(
            "Songs={0} (Weekly={1}, MonthlyFallback={2}, YearEndOnly={3}), WeeksOK={4}/{5} ({6:yyyy-MM-dd}~{7:yyyy-MM-dd}), CacheHits={8}, Fetched={9}, Failed={10}, WeeklyRows={11}, MonthlyRows={12}, YearEndYears={13}, YearEndRows={14}",
            sorted.Count, weeklySongs, monthlyFallbackSongs, yeOnlySongs,
            weeksOk, totalJobs,
            minWeekOk == DateTime.MaxValue ? DateTime.MinValue : minWeekOk,
            maxWeekOk == DateTime.MinValue ? DateTime.MinValue : maxWeekOk.AddDays(6),
            cacheHits, fetchedCount, failedCount, weeklyRowTotal, monthlyEntries, yeYearsOk, yeRows);
    }
}
'@

Add-Type -TypeDefinition $csharp -Language CSharp -ReferencedAssemblies System.Net.Http, System.IO.Compression, System.IO.Compression.FileSystem
$summary = [MelonChartBuilder]::Build($zipPath, $CacheDir, $YearEndFrom, $YearEndTo, [bool]$Incremental, [bool]$ForceRefresh, $OutPath)
$outMB = [Math]::Round((Get-Item $OutPath).Length / 1MB, 2)
Write-Host "Melon sync complete: $summary, Output=$outMB MB -> $OutPath"
Write-Host "=== Spot checks ==="
$records = Get-Content -Raw -Encoding UTF8 $OutPath | ConvertFrom-Json
foreach ($q in @(
    @{ Label = "IU - Good Day"; Match = { $_.t -eq '좋은 날' -and $_.a -match '아이유|IU' } },
    @{ Label = "IU - Blueming"; Match = { $_.t -eq 'Blueming' -and $_.a -match '아이유|IU' } },
    @{ Label = "BTS - Dynamite"; Match = { $_.t -eq 'Dynamite' -and $_.a -match '방탄소년단|BTS' } },
    @{ Label = "NewJeans - Ditto"; Match = { $_.t -eq 'Ditto' -and $_.a -match 'NewJeans|뉴진스' } },
    @{ Label = "aespa - Supernova"; Match = { $_.t -eq 'Supernova' -and $_.a -match 'aespa|에스파' } },
    @{ Label = "BIGBANG - Lies"; Match = { $_.t -eq '거짓말' -and $_.a -match 'BIGBANG|빅뱅' } },
    @{ Label = "BIGBANG - Haru Haru"; Match = { $_.t -match '^하루\s*하루$' -and $_.a -match 'BIGBANG|빅뱅' } }
)) {
    $hit = $records | Where-Object $q.Match | Sort-Object { if ($_.w) { $_.w } else { $_.m } } -Descending | Select-Object -First 1
    if ($hit) {
        $len = if ($hit.g -eq 'w') { "$($hit.w)w ($($hit.n1)w #1, $($hit.t10)w T10, pts=$($hit.pt.Count/2))" } else { "$($hit.m)m ($($hit.n1)m #1, $($hit.t10)m T10, pts=$($hit.pt.Count/2))" }
        $yeStr = if ($hit.ye) { ($hit.ye | ForEach-Object { "$($_.year)#$($_.rank)" }) -join ',' } else { '-' }
        Write-Host "  [$($q.Label)] g=$($hit.g) id=$($hit.id) a='$($hit.a)' t='$($hit.t)' p=#$($hit.p) d=#$($hit.d) $($hit.s)~$($hit.e) | $len | YE=$yeStr"
    } else {
        Write-Host "  [$($q.Label)] NOT FOUND"
    }
}
