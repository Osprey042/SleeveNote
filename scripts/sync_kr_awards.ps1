# sync_kr_awards.ps1
# Fetches verified Korean music awards data from English Wikipedia API:
#   - KMA (Korean Music Awards / 韩国大众音乐赏): 2004-2026 Album & Song Grand Prizes + Genre awards + 1st/19th-23rd nominees
#   - MMA (Melon Music Awards / 甜瓜音乐奖): Album of the Year & Song of the Year (winners + nominees)
#   - MAMA (MAMA Awards): Album of the Year & Song of the Year (winners + nominees)
#   - GDA (Golden Disc Awards / 金唱片奖): Album Daesang & Digital Song Daesang (winners)
# Outputs Data/kr_awards.json with { "albums": [...], "singles": [...] }.

[CmdletBinding()]
param(
    [string]$OutPath = "",
    [int]$DelayMs = 200
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
if ([string]::IsNullOrWhiteSpace($OutPath)) {
    $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    $OutPath = Join-Path $scriptDir "..\Data\kr_awards.json"
}

$UserAgent = "SleeveNote/1.5.1 (https://github.com/Osprey042/SleeveNote; data-sync)"

function Invoke-WikiParse([string]$Lang, [string]$Title, [string]$Section = "") {
    $url = "https://$Lang.wikipedia.org/w/api.php?action=parse&prop=text&format=json&redirects=1&page=" + [Uri]::EscapeDataString($Title)
    if (-not [string]::IsNullOrWhiteSpace($Section)) { $url += "&section=$Section" }
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        try {
            $resp = Invoke-RestMethod -Uri $url -Headers @{ "User-Agent" = $UserAgent } -TimeoutSec 30
            if ($resp.error) {
                if ($resp.error.code -eq "missingtitle") { return $null }
                throw "Wiki API error (${Lang}:${Title}): $($resp.error.code) - $($resp.error.info)"
            }
            if ($resp.parse -and $resp.parse.text -and $resp.parse.text.'*') {
                return [string]$resp.parse.text.'*'
            }
            return $null
        }
        catch {
            $status = $null
            if ($_.Exception.Response -and $_.Exception.Response.StatusCode) {
                $status = [int]$_.Exception.Response.StatusCode
            }
            if ($attempt -lt 5 -and ($status -eq 429 -or $status -ge 500 -or $null -eq $status)) {
                $wait = if ($status -eq 429) { 3000 * $attempt } else { 1000 * $attempt }
                Write-Warning "Retry $attempt for '${Lang}:${Title}' (HTTP $status), waiting ${wait}ms..."
                Start-Sleep -Milliseconds $wait
                continue
            }
            throw
        }
    }
    return $null
}

function Invoke-WikiSections([string]$Lang, [string]$Title) {
    $url = "https://$Lang.wikipedia.org/w/api.php?action=parse&prop=sections&format=json&redirects=1&page=" + [Uri]::EscapeDataString($Title)
    $resp = Invoke-RestMethod -Uri $url -Headers @{ "User-Agent" = $UserAgent } -TimeoutSec 25
    if ($resp.error -or -not $resp.parse -or -not $resp.parse.sections) { return @() }
    return @($resp.parse.sections)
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
    $t = $t -replace '‡|†|\*', ''
    $t = $t -replace '\[[^\]]{1,6}\]', ''
    $t = [regex]::Replace($t, '\s+', ' ').Trim()
    if (($t.StartsWith('"') -and $t.EndsWith('"')) -or ($t.StartsWith([char]0x201C) -and $t.EndsWith([char]0x201D))) {
        $t = $t.Substring(1, $t.Length - 2).Trim()
    }
    return $t
}

function Strip-WorkQuotes([string]$Text) {
    if ([string]::IsNullOrWhiteSpace($Text)) { return "" }
    $s = $Text.Trim()
    # If the work title has a quoted segment followed by parenthetical annotations like: Nakka" (with IU) or That That" (prod. & ...)
    $s = [regex]::Replace($s, '^["“]?([^"”]+?)["”]\s*\(.*$', '$1').Trim()
    # Strip trailing (feat. / ft. / featuring / with / prod. ...) clauses
    $s = [regex]::Replace($s, '\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring|with|prod\.?)\s+[^\)\]]*[\)\]]?\s*$', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase).Trim()
    $s = [regex]::Replace($s, '\s+(?:feat\.?|ft\.?|featuring)\s+.*$', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase).Trim()
    $s = [regex]::Replace($s, '\s+', ' ').Trim()
    if (($s.StartsWith('"') -and $s.EndsWith('"')) -or ($s.StartsWith([char]0x201C) -and $s.EndsWith([char]0x201D))) {
        $s = $s.Substring(1, $s.Length - 2).Trim()
    }
    # Handle edge case where Wikipedia wrapped an album title with internal quote like: "O"-Jung.Ban.Hap.
    if ($s -match '^O"-') { $s = '"' + $s }
    if ($s -match '^Free the Mane 3 "Free the Mane vs\. B-Free$') { $s = $s + '"' }
    if ((([char[]]$s | Where-Object { $_ -eq '"' }).Count % 2) -ne 0) {
        if ($s.EndsWith('"')) { $s = $s.Substring(0, $s.Length - 1).Trim() }
        elseif ($s.StartsWith('"')) { $s = $s.Substring(1).Trim() }
    }
    return $s
}

