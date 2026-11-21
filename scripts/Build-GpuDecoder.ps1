#requires -Version 5.1
<#
.SYNOPSIS
One-time local build/deployment of CrypticVideo's optional Phase 3/4 native
FFmpeg D3D11VA decoder. Requires Visual Studio 2022 C++ tools and CMake.
No CI workflows or additional default .NET build checks.
.EXAMPLE
.\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net8.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$TargetDirectory,
    # Defaults: obj\gpu-decoder-build and obj\ffmpeg-gpu-native-cache under the repository root.
    [string]$BuildDirectory = '',
    [string]$CacheDirectory = '',
    [switch]$SkipDownload,
    [switch]$SmokeTest,
    [string]$SmokeVideo = ''
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
# Windows PowerShell 5.1 leaves $PSScriptRoot empty in an advanced script's
# parameter defaults when started with -File (as the csproj does), so resolve
# the defaults here.
if (-not $BuildDirectory) { $BuildDirectory = Join-Path $root 'obj\gpu-decoder-build' }
if (-not $CacheDirectory) { $CacheDirectory = Join-Path $root 'obj\ffmpeg-gpu-native-cache' }
# Resolve relative paths against the PowerShell location, not the process
# working directory ([IO.Path]::GetFullPath uses the latter).
function Resolve-FullPath([string]$Path) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}
$target = Resolve-FullPath $TargetDirectory
$build = Resolve-FullPath $BuildDirectory
$cache = Resolve-FullPath $CacheDirectory
$include = Join-Path $cache 'include'
$nativeDirectory = Join-Path $target 'gpu-native'

if (-not $SkipDownload) {
    & (Join-Path $PSScriptRoot 'Install-FfmpegGpuShared.ps1') -TargetDirectory $target -CacheDirectory $cache
}
if (-not (Test-Path (Join-Path $include 'libavcodec\avcodec.h'))) {
    throw "Missing pinned FFmpeg SDK headers in $include. Run without -SkipDownload."
}
if (-not (Test-Path (Join-Path $nativeDirectory 'avcodec-63.dll'))) {
    throw "Missing pinned shared FFmpeg runtime in $nativeDirectory."
}
$generator = 'Visual Studio 17 2022'
# The first cmake on PATH may be an MSYS2/Cygwin build (e.g. devkitPro) that
# has no Visual Studio generators, so prefer the copy bundled with VS 2022 and
# accept any candidate only if it actually offers the required generator.
$cmakeCandidates = @()
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (Test-Path $vswhere) {
    $vsPath = & $vswhere -latest -version '[17.0,18.0)' -products * `
        -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if ($vsPath) {
        $cmakeCandidates += Join-Path $vsPath 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
    }
}
$cmakeCandidates += @(Get-Command cmake -All -CommandType Application -ErrorAction SilentlyContinue |
    ForEach-Object Source)
$cmakeCandidates += Join-Path $env:ProgramFiles 'CMake\bin\cmake.exe'
$cmake = $cmakeCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique |
    Where-Object { (& $_ --help 2>$null) -match [regex]::Escape($generator) } |
    Select-Object -First 1
if (-not $cmake) {
    throw "No CMake with the '$generator' generator was found. Install the Visual Studio 2022 " +
        '"Desktop development with C++" workload (it bundles CMake) or CMake for Windows.'
}
Write-Host "Using CMake: $cmake"
New-Item -ItemType Directory -Force -Path $build, $nativeDirectory | Out-Null
$source = Join-Path $root 'native\GpuDecoder'
& $cmake -S $source -B $build -G $generator -A x64 "-DFFMPEG_INCLUDE_DIR=$include" "-DBUILD_GPU_SMOKE=$($SmokeTest.IsPresent.ToString().ToUpperInvariant())"
if ($LASTEXITCODE -ne 0) { throw "CMake configuration failed ($LASTEXITCODE)." }
& $cmake --build $build --config Release
if ($LASTEXITCODE -ne 0) { throw "Native decoder compilation failed ($LASTEXITCODE)." }
$built = Join-Path $build 'Release\CrypticVideo.GpuDecode.dll'
if (-not (Test-Path $built)) { throw "CMake build did not produce $built" }
Copy-Item $built -Destination $nativeDirectory -Force
Write-Host "Built and installed native GPU decoder: $(Join-Path $nativeDirectory 'CrypticVideo.GpuDecode.dll')"
if ($SmokeTest) {
    $testExe = Join-Path $build 'Release\CrypticVideo.GpuDecodeSmoke.exe'
    if (-not (Test-Path $testExe)) {
        throw 'Optional native D3D11VA smoke-test executable was not produced.'
    }
    Copy-Item $testExe -Destination $nativeDirectory -Force
    $compositorTest = Join-Path $build 'Release\CrypticVideo.GpuCompositeSmoke.exe'
    if (-not (Test-Path $compositorTest)) {
        throw 'Optional Phase 4 GPU compositor smoke test was not produced.'
    }
    Copy-Item $compositorTest -Destination $nativeDirectory -Force
    if ($SmokeVideo) {
        $video = Resolve-FullPath $SmokeVideo
        if (-not (Test-Path $video)) { throw "Cannot find smoke-test video: $video" }
        & (Join-Path $nativeDirectory 'CrypticVideo.GpuDecodeSmoke.exe') $video
        if ($LASTEXITCODE -ne 0) { throw "GPU hardware decoding smoke test failed ($LASTEXITCODE)." }
        & (Join-Path $nativeDirectory 'CrypticVideo.GpuCompositeSmoke.exe') $video
        if ($LASTEXITCODE -ne 0) { throw "HLSL GPU composite smoke test failed ($LASTEXITCODE)." }
    }
}
Write-Host 'Open CrypticVideo and enable Native GPU Decode or GPU FX on an eligible SDR timeline.'
