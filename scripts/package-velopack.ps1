[CmdletBinding()]
param(
    [string]$Version,
    [string]$Runtime = 'win-x64',
    [string]$Channel = 'win'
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
