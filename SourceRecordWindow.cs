using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>A source player independent of the record monitor. FFmpeg seeks are
/// cancellable; media trims are interpreted as source-time, not timeline-time.</summary>
internal sealed class SourceRecordWindow : Window
{
    private readonly Func<EditorProject> _project;
    private readonly Action<MediaAsset, SourceMediaSettings> _annotationsChanged;
    private readonly ComboBox _sourceMarkers = new();
    private readonly ComboBox _subclips = new();
    private readonly TextBox _annotationName = new() { Watermark = "Marker or subclip name", MaxLength = 128 };
    private readonly Action<MediaAsset, int, TimelineWorkflowEditing.Placement,
        TimelineWorkflowEditing.PlacementMode> _place;
    private readonly ComboBox _source = new();
    private readonly ComboBox _track = new();
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1 };
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _time = new();
    private readonly TextBlock _frameStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _sourceIn = new() { Watermark = "source in" };
    private readonly TextBox _sourceOut = new() { Watermark = "source out" };
    private readonly TextBox _recordIn = new() { Watermark = "record in" };
    private readonly TextBox _recordOut = new() { Watermark = "record out" };
    private readonly WriteableBitmap _frame;
    private CancellationTokenSource? _decode;
    private ScrubDecoderSession? _sourceScrub;
    private string? _sourceScrubPath;
    private string? _sourceScrubIdentity;
    private readonly TrimSourceFrameCache _exactFrames = new();
    private double? _verifiedSourceTime;
    private double _verifiedRequest;
    private string? _verifiedIdentity;
    private string? _displayedIdentity;
    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly DispatcherTimer _exactIdle = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Dictionary<int, (byte[] Pixels, long Access)> _sourceFrames = new();
    private long _sourceAccess;
    private const int MaximumSourceStills = 12; // About 24 MiB of BGRA.
    private readonly System.Threading.SemaphoreSlim _decodeGate = new(1, 1);
    private bool _updating;
    private bool _closing;
    private string? _sequenceId;

    private static string Format(double t) => TimeSpan.FromSeconds(Math.Max(0,t))
        .ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    // Editable source marks use round-trip seconds, independent of the display timecode.
    private static string SourceMark(double seconds) =>
        seconds.ToString("R", CultureInfo.InvariantCulture);

    private static double? Read(TextBox box)
    {
        if (string.IsNullOrWhiteSpace(box.Text)) return null;
        if (box.Text.Contains(':') &&
            TimeSpan.TryParse(box.Text.Replace(',', '.'),
                CultureInfo.InvariantCulture, out var span))
            return span.TotalSeconds;
        if (double.TryParse(box.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var n)) return n;
        return double.NaN; // Resolver displays a validation message.
    }

    internal SourceRecordWindow(Func<EditorProject> project,
        Action<MediaAsset, int, TimelineWorkflowEditing.Placement,
            TimelineWorkflowEditing.PlacementMode> place,
        MediaAsset? initial, Action<MediaAsset, SourceMediaSettings> annotationsChanged)
    {
        _project = project; _place = place; _annotationsChanged = annotationsChanged;
        Title = "Source / Record — CrypticVideo";
        Width = 800; Height = 760; MinWidth = 600; MinHeight = 520;
        Background = Brush.Parse("#171B24");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _frame = new WriteableBitmap(
            new PixelSize(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight),
            new Vector(96,96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
        _image.Source = _frame;
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = "SOURCE / RECORD EDITING", FontSize = 19,
            FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#E5EFFB")
        });
        root.Children.Add(new TextBlock
        {
            Text = "Mark three endpoints: Source In/Out and Record In/Out. " +
                "Clear the fourth field so its value can be derived exactly. " +
                "Source and record use their own time coordinates.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B5C6DC")
        });
        _source.SelectionChanged += (_, _) =>
        {
            if (_updating || _source.SelectedItem is not MediaAsset media) return;
            _seek.Minimum = 0;
            _seek.Maximum = Math.Max(.001, media.DurationSeconds - .001);
            _seek.Value = 0;
            _sourceIn.Text = SourceMark(0);
            _sourceOut.Text = SourceMark(Math.Min(5, media.DurationSeconds));
            _recordIn.Text = Format(_project().PlayheadSeconds);
            _recordOut.Text = "";
            RefreshAnnotations();
            RequestFrame();
        };
        _track.ItemTemplate = new FuncDataTemplate<TimelineTrack>((track, _) =>
            new TextBlock { Text = track is null ? "" :
                $"{track.Name}  ({track.Kind})" });
        _source.HorizontalAlignment = HorizontalAlignment.Stretch;
        root.Children.Add(_source);
        var imageHolder = new Border
        {
            Background = Brush.Parse("#080A0E"),
            CornerRadius = new CornerRadius(6),
            Height = 310, Child = _image
        };
        root.Children.Add(imageHolder);
        _settle.Tick += (_, _) => { _settle.Stop(); RequestFrame(exact: true); };
        _exactIdle.Tick += (_, _) =>
        {
            if (!_closing && _decodeGate.Wait(0))
                try { _exactFrames.ReleaseIdlePipes(); }
                finally { _decodeGate.Release(); }
        };
        _exactIdle.Start();
        _seek.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty && !_updating)
            {
                RequestFrame();
                _settle.Stop();
                _settle.Start();
            }
        };
        root.Children.Add(_seek);
        var frameButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        var previous = new Button { Content = "Previous source frame" };
        var next = new Button { Content = "Next source frame" };
        previous.Click += async (_, _) => await StepSourceFrameAsync(-1);
        next.Click += async (_, _) => await StepSourceFrameAsync(1);
        frameButtons.Children.Add(previous);
        frameButtons.Children.Add(next);
        root.Children.Add(frameButtons);
        _time.Foreground = Brush.Parse("#C7DDF5");
        root.Children.Add(_time);
        root.Children.Add(_frameStatus);

        var markRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        void Mark(string label, Action action)
        {
            var b = new Button { Content = label };
            b.Click += (_, _) => action();
            markRow.Children.Add(b);
        }
        Mark("Set source In", () => { if (TryMarkingTime(out var time)) _sourceIn.Text = SourceMark(time); });
        Mark("Set source Out", () => { if (TryMarkingTime(out var time)) _sourceOut.Text = SourceMark(time); });
        Mark("Set record In", () =>
            _recordIn.Text = Format(_project().PlayheadSeconds));
        Mark("Set record Out", () =>
            _recordOut.Text = Format(_project().PlayheadSeconds));
        root.Children.Add(markRow);
        var markGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*"),
            ColumnSpacing = 8
        };
        void Field(string label, TextBox editor, int column)
        {
            var group = new StackPanel { Spacing = 3 };
            group.Children.Add(new TextBlock
            {
                Text = label, Foreground = Brush.Parse("#D1DFF0"), FontSize = 11
            });
            group.Children.Add(editor);
            Grid.SetColumn(group, column);
            markGrid.Children.Add(group);
        }
        Field("Source In", _sourceIn, 0);
        Field("Source Out", _sourceOut, 1);
        Field("Record In", _recordIn, 2);
        Field("Record Out", _recordOut, 3);
        root.Children.Add(markGrid);
        root.Children.Add(new TextBlock { Text = "Reusable source ranges & markers",
            FontWeight = FontWeight.Bold });
        root.Children.Add(new TextBlock
        {
            Text = "The source viewer displays original footage. Source corrections and channel mapping apply in the record timeline and export.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11
        });
        root.Children.Add(_annotationName);
        _sourceMarkers.ItemTemplate = new FuncDataTemplate<SourceMarker>((m, _) =>
            new TextBlock { Text = m is null ? "" : $"{m.Name} • {Format(m.Time)}" });
        _subclips.ItemTemplate = new FuncDataTemplate<SourceSubclip>((s, _) =>
            new TextBlock { Text = s is null ? "" : $"{s.Name} • {Format(s.In)} – {Format(s.Out)}" });
        var annotationButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        void AnnotationButton(Panel parent, string label, Action action)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 5, 3) };
            button.Click += (_, _) => action();
            parent.Children.Add(button);
        }
        AnnotationButton(annotationButtons, "Add marker at viewer", () => EditAnnotation(false, false));
        AnnotationButton(annotationButtons, "Save marked range as subclip", () => EditAnnotation(true, false));
        root.Children.Add(annotationButtons);
        root.Children.Add(new TextBlock { Text = "Source markers" });
        root.Children.Add(_sourceMarkers);
        var markerButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        AnnotationButton(markerButtons, "Go to marker", () =>
        {
            if (_sourceMarkers.SelectedItem is SourceMarker marker)
            {
                _seek.Value = Math.Clamp(marker.Time, _seek.Minimum, _seek.Maximum);
                RequestFrame(exact: true);
            }
        });
        AnnotationButton(markerButtons, "Delete marker", () => EditAnnotation(false, true));
        root.Children.Add(markerButtons);
        root.Children.Add(new TextBlock { Text = "Saved subclips" });
        root.Children.Add(_subclips);
        var subclipButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        AnnotationButton(subclipButtons, "Load range", LoadSubclip);
        AnnotationButton(subclipButtons, "Delete subclip", () => EditAnnotation(true, true));
        root.Children.Add(subclipButtons);
        root.Children.Add(new TextBlock
        {
            Text = "Target video/audio track", FontSize = 11,
            Foreground = Brush.Parse("#D1DFF0")
        });
        root.Children.Add(_track);
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9
        };
        void PlaceButton(string label, TimelineWorkflowEditing.PlacementMode mode)
        {
            var b = new Button { Content = label };
            b.Click += (_, _) => Commit(mode);
            tools.Children.Add(b);
        }
        PlaceButton("Insert (ripple)", TimelineWorkflowEditing.PlacementMode.Insert);
        PlaceButton("Overwrite", TimelineWorkflowEditing.PlacementMode.Overwrite);
        root.Children.Add(tools);
        _feedback.Foreground = Brush.Parse("#B0DDF4");
        root.Children.Add(_feedback);
        Content = new ScrollViewer { Content = root };
        Closing += (_, _) =>
        {
            _closing = true;
            _settle.Stop();
            _exactIdle.Stop();
            _sourceScrub?.Complete();
            _decode?.Cancel();
            _sourceFrames.Clear();
            _frame.Dispose();
            _ = DisposeExactFramesAsync();
        };
        Refresh(initial);
    }

    private void RefreshTrackList(EditorProject project)
    {
        var current = _track.SelectedItem as TimelineTrack;
        var initial = _sequenceId is null;
        var tracks = project.Tracks.Where((t, i) => t.Targeted && !project.LockedTracks[i]).ToArray();
        _track.ItemsSource = tracks;
        _track.SelectedItem = _sequenceId == project.ActiveSequenceId
            ? tracks.FirstOrDefault(t => t.Id == current?.Id)
            : initial ? tracks.FirstOrDefault(t => t.Kind == TimelineTrackKind.Video) ??
                tracks.FirstOrDefault() : null;
        if (_track.SelectedItem is null && !initial)
            _feedback.Text = "Destination unavailable. Explicitly choose a targeted unlocked track.";
    }

    internal void RefreshTracks()
    {
        if (_closing) return;
        var project = _project();
        if (_sequenceId != project.ActiveSequenceId) { Refresh(); return; }
        var updating = _updating;
        _updating = true;
        try { RefreshTrackList(project); }
        finally { _updating = updating; }
    }

    // Collection changes should not discard an unrelated source's marked range.
    internal void RefreshMediaSources()
    {
        if (_closing) return;
        var selected = _source.SelectedItem as MediaAsset;
        var sources = _project().Media.Where(m => m.HasVideo || m.HasAudio).ToArray();
        // A missing/removed selection is deliberately empty. A collection
        // refresh is not an explicit request to open some other recording.
        var latest = selected is null ? null : sources.FirstOrDefault(m => m.Id == selected.Id);
        if (!ReferenceEquals(selected, latest)) { Refresh(latest ?? selected); return; }
        var updating = _updating;
        _updating = true;
        try
        {
            // Avoid a redundant rebind when a source annotation changed but
            // the collection itself did not. Selection events must not reset
            // the active source's marks, record range or scrub position.
            if (_source.ItemsSource is not IEnumerable<MediaAsset> previous || !previous.SequenceEqual(sources))
            {
                _source.ItemsSource = sources;
                _source.SelectedItem = latest;
            }
        }
        finally { _updating = updating; }
        RefreshAnnotations();
    }

    internal void Refresh(MediaAsset? preferred = null)
    {
        if (_closing) return;
        var project = _project();
        _updating = true;
        try
        {
            var id = preferred?.Id ?? (_source.SelectedItem as MediaAsset)?.Id;
            // Offline sources retain their annotations and remain explicitly
            // selectable. Never substitute unrelated footage for a requested ID.
            var sources = project.Media.Where(m => m.HasVideo || m.HasAudio).ToArray();
            _source.ItemsSource = sources;
            _source.SelectedItem = MediaLibraryService.ResolveSourceSelection(sources, id);
            RefreshTrackList(project);
            if (_sequenceId != project.ActiveSequenceId || preferred is not null)
            {
                _recordIn.Text = Format(project.PlayheadSeconds);
                _recordOut.Text = "";
                _sequenceId = project.ActiveSequenceId;
            }
            if (_source.SelectedItem is MediaAsset source)
            {
                _seek.Value = 0;
                _seek.Maximum = Math.Max(.001, source.DurationSeconds - .001);
                _sourceIn.Text = SourceMark(0);
                _sourceOut.Text = SourceMark(Math.Min(5, source.DurationSeconds));
            }
            else
            {
                _sourceIn.Text = _sourceOut.Text = "";
                _feedback.Text = "Requested source is not in this project; select a source explicitly.";
            }
        }
        finally { _updating = false; }
        RefreshAnnotations();
        RequestFrame();
    }

    internal void MatchSource(MediaAsset media, double sourceTime, byte[]? verifiedPixels = null)
    {
        Refresh(media);
        _updating = true;
        try
        {
            _seek.Maximum = Math.Max(_seek.Maximum, sourceTime);
            _seek.Value = Math.Clamp(sourceTime, 0, _seek.Maximum);
        }
        finally { _updating = false; }
        _sourceIn.Text = sourceTime.ToString("R", CultureInfo.InvariantCulture);
        _sourceOut.Text = "";
        if (verifiedPixels is not null && verifiedPixels.Length == FfmpegMediaService.FrameByteCount)
        {
            _settle.Stop();
            _sourceScrub?.Complete();
            _decode?.Cancel();
            _decode = null;
            _sourceScrub = null;
            _time.Text = $"{media.Name}   {Format(sourceTime)} / {Format(media.DurationSeconds)}";
            _verifiedIdentity = _displayedIdentity = SourceIdentity(media);
            _verifiedSourceTime = sourceTime;
            _verifiedRequest = _seek.Value;
            PresentSourcePixels(verifiedPixels, exact: true);
            _frameStatus.Text = $"Verified source frame: {sourceTime:0.000000}s";
        }
        else RequestFrame(exact: true);
    }

    private void RefreshAnnotations()
    {
        var media = _source.SelectedItem as MediaAsset;
        var markerId = (_sourceMarkers.SelectedItem as SourceMarker)?.Id;
        var subclipId = (_subclips.SelectedItem as SourceSubclip)?.Id;
        var markers = media?.SourceSettings.MarkerList.OrderBy(m => m.Time).ToArray()
            ?? Array.Empty<SourceMarker>();
        var subclips = media?.SourceSettings.SubclipList.OrderBy(s => s.In).ToArray()
            ?? Array.Empty<SourceSubclip>();
        _sourceMarkers.ItemsSource = markers;
        _subclips.ItemsSource = subclips;
        _sourceMarkers.SelectedItem = markers.FirstOrDefault(m => m.Id == markerId);
        _subclips.SelectedItem = subclips.FirstOrDefault(s => s.Id == subclipId);
    }

    private void EditAnnotation(bool subclip, bool delete)
    {
        if (_source.SelectedItem is not MediaAsset media ||
            !_project().Media.Contains(media))
        {
            _feedback.Text = "Select current source media first."; return;
        }
        var settings = media.SourceSettings;
        if (delete)
        {
            if (subclip && _subclips.SelectedItem is SourceSubclip selected)
                settings = settings with { Subclips = settings.SubclipList.Where(s => s.Id != selected.Id).ToArray() };
            else if (!subclip && _sourceMarkers.SelectedItem is SourceMarker marker)
                settings = settings with { Markers = settings.MarkerList.Where(m => m.Id != marker.Id).ToArray() };
            else { _feedback.Text = "Select the annotation to delete."; return; }
        }
        else
        {
            var name = (_annotationName.Text ?? "").Trim();
            if (name.Length == 0) { _feedback.Text = "Enter a marker or subclip name."; return; }
            var id = Guid.NewGuid().ToString("N");
            if (subclip)
            {
                var from = Read(_sourceIn);
                var to = Read(_sourceOut);
                if (!from.HasValue || !to.HasValue)
                { _feedback.Text = "Set both source In and Out first."; return; }
                settings = settings with
                {
                    Subclips = settings.SubclipList.Append(new SourceSubclip(id, name,
                        from.Value, to.Value)).ToArray()
                };
            }
            else
            {
                if (!TryMarkingTime(out var time)) return;
                settings = settings with
                {
                    Markers = settings.MarkerList.Append(new SourceMarker(id, name, time)).ToArray()
                };
            }
        }
        if (!SourceMediaSettings.IsValid(settings, media.DurationSeconds,
            media.HasVideo, media.HasAudio, media.AudioChannelLayout))
        {
            _feedback.Text = "Invalid range, name or annotation limit. Ranges must be within the source.";
            return;
        }
        _annotationsChanged(media, settings);
        RefreshAnnotations();
        _feedback.Text = delete ? "Source annotation deleted." : "Source annotation saved with the project.";
    }

    private void LoadSubclip()
    {
        if (_subclips.SelectedItem is not SourceSubclip subclip) return;
        _sourceIn.Text = SourceMark(subclip.In);
        _sourceOut.Text = SourceMark(subclip.Out);
        _recordIn.Text = Format(_project().PlayheadSeconds);
        _recordOut.Text = "";
        _seek.Value = Math.Clamp(subclip.In, _seek.Minimum, _seek.Maximum);
        RequestFrame(exact: true);
        _feedback.Text = $"Loaded '{subclip.Name}'. Choose a destination and insert or overwrite.";
    }

    private static string SourceIdentity(MediaAsset media)
    {
        if (string.IsNullOrWhiteSpace(media.FilePath)) return media.Id + ":missing";
        var file = new FileInfo(media.FilePath);
        return FormattableString.Invariant($"{media.Id.Length}:{media.Id}:{media.FilePath.Length}:{media.FilePath}:{media.SourceGeneration}:{(file.Exists ? file.Length : -1)}:{file.LastWriteTimeUtc.Ticks}");
    }

    private bool TryMarkingTime(out double time)
    {
        time = _seek.Value;
        if (_source.SelectedItem is not MediaAsset media) return false;
        // Offline/audio annotations and manually typed marks remain time-based.
        if (!media.HasVideo || media.IsMissing) return true;
        if (_verifiedIdentity == SourceIdentity(media) && _verifiedSourceTime is double verified &&
            _verifiedRequest.Equals(_seek.Value))
        {
            time = verified;
            return true;
        }
        // The previous same-source image may still be displayed during a
        // seek. Never silently mark that image using an unrelated cursor.
        _feedback.Text = "Wait for the verified frame, then mark again; or enter a source time directly.";
        RequestFrame(exact: true);
        return false;
    }

    private async Task DisposeExactFramesAsync()
    {
        await _decodeGate.WaitAsync();
        try { _exactFrames.Dispose(); }
        finally { _decodeGate.Release(); }
    }

    private void RequestFrame(bool exact = false)
    {
        if (_closing) return;
        if (exact) _settle.Stop();
        var media = _source.SelectedItem as MediaAsset;
        _time.Text = media is null ? "Select a source" :
            $"{media.Name}   {Format(_seek.Value)} / {Format(media.DurationSeconds)}";
        _frameStatus.Text = "Loading source frame…";
        if (media is null || media.IsMissing || !media.HasVideo)
        {
            _frameStatus.Text = media?.IsMissing == true
                ? "Source offline — markers and subclips remain editable; relink to preview or insert."
                : "No video source available.";
            _sourceScrub?.Complete();
            _decode?.Cancel();
            _sourceFrames.Clear();
            _sourceScrubPath = null;
            _verifiedIdentity = _displayedIdentity = null;
            _verifiedSourceTime = null;
            _image.IsVisible = false;
            return;
        }

        // StartVideo's established Source/Record preview cadence is 30 FPS.
        // This is a monitoring frame key; source In/Out retain the exact
        // user-entered source time and are NOT quantized to the viewer.
        var target = (int)Math.Clamp(
            Math.Round(_seek.Value * FfmpegMediaService.PreviewFps),
            0, int.MaxValue);
        var path = media.FilePath;
        var identity = SourceIdentity(media);
        if (_displayedIdentity != identity) _image.IsVisible = false;
        if (_image.IsVisible && _verifiedIdentity == identity && _verifiedRequest.Equals(_seek.Value) &&
            _verifiedSourceTime.HasValue)
        {
            _frameStatus.Text = $"Verified source frame: {_verifiedSourceTime.Value:0.000000}s";
            return;
        }
        _verifiedIdentity = null;
        _verifiedSourceTime = null;
        if (!string.Equals(path, _sourceScrubPath,
            StringComparison.OrdinalIgnoreCase) || _sourceScrubIdentity != identity)
        {
            _sourceScrub?.Complete();
            _decode?.Cancel();
            _sourceFrames.Clear();
            _sourceAccess = 0;
            _sourceScrubPath = path;
            _sourceScrubIdentity = identity;
        }

        if (!exact && !GraphicOverlayService.IsImageFile(path))
        {
            _settle.Stop();
            _settle.Start();
        }

        // A static-image source never benefits from a persistent video
        // pipe. Retain the established exact single-frame decoder.
        if (exact || GraphicOverlayService.IsImageFile(path))
        {
            _sourceScrub?.Complete();
            _decode?.Cancel();
            var stillCancel = new CancellationTokenSource();
            _decode = stillCancel;
            _ = ShowStaticFrameAsync(media, identity, _seek.Value, stillCancel);
            return;
        }

        if (_sourceFrames.TryGetValue(target, out var cached))
        {
            _sourceFrames[target] = (cached.Pixels, ++_sourceAccess);
            if (_sourceScrub?.RetargetCached(target) != true)
            {
                _sourceScrub?.Complete();
                _decode?.Cancel();
            }
            _displayedIdentity = identity;
            PresentSourcePixels(cached.Pixels);
            return;
        }

        if (_decode is { IsCancellationRequested: false } &&
            _sourceScrub?.TryRetarget(target) == true)
        {
            RendererProfiler.Observe("Source monitor decoder reused", 1);
            return;
        }

        _sourceScrub?.Complete();
        _decode?.Cancel();
        var finalFrame = (int)Math.Clamp(
            Math.Ceiling(media.DurationSeconds * FfmpegMediaService.PreviewFps) - 1,
            target, int.MaxValue);
        var window = ScrubDecoderSession.Plan(target, -1, finalFrame,
            24, AdaptivePreviewPolicy.HighMemoryPressure());
        var session = new ScrubDecoderSession(window, target);
        var cancel = new CancellationTokenSource();
        _sourceScrub = session;
        _decode = cancel;
        // FFmpeg process startup, pipe reads and backpressure run away
        // from Avalonia's input dispatcher during continuous slider drags.
        // Always run the async body's finally even when cancellation wins
        // before the thread-pool dispatcher begins execution.
        _ = Task.Run(() => StreamSourceFramesAsync(path, session, cancel));
    }

    private void PresentSourcePixels(byte[] pixels, bool exact = false)
    {
        if (_closing || pixels.Length < FfmpegMediaService.FrameByteCount)
            return;
        using var locked = _frame.Lock();
        var rowWidth = FfmpegMediaService.PreviewWidth * 4;
        for (var y = 0; y < FfmpegMediaService.PreviewHeight; y++)
            Marshal.Copy(pixels, y * rowWidth,
                IntPtr.Add(locked.Address, y * locked.RowBytes), rowWidth);
        if (_source.SelectedItem is MediaAsset current) _displayedIdentity = SourceIdentity(current);
        _image.IsVisible = true;
        _frameStatus.Text = exact ? "Source frame ready" : "Source preview ready (30 fps sampling)";
        _image.InvalidateVisual();
    }

    private void CacheSourceFrame(int frame, byte[] pixels)
    {
        _sourceFrames[frame] = (pixels, ++_sourceAccess);
        while (_sourceFrames.Count > MaximumSourceStills)
        {
            var oldest = _sourceFrames.MinBy(entry => entry.Value.Access);
            _sourceFrames.Remove(oldest.Key);
        }
    }

    private async Task StepSourceFrameAsync(int direction)
    {
        if (_closing || _source.SelectedItem is not MediaAsset media ||
            media.IsMissing || !media.HasVideo || media.IsStillImage) return;
        _settle.Stop();
        _sourceScrub?.Complete();
        _decode?.Cancel();
        var cancel = new CancellationTokenSource();
        _decode = cancel;
        var token = cancel.Token;
        var desired = _seek.Value;
        var identity = SourceIdentity(media);
        try
        {
            _frameStatus.Text = "Resolving adjacent source timestamp…";
            await _decodeGate.WaitAsync(token);
            double? adjacent;
            try
            {
                adjacent = await FfmpegMediaService.ProbeAdjacentVideoFrameTimeAsync(
                    media, desired, direction, token);
            }
            finally { _decodeGate.Release(); }
            if (_closing || token.IsCancellationRequested || !ReferenceEquals(_decode, cancel) ||
                !ReferenceEquals(_source.SelectedItem, media) || identity != SourceIdentity(media)) return;
            if (adjacent is not double time)
            {
                _frameStatus.Text = "No verified adjacent source frame in the available timestamp window.";
                return;
            }
            _updating = true;
            try
            {
                _seek.Maximum = Math.Max(_seek.Maximum, time);
                _seek.Value = time;
            }
            finally { _updating = false; }
            _decode = null;
            RequestFrame(exact: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closing && !token.IsCancellationRequested && ReferenceEquals(_decode, cancel))
                _frameStatus.Text = "Source frame step failed: " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_decode, cancel)) _decode = null;
            cancel.Dispose();
        }
    }

    private async Task ShowStaticFrameAsync(MediaAsset media, string identity, double seconds,
        CancellationTokenSource cancel)
    {
        var token = cancel.Token;
        try
        {
            await Task.Delay(65, token);
            await _decodeGate.WaitAsync(token);
            try
            {
                if (identity != SourceIdentity(media)) return;
                TrimSourceFrameCache.DecodedSourceFrame? verified;
                if (GraphicOverlayService.IsImageFile(media.FilePath))
                {
                    var pixels = await FfmpegMediaService.DecodeStillAsync(media.FilePath, 0, token, exactSource: true);
                    verified = pixels is null ? null : new TrimSourceFrameCache.DecodedSourceFrame(pixels, 0);
                }
                else verified = await _exactFrames.ReadFrameAsync(media, seconds, token);
                if (!_closing && !token.IsCancellationRequested && ReferenceEquals(_decode, cancel) &&
                    ReferenceEquals(_source.SelectedItem, media) && identity == SourceIdentity(media))
                {
                    if (verified is not null && verified.Pixels.Length >= FfmpegMediaService.FrameByteCount)
                    {
                        _verifiedIdentity = _displayedIdentity = identity;
                        _verifiedRequest = seconds;
                        _verifiedSourceTime = verified.Time;
                        PresentSourcePixels(verified.Pixels, exact: true);
                        _frameStatus.Text = $"Verified source frame: {verified.Time:0.000000}s · cursor {seconds:0.000000}s";
                    }
                    else _frameStatus.Text = "Source frame unavailable; previous image retained.";
                }
            }
            finally { _decodeGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closing && !token.IsCancellationRequested && ReferenceEquals(_decode, cancel))
                _frameStatus.Text = "Source preview failed: " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_decode, cancel)) _decode = null;
            cancel.Dispose();
        }
    }

    private async Task StreamSourceFramesAsync(string path,
        ScrubDecoderSession session, CancellationTokenSource cancel)
    {
        var token = cancel.Token;
        Process? process = null;
        Task<string>? errors = null;
        try
        {
            await Task.Delay(35, token);
            await _decodeGate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                var count = session.LastFrame - session.FirstFrame + 1;
                var start = session.FirstFrame /
                    (double)FfmpegMediaService.PreviewFps;
                process = FfmpegMediaService.StartVideo(path, start,
                    count / (double)FfmpegMediaService.PreviewFps,
                    singleFrame: false);
                using var interrupt = token.Register(() =>
                    FfmpegMediaService.Kill(process));
                errors = ChildProcess.ReadTailAsync(process.StandardError,
                    ChildProcess.ErrorTailChars);
                for (var index = 0; index < count; index++)
                {
                    if (!await session.BeforeReadAsync(index, token))
                        break;
                    var retain = session.ShouldRetain(index);
                    var pixels = retain
                        ? new byte[FfmpegMediaService.FrameByteCount]
                        : ArrayPool<byte>.Shared.Rent(FfmpegMediaService.FrameByteCount);
                    try
                    {
                        try
                        {
                            await ScrubProcessWatchdog.ReadFrameAsync(process,
                                pixels.AsMemory(0, FfmpegMediaService.FrameByteCount),
                                token);
                        }
                        catch (EndOfStreamException) { break; }
                        if (!session.ShouldRetain(index)) continue;
                        var sourceFrame = session.FirstFrame + index;
                        // Always copy a pooled buffer before the asynchronous
                        // UI callback can outlive the owning read operation.
                        var stable = retain ? pixels :
                            pixels.AsSpan(0, FfmpegMediaService.FrameByteCount).ToArray();
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (_closing || token.IsCancellationRequested ||
                                !ReferenceEquals(_decode, cancel) ||
                                !string.Equals(_sourceScrubPath, path,
                                    StringComparison.OrdinalIgnoreCase))
                                return;
                            CacheSourceFrame(sourceFrame, stable);
                            var wanted = (int)Math.Round(
                                _seek.Value * FfmpegMediaService.PreviewFps);
                            if (wanted == sourceFrame)
                            {
                                PresentSourcePixels(stable);
                                session.MarkPresented(sourceFrame);
                            }
                        }).GetTask();
                    }
                    finally
                    {
                        if (!retain) ArrayPool<byte>.Shared.Return(pixels);
                    }
                }
            }
            finally { _decodeGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_closing && !token.IsCancellationRequested && ReferenceEquals(_decode, cancel))
                    {
                        _image.IsVisible = false;
                        _frameStatus.Text = "Source scrub preview failed: " + ex.Message;
                    }
                });
        }
        finally
        {
            session.Complete();
            FfmpegMediaService.Kill(process);
            if (errors is not null)
            {
                try { await errors; } catch (IOException) { }
                catch (ObjectDisposedException) { }
            }
            process?.Dispose();
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_decode, cancel))
                {
                    if (!_closing && !token.IsCancellationRequested && !_image.IsVisible &&
                        _frameStatus.Text == "Loading source frame…")
                        _frameStatus.Text = "Requested source frame unavailable.";
                    _decode = null;
                    _sourceScrub = null;
                }
                cancel.Dispose();
            });
        }
    }

    private void Commit(TimelineWorkflowEditing.PlacementMode mode)
    {
        if (_source.SelectedItem is not MediaAsset media ||
            _track.SelectedItem is not TimelineTrack track)
        {
            _feedback.Text = "Choose source media and target track."; return;
        }
        try
        {
            var current = _project();
            var latest = current.Media.FirstOrDefault(m => m.Id == media.Id);
            if (latest is null || latest.IsMissing)
                throw new InvalidOperationException("Source is offline or removed; relink before placing media.");
            if (!ReferenceEquals(media, latest))
            {
                Refresh(latest);
                throw new InvalidOperationException("Source changed. Review its new marks before placing media.");
            }
            media = latest;
            if (_sequenceId != current.ActiveSequenceId)
                throw new InvalidOperationException("Sequence changed; refresh the source monitor before placing media.");
            var index = current.Tracks.FindIndex(t => t.Id == track.Id && t.Targeted);
            if (index < 0 || current.LockedTracks[index])
                throw new InvalidOperationException("Choose a currently targeted unlocked destination track.");
            var placement = TimelineWorkflowEditing.ResolveThreePoint(
                Read(_sourceIn), Read(_sourceOut), Read(_recordIn), Read(_recordOut),
                media.DurationSeconds, current.FrameRate);
            _place(media, index, placement, mode);
            _recordIn.Text = Format(placement.RecordOut);
            _recordOut.Text = "";
            _feedback.Text = $"{mode} edit placed at {Format(placement.RecordIn)} " +
                $"for {placement.Duration:0.###} seconds.";
        }
        catch (Exception ex) { _feedback.Text = ex.Message; }
    }
}
