#requires -Version 5.1
<#
.SYNOPSIS
Generate a Visual Studio 2026 solution that builds the CrypticVideo editor and
its optional native GPU renderer (CrypticVideo.GpuDecode.dll) in one Build.

.DESCRIPTION
Requires Visual Studio 2026 with the ".NET desktop development" and "Desktop
development with C++" workloads (its bundled CMake is used). Visual Studio
2022 cannot load the editor's .NET 10 project, so it is not supported here;
scripts\Build-GpuDecoder.ps1 still accepts VS 2022's C++ tools.

The script:
  1. Downloads (once) and SHA-256-verifies the pinned FFmpeg 9.0.2 shared SDK
     via Install-FfmpegGpuShared.ps1 and stages its runtime DLLs and notices.
  2. Runs CMake to generate x64 Debug/Release .vcxproj files for
     native\GpuDecoder, with a deploy step that copies the DLL and the staged
     FFmpeg runtime into bin\<Config>\<TargetFramework>\gpu-native\.
  3. Writes <OutputDirectory>\CrypticVideo.slnx containing CrypticVideo.csproj
     and the native projects, with the editor depending on the native deploy.

Everything is generated under build\vs2026\ (ignored by Git). The default
`dotnet build`, CrypticVideo.csproj and any local CrypticVideo.slnx in the
repository root are not changed. Re-run the script after editing
native\GpuDecoder\CMakeLists.txt in a way CMake cannot pick up by itself, or
to toggle -SmokeTests.

