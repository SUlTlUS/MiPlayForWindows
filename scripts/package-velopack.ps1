[CmdletBinding()]
param(
    [string]$Version,
    [string]$Runtime = 'win-x64',
    [string]$Channel = 'win',
    [string]$FdkAacDllPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectPath = Join-Path $repoRoot 'src\DLNACast.App\DLNACast.App.csproj'
$publishDir = Join-Path $repoRoot 'artifacts\velopack-publish'
$outputDir = Join-Path $repoRoot 'artifacts\velopack-releases'
$iconPath = Join-Path $repoRoot 'src\DLNACast.App\Assets\MiPlay.ico'

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csproj = Get-Content -LiteralPath $projectPath -Raw
    $Version = [string]($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
}
$Version = $Version.TrimStart('v')
if ($Version -match '^(\d+\.\d+\.\d+)\.0$') {
    $Version = $Matches[1]
}
elseif ($Version -match '^(\d+\.\d+\.\d+)\.(\d+)$') {
    Write-Warning "Four-part version '$Version' converted to SemVer 2.0 '$($Matches[1])-rev.$($Matches[2])' for Velopack."
    $Version = "$($Matches[1])-rev.$($Matches[2])"
}

if (-not (Get-Command vpk -ErrorAction SilentlyContinue)) {
    throw "Velopack CLI (vpk) was not found. Install it with: dotnet tool install -g vpk"
}

if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
New-Item -ItemType Directory -Path $outputDir -Force | Out-Null

& dotnet publish $projectPath -c Release -r $Runtime --self-contained true `
    -p:WindowsAppSDKSelfContained=true `
    -p:PublishSingleFile=false `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

foreach ($required in @('DLNACast.App.pri', 'MainWindow.xbf')) {
    $requiredPath = Join-Path $publishDir $required
    if (-not (Test-Path -LiteralPath $requiredPath)) {
        throw "Published WinUI payload is missing required resource file: $requiredPath"
    }
}

$resolvedFdkDll = $null
if (-not [string]::IsNullOrWhiteSpace($FdkAacDllPath)) {
    if (-not (Test-Path -LiteralPath $FdkAacDllPath)) {
        throw "Specified FDK-AAC library was not found at $FdkAacDllPath"
    }
    $resolvedFdkDll = (Resolve-Path -LiteralPath $FdkAacDllPath).Path
}
else {
    $candidateDlls = @(
        (Join-Path $repoRoot 'artifacts\native\fdk-aac.dll'),
        (Join-Path $repoRoot 'artifacts\native\libfdk-aac-2.dll'),
        (Join-Path $repoRoot 'src\DLNACast.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\fdk-aac.dll'),
        (Join-Path $repoRoot 'src\DLNACast.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\libfdk-aac-2.dll')
    )
    $resolvedFdkDll = $candidateDlls | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}

if ($null -ne $resolvedFdkDll) {
    Copy-Item -LiteralPath $resolvedFdkDll -Destination (Join-Path $publishDir ([IO.Path]::GetFileName($resolvedFdkDll))) -Force
    Write-Host "Bundled FDK-AAC encoder: $resolvedFdkDll"
}
else {
    Write-Warning "No local fdk-aac.dll / libfdk-aac-2.dll found; the package will fall back to Windows Media Foundation AAC."
}

& vpk pack `
    --packId MiPlayCast `
    --packTitle "MiPlay Cast" `
    --packVersion $Version `
    --packDir $publishDir `
    --mainExe DLNACast.App.exe `
    --icon $iconPath `
    --runtime $Runtime `
    --channel $Channel `
    --outputDir $outputDir
if ($LASTEXITCODE -ne 0) {
    throw "vpk pack failed with exit code $LASTEXITCODE."
}

Write-Host "Velopack packages created in: $outputDir"
