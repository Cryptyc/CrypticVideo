# CrypticVideo

CrypticVideo is a Windows desktop video editor built with **C#**, **.NET 10** and **Avalonia 11**.

## Requirements

- **Windows 10 or 11 (x64)** and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
- PowerShell and either Visual Studio 2026 with the **.NET desktop development** workload or the `dotnet` CLI. Visual Studio 2022 cannot build .NET 10 projects.
- Internet access on the first build for NuGet packages and the pinned FFmpeg 9.0.2 Windows binaries.

A separate system-wide FFmpeg installation is **not required** for a normal Windows build. The optional native GPU compositor has additional prerequisites below.

## Build and run (Windows PowerShell)

From a fresh checkout:

```powershell
git clone https://github.com/Cryptyc/CrypticVideo.git
cd CrypticVideo
dotnet restore CrypticVideo.csproj
dotnet build CrypticVideo.csproj -c Debug
dotnet run --project CrypticVideo.csproj -c Debug --no-build
```

Alternatively, open `CrypticVideo.csproj` in Visual Studio, select **CrypticVideo** as the startup project and press **F5**. Run `dotnet --version` to confirm the SDK is available if the CLI is not recognised.

The Debug executable is `bin\Debug\net10.0\CrypticVideo.exe`. Use `dotnet run --project CrypticVideo.csproj -c Debug` when you want the CLI to rebuild before starting the editor; `--no-build` starts the previously built version.

### FFmpeg packaging

On Windows, the normal build and publish targets automatically download the pinned **FFmpeg 9.0.2** static distribution, verify its SHA-256 and bundle `ffmpeg.exe`, `ffprobe.exe` and the licence notices into the application's `ffmpeg\` folder. The archive is cached under `obj\ffmpeg-cache\` and reused on subsequent builds. No manual `winget` installation is needed.

To skip automatic FFmpeg bundling:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BundleFFmpeg=false
```

Media features still need compatible FFmpeg and FFprobe executables. Put both in the app's `ffmpeg\` directory, add their directory to `PATH`, or set `CRYPTICVIDEO_FFMPEG_DIR` to their directory.

## Optional native GPU preview / compositing

The standard build works without native C++ tools and retains FFmpeg preview/export. To compile the **opt-in** D3D11VA decoder and HLSL GPU compositor, you additionally need **Visual Studio 2026** (or 2022) with **Desktop development with C++**, which bundles CMake, an x64 Windows environment and a compatible D3D11 GPU/driver for hardware playback.

From the repository root:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BuildNativeGpuDecoder=true
dotnet run --project CrypticVideo.csproj -c Debug --no-build
```

