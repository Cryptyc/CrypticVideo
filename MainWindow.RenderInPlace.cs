using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private bool _renderInPlaceHandover;
    private long _renderInPlaceHandoverSerial;

    private void RestoreSavedPrerenderRegions()
    {
        var sequence = _project.ActiveSequence;
        var regions = ManualPrerenderRange.Normalize(sequence.PrerenderRegions,
            sequence.DurationSeconds, sequence.Settings.FrameRate);
        // Keep the requested ranges in the editable model. Temporary
        // shortening/undo must not permanently erase a pre-render request.
        if (_renderCache.Enabled) _renderCache.SetManualRanges(regions);
        _renderCache.SetManualViewerBypass(_viewerBypassEffects);
    }

    private void SavePrerenderRegions(IEnumerable<ManualPrerenderRange> regions,
        ManualPrerenderRange? retry = null)
    {
        var next = regions.OrderBy(r => r.FirstFrame).ToArray();
        CancelRenderCachePlanning();
        if (_renderCache.Enabled) _renderCache.SetManualRanges(next, retry);
        var saved = _project.ActiveSequence.PrerenderRegions;
        if (!saved.SequenceEqual(next))
        {
            saved.Clear();
            saved.AddRange(next);
            // Save/autosave captures use the revision to detect edits made
            // while a previous asynchronous save is in progress.
            _projectEditState.InvalidateRender();
            MarkDocumentDirty();
        }
        InvalidateRenderCacheStills();
        RequestRenderCacheSchedule();
        QueueStillPreview();
    }

    private ManualPrerenderRange[] AddPrerenderRegion(ManualPrerenderRange request)
    {
        var sequence = _project.ActiveSequence;
        var existing = ManualPrerenderRange.Normalize(sequence.PrerenderRegions,
            sequence.DurationSeconds, sequence.Settings.FrameRate);
        // Exact same frame bounds replace quality or retry that region.
        var next = existing.Where(r => r.FirstFrame != request.FirstFrame ||
            r.EndFrame != request.EndFrame).Append(request).OrderBy(r => r.FirstFrame).ToArray();
        if (next.Length > ManualPrerenderRange.MaximumRegions ||
            next.Sum(r => r.LastTile - r.FirstTile + 1) > ManualPrerenderRange.MaximumTotalTiles)
            throw new ArgumentException("Up to 8 regions and 64 distinct tiles are supported.");
        if (next.Zip(next.Skip(1)).Any(p => ManualPrerenderRange.Overlaps(p.First, p.Second)))
            throw new ArgumentException("This range overlaps an existing 180-frame cache tile. Restore that region first or choose a separate tile range.");
        return next;
    }
    private bool RendererTransitionBusy => _renderInPlaceHandover || _gpuCompositeChanging ||
        _nativeGpuChanging || _d3dInteropChanging || _clipIntermediateCancel is not null ||
        _embeddedHdr is not null || _embeddedHdrPreparation is not null || !_embeddedHdrRetirement.IsCompleted;

    private void UpdateRendererTransitionButtons()
    {
        UpdateGpuCompositeButton();
        UpdateNativeGpuButton();
        UpdateD3D11InteropButton();
    }

    private async void RenderInPlace_Click(object? sender, RoutedEventArgs e)
    {
        if (_closing || _project.Clips.Count == 0)
        {
            SetStatus("Add timeline media before pre-rendering.");
            return;
        }
        if (!_renderCache.Enabled)
        {
            SetStatus("Enable the viewer Cache button before using Render in Place.");
            return;
        }
        if (RendererTransitionBusy)
        {
            SetStatus("Finish the current GPU operation before pre-rendering.");
            return;
        }
        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var revision = _revision;
        var duration = project.ActiveSequence.DurationSeconds;
        var selected = project.Clips.Where(c => Timeline.SelectedClipIds.Contains(c.Id)).ToArray();
        var start = selected.Length > 0 ? selected.Min(c => c.Start) :
            Math.Min(project.PlayheadSeconds, Math.Max(0, duration - 1 / project.FrameRate));
        var end = selected.Length > 0 ? selected.Max(c => c.Start + c.Duration) :
            Math.Min(duration, start + 6);
        var dialog = new Window
        {
            Title = "Render in Place — CrypticVideo",
            Width = 570, Height = 530, MinWidth = 480, MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#171B24")
        };
        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 9 };
        panel.Children.Add(new TextBlock { Text = "NON-DESTRUCTIVE PRE-RENDER",
            FontSize = 17, FontWeight = FontWeight.Bold });
        panel.Children.Add(new TextBlock { Text =
            selected.Length > 0 ? $"Selected {selected.Length} clips — render their full visible timeline span." :
                "Enter a timeline range in seconds.", TextWrapping = TextWrapping.Wrap });
        var from = new TextBox { Text = start.ToString("R", CultureInfo.InvariantCulture) };
        var to = new TextBox { Text = Math.Min(end, duration).ToString("R", CultureInfo.InvariantCulture) };
        var handles = new TextBox { Text = "0" };
        var quality = new ComboBox { ItemsSource = new[] {
            NativeGpuPrerender.PlaybackEnabled ? "960 × 540 — GPU H264 playback" : "960 × 540 — lossless preview", "1920 × 1080 — lossless HD",
            NativeGpuPrerender.HdrEnabled ? "3840 × 2160 — HDR eligible Main10 / SDR lossless" : "3840 × 2160 — lossless 4K" }, SelectedIndex = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        void Field(string label, Control control)
        {
            panel.Children.Add(new TextBlock { Text = label });
            panel.Children.Add(control);
        }
        Field("Start (seconds)", from);
        Field("End (seconds, exclusive)", to);
        Field("Context handles on each side (timeline frames, 0–600)", handles);
        Field("Render quality", quality);
        panel.Children.Add(new TextBlock { Text =
            "Renders the visible SDR composite including layers, nested sequences and effects. " +
            "Uses canonical effects (temporary FX bypass is never baked). Playback follows proxy selection; HD/4K uses originals. " +
            "Audio and export remain live. Cache tiles can extend " +
            "past your range; cache size limits apply. Original edits are never replaced. " +
            (NativeGpuPrerender.HdrEnabled ?
                "Eligible HDR HD/4K tiles are validated lossy Main10, not lossless masters. The native HDR viewer can use a complete short cached sequence; normal SDR playback stays separate. " : "") +
            (NativeGpuPrerender.PlaybackEnabled ?
                    "Experimental native H264 playback is lossy and 540p only. Failed GPU tiles stay live; ordinary SDR HD/4K inspection remains lossless. " +
                    "Use Toggle GPU Pre-render Playback for a complete short sequence." :
                NativeGpuPrerender.Enabled ?
                    "Experimental GPU compositing is preferred for eligible tiles; unsupported or rejected tiles use FFmpeg. " +
                    "Native GPU display is stopped while the cache is used." :
                    "Software preview is used; native GPU display is stopped."),
            TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B6E1FF") };
        panel.Children.Add(message);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var cancel = new Button { Content = "Cancel" };
        var render = new Button { Content = "Render in Place" };
        buttons.Children.Add(cancel); buttons.Children.Add(render); panel.Children.Add(buttons);
        dialog.Content = new ScrollViewer { Content = panel };
        ManualPrerenderRange? request = null;
        cancel.Click += (_, _) => dialog.Close();
        render.Click += (_, _) =>
        {
            try
            {
                if (!double.TryParse(from.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ||
                    !double.TryParse(to.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ||
                    !int.TryParse(handles.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
                    throw new ArgumentException("Enter numeric seconds and an integer handle count.");
                var width = quality.SelectedIndex switch { 0 => 960, 2 => 3840, _ => 1920 };
                request = ManualPrerenderRange.Create(a, b, duration,
                    project.SequenceSettings.FrameRate, h, width);
                _ = AddPrerenderRegion(request);
                dialog.Close();
            }
            catch (ArgumentException ex) { request = null; message.Text = ex.Message; }
        };
        try
        {
            await dialog.ShowDialog(this);
            if (request is null || _closing || !ReferenceEquals(project, _project) ||
                project.ActiveSequenceId != sequenceId || _revision != revision ||
                !_renderCache.Enabled) return;
            if (RendererTransitionBusy) { SetStatus("A GPU operation is already active."); return; }
            _renderInPlaceHandover = true;
            UpdateRendererTransitionButtons();
            var ownership = _renderCache.ManualGeneration;
            var handoverSerial = ++_renderInPlaceHandoverSerial;
            bool StillCurrent() => !_closing && ReferenceEquals(project, _project) &&
                project.ActiveSequenceId == sequenceId && _revision == revision &&
                _renderCache.Enabled && ownership == _renderCache.ManualGeneration &&
                handoverSerial == _renderInPlaceHandoverSerial;
            try
            {
                _ = CapturePreviewSequence(canonical: true);
                PausePlayback();
                _gpuAdvancedPreparationCancel?.Cancel();
                await StopGpuCompositingAsync();
                if (!StillCurrent()) return;
                await StopNativeGpuVideoAsync();
                if (!StillCurrent()) return;
                if (_d3dInteropPreview is { } diagnostic)
                    await diagnostic.StopAsync();
                if (_d3dInteropNotice is not null) _d3dInteropNotice.IsVisible = false;
                if (!StillCurrent()) return;
                PausePlayback(); // A play command during teardown must not own the viewer.
                _renderCache.SetManualViewerBypass(_viewerBypassEffects);
                SavePrerenderRegions(AddPrerenderRegion(request), request);
                SetStatus($"Pre-render requested: {request.Width}×{request.Height}, " +
                    $"{request.LastTile - request.FirstTile + 1} cache tiles. " +
                    "Use Workflow → Manage Pre-render Regions.");
            }
            finally
            {
                _renderInPlaceHandover = false;
                UpdateRendererTransitionButtons();
            }
        }
        catch (Exception ex) { SetStatus("Unable to pre-render: " + ex.Message); }
    }

    private async void PreRenderStatus_Click(object? sender, RoutedEventArgs e)
    {
        var project = _project;
        var sequence = project.ActiveSequence;
        var window = new Window { Title = "Manage Pre-render Regions", Width = 690, Height = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 9 };
        window.Content = new ScrollViewer { Content = panel };
        bool Current() => !_closing && ReferenceEquals(project, _project) &&
            ReferenceEquals(sequence, _project.ActiveSequence);
        ManualPrerenderRange[] displayed = Array.Empty<ManualPrerenderRange>();
        var controls = new Dictionary<ManualPrerenderRange, (ProgressBar Progress, TextBlock State, Button Retry)>();
        bool initialized = false;
        void Refresh()
        {
            if (!Current()) { window.Close(); return; }
            var regions = sequence.PrerenderRegions.ToArray();
            var statuses = _renderCache.ManualRegionStatuses.ToDictionary(s => s.Range);
            void Update(ManualPrerenderRange range, ProgressBar progress, TextBlock state, Button retry)
            {
                statuses.TryGetValue(range, out var status);
                int ready = status?.Ready ?? 0;
                progress.Value = ready;
                retry.IsEnabled = _renderCache.Enabled;
                state.Text = !_renderCache.Enabled ? "Cache disabled" :
                    $"{ready}/{range.LastTile - range.FirstTile + 1} ready · {status?.Rendering ?? 0} rendering · {status?.Failed ?? 0} failed" +
                    (status?.Failure is { } failure ? "\n" + failure : "");
            }
            if (initialized && displayed.SequenceEqual(regions))
            {
                foreach (var pair in controls)
                    Update(pair.Key, pair.Value.Progress, pair.Value.State, pair.Value.Retry);
                return;
            }
            initialized = true;
            displayed = regions;
            controls.Clear();
            panel.Children.Clear();
            panel.Children.Add(new TextBlock { Text = "PRE-RENDER REGIONS — " + sequence.Name,
                FontWeight = FontWeight.Bold, FontSize = 17 });
            foreach (var range in regions)
            {
                var row = new StackPanel { Spacing = 5 };
                row.Children.Add(new TextBlock
                {
                    Text = $"{range.FirstFrame / range.Rate.Value:0.000} – {range.EndFrame / range.Rate.Value:0.000}s  |  {range.Width}×{range.Height}",
                    FontWeight = FontWeight.Bold
                });
                int total = range.LastTile - range.FirstTile + 1;
                var progress = new ProgressBar { Minimum = 0, Maximum = total, Height = 8 };
                var state = new TextBlock { TextWrapping = TextWrapping.Wrap };
                row.Children.Add(progress);
                row.Children.Add(state);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var restore = new Button { Content = "Restore original" };
                restore.Click += (_, _) =>
                {
                    if (!Current()) return;
                    PausePlayback();
                    SavePrerenderRegions(sequence.PrerenderRegions.Where(r => r != range));
                    Refresh();
                };
                var retry = new Button { Content = "Retry / revalidate", IsEnabled = _renderCache.Enabled };
                retry.Click += (_, _) =>
                {
                    if (!Current()) return;
                    PausePlayback();
                    SavePrerenderRegions(sequence.PrerenderRegions, range);
                    Refresh();
                };
                controls.Add(range, (progress, state, retry));
                Update(range, progress, state, retry);
                actions.Children.Add(restore); actions.Children.Add(retry); row.Children.Add(actions);
                panel.Children.Add(new Border { Padding = new Thickness(10), BorderThickness = new Thickness(1),
                    BorderBrush = Brush.Parse("#556070"), Child = row });
            }
            if (sequence.PrerenderRegions.Count == 0)
                panel.Children.Add(new TextBlock { Text = "No pre-render regions in this sequence." });
            var close = new Button { Content = "Close" };
            close.Click += (_, _) => window.Close();
            panel.Children.Add(close);
        }
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        timer.Tick += (_, _) => Refresh();
        Refresh();
        timer.Start();
        try { await window.ShowDialog(this); }
        finally { timer.Stop(); }
    }

    private void RestorePreRender_Click(object? sender, RoutedEventArgs e)
    {
        if (_renderInPlaceHandover)
        {
            ++_renderInPlaceHandoverSerial;
            SetStatus("Pre-render handover cancelled.");
            return;
        }
        if (_project.ActiveSequence.PrerenderRegions.Count == 0)
        {
            SetStatus("No explicit pre-render to restore.");
            return;
        }
        PausePlayback();
        SavePrerenderRegions(Array.Empty<ManualPrerenderRange>());
        SetStatus("All regions restored to original live edits; ordinary cache remains available.");
    }
}
