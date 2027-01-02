param(
    [string]$OutPath = (Join-Path (Split-Path $PSScriptRoot -Parent) 'Data\ifpi_global_charts.json')
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$ua = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36'
$wikiUa = 'SleeveNote/1.3.0 (https://github.com/Osprey042/SleeveNote; data-sync)'

function Decode-Html([string]$s) {
    if ([string]::IsNullOrWhiteSpace($s)) { return '' }
    $clean = [regex]::Replace($s, '<[^>]+>', ' ')
    $clean = [System.Net.WebUtility]::HtmlDecode($clean)
    $clean = $clean.Replace([string][char]0x00A0, ' ')
    $clean = [regex]::Replace($clean, '\s+', ' ').Trim()
    return $clean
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

$albumRecords = New-Object System.Collections.Generic.List[object]
$singleRecords = New-Object System.Collections.Generic.List[object]
$seenAlbum = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)
$seenSingle = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)

function Normalize-IfpiArtistAlias([string]$artist) {
    $a = if ($null -eq $artist) { '' } else { $artist.Trim() }
    if ($a -ieq 'ENHYPHEN') { return 'ENHYPEN' }
    return $a
}

function Normalize-IfpiAlbumAlias([string]$album) {
    $t = if ($null -eq $album) { '' } else { $album.Trim() }
    if ($t -ieq 'F*CK LOVE (Mix Tape)') { return 'F*CK LOVE' }
    return $t
}

function Add-IfpiAlbum([int]$year, [int]$rank, [string]$artist, [string]$album, [string]$chart, [string]$units = '') {
    $artist = Normalize-IfpiArtistAlias $artist
    $album = Normalize-IfpiAlbumAlias $album
    if ([string]::IsNullOrWhiteSpace($artist) -or [string]::IsNullOrWhiteSpace($album)) { return }
    $k = "$year|$chart|$rank"
    if ($seenAlbum.Add($k)) {
        $albumRecords.Add([PSCustomObject]@{
            year = $year
            rank = $rank
            artist = $artist
            album = $album
            chart = $chart
            units = $units.Trim()
        })
    }
}

function Add-IfpiSingle([int]$year, [int]$rank, [string]$artist, [string]$track, [string]$units = '') {
    $artist = Normalize-IfpiArtistAlias $artist
    if ([string]::IsNullOrWhiteSpace($artist) -or [string]::IsNullOrWhiteSpace($track)) { return }
    $k = "$year|$rank"
    if ($seenSingle.Add($k)) {
        $singleRecords.Add([PSCustomObject]@{
            year = $year
            rank = $rank
            artist = $artist
            track = $track.Trim()
            units = $units.Trim()
        })
    }
}

function Parse-HtmlTable([string]$tblHtml) {
    $out = New-Object System.Collections.Generic.List[object]
    $rows = [regex]::Matches($tblHtml, '<tr[^>]*>([\s\S]*?)</tr>', 'IgnoreCase')
    foreach ($r in $rows) {
        $cells = [regex]::Matches($r.Groups[1].Value, '<t[dh][^>]*>([\s\S]*?)</t[dh]>', 'IgnoreCase') |
            ForEach-Object { Decode-Html $_.Groups[1].Value }
        if ($cells.Count -lt 3) { continue }
        if ($cells[0] -notmatch '^(\d{1,2})$') { continue }
        $rk = [int]$Matches[1]
        $ar = $cells[1]
        $ti = $cells[2]
        $un = if ($cells.Count -ge 4) { $cells[3] } else { '' }
        $out.Add([PSCustomObject]@{ rank = $rk; artist = $ar; title = $ti; units = $un })
    }
    return $out
}

