$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http

$outPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'Data\decade_2010s_lists.json'
$ua = @{ 'User-Agent' = 'AppleMusicCompanion/1.4 (https://github.com/local/apple-music-companion; decade-end sync)' }

$lists = @(
    @{ Name = 'Pitchfork';        Path = '/2010s/pitchfork-the-200-best-albums-of-the-2010s';          Order = 1 }
    @{ Name = 'Rolling Stone';    Path = '/2010s/rolling-stone-100-best-albums-of-the-2010s';          Order = 2 }
    @{ Name = 'NME';              Path = '/2010s/nme-greatest-albums-of-the-decade';                   Order = 3 }
    @{ Name = 'Slant Magazine';   Path = '/2010s/slant-the-100-best-albums-of-the-2010s';              Order = 4 }
    @{ Name = 'Stereogum';        Path = '/2010s/stereogum-the-100-best-albums-of-the-2010s';          Order = 5 }
    @{ Name = 'Billboard';        Path = '/2010s/billboard-the-100-greatest-albums-of-the-2010s';      Order = 6 }
    @{ Name = 'SPIN';             Path = '/2010s/spin-the-101-best-albums-of-the-2010s';               Order = 7 }
    @{ Name = 'Consequence';      Path = '/2010s/consequence-of-sound-top-100-albums-of-the-2010s';    Order = 8 }
    @{ Name = 'Paste';            Path = '/2010s/paste-the-100-best-albums-of-the-2010s';              Order = 9 }
    @{ Name = 'The A.V. Club';    Path = '/2010s/a-v-club-the-50-best-albums-of-the-2010s';            Order = 10 }
    @{ Name = 'UPROXX';           Path = '/2010s/uproxx-the-best-albums-of-the-2010s';                 Order = 11 }
    @{ Name = 'VICE';             Path = '/2010s/vice-the-100-best-albums-of-the-2010s';               Order = 12 }
    @{ Name = 'Mixmag';           Path = '/2010s/mixmag-the-72-best-albums-of-the-decade-2010-2019';   Order = 13 }
    @{ Name = 'Gorilla vs. Bear'; Path = '/2010s/gorilla-vs-bear-albums-of-the-decade';                Order = 14 }
    @{ Name = 'Robert Christgau'; Path = '/2010s/robert-christgau-the-25-best-albums-of-the-2010s';    Order = 15 }
    @{ Name = 'Anthony Fantano';  Path = '/2010s/tony-fantano-top-200-albums-of-the-2010s';            Order = 16 }
)

function Normalize-ForMatch([string]$inputText) {
    if ([string]::IsNullOrWhiteSpace($inputText)) { return '' }
    $formD = $inputText.Normalize([System.Text.NormalizationForm]::FormD)
    $sb = New-Object System.Text.StringBuilder ($formD.Length)
    foreach ($ch in $formD.ToCharArray()) {
        $cat = [System.Globalization.CharUnicodeInfo]::GetUnicodeCategory($ch)
        if ($cat -ne [System.Globalization.UnicodeCategory]::NonSpacingMark) {
            [void]$sb.Append($ch)
        }
    }
    $s = $sb.ToString().Normalize([System.Text.NormalizationForm]::FormC).ToLowerInvariant()
    $s = $s.Replace([string][char]0x2022, '').Replace([string][char]0x00B7, '').Replace([string][char]0x2219, '')
    $s = $s.Replace('&', ' and ').Replace([string][char]0x2019, "'").Replace([string][char]0x2018, "'")
    $s = [regex]::Replace($s, '[^\p{L}\p{Nd}\s]', ' ')
    $s = [regex]::Replace($s, '\s+', ' ').Trim()
    if ($s.StartsWith('the ') -and $s.Length -gt 4) { $s = $s.Substring(4) }
    return $s
}

function Strip-HtmlText([string]$html) {
    if ([string]::IsNullOrEmpty($html)) { return '' }
    $noTags = [regex]::Replace($html, '<[^>]+>', ' ')
    $decoded = [System.Net.WebUtility]::HtmlDecode($noTags).Normalize([System.Text.NormalizationForm]::FormC)
    return [regex]::Replace($decoded, '\s+', ' ').Trim()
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
        if ($rank -lt 1 -or $rank -gt 200) { continue }
        $body = $m.Groups[2].Value
        $artM = [regex]::Match($body, '(?s)class="album-artist">([\s\S]*?)</div>')
        $titM = [regex]::Match($body, '(?s)class="album-title">([\s\S]*?)</div>')
        if (-not $artM.Success -or -not $titM.Success) { continue }
        $artist = Strip-HtmlText $artM.Groups[1].Value
        $album  = Strip-HtmlText $titM.Groups[1].Value
        if ([string]::IsNullOrWhiteSpace($artist) -or [string]::IsNullOrWhiteSpace($album)) { continue }
        $items.Add([pscustomobject]@{ Rank = $rank; Artist = $artist; Album = $album })
    }
    return $items
}

