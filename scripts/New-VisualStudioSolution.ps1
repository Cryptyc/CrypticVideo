#requires -Version 5.1
<#
.SYNOPSIS
Generate a Visual Studio 2022 solution that builds the CrypticVideo editor and
its optional native GPU renderer (CrypticVideo.GpuDecode.dll) in one Build.

.DESCRIPTION
Requires Visual Studio 2022 with the "Desktop development with C++" workload
(its bundled CMake is used) or CMake for Windows on PATH.

The script:
  1. Downloads (once) and SHA-256-verifies the pinned FFmpeg 9.0.2 shared SDK
     via Install-FfmpegGpuShared.ps1 and stages its runtime DLLs and notices.
  2. Runs CMake to generate x64 Debug/Release .vcxproj files for
     native\GpuDecoder, with a deploy step that copies the DLL and the staged
     FFmpeg runtime into bin\<Config>\<TargetFramework>\gpu-native\.
  3. Writes <OutputDirectory>\CrypticVideo.sln containing CrypticVideo.csproj
     and the native projects, with the editor depending on the native deploy.

Everything is generated under build\vs2022\ (ignored by Git). The default
`dotnet build`, CrypticVideo.csproj and any local CrypticVideo.slnx are not
changed. Re-run the script after editing native\GpuDecoder\CMakeLists.txt in a
way CMake cannot pick up by itself, or to toggle -SmokeTests.

