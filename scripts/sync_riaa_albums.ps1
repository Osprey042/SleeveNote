param(
    [string]$OutPath = '',
    [int]$MaxArtists = 420
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($OutPath)) {
    $OutPath = Join-Path (Split-Path $MyInvocation.MyCommand.Path -Parent) '..\Data\riaa_albums.json'
}
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$dataDir = Join-Path (Split-Path $PSScriptRoot -Parent) 'Data'

$artistSet = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$artistList = New-Object 'System.Collections.Generic.List[string]'

function Add-Artist([string]$raw) {
    if ([string]::IsNullOrWhiteSpace($raw)) { return }
    $a = $raw.Trim()
    if ($a -match '^(?:Various Artists|Original Broadway Cast|Soundtrack|Cast)$') { return }
    if ($a.Length -lt 2 -or $a.Length -gt 60) { return }
    if ($artistSet.Add($a)) { $artistList.Add($a) }
}

foreach ($f in @('grammy_albums.json', 'rs500_albums.json', 'mtc_2010s.json', 'mtc_2000s.json', 'decade_2010s_lists.json')) {
    $fp = Join-Path $dataDir $f
    if (Test-Path $fp) {
        $items = Get-Content -Path $fp -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($it in $items) {
            if ($null -ne $it.artist) { Add-Artist ([string]$it.artist) }
        }
    }
}

$kworbPath = Join-Path $dataDir 'kworb_spotify_artists.json'
if (Test-Path $kworbPath) {
    $kItems = Get-Content -Path $kworbPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($it in ($kItems | Select-Object -First 320)) {
        if ($null -ne $it.name) { Add-Artist ([string]$it.name) }
    }
}

if ($artistList.Count -gt $MaxArtists) {
    $selectedArtists = @($artistList.GetRange(0, $MaxArtists))
} else {
    $selectedArtists = @($artistList)
}

Write-Host "Prepared $($selectedArtists.Count) prioritized artists for RIAA Album certification sync."

$csharp = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

public static class RiaaAlbumScraper
{
    public sealed class RiaaRecord
    {
        public string Artist = "";
        public string Album = "";
        public string Award = "";
        public long Units = 0;
        public string CertDate = "";
        public string Label = "";
    }

    private sealed class AwardInfo
    {
        public string Label = "";
        public long Units = 0;
    }

    private static string DecodeHtml(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        string clean = Regex.Replace(s, "<[^>]+>", " ");
        clean = WebUtility.HtmlDecode(clean);
        clean = Regex.Replace(clean, @"\s+", " ").Trim();
        return clean;
    }

