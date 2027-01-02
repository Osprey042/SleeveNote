param(
    [string]$OutPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\bb200_runs.json'),
    [string]$CsvUrl = 'https://raw.githubusercontent.com/utdata/rwd-billboard-data/main/data-out/billboard-200-current.csv'
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$tmpCsv = Join-Path $env:TEMP ('bb200_' + [guid]::NewGuid().ToString('N').Substring(0,8) + '.csv')
Write-Host "Downloading Billboard 200 CSV from $CsvUrl ..."
$wc = New-Object System.Net.WebClient
$wc.Headers.Add('User-Agent', 'SleeveNote/1.5.3 (https://github.com/Osprey042/SleeveNote; data-sync)')
$wc.DownloadFile($CsvUrl, $tmpCsv)
$csvSizeMB = [Math]::Round((Get-Item $tmpCsv).Length / 1MB, 2)
Write-Host "Downloaded $csvSizeMB MB to $tmpCsv"

$csharp = @'
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

public static class Bb200Aggregator
{
    public sealed class Obs
    {
        public DateTime Date;
        public int Rank;
        public int PeakPos;
        public int WksOnChart;
        public int WksAtNo1;
        public string Artist;
        public string Album;
    }

    public static string NormalizeKeyPart(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        string d = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (char c in d)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat != UnicodeCategory.NonSpacingMark) sb.Append(c);
        }
        string s = sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant()
            .Replace("&", " and ")
            .Replace("'", "")
            .Replace("\u2019", "")
            .Replace("\u2018", "")
            .Replace("\u2022", "")
            .Replace("\u00b7", "");
        s = Regex.Replace(s, @"[^\p{L}\p{Nd}\s]", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        if (s.StartsWith("the ") && s.Length > 4) s = s.Substring(4);
        return s;
    }

    public static string CleanAlbumEdition(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        s = Regex.Replace(s, @"\s*[\(\[]\s*(?:deluxe|expanded|extended|explicit|clean|standard|special|anniversary|remaster(?:ed)?|reissue|bonus\s+track(?:s)?|soundtrack|edition|version)[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase).Trim();
        return string.IsNullOrWhiteSpace(s) ? raw.Trim() : s;
    }

    public static List<string> ParseCsvLine(string line)
    {
        var cols = new List<string>(10);
        if (line == null) return cols;
        var sb = new StringBuilder();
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

    public static string Aggregate(string csvPath, string outJsonPath)
    {
        var groups = new Dictionary<string, List<Obs>>(StringComparer.Ordinal);
        int totalRows = 0;
        DateTime minDate = DateTime.MaxValue;
        DateTime maxDate = DateTime.MinValue;

        using (var sr = new StreamReader(csvPath, Encoding.UTF8))
        {
            string header = sr.ReadLine();
            if (string.IsNullOrEmpty(header)) throw new Exception("Empty CSV");

            var hcols = ParseCsvLine(header).Select(x => x.Trim().ToLowerInvariant()).ToList();
            int iDate = hcols.IndexOf("chart_week");
            int iRank = hcols.IndexOf("current_week");
            int iTitle = hcols.IndexOf("title");
            int iPerf = hcols.IndexOf("performer");
            int iPeak = hcols.IndexOf("peak_pos");
            int iWks = hcols.IndexOf("wks_on_chart");
            int iNo1 = hcols.IndexOf("wks_at_no1");

            if (iDate < 0 || iRank < 0 || iTitle < 0 || iPerf < 0)
                throw new Exception("Unexpected CSV header: " + header);

            string line;
            while ((line = sr.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                var cols = ParseCsvLine(line);
                if (cols.Count <= Math.Max(iDate, Math.Max(iRank, Math.Max(iTitle, iPerf)))) continue;

                DateTime dt;
                if (!DateTime.TryParseExact(cols[iDate].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out dt))
                    continue;
                int rank;
                if (!int.TryParse(cols[iRank].Trim(), out rank) || rank < 1 || rank > 200) continue;

                string album = cols[iTitle].Trim();
                string artist = cols[iPerf].Trim();
                if (string.IsNullOrEmpty(album) || string.IsNullOrEmpty(artist)) continue;

                int peak = rank;
                int tmp;
                if (iPeak >= 0 && iPeak < cols.Count && int.TryParse(cols[iPeak].Trim(), out tmp) && tmp >= 1 && tmp <= 200 && tmp < peak)
                    peak = tmp;

                int wks = 0;
                if (iWks >= 0 && iWks < cols.Count && int.TryParse(cols[iWks].Trim(), out tmp) && tmp > 0)
                    wks = tmp;

                int no1 = 0;
                if (iNo1 >= 0 && iNo1 < cols.Count && int.TryParse(cols[iNo1].Trim(), out tmp) && tmp > 0)
                    no1 = tmp;

                string normArtist = NormalizeKeyPart(artist);
                string normAlbum = NormalizeKeyPart(CleanAlbumEdition(album));
                if (string.IsNullOrEmpty(normAlbum)) normAlbum = NormalizeKeyPart(album);
                if (string.IsNullOrEmpty(normAlbum)) continue;

                string key = normArtist + "::" + normAlbum;
                List<Obs> list;
                if (!groups.TryGetValue(key, out list))
                {
                    list = new List<Obs>(8);
                    groups[key] = list;
                }
                list.Add(new Obs { Date = dt, Rank = rank, PeakPos = peak, WksOnChart = wks, WksAtNo1 = no1, Artist = artist, Album = album });

                totalRows++;
                if (dt < minDate) minDate = dt;
                if (dt > maxDate) maxDate = dt;
            }
        }

        string dir = Path.GetDirectoryName(outJsonPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

        var utf8NoBom = new UTF8Encoding(false);
        int writtenAlbums = 0;
        using (var sw = new StreamWriter(outJsonPath, false, utf8NoBom))
        {
            sw.Write('[');
            bool first = true;

            foreach (var kv in groups)
            {
                var raw = kv.Value;
                // Deduplicate same week keeping best (min) rank
                var byDate = new Dictionary<DateTime, Obs>(raw.Count);
                int maxWks = 0;
                int maxNo1Meta = 0;
                int minPeakMeta = 200;
                foreach (var o in raw)
                {
                    if (o.WksOnChart > maxWks) maxWks = o.WksOnChart;
                    if (o.WksAtNo1 > maxNo1Meta) maxNo1Meta = o.WksAtNo1;
                    if (o.PeakPos < minPeakMeta) minPeakMeta = o.PeakPos;

                    Obs existing;
                    if (!byDate.TryGetValue(o.Date, out existing) || o.Rank < existing.Rank)
                    {
                        byDate[o.Date] = o;
                    }
                }

                var rows = byDate.Values.OrderBy(x => x.Date).ToList();
                if (rows.Count == 0) continue;

                // Canonical display artist/album from the peak/most recent occurrence
                var rep = rows.OrderBy(x => x.Rank).ThenByDescending(x => x.Date).First();
                DateTime debutDate = rows[0].Date;
                DateTime lastDate = rows[rows.Count - 1].Date;
                int debutRank = rows[0].Rank;
                int obsPeak = rows.Min(x => x.Rank);
                int peak = Math.Min(obsPeak, minPeakMeta);
                int totalWeeks = Math.Max(rows.Count, maxWks);
                int obsNo1 = rows.Count(x => x.Rank == 1);
                int weeksAtNo1 = Math.Max(obsNo1, maxNo1Meta);
                int weeksInTop10 = rows.Count(x => x.Rank <= 10);

                // Select up to 96 points preserving shape
                var selectedIdx = new SortedSet<int>();
                if (rows.Count <= 96)
                {
                    for (int i = 0; i < rows.Count; i++) selectedIdx.Add(i);
                }
                else
                {
                    // First 24 weeks
                    for (int i = 0; i < 24 && i < rows.Count; i++) selectedIdx.Add(i);
                    // Last 16 weeks
                    for (int i = Math.Max(0, rows.Count - 16); i < rows.Count; i++) selectedIdx.Add(i);
                    // Peak, #1 weeks, and re-entries (> 2 week gap)
                    int firstPeakIdx = rows.FindIndex(x => x.Rank == obsPeak);
                    if (firstPeakIdx >= 0) selectedIdx.Add(firstPeakIdx);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        if (rows[i].Rank == 1) selectedIdx.Add(i);
                        if (i > 0 && (rows[i].Date - rows[i - 1].Date).TotalDays > 16)
                        {
                            selectedIdx.Add(i - 1);
                            selectedIdx.Add(i);
                        }
                    }

                    // If we exceeded 96 already (rare perennial albums), thin down while preserving debut, peak, last
                    if (selectedIdx.Count > 96)
                    {
                        var core = selectedIdx.ToList();
                        var thinned = new SortedSet<int>();
                        thinned.Add(0);
                        thinned.Add(rows.Count - 1);
                        if (firstPeakIdx >= 0) thinned.Add(firstPeakIdx);
                        double step = (double)(core.Count - 1) / 92.0;
                        for (int k = 0; k < 93; k++)
                        {
                            int ci = (int)Math.Round(k * step);
                            if (ci >= 0 && ci < core.Count) thinned.Add(core[ci]);
                        }
                        selectedIdx = thinned;
                    }
                    else
                    {
                        int budget = 96 - selectedIdx.Count;
                        if (budget > 0)
                        {
                            // Evenly sample remaining middle span including local extrema
                            var candidates = new List<int>();
                            for (int i = 1; i < rows.Count - 1; i++)
                            {
                                if (selectedIdx.Contains(i)) continue;
                                candidates.Add(i);
                            }
                            if (candidates.Count <= budget)
                            {
                                foreach (int c in candidates) selectedIdx.Add(c);
                            }
                            else
                            {
                                double step = (double)(candidates.Count - 1) / Math.Max(1, budget - 1);
                                for (int k = 0; k < budget; k++)
                                {
                                    int ci = (int)Math.Round(k * step);
                                    if (ci >= 0 && ci < candidates.Count) selectedIdx.Add(candidates[ci]);
                                }
                            }
                        }
                    }
                }

                if (!first) sw.Write(',');
                first = false;

                sw.Write("{\"a\":\"");
                sw.Write(JsonEsc(rep.Artist));
                sw.Write("\",\"b\":\"");
                sw.Write(JsonEsc(rep.Album));
                sw.Write("\",\"p\":");
                sw.Write(peak);
                sw.Write(",\"d\":");
                sw.Write(debutRank);
                sw.Write(",\"s\":\"");
                sw.Write(debutDate.ToString("yyyy-MM-dd"));
                sw.Write("\",\"e\":\"");
                sw.Write(lastDate.ToString("yyyy-MM-dd"));
                sw.Write("\",\"w\":");
                sw.Write(totalWeeks);
                sw.Write(",\"n1\":");
                sw.Write(weeksAtNo1);
                sw.Write(",\"t10\":");
                sw.Write(weeksInTop10);
                sw.Write(",\"pt\":[");
                bool pf = true;
                foreach (int idx in selectedIdx)
                {
                    if (!pf) sw.Write(',');
                    pf = false;
                    int off = (int)Math.Round((rows[idx].Date - debutDate).TotalDays / 7.0);
                    sw.Write(off);
                    sw.Write(',');
                    sw.Write(rows[idx].Rank);
                }
                sw.Write("]}");
                writtenAlbums++;
            }

            sw.Write(']');
        }

        return string.Format("Rows={0}, Albums={1}, DateSpan={2:yyyy-MM-dd}..{3:yyyy-MM-dd}", totalRows, writtenAlbums, minDate, maxDate);
    }
}
'@

Add-Type -TypeDefinition $csharp -Language CSharp
try {
    $summary = [Bb200Aggregator]::Aggregate($tmpCsv, $OutPath)
    $outMB = [Math]::Round((Get-Item $OutPath).Length / 1MB, 2)
    Write-Host "Aggregated OK: $summary, Output=$outMB MB -> $OutPath"
} finally {
    if (Test-Path $tmpCsv) { Remove-Item $tmpCsv -Force -ErrorAction SilentlyContinue }
}