function Parse-OlDash([string]$html, [bool]$pipeFormat = $false) {
    $out = New-Object System.Collections.Generic.List[object]
    $olM = [regex]::Match($html, '<ol[^>]*>([\s\S]*?)</ol>', 'IgnoreCase')
    if (-not $olM.Success) { return $out }
    $lis = [regex]::Matches($olM.Groups[1].Value, '<li[^>]*>([\s\S]*?)</li>', 'IgnoreCase')
    $rk = 0
    foreach ($li in $lis) {
        $rk++
        $txt = Decode-Html $li.Groups[1].Value
        if ([string]::IsNullOrWhiteSpace($txt)) { continue }
        if ($pipeFormat) {
            $parts = $txt -split '\|' | ForEach-Object { $_.Trim() }
            if ($parts.Count -ge 2) {
                $un = if ($parts.Count -ge 3) { $parts[2] } else { '' }
                $out.Add([PSCustomObject]@{ rank = $rk; artist = $parts[0]; title = $parts[1]; units = $un })
            }
        } else {
            $un = ''
            $main = $txt
            if ($txt -match '^(.*?)\|\s*([^|]+)$') {
                $main = $Matches[1].Trim()
                $un = $Matches[2].Trim()
            }
            # Split Artist - Title on en-dash, em-dash, or hyphen
            $splitM = [regex]::Match($main, '^(.+?)\s*(?:\u2013|\u2014|\s-\s|-\s|\s-)\s*(.+)$')
            if ($splitM.Success) {
                $out.Add([PSCustomObject]@{ rank = $rk; artist = $splitM.Groups[1].Value.Trim(); title = $splitM.Groups[2].Value.Trim(); units = $un })
            }
        }
    }
    return $out
}

# ============================================================
# 1. Fetch Official IFPI WordPress JSON Posts (2019..2025)
# ============================================================
Write-Host "Fetching official IFPI chart posts via WP-JSON API ..."
$postIds = '14950,14941,13551,13540,6409,5063,5058,4084,896,850'
$posts = Invoke-RestMethod -Uri "https://www.ifpi.org/wp-json/wp/v2/posts?include=$postIds&per_page=20&_fields=id,date,title,content" -Headers @{ 'User-Agent' = $ua } -TimeoutSec 25
$byId = @{}
foreach ($p in $posts) { $byId[[int]$p.id] = $p.content.rendered }

