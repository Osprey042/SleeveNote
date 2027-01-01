param(
    [string]$OutPath = (Join-Path (Split-Path $PSScriptRoot -Parent) "Data\yearend_lists.json"),
    [switch]$Incremental
)

$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.Web

$ua = @{ "User-Agent" = "AppleMusicCompanion/1.4 (https://github.com/local/apple-music-companion; year-end sync)" }

$publications = @(
    @{ Name = "Pitchfork";            Seed = "/2024/pitchfork-the-50-best-albums-of-2024";               Order = 1 }
    @{ Name = "Rolling Stone";        Seed = "/2024/rolling-stone-the-100-best-albums-of-2024";          Order = 2 }
    @{ Name = "NPR Music";            Seed = "/2024/npr-music-the-50-best-albums-of-2024";               Order = 3 }
    @{ Name = "The Guardian";         Seed = "/2024/guardian-the-50-best-albums-of-2024";                Order = 4 }
    @{ Name = "NME";                  Seed = "/2024/nme-the-50-best-albums-of-2024";                     Order = 5 }
    @{ Name = "Slant Magazine";       Seed = "/2024/slant-the-50-best-albums-of-2024";                   Order = 6 }
    @{ Name = "Stereogum";            Seed = "/2024/stereogum-best-albums-of-2024";                      Order = 7 }
    @{ Name = "Billboard";            Seed = "/2024/billboard-best-albums-of-2024";                      Order = 8 }
    @{ Name = "SPIN";                 Seed = "/2024/spin-albums-of-the-year-2024";                       Order = 9 }
    @{ Name = "Consequence";          Seed = "/2024/consequence-the-50-best-albums-of-2024";             Order = 10 }
    @{ Name = "Paste";                Seed = "/2024/paste-the-100-best-albums-of-2024";                  Order = 11 }
    @{ Name = "Uncut";                Seed = "/2024/uncut-80-best-albums-of-2024";                       Order = 12 }
    @{ Name = "Mojo";                 Seed = "/2024/mojo-75-best-albums-of-2024";                        Order = 13 }
    @{ Name = "The Quietus";          Seed = "/2024/quietus-albums-of-the-year-2024";                    Order = 14 }
    @{ Name = "The Wire";             Seed = "/2024/the-wire-top-50-albums-of-2024";                     Order = 15 }
    @{ Name = "PopMatters";           Seed = "/2024/popmatters-the-80-best-albums-of-2024";              Order = 16 }
    @{ Name = "The A.V. Club";        Seed = "/2024/a-v-club-the-25-best-albums-of-2024";                Order = 17 }
    @{ Name = "The Independent";      Seed = "/2024/independent-the-best-albums-of-2024";                Order = 18 }
    @{ Name = "The Times";            Seed = "/2024/the-times-the-25-best-albums-of-2024";               Order = 19 }
    @{ Name = "Entertainment Weekly"; Seed = "/2024/entertainment-weekly-the-10-best-albums-of-2024";    Order = 20 }
    @{ Name = "UPROXX Critics Poll";  Seed = "/2024/uproxx-music-critics-poll-best-albums-of-2024";      Order = 21 }
    @{ Name = "UPROXX";               Seed = "/2024/uproxx-the-best-albums-of-2024";                     Order = 22 }
    @{ Name = "The FADER";            Seed = "/2024/the-fader-the-50-best-albums-of-2024";               Order = 23 }
    @{ Name = "Complex";              Seed = "/2024/complex-the-50-best-albums-of-2024";                 Order = 24 }
    @{ Name = "Rough Trade";          Seed = "/2024/rough-trade-albums-of-the-year-2024";                Order = 25 }
    @{ Name = "BrooklynVegan";        Seed = "/2024/brooklyn-vegan-top-50-albums-of-2024";               Order = 26 }
    @{ Name = "Crack Magazine";       Seed = "/2024/crack-magazine-the-top-50-albums-of-2024";           Order = 27 }
    @{ Name = "Clash";                Seed = "/2024/clash-albums-of-the-year-2024";                      Order = 28 }
    @{ Name = "Exclaim!";             Seed = "/2024/exclaim-50-best-albums-of-2024";                     Order = 29 }
    @{ Name = "Under the Radar";      Seed = "/2024/under-the-radar-top-100-albums-of-2024";             Order = 30 }
    @{ Name = "The Line of Best Fit"; Seed = "/2024/the-line-of-best-fit-the-best-albums-of-2024";       Order = 31 }
    @{ Name = "Resident Advisor";     Seed = "/2024/resident-advisor-the-best-records-of-2024";          Order = 32 }
    @{ Name = "Decibel";              Seed = "/2024/decibel-top-40-albums-of-2024";                      Order = 33 }
    @{ Name = "The Ringer";           Seed = "/2024/the-ringer-30-best-albums-of-2024";                  Order = 34 }
    @{ Name = "Dazed";                Seed = "/2024/dazed-the-20-best-albums-of-2024";                   Order = 35 }
    @{ Name = "musicOMH";             Seed = "/2024/musicomh-top-50-albums-of-2024";                     Order = 36 }
    @{ Name = "DIY";                  Seed = "/2024/diy-albums-of-the-year-2024";                        Order = 37 }
    @{ Name = "Dork";                 Seed = "/2024/dork-albums-of-the-year-2024";                       Order = 38 }
    @{ Name = "Loud and Quiet";       Seed = "/2024/loud-and-quiet-albums-of-the-year-2024";             Order = 39 }
    @{ Name = "Gorilla vs. Bear";     Seed = "/2024/gorilla-vs-bear-albums-of-2024";                     Order = 40 }
    @{ Name = "Treble";               Seed = "/2024/treble-the-50-best-albums-of-2024";                  Order = 41 }
    @{ Name = "Beats Per Minute";     Seed = "/2024/beats-per-minute-top-50-albums-of-2024";             Order = 42 }
    @{ Name = "The Skinny";           Seed = "/2024/the-skinny-albums-of-2024";                          Order = 43 }
    @{ Name = "Les Inrocks";          Seed = "/2024/les-inrocks-best-albums-of-2024";                    Order = 44 }
    @{ Name = "Robert Christgau";     Seed = "/2024/robert-christgau-dean-s-list-2024";                  Order = 45 }
    @{ Name = "Anthony Fantano";      Seed = "/2024/anthony-fantano-top-50-albums-of-2024";              Order = 46 }
)

