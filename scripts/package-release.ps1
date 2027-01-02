<#
.SYNOPSIS
    一键打包 Terraria_Wiki 的 Android (.apk) 与 Windows x64 (NativeAOT .zip) Release 产物到 Release\<Version>\。

.DESCRIPTION
    自动从 Terraria_Wiki\Terraria_Wiki.csproj 读取 ApplicationDisplayVersion 与 Android / Windows TFM，
    依次执行 Release 发布并输出到 Release\<Version>\：
      - Terraria_Wiki_v<Version>_Android.apk
      - Terraria_Wiki_v<Version>_Windows_x64.zip

    Windows 端多余的 AI/ML/Search/Widgets 子包、非目标语言 .mui 目录、MSIX 图块 PNG 与 .pdb 已由
    Terraria_Wiki.csproj 在构建/发布阶段自动精简，无需额外手工删文件。

.EXAMPLE
    .\scripts\package-release.ps1
    .\scripts\package-release.ps1 -SkipAndroid
    .\scripts\package-release.ps1 -SkipWindows -Version 0.4.3
#>

[CmdletBinding()]
param(
    [string]$Version,
    [switch]$SkipAndroid,
    [switch]$SkipWindows,
    [switch]$NoClean
)

$ErrorActionPreference = 'Stop'
$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()

$repoRoot = Split-Path -Parent $PSScriptRoot
$projectDir = Join-Path $repoRoot 'Terraria_Wiki'
$csprojPath = Join-Path $projectDir 'Terraria_Wiki.csproj'

if (-not (Test-Path $csprojPath)) {
    throw "未找到项目文件: $csprojPath"
}

[xml]$csproj = Get-Content -Path $csprojPath -Raw -Encoding UTF8

# 读取版本号
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = ($csproj.Project.PropertyGroup | ForEach-Object { $_.ApplicationDisplayVersion } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } | Select-Object -First 1)
    if ($Version) { $Version = $Version.Trim() }
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "无法从 $csprojPath 读取 ApplicationDisplayVersion，请通过 -Version 显式指定。"
}

# 从 TargetFrameworks 提取 Android 与 Windows 的 TFM
$allTfmsText = ($csproj.Project.PropertyGroup | ForEach-Object { $_.TargetFrameworks } | Where-Object { $_ }) -join ';'
$androidMatch = [regex]::Match($allTfmsText, 'net\d+\.\d+-android\d+\.\d+')
$windowsMatch = [regex]::Match($allTfmsText, 'net\d+\.\d+-windows\d+\.\d+\.\d+\.\d+')

$androidTfm = if ($androidMatch.Success) { $androidMatch.Value } else { 'net11.0-android37.0' }
$windowsTfm = if ($windowsMatch.Success) { $windowsMatch.Value } else { 'net11.0-windows10.0.19041.0' }

$releaseDir = Join-Path $repoRoot "Release\$Version"
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

Write-Host "========================================" -ForegroundColor Cyan
Write-Host " Terraria Wiki Release 一键打包" -ForegroundColor Cyan
Write-Host " 版本号  : $Version"
Write-Host " Android : $androidTfm"
Write-Host " Windows : $windowsTfm (win-x64 NativeAOT)"
Write-Host " 输出目录: $releaseDir"
Write-Host "========================================" -ForegroundColor Cyan

# 1. Android Release
if (-not $SkipAndroid) {
    Write-Host "`n[1/2] 正在发布 Android Release ($androidTfm)..." -ForegroundColor Yellow
    $androidPubDir = Join-Path $projectDir "bin\Release\$androidTfm\publish"
    if (-not $NoClean -and (Test-Path $androidPubDir)) {
        Remove-Item -Path $androidPubDir -Recurse -Force
    }

    # 不加 --no-restore，避免与 Windows RID 切换时触发 NETSDK1047
    & dotnet publish $csprojPath -f $androidTfm -c Release -p:AndroidPackageFormat=apk
    if ($LASTEXITCODE -ne 0) {
        throw "Android 发布失败，退出码: $LASTEXITCODE"
    }

    $signedApk = Get-ChildItem -Path $androidPubDir -Filter '*-Signed.apk' -File -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $signedApk) {
        throw "在 $androidPubDir 中未找到签名后的 *-Signed.apk。"
    }

    $apkDest = Join-Path $releaseDir "Terraria_Wiki_v${Version}_Android.apk"
    Copy-Item -Path $signedApk.FullName -Destination $apkDest -Force
    Write-Host "Android 产物已生成: $apkDest" -ForegroundColor Green
} else {
    Write-Host "`n[1/2] 已跳过 Android 发布 (-SkipAndroid)。" -ForegroundColor DarkGray
}

# 2. Windows Release
if (-not $SkipWindows) {
    Write-Host "`n[2/2] 正在发布 Windows x64 Release ($windowsTfm)..." -ForegroundColor Yellow
    $winBinDir = Join-Path $projectDir "bin\Release\$windowsTfm"
    if (-not $NoClean -and (Test-Path $winBinDir)) {
        Remove-Item -Path $winBinDir -Recurse -Force
    }

    # 不加 --no-restore，避免与 Android 切换时触发 NETSDK1047
    & dotnet publish $csprojPath -f $windowsTfm -c Release -r win-x64
    if ($LASTEXITCODE -ne 0) {
        throw "Windows 发布失败，退出码: $LASTEXITCODE"
    }

    $winPubDir = Join-Path $winBinDir 'win-x64\publish'
    $exePath = Join-Path $winPubDir 'Terraria_Wiki.exe'
    if (-not (Test-Path $exePath)) {
        throw "未找到发布产物: $exePath"
    }

    $zipRootName = "Terraria_Wiki_v${Version}_Windows_x64"
    $zipDest = Join-Path $releaseDir "${zipRootName}.zip"
    if (Test-Path $zipDest) {
        Remove-Item -Path $zipDest -Force
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $resolvedPubDir = (Resolve-Path $winPubDir).Path.TrimEnd('\', '/')
    $zipArchive = [System.IO.Compression.ZipFile]::Open($zipDest, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -Path $resolvedPubDir -File -Recurse) {
            $relativePath = $file.FullName.Substring($resolvedPubDir.Length + 1).Replace('\', '/')
            $entryName = "$zipRootName/$relativePath"
            [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zipArchive,
                $file.FullName,
                $entryName,
                [System.IO.Compression.CompressionLevel]::Optimal
            ) | Out-Null
        }
    } finally {
        $zipArchive.Dispose()
    }
    Write-Host "Windows 产物已生成: $zipDest" -ForegroundColor Green
} else {
    Write-Host "`n[2/2] 已跳过 Windows 发布 (-SkipWindows)。" -ForegroundColor DarkGray
}

$stopwatch.Stop()
Write-Host "`n========================================" -ForegroundColor Cyan
Write-Host (" 打包完成，耗时: {0:mm\:ss}" -f $stopwatch.Elapsed) -ForegroundColor Cyan
Write-Host "========================================" -ForegroundColor Cyan

Get-ChildItem -Path $releaseDir -File |
    Select-Object Name,
                  @{ Name = 'SizeMB'; Expression = { [math]::Round($_.Length / 1MB, 2) } },
                  LastWriteTime |
    Format-Table -AutoSize
