$ErrorActionPreference = "Stop"

$ua = @{ "User-Agent" = "SleeveNote/1.4.1 (https://github.com/Osprey042/SleeveNote; data-sync)" }
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectDir = Split-Path -Parent $scriptDir
$outPath = Join-Path $projectDir "Data\user_scores_snapshot.json"
$tmpDir = Join-Path $env:TEMP "amc_user_scores_sync"
New-Item -ItemType Directory -Force $tmpDir | Out-Null

function Download-FileSafe([string]$url, [string]$dest) {
    Write-Host "Downloading $url ..."
    Invoke-WebRequest -Uri $url -Headers $ua -OutFile $dest -UseBasicParsing -TimeoutSec 60
    Write-Host "  Saved $((Get-Item $dest).Length) bytes"
}

function Normalize-Key([string]$text) {
    if ([string]::IsNullOrWhiteSpace($text)) { return "" }
    $s = $text.ToLowerInvariant().Trim()
    # Fold common non-decomposing Latin characters
    $s = $s.Replace("ð", "d").Replace("ø", "o").Replace("æ", "ae").Replace("œ", "oe").Replace("ß", "ss").Replace("ł", "l")
    $formD = $s.Normalize([System.Text.NormalizationForm]::FormD)
    $sb = New-Object System.Text.StringBuilder
    foreach ($ch in $formD.ToCharArray()) {
        $cat = [System.Globalization.CharUnicodeInfo]::GetUnicodeCategory($ch)
        if ($cat -ne [System.Globalization.UnicodeCategory]::NonSpacingMark) {
            if ([char]::IsLetterOrDigit($ch)) {
                [void]$sb.Append($ch)
            }
        }
    }
    $res = $sb.ToString()
    if ($res.StartsWith("the") -and $res.Length -gt 6) {
        # keep stable unless exact match needed
    }
    return $res
}

function Parse-IntSafe([string]$raw) {
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    $m = [regex]::Match($raw.Replace(",", ""), "\d+")
    if ($m.Success) {
        $v = 0
        if ([int]::TryParse($m.Value, [ref]$v) -and $v -gt 0) { return $v }
    }
    return $null
}