$pubOrderMap = @{}
foreach ($p in $publications) { $pubOrderMap[$p.Name] = $p.Order }

function Normalize-ForMatch([string]$inputText) {
    if ([string]::IsNullOrWhiteSpace($inputText)) { return "" }
    $formD = $inputText.Normalize([System.Text.NormalizationForm]::FormD)
    $sb = New-Object System.Text.StringBuilder ($formD.Length)
    foreach ($ch in $formD.ToCharArray()) {
        $cat = [System.Globalization.CharUnicodeInfo]::GetUnicodeCategory($ch)
        if ($cat -ne [System.Globalization.UnicodeCategory]::NonSpacingMark) {
            [void]$sb.Append($ch)
        }
    }
    $s = $sb.ToString().Normalize([System.Text.NormalizationForm]::FormC).ToLowerInvariant()
    $s = $s.Replace([string][char]0x2022, "").Replace([string][char]0x00B7, "").Replace([string][char]0x2219, "")
    $s = $s.Replace("&", " and ").Replace([string][char]0x2019, "'").Replace([string][char]0x2018, "'")
    $s = [regex]::Replace($s, "[^\p{L}\p{Nd}\s]", " ")
    $s = [regex]::Replace($s, "\s+", " ").Trim()
    if ($s.StartsWith("the ") -and $s.Length -gt 4) {
        $s = $s.Substring(4)
    }
    return $s
}

