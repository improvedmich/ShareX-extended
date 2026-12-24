#requires -Version 5.1
<#
.SYNOPSIS
Builds the ShareX solution in Release|x64, provides ffmpeg.exe next to ShareX.exe and deploys the output to a local folder.
.DESCRIPTION
FFmpeg is neither stored in the repository nor referenced as a NuGet package. ShareX always looks for ffmpeg.exe
next to ShareX.exe, so the CI workflow copies it into ShareX\bin\<Configuration>\win-<platform> after the build
(see the "Download FFmpeg" step in .github/workflows/build.yml). This script does the same, otherwise the deployed
build cannot record or convert video. -FFmpegVersion sets the minimum release (major.minor). A compatible local
copy in the build or deployment folder avoids a download. Never downgrade a newer deployment. -SkipFFmpeg
leaves ffmpeg.exe untouched in both folders.
The deployment path is machine local and never stored in the repository. It is resolved in this order:
1. -DeployPath parameter
2. SHAREX_DEPLOY_PATH environment variable
3. Scripts/BuildRelease.local.json (gitignored), e.g. { "deployPath": "D:\Programs\ShareX" } (backslashes escaped)
See Scripts/BuildRelease.local.json.example as a starting point.
Without any of them the script only builds and skips deployment.
Deployment mirrors the build output with robocopy /MIR, so files that the build does not produce are deleted from the
deployment folder. Files ShareX creates at runtime (Portable, PersonalPath.cfg, the local ShareX folder) are excluded
from that cleanup.
.EXAMPLE
.\Scripts\BuildRelease.ps1
.EXAMPLE
.\Scripts\BuildRelease.ps1 -DeployPath "D:\Programs\ShareX"
.EXAMPLE
.\Scripts\BuildRelease.ps1 -FFmpegVersion 9.1
.EXAMPLE
.\Scripts\BuildRelease.ps1 -SkipFFmpeg -SkipDeploy
.EXAMPLE
$env:SHAREX_DEPLOY_PATH = "D:\Programs\ShareX"; .\Scripts\BuildRelease.ps1
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [ValidateSet('x64', 'ARM64')]
    [string]$Platform = 'x64',
    [string]$DeployPath,
    [ValidatePattern('^\d+\.\d+$')]
    [string]$FFmpegVersion = '9.1',
    [switch]$SkipFFmpeg,
    [switch]$SkipDeploy
)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $repositoryRoot 'ShareX.sln'

function Resolve-DeployPath([string]$explicitPath)
{
    if (-not [string]::IsNullOrWhiteSpace($explicitPath)) { return $explicitPath }
    if (-not [string]::IsNullOrWhiteSpace($env:SHAREX_DEPLOY_PATH)) { return $env:SHAREX_DEPLOY_PATH }

    $configFile = Join-Path $PSScriptRoot 'BuildRelease.local.json'
    if (Test-Path -LiteralPath $configFile) {
        $config = Get-Content -LiteralPath $configFile -Raw | ConvertFrom-Json
        if ($config.PSObject.Properties['deployPath'] -and -not [string]::IsNullOrWhiteSpace($config.deployPath)) {
            return $config.deployPath
        }
    }

    return $null
}

function Get-FFmpegVersion([string]$path, [string]$platform)
{
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $null }

    # Read the PE machine type and embedded BtbN version without running a local or cross-architecture EXE.
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($path))
    try {
        $stream = $reader.BaseStream
        if ($stream.Length -lt 64 -or $reader.ReadUInt16() -ne 0x5A4D) { return $null }
        $stream.Position = 0x3C
        $stream.Position = $reader.ReadUInt32()
        $machine = if ($platform -eq 'ARM64') { 0xAA64 } else { 0x8664 }
        if ($stream.Position + 6 -gt $stream.Length -or $reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne $machine) {
            return $null
        }

        # Example: FFmpeg version n9.0.2-47-gb204e94e90-20261104. Keep overlap across reads.
        $buffer = [byte[]]::new(1MB)
        $tail = ''
        while (($count = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $text = $tail + [Text.Encoding]::ASCII.GetString($buffer, 0, $count)
            if ($text -cmatch 'FFmpeg version n?(\d+\.\d+(?:\.\d+)?)(?=[-+\s\x00])') {
                return [version]$Matches[1]
            }
            $tail = $text.Substring([Math]::Max(0, $text.Length - 64))
        }
        return $null
    }
    finally {
        $reader.Dispose()
    }
}