function Normalize-Key([string]$S) {
    if ([string]::IsNullOrWhiteSpace($S)) { return "" }
    $formD = $S.Normalize([System.Text.NormalizationForm]::FormD)
    $sb = New-Object System.Text.StringBuilder($formD.Length)
    foreach ($ch in $formD.ToCharArray()) {
        $cat = [System.Globalization.CharUnicodeInfo]::GetUnicodeCategory($ch)
        if ($cat -ne [System.Globalization.UnicodeCategory]::NonSpacingMark) {
            [void]$sb.Append($ch)
        }
    }
    $k = $sb.ToString().ToLowerInvariant()
    $k = $k -replace '&', ' and '
    $k = [regex]::Replace($k, '[^\p{L}\p{Nd}\s]', ' ')
    $k = [regex]::Replace($k, '\s+', ' ').Trim()
    if ($k.StartsWith("the ") -and $k.Length -gt 4) { $k = $k.Substring(4) }
    return $k
}

function Split-Bilingual([string]$Html) {
    # Returns @{ Primary = "..."; Aliases = @(...) }
    $aliases = New-Object System.Collections.Generic.List[string]
    $plain = Strip-WorkQuotes (Clean-Text $Html)
    if ([string]::IsNullOrWhiteSpace($plain)) {
        return @{ Primary = ""; Aliases = @() }
    }

    # Check Hangul followed by (English) or English followed by (Hangul)
    $m1 = [regex]::Match($plain, '^([\p{IsHangulSyllables}\p{IsHangulJamo}\s\p{Nd}.,!?&\-:;''/]+?)\s*\(([^()]+)\)\s*$')
    if ($m1.Success) {
        $ko = $m1.Groups[1].Value.Trim()
        $en = $m1.Groups[2].Value.Trim()
        if ($en.Length -ge 1 -and $en -notmatch '^(?:feat\.?|ft\.?|vol\.?|ep|album|single|remix|ver\.?|version|live|ost|part\s*\d+|pt\.?\s*\d+|\d{4})$') {
            if ($en -match '[A-Za-z]') {
                $aliases.Add($ko)
                return @{ Primary = $en; Aliases = @($aliases | Select-Object -Unique) }
            }
        }
    }

    $m2 = [regex]::Match($plain, '^([^()]+?)\s*\(([\p{IsHangulSyllables}\p{IsHangulJamo}][^()]*)\)\s*$')
    if ($m2.Success) {
        $en = $m2.Groups[1].Value.Trim()
        $ko = $m2.Groups[2].Value.Trim()
        if ($en.Length -ge 1) {
            $aliases.Add($ko)
            return @{ Primary = $en; Aliases = @($aliases | Select-Object -Unique) }
        }
    }

    # Check slash bilingual e.g. "소수민족 / Sosuminjok"
    if ($plain -match '^([\p{IsHangulSyllables}\s]+?)\s*/\s*([A-Za-z][^/]+)$') {
        $ko = $Matches[1].Trim()
        $en = $Matches[2].Trim()
        $aliases.Add($ko)
        return @{ Primary = $en; Aliases = @($aliases | Select-Object -Unique) }
    }

    return @{ Primary = $plain; Aliases = @() }
}

function Clean-ArtistPrimary([string]$RawArtist) {
    if ([string]::IsNullOrWhiteSpace($RawArtist)) { return "" }
    $a = $RawArtist.Trim()
    # Strip trailing featuring / with clause for grouping key while keeping full display name elsewhere if needed
    $a = [regex]::Replace($a, '\s+(?:feat\.?|ft\.?|featuring)\s+.*$', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase).Trim()
    $a = [regex]::Replace($a, '\s*\((?:feat\.?|ft\.?|featuring)\s+[^)]*\)', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase).Trim()
    return $a
}

function Test-SkipValue([string]$S) {
    if ([string]::IsNullOrWhiteSpace($S)) { return $true }
    $t = $S.Trim()
    if ($t -match '^(?:no\s+award|n/a|none|tba|tbd|not\s+awarded|unknown|—|–|-|\?|\s*)$') { return $true }
    if ($t -match 'no\s+award\s+given') { return $true }
    return $false
}