This downloads and SHA-256-verifies a **separate FFmpeg 9.0.2 shared SDK**, caches headers in `obj\ffmpeg-gpu-native-cache\`, builds `CrypticVideo.GpuDecode.dll` and copies the DLL, shared FFmpeg libraries and notices into `bin\Debug\net10.0\gpu-native\`. The normal `ffmpeg\` executables are still needed. The native build is **not** part of the default command.

You can also install the native bridge after an ordinary Debug build:

```powershell
.\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net10.0
```

The native scripts use the newest Visual Studio with the C++ workload (2026, then 2022, including Insiders/preview installs) and the CMake bundled with it.

### Visual Studio solution with the native renderer

To build the editor and the native GPU renderer together from Visual Studio 2026, generate a combined solution once:

```powershell
.\scripts\New-VisualStudioSolution.ps1 -Open
```

This fetches the same pinned FFmpeg shared SDK, runs CMake to create x64 C++ projects for `native\GpuDecoder\`, and writes `build\vs2026\CrypticVideo.slnx` (Git ignores `build\vs2026\`). It needs Visual Studio 2026 with both the .NET desktop and C++ workloads. Choose **Debug | x64** or **Release | x64** and use **Build Solution**: the native projects build first, then `CrypticVideoGpuDeploy` copies `CrypticVideo.GpuDecode.dll`, the shared FFmpeg DLLs and notices into `bin\<Config>\net10.0\gpu-native\` before the editor builds. **CrypticVideo** is the startup project. Add `-SmokeTests` to include the native smoke-test executables, and re-run the script after changing those options, moving the repository or updating Visual Studio. The command-line `dotnet build` and `CrypticVideo.csproj` are unchanged. From a VS 2026 Developer PowerShell you can also run `msbuild build\vs2026\CrypticVideo.slnx -restore -p:Configuration=Release -p:Platform=x64`.

In the editor, enable **Native GPU** or **GPU FX** in the viewer for supported media/timelines. **Advanced: Prepare GPU** uses an explicit hybrid FFmpeg-to-SDR-preview step for more complex timelines. Unsupported media, effects, drivers and failed native operations fall back to the existing FFmpeg preview; export continues to use FFmpeg. These paths are experimental, not guaranteed to accelerate every project.

To compile and run the optional native decoder/compositor smoke tests on a real GPU, provide an existing compatible SDR video:

```powershell
.\scripts\Build-GpuDecoder.ps1 -TargetDirectory .\bin\Debug\net10.0 -SmokeTest -SmokeVideo "C:\Videos\sample.mp4"
```

Experimental native HDR: after rebuilding the optional DLL, choose a PQ or HLG working space with matching original tagged 10-bit video and click **Native HDR monitor**. Enable Windows HDR on the destination monitor. The main viewer stays SDR; supported native HDR timelines display in a separate DXGI HDR10 confidence window with GPU nits scopes. For opt-in Main10 native export set both `CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT=1` and `CRYPTICVIDEO_EXPERIMENTAL_NATIVE_HDR_EXPORT=1` before starting the editor. Unsupported or failed validation paths retain FFmpeg. See [PR 17 HDR implementation and limitations](docs/PR17_NATIVE_HDR_GPU_SCOPES.md).

For the implementation details, supported features and limitations, see [GPU rendering Phase 3](docs/GPU_RENDERING_PHASE3.md), [Phase 4](docs/GPU_RENDERING_PHASE4.md) and [Phase 5](docs/GPU_RENDERING_PHASE5.md).

## Local Windows integration validation

Run the opt-in [Windows integration and regression gate](docs/WINDOWS_INTEGRATION_VALIDATION.md) before release. It records managed/native builds, shader compilation, stress and hardware smoke evidence without enabling CI.

## Publish (Windows x64)

For a framework-dependent Release build:

```powershell
dotnet publish CrypticVideo.csproj -c Release -r win-x64 --self-contained false -o publish/CrypticVideo
.\publish\CrypticVideo\CrypticVideo.exe
```

The target PC needs a compatible **.NET 10 runtime**. Distribute the **entire** `publish\CrypticVideo\` directory, including `ffmpeg\` and its notices; do not copy only the EXE.

If you also need the optional native GPU runtime in the published folder, include `-p:BuildNativeGpuDecoder=true` on the `dotnet publish` command and retain `gpu-native\` and its licences. This requires the native build prerequisites listed above.

## Troubleshooting

- **`dotnet` not found / missing SDK:** install the .NET 10 SDK (not just the runtime), restart PowerShell and verify `dotnet --info`.
- **NuGet restore fails:** check network access and package sources; retry `dotnet restore CrypticVideo.csproj`.
- **FFmpeg download or checksum fails:** check GitHub release connectivity; the normal build needs its verified archive. If you deliberately disabled bundling, check `CRYPTICVIDEO_FFMPEG_DIR` or `PATH`.
- **Imported media cannot be probed or played:** verify `bin\Debug\net10.0\ffmpeg\ffmpeg.exe` and `ffprobe.exe` exist (or supply both via the configured directory).
- **Native GPU build fails:** confirm the Visual Studio 2026 (or 2022) C++ workload is installed, and run from a Windows x64 environment. A CMake build folder set up by another Visual Studio version is cleared and regenerated automatically. The native module and shared FFmpeg DLLs must be together in `gpu-native\`.
- **Native GPU mode is unavailable:** check driver/codec support and select software preview; this is an optional feature and should not prevent the standard editor from running.
- **Published app does not start:** verify the matching .NET 10 runtime is installed and that the complete publish directory was copied.

For FFmpeg source, checksum and redistribution obligations, see [third_party/ffmpeg/NOTICE.md](third_party/ffmpeg/NOTICE.md).

## Features

Detailed features and editing workflows are in [FEATURES.txt](FEATURES.txt).
