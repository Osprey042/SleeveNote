param(
    [string]$RunsOutPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\bbjapan_runs.json'),
    [string]$YearEndOutPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\bbjapan_yearend.json'),
    [int]$YearFrom = 2008,
    [int]$YearTo = 2026
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$csharp = @'
using System;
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

public static class BbJapanChartBuilder
{
    private sealed class WeeklyRow
    {
        public string Artist;
        public string Track;
        public int Rank;
    }

    private sealed class TrackRunAccum
    {
        public string Artist;
        public string Track;
        public Dictionary<DateTime, int> ByDate = new Dictionary<DateTime, int>();
    }

    private static string CleanText(string raw)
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
        s = s.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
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

    private static List<WeeklyRow> ParseChartRows(string html)
    {
        var list = new List<WeeklyRow>(100);
        if (string.IsNullOrEmpty(html)) return list;
        var trs = Regex.Matches(html, @"<tr\b[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        foreach (Match tr in trs)
        {
            string row = tr.Groups[1].Value;
            if (row.IndexOf("musuc_title", StringComparison.OrdinalIgnoreCase) < 0) continue;

            var rm = Regex.Match(row, @"class=""rank_td[^""]*""[^>]*>[\s\S]*?<span>(\d{1,3})</span>", RegexOptions.IgnoreCase);
            if (!rm.Success) rm = Regex.Match(row, @"class=""rank""[^>]*>(\d{1,3})<", RegexOptions.IgnoreCase);
            int rank;
            if (!rm.Success || !int.TryParse(rm.Groups[1].Value, out rank) || rank < 1 || rank > 100) continue;

            var tm = Regex.Match(row, @"<p\s+class=""musuc_title""[^>]*>([\s\S]*?)</p>", RegexOptions.IgnoreCase);
            var am = Regex.Match(row, @"<p\s+class=""artist_name""[^>]*>([\s\S]*?)</p>", RegexOptions.IgnoreCase);
            string title = CleanText(tm.Success ? tm.Groups[1].Value : "");
            string artist = CleanText(am.Success ? am.Groups[1].Value : "");
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist)) continue;

            list.Add(new WeeklyRow { Artist = artist, Track = title, Rank = rank });
        }
        return list;
    }

    private static List<int> DownsampleIndices(List<KeyValuePair<DateTime, int>> rows, int maxPoints)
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

    public static string Build(int yearFrom, int yearTo, string runsOutPath, string yearEndOutPath)
    {
        ServicePointManager.DefaultConnectionLimit = 32;
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(18) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/126.0.0.0 Safari/537.36");

        // 1. Year-End Hot 100 (2008..2026)
        var yeByTrack = new Dictionary<string, Tuple<string, string, Dictionary<int, int>>>(StringComparer.Ordinal);
        var yeBag = new ConcurrentBag<Tuple<int, List<WeeklyRow>>>();
        var yeSem = new SemaphoreSlim(8, 8);
        var yeTasks = new List<Task>();
        for (int yr = yearFrom; yr <= yearTo; yr++)
        {
            int y = yr;
            yeTasks.Add(Task.Run(async () =>
            {
                await yeSem.WaitAsync();
                try
                {
                    string url = "https://www.billboard-japan.com/charts/detail?a=hot100_year&year=" + y;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        bool ok = false;
                        try
                        {
                            var html = await http.GetStringAsync(url);
                            var rows = ParseChartRows(html);
                            if (rows.Count >= 50)
                            {
                                yeBag.Add(Tuple.Create(y, rows));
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

        int yeYearsOk = 0;
        foreach (var item in yeBag.OrderBy(x => x.Item1))
        {
            yeYearsOk++;
            int y = item.Item1;
            foreach (var r in item.Item2)
            {
                string key = NormKey(r.Artist) + "::" + NormKey(r.Track);
                if (key.Length <= 2) continue;
                Tuple<string, string, Dictionary<int, int>> entry;
                if (!yeByTrack.TryGetValue(key, out entry))
                {
                    entry = Tuple.Create(r.Artist, r.Track, new Dictionary<int, int>());
                    yeByTrack[key] = entry;
                }
                int prev;
                if (!entry.Item3.TryGetValue(y, out prev) || r.Rank < prev)
                    entry.Item3[y] = r.Rank;
            }
        }

        string yeDir = Path.GetDirectoryName(yearEndOutPath);
        if (!string.IsNullOrEmpty(yeDir) && !Directory.Exists(yeDir)) Directory.CreateDirectory(yeDir);
        var utf8NoBom = new UTF8Encoding(false);
        using (var sw = new StreamWriter(yearEndOutPath, false, utf8NoBom))
        {
            sw.Write('[');
            bool first = true;
            foreach (var kv in yeByTrack.Values.OrderByDescending(v => v.Item3.Count).ThenBy(v => v.Item3.Values.Min()))
            {
                if (!first) sw.Write(',');
                first = false;
                sw.Write("{\"artist\":\""); sw.Write(JsonEsc(kv.Item1));
                sw.Write("\",\"track\":\""); sw.Write(JsonEsc(kv.Item2));
                sw.Write("\",\"ranks\":[");
                bool rf = true;
                foreach (var rk in kv.Item3.OrderBy(x => x.Key))
                {
                    if (!rf) sw.Write(',');
                    rf = false;
                    sw.Write("{\"year\":"); sw.Write(rk.Key);
                    sw.Write(",\"rank\":"); sw.Write(rk.Value);
                    sw.Write('}');
                }
                sw.Write("]}");
            }
            sw.Write(']');
        }
        Console.WriteLine(string.Format("Year-End done: {0} years, {1} unique tracks -> {2}", yeYearsOk, yeByTrack.Count, yearEndOutPath));

        // 2. Weekly Hot 100 (every Monday from 2008-01-21 to 2026-12-28)
        var mondays = new List<DateTime>();
        DateTime cur = new DateTime(yearFrom, 1, 21);
        while (cur.DayOfWeek != DayOfWeek.Monday) cur = cur.AddDays(1);
        DateTime end = new DateTime(yearTo, 12, 28);
        if (end > DateTime.Today.AddDays(7)) end = DateTime.Today.AddDays(7);
        while (cur <= end)
        {
            mondays.Add(cur);
            cur = cur.AddDays(7);
        }

        Console.WriteLine(string.Format("Fetching {0} Billboard Japan Hot 100 weekly charts ...", mondays.Count));
        var wkBag = new ConcurrentBag<Tuple<DateTime, List<WeeklyRow>>>();
        var wkSem = new SemaphoreSlim(20, 20);
        int done = 0;
        var wkTasks = mondays.Select(dt => Task.Run(async () =>
        {
            await wkSem.WaitAsync();
            try
            {
                string url = string.Format("https://www.billboard-japan.com/charts/detail?a=hot100&year={0}&month={1:D2}&day={2:D2}", dt.Year, dt.Month, dt.Day);
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    bool ok = false;
                    try
                    {
                        var html = await http.GetStringAsync(url);
                        var rows = ParseChartRows(html);
                        if (rows.Count >= 50)
                        {
                            DateTime actualDt = dt;
                            var dm = Regex.Match(html, @"(\d{4})/(\d{2})/(\d{2})\s*公開");
                            if (dm.Success)
                            {
                                DateTime parsed;
                                if (DateTime.TryParseExact(dm.Groups[1].Value + "-" + dm.Groups[2].Value + "-" + dm.Groups[3].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
                                    actualDt = parsed;
                            }
                            wkBag.Add(Tuple.Create(actualDt, rows));
                            ok = true;
                        }
                    }
                    catch { }
                    if (ok) break;
                    await Task.Delay(300 * (attempt + 1));
                }
            }
            finally
            {
                wkSem.Release();
                int d = Interlocked.Increment(ref done);
                if (d % 100 == 0 || d == mondays.Count)
                    Console.WriteLine(string.Format("  Weekly progress: {0}/{1} ({2} ok)", d, mondays.Count, wkBag.Count));
            }
        })).ToArray();
        Task.WaitAll(wkTasks);
        http.Dispose();

        // Deduplicate by published date & aggregate per track
        var byPubDate = new Dictionary<DateTime, List<WeeklyRow>>();
        foreach (var item in wkBag)
        {
            if (!byPubDate.ContainsKey(item.Item1))
                byPubDate[item.Item1] = item.Item2;
        }

        var tracks = new Dictionary<string, TrackRunAccum>(StringComparer.Ordinal);
        foreach (var kv in byPubDate.OrderBy(x => x.Key))
        {
            DateTime dt = kv.Key;
            foreach (var r in kv.Value)
            {
                string key = NormKey(r.Artist) + "::" + NormKey(r.Track);
                if (key.Length <= 2) continue;
                TrackRunAccum acc;
                if (!tracks.TryGetValue(key, out acc))
                {
                    acc = new TrackRunAccum { Artist = r.Artist, Track = r.Track };
                    tracks[key] = acc;
                }
                int prev;
                if (!acc.ByDate.TryGetValue(dt, out prev) || r.Rank < prev)
                    acc.ByDate[dt] = r.Rank;
            }
        }

        string runDir = Path.GetDirectoryName(runsOutPath);
        if (!string.IsNullOrEmpty(runDir) && !Directory.Exists(runDir)) Directory.CreateDirectory(runDir);
        using (var sw = new StreamWriter(runsOutPath, false, utf8NoBom))
        {
            sw.Write('[');
            bool first = true;
            foreach (var acc in tracks.Values.OrderByDescending(t => t.ByDate.Count).ThenBy(t => t.ByDate.Values.Min()))
            {
                var pts = acc.ByDate.OrderBy(x => x.Key).ToList();
                if (pts.Count == 0) continue;
                DateTime debut = pts[0].Key;
                DateTime last = pts[pts.Count - 1].Key;
                int peak = pts.Min(x => x.Value);
                int n1 = pts.Count(x => x.Value == 1);
                int t10 = pts.Count(x => x.Value <= 10);
                var sampled = DownsampleIndices(pts, 96);

                if (!first) sw.Write(',');
                first = false;
                sw.Write("{\"a\":\""); sw.Write(JsonEsc(acc.Artist));
                sw.Write("\",\"t\":\""); sw.Write(JsonEsc(acc.Track));
                sw.Write("\",\"p\":"); sw.Write(peak);
                sw.Write(",\"d\":"); sw.Write(pts[0].Value);
                sw.Write(",\"s\":\""); sw.Write(debut.ToString("yyyy-MM-dd"));
                sw.Write("\",\"e\":\""); sw.Write(last.ToString("yyyy-MM-dd"));
                sw.Write("\",\"w\":"); sw.Write(pts.Count);
                sw.Write(",\"n1\":"); sw.Write(n1);
                sw.Write(",\"t10\":"); sw.Write(t10);
                sw.Write(",\"pt\":[");
                for (int i = 0; i < sampled.Count; i++)
                {
                    if (i > 0) sw.Write(',');
                    var p = pts[sampled[i]];
                    int wkOff = (int)Math.Round((p.Key - debut).TotalDays / 7.0);
                    sw.Write(wkOff);
                    sw.Write(',');
                    sw.Write(p.Value);
                }
                sw.Write("]}");
            }
            sw.Write(']');
        }

        return string.Format("YearEnd={0}y/{1}trk, Weekly={2}wk/{3}trk", yeYearsOk, yeByTrack.Count, byPubDate.Count, tracks.Count);
    }
}
'@

Add-Type -TypeDefinition $csharp -Language CSharp -ReferencedAssemblies System.Net.Http
$summary = [BbJapanChartBuilder]::Build($YearFrom, $YearTo, $RunsOutPath, $YearEndOutPath)
$rMB = [Math]::Round((Get-Item $RunsOutPath).Length / 1MB, 2)
$yKB = [Math]::Round((Get-Item $YearEndOutPath).Length / 1KB, 1)
Write-Host "Billboard Japan sync complete: $summary, Runs=$rMB MB, YearEnd=$yKB KB"