$albumMap = @{}
$pubCount = 0
$totalEntries = 0

foreach ($pub in $lists) {
    $url = "https://www.yearendlists.com$($pub.Path)"
    Write-Host ("[{0,-16}] Fetching {1} ..." -f $pub.Name, $pub.Path)
    $html = $null
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            $resp = Invoke-WebRequest -Uri $url -Headers $ua -TimeoutSec 20 -UseBasicParsing
            $html = $resp.Content
            break
        } catch {
            if ($attempt -eq 3) { Write-Warning "  FAILED: $($_.Exception.Message)" }
            else { Start-Sleep -Seconds (4 * $attempt) }
        }
    }
    if (-not $html) { continue }

    $entries = Parse-RankedList $html
    Write-Host ("  -> parsed {0} entries" -f $entries.Count)
    if ($entries.Count -lt 5) {
        Start-Sleep -Milliseconds 350
        continue
    }
    $pubCount++
    foreach ($e in $entries) {
        $na = (Normalize-ForMatch $e.Artist).Replace(' ', '')
        $nb = (Normalize-ForMatch $e.Album).Replace(' ', '')
        if ([string]::IsNullOrEmpty($na) -or [string]::IsNullOrEmpty($nb)) { continue }
        $key = "$na::$nb"
        if (-not $albumMap.ContainsKey($key)) {
            $albumMap[$key] = @{
                DisplayArtist = $e.Artist
                DisplayAlbum  = $e.Album
                BestOrder     = $pub.Order
                Entries       = @{}
            }
        } elseif ($pub.Order -lt $albumMap[$key].BestOrder) {
            $albumMap[$key].DisplayArtist = $e.Artist
            $albumMap[$key].DisplayAlbum  = $e.Album
            $albumMap[$key].BestOrder     = $pub.Order
        }
        $pk = $pub.Name.ToLowerInvariant()
        if (-not $albumMap[$key].Entries.ContainsKey($pk) -or $e.Rank -lt $albumMap[$key].Entries[$pk].rank) {
            $albumMap[$key].Entries[$pk] = [ordered]@{
                publication = $pub.Name
                rank        = [int]$e.Rank
            }
        }
    }
    Start-Sleep -Milliseconds 350
}

$outList = New-Object 'System.Collections.Generic.List[object]'
foreach ($kv in $albumMap.GetEnumerator()) {
    $rec = $kv.Value
    $sortedEntries = @($rec.Entries.Values | Sort-Object { $_.rank })
    $totalEntries += $sortedEntries.Count
    $outList.Add([ordered]@{
        artist = $rec.DisplayArtist
        album  = $rec.DisplayAlbum
        lists  = $sortedEntries
    })
}

$orderedOut = @($outList | Sort-Object { -($_.lists.Count) }, { $_.lists[0].rank }, { $_.artist })
Write-Host ""
Write-Host "SUMMARY: $pubCount publications, $($orderedOut.Count) unique albums, $totalEntries total entries."

if ($pubCount -lt 10 -or $orderedOut.Count -lt 400) {
    throw "Incomplete 2010s decade lists dataset ($pubCount pubs, $($orderedOut.Count) albums)."
}

Write-Host "=== SPOT CHECK ==="
foreach ($n in @('To Pimp a Butterfly', 'My Beautiful Dark Twisted Fantasy', 'Blonde', 'Lemonade', 'Norman Fucking Rockwell')) {
    $hit = $orderedOut | Where-Object { $_.album -like "*$n*" } | Select-Object -First 1
    if ($hit) {
        $summary = ($hit.lists | Select-Object -First 6 | ForEach-Object { "$($_.publication) #$($_.rank)" }) -join ', '
        Write-Host ("  {0} - {1} ({2} pubs): {3}" -f $hit.artist, $hit.album, $hit.lists.Count, $summary)
    } else {
        Write-Host ("  MISS: {0}" -f $n)
    }
}

$json = $orderedOut | ConvertTo-Json -Depth 5 -Compress
[System.IO.File]::WriteAllText($outPath, $json, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Wrote $outPath ($((Get-Item $outPath).Length) bytes)."
