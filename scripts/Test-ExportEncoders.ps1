#requires -Version 5.1
<#
.SYNOPSIS
    Verify software MP4 encoding and probe every compiled NVENC/QSV/AMF
    encoder with a real frame. Driver failures are reported as unavailable;
    they do not fail the test on machines without that GPU.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\Test-ExportEncoders.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\Test-ExportEncoders.ps1 -FfmpegPath C:\tools\ffmpeg.exe -Width 3840 -Height 2160
#>
[CmdletBinding()]
param([string] $FfmpegPath, [int] $Width = 1920, [int] $Height = 1080)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Width -lt 64 -or $Height -lt 64 -or ($Width % 2) -or ($Height % 2)) {
    throw 'Output dimensions must be even and at least 64 pixels.'
}

if (-not $FfmpegPath) {
    $root = Split-Path -Parent $PSScriptRoot
    $configured = $env:CRYPTICVIDEO_FFMPEG_DIR
    $candidates = @(
        $(if ($configured) { Join-Path $configured 'ffmpeg.exe' }),
        (Join-Path $root 'bin\Debug\net10.0\ffmpeg\ffmpeg.exe'),
        (Join-Path $root 'bin\Release\net10.0\ffmpeg\ffmpeg.exe'),
        (Join-Path $root 'ffmpeg\ffmpeg.exe')
    ) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) }
    $FfmpegPath = $candidates | Select-Object -First 1
    if (-not $FfmpegPath) {
        $found = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
        if ($found) { $FfmpegPath = $found.Source }
    }
}
if (-not $FfmpegPath -or -not (Test-Path -LiteralPath $FfmpegPath -PathType Leaf)) {
    throw 'FFmpeg not found. Build CrypticVideo or pass -FfmpegPath.'
}

& $FfmpegPath -version | Select-Object -First 1
$encoders = @(& $FfmpegPath -hide_banner -encoders 2>&1 | ForEach-Object { "$_" })
if ($LASTEXITCODE -ne 0) { throw 'FFmpeg encoder discovery failed.' }
function HasEncoder([string] $name) {
    return @($encoders | Where-Object {
        $_ -match ('^\s*V[.A-Z]{5}\s+' + [regex]::Escape($name) + '\b')
    }).Count -gt 0
}
function Probe([string] $name) {
    $probeArgs = @(
        '-hide_banner', '-loglevel', 'error', '-nostdin',
        '-f', 'lavfi', '-i', "color=c=black:s=${Width}x${Height}:r=30:d=0.1",
        '-frames:v', '1', '-an', '-c:v', $name, '-b:v', '8000k',
        '-pix_fmt', 'yuv420p', '-f', 'null', '-'
    )
    & $FfmpegPath @probeArgs 2>&1 | ForEach-Object { Write-Host "$_" }
    return $LASTEXITCODE -eq 0
}

$software = @('libx264', 'libopenh264', 'mpeg4') |
    Where-Object { HasEncoder $_ } | Select-Object -First 1
if (-not $software) { throw 'No H.264 or MPEG-4 compatibility software encoder found.' }

Write-Host "Software encoding: $software" -ForegroundColor Cyan
if (-not (Probe $software)) {
    throw "Cannot encode a test frame with $software."
}
Write-Host 'PASS: CPU MP4 video encoder' -ForegroundColor Green

$hardware = @('h264_nvenc', 'h264_qsv', 'h264_amf',
              'hevc_nvenc', 'hevc_qsv', 'hevc_amf')
$good = 0
foreach ($encoder in $hardware) {
    if (-not (HasEncoder $encoder)) { continue }
    Write-Host "Probing GPU encoder: $encoder" -ForegroundColor Cyan
    if (Probe $encoder) {
        Write-Host "PASS: $encoder" -ForegroundColor Green
        $good++
    } else {
        Write-Host "Unavailable on this machine: $encoder (normal without matching GPU/driver)." -ForegroundColor Yellow
    }
}
if ($good -eq 0) {
    Write-Host 'No usable GPU encoder. CrypticVideo Automatic mode should fall back to software.' -ForegroundColor Yellow
}
Write-Host 'PASS: export encoder probing completed.' -ForegroundColor Green