.EXAMPLE
.\scripts\New-VisualStudioSolution.ps1 -Open
#>
[CmdletBinding()]
param(
    # Defaults: build\vs2026 and obj\ffmpeg-gpu-native-cache under the repository root.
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
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $root 'build\vs2026' }
if (-not $CacheDirectory) { $CacheDirectory = Join-Path $root 'obj\ffmpeg-gpu-native-cache' }
. (Join-Path $PSScriptRoot 'VisualStudio.Common.ps1')
function Resolve-FullPath([string]$Path) {
    $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
}
function Get-RelativePath([string]$From, [string]$To) {
    # Windows PowerShell 5.1 runs on .NET Framework, which lacks Path.GetRelativePath.
    # Returns a .slnx-style path (forward slashes).
    $fromUri = New-Object Uri ($From.TrimEnd('\') + '\')
    $toUri = New-Object Uri $To
    if ([IO.Path]::GetPathRoot($From) -ne [IO.Path]::GetPathRoot($To)) {
        return $To.Replace('\', '/')
    }
    [Uri]::UnescapeDataString($fromUri.MakeRelativeUri($toUri).ToString())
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

$vs = Find-VisualStudioCMake -MinimumMajorVersion 18
if (-not $vs) {
    throw 'Visual Studio 2026 with the "Desktop development with C++" workload (which bundles ' +
        "CMake 4.2 or later) was not found. Visual Studio 2022 cannot load the editor's " +
        "$targetFramework project."
}
Write-Host "Using $($vs.DisplayName) ($($vs.Generator)) with CMake: $($vs.CMake)"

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

# 2. CMake -> Visual Studio x64 projects. Forward slashes keep CMake from
#    reading backslashes as escapes. $<CONFIG> is expanded per configuration at
#    build time (Debug -> bin\Debug\<TargetFramework>\gpu-native).
Reset-StaleCMakeBuild -BuildDirectory $nativeBuild -Generator $vs.Generator -InstancePath $vs.InstancePath
$deployDirectory = ((Join-Path $root "bin\`$<CONFIG>\$targetFramework\gpu-native")).Replace('\', '/')
& $vs.CMake -S $nativeSource -B $nativeBuild -G $vs.Generator -A x64 `
    "-DCMAKE_GENERATOR_INSTANCE=$($vs.InstancePath.Replace('\', '/'))" `
    '-DCMAKE_CONFIGURATION_TYPES=Debug;Release' `
    "-DFFMPEG_INCLUDE_DIR=$($include.Replace('\', '/'))" `
    "-DBUILD_GPU_SMOKE=$($SmokeTests.IsPresent.ToString().ToUpperInvariant())" `
    "-DCRYPTICVIDEO_GPU_DEPLOY_DIR=$deployDirectory" `
    "-DCRYPTICVIDEO_GPU_RUNTIME_DIR=$($runtimeDirectory.Replace('\', '/'))"
if ($LASTEXITCODE -ne 0) { throw "CMake configuration failed ($LASTEXITCODE)." }

# 3. Reuse the native project entries (paths, ids, dependencies) from CMake's
#    own .slnx, minus CMake's ALL_BUILD/INSTALL/PACKAGE conveniences.
$cmakeSolution = Get-ChildItem -LiteralPath $nativeBuild -Filter '*.slnx' | Select-Object -First 1
if (-not $cmakeSolution) { throw "CMake did not generate a .slnx solution in $nativeBuild." }
$cmakeXml = [xml](Get-Content -LiteralPath $cmakeSolution.FullName -Raw)
$nativePrefix = (Get-RelativePath $output $nativeBuild).TrimEnd('/') + '/'
$skipped = @('ALL_BUILD.vcxproj', 'INSTALL.vcxproj', 'PACKAGE.vcxproj')
$nativeProjects = @($cmakeXml.SelectNodes('//Project') |
    Where-Object { $_.GetAttribute('Path') -like '*.vcxproj' -and $_.GetAttribute('Path') -notin $skipped })
$names = @($nativeProjects | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_.GetAttribute('Path')) })
if ('CrypticVideoGpuDecode' -notin $names -or 'CrypticVideoGpuDeploy' -notin $names) {
    throw "CMake solution $($cmakeSolution.FullName) lacks the CrypticVideoGpuDecode/CrypticVideoGpuDeploy projects."
}

# 4. Write the combined solution. Solution platform x64 maps the editor to its
#    Any CPU configuration, so it still builds into bin\<Config>\<TFM>\.
$doc = New-Object Xml.XmlDocument
$solutionNode = $doc.AppendChild($doc.CreateElement('Solution'))
$configurations = $solutionNode.AppendChild($doc.CreateElement('Configurations'))
foreach ($config in 'Debug', 'Release') {
    $configurations.AppendChild($doc.CreateElement('BuildType')).SetAttribute('Name', $config)
}
$configurations.AppendChild($doc.CreateElement('Platform')).SetAttribute('Name', 'x64')
$editor = $solutionNode.AppendChild($doc.CreateElement('Project'))
$editor.SetAttribute('Path', (Get-RelativePath $output $editorProject))
$editor.SetAttribute('DefaultStartup', 'true')
$editor.AppendChild($doc.CreateElement('BuildDependency')).SetAttribute(
    'Project', "${nativePrefix}CrypticVideoGpuDeploy.vcxproj")
$editor.AppendChild($doc.CreateElement('Platform')).SetAttribute('Project', 'Any CPU')
$folder = $solutionNode.AppendChild($doc.CreateElement('Folder'))
$folder.SetAttribute('Name', '/Native GPU/')
foreach ($source in $nativeProjects) {
    $project = $folder.AppendChild($doc.CreateElement('Project'))
    $project.SetAttribute('Path', $nativePrefix + $source.GetAttribute('Path'))
    foreach ($attribute in 'Type', 'Id') {
        if ($source.HasAttribute($attribute)) { $project.SetAttribute($attribute, $source.GetAttribute($attribute)) }
    }
    foreach ($dependency in @($source.SelectNodes('BuildDependency'))) {
        $project.AppendChild($doc.CreateElement('BuildDependency')).SetAttribute(
            'Project', $nativePrefix + $dependency.GetAttribute('Project'))
    }
}
$solution = Join-Path $output 'CrypticVideo.slnx'
$settings = New-Object Xml.XmlWriterSettings
$settings.Indent = $true
$settings.IndentChars = '  '
$settings.OmitXmlDeclaration = $true
$settings.Encoding = New-Object Text.UTF8Encoding $false
$writer = [Xml.XmlWriter]::Create($solution, $settings)
try { $doc.Save($writer) } finally { $writer.Dispose() }

Write-Host "Generated $solution"
Write-Host "  Projects: CrypticVideo, $($names -join ', ')"
Write-Host "  Build Debug|x64 or Release|x64; the native module deploys to bin\<Config>\$targetFramework\gpu-native\."
if ($Open) { Invoke-Item $solution }