function Ensure-FFmpeg([string]$ffmpegPath, [string]$platform, [version]$ffmpegVersion, [string]$deployFile, [version]$deployVersion)
{
    $current = Get-FFmpegVersion $ffmpegPath $platform
    if ($current -ge $ffmpegVersion) {
        Write-Host "Keeping FFmpeg $current in the build folder." -ForegroundColor Green
        return $current
    }
    if ($deployVersion -ge $ffmpegVersion) {
        Write-Host "Reusing FFmpeg $deployVersion from $deployFile" -ForegroundColor Green
        Copy-Item -LiteralPath $deployFile -Destination $ffmpegPath -Force
        return $deployVersion
    }

    # Same source as the "Download FFmpeg" step of .github/workflows/build.yml.
    $ffmpegPlatform = if ($platform -eq 'ARM64') { 'winarm64' } else { 'win64' }
    $url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-n$ffmpegVersion-latest-$ffmpegPlatform-gpl-$ffmpegVersion.zip"
    $tempDirectory = Join-Path ([System.IO.Path]::GetTempPath()) "ShareX-BuildRelease-ffmpeg-$([System.Guid]::NewGuid().ToString('N'))"

    Write-Host "Downloading FFmpeg $ffmpegVersion ($platform) from $url..." -ForegroundColor Cyan
    # Invoke-WebRequest is extremely slow in Windows PowerShell when the progress bar is enabled.
    $progressPreference = 'SilentlyContinue'
    New-Item -ItemType Directory -Path $tempDirectory -Force | Out-Null

    try {
        $archivePath = Join-Path $tempDirectory 'ffmpeg.zip'
        Invoke-WebRequest -Uri $url -OutFile $archivePath -UseBasicParsing
        Expand-Archive -Path $archivePath -DestinationPath $tempDirectory -Force

        $downloadedExecutable = Get-ChildItem -Path $tempDirectory -Filter 'ffmpeg.exe' -Recurse -File | Select-Object -First 1
        if ($null -eq $downloadedExecutable) {
            throw "ffmpeg.exe was not found in the downloaded archive: $url"
        }

        $downloadedVersion = Get-FFmpegVersion $downloadedExecutable.FullName $platform
        if ($null -eq $downloadedVersion -or $downloadedVersion -lt $ffmpegVersion) {
            throw "Expected FFmpeg $ffmpegVersion or newer for $platform in $url"
        }
        Copy-Item -LiteralPath $downloadedExecutable.FullName -Destination $ffmpegPath -Force
    }
    finally {
        Remove-Item -LiteralPath $tempDirectory -Recurse -Force -ErrorAction SilentlyContinue
    }

    Write-Host "FFmpeg $downloadedVersion ready: $ffmpegPath" -ForegroundColor Green
    return $downloadedVersion
}

Write-Host "Building $solution ($Configuration|$Platform)..." -ForegroundColor Cyan
dotnet build $solution -c $Configuration -p:Platform=$Platform --nologo -v m
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE."
}

$buildDirectory = Join-Path $repositoryRoot "ShareX\bin\$Configuration\win-$Platform"
$executable = Join-Path $buildDirectory 'ShareX.exe'
if (-not (Test-Path -LiteralPath $executable)) {
    throw "Build output not found: $executable"
}

Write-Host "Build succeeded: $executable" -ForegroundColor Green

if (-not $SkipDeploy) {
    $resolvedDeployPath = Resolve-DeployPath $DeployPath
}

if ($SkipFFmpeg) {
    Write-Host 'FFmpeg step skipped.' -ForegroundColor Yellow
}
else {
    $buildFile = Join-Path $buildDirectory 'ffmpeg.exe'
    $deployFile = $null
    $deployVersion = $null
    if (-not $SkipDeploy -and -not [string]::IsNullOrWhiteSpace($resolvedDeployPath)) {
        $deployFile = Join-Path $resolvedDeployPath 'ffmpeg.exe'
        $deployVersion = Get-FFmpegVersion $deployFile $Platform
    }
    $buildVersion = Ensure-FFmpeg $buildFile $Platform $FFmpegVersion $deployFile $deployVersion
}

if ($SkipDeploy) {
    Write-Host 'Deployment skipped.' -ForegroundColor Yellow
    return
}

if ([string]::IsNullOrWhiteSpace($resolvedDeployPath)) {
    Write-Host 'No deployment path configured (use -DeployPath, SHAREX_DEPLOY_PATH or Scripts/BuildRelease.local.json). Build only.' -ForegroundColor Yellow
    return
}

if (-not (Test-Path -LiteralPath $resolvedDeployPath)) {
    New-Item -ItemType Directory -Path $resolvedDeployPath -Force | Out-Null
}

# Keep FFmpeg out of /MIR: timestamps do not tell us which version is newer.
if (-not $SkipFFmpeg) {
    if ($deployVersion -ge $buildVersion) {
        Write-Host "Keeping deployed FFmpeg $deployVersion." -ForegroundColor Green
    }
    else {
        Copy-Item -LiteralPath $buildFile -Destination $deployFile -Force
        Write-Host "Deployed FFmpeg $buildVersion to $deployFile" -ForegroundColor Green
    }
}

Write-Host "Mirroring build to $resolvedDeployPath..." -ForegroundColor Cyan
# /MIR also deletes files that the build does not produce, so keep the files ShareX creates at runtime.
$robocopyArgs = @(
    $buildDirectory,
    $resolvedDeployPath,
    '/MIR', '/NFL', '/NDL', '/NJH', '/R:2', '/W:1',
    '/XF', 'Portable', 'PersonalPath.cfg', 'ffmpeg.exe',
    '/XD', (Join-Path $resolvedDeployPath 'ShareX')
)
robocopy @robocopyArgs
# Robocopy exit codes 0-7 mean success, 8+ mean errors.
if ($LASTEXITCODE -ge 8) {
    throw "Deployment failed with robocopy exit code $LASTEXITCODE."
}

Write-Host "Deployed: $(Join-Path $resolvedDeployPath 'ShareX.exe')" -ForegroundColor Green
