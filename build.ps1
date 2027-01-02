param(
    [ValidateSet("run", "build", "test", "publish", "release")]
    [string]$Mode = "run",
    [switch]$SelfContained,
    [switch]$RequireInstaller
)

$ErrorActionPreference = "Stop"
$ProjectDir = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $ProjectDir

# Refresh PATH so newly installed dotnet SDK is picked up immediately without dropping process-level PATH (e.g. GitHub Actions setup-dotnet)
$extraPaths = @(
    [System.Environment]::GetEnvironmentVariable("Path", "Machine"),
    [System.Environment]::GetEnvironmentVariable("Path", "User")
) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
if ($extraPaths.Count -gt 0) {
    $env:Path = "$env:Path;" + ($extraPaths -join ";")
}

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host ""
    Write-Host "[!] 未检测到 .NET 8 SDK。" -ForegroundColor Yellow
    Write-Host "请先在 PowerShell 中运行以下命令安装（约 200MB）：" -ForegroundColor Cyan
    Write-Host "    winget install Microsoft.DotNet.SDK.8" -ForegroundColor White
    Write-Host ""
    Write-Host "安装完成后重新运行本脚本：.\build.ps1" -ForegroundColor Gray
    exit 1
}

$sdks = dotnet --list-sdks
if (-not ($sdks -match "^8\.")) {
    Write-Host "[!] 已检测到 dotnet，但缺少 .NET 8 SDK，请先运行：winget install Microsoft.DotNet.SDK.8" -ForegroundColor Yellow
    exit 1
}

# Read version from .csproj
[xml]$csprojXml = Get-Content (Join-Path $ProjectDir "AppleMusicCompanion.csproj") -Raw
$AppVersion = ($csprojXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($AppVersion)) { $AppVersion = "1.0.0" }
$BuildStamp = Get-Date -Format "yyyyMMdd-HHmm"

function Stop-RunningCompanion {
    $procs = Get-Process -Name "SleeveNote", "MusicCompanion", "AppleMusicCompanion" -ErrorAction SilentlyContinue
    if ($procs) {
        Write-Host "[*] 正在关闭运行中的 Sleeve Note 进程以释放文件锁..." -ForegroundColor Yellow
        $procs | Stop-Process -Force
        Start-Sleep -Milliseconds 400
    }
}

function Invoke-SmokeTests {
    $testProj = Join-Path $ProjectDir "tests\SmokeTests\SmokeTests.csproj"
    if (-not (Test-Path $testProj)) { return }
    Write-Host "[*] 正在运行核心逻辑冒烟测试 (SmokeTests)..." -ForegroundColor Cyan
    dotnet run --project $testProj -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "SmokeTests 测试未通过（退出码 $LASTEXITCODE）"
    }
}

function Invoke-CleanPublish {
    param([string]$OutDir, [bool]$IsSelfContained)

    Stop-RunningCompanion

    if (Test-Path $OutDir) {
        Write-Host "[*] 清空旧发布目录 $OutDir ..." -ForegroundColor Gray
        Remove-Item -Path $OutDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

    $scFlag = if ($IsSelfContained) { "true" } else { "false" }
    $modeDesc = if ($IsSelfContained) { "独立免安装版（内置 .NET 8 运行时）" } else { "轻量框架依赖版（需本机 .NET 8 Desktop Runtime）" }
    Write-Host "[*] 正在发布 Sleeve Note v$AppVersion (build $BuildStamp) - $modeDesc ..." -ForegroundColor Cyan

    dotnet publish -c Release -r win-x64 --self-contained $scFlag -p:BuildTimestamp=$BuildStamp -o $OutDir
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish 失败（退出码 $LASTEXITCODE）"
    }

    # Copy portable uninstaller helpers into dist\ so standalone zip ships with one-click cleanup
    foreach ($helperName in @("uninstall.ps1", "uninstall.cmd")) {
        $helperSrc = Join-Path $ProjectDir (Join-Path "scripts" $helperName)
        if (Test-Path $helperSrc) {
            Copy-Item -Path $helperSrc -Destination (Join-Path $OutDir $helperName) -Force
        }
    }
}

