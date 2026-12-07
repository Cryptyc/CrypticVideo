#requires -Version 5.1
<#
.SYNOPSIS
    Opt-in FFmpeg-backed seek decoder reuse smoke check (no CI).
.DESCRIPTION
    Reuses generated Phase 0 media and verifies that one decoder invocation
    emits initial and retargeted BGRA frames after a paused read resumes.
.EXAMPLE
    .\scripts\Test-ScrubDecoderReuse.ps1 -GenerateMedia
#>
[CmdletBinding()]
param(
    [string]$MediaDirectory = (Join-Path $PSScriptRoot '..\benchmark-media'),
    [string]$FfmpegDirectory = '',
    [switch]$GenerateMedia,
    [switch]$Benchmark,
    [switch]$CacheWorker,
    [switch]$PredictiveBenchmark,
    [string]$BenchmarkReport = (Join-Path $PSScriptRoot '..\benchmark-reports\scrub-pr4-comparison.json')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $FfmpegDirectory) {
    $binary = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
    if ($binary) { $FfmpegDirectory = Split-Path -Parent $binary.Source }
    else {
        $candidates = @(
            (Join-Path $repo 'bin\Debug\net10.0\ffmpeg'),
            (Join-Path $repo 'bin\Debug\net10.0'),
            (Join-Path $repo 'ffmpeg')
        )
        foreach ($candidate in $candidates) {
            if (Test-Path (Join-Path $candidate 'ffmpeg.exe') -PathType Leaf) {
                $FfmpegDirectory = $candidate
                break
            }
        }
    }
}
if (-not $FfmpegDirectory) {
    throw 'FFmpeg not found. Supply -FfmpegDirectory or add ffmpeg.exe to PATH.'
}
$FfmpegDirectory = (Resolve-Path $FfmpegDirectory).Path
$ffmpeg = Join-Path $FfmpegDirectory 'ffmpeg.exe'
if (-not (Test-Path $ffmpeg -PathType Leaf)) {
    throw "FFmpeg binary is missing: $ffmpeg"
}
if ($GenerateMedia) {
    & (Join-Path $PSScriptRoot 'Generate-RenderBenchmarkMedia.ps1') -Output $MediaDirectory -Ffmpeg $ffmpeg
    if ($LASTEXITCODE -ne 0) { throw 'Media generator failed.' }
}
$source = Join-Path $MediaDirectory 'phase0-a-1080p30.mp4'
if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
    throw 'Run with -GenerateMedia or supply previously generated Phase 0 media.'
}
$project = Join-Path $repo 'tests\PlaybackEffectsChecks\PlaybackEffectsChecks.csproj'
$prior = $env:CRYPTICVIDEO_FFMPEG_DIR
try {
    $env:CRYPTICVIDEO_FFMPEG_DIR = $FfmpegDirectory
    & dotnet run -c Debug --project $project -- --scrub-smoke $source
    if ($LASTEXITCODE -ne 0) {
        throw "FFmpeg scrub decoder reuse smoke failed (exit $LASTEXITCODE)."
    }
    Write-Host 'Decoder reuse smoke succeeded.' -ForegroundColor Green
    if ($CacheWorker) {
        Write-Host 'Running real FFV1 background-cache worker, hash-change and cancellation integration...'
        & dotnet run -c Debug --project $project -- --cache-worker-smoke $source
        if ($LASTEXITCODE -ne 0) {
            throw "FFV1 cache worker integration failed (exit $LASTEXITCODE)."
        }
        Write-Host 'FFV1 cache worker integration succeeded.' -ForegroundColor Green
    }
    if ($PredictiveBenchmark) {
        $modelReport = Join-Path $repo 'benchmark-reports\predictive-preview-trace-comparison.json'
        Write-Host 'Running deterministic PR116-vs-PR117 cache trace comparison (modeled results)...'
        & dotnet run -c Debug --project $project -- --cache-prediction-bench $modelReport
        if ($LASTEXITCODE -ne 0) {
            throw "Predictive cache trace comparison failed."
        }
        Write-Host "Modeled predictive cache comparison: $modelReport" -ForegroundColor Green
    }
    if ($Benchmark) {
        $report = [System.IO.Path]::GetFullPath($BenchmarkReport)
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $report) | Out-Null
        Write-Host 'Running actual baseline-versus-reuse FFmpeg timing and allocation matrix...'
        & dotnet run -c Debug --project $project -- --scrub-bench $source $report
        if ($LASTEXITCODE -ne 0) {
            throw "Scrub benchmark failed; inspect $report for scenario errors."
        }
        Write-Host "Comparison report: $report" -ForegroundColor Green
    }
}
finally {
    $env:CRYPTICVIDEO_FFMPEG_DIR = $prior
}
