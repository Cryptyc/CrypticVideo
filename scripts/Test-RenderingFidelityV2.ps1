#requires -Version 5.1
[CmdletBinding()]
param(
    [string] $Output = (Join-Path $PSScriptRoot '..\fidelity-v2-reports'),
    [string] $FfmpegDirectory = '',
    [string] $NativeDirectory = '',
    [switch] $SoftwareOnly
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$appOut = Join-Path $repo 'bin\Debug\net10.0'
$testProject = Join-Path $repo 'tests\PlaybackEffectsChecks\PlaybackEffectsChecks.csproj'
if (-not $FfmpegDirectory) {
    if ($env:CRYPTICVIDEO_FFMPEG_DIR) { $FfmpegDirectory = $env:CRYPTICVIDEO_FFMPEG_DIR }
    else { $FfmpegDirectory = Join-Path $appOut 'ffmpeg' }
}
$FfmpegDirectory = (Resolve-Path $FfmpegDirectory).Path
foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe')) {
    if (-not (Test-Path -LiteralPath (Join-Path $FfmpegDirectory $tool) -PathType Leaf)) {
        throw "Missing $tool in $FfmpegDirectory"
    }
}
& dotnet build $testProject -c Debug -p:BundleFFmpeg=false
if ($LASTEXITCODE -ne 0) { throw 'Fidelity 2.0 build failed.' }
if (-not $SoftwareOnly) {
    if (-not $NativeDirectory) { $NativeDirectory = Join-Path $appOut 'gpu-native' }
    $NativeDirectory = (Resolve-Path $NativeDirectory).Path
    if (-not (Test-Path -LiteralPath (Join-Path $NativeDirectory 'CrypticVideo.GpuDecode.dll') -PathType Leaf)) {
        throw 'Build the current native GPU decoder (including adapter diagnostics) first; no hardware acceptance was performed.'
    }
    $nativeOut = Join-Path $repo 'tests\PlaybackEffectsChecks\bin\Debug\net10.0\gpu-native'
    if ($NativeDirectory -ne $nativeOut) {
        if (Test-Path -LiteralPath $nativeOut) { Remove-Item -LiteralPath $nativeOut -Recurse -Force }
        New-Item -ItemType Directory -Path $nativeOut -Force | Out-Null
        Copy-Item -Path (Join-Path $NativeDirectory '*') -Destination $nativeOut -Recurse -Force
    }
}
New-Item -ItemType Directory -Path $Output -Force | Out-Null
$Output = (Resolve-Path $Output).Path
$prior = $env:CRYPTICVIDEO_FFMPEG_DIR
try {
    $env:CRYPTICVIDEO_FFMPEG_DIR = $FfmpegDirectory
    $arguments = @('--fidelity-v2', $Output)
    if ($SoftwareOnly) { $arguments += '--software-only' }
    & dotnet run --no-build -c Debug --project $testProject -- @arguments
    if ($LASTEXITCODE -ne 0) { throw "Fidelity 2.0 failed. Inspect receipts under $Output." }
    if ($SoftwareOnly) { Write-Host 'Software matrix passed; native acceptance NOT performed.' }
    else { Write-Host 'Matrix passed including native baseline. Run the legacy eight-scene native gate separately.' }
}
finally { $env:CRYPTICVIDEO_FFMPEG_DIR = $prior }