.EXAMPLE
.\scripts\New-VisualStudioSolution.ps1 -Open
#>
[CmdletBinding()]
param(
    # Defaults: build\vs2022 and obj\ffmpeg-gpu-native-cache under the repository root.
    [string]$OutputDirectory = '',
    [string]$CacheDirectory = '',
    # Also build the native D3D11VA decode and HLSL composite smoke-test executables.
    [switch]$SmokeTests,
    # Open the generated solution in Visual Studio when done.
    [switch]$Open
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
# Windows PowerShell 5.1 leaves $PSScriptRoot empty in an advanced script's
# parameter defaults when started with -File, so resolve defaults here.
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'build\vs2022' }
if (-not $CacheDirectory) { $CacheDirectory = Join-Path $root 'obj\ffmpeg-gpu-native-cache' }
function Resolve-FullPath([string]$Path) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}
function Get-RelativePath([string]$From, [string]$To) {
    # Windows PowerShell 5.1 runs on .NET Framework, which lacks Path.GetRelativePath.
    $fromUri = New-Object Uri ($From.TrimEnd('\') + '\')
    $toUri = New-Object Uri $To
    if ($fromUri.Scheme -ne $toUri.Scheme -or $fromUri.Host -ne $toUri.Host -or
        [IO.Path]::GetPathRoot($From) -ne [IO.Path]::GetPathRoot($To)) {
        return $To
    }
    [Uri]::UnescapeDataString($fromUri.MakeRelativeUri($toUri).ToString()).Replace('/', '\')
}
function Get-StableGuid([string]$Name) {
    # Stable GUIDs keep Visual Studio's per-solution settings across regenerations.
    $md5 = [Security.Cryptography.MD5]::Create()
    try { $bytes = $md5.ComputeHash([Text.Encoding]::UTF8.GetBytes("CrypticVideo.sln:$Name")) }
    finally { $md5.Dispose() }
    ([guid]::new($bytes)).ToString('B').ToUpperInvariant()
}

$output = Resolve-FullPath $OutputDirectory
$cache = Resolve-FullPath $CacheDirectory
$nativeBuild = Join-Path $output 'native'
$runtimeStage = Join-Path $output 'ffmpeg-runtime'
$include = Join-Path $cache 'include'
$editorProject = Join-Path $root 'CrypticVideo.csproj'
$nativeSource = Join-Path $root 'native\GpuDecoder'

$targetFramework = ([xml](Get-Content -LiteralPath $editorProject -Raw)).Project.PropertyGroup |
    ForEach-Object { $_.SelectSingleNode('TargetFramework') } |
    Where-Object { $_ } | Select-Object -First 1 -ExpandProperty InnerText
if (-not $targetFramework) { throw "Cannot read <TargetFramework> from $editorProject." }

# 1. Pinned FFmpeg shared SDK: headers for compiling, DLLs + notices for deploying.
New-Item -ItemType Directory -Force -Path $output | Out-Null
& (Join-Path $PSScriptRoot 'Install-FfmpegGpuShared.ps1') -TargetDirectory $runtimeStage -CacheDirectory $cache
$runtimeDirectory = Join-Path $runtimeStage 'gpu-native'
if (-not (Test-Path (Join-Path $include 'libavcodec\avcodec.h'))) {
    throw "Missing pinned FFmpeg SDK headers in $include."
}
if (-not (Test-Path (Join-Path $runtimeDirectory 'avcodec-63.dll'))) {
    throw "Missing staged shared FFmpeg runtime in $runtimeDirectory."
}

# 2. CMake -> Visual Studio 2022 x64 projects. Same CMake discovery as
#    Build-GpuDecoder.ps1: an MSYS2/Cygwin cmake earlier on PATH has no Visual
#    Studio generators, so prefer the copy bundled with VS 2022.
$generator = 'Visual Studio 17 2022'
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

# Forward slashes keep CMake from reading backslashes as escapes. $<CONFIG> is
# expanded per configuration at build time (Debug -> bin\Debug\net8.0\...).
$deployDirectory = ((Join-Path $root "bin\`$<CONFIG>\$targetFramework\gpu-native")).Replace('\', '/')
& $cmake -S $nativeSource -B $nativeBuild -G $generator -A x64 `
    '-DCMAKE_CONFIGURATION_TYPES=Debug;Release' `
    "-DFFMPEG_INCLUDE_DIR=$($include.Replace('\', '/'))" `
    "-DBUILD_GPU_SMOKE=$($SmokeTests.IsPresent.ToString().ToUpperInvariant())" `
    "-DCRYPTICVIDEO_GPU_DEPLOY_DIR=$deployDirectory" `
    "-DCRYPTICVIDEO_GPU_RUNTIME_DIR=$($runtimeDirectory.Replace('\', '/'))"
if ($LASTEXITCODE -ne 0) { throw "CMake configuration failed ($LASTEXITCODE)." }

# 3. Read the native projects and their dependencies from CMake's own solution.
$cmakeSolution = Get-ChildItem -LiteralPath $nativeBuild -Filter '*.sln' | Select-Object -First 1
if (-not $cmakeSolution) { throw "CMake did not generate a solution in $nativeBuild." }
$cppProjectType = '{8BC9CEB8-8B4A-11D0-8D11-00A0C91BC942}'
$nativeProjects = @()
$current = $null
foreach ($line in Get-Content -LiteralPath $cmakeSolution.FullName) {
    if ($line -match '^Project\("\{[^}]+\}"\)\s*=\s*"([^"]+)",\s*"([^"]+)",\s*"(\{[^}]+\})"') {
        $current = [pscustomobject]@{
            Name = $Matches[1]
            Path = Join-Path $nativeBuild $Matches[2]
            Guid = $Matches[3].ToUpperInvariant()
            Dependencies = @()
        }
    } elseif ($current -and $line -match '^\s*(\{[^}]+\})\s*=\s*\{') {
        $current.Dependencies += $Matches[1].ToUpperInvariant()
    } elseif ($current -and $line -match '^EndProject\s*$') {
        # ALL_BUILD/INSTALL are CMake conveniences; the editor depends on the deploy target instead.
        if ($current.Path -like '*.vcxproj' -and $current.Name -notin @('ALL_BUILD', 'INSTALL', 'PACKAGE')) {
            $nativeProjects += $current
        }
        $current = $null
    }
}
$deploy = $nativeProjects | Where-Object Name -eq 'CrypticVideoGpuDeploy'
if (-not $deploy -or -not ($nativeProjects | Where-Object Name -eq 'CrypticVideoGpuDecode')) {
    throw "CMake solution $($cmakeSolution.FullName) lacks the CrypticVideoGpuDecode/CrypticVideoGpuDeploy projects."
}

# 4. Write the combined solution. Solution platform x64 maps the editor to its
#    AnyCPU configuration, so it still builds into bin\<Config>\<TFM>\.
$csharpProjectType = '{9A19103F-16F7-4668-BE54-9A1E7A4F7556}'
$folderType = '{2150E333-8FDC-42A3-9474-1A3956D46DE8}'
$editorGuid = Get-StableGuid 'editor'
$folderGuid = Get-StableGuid 'native-folder'
$configurations = @('Debug', 'Release')
$sb = New-Object Text.StringBuilder
function Add-Line([string]$Text) { [void]$sb.Append($Text).Append("`r`n") }
function Add-Dependencies([string[]]$Guids) {
    if (-not $Guids) { return }
    Add-Line "`tProjectSection(ProjectDependencies) = postProject"
    foreach ($guid in $Guids) { Add-Line "`t`t$guid = $guid" }
    Add-Line "`tEndProjectSection"
}
Add-Line ''
Add-Line 'Microsoft Visual Studio Solution File, Format Version 12.00'
Add-Line '# Visual Studio Version 17'
Add-Line 'VisualStudioVersion = 17.0.31903.59'
Add-Line 'MinimumVisualStudioVersion = 10.0.40219.1'
# The editor comes first so Visual Studio picks it as the startup project.
Add-Line "Project(`"$csharpProjectType`") = `"CrypticVideo`", `"$(Get-RelativePath $output $editorProject)`", `"$editorGuid`""
Add-Dependencies @($deploy.Guid)
Add-Line 'EndProject'
Add-Line "Project(`"$folderType`") = `"Native GPU`", `"Native GPU`", `"$folderGuid`""
Add-Line 'EndProject'
foreach ($project in $nativeProjects) {
    Add-Line "Project(`"$cppProjectType`") = `"$($project.Name)`", `"$(Get-RelativePath $output $project.Path)`", `"$($project.Guid)`""
    Add-Dependencies $project.Dependencies
    Add-Line 'EndProject'
}
Add-Line 'Global'
Add-Line "`tGlobalSection(SolutionConfigurationPlatforms) = preSolution"
foreach ($config in $configurations) { Add-Line "`t`t$config|x64 = $config|x64" }
Add-Line "`tEndGlobalSection"
Add-Line "`tGlobalSection(ProjectConfigurationPlatforms) = postSolution"
foreach ($config in $configurations) {
    Add-Line "`t`t$editorGuid.$config|x64.ActiveCfg = $config|Any CPU"
    Add-Line "`t`t$editorGuid.$config|x64.Build.0 = $config|Any CPU"
}
foreach ($project in $nativeProjects) {
    foreach ($config in $configurations) {
        Add-Line "`t`t$($project.Guid).$config|x64.ActiveCfg = $config|x64"
        Add-Line "`t`t$($project.Guid).$config|x64.Build.0 = $config|x64"
    }
}
Add-Line "`tEndGlobalSection"
Add-Line "`tGlobalSection(SolutionProperties) = preSolution"
Add-Line "`t`tHideSolutionNode = FALSE"
Add-Line "`tEndGlobalSection"
Add-Line "`tGlobalSection(NestedProjects) = preSolution"
foreach ($project in $nativeProjects) { Add-Line "`t`t$($project.Guid) = $folderGuid" }
Add-Line "`tEndGlobalSection"
Add-Line "`tGlobalSection(ExtensibilityGlobals) = postSolution"
Add-Line "`t`tSolutionGuid = $(Get-StableGuid 'solution')"
Add-Line "`tEndGlobalSection"
Add-Line 'EndGlobal'
$solution = Join-Path $output 'CrypticVideo.sln'
# Visual Studio writes .sln files as UTF-8 with a BOM.
[IO.File]::WriteAllText($solution, $sb.ToString(), (New-Object Text.UTF8Encoding $true))

Write-Host "Generated $solution"
Write-Host "  Projects: CrypticVideo, $(($nativeProjects | ForEach-Object Name) -join ', ')"
Write-Host "  Build Debug|x64 or Release|x64; the native module deploys to bin\<Config>\$targetFramework\gpu-native\."
if ($Open) { Invoke-Item $solution }
