# CrypticVideo

CrypticVideo is a Windows desktop video editor built with **C#**, **.NET 8** and **Avalonia 11**.

## Requirements

- Windows 10 or 11 (x64).
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) to build from source.
- Visual Studio 2022 or later with .NET desktop development tools, or the `dotnet` command-line tools.
- Internet access for the first build to restore NuGet packages and download the pinned FFmpeg binaries.

A separate FFmpeg installation is **not required** for the standard Windows build.

## Build and run

Clone the repository, open PowerShell in its root directory, and run:

```powershell
dotnet restore CrypticVideo.csproj
dotnet build CrypticVideo.csproj -c Debug
dotnet run --project CrypticVideo.csproj
```

Alternatively, open `CrypticVideo.csproj` in Visual Studio, select the CrypticVideo startup project and press **F5** to build and launch it.

The Windows build automatically downloads the pinned FFmpeg distribution, checks its SHA-256 hash, and caches it in `obj/ffmpeg-cache`. It places `ffmpeg.exe`, `ffprobe.exe` and the license notices in the application's `ffmpeg` output folder. Subsequent builds reuse the cache.

To build without downloading or bundling FFmpeg:

```powershell
dotnet build CrypticVideo.csproj -c Debug -p:BundleFFmpeg=false
```

In that case, you must supply compatible FFmpeg and FFprobe executables yourself for media features to work.

## Publish a release

Create a Windows x64 release directory using:

```powershell
dotnet publish CrypticVideo.csproj -c Release -r win-x64 --self-contained false -o publish/CrypticVideo
```

Run `publish/CrypticVideo/CrypticVideo.exe` to start the published editor. Because this is a **framework-dependent** publication, the destination computer needs the compatible .NET 8 Desktop Runtime.

When copying or distributing the published application, **keep the entire output directory**, particularly its `ffmpeg` folder and associated notices.

## Troubleshooting

- **Restore fails:** check your network access and NuGet package sources, then rerun `dotnet restore`.
- **FFmpeg download fails:** rerun the build with a working connection; the pinned archive is verified and cached once downloaded.
- **Media cannot be read:** confirm `ffmpeg.exe` and `ffprobe.exe` are present in the output's `ffmpeg` folder.
- **Published EXE does not launch:** install the .NET 8 Desktop Runtime for Windows x64.

For the FFmpeg source, checksum and license information, see `third_party/ffmpeg/NOTICE.md`.

## Features

Detailed feature descriptions and editing workflows are in [FEATURES.txt](FEATURES.txt).
