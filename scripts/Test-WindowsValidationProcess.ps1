#requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Scratch,
      [ValidateSet('test','echo','leak','sleep')][string]$Mode = 'test',
      [string]$Value = '')
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($Mode -eq 'echo') { [Console]::WriteLine($Value); exit 0 }
if ($Mode -eq 'sleep') { Start-Sleep -Seconds 90; exit 0 }
if ($Mode -eq 'leak') {
    $info = [Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
    $info.UseShellExecute = $false
    foreach ($a in @('-NoProfile','-File',$PSCommandPath,'-Scratch',$Scratch,'-Mode','sleep')) {
        $info.ArgumentList.Add($a)
    }
    $child = [Diagnostics.Process]::Start($info)
    $child.Dispose()
    exit 0
}
Add-Type -TypeDefinition (Get-Content -LiteralPath (Join-Path $PSScriptRoot 'WindowsValidationProcess.cs.txt') -Raw)
function Test-Case([string]$Name,[string]$Expected,[int]$Seconds,[string[]]$Extra) {
    $out = Join-Path $Scratch "containment-$Name.out"
    $err = Join-Path $Scratch "containment-$Name.err"
    $a = @('-NoProfile','-File',$PSCommandPath,'-Scratch',$Scratch) + $Extra
    $r = [CrypticVideoValidation.WindowsStep]::Run([Environment]::ProcessPath,$a,$Scratch,$out,$err,$Seconds)
    if ($r.Status -ne $Expected -or $null -eq $r.Remaining -or $r.Remaining -ne 0) {
        throw "$Name expected $Expected and zero processes, got $($r.Status): $($r.Detail)"
    }
    if ($Name -eq 'echo' -and (Get-Content -LiteralPath $out -Raw).TrimEnd([char[]]@(13,10)) -cne $Value) {
        throw 'Windows command-line argument round trip failed.'
    }
}
$Value = 'a spaced "quoted" path with trailing \'
Test-Case 'echo' 'Passed' 30 @('-Mode','echo','-Value',$Value)
Test-Case 'leak' 'LeakedProcesses' 30 @('-Mode','leak')
Test-Case 'timeout' 'TimedOut' 2 @('-Mode','sleep')
Write-Output 'PASS containment self-test'
