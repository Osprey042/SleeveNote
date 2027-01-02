# sync_jp_awards.ps1
# Fetches verified Japanese music awards data from Japanese & English Wikipedia API:
#   - CDSA (CDショップ大賞 / 日本 CD 店大赏): 1st-18th (2009-2026) Grand Prize (赤/青), Runner-up, Finalists (deduped)
#   - JRA (日本レコード大賞 / 日本唱片大赏): 1st-68th Grand Prix songs, 36th-68th Excellent Work songs & Best/Excellent Album awards,
#     plus en:Japan_Record_Award_for_Best_Album (1980-1993 backfill + English/Romaji title aliases)
#   - MAJ (MUSIC AWARDS JAPAN): 2025-2026 major categories & album categories (winners + nominees)
# Outputs Data/jp_awards.json with { "albums": [...], "singles": [...] }.

[CmdletBinding()]
param(
    [string]$OutPath = "",
    [int]$MaxJraCeremony = 68,
    [int]$DelayMs = 180
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
if ([string]::IsNullOrWhiteSpace($OutPath)) {
    $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    $OutPath = Join-Path $scriptDir "..\Data\jp_awards.json"
}

$UserAgent = "SleeveNote/1.6.0 (https://github.com/Osprey042/SleeveNote; data-sync)"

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
    for ($attempt = 1; $attempt -le 4; $attempt++) {
        try {
            $resp = Invoke-RestMethod -Uri $url -Headers @{ "User-Agent" = $UserAgent } -TimeoutSec 25
            if ($resp.error -or -not $resp.parse -or -not $resp.parse.sections) { return @() }
            return @($resp.parse.sections)
        } catch {
            if ($attempt -lt 4) { Start-Sleep -Milliseconds (1000 * $attempt); continue }
            return @()
        }
    }
    return @()
}

function Fold-FullWidth([string]$S) {
    if ([string]::IsNullOrEmpty($S)) { return "" }
    $sb = New-Object System.Text.StringBuilder($S.Length)
    foreach ($ch in $S.ToCharArray()) {
        $code = [int][char]$ch
        if ($code -eq 0x3000) { [void]$sb.Append(' ') }
        elseif ($code -ge 0xFF01 -and $code -le 0xFF5E) { [void]$sb.Append([char]($code - 0xFEE0)) }
        else { [void]$sb.Append($ch) }
    }
    return $sb.ToString()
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
    $t = [regex]::Replace($t, '\s+', ' ').Trim()
    return Fold-FullWidth $t
}

function Clean-TrailingCountry([string]$S) {
    if ([string]::IsNullOrWhiteSpace($S)) { return "" }
    return [regex]::Replace($S, '\s*[\(（]\s*(?:韓国|日本|台湾|中国|タイ|インドネシア|フィリピン|マレーシア|ベトナム|香港|アメリカ|イギリス|オーストラリア)\s*[\)）]\s*$', '').Trim()
}

function Clean-WorkTitle([string]$S) {
    if ([string]::IsNullOrWhiteSpace($S)) { return "" }
    $t = Clean-TrailingCountry $S.Trim()
    $t = [regex]::Replace($t, '\s*[\(（]\s*(?:英語版|日本語版|韓国語版|English\s*(?:ver\.?|version)|Japanese\s*(?:ver\.?|version))\s*[\)）]\s*$', '', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase).Trim()
    $t = $t.Trim('「', '」', '『', '』', '"', "'", [char]0x201C, [char]0x201D, ' ')
    $t = [regex]::Replace($t, '\s+', ' ').Trim()
    return $t
}

$script:CanonicalArtistMap = @{
    "fujii kaze" = "藤井風"
    "kaze fujii" = "藤井風"
    "kenshi yonezu" = "米津玄師"
    "yonezu kenshi" = "米津玄師"
    "hikaru utada" = "宇多田ヒカル"
    "utada hikaru" = "宇多田ヒカル"
    "gen hoshino" = "星野源"
    "sheena ringo" = "椎名林檎"
    "official hige dandism" = "Official髭男dism"
    "sakanaction" = "サカナクション"
    "aimyon" = "あいみょん"
    "yorushika" = "ヨルシカ"
    "spitz" = "スピッツ"
    "southern all stars" = "サザンオールスターズ"
    "arashi" = "嵐"
    "nogizaka46" = "乃木坂46"
    "sakurazaka46" = "櫻坂46"
    "keyakizaka46" = "欅坂46"
    "namie amuro" = "安室奈美恵"
    "ayumi hamasaki" = "浜崎あゆみ"
    "kana nishino" = "西野カナ"
    "ikimonogakari" = "いきものがかり"
    "ryokuoushoku shakai" = "緑黄色社会"
    "hitsujibungaku" = "羊文学"
    "ayano kaneko" = "カネコアヤノ"
    "yuta orisaka" = "折坂悠太"
}

function Clean-ArtistText([string]$S) {
    if ([string]::IsNullOrWhiteSpace($S)) { return "" }
    $t = Clean-TrailingCountry $S.Trim()
    $t = [regex]::Replace($t, '\s*[\(（](?:レーベル|作詞|作曲|編曲|プロデュース|制作|注).*?[\)）]\s*$', '').Trim()
    $t = [regex]::Replace($t, '^(?:歌手|アーティスト)[：:]\s*', '').Trim()
    $t = [regex]::Replace($t, '\s+', ' ').Trim()
    return $t
}

