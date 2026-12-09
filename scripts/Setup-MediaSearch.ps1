# Explicit, user-run setup. Does not execute model code or install globally.
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Python,
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'CrypticVideo\MediaSearchModels'),
    [string]$VisualRepository = '',
    [string]$AudioRepository = ''
)
$ErrorActionPreference = 'Stop'
function Invoke-Checked {
    param([string]$Executable, [string[]]$Arguments)
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Setup command failed ($LASTEXITCODE): $Executable" }
}
$root = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path $root | Out-Null
$venv = Join-Path $root 'venv'
Invoke-Checked $Python @('-m','venv',$venv)
$exe = Join-Path $venv 'Scripts\python.exe'
Invoke-Checked $exe @('-m','pip','install','torch','torchvision','--index-url','https://download.pytorch.org/whl/cpu')
Invoke-Checked $exe @('-m','pip','install','transformers>=4.48,<5','huggingface_hub','Pillow','numpy','safetensors')
# Only download explicitly requested repositories and data/config files, never
# Python modules or pickle-based weights. Review repository licensing first.
$download = @'
import sys
from huggingface_hub import snapshot_download
snapshot_download(repo_id=sys.argv[1], local_dir=sys.argv[2],
                  allow_patterns=["*.safetensors", "*.json", "*.txt", "*.model"])
'@
foreach ($entry in @(@{Id=$VisualRepository; Name='clip'}, @{Id=$AudioRepository; Name='ast'})) {
    if ([string]::IsNullOrWhiteSpace($entry.Id)) { continue }
    $folder = Join-Path $root $entry.Name
    Invoke-Checked $exe @('-c',$download,$entry.Id,$folder)
    if (!(Test-Path (Join-Path $folder 'config.json')) -or
        !(Get-ChildItem -Path $folder -Filter '*.safetensors' -File)) {
        throw "No compatible safetensors model found in $folder"
    }
    Write-Host "Model folder: $folder"
}
Write-Host "Python: $exe"
Write-Host 'In CrypticVideo, open Media Bin > Intelligent search > Local analysis setup. Select the displayed Python and model folders, then validate and save. Whisper.cpp executable and GGML model are selected separately.'
