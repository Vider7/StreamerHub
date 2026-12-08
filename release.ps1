# Builds a StreamerHub release and writes the update feed.
#
#   .\release.ps1                 bump patch, build, publish release + dist\feed
#   .\release.ps1 -Version 2.0.1  bump to a specific version
#   .\release.ps1 -BaseUrl https://example.com/feed
#                                 override the asset base url
#   .\release.ps1 -NoTools        build an app-only zip (music stays off until
#                                 mpv + yt-dlp are added to tools\)
#
# The zip includes tools\mpv and tools\yt-dlp by default so a fresh install
# can play requests without extra downloads.
#
# Output:
#   release\StreamerHub-win-x64.zip   the artifact to upload / serve
#   release\version.json              the feed manifest
#   version.json                      same manifest at the repo root
#   dist\feed\*                       served by the app at /feed for local updates
#
# By default asset urls point at the GitHub release tag for the version being
# built (https://github.com/Vider7/StreamerHub/releases/download/v<version>).
# Upload the zip and manifest to that tag, then commit version.txt and
# version.json so the feed at /main/version.json advertises the new release.

[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$BaseUrl = "",
    [switch]$SkipWeb,
    [switch]$NoTools,
    [switch]$NoDeploy
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

function Step($text) { Write-Host ""; Write-Host "== $text" -ForegroundColor Cyan }

if (-not $Version) {
    $current = (Get-Content (Join-Path $root "version.txt") -Raw).Trim()
    if ($current -notmatch '^(\d+)\.(\d+)\.(\d+)$') { throw "version.txt is not x.y.z: $current" }
    $Version = "$($Matches[1]).$($Matches[2]).$([int]$Matches[3] + 1)"
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must be plain x.y.z, got: $Version" }
if (-not $BaseUrl) {
    $BaseUrl = "https://github.com/Vider7/StreamerHub/releases/download/v$Version"
}
$BaseUrl = $BaseUrl.TrimEnd('/')

$release = Join-Path $root "release"
$stage = Join-Path $release "stage"
$zip = Join-Path $release "StreamerHub-win-x64.zip"
$manifestPath = Join-Path $release "version.json"

Step "version $Version"
Set-Content -Path (Join-Path $root "version.txt") -Value $Version -Encoding ascii -NoNewline
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $release, $stage | Out-Null

if (-not $SkipWeb) {
    Step "web build"
    Push-Location (Join-Path $root "web")
    try {
        & npm run build
        if ($LASTEXITCODE -ne 0) { throw "npm run build failed ($LASTEXITCODE)" }
    }
    finally { Pop-Location }
}

Step "publish"
& dotnet publish (Join-Path $root "WebView2DarkWindow.csproj") -c Release -o $stage --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }
$exe = Join-Path $stage "StreamerHub.exe"
if (-not (Test-Path $exe)) { throw "publish produced no StreamerHub.exe" }

$tools = Join-Path $stage "tools"
if ($NoTools) {
    # Intentional app-only build. Fresh installs will have no music until
    # mpv + yt-dlp are placed in tools\ next to the exe.
    if (Test-Path $tools) { Remove-Item $tools -Recurse -Force }
}
else {
    $mpv = Join-Path $tools "mpv\mpv.exe"
    $ytdlp = Join-Path $tools "yt-dlp.exe"
    if (-not (Test-Path $mpv) -or -not (Test-Path $ytdlp)) {
        throw "release needs tools\mpv\mpv.exe and tools\yt-dlp.exe (or pass -NoTools)"
    }
}

Step "zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
$sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()

Step "manifest"
$manifest = [ordered]@{
    version = $Version
    url     = "$BaseUrl/StreamerHub-win-x64.zip"
    sha256  = $sha
}
$json = $manifest | ConvertTo-Json
$utf8 = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($manifestPath, $json, $utf8)
[System.IO.File]::WriteAllText((Join-Path $root "version.json"), $json, $utf8)

if (-not $NoDeploy) {
    Step "dist feed"
    $feed = Join-Path $root "dist\feed"
    New-Item -ItemType Directory -Force -Path $feed | Out-Null
    Copy-Item $zip $feed -Force
    Copy-Item $manifestPath $feed -Force
}

$zipMb = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host ""
Write-Host "release v$Version ready" -ForegroundColor Green
Write-Host "  $zip  ($zipMb MB)"
Write-Host "  $manifestPath"
if (-not $NoDeploy) { Write-Host "  dist\feed\ (local copy of the manifest)" }
Write-Host ""
Write-Host "Next: create GitHub release tag v$Version and upload the zip + version.json,"
Write-Host "then commit and push version.txt + version.json to main."
Write-Host "Feed: https://raw.githubusercontent.com/Vider7/StreamerHub/main/version.json"
Write-Host "Asset base: $BaseUrl"
