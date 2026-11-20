<#
.SYNOPSIS
  Builds the optional isolated VST3 audio worker (Windows x64).
.DESCRIPTION
  The main CrypticVideo app remains .NET 8 and needs no VST3 package/native
  DLLs to build. The worker uses .NET 9 / NAudio.Vst3 3.3.0 and runs in a
  separate process. Publish it to the editor's Vst3 folder when you want
  third-party audio effects. No CI/workflow/build hook is added.
.EXAMPLE
  .\scripts\Build-Vst3Worker.ps1 -TargetDirectory .\bin\Debug\net8.0
#>
[CmdletBinding()]
param(
    [string]$TargetDirectory = '',
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $root 'tools\Vst3Worker\CrypticVideo.Vst3Worker.csproj'
if ([string]::IsNullOrWhiteSpace($TargetDirectory)) {
    $TargetDirectory = Join-Path $root 'bin\Debug\net8.0'
}
$target = [IO.Path]::GetFullPath($TargetDirectory)
$out = Join-Path $target 'Vst3'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'Install the .NET 9 SDK first. The main editor remains .NET 8.'
}
if (-not $IsWindows -and $PSVersionTable.PSEdition -eq 'Core') {
    throw 'The VST3 worker targets Windows x64 only.'
}
New-Item -ItemType Directory -Path $out -Force | Out-Null
Write-Host "Publishing isolated VST3 worker to $out"
& dotnet publish $project -c $Configuration -r $Runtime --self-contained true -p:PublishSingleFile=false -o $out
if ($LASTEXITCODE -ne 0) { throw "Worker publish failed (exit code $LASTEXITCODE)" }
$exe = Join-Path $out 'CrypticVideo.Vst3Worker.exe'
if (-not (Test-Path -LiteralPath $exe)) {
    throw "Worker publish did not create $exe"
}
Write-Host 'VST3 worker is ready. Use the VST3 audio plug-ins section in Effects & Properties.'
Write-Host 'Plug-in binaries are never bundled into the CrypticVideo repository.'
