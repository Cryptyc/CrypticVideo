# GPU-native rendering — Phase 3: persistent FFmpeg D3D11VA decode

## What this PR adds

Phase 3 provides a **real native D3D11VA video-decoding path** that is
independent of the existing FFmpeg subprocess compositor:

- The optional Windows C++ DLL \`CrypticVideo.GpuDecode.dll\` dynamically
  links against the **pinned FFmpeg 9.0.2 shared C libraries**. It holds
  \`AVFormatContext\`, \`AVCodecContext\`, \`AVPacket\`, \`AVFrame\` and
  \`AVHWDeviceContext\` for the life of an active source.
- Codec capability is checked with \`avcodec_get_hw_config\`; the
  \`get_format\` callback **requires AV_PIX_FMT_D3D11**. No software frame
  is presented as hardware decoding. Incompatible codecs/drivers fail to
  the existing complete FFmpeg renderer.
- Decoded surfaces arrive as FFmpeg **ID3D11Texture2D array slices**.
  The native bridge reads \`AVFrame.data[0]\` and the subresource index in
  \`AVFrame.data[1]\` (FFmpeg 9 D3D11VA contract).
- The D3D11 video processor converts **NV12 8-bit** and **P010 10-bit
  Rec.709 SDR** textures into **BGRA8 GPU output**. No GPU pixel readback
  or CPU colour conversion takes place on this native path.
- The display pool is **exactly three** \`DXGI_FORMAT_B8G8R8A8_UNORM\`
  textures, each shared with Avalonia through \`IDXGIKeyedMutex\`.
  The ring is fixed-size; when busy, frames are skipped rather than
  allocating a fourth texture or blocking the audio device.
- Output keyed mutex transition: native decoder acquires **key 0**,
  executes the GPU video processor, then releases **key 1**. Avalonia
  \`UpdateWithKeyedMutexAsync(image, 1, 0)\` acquires key 1 and releases
  key 0 after presentation. The UI worker will not reuse an in-flight
  slot, or mutate the currently displayed texture.
- A GPU \`D3D11_QUERY_EVENT\` fence completes conversion **before**
  libavcodec's input frame is released. A bounded 250ms timeout detects
  device stalls rather than reusing input surfaces while the GPU is
  reading them.
- The decoder is **persistent across frames** and supports seeks:
  \`av_seek_frame\` / \`avcodec_flush_buffers\` on discontinuities,
  normal packet/frame streaming otherwise.
- The native .NET wrapper uses dynamically resolved versioned ABI
  exports, with exact-path DLL loading from an app-private
  \`gpu-native\` directory; the FFmpeg executable already used by the
  editor is unchanged.
- \`NativeGpuVideoSurface\` is an Avalonia GPU composition control:
  decoding occurs on a worker thread; it imports shared BGRA textures
  using Avalonia 11.3.22 graphics interop, and releases imports and
  decoder resources in the correct order on stop, resize, detachment
  and device reset.
- Native preview follows the same **audio-master playback presentation
  timestamps** as the existing timeline preview. No new audio clock
  or audio decoding code was introduced.

## Scope: opt-in, one untouched SDR clip

Use **Native GPU: Off/On** in the viewer. This first native decode
backend intentionally supports only one unmodified 16:9 SDR video clip
without proxy substitution, rotations, zoom, title, keyframes, masks,
time remapping, nested sequences, blend modes or adjustment layers.
Audio can still be mixed and played normally.

The existing typed execution graph validates source identity before
opening the native decoder. FFmpeg remains the authoritative renderer
for edited/multi-layer timelines, including complex colour management.

**IMPORTANT:** During Phase 3 the existing FFmpeg composite playback
continues in the background as a ready fallback and to provide its
audio-master timestamps and complete editing UI (scopes/still cache).
Consequently this is **true GPU-native video decoding/presentation, but
NOT YET a CPU-eliminating replacement for the editor's normal video
compositor**. The existing FFmpeg video worker still runs while this
opt-in mode is enabled. Bypassing that worker on GPU-compatible render
graphs, direct use of GPU textures for effects, and the full preview/
export migration are later-phase tasks. Performance should not be
presented as improved until measured.

The native output converts 10-bit SDR P010 to 8-bit BGRA for the current
SDR viewer. HDR/PQ/HLG/BT.2020, non-Rec.709 colour matrices, and
anamorphic pixel aspects must fall back to the existing colour-managed
FFmpeg pipeline instead of displaying incorrect colours.

## Windows build / deployment

### One-time prerequisites

- Windows 10/11 x64 with a D3D11VA-capable GPU driver.
- Visual Studio 2026 (or 2022) with **Desktop development with C++**, which bundles CMake.
- CrypticVideo's .NET 10 / Avalonia project.
- A network connection for the **one-time** pinned shared FFmpeg
  archive download. The normal static FFmpeg 9 executable remains
  bundled independently.

From a PowerShell console in the repository:

\`\`\`powershell
dotnet build

# Optional native decoder build, installs a pinned GPL FFmpeg 9.0.2
# shared SDK and the bridge in the existing application output folder:
.\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net10.0
\`\`\`

Alternatively, opt in during a normal Windows build/publish (without
changing the default build):

\`\`\`powershell
dotnet build -p:BuildNativeGpuDecoder=true
dotnet publish -c Release -p:BuildNativeGpuDecoder=true
\`\`\`

The native toolchain and shared archive are **not** fetched for the
default \`dotnet build\`. The new option does not add CI, new build
checks or a required external FFmpeg installation for default builds.

The pinned archive is
\`ffmpeg-9.0.2-full_build-shared.zip\`, GitHub GyanD/codexffmpeg
release \`9.0.2\`, SHA-256:

\`\`\`text
8d31e162f1616e37aab3fa2db991b97e1b8dbeb1c8465fd81a81be16ff91b328
\`\`\`

The installer verifies SHA-256 before extraction and copies the shared
runtime DLLs plus licensing/notice material only into
\`bin/.../gpu-native/\`. Headers are cached in
\`obj/ffmpeg-gpu-native-cache/include/\`, not version-controlled.
The runtime requires **avutil-61**, **avcodec-63**, **avformat-63**
(FFmpeg 9 ABI) and refuses other major versions. The shared GPL
variant has redistribution and source-code obligations; review
\`third_party/ffmpeg/\` notices before shipping it.

The bridge resolves native FFmpeg C functions with \`GetProcAddress\`
and \`LoadLibraryExW\` from its own verified directory. This avoids
MSVC/MinGW \`.dll.a\` import-lib incompatibilities.

### Native-only smoke test (optional, no CI)

\`\`\`powershell
# Build the smoke harness and run against an existing local SDR H.264 video:
.\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net10.0 -SmokeTest -SmokeVideo C:\Videos\sample.mp4
\`\`\`

The smoke binary verifies ABI v3, three distinct shared GPU output
handles, a live D3D11VA decode at sequential timestamps and GPU
conversion to BGRA8 (8/10-bit source depth).

For a 10-bit **SDR** sample, generate a video with a GPU-supported HEVC
Main10 encoder or this existing FFmpeg CLI and then run the same test:

\`\`\`powershell
.\bin\Debug\net10.0\ffmpeg\ffmpeg.exe -f lavfi -i "testsrc2=size=1280x720:rate=30" -t 4 -c:v libx265 -pix_fmt yuv420p10le -color_primaries bt709 -color_trc bt709 -colorspace bt709 -y .\p010-sdr-test.mp4
.\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net10.0 -SkipDownload -SmokeTest -SmokeVideo .\p010-sdr-test.mp4
\`\`\`

This test requires hardware that supports HEVC Main10 decode and
D3D11 video processing of P010. Failure on unsupported Intel/AMD/NVIDIA
devices should remain a clean software fallback.

## Manual acceptance checklist

1. Build the default .NET app **without** native bridge. Verify existing
   playback, titles, masks, audio and exports work. Clicking Native GPU
   should show an install message and not break the software viewer.
2. Build the optional native module. Load one ordinary SDR 1080p clip,
   turn proxies Off, press **Native GPU: On** and play. Confirm real
   footage rather than the Phase 1 synthetic test pattern.
3. Check source timestamps stay in sync with the WaveOut audio-master
   playback, including pauses, seeks and short forward/backward skips.
4. Toggle Native GPU Off; the FFmpeg viewer underneath immediately
   becomes the displayed preview. Turning it on reuses a **persistent
   decoder across frames**, not a subprocess per frame.
5. Test a 4K H.264 source, multiple codecs, Intel/AMD/NVIDIA hardware,
   and an SDR 10-bit HEVC file that triggers P010 conversion.
6. Use **Options → Reset Native GPU Decoder** while playing. Verify
   resources are recreated, playback remains usable and repeated resets
   do not leak output surfaces.
7. Use **Options → Simulate Native GPU Decoder Loss**. Verify the shared
   surface disappears and software playback continues.
8. Repeatedly resize the viewer and change Windows DPI. Confirm bounded
   texture allocation, old pending GPU presents completing before
   resources are freed, and no D3D device removal exception in the UI.
9. Enable an effect, Gaussian blur, rotation, transform, mask, title,
   second video layer, time-remap, nested sequence, or colour blend.
   Native GPU must reject/invalidate the old path and display the full
   correct FFmpeg composite instead.
10. Test HDR PQ/HLG and Rec.2020 10-bit content. Native GPU must not
    mislabel HDR as SDR; the established tone-mapped FFmpeg preview
    remains correct. Test a non-square-pixel source for fallback.
11. Monitor GPU dedicated memory across 1000 displayed frames and
    repeated seeks. Pool remains **three** fixed-size BGRA surfaces;
    FFmpeg has a separate internal reference-picture/DPB allocation.
12. Export MP4, ProRes, DNxHR and HDR projects while native preview is
    enabled or disabled. Exports must still use the existing FFmpeg
    renderer and not depend on the new optional DLLs.
13. Run Phase 0 diagnostics and note the native
    \`Persistent D3D11VA decode + GPU colour conversion wall\` metric.
    This measures CPU-side submission and waits, **not GPU kernel time**.
14. Test with RDP, unsupported driver/codec, missing shared DLL, and a
    failed keyed-mutex import. Every case must restore the normal viewer
    without crashing the editor.

## Source layout

- \`native/GpuDecoder/GpuDecoder.cpp\` — persistent FFmpeg/D3D11VA
  implementation, video processor and 3 shared output textures.
- \`native/GpuDecoder/CMakeLists.txt\` — optional Windows C++ build.
- \`native/GpuDecoder/SmokeTest.cpp\` — optional standalone GPU smoke test.
- \`Services/NativeGpuDecoder.cs\` — native ABI and safe decoder lifecycle.
- \`Controls/NativeGpuVideoSurface.cs\` — Avalonia GPU image import,
  bounded scheduling, resizing, cleanup, loss recovery.
- \`MainWindow.NativeGpuDecoding.cs\` — controls, eligibility and
  immutable-graph source routing.
- \`scripts/Install-FfmpegGpuShared.ps1\` — pinned FFmpeg shared installer.
- \`scripts/Build-GpuDecoder.ps1\` — optional build/deployment.
- \`CrypticVideo.csproj\` — optional MSBuild integration.

**Validation limitation:** The changes are authored against the current
GitHub \`main\`. Native MSVC compilation, Windows D3D11 driver execution
and actual GPU memory measurements must be performed locally. Static
source review alone cannot establish GPU correctness/performance.
