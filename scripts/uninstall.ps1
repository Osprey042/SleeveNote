$ErrorActionPreference = "Continue"

Write-Host "========================================" -ForegroundColor Cyan
Write-Host "  Sleeve Note 便携版卸载清理工具" -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan
Write-Host ""

# 1. Stop running processes
$procNames = @("SleeveNote", "MusicCompanion", "AppleMusicCompanion")
$stoppedCount = 0
foreach ($name in $procNames) {
    $procs = Get-Process -Name $name -ErrorAction SilentlyContinue
    if ($procs) {
        foreach ($p in $procs) {
            try {
                Stop-Process -Id $p.Id -Force -ErrorAction Stop
                $stoppedCount++
            } catch {
                Write-Host "[!] 结束进程 $($p.ProcessName) (PID $($p.Id)) 失败：$($_.Exception.Message)" -ForegroundColor Yellow
            }
        }
    }
}
if ($stoppedCount -gt 0) {
    Write-Host "[OK] 已结束 $stoppedCount 个运行中的 Sleeve Note 进程。" -ForegroundColor Green
    Start-Sleep -Milliseconds 400
} else {
    Write-Host "[OK] 当前没有正在运行的 Sleeve Note 进程。" -ForegroundColor Gray
}

# 2. Clean Windows startup registry entries
$runKeyPath = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"
$regNames = @("SleeveNote", "MusicCompanion", "AppleMusicCompanion")
$removedReg = @()
if (Test-Path $runKeyPath) {
    foreach ($rv in $regNames) {
        try {
            $existing = Get-ItemProperty -Path $runKeyPath -Name $rv -ErrorAction SilentlyContinue
            if ($null -ne $existing) {
                Remove-ItemProperty -Path $runKeyPath -Name $rv -ErrorAction Stop
                $removedReg += $rv
            }
        } catch {
            Write-Host "[!] 清理开机自启项 $rv 失败：$($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
}
if ($removedReg.Count -gt 0) {
    Write-Host "[OK] 已清理开机自启项：$($removedReg -join ', ')" -ForegroundColor Green
} else {
    Write-Host "[OK] 未检测到残留的开机自启项。" -ForegroundColor Gray
}

# 3. Optionally remove personal listening stats & ratings
$dataDir = Join-Path $env:LOCALAPPDATA "AppleMusicCompanion"
Write-Host ""
if (Test-Path $dataDir) {
    Write-Host "检测到个人数据目录：$dataDir" -ForegroundColor Yellow
    Write-Host "（包含听歌统计、0.1 分评分、短评、油猴同步数据与运行日志）" -ForegroundColor Gray
    $ans = Read-Host "是否同时删除个人听歌数据与评分？[y/N]（默认 N 保留数据）"
    if ($ans -match '^(y|yes)$') {
        try {
            Remove-Item -Path $dataDir -Recurse -Force -ErrorAction Stop
            Write-Host "[OK] 已删除个人数据目录。" -ForegroundColor Green
        } catch {
            Write-Host "[!] 删除个人数据目录失败：$($_.Exception.Message)" -ForegroundColor Red
        }
    } else {
        Write-Host "[OK] 已保留个人听歌数据与评分。" -ForegroundColor Green
    }
} else {
    Write-Host "[OK] 未检测到个人数据目录（$dataDir）。" -ForegroundColor Gray
}

Write-Host ""
Write-Host "[完成] 清理已结束，现在可以直接安全删除 Sleeve Note 程序目录。" -ForegroundColor Cyan
Write-Host ""
Read-Host "按回车键关闭窗口" | Out-Null
