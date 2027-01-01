$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Web.Extensions
Add-Type -AssemblyName System.Net.Http

$startUrl = 'https://www.rollingstone.com/music/music-lists/best-albums-of-all-time-1062063/'
$outPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'Data\rs500_albums.json'

$handler = New-Object System.Net.Http.HttpClientHandler
$handler.AutomaticDecompression = [System.Net.DecompressionMethods]::GZip -bor [System.Net.DecompressionMethods]::Deflate
$client = New-Object System.Net.Http.HttpClient($handler)
$client.Timeout = [TimeSpan]::FromSeconds(30)
$client.DefaultRequestHeaders.TryAddWithoutValidation('User-Agent', 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36') | Out-Null
$client.DefaultRequestHeaders.TryAddWithoutValidation('Accept', 'text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8') | Out-Null
$client.DefaultRequestHeaders.TryAddWithoutValidation('Accept-Language', 'en-US,en;q=0.9') | Out-Null

$serializer = New-Object System.Web.Script.Serialization.JavaScriptSerializer
$serializer.MaxJsonLength = 67108864

function Clean-Text([string]$s) {
    if ([string]::IsNullOrEmpty($s)) { return '' }
    $decoded = [System.Net.WebUtility]::HtmlDecode($s)
    # Strip inline HTML tags like <em>,</em>
    $decoded = [regex]::Replace($decoded, '<[^>]+>', '')
    # Strip BOM and zero-width characters
    $decoded = [regex]::Replace($decoded, '[\uFEFF\u200B-\u200D\u2060]', '')
    # Normalize non-breaking spaces and Unicode NFC
    $decoded = ($decoded -replace '\u00A0', ' ').Normalize([System.Text.NormalizationForm]::FormC)
    return $decoded.Trim()
}

function Normalize-Punctuation([string]$s) {
    if ([string]::IsNullOrEmpty($s)) { return '' }
    $s = $s -replace '[\u2018\u2019]', "'"
    $s = $s -replace '[\u201C\u201D]', '"'
    $s = $s -replace '\s*\u2026', '...'
    return $s.Normalize([System.Text.NormalizationForm]::FormC).Trim()
}

function Parse-ArtistAlbum([string]$rawTitle) {
    $t = Clean-Text $rawTitle
    # Primary: Artist, 'Album' (curly quotes \u2018 ... \u2019 or straight quotes)
    $m = [regex]::Match($t, "^(.*?),\s*[\u2018'](.+)[\u2019']\s*$")
    if ($m.Success) {
        return @{
            artist = Normalize-Punctuation $m.Groups[1].Value
            album  = Normalize-Punctuation $m.Groups[2].Value
        }
    }
    # Fallback: Artist, "Album"
    $m2 = [regex]::Match($t, '^(.*?),\s*[\u201C"](.+)[\u201D"]\s*$')
    if ($m2.Success) {
        return @{
            artist = Normalize-Punctuation $m2.Groups[1].Value
            album  = Normalize-Punctuation $m2.Groups[2].Value
        }
    }
    # Fallback: split on last comma-space
    $idx = $t.LastIndexOf(', ')
    if ($idx -gt 0) {
        return @{
            artist = Normalize-Punctuation $t.Substring(0, $idx)
            album  = Normalize-Punctuation ($t.Substring($idx + 2).Trim().Trim("'", '"', [char]0x2018, [char]0x2019))
        }
    }
    return @{ artist = ''; album = Normalize-Punctuation $t }
}

$visited = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
$byRank = New-Object 'System.Collections.Generic.SortedDictionary[int,object]'
$url = $startUrl
$pageNum = 0

while (-not [string]::IsNullOrWhiteSpace($url) -and $pageNum -lt 15) {
    if (-not $visited.Add($url)) {
        Write-Host "Already visited $url, stopping."
        break
    }
    $pageNum++
    Write-Host "[$pageNum] Fetching $url ..."
    $html = $client.GetStringAsync($url).GetAwaiter().GetResult()

    $marker = 'var pmcGalleryExports'
    $mIdx = $html.IndexOf($marker, [StringComparison]::Ordinal)
    if ($mIdx -lt 0) {
        throw "Could not find '$marker' on page $pageNum ($url)"
    }
    $braceStart = $html.IndexOf('{', $mIdx)
    if ($braceStart -lt 0) {
        throw "Could not find JSON start '{' after '$marker' on page $pageNum"
    }
    # Slice to end of line ending in ';' (do NOT match to </script>)
    $lineEnd = $html.IndexOf(";`n", $braceStart, [StringComparison]::Ordinal)
    $lineEndCr = $html.IndexOf(";`r`n", $braceStart, [StringComparison]::Ordinal)
    $cut = -1
    if ($lineEnd -ge 0 -and $lineEndCr -ge 0) { $cut = [Math]::Min($lineEnd, $lineEndCr) }
    elseif ($lineEnd -ge 0) { $cut = $lineEnd }
    elseif ($lineEndCr -ge 0) { $cut = $lineEndCr }
    if ($cut -lt 0) {
        throw "Could not find JSON terminator ';\\n' on page $pageNum"
    }
    $jsonText = $html.Substring($braceStart, $cut - $braceStart)
    $data = $serializer.DeserializeObject($jsonText)

    $gallery = $data['gallery']
    if (-not $gallery) {
        throw "No 'gallery' array in pmcGalleryExports on page $pageNum"
    }

    $addedThisPage = 0
    foreach ($item in $gallery) {
        $posRaw = [string]$item['positionDisplay']
        $rank = 0
        if (-not [int]::TryParse($posRaw.Trim(), [ref]$rank)) { continue }
        if ($rank -lt 1 -or $rank -gt 500) { continue }

        $titleRaw = [string]$item['title']
        $parsed = Parse-ArtistAlbum $titleRaw

        $subRaw = Clean-Text ([string]$item['subtitle'])
        $yearMatches = [regex]::Matches($subRaw, '\b(19|20)\d{2}\b')
        $year = 0
        if ($yearMatches.Count -gt 0) {
            $year = [int]$yearMatches[$yearMatches.Count - 1].Value
        } elseif ($rank -eq 358 -and $parsed.album -eq 'Sour') {
            $year = 2021
        }

        if (-not $byRank.ContainsKey($rank)) {
            $byRank[$rank] = [ordered]@{
                rank    = $rank
                artist  = $parsed.artist
                album   = $parsed.album
                year    = $year
                edition = '2023'
            }
            $addedThisPage++
        }
    }

    $nextLink = [string]$data['nextPageLink']
    Write-Host "    Added $addedThisPage items (total: $($byRank.Count)). nextPageLink=$nextLink"

    if ([string]::IsNullOrWhiteSpace($nextLink) -or $byRank.Count -ge 500) {
        break
    }
    if ($nextLink.StartsWith('/')) {
        $nextLink = 'https://www.rollingstone.com' + $nextLink
    }
    $url = $nextLink
    Start-Sleep -Milliseconds 350
}

$client.Dispose()

Write-Host ""
Write-Host "Total unique ranks collected: $($byRank.Count)"
$missing = @()
$badEntries = @()
for ($r = 1; $r -le 500; $r++) {
    if (-not $byRank.ContainsKey($r)) {
        $missing += $r
    } else {
        $e = $byRank[$r]
        if ([string]::IsNullOrWhiteSpace($e.artist) -or [string]::IsNullOrWhiteSpace($e.album) -or $e.year -lt 1950 -or $e.year -gt 2023) {
            $badEntries += $e
        }
    }
}

if ($missing.Count -gt 0) {
    Write-Host ("MISSING RANKS ({0}): {1}" -f $missing.Count, ($missing -join ', '))
    throw "Incomplete RS500 dataset."
}

if ($badEntries.Count -gt 0) {
    Write-Host "BAD ENTRIES ($($badEntries.Count)):"
    foreach ($b in $badEntries) {
        Write-Host ("  #{0}: artist='{1}' album='{2}' year={3}" -f $b.rank, $b.artist, $b.album, $b.year)
    }
}

# Spot-check key entries
$spotRanks = @(1, 19, 71, 170, 228, 321, 351, 430, 463, 468, 500)
Write-Host ""
Write-Host "=== SPOT CHECK ==="
foreach ($sr in $spotRanks) {
    $e = $byRank[$sr]
    Write-Host ("  #{0}: {1} - {2} ({3}) [{4}]" -f $e.rank, $e.artist, $e.album, $e.year, $e.edition)
}

Write-Host ""
Write-Host "=== SEARCH CHECK ==="
$needles = @('Renaissance', 'Folklore', 'Fetch the Bolt Cutters', 'SOS', 'Un Verano Sin Ti', 'Norman Fucking Rockwell', 'To Pimp a Butterfly', 'Sour', 'Punisher', 'Future Nostalgia', 'Funeral')
foreach ($n in $needles) {
    $hits = @($byRank.Values | Where-Object { $_.album -like "*$n*" })
    foreach ($h in $hits) {
        Write-Host ("  Match '{0}': #{1} {2} - {3} ({4})" -f $n, $h.rank, $h.artist, $h.album, $h.year)
    }
}

$outList = New-Object 'System.Collections.Generic.List[object]'
foreach ($kv in $byRank.GetEnumerator()) {
    $outList.Add($kv.Value)
}

$jsonOut = $outList | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($outPath, $jsonOut, (New-Object System.Text.UTF8Encoding($false)))
Write-Host ""
Write-Host "Wrote $outPath ($($outList.Count) albums)."
