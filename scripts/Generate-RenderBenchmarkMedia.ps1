#requires -Version 5.1
<#
.SYNOPSIS
Creates deterministic source media for CrypticVideo Phase 0 comparisons.

.DESCRIPTION
Produces two moving 1080p sources, one 4K source and a transparent PNG.
Import the sources into CrypticVideo, arrange the indicated editing scenarios,
then use Options > GPU Rendering Diagnostics & Benchmarks. No CI is added.
The script never modifies an existing file unless -Force is specified.

For comparable results, use the same FFmpeg binary and verify the JSON
report's FFmpeg SHA-256, preview graph SHA-256 and source fingerprint.
#>
param(
    [string]$Output = (Join-Path $PSScriptRoot '..\benchmark-media'),
    [string]$Ffmpeg = '',
    [switch]$Force,
    [switch]$GpuFirst4k60
)

$ErrorActionPreference = 'Stop'
if (-not $Ffmpeg) {
    $bundled = Join-Path $PSScriptRoot '..\ffmpeg\ffmpeg.exe'
    if (Test-Path $bundled) { $Ffmpeg = $bundled }
    else {
        $command = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
        if (-not $command) {
            throw 'Provide -Ffmpeg C:\path\to\ffmpeg.exe or add FFmpeg to PATH.'
        }
        $Ffmpeg = $command.Source
    }
}
$Ffmpeg = (Resolve-Path $Ffmpeg).Path
New-Item -ItemType Directory -Path $Output -Force | Out-Null
$Output = (Resolve-Path $Output).Path

function Generate([string]$name, [string[]]$arguments) {
    $path = Join-Path $Output $name
    if ((Test-Path $path) -and -not $Force) {
        Write-Host "Keeping existing $name (use -Force to rebuild)"
        return
    }
    if (Test-Path $path) { Remove-Item $path -Force }
    Write-Host "Generating $name"
    & $Ffmpeg -hide_banner -loglevel error -nostdin @arguments -y $path
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $path)) {
        throw "FFmpeg failed generating $name (exit $LASTEXITCODE)."
    }
}

# Controlled 10-second moving footage. Timestamps are generated from the
# synthetic source, not the machine clock. A fixed encoder preset/thread count
# reduces unrelated machine-to-machine variability.
Generate 'phase0-a-1080p30.mp4' @(
    '-f','lavfi','-i','testsrc2=size=1920x1080:rate=30',
    '-f','lavfi','-i','sine=frequency=440:sample_rate=48000',
    '-t','10','-map','0:v:0','-map','1:a:0','-r','30',
    '-c:v','libx264','-preset','veryfast','-crf','20',
    '-threads','2','-pix_fmt','yuv420p',
    '-c:a','aac','-b:a','128k','-map_metadata','-1','-metadata','creation_time=',
    '-movflags','+faststart'
)

Generate 'phase0-b-1080p30.mp4' @(
    '-f','lavfi','-i','testsrc2=size=1920x1080:rate=30',
    '-f','lavfi','-i','sine=frequency=660:sample_rate=48000',
    '-vf','hue=h=95:s=0.8','-t','10',
    '-map','0:v:0','-map','1:a:0','-r','30',
    '-c:v','libx264','-preset','veryfast','-crf','20',
    '-threads','2','-pix_fmt','yuv420p',
    '-c:a','aac','-b:a','128k','-map_metadata','-1','-metadata','creation_time=',
    '-movflags','+faststart'
)

Generate 'phase0-4k30.mp4' @(
    '-f','lavfi','-i','testsrc2=size=3840x2160:rate=30',
    '-t','10','-r','30',
    '-c:v','libx264','-preset','veryfast','-crf','20',
    '-threads','2','-pix_fmt','yuv420p',
    '-map_metadata','-1','-metadata','creation_time=',
    '-movflags','+faststart'
)

Generate 'phase0-overlay.png' @(
    '-f','lavfi','-i','color=c=0x16456A@0.7:s=1920x1080:r=1',
    '-vf','format=rgba,drawbox=x=130:y=690:w=1660:h=195:color=yellow@0.9:t=8',
    '-frames:v','1','-update','1'
)

# Optional Phase 6 real-world decoder workload: two independent 4K/60
# 6-second H.264 sources with audio on the first clip. Benchmark native
# D3D11VA/HLSL GPU-first against the same sequence in GPU FX: Off.
if ($GpuFirst4k60) {
    Generate 'phase6-a-4k60.mp4' @(
        '-f','lavfi','-i','testsrc2=size=3840x2160:rate=60',
        '-f','lavfi','-i','sine=frequency=440:sample_rate=48000',
        '-t','6','-map','0:v:0','-map','1:a:0','-r','60',
        '-c:v','libx264','-preset','veryfast','-crf','21',
        '-threads','2','-pix_fmt','yuv420p',
        '-c:a','aac','-b:a','128k','-map_metadata','-1',
        '-metadata','creation_time=','-movflags','+faststart'
    )
    Generate 'phase6-b-4k60.mp4' @(
        '-f','lavfi','-i','testsrc2=size=3840x2160:rate=60',
        '-vf','hue=h=95:s=0.8','-t','6','-r','60',
        '-c:v','libx264','-preset','veryfast','-crf','21',
        '-threads','2','-pix_fmt','yuv420p',
        '-map_metadata','-1','-metadata','creation_time=',
        '-movflags','+faststart'
    )
}

Write-Host ''
Write-Host 'File hashes (retain with your benchmark report):'
Get-ChildItem $Output -File | Sort-Object Name |
    Get-FileHash -Algorithm SHA256 |
    Format-Table Path, Hash -AutoSize
Write-Host ''
Write-Host 'Suggested manually assembled CrypticVideo projects:'
Write-Host '  A. One 1080p clip (first 6s), no effects.'
Write-Host '  B. One 4K clip (first 6s), no effects.'
Write-Host '  C. Two overlapping 1080p clips on different video tracks,'
Write-Host '     with 70% opacity on the top layer.'
Write-Host '  D. Scenario C plus a title, dissolve and colour correction.'
Write-Host 'For each: place playhead at 0, disable proxies/background cache,'
Write-Host 'run 120 frames / 3 repeats in Software; repeat with D3D11VA if'
Write-Host 'supported, and export each JSON report with a distinct filename.'

if ($GpuFirst4k60) {
    Write-Host ''
    Write-Host 'Phase 6: create a 3840x2160 60fps Rec.709 SDR sequence.'
    Write-Host 'Overlay the two phase6 clips on separate video tracks with 70% top opacity.'
    Write-Host 'Add an eligible colour/adjustment stage; disable proxies and cache.'
    Write-Host 'Compare live diagnostics GPU FX: Off versus GPU FX: On (GPU-first),'
    Write-Host 'including drop rate, P95 latency, editor/FFmpeg CPU, memory and GPU activity.'
    Write-Host 'See docs/GPU_RENDERING_PHASE6.md. Phase 0 offline JSON benchmarks do not measure native GPU-first mode.'
}