if ($Mode -eq "build") {
    Write-Host "[*] 正在编译 Sleeve Note v$AppVersion (Release)..." -ForegroundColor Cyan
    dotnet build -c Release -p:BuildTimestamp=$BuildStamp
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host "[OK] 编译完成。" -ForegroundColor Green
}
elseif ($Mode -eq "test") {
    Invoke-SmokeTests
    Write-Host "[OK] 核心测试全部通过。" -ForegroundColor Green
}
elseif ($Mode -eq "publish") {
    $outDir = Join-Path $ProjectDir "dist"
    Invoke-CleanPublish -OutDir $outDir -IsSelfContained ([bool]$SelfContained)
    Write-Host "[OK] 发布完成：$outDir\SleeveNote.exe (v$AppVersion / build $BuildStamp)" -ForegroundColor Green
}
elseif ($Mode -eq "release") {
    $outDir = Join-Path $ProjectDir "dist"
    $relDir = Join-Path $ProjectDir "release"

    Invoke-SmokeTests
    Invoke-CleanPublish -OutDir $outDir -IsSelfContained ([bool]$SelfContained)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    New-Item -ItemType Directory -Force -Path $relDir | Out-Null

    $scSuffix = if ($SelfContained) { "win-x64-standalone" } else { "win-x64" }
    $distZipName = "SleeveNote_v${AppVersion}_${scSuffix}.zip"
    $srcZipName  = "SleeveNote_v${AppVersion}_Source.zip"
    $distZipPath = Join-Path $relDir $distZipName
    $srcZipPath  = Join-Path $relDir $srcZipName

    if (Test-Path $distZipPath) { Remove-Item $distZipPath -Force }
    if (Test-Path $srcZipPath)  { Remove-Item $srcZipPath -Force }

    Write-Host "[*] 正在打包运行包 $distZipName ..." -ForegroundColor Cyan
    [System.IO.Compression.ZipFile]::CreateFromDirectory($outDir, $distZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

    Write-Host "[*] 正在打包源码包 $srcZipName（白名单模式）..." -ForegroundColor Cyan
    $stageDir = Join-Path $relDir "_src_stage"
    if (Test-Path $stageDir) { Remove-Item $stageDir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    # Explicit allowlist so stray host/cache folders (Microsoft/, NuGet/, .preview/, *.zip) never leak into Source.zip
    $allowDirs = @(".github", "Assets", "installer", "Models", "Services", "Data", "wwwroot", "scripts", "tests")
    $allowRootFiles = @(
        "AppleMusicCompanion.csproj",
        "App.xaml",
        "App.xaml.cs",
        "MainWindow.xaml",
        "MainWindow.xaml.cs",
        "app.manifest",
        "build.ps1",
        "README.md",
        "LICENSE",
        ".gitignore"
    )

    foreach ($dirName in $allowDirs) {
        $srcSub = Join-Path $ProjectDir $dirName
        if (Test-Path $srcSub) {
            Copy-Item -Path $srcSub -Destination $stageDir -Recurse -Force
            # Clean any nested bin/obj inside copied subprojects (e.g., tests/)
            Get-ChildItem -Path (Join-Path $stageDir $dirName) -Directory -Recurse -Force | Where-Object {
                $_.Name -eq "bin" -or $_.Name -eq "obj"
            } | Remove-Item -Recurse -Force
        }
    }
    foreach ($fileName in $allowRootFiles) {
        $srcFile = Join-Path $ProjectDir $fileName
        if (Test-Path $srcFile) {
            Copy-Item -Path $srcFile -Destination $stageDir -Force
        }
    }

    [System.IO.Compression.ZipFile]::CreateFromDirectory($stageDir, $srcZipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    Remove-Item $stageDir -Recurse -Force

    # Optional Inno Setup installer compilation
    $setupExeName = "SleeveNote_v${AppVersion}_Setup_win-x64.exe"
    $setupExePath = Join-Path $relDir $setupExeName
    if (Test-Path $setupExePath) { Remove-Item $setupExePath -Force }

    $issPath = Join-Path $ProjectDir "installer\SleeveNote.iss"
    $isccPath = $null
    $isccCmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($isccCmd) {
        $isccPath = $isccCmd.Source
    } else {
        foreach ($cand in @(
            "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
            "C:\Program Files\Inno Setup 6\ISCC.exe",
            (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
        )) {
            if (Test-Path $cand) {
                $isccPath = $cand
                break
            }
        }
    }

    $hasSetupExe = $false
    if ($isccPath -and (Test-Path $issPath)) {
        Write-Host "[*] 正在使用 Inno Setup 编译安装包 $setupExeName ..." -ForegroundColor Cyan
        & $isccPath "/DMyAppVersion=$AppVersion" $issPath
        if ($LASTEXITCODE -ne 0) {
            throw "Inno Setup 编译安装包失败（退出码 $LASTEXITCODE）"
        }
        if (-not (Test-Path $setupExePath)) {
            throw "未找到生成的安装包文件：$setupExePath"
        }
        $hasSetupExe = $true
    } elseif ($RequireInstaller) {
        throw "指定了 -RequireInstaller，但未找到 Inno Setup 6 (ISCC.exe)。"
    } else {
        Write-Host "[!] 未检测到 Inno Setup 6 (ISCC.exe)，跳过安装包编译（便携 zip 与源码包已生成）。" -ForegroundColor Yellow
    }

    $exePath = Join-Path $outDir "SleeveNote.exe"
    $exeHash  = (Get-FileHash -Path $exePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $distHash = (Get-FileHash -Path $distZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $srcHash  = (Get-FileHash -Path $srcZipPath -Algorithm SHA256).Hash.ToLowerInvariant()

    $sumLines = @(
        "$distHash  $distZipName"
        "$srcHash  $srcZipName"
    )
    $artifacts = @(
        [ordered]@{
            name      = $distZipName
            sizeBytes = (Get-Item $distZipPath).Length
            sha256    = $distHash
        },
        [ordered]@{
            name      = $srcZipName
            sizeBytes = (Get-Item $srcZipPath).Length
            sha256    = $srcHash
        }
    )
    if ($hasSetupExe) {
        $setupHash = (Get-FileHash -Path $setupExePath -Algorithm SHA256).Hash.ToLowerInvariant()
        $sumLines += "$setupHash  $setupExeName"
        $artifacts += [ordered]@{
            name      = $setupExeName
            sizeBytes = (Get-Item $setupExePath).Length
            sha256    = $setupHash
        }
    }
    $sumLines += "$exeHash  dist/SleeveNote.exe"

    $sumsPath = Join-Path $relDir "SHA256SUMS.txt"
    $sumLines | Set-Content -Path $sumsPath -Encoding UTF8

    $trackedSourceFiles = @()
    foreach ($dirName in $allowDirs) {
        $srcSub = Join-Path $ProjectDir $dirName
        if (Test-Path $srcSub) {
            $trackedSourceFiles += Get-ChildItem -Path $srcSub -Recurse -File | Where-Object {
                $_.FullName -notmatch '\\(bin|obj)\\'
            }
        }
    }
    foreach ($fileName in $allowRootFiles) {
        $srcFile = Join-Path $ProjectDir $fileName
        if (Test-Path $srcFile) { $trackedSourceFiles += Get-Item $srcFile }
    }
    $latestSrc = $trackedSourceFiles | Sort-Object LastWriteTime -Descending | Select-Object -First 1

    $manifest = [ordered]@{
        appName             = "Sleeve Note"
        version             = $AppVersion
        buildTimestamp      = $BuildStamp
        selfContained       = [bool]$SelfContained
        latestSourceFile    = if ($latestSrc) { $latestSrc.FullName.Substring($ProjectDir.Length + 1) } else { "" }
        latestSourceTime    = if ($latestSrc) { $latestSrc.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss") } else { "" }
        exeLastWriteTime    = (Get-Item $exePath).LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")
        artifacts           = $artifacts
    }
    $manifestPath = Join-Path $relDir "build-manifest.json"
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -Path $manifestPath -Encoding UTF8

    Write-Host ""
    Write-Host "[OK] 同步发布完成！所有产物均来自同一构建 (v$AppVersion / build $BuildStamp)：" -ForegroundColor Green
    Write-Host "  - 运行目录：$outDir\SleeveNote.exe" -ForegroundColor White
    Write-Host "  - 运行压缩包：$distZipPath ($([math]::Round((Get-Item $distZipPath).Length / 1MB, 2)) MB)" -ForegroundColor White
    Write-Host "  - 源码压缩包：$srcZipPath ($([math]::Round((Get-Item $srcZipPath).Length / 1MB, 2)) MB)" -ForegroundColor White
    if ($hasSetupExe) {
        Write-Host "  - 安装包：$setupExePath ($([math]::Round((Get-Item $setupExePath).Length / 1MB, 2)) MB)" -ForegroundColor White
    }
    Write-Host "  - 校验与清单：$sumsPath | $manifestPath" -ForegroundColor Gray
}
else {
    Write-Host "[*] 正在构建并启动 Sleeve Note (v$AppVersion)..." -ForegroundColor Cyan
    dotnet run -c Release -p:BuildTimestamp=$BuildStamp
}