function Strip-HtmlText([string]$html) {
    if ([string]::IsNullOrEmpty($html)) { return "" }
    $noTags = [regex]::Replace($html, "<[^>]+>", " ")
    $decoded = [System.Net.WebUtility]::HtmlDecode($noTags)
    return [regex]::Replace($decoded, "\s+", " ").Trim()
}

function Get-PageHtml([string]$path) {
    $url = "https://www.yearendlists.com$path"
    $delays = @(4, 8, 15)
    for ($attempt = 0; $attempt -le $delays.Count; $attempt++) {
        try {
            $resp = Invoke-WebRequest -Uri $url -Headers $ua -TimeoutSec 20 -UseBasicParsing
            return $resp.Content
        } catch {
            $status = 0
            if ($_.Exception.Response) {
                try { $status = [int]$_.Exception.Response.StatusCode } catch {}
            }
            if (($status -eq 429 -or $status -eq 503 -or $status -eq 502) -and $attempt -lt $delays.Count) {
                $wait = $delays[$attempt]
                Write-Host "    (HTTP $status on $path, backing off ${wait}s...)"
                Start-Sleep -Seconds $wait
                continue
            }
            throw
        }
    }
}

function Parse-RankedList([string]$html) {
    $items = New-Object System.Collections.Generic.List[object]
    $postBodyIdx = $html.IndexOf('<div class="post-body">')
    $scope = if ($postBodyIdx -ge 0) { $html.Substring($postBodyIdx) } else { $html }

    $olMatch = [regex]::Match($scope, '(?s)<ol[^>]*>(.*?)</ol>')
    if (-not $olMatch.Success) { return $items }

    $liMatches = [regex]::Matches($olMatch.Groups[1].Value, '(?s)<li\s+value="(\d+)">(.*?)</li>')
    foreach ($m in $liMatches) {
        $rank = 0
        if (-not [int]::TryParse($m.Groups[1].Value, [ref]$rank)) { continue }
        if ($rank -lt 1 -or $rank -gt 100) { continue }

        $body = $m.Groups[2].Value
        $artM = [regex]::Match($body, '(?s)class="album-artist">([\s\S]*?)</div>')
        $titM = [regex]::Match($body, '(?s)class="album-title">([\s\S]*?)</div>')
        if (-not $artM.Success -or -not $titM.Success) { continue }

        $artist = Strip-HtmlText $artM.Groups[1].Value
        $album  = Strip-HtmlText $titM.Groups[1].Value
        if ([string]::IsNullOrWhiteSpace($artist) -or [string]::IsNullOrWhiteSpace($album)) { continue }

        $items.Add([pscustomobject]@{
            Rank   = $rank
            Artist = $artist
            Album  = $album
        })
    }
    return $items
}

# key -> @{ DisplayArtist; DisplayAlbum; BestOrder; Entries = Dictionary<"pub|year", @{ publication; year; rank }> }
$albumMap = @{}
$existingPubs = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
$parsedListYears = 0
$skippedUnranked = 0
$failedPages = 0
$totalEntriesBeforeDedup = 0

