#requires -Version 5.1
<#
.SYNOPSIS
    Manually verify GPU and CPU preview decode paths on a Windows machine.
.EXAMPLE
    .\scripts\Test-GpuPreview.ps1 -MediaPath "C:\Video\clip.mp4"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $MediaPath,
    [string] $FfmpegPath
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $MediaPath -PathType Leaf)) {
    throw "Video does not exist: $MediaPath"
}

$project = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($FfmpegPath)) {
    $candidates = @(
        (Join-Path $project 'bin\Debug\net10.0\ffmpeg\ffmpeg.exe'),
        (Join-Path $project 'bin\Release\net10.0\ffmpeg\ffmpeg.exe'),
        (Join-Path $project 'ffmpeg\ffmpeg.exe')
    )
    $FfmpegPath = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } |
        Select-Object -First 1
    if (-not $FfmpegPath) {
        $found = Get-Command ffmpeg.exe -ErrorAction SilentlyContinue
        if ($found) { $FfmpegPath = $found.Source }
    }
}
if (-not $FfmpegPath -or -not (Test-Path -LiteralPath $FfmpegPath -PathType Leaf)) {
    throw 'FFmpeg was not found. Build CrypticVideo first, or supply -FfmpegPath.'
}

$expectedFrameBytes = 960 * 540 * 4
$temp = Join-Path ([IO.Path]::GetTempPath()) ("crypticvideo-preview-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
function Check-Preview([string]$name, [bool]$accelerated) {
    $output = Join-Path $temp "$name.bgra"
    $arguments = @('-hide_banner', '-loglevel', 'error', '-nostdin')
    if ($accelerated) {
        $arguments += @('-hwaccel', 'd3d11va', '-hwaccel_output_format', 'd3d11')
    }
    $arguments += @('-ss', '0', '-i', $MediaPath, '-an', '-sn', '-dn')
    $download = if ($accelerated) { 'hwdownload,format=nv12|p010le,' } else { '' }
    $filter = "${download}fps=30,scale=960:540:force_original_aspect_ratio=decrease,pad=960:540:(ow-iw)/2:(oh-ih)/2"
    $arguments += @('-vf', $filter, '-pix_fmt', 'bgra', '-frames:v', '5',
        '-f', 'rawvideo', '-y', $output)

    Write-Host "Checking $name decode..."
    & $FfmpegPath @args
    $exit = $LASTEXITCODE
    $size = if (Test-Path -LiteralPath $output) {
        (Get-Item -LiteralPath $output).Length
    } else { 0 }

    $valid = $exit -eq 0 -and $size -ge $expectedFrameBytes -and
        ($size % $expectedFrameBytes) -eq 0
    if ($valid) {
        Write-Host ("PASS: {0} decoded {1} BGRA frames" -f $name,
            ($size / $expectedFrameBytes)) -ForegroundColor Green
    } else {
        Write-Warning "$name unavailable (FFmpeg exit $exit; BGRA bytes $size)."
    }
    return $valid
}
try {
    $cpu = Check-Preview -name 'software' -accelerated $false
    if (-not $cpu) { throw 'Software decoder failed: check FFmpeg and input media.' }

    $gpu = Check-Preview -name 'd3d11va' -accelerated $true
    if ($gpu) {
        Write-Host 'D3D11VA decode supported for this source; GPU Auto can use it.' -ForegroundColor Green
    } else {
        Write-Host 'D3D11VA unsupported for this source/driver; CrypticVideo will use software fallback.'
    }
}
finally {
    Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
}
