# sync_grammy_details.ps1
# Enriches Data/grammy_albums.json so every Grammy-awarded album has complete, verified
# `entries` matching official Wikipedia data (never fabricating nominations or wins).
# Sources:
#   1. en:List_of_awards_and_nominations_received_by_<Artist> (Grammy Awards table, exact ceremony year)
#   2. en:<Ceremony>th_Annual_Grammy_Awards (modern wikitable & classic dl/ul formats)
# Strictly excludes Latin Grammy, Grammy Hall of Fame, Lifetime Achievement, MusiCares.

[CmdletBinding()]
param(
    [string]$DataPath = "",
    [string]$OutPath = "",
    [int]$DelayMs = 180,
    [switch]$ForceAll
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($DataPath)) { $DataPath = Join-Path $scriptDir "..\Data\grammy_albums.json" }
if ([string]::IsNullOrWhiteSpace($OutPath)) { $OutPath = $DataPath }

$UserAgent = "SleeveNote/1.6.0 (https://github.com/Osprey042/SleeveNote; data-sync)"

function Invoke-WikiParse([string]$Title) {
    $url = "https://en.wikipedia.org/w/api.php?action=parse&prop=text&format=json&redirects=1&page=" + [Uri]::EscapeDataString($Title)
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        try {
            $resp = Invoke-RestMethod -Uri $url -Headers @{ "User-Agent" = $UserAgent } -TimeoutSec 30
            if ($resp.error) {
                if ($resp.error.code -eq "missingtitle") { return $null }
                return $null
            }
            if ($resp.parse -and $resp.parse.text -and $resp.parse.text.'*') {
                return [string]$resp.parse.text.'*'
            }
            return $null
        } catch {
            $status = $null
            if ($_.Exception.Response -and $_.Exception.Response.StatusCode) {
                $status = [int]$_.Exception.Response.StatusCode
            }
            if ($attempt -lt 4 -and ($status -eq 429 -or $status -ge 500 -or $null -eq $status)) {
                Start-Sleep -Milliseconds (1200 * $attempt)
                continue
            }
            return $null
        }
    }
    return $null
}

function Clean-Text([string]$Html) {
    if ([string]::IsNullOrEmpty($Html)) { return "" }
    $t = $Html
    $t = [regex]::Replace($t, '(?is)<style[^>]*>.*?</style>', ' ')
    $t = [regex]::Replace($t, '(?is)<script[^>]*>.*?</script>', ' ')
    $t = [regex]::Replace($t, '(?is)<sup[^>]*>.*?</sup>', '')
    $t = [regex]::Replace($t, '(?is)<span[^>]*class="mw-editsection"[^>]*>.*?</span>', '')
    $t = [regex]::Replace($t, '(?is)<br\s*/?>', ' ')
    $t = [regex]::Replace($t, '(?is)<[^>]+>', '')
    $t = [System.Net.WebUtility]::HtmlDecode($t)
    $t = $t -replace '\u200E|\u200F|\uFEFF|\u00A0', ' '
    $t = $t -replace '\[[^\]]{1,8}\]', ''
    $t = $t -replace '‡|†', ''
    $t = [regex]::Replace($t, '\s+', ' ').Trim()
    return $t
}

function Norm-Key([string]$S) {
    if ([string]::IsNullOrWhiteSpace($S)) { return "" }
    $fd = $S.Normalize([System.Text.NormalizationForm]::FormD)
    $sb = New-Object System.Text.StringBuilder($fd.Length)
    foreach ($ch in $fd.ToCharArray()) {
        if ([System.Globalization.CharUnicodeInfo]::GetUnicodeCategory($ch) -ne [System.Globalization.UnicodeCategory]::NonSpacingMark) {
            [void]$sb.Append($ch)
        }
    }
    $r = $sb.ToString().ToLowerInvariant()
    $r = $r -replace '&', ' and '
    $r = [regex]::Replace($r, '[^\p{L}\p{Nd}\s]', ' ')
    $r = [regex]::Replace($r, '\s+', ' ').Trim()
    if ($r.StartsWith("the ") -and $r.Length -gt 4) { $r = $r.Substring(4) }
    return $r
}

function Expand-HtmlTable([string]$TableHtml) {
    $grid = New-Object System.Collections.Generic.List[object]
    $rowMatches = [regex]::Matches($TableHtml, '(?is)<tr\b[^>]*>(.*?)</tr>')
    $rowIdx = 0
    foreach ($rm in $rowMatches) {
        while ($grid.Count -le $rowIdx) { $grid.Add((New-Object System.Collections.Generic.List[object])) }
        $curRow = $grid[$rowIdx]
        $colIdx = 0
        $cellMatches = [regex]::Matches($rm.Groups[1].Value, '(?is)<(th|td)\b([^>]*)>(.*?)</\1>')
        foreach ($cm in $cellMatches) {
            while ($colIdx -lt $curRow.Count -and $null -ne $curRow[$colIdx]) { $colIdx++ }
            $attrs = $cm.Groups[2].Value
            $inner = $cm.Groups[3].Value
            $rs = 1; $cs = 1
            $rsM = [regex]::Match($attrs, '(?i)rowspan\s*=\s*["'']?(\d+)')
            if ($rsM.Success) { $rs = [Math]::Max(1, [Math]::Min(60, [int]$rsM.Groups[1].Value)) }
            $csM = [regex]::Match($attrs, '(?i)colspan\s*=\s*["'']?(\d+)')
            if ($csM.Success) { $cs = [Math]::Max(1, [Math]::Min(30, [int]$csM.Groups[1].Value)) }
            $cellObj = @{ Tag = $cm.Groups[1].Value.ToLowerInvariant(); Html = $inner; Text = Clean-Text $inner }
            for ($r = 0; $r -lt $rs; $r++) {
                $targetR = $rowIdx + $r
                while ($grid.Count -le $targetR) { $grid.Add((New-Object System.Collections.Generic.List[object])) }
                $tRow = $grid[$targetR]
                for ($c = 0; $c -lt $cs; $c++) {
                    $targetC = $colIdx + $c
                    while ($tRow.Count -le $targetC) { $tRow.Add($null) }
                    if ($null -eq $tRow[$targetC]) { $tRow[$targetC] = $cellObj }
                }
            }
            $colIdx += $cs
        }
        $rowIdx++
    }
    return $grid
}