if ($Incremental -and (Test-Path $OutPath)) {
    Write-Host "Incremental mode: loading existing $OutPath ..."
    $existing = Get-Content $OutPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($rec in $existing) {
        $normArtist = (Normalize-ForMatch $rec.artist).Replace(" ", "")
        $normAlbum  = (Normalize-ForMatch $rec.album).Replace(" ", "")
        if ([string]::IsNullOrEmpty($normArtist) -or [string]::IsNullOrEmpty($normAlbum)) { continue }
        $key = "$normArtist::$normAlbum"
        if (-not $albumMap.ContainsKey($key)) {
            $bestOrder = 999
            foreach ($le in $rec.lists) {
                if ($pubOrderMap.ContainsKey($le.publication) -and $pubOrderMap[$le.publication] -lt $bestOrder) {
                    $bestOrder = $pubOrderMap[$le.publication]
                }
            }
            $albumMap[$key] = @{
                DisplayArtist = $rec.artist
                DisplayAlbum  = $rec.album
                BestOrder     = $bestOrder
                Entries       = @{}
            }
        }
        $entryMap = $albumMap[$key].Entries
        foreach ($le in $rec.lists) {
            [void]$existingPubs.Add($le.publication)
            $ek = "$($le.publication.ToLowerInvariant())|$($le.year)"
            if (-not $entryMap.ContainsKey($ek) -or [int]$le.rank -lt $entryMap[$ek].rank) {
                $entryMap[$ek] = [pscustomobject]@{
                    publication = $le.publication
                    year        = [int]$le.year
                    rank        = [int]$le.rank
                }
            }
        }
    }
    Write-Host "  Loaded $($albumMap.Count) existing albums across $($existingPubs.Count) publications."
}

foreach ($pub in $publications) {
    $pubName = $pub.Name
    $pubOrder = $pub.Order
    if ($Incremental -and $existingPubs.Contains($pubName)) {
        Write-Host "[$pubName] Already present — skipping."
        continue
    }
    Write-Host "[$pubName] Fetching seed $($pub.Seed) ..."

    try {
        $seedHtml = Get-PageHtml $pub.Seed
    } catch {
        Write-Warning "[$pubName] Failed to fetch seed: $($_.Exception.Message)"
        $failedPages++
        continue
    }

    # Collect strictly 4-digit annual URLs (2011..2026) — NEVER decade lists like /2010s/
    $yearUrls = @{}
    $yearUrls[2024] = $pub.Seed
    $relMatches = [regex]::Matches($seedHtml, 'class="related-years-year"\s+href="(/20(?:1[1-9]|2[0-6])/[^"]+)"')
    foreach ($rm in $relMatches) {
        $href = $rm.Groups[1].Value
        if ($href -match '^/(20(?:1[1-9]|2[0-6]))/') {
            $yr = [int]$matches[1]
            if (-not $yearUrls.ContainsKey($yr)) {
                $yearUrls[$yr] = $href
            }
        }
    }

    $sortedYears = $yearUrls.Keys | Sort-Object -Descending
    $pubOkYears = 0
    foreach ($yr in $sortedYears) {
        $path = $yearUrls[$yr]
        $html = $null
        if ($yr -eq 2024 -and $path -eq $pub.Seed) {
            $html = $seedHtml
        } else {
            Start-Sleep -Milliseconds 350
            try {
                $html = Get-PageHtml $path
            } catch {
                Write-Warning "  [$pubName $yr] Fetch error: $($_.Exception.Message)"
                $failedPages++
                continue
            }
        }

        $entries = Parse-RankedList $html
        if ($entries.Count -lt 5) {
            $skippedUnranked++
            continue
        }

        $parsedListYears++
        $pubOkYears++
        $totalEntriesBeforeDedup += $entries.Count

        foreach ($e in $entries) {
            $normArtist = (Normalize-ForMatch $e.Artist).Replace(" ", "")
            $normAlbum  = (Normalize-ForMatch $e.Album).Replace(" ", "")
            if ([string]::IsNullOrEmpty($normArtist) -or [string]::IsNullOrEmpty($normAlbum)) { continue }

            $key = "$normArtist::$normAlbum"
            if (-not $albumMap.ContainsKey($key)) {
                $albumMap[$key] = @{
                    DisplayArtist = $e.Artist
                    DisplayAlbum  = $e.Album
                    BestOrder     = $pubOrder
                    Entries       = @{}
                }
            } else {
                $rec = $albumMap[$key]
                if ($pubOrder -lt $rec.BestOrder) {
                    $rec.DisplayArtist = $e.Artist
                    $rec.DisplayAlbum  = $e.Album
                    $rec.BestOrder     = $pubOrder
                }
            }

            $entryKey = "$($pubName.ToLowerInvariant())|$yr"
            $entryMap = $albumMap[$key].Entries
            if (-not $entryMap.ContainsKey($entryKey) -or $e.Rank -lt $entryMap[$entryKey].rank) {
                $entryMap[$entryKey] = [pscustomobject]@{
                    publication = $pubName
                    year        = [int]$yr
                    rank        = [int]$e.Rank
                }
            }
        }
    }
    Write-Host "  -> $pubOkYears ranked years parsed"
}

