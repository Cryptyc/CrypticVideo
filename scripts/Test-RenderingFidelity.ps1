#requires -Version 5.1
<#
.SYNOPSIS
    Manually audit native GPU/FFmpeg parity across repeatable visual scenes.
.DESCRIPTION
    Uses the existing Phase 0 1080p sources and opt-in headless parity
    matrix. No CI, automation, editor project mutation or new dependencies.
    Rebuild the optional GPU module after this PR (compositor ABI 7).
.EXAMPLE
    .\scripts\Test-RenderingFidelity.ps1
.EXAMPLE
    .\scripts\Test-RenderingFidelity.ps1 -MediaDirectory C:\Bench -Output C:\Bench\Parity
#>
[CmdletBinding()]
param(
    [string] $MediaDirectory = (Join-Path $PSScriptRoot '..\benchmark-media'),
    [string] $Output = (Join-Path $PSScriptRoot '..\fidelity-reports'),
    [switch] $GenerateMedia
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if ($GenerateMedia) {
    & (Join-Path $PSScriptRoot 'Generate-RenderBenchmarkMedia.ps1') -Output $MediaDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Benchmark media generation failed.' }
}
$a = Join-Path $MediaDirectory 'phase0-a-1080p30.mp4'
$b = Join-Path $MediaDirectory 'phase0-b-1080p30.mp4'
if (-not (Test-Path -LiteralPath $a -PathType Leaf) -or
    -not (Test-Path -LiteralPath $b -PathType Leaf)) {
    throw 'Missing phase0-a/b-1080p30.mp4. Run with -GenerateMedia.'
}

New-Item -ItemType Directory -Path $Output -Force | Out-Null
$Output = (Resolve-Path $Output).Path
Write-Host 'Running 8 repeatable 960x540 SDR production/preview/GPU pixel comparisons...'
& dotnet run -c Debug --project (Join-Path $repo 'tests\PlaybackEffectsChecks\PlaybackEffectsChecks.csproj') -- --fidelity-matrix $a $b $Output
if ($LASTEXITCODE -ne 0) {
    throw "One or more fidelity scenarios failed. Inspect per-scenario JSON in $Output."
}
Write-Host "All fidelity scenarios passed; reports: $Output" -ForegroundColor Green