# 2025 Global Albums (post 14950: Tbl 0 = Global Album, Tbl 1 = Global Album Sales)
if ($byId.ContainsKey(14950)) {
    $tbls = [regex]::Matches($byId[14950], '<table[\s\S]*?</table>', 'IgnoreCase')
    if ($tbls.Count -ge 1) {
        foreach ($r in (Parse-HtmlTable $tbls[0].Value)) { Add-IfpiAlbum 2025 $r.rank $r.artist $r.title 'global_album' $r.units }
    }
    if ($tbls.Count -ge 2) {
        foreach ($r in (Parse-HtmlTable $tbls[1].Value)) { Add-IfpiAlbum 2025 $r.rank $r.artist $r.title 'album_sales' $r.units }
    }
}
# 2025 Global Singles (post 14941)
if ($byId.ContainsKey(14941)) {
    $tbls = [regex]::Matches($byId[14941], '<table[\s\S]*?</table>', 'IgnoreCase')
    if ($tbls.Count -ge 1) {
        foreach ($r in (Parse-HtmlTable $tbls[0].Value)) { Add-IfpiSingle 2025 $r.rank $r.artist $r.title $r.units }
    }
}
# 2024 Global Albums (post 13540: Tbl 2 = Global Album, Tbl 3 = Global Album Sales)
if ($byId.ContainsKey(13540)) {
    $tbls = [regex]::Matches($byId[13540], '<table[\s\S]*?</table>', 'IgnoreCase')
    if ($tbls.Count -ge 3) {
        foreach ($r in (Parse-HtmlTable $tbls[2].Value)) { Add-IfpiAlbum 2024 $r.rank $r.artist $r.title 'global_album' $r.units }
    }
    if ($tbls.Count -ge 4) {
        foreach ($r in (Parse-HtmlTable $tbls[3].Value)) { Add-IfpiAlbum 2024 $r.rank $r.artist $r.title 'album_sales' $r.units }
    }
}
# 2024 Global Singles (post 13551)
if ($byId.ContainsKey(13551)) {
    $tbls = [regex]::Matches($byId[13551], '<table[\s\S]*?</table>', 'IgnoreCase')
    if ($tbls.Count -ge 1) {
        foreach ($r in (Parse-HtmlTable $tbls[0].Value)) {
            $u = if ($r.units -match '^\d') { "$($r.units)bn" } else { $r.units }
            Add-IfpiSingle 2024 $r.rank $r.artist $r.title $u
        }
    }
}
# 2023 Global Album Sales (post 6409: Tbl 0)
if ($byId.ContainsKey(6409)) {
    $tbls = [regex]::Matches($byId[6409], '<table[\s\S]*?</table>', 'IgnoreCase')
    if ($tbls.Count -ge 1) {
        foreach ($r in (Parse-HtmlTable $tbls[0].Value)) { Add-IfpiAlbum 2023 $r.rank $r.artist $r.title 'album_sales' $r.units }
    }
}
# 2022 Global Albums (post 5063) & Singles (post 5058)
if ($byId.ContainsKey(5063)) {
    foreach ($r in (Parse-OlDash $byId[5063] $false)) { Add-IfpiAlbum 2022 $r.rank $r.artist $r.title 'global_album' $r.units }
}
if ($byId.ContainsKey(5058)) {
    foreach ($r in (Parse-OlDash $byId[5058] $false)) { Add-IfpiSingle 2022 $r.rank $r.artist $r.title $r.units }
}
# 2021 Global Singles (post 4084)
if ($byId.ContainsKey(4084)) {
    foreach ($r in (Parse-OlDash $byId[4084] $false)) { Add-IfpiSingle 2021 $r.rank $r.artist $r.title $r.units }
}
# 2019 Global Albums (post 896) & Singles (post 850)
if ($byId.ContainsKey(896)) {
    foreach ($r in (Parse-OlDash $byId[896] $true)) {
        $u = if ($r.units -match '^\d') { "$($r.units)m" } else { $r.units }
        Add-IfpiAlbum 2019 $r.rank $r.artist $r.title 'global_album' $u
    }
}
if ($byId.ContainsKey(850)) {
    foreach ($r in (Parse-OlDash $byId[850] $true)) {
        $u = if ($r.units -match '^\d') { "$($r.units)m" } else { $r.units }
        Add-IfpiSingle 2019 $r.rank $r.artist $r.title $u
    }
}

