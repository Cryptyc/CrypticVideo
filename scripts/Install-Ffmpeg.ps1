#requires -version 5.1
<#
.SYNOPSIS
    Fetch and package the pinned GPL Windows x64 FFmpeg executables.
.DESCRIPTION
    Called by MSBuild after Build/Publish. The pinned upstream archive is cached
    outside version control and verified against its published SHA-256. Only the
    ffmpeg.exe and ffprobe.exe executables are copied to the application, plus
    the upstream license texts, build notices, and license information shipped
    in the binary archive. End users do not need an FFmpeg installation.

    The build is gyan.dev's static "full" build: FFmpeg configured with
    --enable-gpl --enable-version3, so it includes GPL libraries such as
    libvidstab (video stabilisation), libx264 and libx265. Its GitHub release
    is versioned and permanent, unlike rolling nightly builds.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $OutputDirectory,
    [Parameter(Mandatory = $true)][string] $CacheDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# PowerShell 5.1's progress UI significantly slows large GitHub release downloads.
$ProgressPreference = 'SilentlyContinue'

function Get-Sha256Hex([string] $filePath) {
    $algorithm = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($filePath)
    try {
        return ([System.BitConverter]::ToString($algorithm.ComputeHash($stream))).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $stream.Dispose()
        $algorithm.Dispose()
    }
}

$releaseTag = '9.0.2'
$archiveName = 'ffmpeg-9.0.2-full_build.zip'
$expectedHash = '759d0a9831c436a0eb331ad36f236c06cb04aaa0005da46571f0e9d3d9206f6b'
$downloadUrl = "https://github.com/GyanD/codexffmpeg/releases/download/$releaseTag/$archiveName"
$version = "$releaseTag / $archiveName / sha256:$expectedHash"

$repoRoot = Split-Path -Parent $PSScriptRoot
$noticeSource = Join-Path $repoRoot 'third_party\ffmpeg'
$licenseSource = Join-Path $noticeSource 'licenses'
$binaryDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$cacheDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CacheDirectory)
$archivePath = Join-Path $cacheDir $archiveName
$stampPath = Join-Path $binaryDir 'BUNDLED_FFMPEG_VERSION.txt'

New-Item -ItemType Directory -Force -Path $binaryDir, $cacheDir | Out-Null

$installed = (Test-Path (Join-Path $binaryDir 'ffmpeg.exe')) -and
             (Test-Path (Join-Path $binaryDir 'ffprobe.exe')) -and
             (Test-Path $stampPath)
if ($installed) {
    $recordedVersion = (Get-Content -Raw -Path $stampPath).Trim()
    if ($recordedVersion -eq $version) {
        Write-Host "Bundled FFmpeg already present in $binaryDir"
        return
    }
}

if (Test-Path $archivePath) {
    $hash = Get-Sha256Hex $archivePath
    if ($hash -ne $expectedHash) {
        Write-Warning 'Cached FFmpeg archive failed SHA-256 validation; downloading a clean copy.'
        Remove-Item -LiteralPath $archivePath -Force
    }
}

if (-not (Test-Path $archivePath)) {
    $tempArchive = "$archivePath.$([Guid]::NewGuid().ToString('N')).download"
    try {
        Write-Host "Downloading pinned GPL FFmpeg $releaseTag (~258 MB, one-time for each build cache)."
        Invoke-WebRequest -Uri $downloadUrl -OutFile $tempArchive -UseBasicParsing
        $actualHash = Get-Sha256Hex $tempArchive
        if ($actualHash -ne $expectedHash) {
            throw "FFmpeg SHA-256 mismatch! Expected $expectedHash but got $actualHash. Source: $downloadUrl"
        }
        Move-Item -LiteralPath $tempArchive -Destination $archivePath -Force
    }
    finally {
        if (Test-Path $tempArchive) { Remove-Item -LiteralPath $tempArchive -Force }
    }
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$staging = Join-Path $cacheDir ("extract-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging -Force | Out-Null
$foundFfmpeg = $false
$foundFfprobe = $false
try {
    $archive = [System.IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        foreach ($entry in $archive.Entries) {
            $normalized = $entry.FullName.Replace('\', '/')
            if ($normalized -match '(?i)(?:^|/)bin/(ffmpeg|ffprobe)[.]exe$') {
                $exeName = $Matches[1].ToLowerInvariant() + '.exe'
                $destination = Join-Path $staging $exeName
                $inputStream = $entry.Open()
                $outputStream = [System.IO.File]::Create($destination)
                try { $inputStream.CopyTo($outputStream) }
                finally { $outputStream.Dispose(); $inputStream.Dispose() }
                if ($exeName -eq 'ffmpeg.exe') { $foundFfmpeg = $true }
                if ($exeName -eq 'ffprobe.exe') { $foundFfprobe = $true }
            }
            # Capture documentation files at the root of the release folder.
            elseif ($normalized -match '(?i)^[^/]+/(LICENSE(?:[.][^/]*)?|COPYING(?:[.][^/]*)?|README(?:[.][^/]*)?)$') {
                $documentName = $Matches[1]
                $docs = Join-Path $staging 'upstream'
                New-Item -ItemType Directory -Force -Path $docs | Out-Null
                $destination = Join-Path $docs $documentName
                $inputStream = $entry.Open()
                $outputStream = [System.IO.File]::Create($destination)
                try { $inputStream.CopyTo($outputStream) }
                finally { $outputStream.Dispose(); $inputStream.Dispose() }
            }
        }
    }
    finally { $archive.Dispose() }

    if (-not ($foundFfmpeg -and $foundFfprobe)) {
        throw "Pinned FFmpeg archive does not contain bin/ffmpeg.exe and bin/ffprobe.exe."
    }
    Copy-Item -LiteralPath (Join-Path $staging 'ffmpeg.exe') -Destination (Join-Path $binaryDir 'ffmpeg.exe') -Force
    Copy-Item -LiteralPath (Join-Path $staging 'ffprobe.exe') -Destination (Join-Path $binaryDir 'ffprobe.exe') -Force

    $outputLicenses = Join-Path $binaryDir 'licenses'
    New-Item -ItemType Directory -Path $outputLicenses -Force | Out-Null
    Copy-Item -Path (Join-Path $licenseSource '*') -Destination $outputLicenses -Force
    Copy-Item -LiteralPath (Join-Path $noticeSource 'NOTICE.md') -Destination (Join-Path $binaryDir 'FFMPEG_NOTICE.md') -Force
    $upstreamDocuments = Join-Path $staging 'upstream'
    if (Test-Path $upstreamDocuments) {
        Copy-Item -Path (Join-Path $upstreamDocuments '*') -Destination $outputLicenses -Force
    }

    # Write the marker last so interrupted builds never look complete.
    Set-Content -LiteralPath $stampPath -Value $version -Encoding UTF8
    Write-Host "Packaged SHA-256 verified FFmpeg binaries and license notices in $binaryDir"
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
}
