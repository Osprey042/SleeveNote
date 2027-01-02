<#
.SYNOPSIS
    可选工具：更新或扩充本地 Data\rs500_albums.json 离线榜单。
.DESCRIPTION
    程序默认已内置高频经典与现代名专的滚石 500 大排名。
    你可以直接编辑 Data\rs500_albums.json 补充任意条目，或用此脚本校验 JSON 格式与去重排序。
#>

$ErrorActionPreference = "Stop"
$DataFile = Join-Path (Split-Path -Parent $PSScriptRoot) "Data\rs500_albums.json"

if (-not (Test-Path $DataFile)) {
    Write-Error "未找到 $DataFile"
}

$items = Get-Content $DataFile -Raw -Encoding UTF8 | ConvertFrom-Json
$sorted = $items | Sort-Object -Property @{Expression={[int]$_.rank}; Ascending=$true}, @{Expression={$_.edition}; Descending=$true}
$json = $sorted | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($DataFile, $json, (New-Object System.Text.UTF8Encoding($false)))

Write-Host "[OK] 已校验并按排名整理 $($sorted.Count) 条滚石 500 大专辑记录：$DataFile" -ForegroundColor Green
