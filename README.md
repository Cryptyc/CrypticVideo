# CrypticVideo — UI milestone 0.1.1

Windows-focused C# / Avalonia video-editor shell. **This is an interactive UI prototype, not a video playback or export application yet.**

## Requirements

- Windows 10/11, Visual Studio 2022+ (with .NET desktop development) or JetBrains Rider
- .NET 8 SDK installed
- NuGet access the first time you restore packages

## Run

From the `CrypticVideo` folder:

```powershell
dotnet restore
dotnet run
```

Or open `CrypticVideo.csproj` in Visual Studio and press F5.

## Implemented

- Professional dark editing workspace with media, preview and inspector docks, status/footer, transport controls, timeline toolbar
- Resizable main work areas using grid splitters
- **Float/re-dock media, viewer and inspector panels**: click ↗ in panel header to float. Close floating window to dock. Media and Inspector can swap sides. Reset restores layout.
- Import one or more media paths using native Windows file picker; searchable media bin
- Double-click a media-bin item or use Add to timeline; video goes to V1, audio to A2
- Custom drawn 5-track timeline (V3/V2/V1/A2/A1), clip selection and horizontal dragging, seek by clicking ruler/empty timeline, mouse-wheel zoom, +/- zoom buttons, frame-timecode display
- Split selected clip at playhead (Ctrl+K), remove selected clip (Delete), frame stepping
- Inspector displays selected clip details
- Optional **Demo clips** button fills an empty timeline with clearly labelled, illustration-only video/audio clips

## Deliberate limitations

- No FFmpeg or media metadata probing yet, so imported media is staged as a **temporary ten-second placeholder clip**. This is not the file's actual duration and must be replaced by real metadata probing before edits can be accurate.
- Preview monitor is a placeholder — no decoded frames or playback.
- Export button explicitly says unavailable; no export files are generated.
- No project persistence or undo/redo yet.
- Track dragging across different tracks, edge trimming, snapping to other clips, and ripple edits are not implemented yet.
- Main-window splitter sizes and floated panels are not saved across launches.

## Suggested milestones

1. Add FFmpeg/ffprobe adapter to extract duration, codec, FPS, dimensions, audio streams, thumbnails.
2. Introduce playback engine with frame buffering, audio clock and seeking; present images through an Avalonia surface.
3. Expand timeline with drag/drop media, source trim handles, snap, multi-select, undo/redo and project serialization.
4. Introduce export jobs with progress, cancellation, and format settings; later switch to a graph-based compositing renderer.

## Notes

Avalonia 11.3.22 is deliberately pinned to a known stable 11.x API surface. Modern Avalonia 12 is also available, but migrating should be a separate, build-verified step.

## Startup fix (0.1.1)

Removed the handwritten `MainWindow.InitializeComponent()` implementation. Avalonia 11 generates this method automatically, including the assignments for all `x:Name` fields. The previous hand-written loader created the XAML controls but left `Timeline`, `LeftDock`, `CenterDock`, `RightDock`, `WorkspaceGrid`, `TimelineTimecode`, and `StatusText` uninitialised, causing a `NullReferenceException` on startup.

When opening this update, use **Clean Solution** then **Rebuild Solution** to refresh Avalonia-generated files.

## Renamed to CrypticVideo

Project, default namespace, assembly, window titles, header/logo, status text, manifest identity, and source documentation all use `CrypticVideo`.
