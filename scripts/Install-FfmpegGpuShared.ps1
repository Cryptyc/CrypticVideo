#requires -Version 5.1
<#
.SYNOPSIS
Download the pinned, matching FFmpeg 9.0.2 *shared* SDK/runtime for
CrypticVideo's optional Phase 3 in-process D3D11VA hardware decoder.

.DESCRIPTION
The normal application's existing static ffmpeg.exe/ffprobe.exe bundle
is unaffected. Shared DLLs and license documentation live privately
under <TargetDirectory>\gpu-native. Headers are cached under obj and
never shipped to end users. SHA-256 verification is mandatory.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$TargetDirectory,
    # Default: obj\ffmpeg-gpu-native-cache under the repository root.
    [string]$CacheDirectory = ''
)
Set-StrictMode -Version Latest
# Windows PowerShell 5.1 leaves $PSScriptRoot empty in an advanced script's
# parameter defaults when started with -File, so resolve the default here.
if (-not $CacheDirectory) {
    $CacheDirectory = Join-Path (Split-Path -Parent $PSScriptRoot) 'obj\ffmpeg-gpu-native-cache'
}
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$version = '9.0.2'
$name = "ffmpeg-$version-full_build-shared.zip"
$sha = '8d31e162f1616e37aab3fa2db991b97e1b8dbeb1c8465fd81a81be16ff91b328'
$url = "https://github.com/GyanD/codexffmpeg/releases/download/$version/$name"
$cache = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CacheDirectory)
$target = Join-Path $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($TargetDirectory) 'gpu-native'
$archive = Join-Path $cache $name
$extract = Join-Path $cache 'extracted'
$headerMarker = Join-Path $cache 'include\libavcodec\avcodec.h'

New-Item -ItemType Directory -Force -Path $cache, $target | Out-Null
if ((Test-Path $archive) -and
    (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant() -ne $sha) {
    Remove-Item -LiteralPath $archive -Force
}
if (-not (Test-Path $archive)) {
    $temp = "$archive.$([guid]::NewGuid().ToString('N')).partial"
    try {
        Invoke-WebRequest -Uri $url -OutFile $temp -UseBasicParsing
        $actual = (Get-FileHash $temp -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $sha) { throw "SHA-256 mismatch for FFmpeg SDK: $actual" }
        Move-Item -LiteralPath $temp -Destination $archive -Force
    }
    finally {
        if (Test-Path $temp) { Remove-Item $temp -Force }
    }
}
if (-not (Test-Path $headerMarker)) {
    Remove-Item $extract -Recurse -Force -ErrorAction SilentlyContinue
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extract)
    $header = Get-ChildItem $extract -Recurse -File -Filter 'avcodec.h' |
        Where-Object { $_.FullName -match '[\\/]include[\\/]libavcodec[\\/]avcodec\.h$' } |
        Select-Object -First 1
    if (-not $header) { throw 'Pinned FFmpeg shared SDK is missing libavcodec headers.' }
    $includeDirectory = Split-Path (Split-Path $header.FullName -Parent) -Parent
    New-Item -ItemType Directory -Force -Path (Join-Path $cache 'include') | Out-Null
    Copy-Item -Path (Join-Path $includeDirectory '*') -Destination (Join-Path $cache 'include') -Recurse -Force
}
# Shared libraries must reside beside the native bridge DLL so its
# LoadLibraryExW search is restricted to this verified, pinned directory.
if (-not (Test-Path $extract)) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extract)
}
$bin = Get-ChildItem $extract -Recurse -File -Filter 'avcodec-63.dll' |
    Select-Object -First 1
if (-not $bin) { throw 'Pinned SDK is missing avcodec-63.dll.' }
$binDirectory = Split-Path $bin.FullName -Parent
$shared = Get-ChildItem $binDirectory -File -Filter '*.dll'
if (-not $shared) { throw 'No shared FFmpeg DLLs found.' }
foreach ($required in @('avutil-61.dll','avcodec-63.dll','avformat-63.dll')) {
    if (-not (Test-Path (Join-Path $binDirectory $required))) {
        throw "FFmpeg 9 runtime is missing $required."
    }
}
foreach ($dll in $shared) {
    Copy-Item $dll.FullName -Destination (Join-Path $target $dll.Name) -Force
}
$stamp = Join-Path $target 'FFMPEG_GPU_SHARED_VERSION.txt'
@"
Pinned FFmpeg shared build: $version
Source: $url
Archive SHA-256: $sha
Licensing: GPLv3, see existing third_party/ffmpeg/NOTICE.md and upstream licenses.
Installed library DLLs: $($shared.Count)
"@ | Set-Content $stamp -Encoding UTF8
$licenseDir = Join-Path $target 'licenses'
New-Item -ItemType Directory -Force -Path $licenseDir | Out-Null
$repo = Split-Path -Parent $PSScriptRoot
$existingNotice = Join-Path $repo 'third_party\ffmpeg\NOTICE.md'
if (Test-Path $existingNotice) {
    Copy-Item $existingNotice (Join-Path $target 'FFMPEG_NOTICE.md') -Force
}
$existingLicenses = Join-Path $repo 'third_party\ffmpeg\licenses'
if (Test-Path $existingLicenses) {
    Copy-Item (Join-Path $existingLicenses '*') -Destination $licenseDir -Force
}
Get-ChildItem $extract -Recurse -File |
    Where-Object { $_.Name -match '^(LICENSE|COPYING)(\..*)?$' } |
    Select-Object -First 15 |
    ForEach-Object { Copy-Item $_.FullName -Destination $licenseDir -Force }
Write-Host "Verified FFmpeg 9.0.2 shared runtime in $target"
Write-Host "FFmpeg SDK include path: $(Join-Path $cache 'include')"