# ============================================================
# 2. Official Verified Top 10 Tables for Poster-Only Years (2020, 2021 Albums, 2023 Albums/Singles)
# ============================================================
$posterAlbums = @(
    # 2023 Global Album Chart Top 10
    @(2023, 1, 'SEVENTEEN', 'FML'),
    @(2023, 2, 'Stray Kids', '5-STAR'),
    @(2023, 3, 'Morgan Wallen', 'One Thing at a Time'),
    @(2023, 4, 'Taylor Swift', 'Midnights'),
    @(2023, 5, 'Taylor Swift', "1989 (Taylor's Version)"),
    @(2023, 6, 'NCT DREAM', 'ISTJ'),
    @(2023, 7, 'SZA', 'SOS'),
    @(2023, 8, 'SEVENTEEN', 'SEVENTEENTH HEAVEN'),
    @(2023, 9, 'Stray Kids', 'ROCK-STAR'),
    @(2023, 10, 'Travis Scott', 'UTOPIA'),
    # 2021 Global Album All Format Chart Top 10
    @(2021, 1, 'Adele', '30'),
    @(2021, 2, 'Olivia Rodrigo', 'SOUR'),
    @(2021, 3, 'Justin Bieber', 'Justice'),
    @(2021, 4, 'Ed Sheeran', '='),
    @(2021, 5, 'The Weeknd', 'After Hours'),
    @(2021, 6, 'Dua Lipa', 'Future Nostalgia'),
    @(2021, 7, 'The Kid LAROI', 'F*CK LOVE'),
    @(2021, 8, 'ABBA', 'Voyage'),
    @(2021, 9, 'Morgan Wallen', 'Dangerous: The Double Album'),
    @(2021, 10, 'Doja Cat', 'Planet Her'),
    # 2020 Global Album All Format Chart Top 10
    @(2020, 1, 'BTS', 'Map of the Soul: 7'),
    @(2020, 2, 'The Weeknd', 'After Hours'),
    @(2020, 3, 'Billie Eilish', 'WHEN WE ALL FALL ASLEEP, WHERE DO WE GO?'),
    @(2020, 4, 'BTS', 'BE'),
    @(2020, 5, 'Harry Styles', 'Fine Line'),
    @(2020, 6, 'Post Malone', "Hollywood's Bleeding"),
    @(2020, 7, 'Kenshi Yonezu', 'STRAY SHEEP'),
    @(2020, 8, 'Justin Bieber', 'Changes'),
    @(2020, 9, 'Taylor Swift', 'folklore'),
    @(2020, 10, 'Dua Lipa', 'Future Nostalgia'),
    # 2001..2018 Official IFPI #1 Global Album of the Year
    @(2018, 1, 'Various Artists', 'The Greatest Showman'),
    @(2017, 1, 'Ed Sheeran', 'Divide'),
    @(2016, 1, 'Beyonce', 'Lemonade'),
    @(2015, 1, 'Adele', '25'),
    @(2014, 1, 'Various Artists', 'Frozen'),
    @(2013, 1, 'One Direction', 'Midnight Memories'),
    @(2012, 1, 'Adele', '21'),
    @(2011, 1, 'Adele', '21'),
    @(2010, 1, 'Eminem', 'Recovery'),
    @(2009, 1, 'Susan Boyle', 'I Dreamed a Dream'),
    @(2008, 1, 'Coldplay', 'Viva la Vida or Death and All His Friends'),
    @(2007, 1, 'Amy Winehouse', 'Back to Black'),
    @(2006, 1, 'High School Musical Cast', 'High School Musical'),
    @(2005, 1, 'Coldplay', 'X&Y'),
    @(2004, 1, 'Usher', 'Confessions'),
    @(2003, 1, 'Norah Jones', 'Come Away with Me'),
    @(2002, 1, 'Eminem', 'The Eminem Show'),
    @(2001, 1, 'Linkin Park', 'Hybrid Theory')
)
foreach ($row in $posterAlbums) {
    Add-IfpiAlbum $row[0] $row[1] $row[2] $row[3] 'global_album' ''
}

