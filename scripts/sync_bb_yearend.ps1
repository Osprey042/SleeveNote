param(
    [string]$OutBb200 = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\bb200_yearend.json'),
    [string]$OutHot100 = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\hot100_yearend.json'),
    [int]$Bb200StartYear = 2002,
    [int]$Hot100StartYear = 1959,
    [int]$EndYear = 2026
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$ua = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36'
$wikiUa = 'AppleMusicCompanion/1.3 (https://github.com/local/apple-music-companion; Windows Desktop Viewer)'

function Decode-Html([string]$s) {
    if ([string]::IsNullOrWhiteSpace($s)) { return '' }
    $clean = [regex]::Replace($s, '<[^>]+>', ' ')
    $clean = [System.Net.WebUtility]::HtmlDecode($clean)
    $clean = [regex]::Replace($clean, '\s+', ' ').Trim()
    return $clean
}

function Parse-BillboardChartPage([string]$url) {
    $rows = New-Object System.Collections.Generic.List[object]
    try {
        $resp = Invoke-WebRequest -Uri $url -Headers @{ 'User-Agent' = $ua } -TimeoutSec 20 -UseBasicParsing
        $html = $resp.Content
    } catch {
        return $rows
    }

    $parts = [regex]::Split($html, '<div class="o-chart-results-list-row-container">')
    if ($parts.Length -le 1) { return $rows }

    for ($i = 1; $i -lt $parts.Length; $i++) {
        $blk = $parts[$i]
        $endIdx = $blk.IndexOf('</li></ul></div>')
        if ($endIdx -gt 0) { $blk = $blk.Substring(0, $endIdx) }

        $rkM = [regex]::Match($blk, '<span[^>]*class="[^"]*c-label[^"]*"[^>]*>\s*(\d{1,3})\s*</span>')
        $ttM = [regex]::Match($blk, '<h3[^>]*id="title-of-a-story"[^>]*>([\s\S]*?)</h3>')
        if (-not $rkM.Success -or -not $ttM.Success) { continue }

        $rank = [int]$rkM.Groups[1].Value
        $title = Decode-Html $ttM.Groups[1].Value
        if ([string]::IsNullOrWhiteSpace($title)) { continue }

        $afterTitle = $blk.Substring($ttM.Index + $ttM.Length)
        $arM = [regex]::Match($afterTitle, '<span[^>]*class="[^"]*c-label[^"]*"[^>]*>([\s\S]*?)</span>')
        $artist = if ($arM.Success) { Decode-Html $arM.Groups[1].Value } else { '' }
        if ([string]::IsNullOrWhiteSpace($artist)) { continue }

        $rows.Add([PSCustomObject]@{
            rank = $rank
            title = $title
            artist = $artist
        })
    }
    return $rows
}

function Clean-WikiCell([string]$raw) {
    if ([string]::IsNullOrWhiteSpace($raw)) { return '' }
    $s = $raw
    $s = [regex]::Replace($s, '<ref[^>]*>[\s\S]*?</ref>', '')
    $s = [regex]::Replace($s, '<ref[^>]*/>', '')
    $s = [regex]::Replace($s, '<!--[\s\S]*?-->', '')
    $s = [regex]::Replace($s, '\{\{sortname\|([^|}]+)\|([^|}]+)(?:\|[^}]*)?\}\}', '$1 $2', 'IgnoreCase')
    $s = [regex]::Replace($s, '\{\{nowrap\|([^}]+)\}\}', '$1', 'IgnoreCase')
    $s = [regex]::Replace($s, '\{\{small\|([^}]+)\}\}', '$1', 'IgnoreCase')
    $s = [regex]::Replace($s, '\{\{abbr\|([^|}]+)\|[^}]+\}\}', '$1', 'IgnoreCase')
    $s = [regex]::Replace($s, '\{\{[^}]+\}\}', '')
    $s = [regex]::Replace($s, '\[\[[^\]|]+\|([^\]]+)\]\]', '$1')
    $s = [regex]::Replace($s, '\[\[([^\]]+)\]\]', '$1')
    $s = $s -replace "'''?", ''
    $s = [regex]::Replace($s, '<[^>]+>', ' ')
    $s = [System.Net.WebUtility]::HtmlDecode($s)
    $s = [regex]::Replace($s, '\s+', ' ').Trim()
    $s = $s.Trim('"', "'", ' ')
    return $s
}

function Parse-WikiHot100YearEnd([int]$year) {
    $rows = New-Object System.Collections.Generic.List[object]
    $pageTitle = "Billboard_Year-End_Hot_100_singles_of_$year"
    $apiUrl = "https://en.wikipedia.org/w/api.php?action=parse&page=$pageTitle&prop=wikitext&format=json"
    try {
        $resp = Invoke-RestMethod -Uri $apiUrl -Headers @{ 'User-Agent' = $wikiUa } -TimeoutSec 20
        $wt = $resp.parse.wikitext.'*'
        if ([string]::IsNullOrWhiteSpace($wt)) { return $rows }
    } catch {
        return $rows
    }

    $tblM = [regex]::Match($wt, '\{\|\s*class="wikitable[\s\S]*?\n\|\}')
    if (-not $tblM.Success) { return $rows }
    $tbl = $tblM.Value

    $rowBlocks = [regex]::Split($tbl, '\r?\n\|-[^\r\n]*\r?\n')
    foreach ($rb in $rowBlocks) {
        if ($rb -notmatch '(?m)^[|!]') { continue }
        $cells = New-Object System.Collections.Generic.List[string]
        $lines = $rb -split '\r?\n'
        foreach ($ln in $lines) {
            $t = $ln.Trim()
            if ($t.StartsWith('|}')) { break }
            if ($t.StartsWith('|') -or $t.StartsWith('!')) {
                $body = $t.Substring(1)
                $subCells = [regex]::Split($body, '\|\||!!')
                foreach ($sc in $subCells) {
                    $c = $sc.Trim()
                    # Strip leading cell attribute before single pipe (e.g., scope="row" | ...)
                    if ($c -match '^(?:(?:scope|style|align|rowspan|colspan|class|data-[a-z-]+)\s*=\s*[^|]+)+\|(.*)$') {
                        $c = $Matches[1].Trim()
                    }
                    $cells.Add($c)
                }
            }
        }
        if ($cells.Count -lt 3) { continue }
        $rkTxt = Clean-WikiCell $cells[0]
        if ($rkTxt -notmatch '^(\d{1,3})$') { continue }
        $rank = [int]$Matches[1]
        if ($rank -lt 1 -or $rank -gt 100) { continue }
        $title = Clean-WikiCell $cells[1]
        $artist = Clean-WikiCell $cells[2]
        if ([string]::IsNullOrWhiteSpace($title) -or [string]::IsNullOrWhiteSpace($artist)) { continue }
        $rows.Add([PSCustomObject]@{
            rank = $rank
            title = $title
            artist = $artist
        })
    }
    return $rows
}

function Normalize-Key([string]$s) {
    if ([string]::IsNullOrWhiteSpace($s)) { return '' }
    $d = $s.Normalize([Text.NormalizationForm]::FormD)
    $sb = New-Object Text.StringBuilder
    foreach ($ch in $d.ToCharArray()) {
        if ([Globalization.CharUnicodeInfo]::GetUnicodeCategory($ch) -ne [Globalization.UnicodeCategory]::NonSpacingMark) {
            [void]$sb.Append($ch)
        }
    }
    $n = $sb.ToString().Normalize([Text.NormalizationForm]::FormC).ToLowerInvariant()
    $n = $n.Replace('&', ' and ').Replace("'", '').Replace([string][char]0x2019, '')
    $n = [regex]::Replace($n, '[^\p{L}\p{Nd}\s]', ' ')
    $n = [regex]::Replace($n, '\s+', ' ').Trim()
    return $n
}

# ============================================================
# 1. Fetch Billboard 200 Year-End Albums (2002..EndYear + 1956..2001 #1 from Wikipedia)
# ============================================================
$bb200Map = @{}
$bb200YearStats = New-Object System.Collections.Generic.List[string]

function Add-Bb200Entry([string]$artist, [string]$album, [int]$year, [int]$rank) {
    $k = (Normalize-Key $artist) + '::' + (Normalize-Key $album)
    if ($k -eq '::') { return }
    if (-not $bb200Map.ContainsKey($k)) {
        $bb200Map[$k] = [PSCustomObject]@{
            artist = $artist
            album = $album
            ranks = New-Object System.Collections.Generic.List[object]
        }
    }
    $rec = $bb200Map[$k]
    $exists = $false
    foreach ($r in $rec.ranks) {
        if ($r.year -eq $year) { $exists = $true; break }
    }
    if (-not $exists) {
        $rec.ranks.Add([PSCustomObject]@{ year = $year; rank = $rank })
    }
}

Write-Host "Fetching Billboard 200 Year-End ($Bb200StartYear..$EndYear) from billboard.com ..."
for ($y = $Bb200StartYear; $y -le $EndYear; $y++) {
    $url = "https://www.billboard.com/charts/year-end/$y/top-billboard-200-albums/"
    $rows = Parse-BillboardChartPage $url
    if ($rows.Count -ge 50) {
        foreach ($r in $rows) {
            Add-Bb200Entry $r.artist $r.title $y $r.rank
        }
        $bb200YearStats.Add("$y($($rows.Count))")
        Write-Host "  BB200 $y : $($rows.Count) albums (#1 $($rows[0].artist) - $($rows[0].title))"
    } else {
        Write-Host "  BB200 $y : skipped (rows=$($rows.Count))"
    }
    Start-Sleep -Milliseconds 120
}

# Supplement 1956..2001 Year-End #1 albums from Wikipedia
Write-Host "Supplementing 1956-2001 BB200 Year-End #1 albums from Wikipedia ..."
try {
    $wResp = Invoke-RestMethod -Uri 'https://en.wikipedia.org/w/api.php?action=parse&page=List_of_Billboard_Year-End_number-one_singles_and_albums&prop=wikitext&format=json' -Headers @{ 'User-Agent' = $wikiUa } -TimeoutSec 20
    $wt = $wResp.parse.wikitext.'*'
    $secM = [regex]::Match($wt, '==\s*Pop\s*==([\s\S]*?)(?:\n==[^=]|$)')
    if ($secM.Success) {
        $popSec = $secM.Groups[1].Value
        $rBlocks = [regex]::Split($popSec, '\r?\n\|-[^\r\n]*\r?\n')
        $suppCount = 0
        foreach ($rb in $rBlocks) {
            if ($rb -notmatch '(?m)^[|!]') { continue }
            $cells = New-Object System.Collections.Generic.List[string]
            foreach ($ln in ($rb -split '\r?\n')) {
                $t = $ln.Trim()
                if ($t.StartsWith('|}')) { break }
                if ($t.StartsWith('|') -or $t.StartsWith('!')) {
                    foreach ($sc in ([regex]::Split($t.Substring(1), '\|\||!!'))) {
                        $c = $sc.Trim()
                        if ($c -match '^(?:(?:scope|style|align|rowspan|colspan|class|data-[a-z-]+)\s*=\s*[^|]+)+\|(.*)$') { $c = $Matches[1].Trim() }
                        $cells.Add($c)
                    }
                }
            }
            if ($cells.Count -lt 5) { continue }
            $yrTxt = Clean-WikiCell $cells[0]
            if ($yrTxt -notmatch '^(19\d{2}|20\d{2})$') { continue }
            $yr = [int]$Matches[1]
            if ($yr -lt 1956 -or $yr -ge $Bb200StartYear) { continue }
            # Columns: Year | Song | Song Artist | Album | Album Artist
            $albTitle = Clean-WikiCell $cells[3]
            $albArtist = Clean-WikiCell $cells[4]
            if (-not [string]::IsNullOrWhiteSpace($albTitle) -and -not [string]::IsNullOrWhiteSpace($albArtist) -and $albTitle -ne 'N/A' -and $albTitle -notmatch '^\s*-+\s*$') {
                Add-Bb200Entry $albArtist $albTitle $yr 1
                $suppCount++
            }
        }
        Write-Host "  Supplemented $suppCount historical BB200 #1 albums (1956-2001)."
    }
} catch {
    Write-Warning "Failed to supplement 1956-2001 BB200 #1s: $($_.Exception.Message)"
}

$bb200List = $bb200Map.Values | ForEach-Object {
    $sorted = $_.ranks | Sort-Object -Property year
    [PSCustomObject]@{
        artist = $_.artist
        album = $_.album
        ranks = @($sorted)
    }
} | Sort-Object -Property @{Expression={ ($_.ranks | Measure-Object -Property rank -Minimum).Minimum }}, artist, album

$bb200Json = $bb200List | ConvertTo-Json -Depth 5 -Compress
[System.IO.File]::WriteAllText($OutBb200, $bb200Json, [System.Text.UTF8Encoding]::new($false))
Write-Host "Saved $($bb200List.Count) unique BB200 Year-End albums to $OutBb200"

# ============================================================
# 2. Fetch Billboard Hot 100 Year-End Singles (1959..2005 Wiki + 2006..EndYear Billboard.com w/ Wiki fallback)
# ============================================================
$hot100Map = @{}

function Add-Hot100Entry([string]$artist, [string]$track, [int]$year, [int]$rank) {
    $k = (Normalize-Key $artist) + '::' + (Normalize-Key $track)
    if ($k -eq '::') { return }
    if (-not $hot100Map.ContainsKey($k)) {
        $hot100Map[$k] = [PSCustomObject]@{
            artist = $artist
            track = $track
            ranks = New-Object System.Collections.Generic.List[object]
        }
    }
    $rec = $hot100Map[$k]
    $exists = $false
    foreach ($r in $rec.ranks) {
        if ($r.year -eq $year) { $exists = $true; break }
    }
    if (-not $exists) {
        $rec.ranks.Add([PSCustomObject]@{ year = $year; rank = $rank })
    }
}

Write-Host "Fetching Billboard Hot 100 Year-End ($Hot100StartYear..$EndYear) ..."
for ($y = $Hot100StartYear; $y -le $EndYear; $y++) {
    $rows = $null
    $src = ''
    if ($y -ge 2006) {
        $rows = Parse-BillboardChartPage "https://www.billboard.com/charts/year-end/$y/hot-100-songs/"
        $src = 'billboard'
    }
    if ($null -eq $rows -or $rows.Count -lt 50) {
        $rows = Parse-WikiHot100YearEnd $y
        $src = 'wiki'
    }
    if ($rows.Count -ge 30) {
        foreach ($r in $rows) {
            Add-Hot100Entry $r.artist $r.title $y $r.rank
        }
        Write-Host "  Hot100 $y ($src): $($rows.Count) songs (#1 $($rows[0].artist) - $($rows[0].title))"
    } else {
        Write-Host "  Hot100 $y : skipped (rows=$($rows.Count))"
    }
    Start-Sleep -Milliseconds 90
}

$hot100List = $hot100Map.Values | ForEach-Object {
    $sorted = $_.ranks | Sort-Object -Property year
    [PSCustomObject]@{
        artist = $_.artist
        track = $_.track
        ranks = @($sorted)
    }
} | Sort-Object -Property @{Expression={ ($_.ranks | Measure-Object -Property rank -Minimum).Minimum }}, artist, track

$hot100Json = $hot100List | ConvertTo-Json -Depth 5 -Compress
[System.IO.File]::WriteAllText($OutHot100, $hot100Json, [System.Text.UTF8Encoding]::new($false))
Write-Host "Saved $($hot100List.Count) unique Hot 100 Year-End singles to $OutHot100"