function Normalize-Key([string]$S) {
    if ([string]::IsNullOrWhiteSpace($S)) { return "" }
    $k = (Fold-FullWidth $S).Normalize([System.Text.NormalizationForm]::FormD)
    $sb = New-Object System.Text.StringBuilder($k.Length)
    foreach ($ch in $k.ToCharArray()) {
        $cat = [System.Globalization.CharUnicodeInfo]::GetUnicodeCategory($ch)
        if ($cat -ne [System.Globalization.UnicodeCategory]::NonSpacingMark) { [void]$sb.Append($ch) }
    }
    $r = $sb.ToString().ToLowerInvariant()
    $r = $r -replace '&', ' and '
    $r = [regex]::Replace($r, '[^\p{L}\p{Nd}\s]', ' ')
    $r = [regex]::Replace($r, '\s+', ' ').Trim()
    if ($r.StartsWith("the ") -and $r.Length -gt 4) { $r = $r.Substring(4) }
    return $r
}

function Test-SkipValue([string]$S) {
    if ([string]::IsNullOrWhiteSpace($S)) { return $true }
    $t = $S.Trim()
    if ($t -match '^(?:なし|該当なし|未発表|未定|N/A|—|–|-|\?|\s*)$') { return $true }
    if ($t -match '引用エラー|<ref|^\^|^Oricon(?:\s+\d+)?$|という名前の注釈|無効な|閲覧|https?://|www\.') { return $true }
    return $false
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

function Parse-JaArtistWork([string]$Text, [bool]$IsAlbum) {
    $t = Clean-TrailingCountry (Fold-FullWidth $Text.Trim())
    # Remove trailing record label / release annotations like "(ソニー・ミュージック)" or "（1994年...）"
    $t = [regex]::Replace($t, '\s*[\(（][^\)）]*(?:レコード|ミュージック|エンタテインメント|レーベル|エイベックス|ユニバーサル|ソニー|ポニーキャニオン|ビクター|コロムビア|ワーナー|トイズファクトリー|キング|テイチク|ポリドール|EMI|東芝|徳間|バップ|ドリーミュージック|発売|販売)[^\)）]*[\)）]\s*$', '').Trim()
    $t = [regex]::Replace($t, '\s*[\(（](?:作詞|作曲|編曲|歌|歌唱|曲)[^\)）]*[\)）]\s*$', '').Trim()

    if ($IsAlbum) {
        # Format 1: Artist『Album』
        $m = [regex]::Match($t, '^(.+?)\s*『([^『』]+)』')
        if ($m.Success) {
            return @{ Artist = (Clean-ArtistText $m.Groups[1].Value); Work = (Clean-WorkTitle $m.Groups[2].Value) }
        }
        # Format 2: 『Album』 - Artist / 『Album』（Artist）
        $m2 = [regex]::Match($t, '^『([^『』]+)』\s*(?:[-–—/／]|[\(（])\s*([^\)）]+?)\s*[\)）]?\s*$')
        if ($m2.Success) {
            return @{ Artist = (Clean-ArtistText $m2.Groups[2].Value); Work = (Clean-WorkTitle $m2.Groups[1].Value) }
        }
        # Format 2b: 『Album』 Artist (e.g. 『Fantôme』宇多田ヒカル or 『YELLOW DANCER』 星野源)
        $m2b = [regex]::Match($t, '^『([^『』]+)』\s*([^\s\-–—/／\(（].+)$')
        if ($m2b.Success) {
            $ar = Clean-ArtistText $m2b.Groups[2].Value
            $wk = Clean-WorkTitle $m2b.Groups[1].Value
            if (-not (Test-SkipValue $ar) -and -not (Test-SkipValue $wk)) {
                return @{ Artist = $ar; Work = $wk }
            }
        }
        # Format 3: Artist「Album」
        $m3 = [regex]::Match($t, '^(.+?)\s*「([^「」]+)」')
        if ($m3.Success) {
            return @{ Artist = (Clean-ArtistText $m3.Groups[1].Value); Work = (Clean-WorkTitle $m3.Groups[2].Value) }
        }
    } else {
        # Format 1: Artist「Song」
        $m = [regex]::Match($t, '^(.+?)\s*「([^「」]+)」')
        if ($m.Success) {
            return @{ Artist = (Clean-ArtistText $m.Groups[1].Value); Work = (Clean-WorkTitle $m.Groups[2].Value) }
        }
        # Format 2: 「Song」 - Artist / 「Song」（Artist）
        $m2 = [regex]::Match($t, '^「([^「」]+)」\s*(?:[-–—/／]|[\(（])\s*([^\)）]+?)\s*[\)）]?\s*$')
        if ($m2.Success) {
            return @{ Artist = (Clean-ArtistText $m2.Groups[2].Value); Work = (Clean-WorkTitle $m2.Groups[1].Value) }
        }
        # Format 3: Song - Artist or Song（Artist）
        $m3 = [regex]::Match($t, '^(.+?)\s*[-–—]\s*(.+)$')
        if ($m3.Success) {
            return @{ Artist = (Clean-ArtistText $m3.Groups[2].Value); Work = (Clean-WorkTitle $m3.Groups[1].Value) }
        }
    }
    return $null
}

function Extract-Int([string]$Text, [string]$Pattern) {
    $m = [regex]::Match($Text, $Pattern)
    if ($m.Success) { return [int]$m.Groups[1].Value }
    return 0
}

$albumMap = @{}
$singleMap = @{}

function Add-JpAwardEntry {
    param(
        [hashtable]$Map,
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
    if ((Test-SkipValue $Artist) -or (Test-SkipValue $Title) -or $Year -lt 1958 -or $Year -gt 2030) { return }
    $rawDispArtist = (Clean-ArtistText $Artist).Trim()
    $dispArtist = $rawDispArtist
    $normRawA = Normalize-Key $rawDispArtist
    $extraAliases = New-Object System.Collections.Generic.List[string]
    if ($script:CanonicalArtistMap.ContainsKey($normRawA)) {
        $dispArtist = $script:CanonicalArtistMap[$normRawA]
        if ($rawDispArtist -ne $dispArtist) { $extraAliases.Add($rawDispArtist) }
    }
    $dispTitle = (Clean-WorkTitle $Title).Trim()
    if ((Test-SkipValue $dispArtist) -or (Test-SkipValue $dispTitle)) { return }
    $nA = Normalize-Key $dispArtist
    $nT = Normalize-Key $dispTitle
    if ([string]::IsNullOrWhiteSpace($nA) -or [string]::IsNullOrWhiteSpace($nT)) { return }

    $recKey = "${nA}::${nT}"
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
    foreach ($al in $extraAliases) {
        if (-not [string]::IsNullOrWhiteSpace($al) -and $al -ne $rec.artist -and -not $rec.artistAliases.Contains($al)) {
            $rec.artistAliases.Add($al)
        }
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
        $ex = $rec.entryKeys[$eKey]
        if ($Won) { $ex.won = $true }
        if ($Major) { $ex.major = $true }
        if ($Ceremony -gt 0 -and $ex.ceremony -le 0) { $ex.ceremony = $Ceremony }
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

# Track CDSA winners and JRA Grand Prix winners to prevent redundant finalist/nominee entries
$cdsaWinnerCerKeys = @{}
$jraGpCerKeys = @{}

# ==========================================================
# 1. CDSA (CDショップ大賞) - ja:CDショップ大賞
# ==========================================================
Write-Host "[1/4] Fetching CDSA (ja:CDショップ大賞)..." -ForegroundColor Cyan
$cdsaSecs = Invoke-WikiSections -Lang "ja" -Title "CDショップ大賞"
$cdsaGrandCount = 0; $cdsaRunnerCount = 0; $cdsaFinCount = 0

function Parse-CdsaTable([string]$Html, [string]$Mode) {
    $tM = [regex]::Match($Html, '(?is)<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>')
    if (-not $tM.Success) { return 0 }
    $grid = Expand-HtmlTable $tM.Value
    $added = 0
    for ($r = 1; $r -lt $grid.Count; $r++) {
        $row = $grid[$r]
        if ($row.Count -lt 4) { continue }
        $cer = Extract-Int $row[0].Text '(\d+)'
        $yr = Extract-Int $row[1].Text '(20\d{2})'
        if ($yr -lt 2009 -or $yr -gt 2030) { continue }

        # Detect 赤 / 青 subcolumn when row has 5 columns and col 2 is 赤 or 青
        $colorTag = ""
        $aIdx = 2; $wIdx = 3
        if ($row.Count -ge 5) {
            $c2 = $row[2].Text.Trim()
            if ($c2 -eq "赤" -or $c2 -eq "青") {
                $colorTag = $c2
                $aIdx = 3; $wIdx = 4
            } else {
                $aIdx = 3; $wIdx = 4
            }
        }
        $artist = $row[$aIdx].Text
        $album = $row[$wIdx].Text
        if ((Test-SkipValue $artist) -or (Test-SkipValue $album)) { continue }
        # Skip category headers accidentally repeated
        if ($artist -eq "アーティスト" -or $album -eq "作品") { continue }

        $key = "$cer|$(Normalize-Key $artist)|$(Normalize-Key $album)"
        if ($Mode -eq "grand") {
            $cat = if ($colorTag -eq "赤") { "大赏〈赤〉" } elseif ($colorTag -eq "青") { "大赏〈青〉" } else { "大赏" }
            Add-JpAwardEntry -Map $albumMap -Artist $artist -ArtistAliases @() -Title $album -TitleAliases @() `
                -Award "CDSA" -Year $yr -Ceremony $cer -Category $cat -Won $true -Major $true
            $cdsaWinnerCerKeys[$key] = $true
            $added++
        } elseif ($Mode -eq "runner") {
            Add-JpAwardEntry -Map $albumMap -Artist $artist -ArtistAliases @() -Title $album -TitleAliases @() `
                -Award "CDSA" -Year $yr -Ceremony $cer -Category "准大赏" -Won $true -Major $false
            $cdsaWinnerCerKeys[$key] = $true
            $added++
        } elseif ($Mode -eq "finalist") {
            if ($cdsaWinnerCerKeys.ContainsKey($key)) { continue }
            Add-JpAwardEntry -Map $albumMap -Artist $artist -ArtistAliases @() -Title $album -TitleAliases @() `
                -Award "CDSA" -Year $yr -Ceremony $cer -Category "入赏作品" -Won $false -Major $false
            $added++
        }
    }
    return $added
}

# Parse 大賞 and 準大賞 FIRST so $cdsaWinnerCerKeys is populated before 入賞
foreach ($s in $cdsaSecs) {
    if ($s.line -eq "大賞") {
        $h = Invoke-WikiParse -Lang "ja" -Title "CDショップ大賞" -Section ([string]$s.index)
        if ($h) { $cdsaGrandCount = Parse-CdsaTable $h "grand" }
        Start-Sleep -Milliseconds $DelayMs
    } elseif ($s.line -eq "準大賞") {
        $h = Invoke-WikiParse -Lang "ja" -Title "CDショップ大賞" -Section ([string]$s.index)
        if ($h) { $cdsaRunnerCount = Parse-CdsaTable $h "runner" }
        Start-Sleep -Milliseconds $DelayMs
    }
}
foreach ($s in $cdsaSecs) {
    if ($s.line -eq "入賞") {
        $h = Invoke-WikiParse -Lang "ja" -Title "CDショップ大賞" -Section ([string]$s.index)
        if ($h) { $cdsaFinCount = Parse-CdsaTable $h "finalist" }
        Start-Sleep -Milliseconds $DelayMs
    }
}
Write-Host "    CDSA parsed: grand=$cdsaGrandCount runner=$cdsaRunnerCount finalist(deduped)=$cdsaFinCount" -ForegroundColor Gray

# ==========================================================
# 2. JRA (日本レコード大賞) Grand Prix Songs (1959-2026)
# ==========================================================
Write-Host "[2/4] Fetching JRA Grand Prix songs (ja:日本レコード大賞)..." -ForegroundColor Cyan
$jraMainSecs = Invoke-WikiSections -Lang "ja" -Title "日本レコード大賞"
$jraGpCount = 0
foreach ($s in $jraMainSecs) {
    if ($s.line -match '歴代大賞受賞曲') {
        $h = Invoke-WikiParse -Lang "ja" -Title "日本レコード大賞" -Section ([string]$s.index)
        if ($h) {
            $tM = [regex]::Match($h, '(?is)<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>')
            if ($tM.Success) {
                $grid = Expand-HtmlTable $tM.Value
                for ($r = 1; $r -lt $grid.Count; $r++) {
                    $row = $grid[$r]
                    if ($row.Count -lt 4) { continue }
                    $cer = Extract-Int $row[0].Text '(\d+)'
                    $yr = Extract-Int $row[1].Text '(19\d{2}|20\d{2})'
                    if ($yr -lt 1959 -or $yr -gt 2030) { continue }
                    $song = Clean-WorkTitle $row[2].Text
                    $artist = Clean-ArtistText $row[3].Text
                    if ((Test-SkipValue $song) -or (Test-SkipValue $artist)) { continue }
                    Add-JpAwardEntry -Map $singleMap -Artist $artist -ArtistAliases @() -Title $song -TitleAliases @() `
                        -Award "JRA" -Year $yr -Ceremony $cer -Category "日本唱片大赏" -Won $true -Major $true
                    $jraGpCerKeys["$cer|$(Normalize-Key $artist)|$(Normalize-Key $song)"] = $true
                    $jraGpCerKeys["$cer||$(Normalize-Key $song)"] = $true
                    $jraGpCount++
                }
            }
        }
        Start-Sleep -Milliseconds $DelayMs
        break
    }
}
Write-Host "    JRA Grand Prix songs parsed: $jraGpCount" -ForegroundColor Gray

# ==========================================================
# 3. JRA ceremony pages 36..68 (1994-2026) + en:Japan_Record_Award_for_Best_Album
# ==========================================================
Write-Host "[3/4] Fetching JRA ceremonies 36..$MaxJraCeremony (albums + Excellent Work songs)..." -ForegroundColor Cyan
$jraSongNomCount = 0; $jraAlbCount = 0

function Extract-ListItemsFromSectionHtml([string]$Html) {
    $items = New-Object System.Collections.Generic.List[string]
    # Strip MediaWiki reference lists so citation errors/footnotes are never parsed as award entries
    $cleanedHtml = [regex]::Replace($Html, '(?is)<ol\b[^>]*class="[^"]*references[^"]*"[^>]*>.*?</ol>', '')
    $cleanedHtml = [regex]::Replace($cleanedHtml, '(?is)<div\b[^>]*class="[^"]*reflist[^"]*"[^>]*>.*?</div>', '')
    $liMatches = [regex]::Matches($cleanedHtml, '(?is)<li\b[^>]*>(.*?)</li>')
    foreach ($li in $liMatches) {
        $txt = Clean-Text $li.Groups[1].Value
        if (-not (Test-SkipValue $txt)) { $items.Add($txt) }
    }
    if ($items.Count -eq 0) {
        # Fallback: check wikitable rows
        $tM = [regex]::Match($Html, '(?is)<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>')
        if ($tM.Success) {
            $grid = Expand-HtmlTable $tM.Value
            for ($r = 1; $r -lt $grid.Count; $r++) {
                $row = $grid[$r]
                if ($row.Count -ge 2) {
                    $joined = (($row | ForEach-Object { $_.Text }) -join " - ")
                    if (-not (Test-SkipValue $joined)) { $items.Add($joined) }
                }
            }
        }
    }
    return $items
}

for ($cer = 36; $cer -le $MaxJraCeremony; $cer++) {
    $yr = 1958 + $cer
    $pageTitle = "第${cer}回日本レコード大賞"
    $secs = Invoke-WikiSections -Lang "ja" -Title $pageTitle
    if ($secs.Count -eq 0) { continue }

    # Prefer fetching individual small sections for speed
    foreach ($s in $secs) {
        $ln = [string]$s.line
        if ($ln -match '^優秀作品賞') {
            $h = Invoke-WikiParse -Lang "ja" -Title $pageTitle -Section ([string]$s.index)
            if ($h) {
                $lis = Extract-ListItemsFromSectionHtml $h
                foreach ($li in $lis) {
                    $pw = Parse-JaArtistWork -Text $li -IsAlbum $false
                    if ($pw -and -not (Test-SkipValue $pw.Artist) -and -not (Test-SkipValue $pw.Work)) {
                        $songNorm = Normalize-Key $pw.Work
                        $key1 = "$cer|$(Normalize-Key $pw.Artist)|$songNorm"
                        $key2 = "$cer||$songNorm"
                        if ($jraGpCerKeys.ContainsKey($key1) -or $jraGpCerKeys.ContainsKey($key2)) { continue }
                        Add-JpAwardEntry -Map $singleMap -Artist $pw.Artist -ArtistAliases @() -Title $pw.Work -TitleAliases @() `
                            -Award "JRA" -Year $yr -Ceremony $cer -Category "优秀作品赏" -Won $false -Major $false
                        $jraSongNomCount++
                    }
                }
            }
            Start-Sleep -Milliseconds 90
        }
        elseif ($ln -match '^(最優秀アルバム賞|優秀アルバム賞|特別アルバム賞)') {
            $isBest = $ln -match '^最優秀アルバム賞'
            $catZh = if ($isBest) { "最优秀专辑赏" } elseif ($ln -match '^特別アルバム賞') { "特别专辑赏" } else { "优秀专辑赏" }
            $h = Invoke-WikiParse -Lang "ja" -Title $pageTitle -Section ([string]$s.index)
            if ($h) {
                # Prefer table parsing if present (album title + artist columns)
                $tM = [regex]::Match($h, '(?is)<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>')
                $parsedAny = $false
                if ($tM.Success) {
                    $grid = Expand-HtmlTable $tM.Value
                    if ($grid.Count -ge 2) {
                        $hdr = $grid[0]
                        $aCol = -1; $wCol = -1
                        for ($c = 0; $c -lt $hdr.Count; $c++) {
                            $ht = $hdr[$c].Text
                            if ($ht -match 'アーティスト|歌手') { $aCol = $c }
                            elseif ($ht -match 'アルバム|作品|タイトル') { $wCol = $c }
                        }
                        if ($aCol -ge 0 -and $wCol -ge 0) {
                            for ($r = 1; $r -lt $grid.Count; $r++) {
                                $row = $grid[$r]
                                if ($row.Count -le [Math]::Max($aCol, $wCol)) { continue }
                                $ar = Clean-ArtistText $row[$aCol].Text
                                $al = Clean-WorkTitle $row[$wCol].Text
                                if (-not (Test-SkipValue $ar) -and -not (Test-SkipValue $al)) {
                                    Add-JpAwardEntry -Map $albumMap -Artist $ar -ArtistAliases @() -Title $al -TitleAliases @() `
                                        -Award "JRA" -Year $yr -Ceremony $cer -Category $catZh -Won $true -Major $isBest
                                    $jraAlbCount++
                                    $parsedAny = $true
                                }
                            }
                        }
                    }
                }
                if (-not $parsedAny) {
                    $lis = Extract-ListItemsFromSectionHtml $h
                    foreach ($li in $lis) {
                        $pw = Parse-JaArtistWork -Text $li -IsAlbum $true
                        if ($pw -and -not (Test-SkipValue $pw.Artist) -and -not (Test-SkipValue $pw.Work)) {
                            Add-JpAwardEntry -Map $albumMap -Artist $pw.Artist -ArtistAliases @() -Title $pw.Work -TitleAliases @() `
                                -Award "JRA" -Year $yr -Ceremony $cer -Category $catZh -Won $true -Major $isBest
                            $jraAlbCount++
                        }
                    }
                }
            }
            Start-Sleep -Milliseconds 90
        }
    }
    Start-Sleep -Milliseconds $DelayMs
}
Write-Host "    JRA 36-68 parsed: songs(nom/deduped)=$jraSongNomCount albums=$jraAlbCount" -ForegroundColor Gray

# Backfill 1980-1993 Best Album & enrich English/Romaji aliases from en:Japan_Record_Award_for_Best_Album
Write-Host "    Enriching JRA Best Album from en:Japan_Record_Award_for_Best_Album..." -ForegroundColor Cyan
$jraEnHtml = Invoke-WikiParse -Lang "en" -Title "Japan_Record_Award_for_Best_Album"
$jraEnBackfill = 0; $jraEnAlias = 0
if ($jraEnHtml) {
    $tables = [regex]::Matches($jraEnHtml, '(?is)<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>')
    foreach ($tb in $tables) {
        $grid = Expand-HtmlTable $tb.Value
        if ($grid.Count -lt 2) { continue }
        for ($r = 1; $r -lt $grid.Count; $r++) {
            $row = $grid[$r]
            if ($row.Count -lt 3) { continue }
            $yr = Extract-Int $row[0].Text '(19\d{2}|20\d{2})'
            if ($yr -lt 1980 -or $yr -gt 2027) { continue }
            $cer = $yr - 1958

            $aParts = @([regex]::Split($row[1].Html, '(?is)<br\s*/?>') | ForEach-Object { Clean-Text $_ } | Where-Object { -not (Test-SkipValue $_) })
            $wParts = @([regex]::Split($row[2].Html, '(?is)<br\s*/?>') | ForEach-Object { Clean-Text $_ } | Where-Object { -not (Test-SkipValue $_) })
            $n = [Math]::Min($aParts.Count, $wParts.Count)
            for ($i = 0; $i -lt $n; $i++) {
                $enArtist = $aParts[$i].Trim()
                $enWorkRaw = $wParts[$i].Trim()
                # Check if enWorkRaw has "Romaji (Japanese)"
                $romaji = $enWorkRaw
                $jpHint = ""
                $m = [regex]::Match($enWorkRaw, '^(.+?)\s*\(([^()]*[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}][^()]*)\)\s*$')
                if ($m.Success) {
                    $romaji = $m.Groups[1].Value.Trim()
                    $jpHint = ($m.Groups[2].Value -split '\s+' | Select-Object -First 1).Trim()
                }
                if ($yr -le 1993) {
                    $titleMain = if ($jpHint) { $jpHint } else { $romaji }
                    $tAliases = if ($jpHint -and $romaji -ne $jpHint) { @($romaji) } else { @() }
                    Add-JpAwardEntry -Map $albumMap -Artist $enArtist -ArtistAliases @() -Title $titleMain -TitleAliases $tAliases `
                        -Award "JRA" -Year $yr -Ceremony $cer -Category "最优秀专辑赏" -Won $true -Major $true
                    $jraEnBackfill++
                } else {
                    # Match existing ja record for same year & attach English/Romaji aliases
                    $matched = $false
                    foreach ($rec in $albumMap.Values) {
                        $hasYear = @($rec.entries | Where-Object { $_.award -eq "JRA" -and $_.year -eq $yr -and $_.category -eq "最优秀专辑赏" }).Count -gt 0
                        if (-not $hasYear) { continue }
                        $nEn = Normalize-Key $romaji
                        $nRec = Normalize-Key $rec.title
                        $nJp = if ($jpHint) { Normalize-Key $jpHint } else { "" }
                        if ($nEn -eq $nRec -or ($nJp -and $nJp -eq $nRec) -or ($nEn.Length -ge 4 -and $nRec.Contains($nEn))) {
                            if (-not $rec.artistAliases.Contains($enArtist) -and $enArtist -ne $rec.artist) { $rec.artistAliases.Add($enArtist) }
                            if (-not $rec.titleAliases.Contains($romaji) -and $romaji -ne $rec.title) { $rec.titleAliases.Add($romaji) }
                            $jraEnAlias++
                            $matched = $true
                        }
                    }
                    # If ceremony only has 1 Best Album winner that year, attach safely
                    if (-not $matched) {
                        $cands = @($albumMap.Values | Where-Object { @($_.entries | Where-Object { $_.award -eq "JRA" -and $_.year -eq $yr -and $_.category -eq "最优秀专辑赏" }).Count -gt 0 })
                        if ($cands.Count -eq 1) {
                            $rec = $cands[0]
                            if (-not $rec.artistAliases.Contains($enArtist) -and $enArtist -ne $rec.artist) { $rec.artistAliases.Add($enArtist) }
                            if (-not $rec.titleAliases.Contains($romaji) -and $romaji -ne $rec.title) { $rec.titleAliases.Add($romaji) }
                            $jraEnAlias++
                        }
                    }
                }
            }
        }
    }
}
Write-Host "    JRA en backfill=$jraEnBackfill, aliases attached=$jraEnAlias" -ForegroundColor Gray

# ==========================================================
# 4. MAJ (MUSIC AWARDS JAPAN) 2025 & 2026
# ==========================================================
Write-Host "[4/4] Fetching MAJ (ja:MUSIC_AWARDS_JAPAN)..." -ForegroundColor Cyan
$majCount = 0

function Translate-MajGenre([string]$Ja) {
    $t = $Ja
    $t = $t -replace 'ジャズ', '爵士'
    $t = $t -replace 'ロック', '摇滚'
    $t = $t -replace 'ポップス|ポップ', '流行'
    $t = $t -replace 'ヒップホップ/ラップ|ヒップホップ', '嘻哈'
    $t = $t -replace 'クラシック', '古典'
    $t = $t -replace 'ダンス/エレクトロニック|ダンス', '舞曲'
    $t = $t -replace 'カントリー', '乡村'
    $t = $t -replace 'インディーズ|インディー', '独立'
    $t = $t -replace 'オルタナティブ', '另类'
    $t = $t -replace 'アニメ', '动画'
    $t = $t -replace 'ボーカロイド', 'Vocaloid'
    $t = $t -replace 'リイシュー', '重发'
    $t = $t -replace 'サウンドトラック', '原声'
    $t = $t -replace 'ロングヒット', '长青热门'
    $t = $t -replace 'ライブ', '现场'
    $t = $t -replace 'アルバム賞', '专辑赏'
    $t = $t -replace '楽曲賞', '歌曲赏'
    $t = $t -replace '最優秀', '最优秀'
    return $t.Trim()
}

function Parse-MajNomineePage([string]$PageTitle, [int]$Ceremony, [int]$Year) {
    $added = 0
    $secs = Invoke-WikiSections -Lang "ja" -Title $PageTitle
    foreach ($s in $secs) {
        $ln = [string]$s.line
        if ($ln -notmatch '^(主要6部門|アルバムカテゴリー|アルバム)$') { continue }
        $h = Invoke-WikiParse -Lang "ja" -Title $PageTitle -Section ([string]$s.index)
        if (-not $h) { continue }
        $tds = [regex]::Matches($h, '(?is)<td\b[^>]*>(.*?)</td>')
        foreach ($td in $tds) {
            $tdHtml = $td.Groups[1].Value
            $catM = [regex]::Match($tdHtml, '(?is)<div[^>]*>\s*<b>(.*?)</b>\s*</div>')
            if (-not $catM.Success) { continue }
            $rawCat = Clean-Text $catM.Groups[1].Value
            $isAlbum = $false; $isMajor = $false; $catZh = $null; $tMap = $null

            if ($rawCat -match '最優秀アルバム賞') {
                $isAlbum = $true; $isMajor = $true; $catZh = "最优秀专辑赏"; $tMap = $albumMap
            } elseif ($rawCat -match '最優秀.+アルバム賞') {
                $isAlbum = $true; $isMajor = $false; $catZh = (Translate-MajGenre $rawCat); $tMap = $albumMap
            } elseif ($rawCat -match '最優秀楽曲賞') {
                $isAlbum = $false; $isMajor = $true; $catZh = "最优秀歌曲赏"; $tMap = $singleMap
            } elseif ($rawCat -match 'Top Global Hit From Japan') {
                $isAlbum = $false; $isMajor = $true; $catZh = "Top Global Hit From Japan"; $tMap = $singleMap
            } elseif ($rawCat -match '最優秀アジア楽曲賞') {
                $isAlbum = $false; $isMajor = $false; $catZh = "最优秀亚洲歌曲赏"; $tMap = $singleMap
            } else { continue }

            $outerM = [regex]::Match($tdHtml, '(?is)<ul>\s*<li>(.*?)</li>\s*</ul>')
            if (-not $outerM.Success) { continue }
            $outer = $outerM.Groups[1].Value
            $nestedIdx = $outer.IndexOf("<ul", [System.StringComparison]::OrdinalIgnoreCase)
            $winPart = if ($nestedIdx -ge 0) { $outer.Substring(0, $nestedIdx) } else { $outer }
            $winText = Clean-Text $winPart
            $wp = Parse-JaArtistWork -Text $winText -IsAlbum $isAlbum
            if ($wp -and -not (Test-SkipValue $wp.Artist) -and -not (Test-SkipValue $wp.Work)) {
                Add-JpAwardEntry -Map $tMap -Artist $wp.Artist -ArtistAliases @() -Title $wp.Work -TitleAliases @() `
                    -Award "MAJ" -Year $Year -Ceremony $Ceremony -Category $catZh -Won $true -Major $isMajor
                $added++
            }
            if ($nestedIdx -ge 0) {
                $nomHtml = $outer.Substring($nestedIdx)
                foreach ($li in [regex]::Matches($nomHtml, '(?is)<li\b[^>]*>(.*?)</li>')) {
                    $nt = Clean-Text $li.Groups[1].Value
                    $np = Parse-JaArtistWork -Text $nt -IsAlbum $isAlbum
                    if ($np -and -not (Test-SkipValue $np.Artist) -and -not (Test-SkipValue $np.Work)) {
                        Add-JpAwardEntry -Map $tMap -Artist $np.Artist -ArtistAliases @() -Title $np.Work -TitleAliases @() `
                            -Award "MAJ" -Year $Year -Ceremony $Ceremony -Category $catZh -Won $false -Major $isMajor
                        $added++
                    }
                }
            }
        }
        Start-Sleep -Milliseconds $DelayMs
    }
    return $added
}

