#requires -Version 5.1
<#
.SYNOPSIS
Compare two CrypticVideo Phase 0 benchmark JSON exports.

.DESCRIPTION
Refuses comparisons with different source fingerprints, timeline position,
frame counts, frame-rate or internal resolution. Changing the backend is
allowed. Different FFmpeg binaries / generated preview graphs are reported
as caveats, never silently considered identical.
#>
param(
    [Parameter(Mandatory = $true)][string]$Baseline,
    [Parameter(Mandatory = $true)][string]$Candidate
)
$ErrorActionPreference = 'Stop'
$original = Get-Content -Path $Baseline -Raw | ConvertFrom-Json
$next = Get-Content -Path $Candidate -Raw | ConvertFrom-Json

if ($original.SchemaVersion -ne 1 -or $next.SchemaVersion -ne 1) {
    throw 'Expected two Phase 0 benchmark JSON schema version 1 reports.'
}
if (@($original.Runs).Count -lt 1 -or @($next.Runs).Count -lt 1) {
    throw 'Both reports must contain completed benchmark runs.'
}

$keys = @(
    'InputFingerprintSha256',
    'SourceFramesPerSecond'
)
foreach ($key in $keys) {
    if ($original.$key -ne $next.$key) {
        throw "Cannot compare: $key differs. Rebuild or relink the same input media."
    }
}
foreach ($key in @('FrameCount','PositionSeconds','Width','Height')) {
    if ($original.Settings.$key -ne $next.Settings.$key) {
        throw "Cannot compare: benchmark setting $key differs."
    }
}

Write-Host ''
Write-Host 'CrypticVideo Phase 0 benchmark comparison'
Write-Host "Same media fingerprint: $($original.InputFingerprintSha256.Substring(0,16))"
Write-Host "Baseline backend: $($original.Settings.DecoderBackend)"
Write-Host "Candidate backend: $($next.Settings.DecoderBackend)"
Write-Host "Frames per run: $($original.Settings.FrameCount)"
Write-Host ''

if ($original.PreviewGraphSha256 -ne $next.PreviewGraphSha256) {
    Write-Warning 'Preview filter graphs differ. Compare effect/render-graph configuration first.'
}
if ($original.FfmpegSha256 -ne $next.FfmpegSha256) {
    Write-Warning 'FFmpeg binaries differ. Throughput changes may reflect different codec builds.'
}
if ($original.LogicalProcessors -ne $next.LogicalProcessors -or
    $original.OsVersion -ne $next.OsVersion) {
    Write-Warning 'Host environment differs. CPU/OS changes can skew results.'
}

function Delta([double]$baseline,[double]$candidate) {
    if ($baseline -eq 0) { return 'N/A' }
    return ('{0:+0.0;-0.0;0.0}%' -f (($candidate-$baseline) * 100.0/$baseline))
}
function Average([object[]]$items,[string]$field) {
    return ($items | Measure-Object -Property $field -Average).Average
}

$metrics = @(
    [pscustomobject]@{
        Metric='Median preview FPS'
        Baseline=[double]$original.MedianFramesPerSecond
        Candidate=[double]$next.MedianFramesPerSecond
        Unit='fps'
    },
    [pscustomobject]@{
        Metric='Median first-frame latency'
        Baseline=[double]$original.MedianFirstFrameMs
        Candidate=[double]$next.MedianFirstFrameMs
        Unit='ms'
    },
    [pscustomobject]@{
        Metric='Read p95 (across runs)'
        Baseline=[double]$original.P95FrameReadMs
        Candidate=[double]$next.P95FrameReadMs
        Unit='ms'
    },
    [pscustomobject]@{
        Metric='Mean FFmpeg CPU seconds/run'
        Baseline=[double](Average $original.Runs 'FfmpegCpuSeconds')
        Candidate=[double](Average $next.Runs 'FfmpegCpuSeconds')
        Unit='s'
    },
    [pscustomobject]@{
        Metric='Mean peak FFmpeg RAM/run'
        Baseline=[double](Average $original.Runs 'FfmpegPeakWorkingSetBytes')/1MB
        Candidate=[double](Average $next.Runs 'FfmpegPeakWorkingSetBytes')/1MB
        Unit='MiB'
    }
)
$metrics | ForEach-Object {
    [pscustomobject]@{
        Metric = $_.Metric
        Baseline = ('{0:0.00} {1}' -f $_.Baseline,$_.Unit)
        Candidate = ('{0:0.00} {1}' -f $_.Candidate,$_.Unit)
        Change = (Delta $_.Baseline $_.Candidate)
    }
} | Format-Table -AutoSize
Write-Host 'Higher FPS is better; lower latency, CPU and memory are better.'
Write-Host 'GPU kernel execution remains unmeasured until native D3D11 timestamp queries exist.'
