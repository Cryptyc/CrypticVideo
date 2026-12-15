#requires -Version 5.1
<#
.SYNOPSIS
One-time local build/deployment of CrypticVideo's optional Phase 3/4 native
FFmpeg D3D11VA decoder. Requires the Visual Studio 2026 (or 2022) C++ tools;
the CMake bundled with Visual Studio is used, or CMake for Windows.
No CI workflows or additional default .NET build checks.
.EXAMPLE
.\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net10.0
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
. (Join-Path $PSScriptRoot 'VisualStudio.Common.ps1')
# The native DLL does not depend on .NET, so VS 2022's C++ tools still work.
$vs = Find-VisualStudioCMake -MinimumMajorVersion 17
if (-not $vs) {
    throw 'No Visual Studio 2026 or 2022 with the "Desktop development with C++" workload ' +
        '(which bundles CMake) and a CMake offering its generator was found.'
}
Write-Host "Using $($vs.DisplayName) ($($vs.Generator)) with CMake: $($vs.CMake)"
$cmake = $vs.CMake
Reset-StaleCMakeBuild -BuildDirectory $build -Generator $vs.Generator -InstancePath $vs.InstancePath
New-Item -ItemType Directory -Force -Path $build, $nativeDirectory | Out-Null
$source = Join-Path $root 'native\GpuDecoder'
& $cmake -S $source -B $build -G $vs.Generator -A x64 "-DCMAKE_GENERATOR_INSTANCE=$($vs.InstancePath.Replace('\', '/'))" `
    "-DFFMPEG_INCLUDE_DIR=$include" "-DBUILD_GPU_SMOKE=$($SmokeTest.IsPresent.ToString().ToUpperInvariant())"
if ($LASTEXITCODE -ne 0) { throw "CMake configuration failed ($LASTEXITCODE)." }
& $cmake --build $build --config Release
if ($LASTEXITCODE -ne 0) { throw "Native decoder compilation failed ($LASTEXITCODE)." }
$built = Join-Path $build 'Release\CrypticVideo.GpuDecode.dll'
if (-not (Test-Path $built)) { throw "CMake build did not produce $built" }
Copy-Item $built -Destination $nativeDirectory -Force
Write-Host "Built and installed native GPU decoder: $(Join-Path $nativeDirectory 'CrypticVideo.GpuDecode.dll')"
if ($SmokeTest) {
    $shaderTest = Join-Path $build 'Release\CrypticVideo.ShaderCompileSmoke.exe'
    if (-not (Test-Path $shaderTest)) { throw 'Shader compiler smoke executable was not produced.' }
    & $shaderTest $source
    if ($LASTEXITCODE -ne 0) { throw "Production HLSL compilation failed ($LASTEXITCODE)." }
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