$majCount += Parse-MajNomineePage -PageTitle "MUSIC_AWARDS_JAPAN_2025" -Ceremony 1 -Year 2025
$majCount += Parse-MajNomineePage -PageTitle "MUSIC_AWARDS_JAPAN_2026" -Ceremony 2 -Year 2026

# Also cross-check summary table on ja:MUSIC_AWARDS_JAPAN to ensure all major winners exist
$majMainSecs = Invoke-WikiSections -Lang "ja" -Title "MUSIC_AWARDS_JAPAN"
foreach ($s in $majMainSecs) {
    if ($s.line -match '主要部門歴代受賞作品') {
        $h = Invoke-WikiParse -Lang "ja" -Title "MUSIC_AWARDS_JAPAN" -Section ([string]$s.index)
        if ($h) {
            $tM = [regex]::Match($h, '(?is)<table\b[^>]*class="[^"]*wikitable[^"]*"[^>]*>.*?</table>')
            if ($tM.Success) {
                $grid = Expand-HtmlTable $tM.Value
                for ($r = 1; $r -lt $grid.Count; $r++) {
                    $row = $grid[$r]
                    if ($row.Count -lt 8) { continue }
                    $cer = Extract-Int $row[0].Text '(\d+)'
                    $yr = Extract-Int $row[1].Text '(20\d{2})'
                    if ($yr -lt 2025) { continue }
                    $cols = @(
                        @{ Idx=2; IsAlb=$false; Cat="最优秀歌曲赏"; Maj=$true },
                        @{ Idx=5; IsAlb=$true;  Cat="最优秀专辑赏"; Maj=$true },
                        @{ Idx=6; IsAlb=$false; Cat="Top Global Hit From Japan"; Maj=$true },
                        @{ Idx=7; IsAlb=$false; Cat="最优秀亚洲歌曲赏"; Maj=$false }
                    )
                    foreach ($c in $cols) {
                        $txt = $row[$c.Idx].Text
                        if (Test-SkipValue $txt) { continue }
                        $pw = Parse-JaArtistWork -Text $txt -IsAlbum $c.IsAlb
                        if ($pw -and -not (Test-SkipValue $pw.Artist) -and -not (Test-SkipValue $pw.Work)) {
                            $tm = if ($c.IsAlb) { $albumMap } else { $singleMap }
                            Add-JpAwardEntry -Map $tm -Artist $pw.Artist -ArtistAliases @() -Title $pw.Work -TitleAliases @() `
                                -Award "MAJ" -Year $yr -Ceremony $cer -Category $c.Cat -Won $true -Major $c.Maj
                        }
                    }
                }
            }
        }
        break
    }
}
Write-Host "    MAJ nominee+winner entries parsed: $majCount" -ForegroundColor Gray

# Finalize JSON
$albumOrder = @{ "CDSA" = 1; "JRA" = 2; "MAJ" = 3 }
$singleOrder = @{ "JRA" = 1; "MAJ" = 2; "CDSA" = 3 }

function Finalize-JpMap([hashtable]$Map, [string]$TitlePropName, [hashtable]$OrderMap) {
    $out = New-Object System.Collections.Generic.List[object]
    foreach ($rec in $Map.Values) {
        $sortedEntries = @($rec.entries | Sort-Object `
            @{ Expression = { if ($_.won) { 0 } else { 1 } } }, `
            @{ Expression = { if ($_.major) { 0 } else { 1 } } }, `
            @{ Expression = { -$_.year } }, `
            @{ Expression = { if ($OrderMap.ContainsKey($_.award)) { $OrderMap[$_.award] } else { 9 } } })
        $wins = @($sortedEntries | Where-Object { $_.won }).Count
        $noms = $sortedEntries.Count
        $majorWin = @($sortedEntries | Where-Object { $_.won -and $_.major }).Count -gt 0

        $obj = [ordered]@{ artist = $rec.artist }
        if ($rec.artistAliases.Count -gt 0) { $obj["artistAliases"] = @($rec.artistAliases | Sort-Object) }
        $obj[$TitlePropName] = $rec.title
        if ($rec.titleAliases.Count -gt 0) { $obj["titleAliases"] = @($rec.titleAliases | Sort-Object) }
        $obj["wins"] = $wins
        $obj["noms"] = $noms
        $obj["majorWin"] = $majorWin
        $obj["entries"] = $sortedEntries
        $out.Add($obj)
    }
    return @($out | Sort-Object @{ Expression = { if ($_.majorWin) { 0 } else { 1 } } }, @{ Expression = { -$_.wins } }, @{ Expression = { -$_.noms } }, { $_.artist }, { $_[$TitlePropName] })
}

$payload = [ordered]@{
    albums  = Finalize-JpMap -Map $albumMap -TitlePropName "album" -OrderMap $albumOrder
    singles = Finalize-JpMap -Map $singleMap -TitlePropName "track" -OrderMap $singleOrder
}

$json = $payload | ConvertTo-Json -Depth 6 -Compress
$outDir = Split-Path -Parent $OutPath
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }
[System.IO.File]::WriteAllText($OutPath, $json, (New-Object System.Text.UTF8Encoding($false)))

$kb = [Math]::Round((Get-Item $OutPath).Length / 1KB, 1)
Write-Host ""
Write-Host "[OK] Saved $OutPath ($kb KB): albums=$($payload.albums.Count), singles=$($payload.singles.Count)" -ForegroundColor Green
