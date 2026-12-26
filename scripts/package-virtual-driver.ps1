[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [ValidateSet('x64', 'ARM64')]
    [string]$Platform = 'x64',
    [switch]$SkipBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$driverRoot = Join-Path $repoRoot 'drivers\DLNACast.VirtualSpeaker'
$packageDir = Join-Path $driverRoot "$Platform\$Configuration\package"
$infPath = Join-Path $packageDir 'VirtualAudioDriver.inf'

if (-not $SkipBuild -or -not (Test-Path -LiteralPath $infPath)) {
    & (Join-Path $driverRoot 'Build-VirtualSpeaker.ps1') -Configuration $Configuration -Platform $Platform
    if ($LASTEXITCODE -ne 0) {
        throw "Build-VirtualSpeaker.ps1 failed with exit code $LASTEXITCODE."
    }
}

$catalogPath = Join-Path $packageDir 'dlnacastvirtualspeaker.cat'
if (-not (Test-Path -LiteralPath $infPath)) {
    throw "Driver INF not found at $infPath"
}
if (-not (Test-Path -LiteralPath $catalogPath)) {
    throw "Driver catalog not found at $catalogPath"
}
$sysFiles = @(Get-ChildItem -LiteralPath $packageDir -Filter '*.sys' -File)
if ($sysFiles.Count -eq 0) {
    throw "Driver binary (*.sys) not found in $packageDir"
}

$installerRoot = Join-Path $driverRoot "$Platform\$Configuration\installer"
$installerDir = Join-Path $installerRoot "DLNACast-VirtualSpeaker-$Platform"
if (Test-Path -LiteralPath $installerDir) {
    Remove-Item -LiteralPath $installerDir -Recurse -Force
}
$installerPackageDir = Join-Path $installerDir 'package'
New-Item -ItemType Directory -Path $installerPackageDir -Force | Out-Null

Copy-Item -Path (Join-Path $packageDir '*') -Destination $installerPackageDir -Recurse -Force
Copy-Item -LiteralPath (Join-Path $driverRoot 'Install-VirtualSpeaker.ps1') -Destination (Join-Path $installerDir 'Install-VirtualSpeaker.ps1') -Force

$cmdContent = @'
@echo off
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-VirtualSpeaker.ps1"
set EXITCODE=%ERRORLEVEL%
if "%EXITCODE%"=="3010" (
  echo.
  echo Driver staged. Please restart Windows to load DLNA Cast Virtual Speaker.
  pause
  exit /b 3010
)
if not "%EXITCODE%"=="0" (
  echo.
  echo Installation failed with exit code %EXITCODE%. See %TEMP%\DLNACast-VirtualSpeaker-install.log
  pause
  exit /b %EXITCODE%
)
echo.
echo DLNA Cast Virtual Speaker installed successfully.
pause
'@
[IO.File]::WriteAllText((Join-Path $installerDir 'Install-VirtualSpeaker.cmd'), $cmdContent, [Text.Encoding]::ASCII)

$readmeContent = @'
DLNA Cast Virtual Speaker 虚拟音频驱动安装包
================================================

安装步骤（中文）：
1. 右键点击 Install-VirtualSpeaker.cmd，选择“以管理员身份运行”（或直接双击并在 UAC 提示中允许）。
2. 当前安装包为测试签名驱动：
   - 安装脚本会自动信任本安装包内的 WDK 测试证书，并按需启用 Windows 测试签名模式。
   - 若系统启用了安全启动（Secure Boot）或 BitLocker，可能需要先关闭安全启动或挂起 BitLocker。
3. 若脚本提示需要重启，请重启 Windows 后即可在 MiPlay Cast 中使用单应用“仅音箱播放”。
4. 安装日志位置：%TEMP%\DLNACast-VirtualSpeaker-install.log

Installation Instructions (English):
1. Double-click Install-VirtualSpeaker.cmd (or right-click and Run as Administrator) and approve the UAC prompt.
2. This package is test-signed:
   - The script trusts the bundled WDK test certificate and enables Windows test-signing mode if needed.
   - If Secure Boot or BitLocker is enabled, you may need to disable Secure Boot or suspend BitLocker first.
3. Restart Windows if prompted, then enable single-app "Speakers only" playback in MiPlay Cast.
4. Install log: %TEMP%\DLNACast-VirtualSpeaker-install.log
'@
[IO.File]::WriteAllText((Join-Path $installerDir 'README.txt'), $readmeContent, [Text.UTF8Encoding]::new($false))

$artifactsDir = Join-Path $repoRoot 'artifacts'
New-Item -ItemType Directory -Path $artifactsDir -Force | Out-Null
$zipPath = Join-Path $artifactsDir "DLNACast-VirtualSpeaker-$Platform.zip"
if (Test-Path -LiteralPath $zipPath) {
    Remove-Item -LiteralPath $zipPath -Force
}
Compress-Archive -Path (Join-Path $installerDir '*') -DestinationPath $zipPath -Force

Copy-Item -LiteralPath $zipPath -Destination (Join-Path $installerDir "DLNACast-VirtualSpeaker-$Platform.zip") -Force

Write-Host "Installer directory: $installerDir"
Write-Host "Installer archive: $zipPath"
