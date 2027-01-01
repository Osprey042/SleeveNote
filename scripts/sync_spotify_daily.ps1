param(
    [string]$OutPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\spotify_daily_totals.json'),
    [string]$SourceUrl = 'https://kworb.net/spotify/country/global_daily_totals.html'
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

Write-Host "Downloading Spotify Global Daily Top 200 totals from $SourceUrl ..."
$wc = New-Object System.Net.WebClient
$wc.Encoding = [System.Text.Encoding]::UTF8
$wc.Headers.Add('User-Agent', 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/126.0.0.0 Safari/537.36')
$html = $wc.DownloadString($SourceUrl)
Write-Host ("Downloaded {0:N2} MB" -f ($html.Length / 1MB))

$csharp = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

public static class SpotifyDailyParser
{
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

    private static long ParseNum(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        var digits = Regex.Replace(raw, @"[^\d]", "");
        long val;
        return long.TryParse(digits, out val) ? val : 0;
    }

    public static string ParseAndSave(string html, string outPath)
    {
        var tbodyMatch = Regex.Match(html, @"<tbody[^>]*>([\s\S]*?)</tbody>", RegexOptions.IgnoreCase);
        string body = tbodyMatch.Success ? tbodyMatch.Groups[1].Value : html;

        var rows = Regex.Matches(body, @"<tr[^>]*>([\s\S]*?)</tr>", RegexOptions.IgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        int written = 0;

        string dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

        var utf8NoBom = new UTF8Encoding(false);
        using (var sw = new StreamWriter(outPath, false, utf8NoBom))
        {
            sw.Write('[');
            bool first = true;

            foreach (Match rm in rows)
            {
                var cells = Regex.Matches(rm.Groups[1].Value, @"<td[^>]*>([\s\S]*?)</td>", RegexOptions.IgnoreCase);
                if (cells.Count < 7) continue;

                string c0 = cells[0].Groups[1].Value;
                var artMatch = Regex.Match(c0, @"<a[^>]*href=""[^""]*/artist/[^""]+""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase);
                var trkMatch = Regex.Match(c0, @"<a[^>]*href=""[^""]*/track/([A-Za-z0-9]+)\.html""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase);
                if (!trkMatch.Success) continue;

                string trackId = trkMatch.Groups[1].Value.Trim();
                string track = WebUtility.HtmlDecode(Regex.Replace(trkMatch.Groups[2].Value, @"<[^>]+>", "")).Trim();
                string artist = artMatch.Success
                    ? WebUtility.HtmlDecode(Regex.Replace(artMatch.Groups[1].Value, @"<[^>]+>", "")).Trim()
                    : "";

                if (string.IsNullOrEmpty(artist))
                {
                    string plain = WebUtility.HtmlDecode(Regex.Replace(c0, @"<[^>]+>", "")).Trim();
                    int sep = plain.IndexOf(" - ", StringComparison.Ordinal);
                    if (sep > 0) artist = plain.Substring(0, sep).Trim();
                }

                if (string.IsNullOrEmpty(artist) || string.IsNullOrEmpty(track) || string.IsNullOrEmpty(trackId)) continue;
                if (!seenIds.Add(trackId)) continue;

                int days = (int)ParseNum(cells[1].Groups[1].Value);
                int top10 = (int)ParseNum(cells[2].Groups[1].Value);
                int peak = (int)ParseNum(cells[3].Groups[1].Value);
                string pkDaysRaw = WebUtility.HtmlDecode(Regex.Replace(cells[4].Groups[1].Value, @"<[^>]+>", "")).Trim();
                int peakDays = 1;
                var xm = Regex.Match(pkDaysRaw, @"x(\d+)", RegexOptions.IgnoreCase);
                if (xm.Success) int.TryParse(xm.Groups[1].Value, out peakDays);
                long pkStreams = ParseNum(cells[5].Groups[1].Value);
                long totalStreams = ParseNum(cells[6].Groups[1].Value);

                if (peak < 1 || peak > 200 || days <= 0) continue;

                if (!first) sw.Write(',');
                first = false;

                sw.Write("{\"a\":\"");
                sw.Write(JsonEsc(artist));
                sw.Write("\",\"t\":\"");
                sw.Write(JsonEsc(track));
                sw.Write("\",\"id\":\"");
                sw.Write(JsonEsc(trackId));
                sw.Write("\",\"p\":");
                sw.Write(peak);
                sw.Write(",\"px\":");
                sw.Write(peakDays);
                sw.Write(",\"d\":");
                sw.Write(days);
                sw.Write(",\"t10\":");
                sw.Write(top10);
                sw.Write(",\"ps\":");
                sw.Write(pkStreams);
                sw.Write(",\"ts\":");
                sw.Write(totalStreams);
                sw.Write('}');
                written++;
            }

            sw.Write(']');
        }

        return string.Format("Tracks={0}", written);
    }
}
'@

Add-Type -TypeDefinition $csharp -Language CSharp
$summary = [SpotifyDailyParser]::ParseAndSave($html, $OutPath)
$outMB = [Math]::Round((Get-Item $OutPath).Length / 1MB, 2)
Write-Host "Parsed OK: $summary, Output=$outMB MB -> $OutPath"
