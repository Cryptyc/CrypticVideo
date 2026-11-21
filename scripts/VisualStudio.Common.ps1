# Shared helpers for the native GPU build scripts (dot-sourced by
# Build-GpuDecoder.ps1 and New-VisualStudioSolution.ps1; not run directly).

# CMake generator for each supported Visual Studio major version, newest first.
$script:VisualStudioGenerators = @{
    18 = 'Visual Studio 18 2026'
    17 = 'Visual Studio 17 2022'
}

<#
Find the newest Visual Studio (2026, then 2022; release or Insiders/preview)
with the x64 C++ tools, plus a CMake that offers its generator. Returns
@{ CMake; Generator; InstancePath; MajorVersion; DisplayName } or $null.
The first cmake on PATH may be an MSYS2/Cygwin build (e.g. devkitPro) without
Visual Studio generators, so the copy bundled with that Visual Studio is tried
first and any candidate is accepted only if it lists the required generator.
#>
function Find-VisualStudioCMake {
    param([int]$MinimumMajorVersion = 17)
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    $instances = @()
    if (Test-Path $vswhere) {
        $json = & $vswhere -all -prerelease -products * -utf8 -format json `
            -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64
        if ($LASTEXITCODE -eq 0 -and $json) {
            # Windows PowerShell 5.1 emits a JSON array as one pipeline object,
            # so enumerate it with foreach rather than ForEach-Object.
            $parsed = ($json -join "`n") | ConvertFrom-Json
            $instances = @(foreach ($item in $parsed) {
                [pscustomobject]@{
                    Path = $item.installationPath
                    Version = [version]$item.installationVersion
                    DisplayName = $item.displayName
                }
            }) | Sort-Object Version -Descending
        }
    }
    $otherCMakes = @(Get-Command cmake -All -CommandType Application -ErrorAction SilentlyContinue |
        ForEach-Object Source) + @(Join-Path $env:ProgramFiles 'CMake\bin\cmake.exe')
    foreach ($instance in $instances) {
        $major = $instance.Version.Major
        if ($major -lt $MinimumMajorVersion -or -not $script:VisualStudioGenerators.ContainsKey($major)) {
            continue
        }
        $generator = $script:VisualStudioGenerators[$major]
        $bundled = Join-Path $instance.Path 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'
        $cmake = @($bundled) + $otherCMakes | Where-Object { $_ -and (Test-Path $_) } |
            Select-Object -Unique |
            Where-Object { (& $_ --help 2>$null) -match [regex]::Escape($generator) } |
            Select-Object -First 1
        if ($cmake) {
            return [pscustomobject]@{
                CMake = $cmake
                Generator = $generator
                InstancePath = $instance.Path
                MajorVersion = $major
                DisplayName = $instance.DisplayName
            }
        }
    }
    return $null
}

<#
CMake refuses to reconfigure a build folder with a different generator or
Visual Studio instance (for example after moving from VS 2022 to VS 2026).
The folder only holds generated projects and build output, so delete it then.
#>
function Reset-StaleCMakeBuild {
    param([string]$BuildDirectory, [string]$Generator, [string]$InstancePath)
    $cacheFile = Join-Path $BuildDirectory 'CMakeCache.txt'
    if (-not (Test-Path $cacheFile)) { return }
    $cache = Get-Content -LiteralPath $cacheFile
    $cachedGenerator = ($cache | Where-Object { $_ -like 'CMAKE_GENERATOR:*=*' } |
        Select-Object -First 1) -replace '^[^=]*=', ''
    $cachedInstance = ($cache | Where-Object { $_ -like 'CMAKE_GENERATOR_INSTANCE:*=*' } |
        Select-Object -First 1) -replace '^[^=]*=', ''
    # The cached instance may carry a ",version=..." suffix.
    $cachedInstance = ($cachedInstance -split ',')[0].Replace('/', '\').TrimEnd('\')
    $wantedInstance = $InstancePath.Replace('/', '\').TrimEnd('\')
    if ($cachedGenerator -ne $Generator -or ($cachedInstance -and $cachedInstance -ne $wantedInstance)) {
        Write-Host "Removing $BuildDirectory (configured for '$cachedGenerator', now using '$Generator')."
        Remove-Item -LiteralPath $BuildDirectory -Recurse -Force
    }
}