$CategoryZhMap = @{
    "album of the year" = "年度专辑"
    "record of the year" = "年度制作"
    "song of the year" = "年度歌曲"
    "best new artist" = "最佳新人"
    "best pop vocal album" = "最佳流行演唱专辑"
    "best pop album" = "最佳流行专辑"
    "best pop solo performance" = "最佳流行独唱表演"
    "best pop duo/group performance" = "最佳流行组合/合唱表演"
    "best pop performance by a duo or group with vocals" = "最佳流行组合/合唱表演"
    "best pop collaboration with vocals" = "最佳流行合唱表演"
    "best female pop vocal performance" = "最佳流行女歌手"
    "best male pop vocal performance" = "最佳流行男歌手"
    "best pop vocal performance, female" = "最佳流行女歌手"
    "best pop vocal performance, male" = "最佳流行男歌手"
    "best pop instrumental performance" = "最佳流行器乐表演"
    "best pop vocal performance" = "最佳流行演唱表演"
    "best performance by a vocal group" = "最佳人声组合表演"
    "best contemporary (r&r) vocal performance, male" = "最佳当代男歌手"
    "best contemporary (r&r) vocal performance, female" = "最佳当代女歌手"
    "best contemporary song" = "最佳当代歌曲"
    "best contemporary album" = "最佳当代专辑"
    "best traditional pop vocal album" = "最佳传统流行演唱专辑"
    "best dance/electronic album" = "最佳舞曲/电子专辑"
    "best dance/electronica album" = "最佳舞曲/电子专辑"
    "best electronic/dance album" = "最佳舞曲/电子专辑"
    "best dance/electronic recording" = "最佳舞曲/电子制作"
    "best dance recording" = "最佳舞曲制作"
    "best dance pop recording" = "最佳舞曲流行制作"
    "best rock album" = "最佳摇滚专辑"
    "best rock performance" = "最佳摇滚表演"
    "best rock performance by a duo or group with vocal" = "最佳摇滚组合表演"
    "best male rock vocal performance" = "最佳摇滚男歌手"
    "best female rock vocal performance" = "最佳摇滚女歌手"
    "best rock vocal performance, male" = "最佳摇滚男歌手"
    "best rock vocal performance, female" = "最佳摇滚女歌手"
    "best rock vocal performance, solo" = "最佳摇滚独唱表演"
    "best solo rock vocal performance" = "最佳摇滚独唱表演"
    "best rock instrumental performance" = "最佳摇滚器乐表演"
    "best rock song" = "最佳摇滚歌曲"
    "best hard rock performance" = "最佳硬摇滚表演"
    "best hard rock/metal performance" = "最佳硬摇滚/金属表演"
    "best metal performance" = "最佳金属表演"
    "best alternative music album" = "最佳另类音乐专辑"
    "best alternative music performance" = "最佳另类音乐表演"
    "best r&b album" = "最佳 R&B 专辑"
    "best progressive r&b album" = "最佳前卫 R&B 专辑"
    "best urban contemporary album" = "最佳当代都市专辑"
    "best contemporary r&b album" = "最佳当代 R&B 专辑"
    "best r&b performance" = "最佳 R&B 表演"
    "best r&b performance by a duo or group with vocals" = "最佳 R&B 组合表演"
    "best r&b performance by a duo or group with vocal" = "最佳 R&B 组合表演"
    "best traditional r&b performance" = "最佳传统 R&B 表演"
    "best traditional r&b vocal performance" = "最佳传统 R&B 演唱表演"
    "best male r&b vocal performance" = "最佳 R&B 男歌手"
    "best female r&b vocal performance" = "最佳 R&B 女歌手"
    "best r&b vocal performance, male" = "最佳 R&B 男歌手"
    "best r&b vocal performance, female" = "最佳 R&B 女歌手"
    "best r&b song" = "最佳 R&B 歌曲"
    "best rhythm & blues song" = "最佳 R&B 歌曲"
    "best rhythm & blues recording" = "最佳 R&B 制作"
    "best rhythm & blues vocal performance, male" = "最佳 R&B 男歌手"
    "best rhythm & blues vocal performance, female" = "最佳 R&B 女歌手"
    "best rap album" = "最佳说唱专辑"
    "best rap performance" = "最佳说唱表演"
    "best rap solo performance" = "最佳说唱独唱表演"
    "best rap performance by a duo or group" = "最佳说唱组合表演"
    "best melodic rap performance" = "最佳旋律说唱表演"
    "best rap/sung collaboration" = "最佳说唱/演唱合作"
    "best rap/sung performance" = "最佳说唱/演唱合作"
    "best rap song" = "最佳说唱歌曲"
    "best country album" = "最佳乡村专辑"
    "best country solo performance" = "最佳乡村独唱表演"
    "best country duo/group performance" = "最佳乡村组合/合唱表演"
    "best country song" = "最佳乡村歌曲"
    "best female country vocal performance" = "最佳乡村女歌手"
    "best male country vocal performance" = "最佳乡村男歌手"
    "best musica urbana album" = "最佳拉丁都市专辑"
    "best música urbana album" = "最佳拉丁都市专辑"
    "best latin rock or alternative album" = "最佳拉丁摇滚/另类专辑"
    "best latin rock, urban or alternative album" = "最佳拉丁摇滚/都市/另类专辑"
    "best latin pop album" = "最佳拉丁流行专辑"
    "best latin pop, rock or urban album" = "最佳拉丁流行/摇滚/都市专辑"
    "best jazz vocal album" = "最佳爵士演唱专辑"
    "best jazz instrumental album" = "最佳爵士器乐专辑"
    "best americana album" = "最佳美式根源专辑"
    "best americana performance" = "最佳美式根源表演"
    "best american roots song" = "最佳美式根源歌曲"
    "best folk album" = "最佳民谣专辑"
    "best contemporary folk album" = "最佳当代民谣专辑"
    "best contemporary folk recording" = "最佳当代民谣制作"
    "best global music performance" = "最佳全球音乐表演"
    "best global music album" = "最佳全球音乐专辑"
    "best music video" = "最佳音乐录影带"
    "best short form music video" = "最佳短篇音乐录影带"
    "best long form music video" = "最佳长篇音乐录影带"
    "best music video, short form" = "最佳短篇音乐录影带"
    "best music video, long form" = "最佳长篇音乐录影带"
    "best music film" = "最佳音乐电影"
    "best video, short form" = "最佳短篇音乐录影带"
    "best video, long form" = "最佳长篇音乐录影带"
    "video of the year" = "年度音乐录影带"
    "best engineered album, non-classical" = "最佳非古典工程专辑"
    "best engineered recording - non-classical" = "最佳非古典工程制作"
    "best engineered recording – non-classical" = "最佳非古典工程制作"
    "best engineered recording, non-classical" = "最佳非古典工程制作"
    "best engineered recording - popular" = "最佳流行工程制作"
    "best engineered recording – popular" = "最佳流行工程制作"
    "best engineered recording" = "最佳工程制作"
    "best recording package" = "最佳唱片包装"
    "best album cover" = "最佳专辑封面"
    "best album cover - graphic arts" = "最佳专辑封面设计"
    "best album cover, graphic arts" = "最佳专辑封面设计"
    "best boxed or special limited edition package" = "最佳限量包装"
    "best album notes" = "最佳专辑内页文案"
    "best score soundtrack for visual media" = "最佳视觉媒体配乐专辑"
    "best score soundtrack album for motion picture, television or other visual media" = "最佳视觉媒体配乐专辑"
    "best album of original score written for a motion picture or a television special" = "最佳电影/电视原创配乐"
    "best song written for visual media" = "最佳视觉媒体歌曲"
    "best song written specifically for a motion picture or for television" = "最佳电影/电视歌曲"
    "best remixed recording" = "最佳混音制作"
    "best remixed recording, non-classical" = "最佳非古典混音制作"
    "remixer of the year, non-classical" = "年度非古典混音师"
    "producer of the year, non-classical" = "年度非古典制作人"
    "producer of the year" = "年度制作人"
    "best arrangement accompanying vocalist(s)" = "最佳伴唱编曲"
    "best arrangement accompanying vocalist(s) or instrumentalist(s)" = "最佳伴唱/伴奏编曲"
    "best arrangement accompanying vocalists" = "最佳伴唱编曲"
    "best arrangement of voices" = "最佳人声编曲"
    "best contemporary group performance (vocal or instrumental)" = "最佳当代组合表演"
    "best contemporary vocal performance by a duo, group or chorus" = "最佳当代人声组合表演"
    "best global musical performance" = "最佳全球音乐表演"
    "best inspirational performance" = "最佳励志表演"
    "best instrumental composition" = "最佳器乐作曲"
    "best original score written for a motion picture or a television special" = "最佳电影/电视原创配乐"
    "best pop performance by a duo or group" = "最佳流行组合/合唱表演"
    "best pop vocal performance by a duo or group" = "最佳流行组合/合唱表演"
    "best producer of the year" = "年度制作人"
    "best recording for children" = "最佳儿童唱片"
    "best urban/alternative performance" = "最佳都市/另类表演"
    "best urban contemporary performance" = "最佳当代都市表演"
    "best instrumental arrangement accompanying vocalist(s)" = "最佳伴唱器乐编曲"
    "best arrangement, instrumental or a cappella" = "最佳器乐/无伴奏编曲"
    "best arrangement, instruments and vocals" = "最佳器乐与人声编曲"
    "best surround sound album" = "最佳环绕声专辑"
    "best immersive audio album" = "最佳沉浸式音频专辑"
    "best spoken word album" = "最佳口语专辑"
    "best audio book, narration & storytelling recording" = "最佳有声书/旁白制作"
    "best song written for a motion picture, television or other visual media" = "最佳影视歌曲"
    "best compilation soundtrack for visual media" = "最佳视觉媒体合辑原声带"
    "best historical album" = "最佳历史专辑"
    "best world music album" = "最佳世界音乐专辑"
    "best new age album" = "最佳新世纪专辑"
    "best gospel performance/song" = "最佳福音表演/歌曲"
    "best contemporary blues album" = "最佳当代布鲁斯专辑"
    "best reggae album" = "最佳雷鬼专辑"
    "best dance/electronic recording " = "最佳舞曲/电子制作"
}

