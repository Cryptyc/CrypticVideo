#requires -Version 5.1
<#
.SYNOPSIS
    Smoke-test the FFmpeg 9 filters used by clip grading, including alpha.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\Test-ColourGrading.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\Test-ColourGrading.ps1 -FfmpegPath "C:\tools\ffmpeg.exe"
#>
[CmdletBinding()]
param([string] $FfmpegPath)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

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

$directory = Join-Path ([IO.Path]::GetTempPath()) ('CrypticVideo grading ' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
try {
    $source = 'testsrc2=s=128x72:r=1:d=1'
    $scenarios = @(
        @{ Name = 'neutral'; Filter = 'format=rgba' },
        @{ Name = 'cinematic'; Filter = 'format=rgba,exposure=exposure=-0.1,eq=contrast=1.18:saturation=0.9:gamma=0.96,vibrance=intensity=0.14,colorbalance=rs=-0.0315:gs=-0.0315:bs=-0.0315:rm=-0.072:gm=0:bm=0.072:rh=-0.028:gh=-0.028:bh=-0.028:pl=0' },
        @{ Name = 'warm'; Filter = 'format=rgba,eq=contrast=1:saturation=1.1:gamma=1,vibrance=intensity=0.12,colorbalance=rs=0:gs=0:bs=0:rm=0.18:gm=-0.028:bm=-0.18:rh=0:gh=0:bh=0:pl=0' },
        @{ Name = 'extreme'; Filter = 'format=rgba,exposure=exposure=2,eq=contrast=1.5:saturation=2:gamma=2,vibrance=intensity=1,colorbalance=rs=0.35:gs=0.35:bs=0.35:rm=0.45:gm=-0.4:bm=-0.45:rh=0.35:gh=0.35:bh=0.35:pl=0' }
    )
    $hashes = @{}
    foreach ($scenario in $scenarios) {
        $output = Join-Path $directory ($scenario.Name + '.bgra')
        $filter = $scenario.Filter + ',format=bgra'
        & $FfmpegPath -hide_banner -loglevel error -nostdin -f lavfi -i $source -vf $filter -frames:v 1 -f rawvideo $output
        if ($LASTEXITCODE -ne 0) {
            throw "$($scenario.Name) grading graph failed with FFmpeg exit $LASTEXITCODE"
        }
        if ((Get-Item -LiteralPath $output).Length -ne (128 * 72 * 4)) {
            throw "$($scenario.Name) output has incorrect frame size."
        }
        $hashes[$scenario.Name] = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash
        Write-Host "PASS: $($scenario.Name) grading graph" -ForegroundColor Green
    }
    foreach ($name in @('cinematic', 'warm', 'extreme')) {
        if ($hashes[$name] -eq $hashes['neutral']) {
            throw "$name produced identical pixels to the neutral graph."
        }
    }
    Write-Host 'PASS: grading visibly modifies source pixels' -ForegroundColor Green
}
finally {
    Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction SilentlyContinue
}
