using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private CancellationTokenSource? _clipIntermediateCancel;
    private readonly Dictionary<string, ClipIntermediatePreview> _clipIntermediates = new();
    private Models.EditorProject? _clipIntermediateProject;
    private string? _clipIntermediateSequence;
    private const int MaximumClipIntermediates = 64;

    private void ReleaseClipIntermediates()
    {
        _scrubSnapshots.Clear();
        ++_scrubIntermediateEpoch;
        foreach (var intermediate in _clipIntermediates.Values) intermediate.Dispose();
        _clipIntermediates.Clear();
        _clipIntermediateProject = null;
        _clipIntermediateSequence = null;
    }

    private RenderSequence ApplyClipIntermediates(RenderSequence source)
    {
        if (_clipIntermediates.Count == 0) return source;
        if (!ReferenceEquals(_clipIntermediateProject, _project) ||
            _clipIntermediateSequence != _project.ActiveSequenceId)
        {
            ReleaseClipIntermediates();
            return source;
        }
        var compatible = new Dictionary<string, ClipIntermediateReference>();
        if (!TemporalVideoHistory.HasClockEffects(source))
            foreach (var c in source.Clips)
                if (!c.IsAudio && _clipIntermediates.TryGetValue(c.ClipId, out var preview) &&
                    preview.TryMap(source, c, out var reference) && reference is not null)
                    compatible[c.ClipId] = reference;
        // Keep temporarily incompatible entries for undo/redo and cancelled trims.
        if (_viewerBypassEffects || compatible.Count == 0) return source;
        return source with { Clips = source.Clips.Select(c =>
            !c.IsAudio && compatible.TryGetValue(c.ClipId, out var reference)
                ? c with { PreviewIntermediate = reference } : c).ToArray() };
    }

    private void RestoreClipIntermediate_Click(object? sender, RoutedEventArgs e)
    {
        if (_closing || RendererTransitionBusy) return;
        PausePlayback();
        ReleaseClipIntermediates();
        _projectEditState.InvalidateRender();
        InvalidateRenderCacheStills();
        RequestRenderCacheSchedule();
        QueueStillPreview();
        SetStatus("Independent clip previews restored to original live edits; saved media files retained.");
    }

    private async void RenderClipIntermediate_Click(object? sender, RoutedEventArgs e)
    {
        try { await RenderClipIntermediateAsync(); }
        catch (Exception ex) { if (!_closing) await ShowMessageAsync("Clip intermediate failed", ex.Message); }
    }

    private async Task RenderClipIntermediateAsync()
    {
        if (_clipIntermediateCancel is { } running) { running.Cancel(); return; }
        if (_closing || RendererTransitionBusy) return;
        var origin = _project;
        var id = origin.ActiveSequenceId;
        var revision = _revision;
        bool Current() => !_closing && ReferenceEquals(origin, _project) &&
            id == origin.ActiveSequenceId && revision == _revision;
        var snapshot = CapturePreviewSequence(canonical: true);
        var selected = snapshot.Clips.Where(c => !c.IsAudio &&
            Timeline.SelectedClipIds.Contains(c.ClipId)).ToArray();
        if (selected.Length != 1)
        {
            SetStatus("Select exactly one visible video clip for an independent intermediate.");
            return;
        }
        var clip = selected[0];
        var dialog = new Window
        {
            Title = "Render independent clip intermediate", Width = 550, Height = 400,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        var hdr=VideoColourManagement.Hdr(snapshot.ColourSettings?.WorkingSpace ?? CrypticVideo.Models.VideoColourSpace.Rec709);
        panel.Children.Add(new TextBlock { Text = (hdr ?
            "Lossless 10-bit HDR YUVA / straight alpha (GPU RGBA16 capture or canonical FFV1 in MKV). " :
            "Lossless SDR RGBA / straight alpha (GPU PNG or software FFV1 in MKV). ") +
            "Bakes this clip's own effects and geometry, not other tracks, track opacity or audio. " +
            "The original clip and project are unchanged. Source handles are real available media frames. " +
            "Choose a new output file; GPU rendering falls back to software if unsupported.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var handles = new NumericUpDown { Minimum = 0, Maximum = 600, Value = 0, Increment = 1,
            IsEnabled = ClipIntermediatePreview.StaticIdentity(clip) is not null &&
                NativeGpuExportService.IsFrameAligned(clip.SourceIn, snapshot.FrameRate) };
        var quality = new ComboBox { ItemsSource = new[] { "540p", "1080p", "4K" }, SelectedIndex = 1 };
        panel.Children.Add(new TextBlock { Text = handles.IsEnabled ? "Requested source handles (frames per side)" : "Source handles unavailable for these effects or source timing." });
        panel.Children.Add(handles);
        panel.Children.Add(new TextBlock { Text = "Resolution" });
        panel.Children.Add(quality);
        var usePreview = new CheckBox { Content = "Use as preview (reuse compatible source handles)",
            IsChecked = !TemporalVideoHistory.HasClockEffects(snapshot),
            IsEnabled = !TemporalVideoHistory.HasClockEffects(snapshot) };
        panel.Children.Add(usePreview);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var accept = new Button { Content = "Choose output…" };
        var dismiss = new Button { Content = "Cancel" };
        bool accepted = false;
        accept.Click += (_, _) => { accepted = true; dialog.Close(); };
        dismiss.Click += (_, _) => dialog.Close();
        buttons.Children.Add(accept); buttons.Children.Add(dismiss); panel.Children.Add(buttons);
        dialog.Content = new ScrollViewer { Content = panel };
        await dialog.ShowDialog(this);
        if (!accepted || !Current() || RendererTransitionBusy) return;
        var requested = (int)(handles.Value ?? 0);
        var width = quality.SelectedIndex switch { 0 => 960, 2 => 3840, _ => 1920 };
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save new lossless clip intermediate", SuggestedFileName = "Clip-intermediate.mkv",
            DefaultExtension = "mkv", ShowOverwritePrompt = true,
            FileTypeChoices = new[] { new FilePickerFileType("Lossless Matroska") { Patterns = new[] { "*.mkv" } } }
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path) || !Current() || RendererTransitionBusy) return;

        bool installPreview = usePreview.IsChecked == true;
        using var cancel = new CancellationTokenSource();
        _clipIntermediateCancel = cancel;
        UpdateRendererTransitionButtons();
        try
        {
            PausePlayback();
            SetStatus("Rendering independent clip; choose the same command again to cancel.");
            var result = await Task.Run(async () =>
            {
                FileStream? lease = null;
                IntermediateDependencies? dependencies = null;
                try
                {
                    if (installPreview)
                    {
                        lease = new FileStream(clip.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                        dependencies = new IntermediateDependencies(IntermediateDependencies.EffectPaths(clip), cancel.Token);
                    }
                    var sourceDuration = requested == 0 ? 0 :
                        await ClipIntermediateRender.ProbeVideoDurationAsync(clip.SourcePath, cancel.Token);
                    var window = ClipIntermediateRender.Plan(snapshot, clip.ClipId, sourceDuration, requested);
                    var native = await ClipIntermediateRender.RenderAsync(window, width, path, cancel.Token);
                    ClipIntermediatePreview? preview = null;
                    string? error = null;
                    if (lease is not null)
                    {
                        try
                        {
                            preview = new ClipIntermediatePreview(lease, path, window, clip, dependencies);
                            lease = null;
                            dependencies = null;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        { error = ex.Message; }
                    }
                    return (Window: window, Native: native, Preview: preview, Error: error);
                }
                finally { lease?.Dispose(); dependencies?.Dispose(); }
            }, cancel.Token);
            var preview = result.Preview;
            bool installed = false;
            try
            {
                if (preview is not null && Current() && !cancel.IsCancellationRequested)
                {
                    PausePlayback();
                    await StopGpuCompositingAsync();
                    if (_nativeGpuSurface?.IsReady == true) await StopNativeGpuVideoAsync();
                    if (_d3dInteropPreview?.IsReady == true) await _d3dInteropPreview.StopAsync();
                    if (Current() && !cancel.IsCancellationRequested)
                    {
                        if (!ReferenceEquals(_clipIntermediateProject, origin) ||
                            _clipIntermediateSequence != id)
                            ReleaseClipIntermediates();
                        if (_clipIntermediates.Remove(clip.ClipId, out var previous)) previous.Dispose();
                        if (_clipIntermediates.Count >= MaximumClipIntermediates)
                        {
                            var oldest = _clipIntermediates.First();
                            _clipIntermediates.Remove(oldest.Key);
                            oldest.Value.Dispose();
                        }
                        _clipIntermediates.Add(clip.ClipId, preview);
                        ++_scrubIntermediateEpoch;
                        _scrubSnapshots.Clear();
                        installed = true;
                        _projectEditState.InvalidateRender();
                        _clipIntermediateProject = origin;
                        _clipIntermediateSequence = id;
                        InvalidateRenderCacheStills();
                        RequestRenderCacheSchedule();
                        QueueStillPreview();
                    }
                }
                if (!_closing)
                    SetStatus($"Saved independent {(result.Native ? "GPU" : "software")} alpha intermediate: " +
                        $"{result.Window.LeadingFrames} leading + {result.Window.ClipFrames} body + " +
                        $"{result.Window.TrailingFrames} trailing frames. Original edits unchanged." +
                        (installed ? " Clip preview substituted; compatible trims reuse available handles." :
                            result.Error is not null ? " Preview unavailable: " + result.Error : ""));
            }
            finally { if (!installed) preview?.Dispose(); }
        }
        catch (OperationCanceledException) { if (!_closing) SetStatus("Clip intermediate cancelled."); }
        catch (Exception ex) { if (!_closing) await ShowMessageAsync("Clip intermediate failed", ex.Message); }
        finally
        {
            _clipIntermediateCancel = null;
            UpdateRendererTransitionButtons();
        }
    }
}