function Translate-Cat([string]$Raw) {
    $c = Clean-Text $Raw
    $c = [regex]::Replace($c, '^Grammy Award for\s+', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $c = [regex]::Replace($c, '\s*\((?:Non-Classical|Award|Discontinued)\)\s*$', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $c = [regex]::Replace($c, '\s*,\s*Non-Classical$', ', Non-Classical', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)
    $c = [regex]::Replace($c, '\s+', ' ').Trim()
    $k = $c.ToLowerInvariant()
    if ($CategoryZhMap.ContainsKey($k)) { return $CategoryZhMap[$k] }
    # Try normalizing dashes and slashes
    $k2 = ($k -replace '\s*–\s*|\s*—\s*', ' - ') -replace '\s*/\s*', '/'
    if ($CategoryZhMap.ContainsKey($k2)) { return $CategoryZhMap[$k2] }
    return $c
}

function Get-BigFourOrder([string]$ZhCat) {
    if ($ZhCat -eq "年度专辑") { return 0 }
    if ($ZhCat -eq "年度制作") { return 1 }
    if ($ZhCat -eq "年度歌曲") { return 2 }
    if ($ZhCat -eq "最佳新人") { return 3 }
    return 10
}

function Clean-Work([string]$RawWork, [string]$Artist, [string]$Album) {
    $w = (Clean-Text $RawWork)
    # Strip trailing parenthetical annotations BEFORE stripping quotes so `Be Alive" (from King Richard)` leaves no stray quote
    $w = [regex]::Replace($w, '(?i)\s*\((?:from|with|feat\.?|ft\.?|featuring|as\s+(?:songwriter|producer)|credited\s+as|[^)]*(?:featuring|song;|as\s+songwriter|as\s+producer))[^)]*\)\s*$', '').Trim()
    # Strip all straight and curly double quotes anywhere in work title
    $w = $w -replace '["\u201C\u201D]', ''
    $w = $w.Trim("'", [char]0x2018, [char]0x2019, ' ')
    $w = [regex]::Replace($w, '\s+', ' ').Trim()
    if ([string]::IsNullOrWhiteSpace($w)) { return $null }
    $nw = Norm-Key $w
    if ($nw -in @("herself", "himself", "themselves", "itself", "artist", "nominee", "")) { return $null }
    # Keep pure-numeric song titles (e.g. "360", "505", "212", "1999") intact; this column only holds nominee/work names.
    if ($nw -eq (Norm-Key $Artist)) { return $null }
    if ($nw -eq (Norm-Key $Album)) { return $null }
    # Ignore pure album re-labels like "Album (Deluxe)"
    $na = Norm-Key $Album
    if ($na.Length -ge 4 -and $nw.StartsWith($na) -and $nw.Length -le ($na.Length + 12)) { return $null }
    return $w
}

$KnownExcludedNonAlbumWorks = @{
    "future nostalgia" = @("un dia one day")
    "my beautiful dark twisted fantasy" = @("otis")
    "late registration" = @("they say")
    "life of pablo" = @("pop style", "that part")
    "to pimp a butterfly" = @("never catch me")
}

function Test-ShouldExcludeGrammyEntry {
    param(
        [string]$Artist,
        [string]$Album,
        [string]$Category,
        [string]$RawWork,
        [string]$CleanWork
    )
    $cat = [string]$Category
    $rw = [string]$RawWork
    $cw = [string]$CleanWork
    $nAlb = Norm-Key $Album
    $nWork = Norm-Key $cw

    # 1. Exclude album-category nominations/wins that explicitly point to a DIFFERENT album
    if ($cat -match '专辑|Album' -and -not [string]::IsNullOrWhiteSpace($nWork) -and -not [string]::IsNullOrWhiteSpace($nAlb)) {
        if ($nWork -ne $nAlb -and -not $nWork.StartsWith($nAlb) -and -not $nAlb.StartsWith($nWork)) {
            return $true
        }
    }

    # 2. Exclude visual-media / soundtrack songs not belonging to the studio album
    if ($cat -match '视觉媒体歌曲|影视歌曲|电影/电视歌曲') { return $true }
    if ($rw -match '(?i)\(from\s+') { return $true }

    # 3. Exclude explicit songwriter/producer credits on other artists' works
    if ($rw -match '(?i)\((?:as\s+(?:songwriter|producer)|credited\s+as\s+songwriter|[^)]*song;\s*as\s+songwriter)') {
        return $true
    }

    # 4. Exclude guest appearances where the leading artist inside "(Other Artist featuring ...)" is not this album's artist
    $featM = [regex]::Match($rw, '(?i)\(([^()]+?)\s+featuring\s+[^()]*\)')
    if ($featM.Success) {
        $leadNorm = Norm-Key $featM.Groups[1].Value
        $artNorm = Norm-Key $Artist
        if ($leadNorm -and $artNorm -and -not $leadNorm.Contains($artNorm) -and -not $artNorm.Contains($leadNorm)) {
            return $true
        }
    }

    # 5. Exclude known standalone non-album collaboration singles on specific albums
    if ($nAlb -and $KnownExcludedNonAlbumWorks.ContainsKey($nAlb) -and $nWork) {
        if ($KnownExcludedNonAlbumWorks[$nAlb] -contains $nWork) {
            return $true
        }
    }

    return $false
}

$ArtistPageOverrides = @{
    "Prince and the Revolution" = "List_of_awards_and_nominations_received_by_Prince"
    "Tyler, The Creator" = "List_of_awards_and_nominations_received_by_Tyler,_the_Creator"
    "Charli xcx" = "List_of_awards_and_nominations_received_by_Charli_XCX"
    "Rosalía" = "List_of_awards_and_nominations_received_by_Rosalía"
    "Beyoncé" = "List_of_awards_and_nominations_received_by_Beyoncé"
    "Bad Bunny" = "List_of_awards_and_nominations_received_by_Bad_Bunny"
    "Outkast" = "List_of_awards_and_nominations_received_by_OutKast"
    "D'Angelo" = "List_of_awards_and_nominations_received_by_D'Angelo"
    "The Beatles" = "List_of_awards_and_nominations_received_by_the_Beatles"
    "The Cure" = "List_of_awards_and_nominations_received_by_the_Cure"
    "The Weeknd" = "List_of_awards_and_nominations_received_by_the_Weeknd"
    "Clipse" = "List_of_awards_and_nominations_received_by_Clipse"
    "Turnstile" = "List_of_awards_and_nominations_received_by_Turnstile"
    "boygenius" = "List_of_awards_and_nominations_received_by_Boygenius"
    "Wet Leg" = "List_of_awards_and_nominations_received_by_Wet_Leg"
    "Vampire Weekend" = "List_of_awards_and_nominations_received_by_Vampire_Weekend"
}

$artistHtmlCache = @{}
$ceremonyHtmlCache = @{}

function Parse-ArtistGrammyEntries([string]$Artist, [string]$Album, [int]$TargetYear) {
    $pageTitle = if ($ArtistPageOverrides.ContainsKey($Artist)) {
        $ArtistPageOverrides[$Artist]
    } else {
        "List_of_awards_and_nominations_received_by_" + ($Artist -replace ' ', '_')
    }

    if (-not $artistHtmlCache.ContainsKey($pageTitle)) {
        $artistHtmlCache[$pageTitle] = Invoke-WikiParse -Title $pageTitle
        Start-Sleep -Milliseconds $DelayMs
    }
    $html = $artistHtmlCache[$pageTitle]
    if ([string]::IsNullOrEmpty($html)) { return @() }

    $results = New-Object System.Collections.Generic.List[object]
    $seenKeys = @{}

    # Walk headings/captions/tables; pick Grammy Awards table (strictly NOT Latin Grammy / Hall of Fame)
    $tokens = [regex]::Matches($html, '(?is)(<h[234]\b[^>]*>(.*?)</h[234]>)|(<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>)')
    $currentHeading = ""
    foreach ($tk in $tokens) {
        if ($tk.Groups[1].Success) {
            $currentHeading = Clean-Text $tk.Groups[2].Value
            continue
        }
        if (-not $tk.Groups[3].Success) { continue }
        $tHtml = $tk.Groups[3].Value
        $capM = [regex]::Match($tHtml, '(?is)<caption[^>]*>(.*?)</caption>')
        $capTxt = if ($capM.Success) { Clean-Text $capM.Groups[1].Value } else { "" }

        $isLatin = ($currentHeading -match 'Latin' -or $capTxt -match 'Latin')
        $isHallOfFame = ($currentHeading -match 'Hall of Fame|Lifetime|MusiCares|Legend' -or $capTxt -match 'Hall of Fame|Lifetime|MusiCares')
        $isGrammyHeading = ($currentHeading -match '\bGrammy\b' -or $capTxt -match '\bGrammy\b')
        $grid = Expand-HtmlTable $tHtml
        if ($grid.Count -lt 2) { continue }
        $hdr = $grid[0]
        $hdrLine = (($hdr | ForEach-Object { $_.Text }) -join " | ").ToLowerInvariant()

        $yCol = -1; $wCol = -1; $catCol = -1; $resCol = -1; $awCol = -1
        for ($c = 0; $c -lt $hdr.Count; $c++) {
            if ($null -eq $hdr[$c] -or $null -eq $hdr[$c].Text) { continue }
            $ht = $hdr[$c].Text.ToLowerInvariant()
            if ($ht -match '^year') { if ($yCol -lt 0) { $yCol = $c } }
            elseif ($ht -match '^award|^organization') { if ($awCol -lt 0) { $awCol = $c } }
            elseif ($ht -match 'nominee|work|recipient') { if ($wCol -lt 0) { $wCol = $c } }
            elseif ($ht -match 'category|title|award') { if ($catCol -lt 0) { $catCol = $c } }
            elseif ($ht -match 'result|outcome') { if ($resCol -lt 0) { $resCol = $c } }
        }
        # In single-award tables (e.g. "## Grammy Awards"), header is often: Year | Nominee / work | Award | Result
        $tableHasGrammyHeader = $isGrammyHeading
        if (-not $tableHasGrammyHeader -and $awCol -lt 0 -and $hdrLine -notmatch 'grammy') {
            # Combined all-awards table: check if rows mention "Grammy Awards"
            if ($tHtml -notmatch 'Grammy\s+Awards') { continue }
        }
        if ($isLatin -or $isHallOfFame) { continue }
        if ($yCol -lt 0 -or $resCol -lt 0) { continue }

        # Resolve column layout for Award vs Category
        $useAwColFilter = $false
        if ($awCol -ge 0 -and $catCol -ge 0 -and $awCol -ne $catCol) {
            $useAwColFilter = $true
        } elseif ($awCol -ge 0 -and $catCol -lt 0) {
            $catCol = $awCol
        }
        if ($catCol -lt 0) { continue }

        for ($r = 1; $r -lt $grid.Count; $r++) {
            $row = $grid[$r]
            if ($row.Count -le [Math]::Max($yCol, [Math]::Max($catCol, $resCol))) { continue }
            if ($null -eq $row[$yCol] -or $null -eq $row[$catCol] -or $null -eq $row[$resCol]) { continue }
            $yM = [regex]::Match([string]$row[$yCol].Text, '\b(19\d{2}|20\d{2})\b')
            if (-not $yM.Success) { continue }
            $yr = [int]$yM.Groups[1].Value
            if ($yr -ne $TargetYear) { continue }

            if ($useAwColFilter) {
                if ($awCol -ge $row.Count -or $null -eq $row[$awCol]) { continue }
                $awName = [string]$row[$awCol].Text
                if ($awName -notmatch '\bGrammy\b' -or $awName -match 'Latin|Hall of Fame|Lifetime|MusiCares') { continue }
            } elseif (-not $tableHasGrammyHeader) {
                continue
            }

            $rawCat = [string]$row[$catCol].Text
            if ($rawCat -match 'Latin|Hall of Fame|Lifetime|MusiCares|Legend|Trustees|Special Merit') { continue }
            $zhCat = Translate-Cat $rawCat
            if ([string]::IsNullOrWhiteSpace($zhCat)) { continue }

            $resTxt = ([string]$row[$resCol].Text).ToLowerInvariant()
            if ($resTxt -match 'pending|tba|upcoming') { continue }
            $won = ($resTxt -match '\bwon\b|\bwinner\b')
            if (-not $won -and $resTxt -notmatch 'nominat|shortlist|runner|lost') { continue }

            $rawWork = if ($wCol -ge 0 -and $wCol -lt $row.Count -and $null -ne $row[$wCol]) { [string]$row[$wCol].Text } else { "" }
            $cleanW = Clean-Work -RawWork $rawWork -Artist $Artist -Album $Album
            if (Test-ShouldExcludeGrammyEntry -Artist $Artist -Album $Album -Category $zhCat -RawWork $rawWork -CleanWork ([string]$cleanW)) { continue }

            $dedupKey = "$($zhCat.ToLowerInvariant())|$(Norm-Key ([string]$cleanW))"
            if ($seenKeys.ContainsKey($dedupKey)) {
                if ($won) { $seenKeys[$dedupKey].won = $true }
                continue
            }
            $obj = [pscustomobject]@{ category = $zhCat; work = $cleanW; won = $won }
            $seenKeys[$dedupKey] = $obj
            $results.Add($obj)
        }
    }
    return $results.ToArray()
}

function Get-OrdinalSuffix([int]$N) {
    switch ($N % 100) {
        11 { return "th" } 12 { return "th" } 13 { return "th" }
    }
    switch ($N % 10) {
        1 { return "st" } 2 { return "nd" } 3 { return "rd" } default { return "th" }
    }
}

function Parse-CeremonyGrammyEntries([string]$Artist, [string]$Album, [int]$Ceremony) {
    $pageTitle = "${Ceremony}$(Get-OrdinalSuffix $Ceremony)_Annual_Grammy_Awards"
    if (-not $ceremonyHtmlCache.ContainsKey($pageTitle)) {
        $ceremonyHtmlCache[$pageTitle] = Invoke-WikiParse -Title $pageTitle
        Start-Sleep -Milliseconds $DelayMs
    }
    $html = $ceremonyHtmlCache[$pageTitle]
    if ([string]::IsNullOrEmpty($html)) { return @() }

    $nArtist = Norm-Key $Artist
    $nAlbum = Norm-Key $Album
    $results = New-Object System.Collections.Generic.List[object]
    $seenKeys = @{}

    # Helper to test if an item text belongs to this artist
    function Matches-Artist([string]$Txt) {
        $nt = Norm-Key $Txt
        if ([string]::IsNullOrWhiteSpace($nt)) { return $false }
        if ($nt -match "\b$([regex]::Escape($nArtist))\b") { return $true }
        if ($nAlbum.Length -ge 5 -and $nt -match "\b$([regex]::Escape($nAlbum))\b") { return $true }
        return $false
    }

    # Format 1: Modern ceremony tables (60th-68th): <td><div><b>Category</b></div><ul><li><b>Winner</b><ul><li>Nominee</li>...</ul></li></ul></td>
    $tds = [regex]::Matches($html, '(?is)<td\b[^>]*>(.*?)</td>')
    foreach ($td in $tds) {
        $tdHtml = $td.Groups[1].Value
        $catM = [regex]::Match($tdHtml, '(?is)<div[^>]*>\s*<b>(.*?)</b>\s*</div>')
        if (-not $catM.Success) { continue }
        $rawCat = Clean-Text $catM.Groups[1].Value
        if ($rawCat -match 'Latin|Hall of Fame|Lifetime|MusiCares|Classical|Opera|Choral|Gospel|Polka|Children|Comedy|Audio Book|Spoken') {
            # Allow Spoken only if artist matches album
            if ($rawCat -notmatch 'Spoken|Audio Book') { continue }
        }
        if ($rawCat -notmatch '^(Album|Record|Song|Best|Producer|Remixer|Video)') { continue }

        $outerM = [regex]::Match($tdHtml, '(?is)<ul>\s*<li>(.*?)</li>\s*</ul>')
        if (-not $outerM.Success) { continue }
        $outer = $outerM.Groups[1].Value
        $nestedIdx = $outer.IndexOf("<ul", [System.StringComparison]::OrdinalIgnoreCase)
        $winPart = if ($nestedIdx -ge 0) { $outer.Substring(0, $nestedIdx) } else { $outer }
        $winTxt = Clean-Text $winPart
        $isWinMatch = Matches-Artist $winTxt
        $matchedTxt = if ($isWinMatch) { $winTxt } else { $null }
        $matchedWon = $isWinMatch

        if (-not $isWinMatch -and $nestedIdx -ge 0) {
            $nomHtml = $outer.Substring($nestedIdx)
            foreach ($li in [regex]::Matches($nomHtml, '(?is)<li\b[^>]*>(.*?)</li>')) {
                $nt = Clean-Text $li.Groups[1].Value
                if (Matches-Artist $nt) {
                    $matchedTxt = $nt
                    $matchedWon = $false
                    break
                }
            }
        }
        if ($null -eq $matchedTxt) { continue }

        $zhCat = Translate-Cat $rawCat
        # Extract quoted song title if any
        $qM = [regex]::Match($matchedTxt, '["“]([^"”]{2,60})["”]')
        $rawW = if ($qM.Success) { $qM.Groups[1].Value } else { "" }
        $cleanW = Clean-Work -RawWork $rawW -Artist $Artist -Album $Album
        if (Test-ShouldExcludeGrammyEntry -Artist $Artist -Album $Album -Category $zhCat -RawWork $matchedTxt -CleanWork ([string]$cleanW)) { continue }

        $dedupKey = "$($zhCat.ToLowerInvariant())|$(Norm-Key ([string]$cleanW))"
        if ($seenKeys.ContainsKey($dedupKey)) {
            if ($matchedWon) { $seenKeys[$dedupKey].won = $true }
            continue
        }
        $obj = [pscustomobject]@{ category = $zhCat; work = $cleanW; won = $matchedWon }
        $seenKeys[$dedupKey] = $obj
        $results.Add($obj)
    }

    # Format 2: Classic <dl><dt>Category</dt></dl><ul><li>...</li></ul> (10th-59th)
    if ($results.Count -eq 0) {
        $tokens = [regex]::Matches($html, '(?is)(<dt\b[^>]*>(.*?)</dt>)|(<ul\b[^>]*>.*?</ul>)')
        $curCat = ""
        foreach ($tk in $tokens) {
            if ($tk.Groups[1].Success) {
                $dtTxt = Clean-Text $tk.Groups[2].Value
                if ($dtTxt -match '^(Album|Record|Song|Best|Producer|Remixer|Video)') {
                    $curCat = $dtTxt
                } else {
                    $curCat = ""
                }
            } elseif ($tk.Groups[3].Success -and $curCat -ne "") {
                $ulHtml = $tk.Groups[3].Value
                # First top-level li is winner (when bolded)
                $liMatches = [regex]::Matches($ulHtml, '(?is)<li\b[^>]*>(.*?)</li>')
                $isFirst = $true
                foreach ($li in $liMatches) {
                    $liHtml = $li.Groups[1].Value
                    $liTxt = Clean-Text $liHtml
                    $isBoldWin = ($liHtml -match '(?is)^\s*<b>') -or $isFirst
                    if (Matches-Artist $liTxt) {
                        $zhCat = Translate-Cat $curCat
                        $qM = [regex]::Match($liTxt, '["“]([^"”]{2,60})["”]')
                        $rawW = if ($qM.Success) { $qM.Groups[1].Value } else { "" }
                        $cleanW = Clean-Work -RawWork $rawW -Artist $Artist -Album $Album
                        if (Test-ShouldExcludeGrammyEntry -Artist $Artist -Album $Album -Category $zhCat -RawWork $liTxt -CleanWork ([string]$cleanW)) { break }
                        $dedupKey = "$($zhCat.ToLowerInvariant())|$(Norm-Key ([string]$cleanW))"
                        if (-not $seenKeys.ContainsKey($dedupKey)) {
                            $obj = [pscustomobject]@{ category = $zhCat; work = $cleanW; won = $isBoldWin }
                            $seenKeys[$dedupKey] = $obj
                            $results.Add($obj)
                        }
                        break
                    }
                    $isFirst = $false
                }
                $curCat = ""
            }
        }
    }

    return $results.ToArray()
}

function Finalize-Entries($List) {
    $sorted = @($List | Sort-Object `
        @{ Expression = { if ($_.won) { 0 } else { 1 } } }, `
        @{ Expression = { Get-BigFourOrder $_.category } }, `
        @{ Expression = { $_.category } }, `
        @{ Expression = { [string]$_.work } })
    $cleanList = New-Object System.Collections.Generic.List[object]
    foreach ($e in $sorted) {
        if ($null -eq $e) { continue }
        if ([string]::IsNullOrWhiteSpace([string]$e.work)) {
            $cleanList.Add([pscustomobject]@{ category = [string]$e.category; won = [bool]$e.won })
        } else {
            $cleanList.Add([pscustomobject]@{ category = [string]$e.category; work = [string]$e.work; won = [bool]$e.won })
        }
    }
    return ,$cleanList
}

# Load existing grammy_albums.json
$rawLoaded = Get-Content $DataPath -Raw -Encoding UTF8 | ConvertFrom-Json
$records = if ($rawLoaded -is [System.Array]) { $rawLoaded } else { @($rawLoaded) }
Write-Host "[*] Loaded $($records.Count) records from $DataPath" -ForegroundColor Cyan

$updatedCount = 0
$stillIncomplete = New-Object System.Collections.Generic.List[string]
$countChanges = New-Object System.Collections.Generic.List[string]

foreach ($rec in $records) {
    if ($rec.wins -eq 0 -and $rec.noms -eq 0) { continue }
    $curEntries = if ($rec.entries) { @($rec.entries) } else { @() }
    $curWins = @($curEntries | Where-Object { $_.won }).Count
    $alreadyComplete = ($curEntries.Count -eq $rec.noms -and $curWins -eq $rec.wins -and $curEntries.Count -gt 0)
    if ($alreadyComplete -and -not $ForceAll) { continue }

    $artist = [string]$rec.artist
    $album = [string]$rec.album
    $year = [int]$rec.year
    $cer = [int]$rec.ceremony

    # Source A: Artist awards list page
    $found = @(Parse-ArtistGrammyEntries -Artist $artist -Album $album -TargetYear $year)
    $sourceUsed = "artist-wiki"

    # If Source A is empty or short of wins/noms, try Source B (Ceremony page) and prefer whichever is fuller
    $foundWins = @($found | Where-Object { $_.won }).Count
    if ($found.Count -lt $rec.noms -or $foundWins -lt $rec.wins) {
        $cerFound = @(Parse-CeremonyGrammyEntries -Artist $artist -Album $album -Ceremony $cer)
        if ($cerFound.Count -gt 0) {
            $merged = New-Object System.Collections.Generic.List[object]
            $seen = @{}
            foreach ($e in $found) {
                $k = "$(([string]$e.category).ToLowerInvariant())|$(Norm-Key ([string]$e.work))"
                $seen[$k] = $e
                $merged.Add($e)
            }
            foreach ($e in $cerFound) {
                $k = "$(([string]$e.category).ToLowerInvariant())|$(Norm-Key ([string]$e.work))"
                if ($seen.ContainsKey($k)) {
                    if ($e.won) { $seen[$k].won = $true }
                } else {
                    $seen[$k] = $e
                    $merged.Add($e)
                }
            }
            $found = $merged.ToArray()
            $sourceUsed = "artist+ceremony"
        }
    }

    # Also search album-page awards tables for engineering / packaging / craft nominations & wins
    $AlbumPageOverrides = @{
        "Tapestry" = "Tapestry_(Carole_King_album)"
        "Wet Leg" = "Wet_Leg_(album)"
        "Punisher" = "Punisher_(album)"
        "Black Messiah" = "Black_Messiah"
        "MOTOMAMI" = "Motomami"
        "Harry's House" = "Harry's_House"
        "Morning Phase" = "Morning_Phase"
        "Ray of Light" = "Ray_of_Light"
        "Sgt. Pepper's Lonely Hearts Club Band" = "Sgt._Pepper's_Lonely_Hearts_Club_Band"
        "Voodoo" = "Voodoo_(D'Angelo_album)"
        "Speakerboxxx/The Love Below" = "Speakerboxxx/The_Love_Below"
        "the record" = "The_Record_(Boygenius_album)"
        "GNX" = "GNX_(album)"
        "Let God Sort Em Out" = "Let_God_Sort_Em_Out"
        "Graceland" = "Graceland_(album)"
        "Rumours" = "Rumours_(album)"
    }

    function Parse-AlbumPageGrammyEntries([string]$ArtistName, [string]$AlbumTitle, [int]$TargetYear) {
        $page = if ($AlbumPageOverrides.ContainsKey($AlbumTitle)) { $AlbumPageOverrides[$AlbumTitle] } else { ($AlbumTitle -replace ' ', '_') }
        $aHtml = Invoke-WikiParse -Title $page
        if ([string]::IsNullOrEmpty($aHtml)) { return @() }
        Start-Sleep -Milliseconds $DelayMs

        $res = New-Object System.Collections.Generic.List[object]
        $seen = @{}
        $tables = [regex]::Matches($aHtml, '(?is)<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>')
        foreach ($tb in $tables) {
            if ($tb.Value -notmatch '(?i)Grammy') { continue }
            $grid = Expand-HtmlTable $tb.Value
            if ($grid.Count -lt 2) { continue }
            $hdr = $grid[0]
            $yCol = -1; $catCol = -1; $resCol = -1; $awCol = -1; $wCol = -1
            for ($c = 0; $c -lt $hdr.Count; $c++) {
                if ($null -eq $hdr[$c] -or $null -eq $hdr[$c].Text) { continue }
                $ht = $hdr[$c].Text.ToLowerInvariant()
                if ($ht -match '^year') { if ($yCol -lt 0) { $yCol = $c } }
                elseif ($ht -match '^award|^organization') { if ($awCol -lt 0) { $awCol = $c } }
                elseif ($ht -match 'nominee|work|recipient') { if ($wCol -lt 0) { $wCol = $c } }
                elseif ($ht -match 'category|title') { if ($catCol -lt 0) { $catCol = $c } }
                elseif ($ht -match 'result|outcome') { if ($resCol -lt 0) { $resCol = $c } }
            }
            if ($catCol -lt 0 -or $resCol -lt 0) { continue }
            for ($r = 1; $r -lt $grid.Count; $r++) {
                $row = $grid[$r]
                if ($row.Count -le [Math]::Max($catCol, $resCol)) { continue }
                if ($null -eq $row[$catCol] -or $null -eq $row[$resCol]) { continue }
                if ($awCol -ge 0 -and $awCol -lt $row.Count -and $null -ne $row[$awCol]) {
                    $awName = [string]$row[$awCol].Text
                    if ($awName -notmatch '\bGrammy\b' -or $awName -match 'Latin|Hall of Fame|Lifetime') { continue }
                }
                if ($yCol -ge 0 -and $yCol -lt $row.Count -and $null -ne $row[$yCol]) {
                    $yM = [regex]::Match([string]$row[$yCol].Text, '\b(19\d{2}|20\d{2})\b')
                    if ($yM.Success -and [Math]::Abs([int]$yM.Groups[1].Value - $TargetYear) -gt 1) { continue }
                }
                $rawCat = [string]$row[$catCol].Text
                if ($rawCat -match 'Latin|Hall of Fame|Lifetime|MusiCares') { continue }
                $zhCat = Translate-Cat $rawCat
                $rt = ([string]$row[$resCol].Text).ToLowerInvariant()
                $won = ($rt -match '\bwon\b|\bwinner\b')
                if (-not $won -and $rt -notmatch 'nominat|shortlist|lost|runner') { continue }
                $rawW = if ($wCol -ge 0 -and $wCol -lt $row.Count -and $null -ne $row[$wCol]) { [string]$row[$wCol].Text } else { "" }
                $cleanW = Clean-Work -RawWork $rawW -Artist $ArtistName -Album $AlbumTitle
                if (Test-ShouldExcludeGrammyEntry -Artist $ArtistName -Album $AlbumTitle -Category $zhCat -RawWork $rawW -CleanWork ([string]$cleanW)) { continue }
                $k = "$($zhCat.ToLowerInvariant())|$(Norm-Key ([string]$cleanW))"
                if ($seen.ContainsKey($k)) {
                    if ($won) { $seen[$k].won = $true }
                } else {
                    $obj = [pscustomobject]@{ category = $zhCat; work = $cleanW; won = $won }
                    $seen[$k] = $obj
                    $res.Add($obj)
                }
            }
        }
        return $res.ToArray()
    }

    # If still short of wins/noms, try Source C (Album's own Wikipedia page for engineering/packaging/craft rows)
    $foundWins2 = @($found | Where-Object { $_.won }).Count
    if ($found.Count -lt $rec.noms -or $foundWins2 -lt $rec.wins) {
        $albFound = @(Parse-AlbumPageGrammyEntries -ArtistName $artist -AlbumTitle $album -TargetYear $year)
        if ($albFound.Count -gt 0) {
            $merged2 = New-Object System.Collections.Generic.List[object]
            $seen2 = @{}
            foreach ($e in $found) {
                $k = "$(([string]$e.category).ToLowerInvariant())|$(Norm-Key ([string]$e.work))"
                $seen2[$k] = $e
                $merged2.Add($e)
            }
            foreach ($e in $albFound) {
                $k = "$(([string]$e.category).ToLowerInvariant())|$(Norm-Key ([string]$e.work))"
                if ($seen2.ContainsKey($k)) {
                    if ($e.won) { $seen2[$k].won = $true }
                } else {
                    # Also avoid adding duplicate workless row when same category already exists with work or vice versa
                    $catKey = ([string]$e.category).ToLowerInvariant()
                    $dupNoWork = @($merged2 | Where-Object { ([string]$_.category).ToLowerInvariant() -eq $catKey -and ([string]::IsNullOrWhiteSpace([string]$_.work) -or [string]::IsNullOrWhiteSpace([string]$e.work)) })
                    if ($dupNoWork.Count -gt 0) {
                        if ($e.won) { $dupNoWork[0].won = $true }
                        continue
                    }
                    $seen2[$k] = $e
                    $merged2.Add($e)
                }
            }
            $found = $merged2.ToArray()
            $sourceUsed = "${sourceUsed}+album"
        }
    }

    # Only adopt if strictly better than current entries
    if ($found.Count -gt $curEntries.Count -or (@($found | Where-Object { $_.won }).Count -gt $curWins)) {
        $finalArr = Finalize-Entries $found
        $newWins = @($finalArr | Where-Object { $_.won }).Count
        $newNoms = $finalArr.Count
        if ($newWins -ne $rec.wins -or $newNoms -ne $rec.noms) {
            $countChanges.Add("[$cer/$year] $artist - $album : $($rec.wins)W/$($rec.noms)N -> ${newWins}W/${newNoms}N ($sourceUsed)")
        }
        $rec | Add-Member -NotePropertyName "entries" -NotePropertyValue $finalArr -Force
        if ($newWins -ge $rec.wins -and $newNoms -ge $rec.noms) {
            $rec.wins = $newWins
            $rec.noms = $newNoms
            $rec.aotyWin = @($finalArr | Where-Object { $_.category -eq "年度专辑" -and $_.won }).Count -gt 0
            $rec.aotyNom = @($finalArr | Where-Object { $_.category -eq "年度专辑" }).Count -gt 0
        }
        $updatedCount++
    }

    $afterEntries = if ($rec.entries -is [System.Array]) { $rec.entries } elseif ($rec.entries) { @($rec.entries) } else { @() }
    $afterWins = @($afterEntries | Where-Object { $_.won }).Count
    if ($afterEntries.Count -ne $rec.noms -or $afterWins -ne $rec.wins) {
        $stillIncomplete.Add("[$cer/$year] $artist - $album | target=$($rec.wins)W/$($rec.noms)N | got=${afterWins}W/$($afterEntries.Count)N ($sourceUsed)")
    } else {
        Write-Host "  [OK] [$cer/$year] $artist - $album ($afterWins W / $($afterEntries.Count) N via $sourceUsed)" -ForegroundColor Green
    }
}

# Final sanitization pass over ALL records (even alreadyComplete ones) to strip cross-album/soundtrack/quote pollution
$sanitizedCount = 0
function Collect-FlatGrammyEntries($node, [int]$depth, [System.Collections.Generic.List[object]]$acc) {
    if ($null -eq $node) { return }
    if ($node -is [System.Collections.IEnumerable] -and -not ($node -is [string]) -and -not ($node -is [System.Collections.IDictionary])) {
        if ($depth -gt 0) { $script:wasNestedFlag = $true }
        foreach ($ch in $node) { Collect-FlatGrammyEntries $ch ($depth + 1) $acc }
    } elseif ($node.PSObject.Properties['value'] -and -not $node.PSObject.Properties['category']) {
        $script:wasNestedFlag = $true
        Collect-FlatGrammyEntries $node.value ($depth + 1) $acc
    } else {
        $acc.Add($node)
    }
}
foreach ($rec in $records) {
    if ($null -eq $rec.entries) { continue }
    $flatEntries = New-Object System.Collections.Generic.List[object]
    $script:wasNestedFlag = $false
    Collect-FlatGrammyEntries $rec.entries 0 $flatEntries
    $wasNested = $script:wasNestedFlag
    if ($flatEntries.Count -eq 0) { continue }

    $kept = New-Object System.Collections.Generic.List[object]
    $seenSan = @{}
    $changed = $wasNested
    foreach ($e in $flatEntries) {
        $cat = [string]$e.category
        $rawW = [string]$e.work
        $cleanW = if ([string]::IsNullOrWhiteSpace($rawW)) { $null } else { Clean-Work -RawWork $rawW -Artist ([string]$rec.artist) -Album ([string]$rec.album) }
        if (Test-ShouldExcludeGrammyEntry -Artist ([string]$rec.artist) -Album ([string]$rec.album) -Category $cat -RawWork $rawW -CleanWork ([string]$cleanW)) {
            $changed = $true
            continue
        }
        if ($rawW -ne ([string]$cleanW)) { $changed = $true }
        $dk = "$($cat.ToLowerInvariant())|$(Norm-Key ([string]$cleanW))"
        if ($seenSan.ContainsKey($dk)) {
            if ([bool]$e.won) { $seenSan[$dk].won = $true }
            $changed = $true
            continue
        }
        $obj = [pscustomobject]@{ category = $cat; work = $cleanW; won = [bool]$e.won }
        $seenSan[$dk] = $obj
        $kept.Add($obj)
    }

    if ($changed -or ($rec.entries -and -not ($rec.entries -is [System.Array]))) {
        $finalArr = Finalize-Entries $kept
        $newWins = @($finalArr | Where-Object { $_.won }).Count
        $newNoms = $finalArr.Count
        $oldWins = [int]$rec.wins
        $oldNoms = [int]$rec.noms
        $rec | Add-Member -NotePropertyName "entries" -NotePropertyValue $finalArr -Force
        $rec.wins = $newWins
        $rec.noms = $newNoms
        $rec.aotyWin = @($finalArr | Where-Object { $_.category -eq "年度专辑" -and $_.won }).Count -gt 0
        $rec.aotyNom = @($finalArr | Where-Object { $_.category -eq "年度专辑" }).Count -gt 0
        if ($changed) {
            $countChanges.Add("[SANITIZE] $($rec.artist) - $($rec.album) : ${oldWins}W/${oldNoms}N -> ${newWins}W/${newNoms}N")
            $sanitizedCount++
        }
    }
}
Write-Host "Sanitized existing records: $sanitizedCount" -ForegroundColor Cyan

$json = $records | ConvertTo-Json -Depth 6 -Compress
[System.IO.File]::WriteAllText($OutPath, $json, (New-Object System.Text.UTF8Encoding($false)))

Write-Host ""
Write-Host "=== SUMMARY ===" -ForegroundColor Cyan
Write-Host "Updated records: $updatedCount"
Write-Host "Count diffs: $($countChanges.Count)"
foreach ($d in $countChanges) { Write-Host "  DIFF: $d" -ForegroundColor Yellow }
Write-Host "Still incomplete: $($stillIncomplete.Count)"
foreach ($s in $stillIncomplete) { Write-Host "  INCOMPLETE: $s" -ForegroundColor Red }