function Parse-DoubleSafe([string]$raw) {
    if ([string]::IsNullOrWhiteSpace($raw)) { return $null }
    $v = 0.0
    if ([double]::TryParse($raw.Trim(), [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$v)) {
        return $v
    }
    return $null
}

function Split-Genres([string]$raw) {
    $list = New-Object System.Collections.Generic.List[string]
    if ([string]::IsNullOrWhiteSpace($raw) -or $raw.Trim().ToUpperInvariant() -eq "NA") { return $list }
    foreach ($p in ($raw -split ",")) {
        $g = $p.Trim()
        if ($g.Length -ge 2 -and $g.Length -le 36 -and $g.ToUpperInvariant() -ne "NA") {
            if (-not $list.Contains($g)) {
                [void]$list.Add($g)
            }
        }
        if ($list.Count -ge 4) { break }
    }
    return $list
}

function Add-Genres([System.Collections.Generic.List[string]]$target, [System.Collections.Generic.List[string]]$incoming) {
    foreach ($g in $incoming) {
        if ($target.Count -ge 4) { break }
        $exists = $false
        foreach ($t in $target) {
            if ($t.Equals($g, [System.StringComparison]::OrdinalIgnoreCase)) { $exists = $true; break }
        }
        if (-not $exists) { [void]$target.Add($g) }
    }
}

$aotyCsv = Join-Path $tmpDir "aoty.csv"
$rymRankCsv = Join-Path $tmpDir "rym_rank.csv"
$rymPopCsv = Join-Path $tmpDir "rym_pop.csv"

Download-FileSafe "https://raw.githubusercontent.com/LuizFilipeFeitosa/PISI-III/main/aoty_tratado/aoty_tratado.csv" $aotyCsv
Download-FileSafe "https://raw.githubusercontent.com/moonfaceisaac/submissionproject_clustering-and-classification-rym-top-5000-album-of-all-time-dataset/main/Dataset_inisiasi.csv" $rymRankCsv
try {
    Download-FileSafe "https://raw.githubusercontent.com/panierka/RymTop5000Albums/main/data/rym_clean1.csv" $rymPopCsv
} catch {
    Download-FileSafe "https://raw.githubusercontent.com/panierka/RymTop5000Albums/master/data/rym_clean1.csv" $rymPopCsv
}

$map = New-Object 'System.Collections.Generic.Dictionary[string, hashtable]'

# 1. Parse AOTY 5,000 Highest User Rated
$aotyRows = Import-Csv -Path $aotyCsv -Encoding UTF8
Write-Host "AOTY rows: $($aotyRows.Count)"
foreach ($row in $aotyRows) {
    $a = if ($row.artist) { $row.artist.Trim() } else { "" }
    $al = if ($row.title) { $row.title.Trim() } else { "" }
    $score = Parse-IntSafe $row.user_score
    if (-not $a -or -not $al -or $null -eq $score -or $score -lt 1 -or $score -gt 100) { continue }

    $key = "$(Normalize-Key $a)|$(Normalize-Key $al)"
    if (-not $map.ContainsKey($key)) {
        $map[$key] = @{
            artist = $a; album = $al; rym = $null; rymCount = $null; rymRank = $null
            aoty = $null; aotyCount = $null; aotyUrl = $null
            genres = (New-Object System.Collections.Generic.List[string])
        }
    }
    $e = $map[$key]
    $cnt = Parse-IntSafe $row.rating_count
    if ($null -eq $e.aoty -or ($null -ne $cnt -and ($null -eq $e.aotyCount -or $cnt -gt $e.aotyCount))) {
        $e.aoty = $score
        if ($null -ne $cnt) { $e.aotyCount = $cnt }
    }
    if ($row.album_link -and $row.album_link.StartsWith("https://www.albumoftheyear.org/album/", [System.StringComparison]::OrdinalIgnoreCase)) {
        if (-not $e.aotyUrl) { $e.aotyUrl = $row.album_link.Trim() }
    }
    Add-Genres $e.genres (Split-Genres $row.genres)
}

# 2. Parse RYM Top 5,000 All-Time (exact rymRank 1..5000)
$rymRankRows = Import-Csv -Path $rymRankCsv -Encoding UTF8
Write-Host "RYM All-Time rows: $($rymRankRows.Count)"
foreach ($row in $rymRankRows) {
    $a = if ($row.'Artist Name') { $row.'Artist Name'.Trim() } else { "" }
    $al = if ($row.Album) { $row.Album.Trim() } else { "" }
    $rating = Parse-DoubleSafe $row.'Average Rating'
    if (-not $a -or -not $al -or $null -eq $rating -or $rating -lt 0.5 -or $rating -gt 5.0) { continue }

    $key = "$(Normalize-Key $a)|$(Normalize-Key $al)"
    if (-not $map.ContainsKey($key)) {
        $map[$key] = @{
            artist = $a; album = $al; rym = $null; rymCount = $null; rymRank = $null
            aoty = $null; aotyCount = $null; aotyUrl = $null
            genres = (New-Object System.Collections.Generic.List[string])
        }
    }
    $e = $map[$key]
    $rank = Parse-IntSafe $row.Ranking
    $cnt = Parse-IntSafe $row.'Number of Ratings'
    if ($null -ne $rank -and $rank -ge 1 -and $rank -le 5000) {
        if ($null -eq $e.rymRank -or $rank -lt $e.rymRank) { $e.rymRank = $rank }
    }
    if ($null -eq $e.rym -or ($null -ne $cnt -and ($null -eq $e.rymCount -or $cnt -gt $e.rymCount))) {
        $e.rym = [Math]::Round($rating, 2)
        if ($null -ne $cnt) { $e.rymCount = $cnt }
    }
    Add-Genres $e.genres (Split-Genres $row.Genres)
}

# 3. Parse RYM Top 5,000 Most Popular (merge higher rating_count, add thousands of popular albums)
$rymPopRows = Import-Csv -Path $rymPopCsv -Encoding UTF8
Write-Host "RYM Popular rows: $($rymPopRows.Count)"
foreach ($row in $rymPopRows) {
    $a = if ($row.artist_name) { $row.artist_name.Trim() } else { "" }
    $al = if ($row.release_name) { $row.release_name.Trim() } else { "" }
    $rating = Parse-DoubleSafe $row.avg_rating
    if (-not $a -or -not $al -or $null -eq $rating -or $rating -lt 0.5 -or $rating -gt 5.0) { continue }

    $key = "$(Normalize-Key $a)|$(Normalize-Key $al)"
    if (-not $map.ContainsKey($key)) {
        $map[$key] = @{
            artist = $a; album = $al; rym = $null; rymCount = $null; rymRank = $null
            aoty = $null; aotyCount = $null; aotyUrl = $null
            genres = (New-Object System.Collections.Generic.List[string])
        }
    }
    $e = $map[$key]
    $cnt = Parse-IntSafe $row.rating_count
    if ($null -eq $e.rym -or ($null -ne $cnt -and ($null -eq $e.rymCount -or $cnt -gt $e.rymCount))) {
        $e.rym = [Math]::Round($rating, 2)
        if ($null -ne $cnt) { $e.rymCount = $cnt }
    }
    Add-Genres $e.genres (Split-Genres $row.primary_genres)
    Add-Genres $e.genres (Split-Genres $row.secondary_genres)
}

# Build compact ordered array omitting null/empty fields
$sb = New-Object System.Text.StringBuilder
[void]$sb.Append("[")
$first = $true
$total = 0; $withRym = 0; $withAoty = 0; $withBoth = 0; $withRank = 0

function Esc-Json([string]$s) {
    if ($null -eq $s) { return '""' }
    return ($s | ConvertTo-Json -Compress)
}

foreach ($e in $map.Values) {
    if ($null -eq $e.rym -and $null -eq $e.aoty) { continue }
    $total++
    if ($null -ne $e.rym) { $withRym++ }
    if ($null -ne $e.aoty) { $withAoty++ }
    if ($null -ne $e.rym -and $null -ne $e.aoty) { $withBoth++ }
    if ($null -ne $e.rymRank) { $withRank++ }

    if (-not $first) { [void]$sb.Append(",") }
    $first = $false

    [void]$sb.Append('{"artist":').Append((Esc-Json $e.artist))
    [void]$sb.Append(',"album":').Append((Esc-Json $e.album))
    if ($null -ne $e.rym) { [void]$sb.Append(',"rym":').Append($e.rym.ToString("0.00", [System.Globalization.CultureInfo]::InvariantCulture)) }
    if ($null -ne $e.rymCount) { [void]$sb.Append(',"rymCount":').Append($e.rymCount) }
    if ($null -ne $e.rymRank) { [void]$sb.Append(',"rymRank":').Append($e.rymRank) }
    if ($null -ne $e.aoty) { [void]$sb.Append(',"aoty":').Append($e.aoty) }
    if ($null -ne $e.aotyCount) { [void]$sb.Append(',"aotyCount":').Append($e.aotyCount) }
    if ($e.aotyUrl) { [void]$sb.Append(',"aotyUrl":').Append((Esc-Json $e.aotyUrl)) }
    if ($e.genres.Count -gt 0) {
        [void]$sb.Append(',"genres":[')
        for ($i = 0; $i -lt $e.genres.Count; $i++) {
            if ($i -gt 0) { [void]$sb.Append(',') }
            [void]$sb.Append((Esc-Json $e.genres[$i]))
        }
        [void]$sb.Append(']')
    }
    [void]$sb.Append('}')
}
[void]$sb.Append("]")

[System.IO.File]::WriteAllText($outPath, $sb.ToString(), (New-Object System.Text.UTF8Encoding($false)))
Remove-Item $tmpDir -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "=== SYNC COMPLETE ==="
Write-Host "Output: $outPath ($((Get-Item $outPath).Length) bytes)"
Write-Host "Total unique albums: $total | With RYM: $withRym (ranked: $withRank) | With AOTY: $withAoty | Both RYM+AOTY: $withBoth"

Write-Host "=== Spot Check ==="
$spot = @(
    @{ a = "Kendrick Lamar"; al = "To Pimp a Butterfly" },
    @{ a = "Radiohead"; al = "OK Computer" },
    @{ a = "Radiohead"; al = "Kid A" },
    @{ a = "Radiohead"; al = "In Rainbows" },
    @{ a = "Kanye West"; al = "My Beautiful Dark Twisted Fantasy" },
    @{ a = "Lana Del Rey"; al = "Norman Fucking Rockwell!" },
    @{ a = "Frank Ocean"; al = "Blonde" },
    @{ a = "Taylor Swift"; al = "1989" }
)
foreach ($s in $spot) {
    $k = "$(Normalize-Key $s.a)|$(Normalize-Key $s.al)"
    if ($map.ContainsKey($k)) {
        $e = $map[$k]
        Write-Host ("  {0} - {1} => RYM={2} (#{3}, {4} ratings) | AOTY={5} ({6} ratings) | Url={7}" -f $e.artist, $e.album, $e.rym, $e.rymRank, $e.rymCount, $e.aoty, $e.aotyCount, ([bool]$e.aotyUrl))
    } else {
        Write-Host ("  {0} - {1} => NOT FOUND" -f $s.a, $s.al)
    }
}
