param(
    [Parameter(Mandatory=$true)][string]$FFmpeg,
    [string]$Output = (Join-Path ([System.IO.Path]::GetTempPath()) "crypticvideo-timeline-sparse-vfr.mkv")
)
$ErrorActionPreference = 'Stop'
# Four frames at 0, .04, .12 and 3.20 seconds. MKV's millisecond timebase
# preserves these values; passthrough must not synthesize CFR duplicates.
& $FFmpeg -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=size=160x90:rate=25' -vf "settb=1/1000,setpts='if(eq(N,0),0,if(eq(N,1),40,if(eq(N,2),120,3200)))'" -frames:v 4 -fps_mode passthrough -enc_time_base 1/1000 -c:v ffv1 $Output
if ($LASTEXITCODE -ne 0) { throw "VFR fixture generation failed" }
Write-Output $Output