    private static string NormalizeKey(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        string d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (char c in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        string n = sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant()
            .Replace("&", " and ").Replace("'", "").Replace("\u2019", "");
        n = Regex.Replace(n, @"[^\p{L}\p{Nd}\s]", " ");
        n = Regex.Replace(n, @"\s+", " ").Trim();
        return n;
    }

    private static AwardInfo ParseAward(string rawAward, string rawFormat, bool badgeIsLatin)
    {
        var info = new AwardInfo();
        string a = (rawAward ?? "").Trim();
        bool isLatin = badgeIsLatin
            || Regex.IsMatch(a, @"\b(?:Latin|Platino|Oro|Diamante)\b", RegexOptions.IgnoreCase)
            || Regex.IsMatch(rawFormat ?? "", @"\bLatin\b", RegexOptions.IgnoreCase);

        long goldUnit = isLatin ? 30000L : 500000L;
        long platUnit = isLatin ? 60000L : 1000000L;

        var mDiam = Regex.Match(a, @"(\d+)?\s*[xX]?\s*Diam(?:ond|ante)", RegexOptions.IgnoreCase);
        if (mDiam.Success)
        {
            int mult = 1;
            int d;
            if (mDiam.Groups[1].Success && int.TryParse(mDiam.Groups[1].Value, out d) && d > 0) mult = d;
            info.Units = mult * 10L * platUnit;
            info.Label = isLatin
                ? (mult > 1 ? (mult.ToString() + "x Diamante") : "Diamante")
                : (mult > 1 ? (mult.ToString() + "x Diamond") : "Diamond");
            return info;
        }

        var mPlat = Regex.Match(a, @"(\d+)\s*[xX]\s*(?:Multi-)?Platin(?:um|o)", RegexOptions.IgnoreCase);
        int p;
        if (mPlat.Success && int.TryParse(mPlat.Groups[1].Value, out p) && p > 0)
        {
            info.Units = p * platUnit;
            info.Label = isLatin ? (p.ToString() + "x Platino") : (p.ToString() + "x Platinum");
            return info;
        }

        if (a.IndexOf("Platinum", StringComparison.OrdinalIgnoreCase) >= 0
            || a.IndexOf("Platino", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            info.Units = platUnit;
            info.Label = isLatin ? "Platino" : "Platinum";
            return info;
        }

        if (a.IndexOf("Gold", StringComparison.OrdinalIgnoreCase) >= 0
            || a.IndexOf("Oro", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            info.Units = goldUnit;
            info.Label = isLatin ? "Oro" : "Gold";
            return info;
        }

        int numM;
        if (int.TryParse(a, out numM) && numM >= 1 && numM <= 100)
        {
            info.Units = numM * 1000000L;
            info.Label = numM.ToString() + "x Platinum";
            return info;
        }

        return info;
    }

    private static List<RiaaRecord> ParseSearchHtml(string html)
    {
        var results = new List<RiaaRecord>();
        if (string.IsNullOrWhiteSpace(html)) return results;

        var rows = Regex.Matches(html, @"<tr[^>]*class=""[^""]*table_award_row[^""]*""[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        foreach (Match row in rows)
        {
            string h = row.Groups[1].Value;
            var awardM = Regex.Match(h, @"title=""([^""]+)""");
            string rawAward = awardM.Success ? DecodeHtml(awardM.Groups[1].Value) : "";
            bool badgeIsLatin = Regex.IsMatch(h, @"alt=""badge\s+LT\b", RegexOptions.IgnoreCase);

            var tdMatches = Regex.Matches(h, @"<td[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
            if (tdMatches.Count < 6) continue;

            string artist = DecodeHtml(tdMatches[1].Groups[1].Value);
            string album = DecodeHtml(tdMatches[2].Groups[1].Value);
            string label = DecodeHtml(tdMatches[3].Groups[1].Value);
            string format = DecodeHtml(tdMatches[4].Groups[1].Value);
            string certDate = DecodeHtml(tdMatches[5].Groups[1].Value);

            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album)) continue;
            // Explicitly exclude non-album RIAA badges (DI = Digital Single, SG = Single, VD/MV = Video, MT/RS = Mastertone/Ringtone)
            if (Regex.IsMatch(h, @"alt=""badge\s+(?:DI|SG|VD|MV|MT|RS)\b", RegexOptions.IgnoreCase))
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(format)
                || (format.IndexOf("ALBUM", StringComparison.OrdinalIgnoreCase) < 0
                    && format.IndexOf("EP", StringComparison.OrdinalIgnoreCase) < 0))
            {
                continue;
            }

            var aw = ParseAward(rawAward, format, badgeIsLatin);
            if (aw.Units <= 0) continue;

            results.Add(new RiaaRecord
            {
                Artist = artist,
                Album = album,
                Award = aw.Label,
                Units = aw.Units,
                CertDate = certDate,
                Label = label
            });
        }
        return results;
    }

    private static List<RiaaRecord> ParseTopTalliesHtml(string html)
    {
        var results = new List<RiaaRecord>();
        if (string.IsNullOrWhiteSpace(html)) return results;

        var rows = Regex.Matches(html, @"<tr[^>]*class=""[^""]*table_award_row[^""]*""[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        foreach (Match row in rows)
        {
            string h = row.Groups[1].Value;
            var tdMatches = Regex.Matches(h, @"<td[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
            if (tdMatches.Count < 5) continue;

            string artist = DecodeHtml(tdMatches[1].Groups[1].Value);
            string album = DecodeHtml(tdMatches[2].Groups[1].Value);
            string label = DecodeHtml(tdMatches[3].Groups[1].Value);
            string certUnitStr = DecodeHtml(tdMatches[4].Groups[1].Value);

            if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(album)) continue;
            // Top Tallies T1A mixes Standard Albums (badge ST) and Digital Singles (badge DI); keep only ST albums
            var badgeM = Regex.Match(h, @"alt=""badge\s+([A-Z0-9]+)\b", RegexOptions.IgnoreCase);
            if (!badgeM.Success || !string.Equals(badgeM.Groups[1].Value, "ST", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var aw = ParseAward(certUnitStr, "ALBUM", false);
            if (aw.Units <= 0) continue;

            results.Add(new RiaaRecord
            {
                Artist = artist,
                Album = album,
                Award = aw.Label,
                Units = aw.Units,
                CertDate = "",
                Label = label
            });
        }
        return results;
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

    private static void MergeRecord(ConcurrentDictionary<string, RiaaRecord> byKey, RiaaRecord rec)
    {
        string key = NormalizeKey(rec.Artist) + "::" + NormalizeKey(rec.Album);
        if (key == "::") return;
        byKey.AddOrUpdate(key, rec, (k, existing) =>
        {
            if (rec.Units > existing.Units) return rec;
            if (rec.Units == existing.Units && string.IsNullOrWhiteSpace(existing.CertDate) && !string.IsNullOrWhiteSpace(rec.CertDate))
                return rec;
            return existing;
        });
    }

    public static string ScrapeToJson(string[] artists)
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        using (var http = new HttpClient(handler))
        {
            http.Timeout = TimeSpan.FromSeconds(18);
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");

            var byKey = new ConcurrentDictionary<string, RiaaRecord>(StringComparer.Ordinal);

            try
            {
                string topHtml = http.GetStringAsync("https://www.riaa.com/gold-platinum/?tab_active=top_tallies&ttt=T1A").GetAwaiter().GetResult();
                foreach (var r in ParseTopTalliesHtml(topHtml)) MergeRecord(byKey, r);
                Console.WriteLine("[RIAA] Top Tallies T1A loaded: " + byKey.Count + " albums");
            }
            catch (Exception ex)
            {
                Console.WriteLine("[RIAA] Top Tallies T1A warning: " + ex.Message);
            }

            using (var sem = new SemaphoreSlim(3, 3))
            {
                int done = 0;
                int consecutiveEmpty = 0;
                var tasks = artists.Select(async artist =>
                {
                    await sem.WaitAsync();
                    try
                    {
                        string url = "https://www.riaa.com/gold-platinum/?tab_active=default-award&ar=" + Uri.EscapeDataString(artist) + "&ti=&lab=&genre=&format=Album&date_option=release&from=&to=&award=&type=&category=&adv=SEARCH";
                        string html = "";
                        for (int attempt = 0; attempt < 3; attempt++)
                        {
                            bool needRetry = false;
                            try
                            {
                                using (var resp = await http.GetAsync(url))
                                {
                                    if ((int)resp.StatusCode == 429 || (int)resp.StatusCode >= 500)
                                    {
                                        needRetry = true;
                                    }
                                    else if (resp.IsSuccessStatusCode)
                                    {
                                        html = await resp.Content.ReadAsStringAsync();
                                        break;
                                    }
                                }
                            }
                            catch
                            {
                                needRetry = true;
                            }
                            if (needRetry)
                            {
                                await Task.Delay(1200 * (attempt + 1));
                            }
                        }

                        var parsed = ParseSearchHtml(html);
                        if (parsed.Count > 0)
                        {
                            Interlocked.Exchange(ref consecutiveEmpty, 0);
                            foreach (var r in parsed) MergeRecord(byKey, r);
                        }
                        else
                        {
                            Interlocked.Increment(ref consecutiveEmpty);
                        }
                        await Task.Delay(180);
                    }
                    finally
                    {
                        int cur = Interlocked.Increment(ref done);
                        if (cur % 50 == 0 || cur == artists.Length)
                        {
                            Console.WriteLine("[RIAA] Progress: " + cur + "/" + artists.Length + " artists | " + byKey.Count + " unique certified albums");
                        }
                        sem.Release();
                    }
                }).ToArray();

                Task.WhenAll(tasks).GetAwaiter().GetResult();
            }

            var ordered = byKey.Values
                .OrderByDescending(x => x.Units)
                .ThenBy(x => x.Artist, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Album, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var sb = new StringBuilder(ordered.Count * 110);
            sb.Append('[');
            for (int i = 0; i < ordered.Count; i++)
            {
                var x = ordered[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"artist\":\"").Append(JsonEsc(x.Artist))
                  .Append("\",\"album\":\"").Append(JsonEsc(x.Album))
                  .Append("\",\"award\":\"").Append(JsonEsc(x.Award))
                  .Append("\",\"units\":").Append(x.Units);
                if (!string.IsNullOrWhiteSpace(x.CertDate))
                    sb.Append(",\"date\":\"").Append(JsonEsc(x.CertDate)).Append('"');
                sb.Append('}');
            }
            sb.Append(']');
            Console.WriteLine("[RIAA] Final unique certified albums: " + ordered.Count);
            return sb.ToString();
        }
    }
}
'@

Add-Type -TypeDefinition $csharp -ReferencedAssemblies @('System.Net.Http', 'System.Core')
$json = [RiaaAlbumScraper]::ScrapeToJson([string[]]$selectedArtists)
[System.IO.File]::WriteAllText($OutPath, $json, [System.Text.UTF8Encoding]::new($false))
$sz = [Math]::Round((Get-Item $OutPath).Length / 1KB, 1)
Write-Host "Saved RIAA albums dataset to $OutPath ($sz KB)"
