$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http

$url = 'https://kworb.net/spotify/artists.html'
$outPath = Join-Path (Split-Path -Parent $PSScriptRoot) 'Data\kworb_spotify_artists.json'

$handler = New-Object System.Net.Http.HttpClientHandler
$handler.AutomaticDecompression = [System.Net.DecompressionMethods]::GZip -bor [System.Net.DecompressionMethods]::Deflate
$client = New-Object System.Net.Http.HttpClient($handler)
$client.Timeout = [TimeSpan]::FromSeconds(30)
$client.DefaultRequestHeaders.TryAddWithoutValidation('User-Agent', 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36') | Out-Null

Write-Host "Fetching $url ..."
$html = $client.GetStringAsync($url).GetAwaiter().GetResult()
$client.Dispose()

$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
$list = New-Object 'System.Collections.Generic.List[object]'

$matches = [regex]::Matches($html, 'artist/([A-Za-z0-9]+)_songs\.html">([^<]+)</a>')
foreach ($m in $matches) {
    $id = $m.Groups[1].Value.Trim()
    $name = [System.Net.WebUtility]::HtmlDecode($m.Groups[2].Value).Normalize([System.Text.NormalizationForm]::FormC).Trim()
    if ([string]::IsNullOrWhiteSpace($id) -or [string]::IsNullOrWhiteSpace($name)) { continue }
    if ($seen.Add($id)) {
        $list.Add([ordered]@{ id = $id; name = $name })
    }
}

Write-Host "Collected $($list.Count) unique Spotify artists from Kworb."
if ($list.Count -lt 2500) {
    throw "Expected >= 2500 artists from Kworb, got $($list.Count)"
}

foreach ($needle in @('Frank Ocean', 'Beyonc', 'Taylor Swift', 'Kendrick Lamar', 'Lana Del Rey', 'SZA', 'Bad Bunny')) {
    $hit = $list | Where-Object { $_.name -like "*$needle*" } | Select-Object -First 1
    if ($hit) {
        Write-Host ("  Spot-check '{0}': {1} -> {2}" -f $needle, $hit.name, $hit.id)
    } else {
        Write-Host ("  Spot-check '{0}': NOT FOUND" -f $needle)
    }
}

$json = $list | ConvertTo-Json -Compress
[System.IO.File]::WriteAllText($outPath, $json, (New-Object System.Text.UTF8Encoding($false)))
$len = (Get-Item $outPath).Length
Write-Host "Wrote $outPath ($len bytes, $($list.Count) artists)."