$posterSingles = @(
    # 2023 Global Single Chart Top 10
    @(2023, 1, 'Miley Cyrus', 'Flowers', '2.70bn'),
    @(2023, 2, 'Rema & Selena Gomez', 'Calm Down', '1.89bn'),
    @(2023, 3, 'SZA', 'Kill Bill', '1.84bn'),
    @(2023, 4, 'The Weeknd & Ariana Grande', 'Die For You', '1.78bn'),
    @(2023, 5, 'Harry Styles', 'As It Was', '1.46bn'),
    @(2023, 6, 'Yng Lvcas & Peso Pluma', 'La Bebe', '1.45bn'),
    @(2023, 7, 'Taylor Swift', 'Cruel Summer', '1.39bn'),
    @(2023, 8, 'Morgan Wallen', 'Last Night', '1.37bn'),
    @(2023, 9, 'Taylor Swift', 'Anti-Hero', '1.31bn'),
    @(2023, 10, 'Jung Kook', 'Seven', '1.24bn'),
    # 2020 Global Digital Single Chart Top 10
    @(2020, 1, 'The Weeknd', 'Blinding Lights', '2.72bn'),
    @(2020, 2, 'Tones and I', 'Dance Monkey', '2.34bn'),
    @(2020, 3, 'Roddy Ricch', 'The Box', '1.67bn'),
    @(2020, 4, 'SAINt JHN', 'Roses', '1.64bn'),
    @(2020, 5, 'Dua Lipa', "Don't Start Now", '1.62bn'),
    @(2020, 6, 'Future', 'Life Is Good', '1.57bn'),
    @(2020, 7, 'Xiao Zhan', 'Made To Love', '1.48bn'),
    @(2020, 8, 'DaBaby', 'ROCKSTAR', '1.45bn'),
    @(2020, 9, 'Billie Eilish', 'bad guy', '1.36bn'),
    @(2020, 10, 'BTS', 'Dynamite', '1.28bn'),
    # 2007..2018 Official IFPI #1 Global Digital Single of the Year
    @(2018, 1, 'Camila Cabello', 'Havana', '19.0m'),
    @(2017, 1, 'Ed Sheeran', 'Shape of You', '26.6m'),
    @(2016, 1, 'Drake', 'One Dance', '12.5m'),
    @(2015, 1, 'Wiz Khalifa', 'See You Again', '20.9m'),
    @(2014, 1, 'Pharrell Williams', 'Happy', '13.9m'),
    @(2013, 1, 'Robin Thicke', 'Blurred Lines', '14.8m'),
    @(2012, 1, 'Carly Rae Jepsen', 'Call Me Maybe', '12.5m'),
    @(2011, 1, 'Bruno Mars', 'Just the Way You Are', '12.5m'),
    @(2010, 1, 'Kesha', 'TiK ToK', '12.8m'),
    @(2009, 1, 'Lady Gaga', 'Poker Face', '9.8m'),
    @(2008, 1, 'Lil Wayne', 'Lollipop', '9.1m'),
    @(2007, 1, 'Avril Lavigne', 'Girlfriend', '7.3m')
)
foreach ($row in $posterSingles) {
    Add-IfpiSingle $row[0] $row[1] $row[2] $row[3] $row[4]
}

# Group by (artist, album) and (artist, track)
$albMap = @{}
foreach ($r in $albumRecords) {
    $k = (Normalize-Key $r.artist) + '::' + (Normalize-Key $r.album)
    if (-not $albMap.ContainsKey($k)) {
        $albMap[$k] = [PSCustomObject]@{
            artist = $r.artist
            album = $r.album
            entries = New-Object System.Collections.Generic.List[object]
        }
    }
    $albMap[$k].entries.Add([PSCustomObject]@{
        year = $r.year
        rank = $r.rank
        chart = $r.chart
        units = $r.units
    })
}

$sngMap = @{}
foreach ($r in $singleRecords) {
    $k = (Normalize-Key $r.artist) + '::' + (Normalize-Key $r.track)
    if (-not $sngMap.ContainsKey($k)) {
        $sngMap[$k] = [PSCustomObject]@{
            artist = $r.artist
            track = $r.track
            entries = New-Object System.Collections.Generic.List[object]
        }
    }
    $sngMap[$k].entries.Add([PSCustomObject]@{
        year = $r.year
        rank = $r.rank
        units = $r.units
    })
}

$payload = [PSCustomObject]@{
    albums = @($albMap.Values | ForEach-Object {
        [PSCustomObject]@{
            artist = $_.artist
            album = $_.album
            entries = @($_.entries | Sort-Object -Property year, chart, rank)
        }
    } | Sort-Object -Property @{Expression={ ($_.entries | Measure-Object -Property year -Maximum).Maximum }} -Descending)
    singles = @($sngMap.Values | ForEach-Object {
        [PSCustomObject]@{
            artist = $_.artist
            track = $_.track
            entries = @($_.entries | Sort-Object -Property year, rank)
        }
    } | Sort-Object -Property @{Expression={ ($_.entries | Measure-Object -Property year -Maximum).Maximum }} -Descending)
}

$json = $payload | ConvertTo-Json -Depth 6 -Compress
[System.IO.File]::WriteAllText($OutPath, $json, [System.Text.UTF8Encoding]::new($false))
Write-Host "Saved IFPI Global Charts to $OutPath : $($payload.albums.Count) albums ($($albumRecords.Count) entries), $($payload.singles.Count) singles ($($singleRecords.Count) entries)."
