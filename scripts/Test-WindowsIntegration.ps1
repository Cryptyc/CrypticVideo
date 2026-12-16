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
    [switch]$NativeExportMatrix,
    [switch]$NativeExportAv1,
    [ValidateRange(60,7200)][int]$NativeExportSyncSeconds = 600,
    [ValidateSet('nvenc','qsv','amf')][string]$ExpectedNativeEncoder,
    [string]$SubjectModel = '',
    [string]$SubjectVideo = ''
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Keep native exit codes explicit even when the caller enables this preference.
$PSNativeCommandUseErrorActionPreference = $false
if (-not $IsWindows -or -not [Environment]::Is64BitProcess -or
    [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Run with x64 PowerShell 7.2+ on Windows.'
}
if ($RequireHardware -or $NativeExportMatrix -or $NativeExportAv1) { $Hardware = $true }
if ([bool]$SubjectModel -ne [bool]$SubjectVideo) { throw 'Supply both SubjectModel and SubjectVideo.' }
if ($SubjectModel) {
    $SubjectModel = (Resolve-Path -LiteralPath $SubjectModel).Path
    $SubjectVideo = (Resolve-Path -LiteralPath $SubjectVideo).Path
}
$checkout = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$repo = $checkout
$git = (Get-Command git.exe -ErrorAction Stop).Source
$commit = (& $git -C $repo rev-parse HEAD | Out-String).Trim()
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[a-f0-9]{40}$') { throw 'Cannot resolve Git HEAD.' }
$dirty = & $git -C $repo status --porcelain --untracked-files=normal
if ($LASTEXITCODE -ne 0 -or $dirty) { throw 'Use a clean checkout so reports identify an exact revision.' }
if (-not $ReportRoot) { $ReportRoot = Join-Path ([IO.Path]::GetTempPath()) 'CrypticVideo-WindowsValidation' }
$ReportRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReportRoot)
$repoPrefix = $repo.TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar
if ($ReportRoot.TrimEnd('\','/').Equals($repo, [StringComparison]::OrdinalIgnoreCase) -or
    $ReportRoot.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'ReportRoot must be outside the source checkout.'
}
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
    hardwareRequested = [bool]$Hardware; hardwareRequired = [bool]$RequireHardware; os = [Environment]::OSVersion.VersionString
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
# A suspended process is assigned to a kill-on-close Windows job before
# execution. The native helper records and verifies active descendant counts.
function Invoke-Step {
    param([string]$Name, [string]$Exe, [string[]]$Arguments = @(),
          [int]$TimeoutSeconds = 900, [string[]]$Needs = @(), [string]$PassPattern = '',
          [string]$SkipPattern = '')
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
        durationSeconds = $null; remainingJobProcesses = $null; detail = '' }
    $steps.Add($entry)
    Save-Report
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try {
        $result = [CrypticVideoValidation.WindowsStep]::Run($Exe, $Arguments, $repo, $outPath, $errPath, $TimeoutSeconds)
        $entry.exitCode = $result.ExitCode
        $entry.remainingJobProcesses = $result.Remaining
        $entry.status = $result.Status
        $entry.detail = $result.Detail
        if ($entry.status -eq 'Passed') {
            if ($PassPattern -and -not (Select-String -LiteralPath $outPath -Pattern $PassPattern -Quiet)) {
                $entry.status = 'Failed'
                $entry.detail = 'Expected completion marker missing.'
            } elseif ($SkipPattern -and (Select-String -LiteralPath $outPath -Pattern $SkipPattern -Quiet)) {
                $entry.status = 'IncompleteCoverage'
                $entry.detail = 'One or more conditional hardware cases were skipped; see stdout.'
            }
        }
    } catch {
        # The containment helper normally returns a verified result even on
        # launch/timeout errors. Unexpected exceptions must fail closed.
        $entry.status = 'CleanupFailed'
        $entry.detail = $_.Exception.Message
    } finally {
        $entry.durationSeconds = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
        Save-Report
        Write-Host "$($entry.status) $Name $($entry.detail)"
    }
    if ($entry.status -in @('CleanupFailed','TimedOut','LogLimitExceeded','LeakedProcesses')) {
        throw "Aborting after containment or resource failure: $Name"
    }
}
function Confirm-StressReport([string]$Name, [string]$Folder, [int]$Seed, [int]$Rounds, [string[]]$Expected) {
    if (-not ($steps | Where-Object { $_.name -eq $Name -and $_.status -eq 'Passed' })) { return }
    try {
        $reports = @(Get-ChildItem -LiteralPath $Folder -Filter report.json -File -Recurse |
            Where-Object { $_.Directory.Parent.FullName -eq $Folder })
        if ($reports.Count -ne 1) { throw 'Expected one top-level stress report.' }
        $data = Get-Content -LiteralPath $reports[0].FullName -Raw | ConvertFrom-Json
        if ($data.Complete -ne $true -or $data.Passed -ne $true -or
            $data.Seed -ne $Seed -or $data.Rounds -ne $Rounds) { throw 'Stress report identity or outcome mismatch.' }
        $rows = @($data.Results)
        if ($rows.Count -ne $Expected.Count -or
            (Compare-Object -ReferenceObject @($Expected | Sort-Object) -DifferenceObject @($rows.Scenario | Sort-Object))) {
            throw 'Stress report scenario coverage mismatch.'
        }
        foreach ($row in $rows) {
            $count = if ($row.Scenario -in @('runner-lifetime','runner-regression')) { 1 }
                elseif ($row.Scenario -eq 'deep-history') { [Math]::Max(120,$Rounds) } else { $Rounds }
            if ($row.Status -ne 'passed' -or $row.ExitCode -ne 0 -or $null -eq $row.RemainingJobProcesses -or
                $row.RemainingJobProcesses -ne 0 -or $row.RequestedRounds -ne $Rounds -or $row.CompletedRounds -ne $count) {
                throw "Invalid completion evidence: $($row.Scenario)"
            }
        }
        Add-Step "$Name-evidence" 'Passed' 'Verified complete scenario receipts and zero remaining job processes.'
    } catch { Add-Step "$Name-evidence" 'Failed' $_.Exception.Message }
}
function Run-Checks([string]$Name, [string[]]$Arguments = @(), [string[]]$Needs = @('managed-check-build'),
                    [int]$TimeoutSeconds = 900, [string]$PassPattern = '') {
    Invoke-Step -Name $Name -Exe (Join-Path $checks 'CrypticVideo.PlaybackEffectsChecks.exe') -Arguments $Arguments -Needs $Needs -TimeoutSeconds $TimeoutSeconds -PassPattern $PassPattern
}
$priorFfmpeg = $env:CRYPTICVIDEO_FFMPEG_DIR
$priorMsbuild = $env:MSBUILDDISABLENODEREUSE
$priorBuildServer = $env:DOTNET_CLI_USE_MSBUILD_SERVER
$priorSharedCompilation = $env:UseSharedCompilation
try {
    Save-Report
    Add-Type -TypeDefinition (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'WindowsValidationProcess.cs.txt') -Raw)
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
    $env:UseSharedCompilation = 'false'
    $self = [Environment]::ProcessPath
    $probe = Join-Path $PSScriptRoot 'Test-WindowsValidationProcess.ps1'
    Invoke-Step 'containment-self-test' $self @('-NoProfile','-File',$probe,'-Scratch',$root) -PassPattern '^PASS containment self-test$'
    if (-not ($steps | Where-Object { $_.name -eq 'containment-self-test' -and $_.status -eq 'Passed' })) {
        throw 'Containment self-test failed.'
    }
    # Build only the recorded commit, never untracked/ignored generated
    # source, stale obj files, extracted SDK headers or concurrent builds.
    $archive = Join-Path $root 'source.zip'
    Invoke-Step 'source-archive' $git @('-C',$checkout,'archive','--format=zip',("--output=" + $archive),$commit)
    if (-not ($steps | Where-Object { $_.name -eq 'source-archive' -and $_.status -eq 'Passed' })) {
        throw 'Unable to archive exact source revision.'
    }
    $snapshot = Join-Path $root 'source'
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $snapshot)
    $repo = $snapshot
    $sourceScripts = Join-Path $repo 'scripts'
    # Copy only immutable archive candidates. Both production installers
    # verify the pinned SHA-256 before fresh extraction in the snapshot.
    foreach ($relative in @('obj\ffmpeg-cache\ffmpeg-9.0.2-full_build.zip',
                            'obj\ffmpeg-gpu-native-cache\ffmpeg-9.0.2-full_build-shared.zip')) {
        $cached = Join-Path $checkout $relative
        if (Test-Path -LiteralPath $cached -PathType Leaf) {
            $dest = Join-Path $repo $relative
            $null = New-Item -ItemType Directory -Path (Split-Path -Parent $dest) -Force
            Copy-Item -LiteralPath $cached -Destination $dest
        }
    }
    Add-Step 'source-isolation' 'Passed' 'Extracted exact tracked revision; no existing intermediate outputs or extracted SDK reused.'
    $dotnet = (Get-Command dotnet.exe -ErrorAction Stop).Source
    $legacy = (Get-Command powershell.exe -ErrorAction Stop).Source
    Invoke-Step 'dotnet-info' $dotnet @('--info')
    Invoke-Step 'managed-app-build' $dotnet @('build',(Join-Path $repo 'CrypticVideo.csproj'),'-c','Release','--no-incremental','--disable-build-servers','-p:UseSharedCompilation=false','-o',$app,'-p:BundleFFmpeg=true') -TimeoutSeconds 3600
    Invoke-Step 'managed-check-build' $dotnet @('build',(Join-Path $repo 'tests/PlaybackEffectsChecks/PlaybackEffectsChecks.csproj'),'-c','Release','--no-incremental','--disable-build-servers','-p:UseSharedCompilation=false','-o',$checks,'-p:BundleFFmpeg=false') -TimeoutSeconds 1800
    $ffdir = Join-Path $app 'ffmpeg'
    $ffmpeg = Join-Path $ffdir 'ffmpeg.exe'
    $ffprobe = Join-Path $ffdir 'ffprobe.exe'
    $env:CRYPTICVIDEO_FFMPEG_DIR = $ffdir
    Invoke-Step 'ffmpeg-version' $ffmpeg @('-version') -Needs @('managed-app-build') -PassPattern '^ffmpeg version 9\.0\.2(?:[-\s]|$)'
    Invoke-Step 'ffprobe-version' $ffprobe @('-version') -Needs @('managed-app-build') -PassPattern '^ffprobe version 9\.0\.2(?:[-\s]|$)'
    Invoke-Step 'native-build' $legacy @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $sourceScripts 'Build-GpuDecoder.ps1'),'-TargetDirectory',$app,'-BuildDirectory',$nativeBuild,'-SmokeTest') -TimeoutSeconds 3600
    Invoke-Step 'shader-compile' (Join-Path $nativeBuild 'Release/CrypticVideo.ShaderCompileSmoke.exe') @((Join-Path $repo 'native/GpuDecoder')) -Needs @('native-build')
    Invoke-Step 'optical-flow-warp' (Join-Path $nativeBuild 'Release/CrypticVideo.OpticalFlowSmoke.exe') @() -Needs @('native-build','shader-compile') -PassPattern '^PASS optical flow'
    Invoke-Step 'vst3-worker-build' $legacy @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $sourceScripts 'Build-Vst3Worker.ps1'),'-TargetDirectory',$app) -TimeoutSeconds 3600
    try {
        if (($steps | Where-Object { $_.name -eq 'native-build' -and $_.status -eq 'Passed' }) -and
            ($steps | Where-Object { $_.name -eq 'managed-check-build' -and $_.status -eq 'Passed' })) {
            Copy-Item -LiteralPath (Join-Path $app 'gpu-native') -Destination $checks -Recurse -Force
            Add-Step 'native-stage' 'Passed' 'Staged whole shared FFmpeg/native runtime beside test executable.'
        } else { Add-Step 'native-stage' 'Blocked' 'Native or managed build failed.' }
    } catch { Add-Step 'native-stage' 'Failed' $_.Exception.Message }
    Run-Checks 'managed-regression' -PassPattern '^Playback/GPU-first/inspector/interchange/voiceover checks: ([1-9][0-9]*)/\1 passed\.$'
    $stressRoot = Join-Path $root 'managed-stress-reports'
    $integrationRoot = Join-Path $root 'integration-reports'
    $null = New-Item -ItemType Directory -Path $stressRoot,$integrationRoot
    $rounds = @{short=10;standard=100;extended=500;overnight=2000}[$Profile]
    $stressTimeout = @{short=7200;standard=14400;extended=57600;overnight=216000}[$Profile]
    if ($Profile -eq 'standard') {
        Run-Checks 'managed-stress' @('--reliability-stress','142026',"$rounds",$stressRoot) -TimeoutSeconds $stressTimeout
    } else {
        Run-Checks 'managed-stress' @('--reliability-stress','142026',"$rounds",$stressRoot,'--profile',$Profile) -TimeoutSeconds $stressTimeout
    }
    Confirm-StressReport 'managed-stress' $stressRoot 142026 $rounds @('resources','audio-admission','editing-persistence','scrub-generations','large-timeline-cache','gpu-admission','helper-faults','runner-lifetime','deep-history','cache-cycles','runner-regression','mask-cycles')
    $integrationRounds = if ($Profile -eq 'short') { 3 } elseif ($Profile -eq 'standard') { 20 } else { 100 }
    $integrationDeadline = if ($Profile -eq 'overnight') { 28800 } elseif ($Profile -eq 'extended') { 7200 } else { 1800 }
    $mediaNeeds = @('managed-check-build','ffmpeg-version','ffprobe-version')
    Run-Checks 'generated-integration' @('--reliability-integration','142027',"$integrationRounds",$integrationRoot,'--integration-timeout',"$integrationDeadline") -Needs $mediaNeeds -TimeoutSeconds ($integrationDeadline+300)
    Confirm-StressReport 'generated-integration' $integrationRoot 142027 $integrationRounds @('integration')
    Invoke-Step 'benchmark-fixtures' $legacy @('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $sourceScripts 'Generate-RenderBenchmarkMedia.ps1'),'-Output',$media,'-Ffmpeg',$ffmpeg) -Needs @('ffmpeg-version')
    $a = Join-Path $media 'phase0-a-1080p30.mp4'
    $b = Join-Path $media 'phase0-b-1080p30.mp4'
    $trim = Join-Path $media 'trim.mkv'
    $cuts = Join-Path $media 'cuts.mkv'
    Invoke-Step 'trim-fixture' $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i','testsrc2=size=320x180:rate=30000/1001','-t','5','-c:v','ffv1',$trim) -Needs @('ffmpeg-version')
    Invoke-Step 'scene-fixture' $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i','color=black:s=320x180:r=25:d=1','-f','lavfi','-i','color=white:s=320x180:r=25:d=1','-filter_complex','[0:v][1:v]concat=n=2:v=1:a=0[v]','-map','[v]','-c:v','ffv1',$cuts) -Needs @('ffmpeg-version')
    Run-Checks 'trim' @('--trim-smoke',$trim) -Needs ($mediaNeeds+@('trim-fixture')) -PassPattern 'PASS verified source PTS'
    Run-Checks 'scrub' @('--scrub-smoke',$a) -Needs ($mediaNeeds+@('benchmark-fixtures')) -PassPattern 'PASS real FFmpeg'
    Run-Checks 'cache-worker' @('--cache-worker-smoke',$a) -Needs ($mediaNeeds+@('benchmark-fixtures')) -PassPattern '^PASS real FFV1 cache worker:'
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
        Invoke-Step 'optical-flow-hardware-benchmark' (Join-Path $nativeBuild 'Release/CrypticVideo.OpticalFlowSmoke.exe') @('--benchmark') -Needs @('native-build','shader-compile','optical-flow-warp') -TimeoutSeconds 600 -PassPattern '^PASS optical flow hardware benchmark'
        # Dedicated tagged SDR fixture avoids undefined colour metadata and
        # makes the no-fallback export check exercise an eligible source.
        $exportFixture = Join-Path $media 'native-export-rec709.mp4'
        Invoke-Step 'native-export-fixture' $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i','testsrc2=size=1920x1080:rate=30','-f','lavfi','-i','sine=frequency=440:sample_rate=48000','-t','4','-map','0:v:0','-map','1:a:0','-vf','setparams=range=limited:color_primaries=bt709:color_trc=bt709:colorspace=bt709','-c:v','libx264','-preset','veryfast','-pix_fmt','yuv420p','-color_range','tv','-colorspace','bt709','-color_trc','bt709','-color_primaries','bt709','-c:a','aac','-movflags','+write_colr',$exportFixture) -Needs @('ffmpeg-version')
        $vfrFixture=Join-Path $media 'optical-flow-vfr.mp4'
        Invoke-Step 'optical-flow-vfr-fixture' $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i','testsrc2=size=320x180:rate=30:duration=1.2','-vf','select=not(eq(mod(n\,3)\,2)),setparams=range=limited:color_primaries=bt709:color_trc=bt709:colorspace=bt709','-fps_mode','vfr','-c:v','libx264','-pix_fmt','yuv420p','-color_range','tv','-colorspace','bt709','-color_trc','bt709','-color_primaries','bt709','-movflags','+write_colr',$vfrFixture) -Needs @('ffmpeg-version')
        Invoke-Step 'gpu-decode' (Join-Path $app 'gpu-native/CrypticVideo.GpuDecodeSmoke.exe') @($a) -Needs $gpuNeeds -PassPattern 'GPU-native decoder smoke test PASSED'
        # Hardware qualification must exercise actual cache hits, not just
        # pass the cold renderer when optional allocation is denied.
        $previousCacheTestMode = $env:CV_GPU_CACHE_TEST_MODE
        try {
            $env:CV_GPU_CACHE_TEST_MODE = 'required'
            Invoke-Step 'gpu-composite' (Join-Path $app 'gpu-native/CrypticVideo.GpuCompositeSmoke.exe') @($a,$b,$exportFixture,$vfrFixture) -Needs ($gpuNeeds+@('native-export-fixture','optical-flow-vfr-fixture')) -PassPattern 'GPU compositor shaders and fixed output pool PASSED' -SkipPattern 'SKIPPED'
        } finally {
            $env:CV_GPU_CACHE_TEST_MODE = $previousCacheTestMode
        }
        $fidelity = Join-Path $root 'fidelity'
        Run-Checks 'gpu-fidelity' @('--fidelity-matrix',$a,$b,$fidelity) -Needs ($mediaNeeds+$gpuNeeds) -TimeoutSeconds 1800
        if ($steps | Where-Object { $_.name -eq 'gpu-fidelity' -and $_.status -eq 'Passed' }) {
            try {
                $expected = @('baseline','transform-keyframes','basic-colour','stacked-colour','opacity-overlay','wipe-fade','tracked-mask','spatial-blur')
                $reports = @(Get-ChildItem -LiteralPath $fidelity -File -Filter 'parity-*.json')
                if ($reports.Count -ne $expected.Count) { throw 'Incomplete fidelity report set.' }
                $hash = (Get-FileHash -LiteralPath $ffmpeg -Algorithm SHA256).Hash
                foreach ($scene in $expected) {
                    $data = Get-Content -LiteralPath (Join-Path $fidelity "parity-$scene.json") -Raw | ConvertFrom-Json
                    if ($data.Status -ne 'Passed' -or -not $data.SoftwarePassed -or
                        -not $data.NativeAttempted -or -not $data.NativeCompared -or -not $data.NativePassed -or
                        $data.FfmpegSha256 -ne $hash -or $data.RequestedFrames -ne 5 -or @($data.Frames).Count -ne 5) {
                        throw "Incomplete GPU/FFmpeg evidence: $scene"
                    }
                    if (@($data.Frames.Frame | Sort-Object -Unique).Count -ne 5) { throw "Duplicate frame IDs: $scene" }
                    foreach ($frame in $data.Frames) {
                        if ($frame.SoftwareVsExport.Passed -ne $true -or $null -eq $frame.NativeVsExport -or
                            $frame.NativeVsExport.Passed -ne $true) { throw "Missing native pixel parity: $scene" }
                    }
                }
                Add-Step 'gpu-fidelity-evidence' 'Passed' 'All eight scenes contain five unique software/native parity frames using the pinned FFmpeg binary.'
            } catch { Add-Step 'gpu-fidelity-evidence' 'Failed' $_.Exception.Message }
        }
        $previousNativeBackend = $env:CRYPTICVIDEO_NATIVE_EXPORT_EXPECT_BACKEND
        try {
            if ($ExpectedNativeEncoder) { $env:CRYPTICVIDEO_NATIVE_EXPORT_EXPECT_BACKEND = $ExpectedNativeEncoder }
            Run-Checks 'native-export' @('--native-export-smoke',$exportFixture) -Needs ($mediaNeeds+$gpuNeeds+@('native-export-fixture')) -PassPattern 'PASS native GPU export hardware acceptance' -TimeoutSeconds 1800
            if ($NativeExportAv1) {
                Run-Checks 'native-export-av1' @('--native-export-smoke',$exportFixture,'--av1') -Needs ($mediaNeeds+$gpuNeeds+@('native-export-fixture')) -PassPattern 'PASS native GPU export hardware acceptance' -TimeoutSeconds 1800
            }
            if ($NativeExportMatrix) {
                # Same-clock portrait source and a genuine mixed-aspect PNG.
                # Use broad colour fields so geometry, not codec edge noise,
                # dominates the independent delivery proof.
                $mixed = Join-Path $media 'native-export-mixed-portrait.mp4'
                $mixedPng = Join-Path $media 'native-export-mixed-square.png'
                Invoke-Step 'native-export-mixed-fixture' $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i',"color=c=red:size=1080x1920:rate=30,drawbox=x=0:y=0:w=iw:h=ih/2:color=blue:t=fill",'-t','4','-an','-c:v','libx264','-pix_fmt','yuv420p','-color_range','tv','-colorspace','bt709','-color_trc','bt709','-color_primaries','bt709',$mixed) -Needs @('ffmpeg-version')
                Invoke-Step 'native-export-png-fixture' $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i','color=c=green:size=512x512','-frames:v','1','-c:v','png','-threads:v','1',$mixedPng) -Needs @('ffmpeg-version')
                Run-Checks 'native-export-mixed' @('--native-export-p1','geometry',$exportFixture,$mixed,$mixedPng) -Needs ($mediaNeeds+$gpuNeeds+@('native-export-fixture','native-export-mixed-fixture','native-export-png-fixture')) -PassPattern 'PASS native GPU export P1 acceptance' -TimeoutSeconds 3600
                $cases = @(
                    @{ name='portrait'; size='1080x1920'; rate='30000/1001'; seconds='4'; transfer='bt709'; encoder='libx264'; pix='yuv420p'; primaries='bt709'; matrix='bt709' },
                    @{ name='square'; size='1080x1080'; rate='25'; seconds='4'; transfer='bt709'; encoder='libx264'; pix='yuv420p'; primaries='bt709'; matrix='bt709' },
                    @{ name='4k60'; size='3840x2160'; rate='60000/1001'; seconds='16'; transfer='bt709'; encoder='libx264'; pix='yuv420p'; primaries='bt709'; matrix='bt709' },
                    @{ name='pq'; size='1920x1080'; rate='30'; seconds='4'; transfer='smpte2084'; encoder='libx265'; pix='yuv420p10le'; primaries='bt2020'; matrix='bt2020nc' },
                    @{ name='hlg'; size='1920x1080'; rate='30'; seconds='4'; transfer='arib-std-b67'; encoder='libx265'; pix='yuv420p10le'; primaries='bt2020'; matrix='bt2020nc' }
                )
                foreach ($case in $cases) {
                    $path = Join-Path $media ("native-export-" + $case.name + ".mp4")
                    $fixtureStep = "native-export-fixture-" + $case.name
                    $filter = "setparams=range=limited:color_primaries=$($case.primaries):color_trc=$($case.transfer):colorspace=$($case.matrix)"
                    $encoderArgs = @()
                    if ($case.encoder -eq 'libx265') {
                        # Convert a real Rec.709 source into the HDR working
                        # signal; do not simply relabel SDR test bars. Chroma
                        # siting is part of the strict native input contract.
                        $location = if ($case.name -eq 'hlg') { 'topleft' } else { 'left' }
                        $zLocation = $location
                        $locationCode = if ($case.name -eq 'hlg') { '2' } else { '0' }
                        $filter = "zscale=pin=bt709:tin=bt709:min=bt709:rin=limited:p=bt2020:t=$($case.transfer):m=bt2020nc:r=limited:npl=203:chromal=$zLocation,format=yuv420p10le,$filter"
                        $encoderArgs = @('-x265-params',"pools=2:frame-threads=1:chromaloc=$locationCode",'-chroma_sample_location',$location)
                    }
                    $fixtureArgs = @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i',"testsrc2=size=$($case.size):rate=$($case.rate)",'-f','lavfi','-i','sine=frequency=997:sample_rate=48000','-t',$case.seconds,'-map','0:v:0','-map','1:a:0','-vf',$filter,'-c:v',$case.encoder,'-preset','veryfast','-pix_fmt',$case.pix,'-color_range','tv','-colorspace',$case.matrix,'-color_trc',$case.transfer,'-color_primaries',$case.primaries) + $encoderArgs + @('-c:a','aac','-movflags','+write_colr',$path)
                    Invoke-Step $fixtureStep $ffmpeg $fixtureArgs -Needs @('ffmpeg-version') -TimeoutSeconds 1800
                    Run-Checks ("native-export-" + $case.name) @('--native-export-smoke',$path) -Needs ($mediaNeeds+$gpuNeeds+@($fixtureStep)) -PassPattern 'PASS native GPU export hardware acceptance' -TimeoutSeconds 3600
                    if ($case.name -eq '4k60') {
                        Run-Checks 'native-export-benchmark' @('--native-export-smoke',$path,'--benchmark') -Needs ($mediaNeeds+$gpuNeeds+@($fixtureStep)) -PassPattern 'PASS native GPU export hardware acceptance' -TimeoutSeconds 3600
                    }
                }
                # Calibrated digital PQ/HLG signal patches, not SDR bars
                # relabelled as HDR. Lossless source keeps the expected codes.
                foreach ($hdrCase in @('pq','hlg')) {
                    $transfer = if ($hdrCase -eq 'pq') { 'smpte2084' } else { 'arib-std-b67' }
                    $codes = if ($hdrCase -eq 'pq') { @(64,119,195,327,509,573,636,723) } else { @(64,152,239,327,502,633,765,940) }
                    $expr = [string]$codes[7]
                    for ($i=6; $i -ge 0; $i--) { $expr = "if(lt(X,W*$($i+1)/8),$($codes[$i]),$expr)" }
                    $hdrInput = "nullsrc=size=640x360:rate=30,format=yuv420p10le,geq=lum='if(lt(Y,H/2),$expr,512)':cb='if(lt(Y,H/2),512,if(lt(X,W/2),448,576))':cr='if(lt(Y,H/2),512,if(lt(X,W/2),576,448))',setparams=range=limited:color_primaries=bt2020:color_trc=${transfer}:colorspace=bt2020nc"
                    $hdrPath = Join-Path $media ("native-export-patches-" + $hdrCase + ".mp4")
                    $hdrStep = "native-export-patches-fixture-" + $hdrCase
                    $chroma = if ($hdrCase -eq 'pq') { 'left' } else { 'topleft' }
                    $chromaCode = if ($hdrCase -eq 'pq') { '0' } else { '2' }
                    $x265 = "lossless=1:pools=2:frame-threads=1:chromaloc=$chromaCode"
                    Invoke-Step $hdrStep $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i',$hdrInput,'-t','4','-an','-c:v','libx265','-preset','fast','-x265-params',$x265,'-pix_fmt','yuv420p10le','-color_range','tv','-colorspace','bt2020nc','-color_trc',$transfer,'-color_primaries','bt2020','-chroma_sample_location',$chroma,'-movflags','+write_colr',$hdrPath) -Needs @('ffmpeg-version') -TimeoutSeconds 1800
                    Run-Checks ("native-export-patches-" + $hdrCase) @('--native-export-p1','hdr',$hdrPath) -Needs ($mediaNeeds+$gpuNeeds+@($hdrStep)) -PassPattern 'PASS native GPU export P1 acceptance' -TimeoutSeconds 3600
                }
                # Three-frame white flash and 100 ms tone at exactly every
                # 300 NTSC frames (10.01 s). Low resolution makes a long
                # real clock/encoder soak practical on each physical vendor.
                $sync = Join-Path $media 'native-export-long-sync.mp4'
                $syncVideo = "color=c=black:size=320x180:rate=30000/1001,drawbox=x=0:y=0:w=iw:h=ih:color=white:t=fill:enable='lt(mod(n,300),3)'"
                $syncAudio = 'aevalsrc=if(lt(mod(t\,10.01)\,0.1)\,0.35*sin(2*PI*997*t)\,0):s=48000'
                Invoke-Step 'native-export-sync-fixture' $ffmpeg @('-hide_banner','-loglevel','error','-nostdin','-f','lavfi','-i',$syncVideo,'-f','lavfi','-i',$syncAudio,'-t',"$NativeExportSyncSeconds",'-c:v','libx264','-preset','veryfast','-pix_fmt','yuv420p','-color_range','tv','-colorspace','bt709','-color_trc','bt709','-color_primaries','bt709','-c:a','aac','-b:a','192k',$sync) -Needs @('ffmpeg-version') -TimeoutSeconds 3600
                Run-Checks 'native-export-long-sync' @('--native-export-p1','sync',$sync) -Needs ($mediaNeeds+$gpuNeeds+@('native-export-sync-fixture')) -PassPattern 'PASS native GPU export P1 acceptance' -TimeoutSeconds ([Math]::Max(3600,$NativeExportSyncSeconds*5))
            }
        } finally { $env:CRYPTICVIDEO_NATIVE_EXPORT_EXPECT_BACKEND = $previousNativeBackend }
        Run-Checks 'audio-device' @('--audio-device-smoke') -Needs $mediaNeeds -PassPattern 'PASS persistent audio integration'
    } else {
        foreach ($name in @('gpu-decode','gpu-composite','gpu-fidelity','native-export','audio-device')) {
            Add-Step $name 'NotRun' 'Hardware suite not requested.'
        }
    }
    $endCommit = (& $git -C $checkout rev-parse HEAD | Out-String).Trim()
    $commitExit = $LASTEXITCODE
    $endDirty = & $git -C $checkout status --porcelain --untracked-files=normal
    if ($commitExit -ne 0 -or $LASTEXITCODE -ne 0 -or $endCommit -ne $commit -or $endDirty) {
        Add-Step 'source-integrity' 'Failed' 'Source revision or checkout cleanliness changed during validation.'
    } else { Add-Step 'source-integrity' 'Passed' 'Source checkout still clean at recorded commit.' }
    $report.complete = $true
    if ($steps | Where-Object { $_.status -in @('Failed','Blocked','TimedOut','CleanupFailed','Running','LeakedProcesses','LogLimitExceeded','IncompleteCoverage') }) {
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
    $env:MSBUILDDISABLENODEREUSE = $priorMsbuild
    $env:DOTNET_CLI_USE_MSBUILD_SERVER = $priorBuildServer
    $env:UseSharedCompilation = $priorSharedCompilation
    $report.finishedUtc = [DateTime]::UtcNow.ToString('o')
    Save-Report
    Write-Host "Validation report: $reportPath"
}
if (-not $report.complete -or $report.status -ne 'AutomatedChecksPassedManualAcceptanceOutstanding') { exit 1 }
exit 0
