using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private StackPanel? _stabilizationPanel;
    private CheckBox? _stabilizationEnabled;
    private Slider? _stabilizationSmooth, _stabilizationShakiness, _stabilizationZoom;
    private ComboBox? _stabilizationCrop;
    private TextBlock? _stabilizationState, _stabilizationSmoothValue,
        _stabilizationShakinessValue, _stabilizationZoomValue;
    private ProgressBar? _stabilizationProgress;
    private Button? _stabilizationPrepare, _stabilizationCancel;
    private CancellationTokenSource? _stabilizationCancellation;
    private string? _stabilizationJobClipId;

    private Control BuildStabilizationPanel()
    {
        var panel = new StackPanel { Spacing = 8 };
        _stabilizationPanel = panel;
        panel.Children.Add(SectionTitle("VIDEO STABILISATION"));
        panel.Children.Add(new TextBlock
        {
            Text = "Two-pass camera-motion analysis with a smoothed path. " +
                   "Analyse once; the full-resolution result is reused for trims, " +
                   "scrubbing, effects and export.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B5C8DE"), FontSize = 10
        });
        _stabilizationEnabled = new CheckBox
        {
            Content = "Stabilise this video clip", FontSize = 11
        };
        _stabilizationEnabled.IsCheckedChanged += (_, _) =>
        {
            if (_updatingEffects) return;
            ChangeStabilization(s => s with
                { Enabled = _stabilizationEnabled.IsChecked == true });
        };
        panel.Children.Add(_stabilizationEnabled);

        var smoothing = MakeStabilizationSlider(panel, "Camera smoothing", 0, 120,
            30, "frames", out _stabilizationSmoothValue);
        _stabilizationSmooth = smoothing;
        smoothing.PointerReleased += (_, _) => ChangeStabilization(s => s with
            { SmoothingFrames = (int)Math.Round(smoothing.Value) });
        smoothing.LostFocus += (_, _) => ChangeStabilization(s => s with
            { SmoothingFrames = (int)Math.Round(smoothing.Value) });

        var shakiness = MakeStabilizationSlider(panel, "Motion sensitivity",
            1, 10, 5, "", out _stabilizationShakinessValue);
        _stabilizationShakiness = shakiness;
        shakiness.PointerReleased += (_, _) => ChangeStabilization(s => s with
            { Shakiness = (int)Math.Round(shakiness.Value) });
        shakiness.LostFocus += (_, _) => ChangeStabilization(s => s with
            { Shakiness = (int)Math.Round(shakiness.Value) });

        panel.Children.Add(new TextBlock
        {
            Text = "EDGE HANDLING", Foreground = Brush.Parse("#AFC3DD"),
            FontSize = 10
        });
        _stabilizationCrop = new ComboBox
        {
            ItemsSource = new[]
            {
                "Keep borders (no auto crop)",
                "Auto crop · fixed",
                "Auto crop · dynamic"
            },
            SelectedIndex = 2
        };
        _stabilizationCrop.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || _stabilizationCrop.SelectedIndex < 0) return;
            ChangeStabilization(s => s with
                { Crop = (StabilizationCropMode)_stabilizationCrop.SelectedIndex });
        };
        panel.Children.Add(_stabilizationCrop);

        var zoom = MakeStabilizationSlider(panel, "Extra edge zoom",
            0, 20, 2, "%", out _stabilizationZoomValue);
        _stabilizationZoom = zoom;
        zoom.PointerReleased += (_, _) => ChangeStabilization(s => s with
            { ExtraZoomPercent = Math.Round(zoom.Value, 1) });
        zoom.LostFocus += (_, _) => ChangeStabilization(s => s with
            { ExtraZoomPercent = Math.Round(zoom.Value, 1) });

        _stabilizationState = new TextBlock
        {
            Text = "Enable stabilisation to start.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#C4D7EE"),
            FontSize = 11
        };
        panel.Children.Add(_stabilizationState);
        _stabilizationProgress = new ProgressBar
        {
            Minimum = 0, Maximum = 1, Value = 0, Height = 9,
            IsVisible = false
        };
        panel.Children.Add(_stabilizationProgress);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        _stabilizationPrepare = new Button
        {
            Content = "Analyse & prepare", FontSize = 11
        };
        _stabilizationPrepare.Click += async (_, _) =>
            await PrepareSelectedStabilizationAsync();
        _stabilizationCancel = new Button
        {
            Content = "Cancel", FontSize = 11, IsVisible = false
        };
        _stabilizationCancel.Click += (_, _) =>
            _stabilizationCancellation?.Cancel();
        actions.Children.Add(_stabilizationPrepare);
        actions.Children.Add(_stabilizationCancel);
        panel.Children.Add(actions);
        panel.Children.Add(new TextBlock
        {
            Text = "Unprepared clips preview their originals. Export requires " +
                   "preparation so it cannot accidentally render without stabilisation. " +
                   "Changes to these settings require analysis again. " +
                   "Preparation uses a lossless disk cache under Local AppData.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#99B1CF"), FontSize = 10
        });
        return panel;
    }

    private static Slider MakeStabilizationSlider(StackPanel parent,
        string label, double min, double max, double initial, string unit,
        out TextBlock value)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var name = new TextBlock
        {
            Text = label, Foreground = Brush.Parse("#B8CBE1"),
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center
        };
        value = new TextBlock
        {
            Text = initial.ToString("0.#") + unit,
            Foreground = Brush.Parse("#DCE8F8"), FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(value, 1);
        row.Children.Add(name);
        row.Children.Add(value);
        parent.Children.Add(row);
        var display = value;
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = initial,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        slider.ValueChanged += (_, _) =>
            display.Text = slider.Value.ToString("0.#") + unit;
        parent.Children.Add(slider);
        return slider;
    }

    private void ChangeStabilization(
        Func<VideoStabilizationSettings, VideoStabilizationSettings> edit)
    {
        if (_updatingEffects) return;
        var clip = SelectedClip();
        if (clip is null || clip.IsAudio || clip.Title is not null ||
            clip.SourceSequenceId is { Length: > 0 } ||
            _project.LockedTracks[clip.TrackIndex]) return;
        var next = edit(clip.Stabilization);
        if (!VideoStabilizationSettings.IsValid(next) || next == clip.Stabilization)
            return;
        _stabilizationCancellation?.Cancel(); // obsolete recipe no longer needed
        BeginEdit();
        clip.Stabilization = next;
        CommitEdit();
        QueueEffectRefresh(clip);
        SetStatus(next.Enabled
            ? "Stabilisation settings changed. Analyse & prepare to apply them."
            : "Stabilisation disabled; using original footage.");
    }

    private void SyncStabilizationPanel(TimelineClip? clip, MediaAsset? asset)
    {
        if (_stabilizationPanel is null) return;
        var usable = clip is { IsAudio: false, Title: null } &&
            clip.SourceSequenceId is null &&
            asset is { HasVideo: true, IsStillImage: false };
        _stabilizationPanel.IsVisible = usable;
        if (!usable) return;
        var settings = clip!.Stabilization;
        if (_stabilizationEnabled is not null)
            _stabilizationEnabled.IsChecked = settings.Enabled;
        if (_stabilizationSmooth is not null)
            _stabilizationSmooth.Value = settings.SmoothingFrames;
        if (_stabilizationShakiness is not null)
            _stabilizationShakiness.Value = settings.Shakiness;
        if (_stabilizationZoom is not null)
            _stabilizationZoom.Value = settings.ExtraZoomPercent;
        if (_stabilizationCrop is not null)
            _stabilizationCrop.SelectedIndex = (int)settings.Crop;

        var busy = _stabilizationCancellation is not null;
        var active = busy && clip.Id == _stabilizationJobClipId;
        var ready = settings.Enabled &&
            VideoStabilizationService.ReadyPath(asset!.FilePath, settings) is not null;
        var editable = !_project.LockedTracks[clip.TrackIndex] && !busy;
        if (_stabilizationPrepare is not null)
            _stabilizationPrepare.IsEnabled = editable && settings.Enabled && !ready;
        if (_stabilizationCancel is not null)
        {
            _stabilizationCancel.IsVisible = busy;
            _stabilizationCancel.IsEnabled = busy;
        }
        if (_stabilizationProgress is not null)
            _stabilizationProgress.IsVisible = active;
        foreach (var control in new Control?[]
        {
            _stabilizationEnabled, _stabilizationSmooth, _stabilizationShakiness,
            _stabilizationZoom, _stabilizationCrop
        })
            if (control is not null) control.IsEnabled = editable;

        if (_stabilizationState is not null)
            _stabilizationState.Text = !settings.Enabled
                ? "Off — original media is used."
                : active ? "Analysing / preparing stabilised source…"
                : busy ? "Another stabilisation is in progress…"
                : ready ? "Ready — stabilised footage will be used for preview and export."
                : "Not prepared — preview is original; export requires preparation.";
    }

    private async Task PrepareSelectedStabilizationAsync()
    {
        if (_stabilizationCancellation is not null) return;
        var clip = SelectedClip();
        var asset = clip is null ? null : _project.Media.FirstOrDefault(m =>
            m.Id == clip.MediaId);
        if (clip is null || asset is null || clip.IsAudio || asset.IsStillImage ||
            !clip.Stabilization.Enabled || _project.LockedTracks[clip.TrackIndex])
            return;
        var snapshot = clip.Stabilization;
        var clipId = clip.Id;
        var project = _project;
        var cancellation = new CancellationTokenSource();
        _stabilizationCancellation = cancellation;
        _stabilizationJobClipId = clipId;
        PausePlayback();
        SyncStabilizationPanel(clip, asset);
        var progress = new Progress<StabilizationProgress>(status =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_closing || !ReferenceEquals(cancellation,
                        _stabilizationCancellation)) return;
                if (_stabilizationProgress is not null)
                    _stabilizationProgress.Value = status.Fraction;
                SetStatus($"Stabilising {clip.Name}: {status.Fraction:P0} — {status.Detail}");
            });
        });
        try
        {
            await VideoStabilizationService.PrepareAsync(
                asset.FilePath, snapshot, asset.DurationSeconds, progress,
                cancellation.Token);
            // The output is useful for other clips with the same source and
            // recipe, even if this clip was subsequently removed/trimmed.
            if (_closing || !ReferenceEquals(project, _project)) return;
            // The project revision does not change when a disposable
            // intermediate becomes ready. Stop the current seek burst or
            // QueueStillPreview would keep returning old source frames.
            _seekCancellation?.Cancel();
            _seekBurstActive = false;
            _stillCache.Clear();
            RequestRenderCacheSchedule();
            if (_playingRequested) PlayCurrentSegment();
            else QueueStillPreview();
            SetStatus($"Stabilised {clip.Name}. Preview and export use the " +
                "original-resolution smoothed footage.");
        }
        catch (OperationCanceledException)
        {
            if (!_closing) SetStatus("Video stabilisation cancelled.");
        }
        catch (Exception ex)
        {
            if (!_closing) SetStatus("Video stabilisation failed: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_stabilizationCancellation, cancellation))
            {
                _stabilizationCancellation = null;
                _stabilizationJobClipId = null;
            }
            cancellation.Dispose();
            if (!_closing) UpdateInspector();
        }
    }
}
