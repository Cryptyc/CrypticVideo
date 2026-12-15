#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$FfmpegDirectory,
    [string]$OutputDirectory = '',
    [double]$Minimum540pFps = 30
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'obj\advanced-grade-qualification' }
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$out = (Resolve-Path $OutputDirectory).Path
$ffdir = (Resolve-Path $FfmpegDirectory).Path
$ffmpeg = Join-Path $ffdir 'ffmpeg.exe'
if (-not (Test-Path $ffmpeg) -or -not (Test-Path (Join-Path $ffdir 'ffprobe.exe'))) { throw 'Supply the patched FFmpeg and matching ffprobe.' }
$filters = & $ffmpeg -hide_banner -filters
if ($LASTEXITCODE -ne 0 -or ($filters -join "`n") -notmatch '(?m)^\s*[.TSC]+\s+cvqualifier\s') { throw 'This FFmpeg does not contain cvqualifier.' }
$oldDir = $env:CRYPTICVIDEO_FFMPEG_DIR
$oldCompiled = $env:CRYPTICVIDEO_COMPILED_SECONDARIES
$oldGrade = $env:CRYPTICVIDEO_EXPERIMENTAL_NATIVE_ADVANCED_GRADING
$oldExport = $env:CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT
function CheckExit([string]$step) { if ($LASTEXITCODE -ne 0) { throw "$step failed ($LASTEXITCODE)." } }
try {
    $env:CRYPTICVIDEO_FFMPEG_DIR = $ffdir
    $env:CRYPTICVIDEO_COMPILED_SECONDARIES = '1'
    $env:CRYPTICVIDEO_EXPERIMENTAL_NATIVE_ADVANCED_GRADING = '1'
    $env:CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT = '0'
    $project = Join-Path $root 'CrypticVideo.csproj'
    $tests = Join-Path $root 'tests\PlaybackEffectsChecks'
    $app = Join-Path $root 'bin\Debug\net10.0'
    & dotnet build $project -c Debug -p:BundleFFmpeg=false
    CheckExit 'Managed application build'
    & dotnet build $tests -c Debug -p:BundleFFmpeg=false
    CheckExit 'Regression build'
    $video = Join-Path $out 'native-grade-smoke.mp4'
    & $ffmpeg -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=s=1920x1080:r=30' -t 4 -c:v libx264 -pix_fmt yuv420p -color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709 $video
    CheckExit 'GPU smoke fixture'
    & (Join-Path $PSScriptRoot 'Build-GpuDecoder.ps1') -TargetDirectory $app -SmokeTest -SmokeVideo $video
    $testOut = Join-Path $tests 'bin\Debug\net10.0'
    Copy-Item (Join-Path $app 'gpu-native') -Destination $testOut -Recurse -Force
    & dotnet run --no-build --project $tests -- --secondary-colour-smoke $ffmpeg
    CheckExit 'Compiled/reference pixel qualification'
    $slot = '350/45/30/0/1/0/1/0.1/30/0.9/0.02'
    $rates = @()
    foreach ($resolution in @('960x540','1920x1080','3840x2160')) {
        foreach ($count in @(1,4)) {
            $slots = ((1..$count | ForEach-Object { $slot }) -join '|')
            $filter = "format=gbrap16le,cvqualifier=slots='$slots'"
            $watch = [Diagnostics.Stopwatch]::StartNew()
            & $ffmpeg -hide_banner -loglevel error -filter_threads 4 -f lavfi -i "testsrc2=s=${resolution}:r=30" -vf $filter -frames:v 60 -f null -
            CheckExit 'Compiled filter throughput'
            $watch.Stop()
            $fps = 60 / $watch.Elapsed.TotalSeconds
            $rates += [pscustomobject]@{ Resolution=$resolution; Slots=$count; Fps=$fps }
        }
    }
    $rates | ConvertTo-Json | Set-Content (Join-Path $out 'qualifier-throughput.json')
    $rates | Format-Table
    if (@($rates | Where-Object { $_.Resolution -eq '960x540' -and $_.Fps -lt $Minimum540pFps }).Count -gt 0) {
        throw "Compiled 540p qualifier missed the $Minimum540pFps fps acceptance target."
    }
    & dotnet run --no-build --project $tests
    CheckExit 'Managed regression suite'
    & dotnet run --no-build --project $tests -- --fidelity-v2 (Join-Path $out 'fidelity-v2')
    CheckExit 'Native and software fidelity matrix, including advanced delivery'
    Write-Host 'PASS advanced grading qualification (SDR native delivery; HDR software only).'
}
finally {
    $env:CRYPTICVIDEO_FFMPEG_DIR = $oldDir
    $env:CRYPTICVIDEO_COMPILED_SECONDARIES = $oldCompiled
    $env:CRYPTICVIDEO_EXPERIMENTAL_NATIVE_ADVANCED_GRADING = $oldGrade
    $env:CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT = $oldExport
}
