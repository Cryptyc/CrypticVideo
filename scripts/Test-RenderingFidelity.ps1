#requires -Version 5.1
<#
.SYNOPSIS
    Manually audit GPU HLSL/FFmpeg parity across eight reproducible scenes.
.DESCRIPTION
    Build the optional native module first:
      dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
    The script stages the built GPU runtime beside the opt-in test executable
    (project references do not automatically copy its gpu-native folder).
    No CI, scheduled jobs or editor project mutation.
.EXAMPLE
    .\scripts\Test-RenderingFidelity.ps1 -GenerateMedia
.EXAMPLE
    .\scripts\Test-RenderingFidelity.ps1 -MediaDirectory C:\Bench -Output C:\Bench\Parity
#>
[CmdletBinding()]
param(
    [string] $MediaDirectory = (Join-Path $PSScriptRoot '..\benchmark-media'),
    [string] $Output = (Join-Path $PSScriptRoot '..\fidelity-reports'),
    [string] $NativeDirectory = '',
    [string] $FfmpegDirectory = '',
    [switch] $GenerateMedia
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$appOutput = Join-Path $repo 'bin\Debug\net10.0'
$testProject = Join-Path $repo 'tests\PlaybackEffectsChecks\PlaybackEffectsChecks.csproj'

if (-not $FfmpegDirectory) {
    $bundled = Join-Path $appOutput 'ffmpeg'
    if (Test-Path (Join-Path $bundled 'ffmpeg.exe') -PathType Leaf) {
        $FfmpegDirectory = $bundled
    } else {
        $binary = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
        if (-not $binary) {
            throw 'FFmpeg unavailable. Build the app first or specify -FfmpegDirectory.'
        }
        $FfmpegDirectory = Split-Path -Parent $binary.Source
    }
}
$FfmpegDirectory = (Resolve-Path $FfmpegDirectory).Path
if (-not (Test-Path (Join-Path $FfmpegDirectory 'ffmpeg.exe') -PathType Leaf)) {
    throw "FFmpeg executable missing under: $FfmpegDirectory"
}

if ($GenerateMedia) {
    & (Join-Path $PSScriptRoot 'Generate-RenderBenchmarkMedia.ps1') -Output $MediaDirectory -Ffmpeg (Join-Path $FfmpegDirectory 'ffmpeg.exe')
    if ($LASTEXITCODE -ne 0) { throw 'Benchmark media generation failed.' }
}

$a = Join-Path $MediaDirectory 'phase0-a-1080p30.mp4'
$b = Join-Path $MediaDirectory 'phase0-b-1080p30.mp4'
if (-not (Test-Path -LiteralPath $a -PathType Leaf) -or
    -not (Test-Path -LiteralPath $b -PathType Leaf)) {
    throw 'Missing phase0-a/b-1080p30.mp4. Run with -GenerateMedia.'
}

if (-not $NativeDirectory) {
    $NativeDirectory = Join-Path $appOutput 'gpu-native'
}
$NativeDirectory = (Resolve-Path $NativeDirectory -ErrorAction Stop).Path
$nativeDll = Join-Path $NativeDirectory 'CrypticVideo.GpuDecode.dll'
if (-not (Test-Path -LiteralPath $nativeDll -PathType Leaf)) {
    throw "Native GPU compositor missing: $nativeDll. Rebuild with -p:BuildNativeGpuDecoder=true."
}

Write-Host 'Building opt-in headless checks locally (not CI)...'
& dotnet build $testProject -c Debug -p:BundleFFmpeg=false
if ($LASTEXITCODE -ne 0) { throw 'Headless parity-check project failed to compile.' }

$testOut = Join-Path $repo 'tests\PlaybackEffectsChecks\bin\Debug\net10.0'
$nativeOut = Join-Path $testOut 'gpu-native'
New-Item -ItemType Directory -Path $nativeOut -Force | Out-Null
# Stage the entire native runtime: importing just the GPU DLL can hide
# missing pinned FFmpeg shared dependencies and produce a false N/A result.
Copy-Item -Path (Join-Path $NativeDirectory '*') -Destination $nativeOut -Recurse -Force -ErrorAction Stop

New-Item -ItemType Directory -Path $Output -Force | Out-Null
$Output = (Resolve-Path $Output).Path
$priorFfmpeg = $env:CRYPTICVIDEO_FFMPEG_DIR
try {
    $env:CRYPTICVIDEO_FFMPEG_DIR = $FfmpegDirectory
    Write-Host 'Running 8 original-media GPU/FFmpeg SDR parity comparisons...'
    & dotnet run --no-build -c Debug --project $testProject -- --fidelity-matrix $a $b $Output
    if ($LASTEXITCODE -ne 0) {
        throw "One or more scenes failed. Inspect per-scene JSON in $Output."
    }
    Write-Host "All fidelity scenes passed; reports: $Output" -ForegroundColor Green
}
finally {
    $env:CRYPTICVIDEO_FFMPEG_DIR = $priorFfmpeg
}
