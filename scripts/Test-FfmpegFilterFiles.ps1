#requires -Version 5.1
<#
.SYNOPSIS
    Check the external filter-graph file syntax used by the live preview and
    MP4 exporter, against the actual bundled FFmpeg executable.
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\Test-FfmpegFilterFiles.ps1
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\Test-FfmpegFilterFiles.ps1 -FfmpegPath "C:\tools\ffmpeg.exe"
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

$directory = Join-Path ([IO.Path]::GetTempPath()) ('CrypticVideo filter graph ' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
try {
    Write-Host "Testing: $FfmpegPath"
    & $FfmpegPath -version | Select-Object -First 1

    $videoGraph = Join-Path $directory 'video graph.txt'
    Set-Content -LiteralPath $videoGraph -Encoding Ascii -Value 'color=c=black:s=128x72:r=1:d=1,format=bgra[vout]'
    & $FfmpegPath -hide_banner -loglevel error -nostdin '-/filter_complex' $videoGraph -map '[vout]' -frames:v 1 -f null -
    if ($LASTEXITCODE -ne 0) { throw "Video filter graph failed (FFmpeg exit $LASTEXITCODE)." }
    Write-Host 'PASS: timeline composite video graph file' -ForegroundColor Green

    $audioGraph = Join-Path $directory 'audio graph.txt'
    Set-Content -LiteralPath $audioGraph -Encoding Ascii -Value 'anullsrc=r=48000:cl=stereo,atrim=duration=0.1,asetpts=PTS-STARTPTS[aout]'
    & $FfmpegPath -hide_banner -loglevel error -nostdin '-/filter_complex' $audioGraph -map '[aout]' -f null -
    if ($LASTEXITCODE -ne 0) { throw "Audio filter graph failed (FFmpeg exit $LASTEXITCODE)." }
    Write-Host 'PASS: mixed audio graph file' -ForegroundColor Green
}
finally {
    Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction SilentlyContinue
}
