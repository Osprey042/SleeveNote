# sync_gma_awards.ps1
# Fetches verified Golden Melody Awards (台湾金曲奖) nominations & winners (1st - 37th ceremonies, 1990 - 2026)
# from Chinese Wikipedia (zh.wikipedia.org) in Simplified Chinese (variant=zh-cn)
# and builds Data/gma_albums.json with exact, deduplicated entry counts.

[CmdletBinding()]
param(
    [string]$OutPath = "",
    [int]$MaxCeremony = 37,
    [int]$DelayMs = 280
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
if ([string]::IsNullOrWhiteSpace($OutPath)) {
    $scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
    $OutPath = Join-Path $scriptDir "..\Data\gma_albums.json"
}

$UserAgent = "SleeveNote/1.5.0 (https://github.com/Osprey042/SleeveNote; data-sync)"

# Load Windows native Traditional->Simplified helper as belt-and-suspenders for any residual traditional chars
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class GmaZhConv {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int LCMapStringEx(string lpLocaleName, uint dwMapFlags, string lpSrcStr, int cchSrc, char[] lpDestStr, int cchDest, IntPtr lpVersionInformation, IntPtr lpReserved, IntPtr sortHandle);
    public static string ToSimplified(string s) {
        if (string.IsNullOrEmpty(s)) return s;
        int len = LCMapStringEx(null, 0x02000000u, s, s.Length, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (len <= 0) return s;
        var buf = new char[len];
        LCMapStringEx(null, 0x02000000u, s, s.Length, buf, len, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return new string(buf);
    }
}
"@

function Invoke-WikiParse([string]$Title) {
    $url = "https://zh.wikipedia.org/w/api.php?action=parse&prop=text&variant=zh-cn&format=json&redirects=1&page=" + [Uri]::EscapeDataString($Title)
    for ($attempt = 1; $attempt -le 5; $attempt++) {
        try {
            $resp = Invoke-RestMethod -Uri $url -Headers @{ "User-Agent" = $UserAgent } -TimeoutSec 25
            if ($resp.error) {
                if ($resp.error.code -eq "missingtitle") { return $null }
                throw "Wiki API error: $($resp.error.code) - $($resp.error.info)"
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
                Write-Warning "Retry $attempt for '$Title' (HTTP $status), waiting ${wait}ms..."
                Start-Sleep -Milliseconds $wait
                continue
            }
            throw
        }
    }
    return $null
}

function Clean-HtmlText([string]$Html) {
    if ([string]::IsNullOrEmpty($Html)) { return "" }
    $t = $Html
    $t = [regex]::Replace($t, '(?is)<style[^>]*>.*?</style>', ' ')
    $t = [regex]::Replace($t, '(?is)<script[^>]*>.*?</script>', ' ')
    $t = [regex]::Replace($t, '(?is)<sup[^>]*>.*?</sup>', '')
    $t = [regex]::Replace($t, '(?is)<span[^>]*class="mw-editsection"[^>]*>.*?</span>', '')
    $t = [regex]::Replace($t, '(?is)<br\s*/?>', ' / ')
    $t = [regex]::Replace($t, '(?is)<[^>]+>', '')
    $t = [System.Net.WebUtility]::HtmlDecode($t)
    $t = $t -replace '\[编辑\]', '' -replace '\[注\s*\d+\]', ''
    $t = $t -replace '\u200E|\u200F|\uFEFF|\u00A0', ' '
    $t = [regex]::Replace($t, '\s+', ' ').Trim()
    # Fold full-width ASCII chars
    $sb = New-Object System.Text.StringBuilder($t.Length)
    foreach ($ch in $t.ToCharArray()) {
        $code = [int][char]$ch
        if ($code -eq 0x3000) { [void]$sb.Append(' ') }
        elseif ($code -ge 0xFF01 -and $code -le 0xFF5E) { [void]$sb.Append([char]($code - 0xFEE0)) }
        else { [void]$sb.Append($ch) }
    }
    return [GmaZhConv]::ToSimplified($sb.ToString().Trim())
}

function Normalize-Key([string]$S) {
    if ([string]::IsNullOrWhiteSpace($S)) { return "" }
    $k = [GmaZhConv]::ToSimplified($S).ToLowerInvariant()
    $k = $k -replace '[《》〈〉「」『』""''（）\(\)\[\]\s\-_·•∙／/、,&]+', ''
    return $k.Trim()
}

function Normalize-AlbumTitle([string]$Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return "" }
    $s = $Raw.Trim()
    # Remove outer book title marks
    $m = [regex]::Match($s, '《([^《》]+)》')
    if ($m.Success) {
        $s = $m.Groups[1].Value.Trim()
    } else {
        # Handle nested 《〈大濛〉电影原声带》 or 《一路以来(电影《富都青年》主题曲)》
        $m2 = [regex]::Match($s, '《(.+)》')
        if ($m2.Success) { $s = $m2.Groups[1].Value.Trim() }
    }
    $s = $s -replace '（导演[：:].*?）', '' -replace '\(导演[：:].*?\)', ''
    $s = [regex]::Replace($s, '\s+', ' ').Trim()
    return [GmaZhConv]::ToSimplified($s)
}

function Normalize-ArtistName([string]$Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return "" }
    $s = $Raw.Trim()
    # Strip trailing ";制作人:..." / "；制作人：..." from summary tables
    $s = [regex]::Replace($s, '\s*[;；]\s*(?:制作人|词|曲|编曲|录音)[：:].*$', '')
    # Strip trailing member-list / real-name parentheticals whether preceded by "/" or directly attached
    # e.g. "落日飞车(罗尊龙、...)" / "顽童MJ116(瘦子E.SO、...)" / "icyball冰球乐团(王、Nelson、...)" / "CJ MiT(谢金融)"
    for ($i = 0; $i -lt 2; $i++) {
        $next = [regex]::Replace($s, '^(.{2,}?)\s*(?:/\s*)?[\(（][^\)）]+[\)）]\s*$', '$1')
        if ($next -eq $s) { break }
        $s = $next.Trim()
    }
    # Strip trailing notes like （演唱）, （制作）, etc.
    $s = [regex]::Replace($s, '\s*[（\(][^）\)]*(?:注|粤语|改名|原名|已故|追授|团名|组合)[^）\)]*[）\)]', '')
    $s = [regex]::Replace($s, '^(?:演唱|歌手|演唱者)[：:]\s*', '')
    $s = [regex]::Replace($s, '\s*[\/|]\s*$', '')
    $s = [regex]::Replace($s, '\s+', ' ').Trim()
    # Keep first performer if multiple separated by " / " before song bracket
    if ($s -match '^([^/]+?)\s*/\s*〈') { $s = $Matches[1].Trim() }
    # Remove duplicated exact self separated by "/" (e.g. "周杰伦 / 周杰伦")
    if ($s -match '^(.+?)\s*/\s*\1$') { $s = $Matches[1].Trim() }
    if ($s.Length -gt 50) { return "" }
    return [GmaZhConv]::ToSimplified($s)
}

function Clean-SongTitle([string]$Raw) {
    if ([string]::IsNullOrWhiteSpace($Raw)) { return "" }
    $s = $Raw.Trim()
    # Remove embedded album title 《...》
    $s = [regex]::Replace($s, '《.+》', '').Trim()
    # Remove outer angle brackets 〈...〉
    $m = [regex]::Match($s, '〈([^〉]+)〉')
    if ($m.Success) { $s = $m.Groups[1].Value.Trim() }
    $s = [regex]::Replace($s, '\s*[（\(]导演[：:].*?[）\)]', '').Trim()
    $s = [regex]::Replace($s, '\s*-\s*$', '').Trim()
    $s = $s -replace '^[／/\s]+|[／/\s]+$', ''
    $s = [regex]::Replace($s, '\s+', ' ').Trim()
    if ($s -match '^[「『"](.+)[」』"]$') { $s = $Matches[1].Trim() }
    return [GmaZhConv]::ToSimplified($s)
}

function Normalize-CategoryName([string]$Raw) {
    $c = [GmaZhConv]::ToSimplified($Raw)
    $c = [regex]::Replace($c, '\s*（[^）]*）\s*', '').Trim()
    $c = [regex]::Replace($c, '\s*\([^)]*\)\s*', '').Trim()
    $c = [regex]::Replace($c, '\s+', '').Trim()
    return $c
}

function Get-CategoryPriority([string]$Cat) {
    if ($Cat -match '^年度专辑') { return 0 }
    if ($Cat -match '最佳流行音乐演唱专辑|最佳演唱专辑|最佳专辑奖') { return 1 }
    if ($Cat -match '最佳(?:华语|国语)专辑|最佳国语流行音乐演唱专辑') { return 2 }
    if ($Cat -match '最佳(?:台语|客语|原住民语)专辑') { return 3 }
    if ($Cat -match '年度歌曲') { return 4 }
    if ($Cat -match '最佳(?:华语|国语)(?:男|女)(?:歌手|演唱人)') { return 5 }
    if ($Cat -match '最佳(?:台语|客语|原住民语|方言)(?:男|女)(?:歌手|演唱人)') { return 6 }
    if ($Cat -match '最佳乐团|最佳演唱组合|最佳重唱组合|最佳演唱组') { return 7 }
    if ($Cat -match '最佳新人|最佳演唱新人|新人奖') { return 8 }
    if ($Cat -match '评审团奖') { return 9 }
    if ($Cat -match '最佳专辑制作人') { return 10 }
    if ($Cat -match '最佳单曲制作人') { return 11 }
    if ($Cat -match '最佳作曲人|最佳作词人|最佳编曲人') { return 12 }
    if ($Cat -match '录音专辑|最佳录音') { return 13 }
    if ($Cat -match '音乐录影带|最佳MV') { return 14 }
    if ($Cat -match '装帧设计') { return 15 }
    return 20
}

function Is-SkipAward([string]$Cat) {
    if ([string]::IsNullOrWhiteSpace($Cat)) { return $true }
    if ($Cat -notmatch '奖') { return $true }
    if ($Cat -match '特别贡献|特别奖|颁奖|入围|委员会|演奏|古典|传统|戏曲|民族|儿歌|宗教|儿童|有声书|跨界|作曲奖（传统|艺术|唱片公司|票选|观众|广播|地方戏|民俗|最佳演奏|最佳乐手') {
        return $true
    }
    if ($Cat -match '流行音乐作品类') { return $false }
    if ($Cat -match '年度专辑|年度歌曲|最佳(?:华语|国语|台语|客语|原住民语|方言|流行音乐演唱|演唱|乐团|重唱|新人|作曲|作词|编曲|专辑制作人|单曲制作人|音乐录影带|MV|单曲歌唱录影带|装帧设计|录音|男演唱人|女演唱人|演唱组|歌唱)|评审团奖|新人奖') {
        return $false
    }
    return $true
}

function Is-AlbumOfYearCat([string]$Cat) {
    return ($Cat -match '^年度专辑奖?$' -or $Cat -match '^最佳流行音乐演唱专辑奖?$' -or $Cat -match '^最佳演唱专辑奖?$' -or $Cat -match '^最佳专辑奖?$')
}

function Is-MandarinAlbumCat([string]$Cat) {
    return ($Cat -match '^最佳华语专辑奖?$' -or $Cat -match '^最佳国语专辑奖?$' -or $Cat -match '^最佳国语流行音乐演唱专辑奖?$')
}

function Is-MajorAlbumNomCat([string]$Cat) {
    return (Is-AlbumOfYearCat $Cat) -or (Is-MandarinAlbumCat $Cat) -or ($Cat -match '^最佳(?:台语|客语|原住民语)专辑奖?$')
}

function Is-PerformerAwardCat([string]$Cat) {
    return ($Cat -match '男歌手|女歌手|男演唱人|女演唱人|最佳乐团|最佳演唱组合|最佳重唱组合|最佳演唱组|最佳新人|新人奖|演唱新人')
}

function Is-SongAwardCat([string]$Cat) {
    return ($Cat -match '年度歌曲|最佳作曲|最佳作词|最佳编曲|最佳单曲制作人|音乐录影带|最佳MV|单曲歌唱录影带')
}

function Is-WinningRow([string]$RowHtml) {
    if ($RowHtml -match 'Yellow_Dots_Golden') { return $true }
    if ($RowHtml -match '🟡') { return $true }
    # Check first cell for gold star/dot or alt text
    $firstCell = [regex]::Match($RowHtml, '(?is)<t[hd][^>]*>(.*?)</t[hd]>')
    if ($firstCell.Success) {
        $fc = $firstCell.Groups[1].Value
        if ($fc -match 'Yellow_Dots|Gold_medal|Golden_medal|黄点|得奖者|获奖者|★|●|🟡') { return $true }
    }
    return $false
}

function Add-AlbumArtistMap([hashtable]$Map, [string]$Album, [string]$Artist) {
    $aKey = Normalize-Key $Album
    $cleanArt = Normalize-ArtistName $Artist
    if ([string]::IsNullOrEmpty($aKey) -or $aKey.Length -lt 1 -or [string]::IsNullOrEmpty($cleanArt)) { return }
    # Reject record label names accidentally passed as artist
    if ($cleanArt -match '有限公司|唱片|工作室|事业|企业|出版社|娱乐|音乐股份|滚石国际|华纳国际|新力哥伦比亚|环球国际|科艺百代|宝丽金|阿尔发|相信音乐|杰威尔|何乐|亚神|风潮|种子|福茂|丰华|点将|飞碟|歌林|上华|百代|索尼') { return }
    if ($cleanArt -match '^\d+$' -or $cleanArt -eq '无' -or $cleanArt -eq '从缺') { return }
    if (-not $Map.ContainsKey($aKey)) {
        $Map[$aKey] = $cleanArt
    }
}

# Step 0: Pre-seed global album -> artist map from authoritative summary pages
$globalAlbumArtist = @{}
foreach ($summaryPage in @("金曲獎最佳華語專輯獎", "年度專輯獎 (金曲獎)")) {
    Write-Host "Seeding album->artist map from '$summaryPage'..."
    $sHtml = Invoke-WikiParse $summaryPage
    if ($sHtml) {
        $rows = [regex]::Matches($sHtml, '(?is)<tr[^>]*>(.*?)</tr>')
        foreach ($r in $rows) {
            $tds = [regex]::Matches($r.Groups[1].Value, '(?is)<t[hd][^>]*>(.*?)</t[hd]>')
            foreach ($td in $tds) {
                $txt = Clean-HtmlText $td.Groups[1].Value
                if ($txt -match '《([^》]+)》[^演唱]*演唱[：:]\s*([^／/|]+)') {
                    Add-AlbumArtistMap $globalAlbumArtist $Matches[1] $Matches[2]
                } elseif ($txt -match '《([^》]+)》／[^／]+／([^／]+)') {
                    $candArt = $Matches[2].Trim() -replace '^演唱[：:]\s*', ''
                    Add-AlbumArtistMap $globalAlbumArtist $Matches[1] $candArt
                }
            }
        }
        # Also handle multi-column rows: album | artist
        foreach ($r in $rows) {
            $tds = [regex]::Matches($r.Groups[1].Value, '(?is)<td[^>]*>(.*?)</td>')
            if ($tds.Count -ge 2) {
                $c0 = Clean-HtmlText $tds[0].Groups[1].Value
                $c1 = Clean-HtmlText $tds[1].Groups[1].Value
                if ($c0 -match '《([^》]+)》' -and $c1 -notmatch '有限公司|唱片|参考|届|年度') {
                    Add-AlbumArtistMap $globalAlbumArtist $Matches[1] $c1
                }
            }
        }
    }
    Start-Sleep -Milliseconds $DelayMs
}
Write-Host "Seeded $($globalAlbumArtist.Count) album->artist pairs from summary pages."

# Helper to find column index matching regexes
function Find-ColIdx([string[]]$Cols, [string[]]$Patterns, [int[]]$Exclude = @()) {
    for ($i = 0; $i -lt $Cols.Length; $i++) {
        if ($Exclude -contains $i) { continue }
        foreach ($p in $Patterns) {
            if ($Cols[$i] -match $p) { return $i }
        }
    }
    return -1
}

# Master album dictionary: key -> ordered object
$albums = @{}

function Add-GmaRecord(
    [string]$Artist,
    [string]$Album,
    [int]$Ceremony,
    [int]$Year,
    [string]$Category,
    [string]$Work,
    [string]$Recipient,
    [bool]$Won
) {
    $normArt = Normalize-ArtistName $Artist
    $normAlb = Normalize-AlbumTitle $Album
    if ([string]::IsNullOrWhiteSpace($normArt) -or [string]::IsNullOrWhiteSpace($normAlb)) { return }
    # Reject record label accidentally parsed as artist
    if ($normArt -match '有限公司|唱片|工作室|事业|企业|出版社|国际音乐|娱乐股份|滚石国际|华纳国际|新力哥伦比亚|环球国际|科艺百代|宝丽金|阿尔发|相信音乐|杰威尔|何乐|亚神|风潮|种子|福茂|丰华|点将|飞碟|歌林|上华|百代|索尼') { return }
    if ($normAlb -match '^(?:从缺|空缺|无|-|—)$') { return }
    # Clean trailing " / " from multi-line artists when obvious single artist repeated
    if ($normArt -match '^(.+?)\s*/\s*\1$') { $normArt = $Matches[1].Trim() }

    $key = "$(Normalize-Key $normArt)::$(Normalize-Key $normAlb)"
    if (-not $albums.ContainsKey($key)) {
        $albums[$key] = [ordered]@{
            artist = $normArt
            album = $normAlb
            ceremonyStats = @{}
            entries = New-Object System.Collections.Generic.List[hashtable]
        }
    }
    $rec = $albums[$key]
    $cerKey = "$Ceremony|$Year"
    if (-not $rec.ceremonyStats.ContainsKey($cerKey)) { $rec.ceremonyStats[$cerKey] = 0 }
    $rec.ceremonyStats[$cerKey] = [int]$rec.ceremonyStats[$cerKey] + $(if ($Won) { 3 } else { 1 })

    $cleanWork = if ($Work) { Clean-SongTitle $Work } else { "" }
    if ($cleanWork -and (Normalize-Key $cleanWork) -eq (Normalize-Key $normAlb)) {
        $cleanWork = ""
    }
    $cleanRecip = if ($Recipient) { Normalize-ArtistName $Recipient } else { "" }
    if ($cleanRecip -and (Normalize-Key $cleanRecip) -eq (Normalize-Key $normArt)) {
        $cleanRecip = ""
    }

    $rec.entries.Add(@{
        category = $Category
        work = $(if ($cleanWork) { $cleanWork } else { $null })
        recipient = $(if ($cleanRecip) { $cleanRecip } else { $null })
        won = $Won
    })
}

function Parse-CeremonyTables([int]$Ceremony, [int]$Year, [string]$Html) {
    $tokens = [regex]::Matches($Html, '(?is)(<h([2-5])[^>]*>.*?</h\2>|<table\b[^>]*>.*?</table>)')
    $inTraditional = $false
    $curSection = ""
    $curAward = ""
    $parsedTables = New-Object System.Collections.Generic.List[hashtable]

    foreach ($tk in $tokens) {
        $v = $tk.Value
        if ($v -match '^<h([2-5])') {
            $lvl = [int]$Matches[1]
            $hText = Clean-HtmlText $v
            if ($hText -match '传统暨艺术|传统音乐|艺术音乐|演奏类') {
                $inTraditional = $true
                $curAward = ""
                continue
            }
            if ($lvl -le 3 -and $hText -match '演唱类|出版奖|个人奖|流行音乐|入围暨得奖|得奖暨入围') {
                $inTraditional = $false
                $curSection = $hText
                $curAward = ""
                continue
            }
            if ($lvl -le 2) {
                $inTraditional = $false
                $curSection = $hText
                $curAward = ""
                continue
            }
            if (-not $inTraditional) {
                $curAward = $hText
            }
            continue
        }

        if ($inTraditional -or -not $curAward) { continue }
        $cat = Normalize-CategoryName $curAward
        if (Is-SkipAward $cat) { continue }
        if ($curSection -match '演奏类|传统暨艺术') { continue }

        $rows = [regex]::Matches($v, '(?is)<tr[^>]*>(.*?)</tr>')
        if ($rows.Count -lt 2) { continue }

        $thMatches = [regex]::Matches($rows[0].Groups[1].Value, '(?is)<t[hd][^>]*>(.*?)</t[hd]>')
        $cols = @($thMatches | ForEach-Object { Clean-HtmlText $_.Groups[1].Value })
        if ($cols.Length -lt 2) { continue }
        # Skip presenter/committee tables
        if (($cols -join ' ') -match '颁奖人|颁发奖项|委员会成员') { continue }

        $parsedRows = New-Object System.Collections.Generic.List[hashtable]
        for ($ri = 1; $ri -lt $rows.Count; $ri++) {
            $rHtml = $rows[$ri].Groups[1].Value
            $cellMatches = [regex]::Matches($rHtml, '(?is)<t[hd][^>]*>(.*?)</t[hd]>')
            if ($cellMatches.Count -lt 2) { continue }
            $cells = @($cellMatches | ForEach-Object { Clean-HtmlText $_.Groups[1].Value })
            $won = Is-WinningRow $rHtml
            # Only shift when the leading blank marker column is genuinely omitted (not when trailing 颁奖嘉宾 column uses rowspan!)
            $offset = 0
            $hasTrailingPresenter = ($cols[$cols.Length - 1] -match '颁奖嘉宾|颁奖人')
            if ($cols[0] -eq "" -and -not $hasTrailingPresenter -and $cells.Length -eq ($cols.Length - 1) -and $cells[0] -ne "") {
                $offset = 1
            }
            $parsedRows.Add(@{
                won = $won
                cells = $cells
                offset = $offset
            })
        }
        if ($parsedRows.Count -eq 0) { continue }

        $parsedTables.Add(@{
            cat = $cat
            cols = $cols
            rows = $parsedRows
        })
    }

    # Ceremony-local album -> artist dictionary
    $localAlbumArtist = @{}

    # Pass 1: learn album -> artist from explicit columns & performer tables
    foreach ($tbl in $parsedTables) {
        $cat = $tbl.cat
        $cols = $tbl.cols
        $isPerf = Is-PerformerAwardCat $cat

        $colAlbum = Find-ColIdx $cols @('入围专辑', '收录专辑')
        $colSinger = Find-ColIdx $cols @('^演唱$', '演唱者', '^歌手$', '演唱／收录专辑', '演唱/收录专辑')
        $colNominee = Find-ColIdx $cols @('^入围者$', '得奖者')
        $colWork = Find-ColIdx $cols @('^入围作品$')

        foreach ($row in $tbl.rows) {
            $cells = $row.cells
            $off = $row.offset
            $getCell = {
                param($idx)
                $real = $idx - $off
                if ($idx -ge 0 -and $real -ge 0 -and $real -lt $cells.Length) { return $cells[$real] }
                return ""
            }

            if ($colAlbum -ge 0 -and $colSinger -ge 0 -and $colAlbum -ne $colSinger) {
                $albTxt = & $getCell $colAlbum
                $sngTxt = & $getCell $colSinger
                if ($albTxt -and $sngTxt) { Add-AlbumArtistMap $localAlbumArtist $albTxt $sngTxt }
            } elseif ($colSinger -ge 0 -and $cols[$colSinger] -match '演唱[／/]收录专辑') {
                $comb = & $getCell $colSinger
                if ($comb -match '^([^／/]+?)[／/]\s*《(.+)》') {
                    Add-AlbumArtistMap $localAlbumArtist $Matches[2] $Matches[1]
                }
            } elseif ($isPerf -and $colNominee -ge 0 -and $colWork -ge 0) {
                $nom = & $getCell $colNominee
                $wrk = & $getCell $colWork
                if ($nom -and $wrk -match '《([^》]+)》') {
                    Add-AlbumArtistMap $localAlbumArtist $Matches[1] $nom
                }
            }
        }
    }

    # Pass 2: emit structured nomination/win records
    $emitted = 0
    foreach ($tbl in $parsedTables) {
        $cat = $tbl.cat
        $cols = $tbl.cols
        $isPerf = Is-PerformerAwardCat $cat
        $isSong = Is-SongAwardCat $cat

        $colAlbum = Find-ColIdx $cols @('入围专辑', '收录专辑')
        $colSinger = Find-ColIdx $cols @('^演唱$', '演唱者', '^歌手$')
        $colSingerAlbum = Find-ColIdx $cols @('演唱[／/]收录专辑')
        $colSong = Find-ColIdx $cols @('入围歌曲')
        $colNominee = Find-ColIdx $cols @('^入围者$', '得奖者')
        $colNomineeWork = Find-ColIdx $cols @('入围者[／/]作品')
        $colWork = Find-ColIdx $cols @('^入围作品$', '^作品$')
        $colDirector = Find-ColIdx $cols @('^导演$')

        foreach ($row in $tbl.rows) {
            $cells = $row.cells
            $off = $row.offset
            $getCell = {
                param($idx)
                $real = $idx - $off
                if ($idx -ge 0 -and $real -ge 0 -and $real -lt $cells.Length) { return $cells[$real] }
                return ""
            }

            $album = ""
            $artist = ""
            $work = ""
            $recipient = ""

            # 1) Album extraction
            if ($colAlbum -ge 0) {
                $album = Normalize-AlbumTitle (& $getCell $colAlbum)
            }
            if (-not $album -and $colSingerAlbum -ge 0) {
                $sa = & $getCell $colSingerAlbum
                if ($sa -match '^([^／/]+?)[／/]\s*《(.+)》') {
                    $artist = $Matches[1].Trim()
                    $album = Normalize-AlbumTitle $Matches[2]
                } elseif ($sa -match '《(.+)》') {
                    $album = Normalize-AlbumTitle $Matches[1]
                }
            }
            if (-not $album -and $colWork -ge 0) {
                $wt = & $getCell $colWork
                if ($wt -match '《(.+)》') {
                    $album = Normalize-AlbumTitle $Matches[1]
                }
            }
            if (-not $album -and $colSong -ge 0) {
                $st = & $getCell $colSong
                if ($st -match '《(.+)》') {
                    $album = Normalize-AlbumTitle $Matches[1]
                }
            }

            if (-not $album) { continue }

            # 2) Song / Work extraction
            if ($isSong) {
                if ($colSong -ge 0) {
                    $work = Clean-SongTitle (& $getCell $colSong)
                } elseif ($colNomineeWork -ge 0) {
                    $nw = & $getCell $colNomineeWork
                    if ($nw -match '^([^／/]+?)[／/]\s*(.+)$') {
                        $recipient = $Matches[1].Trim()
                        $work = Clean-SongTitle $Matches[2]
                    } else {
                        $work = Clean-SongTitle $nw
                    }
                } elseif ($colWork -ge 0) {
                    $wt = & $getCell $colWork
                    $work = Clean-SongTitle $wt
                }
            }

            # 3) Recipient (lyricist / composer / arranger / producer / director)
            if (-not $recipient) {
                if ($colNominee -ge 0 -and -not $isPerf) {
                    $recipient = & $getCell $colNominee
                } elseif ($colDirector -ge 0) {
                    $recipient = & $getCell $colDirector
                }
            }

            # 4) Main album artist resolution
            if (-not $artist) {
                if ($colSinger -ge 0) {
                    $artist = & $getCell $colSinger
                } elseif ($isPerf -and $colNominee -ge 0) {
                    $artist = & $getCell $colNominee
                }
            }
            # Fallback to ceremony-local then global summary album->artist map
            $aKey = Normalize-Key $album
            if (-not $artist -and $localAlbumArtist.ContainsKey($aKey)) {
                $artist = $localAlbumArtist[$aKey]
            }
            if (-not $artist -and $globalAlbumArtist.ContainsKey($aKey)) {
                $artist = $globalAlbumArtist[$aKey]
            }
            # Only for album producer awards / solo self-titled when truly absent, skip rather than misattributing
            if (-not $artist) { continue }

            Add-GmaRecord -Artist $artist -Album $album -Ceremony $Ceremony -Year $Year -Category $cat -Work $work -Recipient $recipient -Won $row.won
            $emitted++
        }
    }
    return $emitted
}

for ($n = 1; $n -le $MaxCeremony; $n++) {
    $pageTitle = "第${n}屆金曲獎"
    $expectedYear = if ($n -eq 1) { 1990 } elseif ($n -le 6) { 1988 + $n } else { 1989 + $n }
    $html = Invoke-WikiParse $pageTitle
    if (-not $html) {
        Write-Warning "Skipping missing page: $pageTitle"
        continue
    }
    # Try to read actual ceremony year from first occurrences in text
    $year = $expectedYear
    $yrMatch = [regex]::Match($html, '于(199\d|20[0-2]\d)年\d{1,2}月\d{1,2}日')
    if ($yrMatch.Success) {
        $parsedYr = [int]$yrMatch.Groups[1].Value
        if ([Math]::Abs($parsedYr - $expectedYear) -le 1) { $year = $parsedYr }
    }
    $cnt = Parse-CeremonyTables -Ceremony $n -Year $year -Html $html
    Write-Host ("  [{0:D2}/{1:D2}] {2} ({3}): {4} rows parsed" -f $n, $MaxCeremony, $pageTitle, $year, $cnt)
    Start-Sleep -Milliseconds $DelayMs
}

# Deduplicate entries per album & compute exact wins/noms counts
$output = New-Object System.Collections.Generic.List[object]

foreach ($rec in $albums.Values) {
    # Pass 1: exact (normCat, normWork) dedup, keeping won=true if either won
    $byKey = @{}
    foreach ($e in $rec.entries) {
        $cKey = Normalize-Key $e.category
        $wKey = if ($e.work) { Normalize-Key $e.work } else { "" }
        $ek = "$cKey|$wKey"
        if ($byKey.ContainsKey($ek)) {
            $prev = $byKey[$ek]
            if ($e.won -and -not $prev.won) { $prev.won = $true }
            if (-not $prev.recipient -and $e.recipient) { $prev.recipient = $e.recipient }
        } else {
            $byKey[$ek] = @{
                category = $e.category
                work = $e.work
                recipient = $e.recipient
                won = [bool]$e.won
                cKey = $cKey
                wKey = $wKey
            }
        }
    }

    # Pass 2: absorb workless entry if a work-bearing entry with same (cKey, won) exists
    $withWork = New-Object System.Collections.Generic.HashSet[string]
    foreach ($e in $byKey.Values) {
        if ($e.wKey) { [void]$withWork.Add("$($e.cKey)|$($e.won)") }
    }
    $deduped = New-Object System.Collections.Generic.List[object]
    foreach ($e in $byKey.Values) {
        if (-not $e.wKey -and $withWork.Contains("$($e.cKey)|$($e.won)")) { continue }
        $deduped.Add($e)
    }

    $sorted = @($deduped | Sort-Object `
        @{ Expression = { if ($_.won) { 0 } else { 1 } } }, `
        @{ Expression = { Get-CategoryPriority $_.category } }, `
        @{ Expression = { $_.category } })

    if ($sorted.Count -eq 0) { continue }

    # Pick dominant ceremony/year for this album
    $topCerKey = ($rec.ceremonyStats.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key
    $parts = $topCerKey -split '\|'
    $cerNum = [int]$parts[0]
    $cerYr = [int]$parts[1]

    $wins = @($sorted | Where-Object { $_.won }).Count
    $noms = $sorted.Count
    $aotyWin = @($sorted | Where-Object { $_.won -and (Is-AlbumOfYearCat $_.category) }).Count -gt 0
    $mandarinWin = @($sorted | Where-Object { $_.won -and (Is-MandarinAlbumCat $_.category) }).Count -gt 0
    $bestAlbNom = @($sorted | Where-Object { Is-MajorAlbumNomCat $_.category }).Count -gt 0

    $cleanEntries = @($sorted | ForEach-Object {
        $obj = [ordered]@{
            category = [string]$_.category
            won = [bool]$_.won
        }
        if ($_.work) { $obj["work"] = [string]$_.work }
        if ($_.recipient) { $obj["recipient"] = [string]$_.recipient }
        [PSCustomObject]$obj
    })

    $output.Add([PSCustomObject][ordered]@{
        artist = [string]$rec.artist
        album = [string]$rec.album
        ceremony = $cerNum
        year = $cerYr
        wins = $wins
        noms = $noms
        albumOfYearWin = $aotyWin
        mandarinAlbumWin = $mandarinWin
        bestAlbumNom = $bestAlbNom
        entries = $cleanEntries
    })
}

$finalSorted = @($output | Sort-Object @{ Expression = { $_.year }; Descending = $true }, @{ Expression = { $_.wins }; Descending = $true }, @{ Expression = { $_.noms }; Descending = $true }, @{ Expression = { $_.artist } }, @{ Expression = { $_.album } })

$json = $finalSorted | ConvertTo-Json -Depth 6 -Compress
$resolvedOut = [System.IO.Path]::GetFullPath($OutPath)
$outDir = Split-Path -Parent $resolvedOut
if (-not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }
[System.IO.File]::WriteAllText($resolvedOut, $json, [System.Text.UTF8Encoding]::new($false))

Write-Host "DONE: Wrote $($finalSorted.Count) Golden Melody Awards album records to $resolvedOut ($([Math]::Round((Get-Item $resolvedOut).Length / 1KB, 1)) KB)"

# Integrity checks
$bad = @($finalSorted | Where-Object { $_.wins -gt $_.noms -or $_.noms -ne $_.entries.Count -or [string]::IsNullOrWhiteSpace($_.artist) -or [string]::IsNullOrWhiteSpace($_.album) })
Write-Host "Integrity check: $($bad.Count) invalid records."
if ($bad.Count -gt 0) { throw "Integrity check failed!" }

# Spot checks
foreach ($probe in @(
    @{ a = "周杰伦"; b = "范特西" },
    @{ a = "草东没有派对"; b = "丑奴儿" },
    @{ a = "草东没有派对"; b = "瓦合" },
    @{ a = "方大同"; b = "梦想家" },
    @{ a = "蔡依林"; b = "Ugly Beauty" },
    @{ a = "蔡依林"; b = "Pleasure" },
    @{ a = "张震岳"; b = "跟着感觉走" }
)) {
    $hit = $finalSorted | Where-Object { $_.artist -like "*$($probe.a)*" -and $_.album -like "*$($probe.b)*" } | Select-Object -First 1
    if ($hit) {
        Write-Host ("  [SPOT OK] {0}《{1}》 第{2}届({3}) {4}W/{5}N aoty={6} mandarin={7}" -f $hit.artist, $hit.album, $hit.ceremony, $hit.year, $hit.wins, $hit.noms, $hit.albumOfYearWin, $hit.mandarinAlbumWin)
        $hit.entries | ForEach-Object { Write-Host ("      - {0} {1} {2} ({3})" -f $_.category, $(if ($_.work) {"《$($_.work)》"} else {""}), $(if ($_.recipient) {"[$($_.recipient)]"} else {""}), $(if ($_.won) {"获奖"} else {"入围"})) }
    } else {
        Write-Warning "  [SPOT MISS] $($probe.a)《$($probe.b)》"
    }
}
