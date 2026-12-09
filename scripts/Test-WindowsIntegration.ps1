#requires -Version 7.2
<#
.SYNOPSIS
  Local Windows integration gate. No GitHub Actions or editor defaults changed.
.DESCRIPTION
  A new report directory is allocated per run. A clean checkout is required.
  Hardware checks are opt-in; skipped/manual checks never count as passed.
#>
[CmdletBinding()]
param(
    [string]$ReportRoot = '',
    [ValidateSet('short','standard','extended','overnight')][string]$Profile = 'standard',
    [switch]$Hardware,
    [switch]$RequireHardware,
    [string]$SubjectModel = '',
    [string]$SubjectVideo = ''
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or -not [Environment]::Is64BitProcess -or
    [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Run with x64 PowerShell 7.2+ on Windows.'
}
if ($RequireHardware) { $Hardware = $true }
if ([bool]$SubjectModel -ne [bool]$SubjectVideo) { throw 'Supply both SubjectModel and SubjectVideo.' }
if ($SubjectModel) {
    $SubjectModel = (Resolve-Path -LiteralPath $SubjectModel).Path
    $SubjectVideo = (Resolve-Path -LiteralPath $SubjectVideo).Path
}
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$git = (Get-Command git.exe -ErrorAction Stop).Source
$commit = (& $git -C $repo rev-parse HEAD | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[a-f0-9]{40}$') { throw 'Cannot resolve Git HEAD.' }
$dirty = & $git -C $repo status --porcelain --untracked-files=normal
if ($LASTEXITCODE -ne 0 -or $dirty) { throw 'Use a clean checkout so reports identify an exact revision.' }
if (-not $ReportRoot) { $ReportRoot = Join-Path ([IO.Path]::GetTempPath()) 'CrypticVideo-WindowsValidation' }
$root = Join-Path $ReportRoot ([DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $root -Force
$root = (Resolve-Path -LiteralPath $root).Path
$app = Join-Path $root 'app'
$checks = Join-Path $root 'checks'
$nativeBuild = Join-Path $root 'native-build'
$media = Join-Path $root 'media'
$null = New-Item -ItemType Directory -Path $media
$reportPath = Join-Path $root 'report.json'
$steps = [System.Collections.Generic.List[object]]::new()
$report = [ordered]@{
    schema = 1; commit = $commit; startedUtc = [DateTime]::UtcNow.ToString('o')
    finishedUtc = $null; complete = $false; status = 'Running'; profile = $Profile
    hardwareRequested = [bool]$Hardware; os = [Environment]::OSVersion.VersionString
    machine = $env:COMPUTERNAME; cpu = $env:PROCESSOR_IDENTIFIER
    powerShell = $PSVersionTable.PSVersion.ToString(); steps = $steps
    manualAcceptance = @(
        'GUI editing, project switching and save/reload', '120 minute mixed-media A/V drift and memory soak',
        'Physical GPU reset, device loss and recovery', 'HDR PQ/HLG monitoring, GPU scopes and Main10 export',
        'Third-party VST3 and audio endpoint disconnect/reconnect', 'WhisperX and intelligent media search model inference',
        'Cross-vendor GPU/driver parity and memory stability'
    ) | ForEach-Object { [ordered]@{ case = $_; status = 'NotRun' } }
}
function Save-Report {
    $temp = $reportPath + '.tmp'
    $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $temp -Encoding utf8
    [IO.File]::Move($temp, $reportPath, $true)
}
function Add-Step([string]$Name, [string]$Status, [string]$Detail) {
    $steps.Add([ordered]@{ name = $Name; status = $Status; detail = $Detail })
    Save-Report
    Write-Host "$Status $Name : $Detail"
}
# ArgumentList preserves paths containing whitespace. Stream to disk while the
# child runs; timeout kills the process tree (stress workers also use job objects).
function Invoke-Step {
    param([string]$Name, [string]$Exe, [string[]]$Arguments = @(),
          [int]$TimeoutSeconds = 900, [string[]]$Needs = @(), [string]$PassPattern = '')
    foreach ($dependency in $Needs) {
        if (-not ($steps | Where-Object { $_.name -eq $dependency -and $_.status -eq 'Passed' })) {
            Add-Step $Name 'Blocked' "Dependency $dependency did not pass."
            return
        }
    }
    $outPath = Join-Path $root "$Name.stdout.log"
    $errPath = Join-Path $root "$Name.stderr.log"
    $entry = [ordered]@{ name = $Name; status = 'Running'; executable = $Exe; arguments = $Arguments
        stdout = "$Name.stdout.log"; stderr = "$Name.stderr.log"; exitCode = $null
        durationSeconds = $null; detail = '' }
    $steps.Add($entry)
    Save-Report
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::new()
    $out = $null; $err = $null; $started = $false
    try {
        $process.StartInfo.FileName = $Exe
        $process.StartInfo.WorkingDirectory = $repo
        $process.StartInfo.UseShellExecute = $false
        $process.StartInfo.RedirectStandardOutput = $true
        $process.StartInfo.RedirectStandardError = $true
        $process.StartInfo.CreateNoWindow = $true
        foreach ($arg in $Arguments) { $process.StartInfo.ArgumentList.Add($arg) }
        $out = [IO.File]::Create($outPath); $err = [IO.File]::Create($errPath)
        $started = $process.Start()
        if (-not $started) { throw 'Process did not start.' }
        $tasks = [Threading.Tasks.Task[]]@(
            $process.StandardOutput.BaseStream.CopyToAsync($out),
            $process.StandardError.BaseStream.CopyToAsync($err)
        )
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $entry.status = 'TimedOut'
            throw "Exceeded $TimeoutSeconds seconds."
        }
        $entry.exitCode = $process.ExitCode
        if (-not [Threading.Tasks.Task]::WaitAll($tasks, 30000)) {
            throw 'Log streams did not close (possible surviving descendant).'
        }
        $out.Dispose(); $out = $null; $err.Dispose(); $err = $null
        if ($entry.exitCode -ne 0) { throw "Exit code $($entry.exitCode)." }
        if ($PassPattern -and -not (Select-String -LiteralPath $outPath -Pattern $PassPattern -Quiet)) {
            throw 'Expected completion marker missing.'
        }
        $entry.status = 'Passed'
    } catch {
        if ($entry.status -ne 'TimedOut') { $entry.status = 'Failed' }
        $entry.detail = $_.Exception.Message
    } finally {
        try {
            if ($started -and -not $process.HasExited) {
                $process.Kill($true)
                if (-not $process.WaitForExit(30000)) { throw 'Process did not terminate.' }
            }
        } catch {
            $entry.status = 'CleanupFailed'
            $entry.detail += ' Cleanup: ' + $_.Exception.Message
        }
        $process.Dispose()
        if ($out) { $out.Dispose() }
        if ($err) { $err.Dispose() }
        $entry.durationSeconds = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
        Save-Report
        Write-Host "$($entry.status) $Name $($entry.detail)"
    }
    if ($entry.status -in @('CleanupFailed','TimedOut') -or $entry.detail -like '*surviving descendant*') {
        throw "Aborting after uncertain process cleanup: $Name"
    }
}
function Run-Checks([string]$Name, [string[]]$Arguments = @(), [string[]]$Needs = @('managed-check-build'),
                    [int]$TimeoutSeconds = 900, [string]$PassPattern = '') {
    Invoke-Step -Name $Name -Exe (Join-Path $checks 'CrypticVideo.PlaybackEffectsChecks.exe') -Arguments $Arguments -Needs $Needs -TimeoutSeconds $TimeoutSeconds -PassPattern $PassPattern
}
$priorFfmpeg = $env:CRYPTICVIDEO_FFMPEG_DIR
try {
    Save-Report
    $dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
    $legacy = (Get-Command powershell.exe -ErrorAction Stop).Source
    Invoke-Step 'dotnet-info' $dotnet @('--info')
    Invoke-Step 'managed-app-build' $dotnet @('build',(Join-Path $repo 'CrypticVideo.csproj'),'-c','Release','--no-incremental','-o',$app,'-p:BundleFFmpeg=true') -TimeoutSeconds 3600
    Invoke-Step 'managed-check-build' $dotnet @('build',(Join-Path $repo 'tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj'),'-c','Release','--no-incremental','-o',$checks,'-p:BundleFFmpeg=false') -TimeoutSeconds 1800
    $ffdir = Join-Path $app 'ffmpeg'
    $ffmpeg = Join-Path $ffdir 'ffmpeg.exe'
    $ffprobe = Join-Path $ffdir 'ffprobe.exe'
    $env:CRYPTICVIDEO_FFMPEG_DIR = $ffdir
    Invoke-Step 'ffmpeg-version' $ffmpeg @('-version') -Needs @('managed-app-build')
    Invoke-Step 'ffprobe-version' $ffprobe @('-version') -Needs @('managed-app-build')
    Invoke-Step 'native-build' $legacy @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $PSScriptRoot 'Build-GpuDecoder.ps1'),'-TargetDirectory',$app,'-BuildDirectory',$nativeBuild,'-SmokeTest') -TimeoutSeconds 3600
    Invoke-Step 'shader-compile' (Join-Path $nativeBuild 'Release/CrypticVideo.ShaderCompileSmoke.exe') @((Join-Path $repo 'native/GpuDecoder')) -Needs @('native-build')
    Invoke-Step 'vst3-worker-build' $legacy @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $PSScriptRoot 'Build-Vst3Worker.ps1'),'-TargetDirectory',$app) -TimeoutSeconds 3600
    try {
        if (($steps | Where-Object { $_.name -eq 'native-build' -and $_.status -eq 'Passed' }) -and
            ($steps | Where-Object { $_.name -eq 'managed-check-build' -and $_.status -eq 'Passed' })) {
            Copy-Item -LiteralPath (Join-Path $app 'gpu-native') -Destination $checks -Recurse -Force
            Add-Step 'native-stage' 'Passed' 'Staged whole shared FFmpeg/native runtime beside test executable.'
        } else { Add-Step 'native-stage' 'Blocked' 'Native or managed build failed.' }
    } catch { Add-Step 'native-stage' 'Failed' $_.Exception.Message }
    Run-Checks 'managed-regression' -PassPattern 'checks: [1-9][0-9]*/[1-9][0-9]* passed\.'
    $rounds = @{short=10;standard=100;extended=500;overnight=2000}[$Profile]
    $stressTimeout = @{short=7200;standard=14400;extended=57600;overnight=216000}[$Profile]
    if ($Profile -eq 'standard') {
        Run-Checks 'managed-stress' @('--reliability-stress','142026',"$rounds",$root) -TimeoutSeconds $stressTimeout
    } else {
        Run-Checks 'managed-stress' @('--reliability-stress','142026',"$rounds",$root,'--profile',$Profile) -TimeoutSeconds $stressTimeout
    }
    $integrationRounds = if ($Profile -eq 'short') { 3 } elseif ($Profile -eq 'standard') { 20 } else { 100 }
    $integrationDeadline = if ($Profile -eq 'overnight') { 28800 } elseif ($Profile -eq 'extended') { 7200 } else { 1800 }
    $mediaNeeds = @('managed-check-build','ffmpeg-version','ffprobe-version')
    Run-Checks 'generated-integration' @('--reliability-integration','142027',"$integrationRounds",$root,'--integration-timeout',"$integrationDeadline") -Needs $mediaNeeds -TimeoutSeconds ($integrationDeadline+300)
    Invoke-Step 'benchmark-fixtures' $legacy @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $PSScriptRoot 'Generate-RenderBenchmarkMedia.ps1'),'-Output',$media,'-Ffmpeg',$ffmpeg) -Needs @('ffmpeg-version')
    $a = Join-Path $media 'phase0-a-1080p30.mp4'
    $b = Join-Path $media 'phase0-b-1080p30.mp4'
    $trim = Join-Path $media 'trim.mkv'
    $cuts = Join-Path $media 'cuts.mkv'
    Invoke-Step 'trim-fixture' $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i','testsrc2=size=320x180:rate=30000/1001','-t','5','-c:v','ffv1',$trim) -Needs @('ffmpeg-version')
    Invoke-Step 'scene-fixture' $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i','color=black:s=320x180:r=25:d=1','-f','lavfi','-i','color=white:s=320x180:r=25:d=1','-filter_complex','[0:v][1:v]concat=n=2:v=1:a=0[v]','-map','[v]','-c:v','ffv1',$cuts) -Needs @('ffmpeg-version')
    Run-Checks 'trim' @('--trim-smoke',$trim) -Needs ($mediaNeeds+@('trim-fixture')) -PassPattern 'PASS verified source PTS'
    Run-Checks 'scrub' @('--scrub-smoke',$a) -Needs ($mediaNeeds+@('benchmark-fixtures')) -PassPattern 'PASS real FFmpeg'
    Run-Checks 'cache-worker' @('--cache-worker-smoke',$a) -Needs ($mediaNeeds+@('benchmark-fixtures'))
    Run-Checks 'source-workflow' @('--source-workflow-smoke') -Needs $mediaNeeds -PassPattern 'PASS real source workflow'
    Run-Checks 'expanded-effects' @('--expanded-effects-smoke',$ffmpeg) -Needs $mediaNeeds -PassPattern 'PASS expanded video effect'
    Run-Checks 'scene-detection' @('--media-search-scene-smoke',$cuts) -Needs ($mediaNeeds+@('scene-fixture')) -PassPattern 'PASS FFmpeg scene detection'
    Run-Checks 'audio-streaming' @('--audio-stream-integration') -Needs $mediaNeeds -PassPattern 'PASS persistent audio integration' -TimeoutSeconds 1800
    Run-Checks 'vst3-routing' @('--vst3-stream-smoke') -Needs $mediaNeeds -PassPattern 'PASS streaming VST3'
    if ($SubjectModel) {
        Run-Checks 'subject-inference' @('--subject-model-smoke',$SubjectModel,$SubjectVideo) -Needs $mediaNeeds -PassPattern 'PASS local model validation'
    } else { Add-Step 'subject-inference' 'NotRun' 'Provide a trusted ONNX model and subject video.' }
    if ($Hardware) {
        $gpuNeeds = @('native-stage','benchmark-fixtures')
        Invoke-Step 'gpu-decode' (Join-Path $app 'gpu-native/CrypticVideo.GpuDecodeSmoke.exe') @($a) -Needs $gpuNeeds -PassPattern 'GPU-native decoder smoke test PASSED'
        Invoke-Step 'gpu-composite' (Join-Path $app 'gpu-native/CrypticVideo.GpuCompositeSmoke.exe') @($a,$b) -Needs $gpuNeeds -PassPattern 'GPU compositor shaders and fixed output pool PASSED'
        Run-Checks 'gpu-fidelity' @('--fidelity-matrix',$a,$b,(Join-Path $root 'fidelity')) -Needs ($mediaNeeds+$gpuNeeds) -TimeoutSeconds 1800
        Run-Checks 'native-export' @('--native-export-smoke',$a) -Needs ($mediaNeeds+$gpuNeeds) -PassPattern 'PASS native GPU export hardware acceptance' -TimeoutSeconds 1800
        Run-Checks 'audio-device' @('--audio-device-smoke') -Needs $mediaNeeds -PassPattern 'PASS persistent audio integration'
    } else {
        foreach ($name in @('gpu-decode','gpu-composite','gpu-fidelity','native-export','audio-device')) {
            Add-Step $name 'NotRun' 'Hardware suite not requested.'
        }
    }
    $endCommit = (& $git -C $repo rev-parse HEAD | Out-String).Trim()
    $endDirty = & $git -C $repo status --porcelain --untracked-files=normal
    if ($LASTEXITCODE -ne 0 -or $endCommit -ne $commit -or $endDirty) {
        Add-Step 'source-integrity' 'Failed' 'Source revision or checkout cleanliness changed during validation.'
    } else { Add-Step 'source-integrity' 'Passed' 'Source checkout still clean at recorded commit.' }
    $report.complete = $true
    if ($steps | Where-Object { $_.status -in @('Failed','Blocked','TimedOut','CleanupFailed','Running') }) {
        $report.status = 'Failed'
    } elseif ($RequireHardware -and ($steps | Where-Object { $_.name -in @('gpu-decode','gpu-composite','gpu-fidelity','native-export','audio-device') -and $_.status -ne 'Passed' })) {
        $report.status = 'Failed'
    } else {
        # The human acceptance matrix is never certified by an automated run.
        $report.status = 'AutomatedChecksPassedManualAcceptanceOutstanding'
    }
} catch {
    Add-Step 'runner' 'Failed' $_.Exception.Message
    $report.status = 'Incomplete'
} finally {
    $env:CRYPTICVIDEO_FFMPEG_DIR = $priorFfmpeg
    $report.finishedUtc = [DateTime]::UtcNow.ToString('o')
    Save-Report
    Write-Host "Validation report: $reportPath"
}
if (-not $report.complete -or $report.status -ne 'AutomatedChecksPassedManualAcceptanceOutstanding') { exit 1 }
exit 0