$outputRecords = New-Object System.Collections.Generic.List[object]
$totalFinalEntries = 0

foreach ($kv in $albumMap.GetEnumerator()) {
    $rec = $kv.Value
    $sortedLists = @(
        $rec.Entries.Values | Sort-Object `
            @{ Expression = { $_.rank }; Ascending = $true }, `
            @{ Expression = { if ($pubOrderMap.ContainsKey($_.publication)) { $pubOrderMap[$_.publication] } else { 999 } }; Ascending = $true }, `
            @{ Expression = { $_.year }; Descending = $true }
    )
    if ($sortedLists.Count -eq 0) { continue }
    $totalFinalEntries += $sortedLists.Count

    # Most frequent year among its lists; tie-break earliest year
    $yearGroups = $sortedLists | Group-Object -Property year | Sort-Object `
        @{ Expression = { $_.Count }; Descending = $true }, `
        @{ Expression = { [int]$_.Name }; Ascending = $true }
    $primaryYear = [int]$yearGroups[0].Name

    $outputRecords.Add([ordered]@{
        artist = $rec.DisplayArtist
        album  = $rec.DisplayAlbum
        year   = $primaryYear
        lists  = $sortedLists
    })
}

$sortedRecords = @(
    $outputRecords | Sort-Object `
        @{ Expression = { $_.year }; Descending = $true }, `
        @{ Expression = { $_.lists.Count }; Descending = $true }, `
        @{ Expression = { $_.lists[0].rank }; Ascending = $true }
)

$outDir = Split-Path $OutPath -Parent
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

$json = ConvertTo-Json -InputObject $sortedRecords -Depth 6 -Compress
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($OutPath, $json, $utf8NoBom)

$fileInfo = Get-Item $OutPath
$sizeKb = [Math]::Round($fileInfo.Length / 1024.0, 1)

Write-Host ""
Write-Host "=== SYNC SUMMARY ==="
Write-Host "Publications:       $($publications.Count)"
Write-Host "Parsed list-years:  $parsedListYears"
Write-Host "Skipped unranked:   $skippedUnranked"
Write-Host "Failed pages:       $failedPages"
Write-Host "Unique albums:      $($sortedRecords.Count)"
Write-Host "Total list entries: $totalFinalEntries (raw: $totalEntriesBeforeDedup)"
Write-Host "Output file:        $OutPath ($sizeKb KB)"
Write-Host ""
Write-Host "=== SPOT CHECK ==="

$checks = @(
    "To Pimp a Butterfly",
    "Blonde",
    "Norman Fucking Rockwell!",
    "SOS",
    "Brat",
    "Diamond Jubilee",
    "Melodrama",
    "Currents",
    "Fetch the Bolt Cutters",
    "Renaissance"
)

foreach ($chk in $checks) {
    $normChk = (Normalize-ForMatch $chk).Replace(" ", "")
    $matches = @($sortedRecords | Where-Object { (Normalize-ForMatch $_.album).Replace(" ", "") -eq $normChk } | Sort-Object { $_.lists.Count } -Descending)
    if ($matches.Count -eq 0) {
        Write-Host "  [MISS] $chk"
    } else {
        $top = $matches[0]
        $summary = ($top.lists | ForEach-Object { "$($_.publication) '$($_.year.ToString().Substring(2)) #$($_.rank)" }) -join ", "
        Write-Host "  [$($top.year)] $($top.artist) - $($top.album) ($($top.lists.Count) lists): $summary"
    }
}