function Expand-HtmlTable([string]$TableHtml) {
    $grid = New-Object System.Collections.Generic.List[object]
    $rowMatches = [regex]::Matches($TableHtml, '(?is)<tr\b[^>]*>(.*?)</tr>')
    $rowIdx = 0
    foreach ($rm in $rowMatches) {
        while ($grid.Count -le $rowIdx) {
            $grid.Add((New-Object System.Collections.Generic.List[object]))
        }
        $curRow = $grid[$rowIdx]
        $colIdx = 0
        $cellMatches = [regex]::Matches($rm.Groups[1].Value, '(?is)<(th|td)\b([^>]*)>(.*?)</\1>')
        foreach ($cm in $cellMatches) {
            while ($colIdx -lt $curRow.Count -and $null -ne $curRow[$colIdx]) { $colIdx++ }
            $attrs = $cm.Groups[2].Value
            $inner = $cm.Groups[3].Value
            $rs = 1; $cs = 1
            $rsM = [regex]::Match($attrs, '(?i)rowspan\s*=\s*["'']?(\d+)')
            if ($rsM.Success) { $rs = [Math]::Max(1, [Math]::Min(50, [int]$rsM.Groups[1].Value)) }
            $csM = [regex]::Match($attrs, '(?i)colspan\s*=\s*["'']?(\d+)')
            if ($csM.Success) { $cs = [Math]::Max(1, [Math]::Min(30, [int]$csM.Groups[1].Value)) }

            $cellObj = @{
                Tag  = $cm.Groups[1].Value.ToLowerInvariant()
                Html = $inner
                Text = Clean-Text $inner
            }
            for ($r = 0; $r -lt $rs; $r++) {
                $targetR = $rowIdx + $r
                while ($grid.Count -le $targetR) {
                    $grid.Add((New-Object System.Collections.Generic.List[object]))
                }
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

function Split-ArtistAndWorkHtml([string]$ItemHtml) {
    # Parses "Artist – <i>Album</i>" or "Artist – "Song"" or "Artist - Work"
    $textWithBreaks = $ItemHtml
    $textWithBreaks = [regex]::Replace($textWithBreaks, '(?is)<sup[^>]*>.*?</sup>', '')
    $textWithBreaks = [regex]::Replace($textWithBreaks, '(?is)<span[^>]*class="mw-editsection"[^>]*>.*?</span>', '')
    $rawNoTags = [System.Net.WebUtility]::HtmlDecode([regex]::Replace($textWithBreaks, '(?is)<[^>]+>', ''))
    $rawNoTags = $rawNoTags -replace '\u200E|\u200F|\uFEFF|\u00A0', ' ' -replace '‡|†|\*', '' -replace '\[[^\]]{1,6}\]', ''
    $rawNoTags = [regex]::Replace($rawNoTags, '\s+', ' ').Trim()

    if (Test-SkipValue $rawNoTags) { return $null }

    # Prefer splitting on en-dash / em-dash / spaced hyphen
    $m = [regex]::Match($rawNoTags, '^(.+?)\s+(?:–|—|-)\s+(.+)$')
    if (-not $m.Success) { return $null }

    $artistRaw = $m.Groups[1].Value.Trim()
    $workRaw = Strip-WorkQuotes $m.Groups[2].Value.Trim()
    # Also remove trailing parenthetical like "(feat. X)"? Keep work title intact unless it's "(Korean)"
    if ((Test-SkipValue $artistRaw) -or (Test-SkipValue $workRaw)) { return $null }

    $aInfo = Split-Bilingual $artistRaw
    $wInfo = Split-Bilingual $workRaw
    return @{
        Artist        = $aInfo.Primary
        ArtistAliases = $aInfo.Aliases
        Work          = $wInfo.Primary
        WorkAliases   = $wInfo.Aliases
    }
}

function Extract-Year([string]$Text) {
    $m = [regex]::Match($Text, '\b(19\d{2}|20\d{2})\b')
    if ($m.Success) { return [int]$m.Groups[1].Value }
    return 0
}

# Accumulators: dictionary keyed by normalized artist::work
$albumMap = @{}
$singleMap = @{}

function Add-AwardEntry {
    param(
        [hashtable]$Map,
        [string]$Kind, # "album" or "single"
        [string]$Artist,
        [string[]]$ArtistAliases,
        [string]$Title,
        [string[]]$TitleAliases,
        [string]$Award,
        [int]$Year,
        [int]$Ceremony,
        [string]$Category,
        [bool]$Won,
        [bool]$Major
    )
    if ((Test-SkipValue $Artist) -or (Test-SkipValue $Title) -or $Year -lt 1980 -or $Year -gt 2030) { return }
    $dispArtist = (Clean-ArtistPrimary $Artist).Trim()
    if (Test-SkipValue $dispArtist) { return }
    $dispTitle = (Strip-WorkQuotes $Title).Trim()
    if (Test-SkipValue $dispTitle) { return }

    $nArtist = Normalize-Key $dispArtist
    $nTitle = Normalize-Key $dispTitle
    if ([string]::IsNullOrWhiteSpace($nArtist) -or [string]::IsNullOrWhiteSpace($nTitle)) { return }

    $recKey = "${nArtist}::${nTitle}"
    if (-not $Map.ContainsKey($recKey)) {
        $Map[$recKey] = @{
            artist        = $dispArtist
            artistAliases = New-Object System.Collections.Generic.List[string]
            title         = $dispTitle
            titleAliases  = New-Object System.Collections.Generic.List[string]
            entries       = New-Object System.Collections.Generic.List[object]
            entryKeys     = @{}
        }
    }
    $rec = $Map[$recKey]

    # Collect aliases
    if ($Artist -ne $dispArtist -and -not $rec.artistAliases.Contains($Artist)) {
        $rec.artistAliases.Add($Artist)
    }
    if ($ArtistAliases) {
        foreach ($al in $ArtistAliases) {
            if (-not [string]::IsNullOrWhiteSpace($al) -and $al -ne $rec.artist -and -not $rec.artistAliases.Contains($al)) {
                $rec.artistAliases.Add($al)
            }
        }
    }
    if ($TitleAliases) {
        foreach ($al in $TitleAliases) {
            if (-not [string]::IsNullOrWhiteSpace($al) -and $al -ne $rec.title -and -not $rec.titleAliases.Contains($al)) {
                $rec.titleAliases.Add($al)
            }
        }
    }

    $eKey = "$Award|$Year|$(Normalize-Key $Category)"
    if ($rec.entryKeys.ContainsKey($eKey)) {
        $existing = $rec.entryKeys[$eKey]
        if ($Won) { $existing.won = $true }
        if ($Major) { $existing.major = $true }
        if ($Ceremony -gt 0 -and $existing.ceremony -le 0) { $existing.ceremony = $Ceremony }
        return
    }

    $entry = [ordered]@{
        award    = $Award
        ceremony = $Ceremony
        year     = $Year
        category = $Category
        won      = $Won
        major    = $Major
    }
    $rec.entryKeys[$eKey] = $entry
    $rec.entries.Add($entry)
}

function Map-KmaCategory([string]$RawCat) {
    $c = (Clean-Text $RawCat) -replace '\s*\(Grand Prize\)\s*', '' -replace '\s*–\s*', ' - '
    $c = [regex]::Replace($c, '\s+', ' ').Trim()
    switch -Regex ($c) {
        '^Album of the Year$'                              { return @{ Kind="album"; Cat="年度专辑"; Major=$true } }
        '^Song of the Year$'                               { return @{ Kind="single"; Cat="年度歌曲"; Major=$true } }
        '^Best Pop Album$'                                 { return @{ Kind="album"; Cat="最佳流行专辑"; Major=$false } }
        '^Best Pop Song$'                                  { return @{ Kind="single"; Cat="最佳流行歌曲"; Major=$false } }
        '^Best K-?Pop Album$'                              { return @{ Kind="album"; Cat="最佳 K-Pop 专辑"; Major=$false } }
        '^Best K-?Pop Song$'                               { return @{ Kind="single"; Cat="最佳 K-Pop 歌曲"; Major=$false } }
        '^Best Rock Album$'                                { return @{ Kind="album"; Cat="最佳摇滚专辑"; Major=$false } }
        '^Best Rock Song$'                                 { return @{ Kind="single"; Cat="最佳摇滚歌曲"; Major=$false } }
        '^Best Modern Rock Album$'                         { return @{ Kind="album"; Cat="最佳现代摇滚专辑"; Major=$false } }
        '^Best Modern Rock Song$'                          { return @{ Kind="single"; Cat="最佳现代摇滚歌曲"; Major=$false } }
        '^Best Metal\s*(&|and)\s*Hardcore Album$'          { return @{ Kind="album"; Cat="最佳金属与硬核专辑"; Major=$false } }
        '^Best Folk Album$'                                { return @{ Kind="album"; Cat="最佳民谣专辑"; Major=$false } }
        '^Best Folk Song$'                                 { return @{ Kind="single"; Cat="最佳民谣歌曲"; Major=$false } }
        '^Best Dance\s*(&|and)\s*Electronic Album$'        { return @{ Kind="album"; Cat="最佳舞曲与电子专辑"; Major=$false } }
        '^Best Dance\s*(&|and)\s*Electronic Song$'         { return @{ Kind="single"; Cat="最佳舞曲与电子歌曲"; Major=$false } }
        '^Best Rap\s*(&|and)\s*Hip[\s\-]*Hop Album$'       { return @{ Kind="album"; Cat="最佳说唱与嘻哈专辑"; Major=$false } }
        '^Best Rap\s*(&|and)\s*Hip[\s\-]*Hop Song$'        { return @{ Kind="single"; Cat="最佳说唱与嘻哈歌曲"; Major=$false } }
        '^Best R\s*&\s*B\s*(&|and)\s*Soul Album$'          { return @{ Kind="album"; Cat="最佳 R&B 与灵魂乐专辑"; Major=$false } }
        '^Best R\s*&\s*B\s*(&|and)\s*Soul Song$'           { return @{ Kind="single"; Cat="最佳 R&B 与灵魂乐歌曲"; Major=$false } }
        '^Best Jazz Performance Album$'                    { return @{ Kind="album"; Cat="最佳爵士演奏专辑"; Major=$false } }
        '^Best Jazz Vocal Album$'                          { return @{ Kind="album"; Cat="最佳爵士人声专辑"; Major=$false } }
        '^Best Global Contemporary Album$'                 { return @{ Kind="album"; Cat="最佳全球当代音乐专辑"; Major=$false } }
        '^Best Jazz\s*(&|and)\s*Crossover Album\s*-\s*Jazz$'      { return @{ Kind="album"; Cat="最佳爵士专辑"; Major=$false } }
        '^Best Jazz\s*(&|and)\s*Crossover Album\s*-\s*Crossover$' { return @{ Kind="album"; Cat="最佳跨界专辑"; Major=$false } }
        '^Best Jazz\s*(&|and)\s*Crossover Album$'          { return @{ Kind="album"; Cat="最佳爵士与跨界专辑"; Major=$false } }
        '^Best Jazz\s*(&|and)\s*Crossover Song$'           { return @{ Kind="single"; Cat="最佳爵士与跨界歌曲"; Major=$false } }
        '^Best Film\s*(&|and)\s*TV Soundtrack Album$'      { return @{ Kind="album"; Cat="最佳影视原声专辑"; Major=$false } }
        default { return $null }
    }
}

# ==========================================================
# 1. KMA main summary page (en:Korean_Music_Awards)
# ==========================================================
Write-Host "[1/5] Fetching KMA main page (en:Korean_Music_Awards)..." -ForegroundColor Cyan
$kmaHtml = Invoke-WikiParse -Lang "en" -Title "Korean_Music_Awards"
$kmaCount = 0
if ($kmaHtml) {
    $tokens = [regex]::Matches($kmaHtml, '(?is)(<h[23]\b[^>]*>(.*?)</h[23]>)|(<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>)')
    $currentCat = $null
    foreach ($tk in $tokens) {
        if ($tk.Groups[1].Success) {
            $hText = Clean-Text $tk.Groups[2].Value
            $currentCat = Map-KmaCategory $hText
        } elseif ($tk.Groups[3].Success -and $null -ne $currentCat) {
            $grid = Expand-HtmlTable $tk.Groups[3].Value
            if ($grid.Count -lt 2) { continue }
            $header = $grid[0]
            $yCol = -1; $aCol = -1; $wCol = -1
            for ($c = 0; $c -lt $header.Count; $c++) {
                $ht = $header[$c].Text.ToLowerInvariant()
                if ($ht -match '^year') { $yCol = $c }
                elseif ($ht -match 'winner|artist|recipient|musician') { if ($aCol -lt 0) { $aCol = $c } }
                elseif ($ht -match 'album|song|work|title|track') { if ($wCol -lt 0) { $wCol = $c } }
            }
            if ($yCol -lt 0 -or $aCol -lt 0 -or $wCol -lt 0) { continue }
            for ($r = 1; $r -lt $grid.Count; $r++) {
                $row = $grid[$r]
                if ($row.Count -le [Math]::Max($yCol, [Math]::Max($aCol, $wCol))) { continue }
                $y = Extract-Year $row[$yCol].Text
                if ($y -lt 2004 -or $y -gt 2027) { continue }
                $aCell = $row[$aCol]
                $wCell = $row[$wCol]
                if ((Test-SkipValue $aCell.Text) -or (Test-SkipValue $wCell.Text)) { continue }
                $aInfo = Split-Bilingual $aCell.Html
                $wInfo = Split-Bilingual $wCell.Html
                $cer = $y - 2003
                $targetMap = if ($currentCat.Kind -eq "album") { $albumMap } else { $singleMap }
                Add-AwardEntry -Map $targetMap -Kind $currentCat.Kind `
                    -Artist $aInfo.Primary -ArtistAliases $aInfo.Aliases `
                    -Title $wInfo.Primary -TitleAliases $wInfo.Aliases `
                    -Award "KMA" -Year $y -Ceremony $cer `
                    -Category $currentCat.Cat -Won $true -Major $currentCat.Major
                $kmaCount++
            }
            $currentCat = $null
        }
    }
}
Write-Host "    KMA summary winners parsed: $kmaCount" -ForegroundColor Gray
Start-Sleep -Milliseconds $DelayMs

# ==========================================================
# 2. KMA individual ceremony pages (1st, 19th-23rd) for nominees & bilingual aliases
# ==========================================================
$kmaCerPages = @(
    @{ Cer = 1;  Year = 2004; Title = "1st_Korean_Music_Awards" },
    @{ Cer = 19; Year = 2022; Title = "19th_Korean_Music_Awards" },
    @{ Cer = 20; Year = 2023; Title = "20th_Korean_Music_Awards" },
    @{ Cer = 21; Year = 2024; Title = "21st_Korean_Music_Awards" },
    @{ Cer = 22; Year = 2025; Title = "22nd_Korean_Music_Awards" },
    @{ Cer = 23; Year = 2026; Title = "23rd_Korean_Music_Awards" }
)
$kmaNomCount = 0
foreach ($cp in $kmaCerPages) {
    Write-Host "[2/5] Fetching KMA nominees: $($cp.Title)..." -ForegroundColor Cyan
    $cHtml = Invoke-WikiParse -Lang "en" -Title $cp.Title
    if (-not $cHtml) { continue }
    $tds = [regex]::Matches($cHtml, '(?is)<td\b[^>]*>(.*?)</td>')
    foreach ($td in $tds) {
        $tdHtml = $td.Groups[1].Value
        $catM = [regex]::Match($tdHtml, '(?is)<div[^>]*>\s*<b>(.*?)</b>\s*</div>')
        if (-not $catM.Success) { continue }
        $mapped = Map-KmaCategory $catM.Groups[1].Value
        if ($null -eq $mapped) { continue }
        $targetMap = if ($mapped.Kind -eq "album") { $albumMap } else { $singleMap }

        # Extract winner + nested nominee list
        $outerM = [regex]::Match($tdHtml, '(?is)<ul>\s*<li>(.*?)</li>\s*</ul>')
        if (-not $outerM.Success) { continue }
        $outerContent = $outerM.Groups[1].Value
        # Winner is text before nested <ul>
        $nestedIdx = $outerContent.IndexOf("<ul", [System.StringComparison]::OrdinalIgnoreCase)
        $winnerPart = if ($nestedIdx -ge 0) { $outerContent.Substring(0, $nestedIdx) } else { $outerContent }
        $wParsed = Split-ArtistAndWorkHtml $winnerPart
        if ($wParsed) {
            Add-AwardEntry -Map $targetMap -Kind $mapped.Kind `
                -Artist $wParsed.Artist -ArtistAliases $wParsed.ArtistAliases `
                -Title $wParsed.Work -TitleAliases $wParsed.WorkAliases `
                -Award "KMA" -Year $cp.Year -Ceremony $cp.Cer `
                -Category $mapped.Cat -Won $true -Major $mapped.Major
            $kmaNomCount++
        }
        if ($nestedIdx -ge 0) {
            $nestedHtml = $outerContent.Substring($nestedIdx)
            $liMatches = [regex]::Matches($nestedHtml, '(?is)<li>(.*?)</li>')
            foreach ($li in $liMatches) {
                $nParsed = Split-ArtistAndWorkHtml $li.Groups[1].Value
                if ($nParsed) {
                    Add-AwardEntry -Map $targetMap -Kind $mapped.Kind `
                        -Artist $nParsed.Artist -ArtistAliases $nParsed.ArtistAliases `
                        -Title $nParsed.Work -TitleAliases $nParsed.WorkAliases `
                        -Award "KMA" -Year $cp.Year -Ceremony $cp.Cer `
                        -Category $mapped.Cat -Won $false -Major $mapped.Major
                    $kmaNomCount++
                }
            }
        }
    }
    Start-Sleep -Milliseconds $DelayMs
}
Write-Host "    KMA ceremony nominee+winner entries parsed: $kmaNomCount" -ForegroundColor Gray

# Helper for MMA / MAMA winner+nominee tables
function Parse-DaesangTables {
    param(
        [string]$PageTitle,
        [string]$AwardCode,
        [string]$Kind,
        [string]$CategoryZh,
        [hashtable]$TargetMap
    )
    $secs = Invoke-WikiSections -Lang "en" -Title $PageTitle
    $html = Invoke-WikiParse -Lang "en" -Title $PageTitle -Section "1"
    if (-not $html) { return 0 }
    $count = 0
    $tables = [regex]::Matches($html, '(?is)<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>')
    foreach ($tb in $tables) {
        $grid = Expand-HtmlTable $tb.Value
        if ($grid.Count -lt 2) { continue }
        $header = $grid[0]
        $yCol = -1; $aCol = -1; $wCol = -1; $nCol = -1
        for ($c = 0; $c -lt $header.Count; $c++) {
            $ht = $header[$c].Text.ToLowerInvariant()
            if ($ht -match '^year') { $yCol = $c }
            elseif ($ht -match 'winner|artist') { if ($aCol -lt 0) { $aCol = $c } }
            elseif ($ht -match 'album|song|work|winning') { if ($wCol -lt 0) { $wCol = $c } }
            elseif ($ht -match 'nominee') { if ($nCol -lt 0) { $nCol = $c } }
        }
        if ($yCol -lt 0 -or $aCol -lt 0 -or $wCol -lt 0) { continue }
        for ($r = 1; $r -lt $grid.Count; $r++) {
            $row = $grid[$r]
            if ($row.Count -le [Math]::Max($yCol, [Math]::Max($aCol, $wCol))) { continue }
            $yText = $row[$yCol].Text
            $y = Extract-Year $yText
            if ($y -lt 1999 -or $y -gt 2027) { continue }
            $cer = 0
            $cerM = [regex]::Match($yText, '\((\d+)(?:st|nd|rd|th)\)')
            if ($cerM.Success) { $cer = [int]$cerM.Groups[1].Value }

            $aCell = $row[$aCol]; $wCell = $row[$wCol]
            if (-not (Test-SkipValue $aCell.Text) -and -not (Test-SkipValue $wCell.Text)) {
                $aInfo = Split-Bilingual $aCell.Html
                $wInfo = Split-Bilingual $wCell.Html
                Add-AwardEntry -Map $TargetMap -Kind $Kind `
                    -Artist $aInfo.Primary -ArtistAliases $aInfo.Aliases `
                    -Title $wInfo.Primary -TitleAliases $wInfo.Aliases `
                    -Award $AwardCode -Year $y -Ceremony $cer `
                    -Category $CategoryZh -Won $true -Major $true
                $count++
            }
            if ($nCol -ge 0 -and $nCol -lt $row.Count -and $row[$nCol].Html -match '<li') {
                $liMatches = [regex]::Matches($row[$nCol].Html, '(?is)<li\b[^>]*>(.*?)</li>')
                foreach ($li in $liMatches) {
                    $np = Split-ArtistAndWorkHtml $li.Groups[1].Value
                    if ($np) {
                        Add-AwardEntry -Map $TargetMap -Kind $Kind `
                            -Artist $np.Artist -ArtistAliases $np.ArtistAliases `
                            -Title $np.Work -TitleAliases $np.WorkAliases `
                            -Award $AwardCode -Year $y -Ceremony $cer `
                            -Category $CategoryZh -Won $false -Major $true
                        $count++
                    }
                }
            }
        }
    }
    return $count
}

# ==========================================================
# 3. MMA (Melon Music Awards)
# ==========================================================
Write-Host "[3/5] Fetching MMA Album & Song of the Year..." -ForegroundColor Cyan
$mmaA = Parse-DaesangTables -PageTitle "Melon_Music_Award_for_Album_of_the_Year" -AwardCode "MMA" -Kind "album" -CategoryZh "年度专辑大赏" -TargetMap $albumMap
Start-Sleep -Milliseconds $DelayMs
$mmaS = Parse-DaesangTables -PageTitle "Melon_Music_Award_for_Song_of_the_Year" -AwardCode "MMA" -Kind "single" -CategoryZh "年度歌曲大赏" -TargetMap $singleMap
Start-Sleep -Milliseconds $DelayMs
Write-Host "    MMA parsed: album=$mmaA single=$mmaS" -ForegroundColor Gray

# ==========================================================
# 4. MAMA Awards
# ==========================================================
Write-Host "[4/5] Fetching MAMA Album & Song of the Year..." -ForegroundColor Cyan
$mamaA = Parse-DaesangTables -PageTitle "MAMA_Award_for_Album_of_the_Year" -AwardCode "MAMA" -Kind "album" -CategoryZh "年度专辑大赏" -TargetMap $albumMap
Start-Sleep -Milliseconds $DelayMs
$mamaS = Parse-DaesangTables -PageTitle "MAMA_Award_for_Song_of_the_Year" -AwardCode "MAMA" -Kind "single" -CategoryZh "年度歌曲大赏" -TargetMap $singleMap
Start-Sleep -Milliseconds $DelayMs
Write-Host "    MAMA parsed: album=$mamaA single=$mamaS" -ForegroundColor Gray

# ==========================================================
# 5. GDA (Golden Disc Awards)
# ==========================================================
Write-Host "[5/5] Fetching GDA Album & Digital Song Daesang..." -ForegroundColor Cyan
$gdaSecs = Invoke-WikiSections -Lang "en" -Title "Golden_Disc_Awards"
$gdaCount = 0
foreach ($gs in $gdaSecs) {
    $line = [string]$gs.line
    $kind = $null; $catZh = $null; $tMap = $null
    if ($line -match 'Album of the Year\s*\(Album Daesang\)') {
        $kind = "album"; $catZh = "唱片大赏"; $tMap = $albumMap
    } elseif ($line -match 'Song of the Year\s*\(Digital Daesang\)') {
        $kind = "single"; $catZh = "音源大赏"; $tMap = $singleMap
    } else { continue }
    $gHtml = Invoke-WikiParse -Lang "en" -Title "Golden_Disc_Awards" -Section ([string]$gs.index)
    if (-not $gHtml) { continue }
    $tMatch = [regex]::Match($gHtml, '(?is)<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>')
    if (-not $tMatch.Success) { continue }
    $grid = Expand-HtmlTable $tMatch.Value
    if ($grid.Count -lt 2) { continue }
    for ($r = 1; $r -lt $grid.Count; $r++) {
        $row = $grid[$r]
        if ($row.Count -lt 3) { continue }
        $y = Extract-Year $row[0].Text
        if ($y -lt 1986 -or $y -gt 2027) { continue }
        $aText = $row[1].Text; $wText = $row[2].Text
        if ((Test-SkipValue $aText) -or (Test-SkipValue $wText)) { continue }
        $aInfo = Split-Bilingual $row[1].Html
        $wInfo = Split-Bilingual $row[2].Html
        $cer = $y - 1985
        Add-AwardEntry -Map $tMap -Kind $kind `
            -Artist $aInfo.Primary -ArtistAliases $aInfo.Aliases `
            -Title $wInfo.Primary -TitleAliases $wInfo.Aliases `
            -Award "GDA" -Year $y -Ceremony $cer `
            -Category $catZh -Won $true -Major $true
        $gdaCount++
    }
    Start-Sleep -Milliseconds $DelayMs
}
Write-Host "    GDA Daesang parsed: $gdaCount" -ForegroundColor Gray

# Finalize records
$awardOrder = @{ "KMA" = 1; "GDA" = 2; "MMA" = 3; "MAMA" = 4 }
function Finalize-Map([hashtable]$Map, [string]$TitlePropName) {
    $out = New-Object System.Collections.Generic.List[object]
    foreach ($rec in $Map.Values) {
        $sortedEntries = @($rec.entries | Sort-Object `
            @{ Expression = { if ($_.won) { 0 } else { 1 } } }, `
            @{ Expression = { if ($_.major) { 0 } else { 1 } } }, `
            @{ Expression = { -$_.year } }, `
            @{ Expression = { if ($awardOrder.ContainsKey($_.award)) { $awardOrder[$_.award] } else { 9 } } })
        $wins = @($sortedEntries | Where-Object { $_.won }).Count
        $noms = $sortedEntries.Count
        $majorWin = @($sortedEntries | Where-Object { $_.won -and $_.major }).Count -gt 0

        $obj = [ordered]@{
            artist = $rec.artist
        }
        if ($rec.artistAliases.Count -gt 0) {
            $obj["artistAliases"] = @($rec.artistAliases | Sort-Object)
        }
        $obj[$TitlePropName] = $rec.title
        if ($rec.titleAliases.Count -gt 0) {
            $obj["titleAliases"] = @($rec.titleAliases | Sort-Object)
        }
        $obj["wins"] = $wins
        $obj["noms"] = $noms
        $obj["majorWin"] = $majorWin
        $obj["entries"] = $sortedEntries
        $out.Add($obj)
    }
    return @($out | Sort-Object @{ Expression = { if ($_.majorWin) { 0 } else { 1 } } }, @{ Expression = { -$_.wins } }, @{ Expression = { -$_.noms } }, { $_.artist }, { $_[$TitlePropName] })
}

$payload = [ordered]@{
    albums  = Finalize-Map -Map $albumMap -TitlePropName "album"
    singles = Finalize-Map -Map $singleMap -TitlePropName "track"
}

$json = $payload | ConvertTo-Json -Depth 6 -Compress
$outDir = Split-Path -Parent $OutPath
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }
[System.IO.File]::WriteAllText($OutPath, $json, (New-Object System.Text.UTF8Encoding($false)))

$kb = [Math]::Round((Get-Item $OutPath).Length / 1KB, 1)
Write-Host ""
Write-Host "[OK] Saved $OutPath ($kb KB): albums=$($payload.albums.Count), singles=$($payload.singles.Count)" -ForegroundColor Green
