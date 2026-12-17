using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

/// <summary>
/// The inspector's VIDEO STABILISATION section: the clip's stabilisation
/// recipe, whether its stabilised footage is ready, and buttons to prepare
/// or cancel it. The preparation job itself belongs to the editor (see
/// <see cref="IClipEditHost.PrepareStabilizationAsync"/>) because it keeps
/// running when the inspector is rebuilt. Shown only for video clips with
/// moving footage.
/// </summary>
internal sealed class StabilizationPanel : UserControl
{
    private readonly IClipEditHost _host;
    private readonly CheckBox _enabled;
    private readonly Slider _smoothing, _shakiness, _zoom;
    private readonly ComboBox _crop;
    private readonly TextBlock _state;
    private readonly ProgressBar _progress;
    private readonly Button _prepare, _cancel;

    public StabilizationPanel(IClipEditHost host)
    {
        _host = host;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(InspectorUi.SectionTitle("VIDEO STABILISATION"));
        panel.Children.Add(new TextBlock
        {
            Text = "Two-pass camera-motion analysis with a smoothed path. " +
                   "Analyse once; the full-resolution result is reused for trims, " +
                   "scrubbing, effects and export.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B5C8DE"), FontSize = 10
        });
        _enabled = new CheckBox
        {
            Content = "Stabilise this video clip", FontSize = 11
        };
        _enabled.IsCheckedChanged += (_, _) =>
            Change(s => s with { Enabled = _enabled.IsChecked == true });
        panel.Children.Add(_enabled);

        // Sliders apply on release, not on every step: each change makes
        // the prepared footage obsolete.
        _smoothing = AddSlider(panel, "Camera smoothing", 0, 120, 30, "frames", value => Change(s => s with
            { SmoothingFrames = (int)Math.Round(value) }), s => s.SmoothingFrames);

        _shakiness = AddSlider(panel, "Motion sensitivity", 1, 10, 5, "", value => Change(s => s with
            { Shakiness = (int)Math.Round(value) }), s => s.Shakiness);

        panel.Children.Add(new TextBlock
        {
            Text = "EDGE HANDLING", Foreground = Brush.Parse("#AFC3DD"),
            FontSize = 10
        });
        _crop = new ComboBox
        {
            ItemsSource = new[]
            {
                "Keep borders (no auto crop)",
                "Auto crop · fixed",
                "Auto crop · dynamic"
            },
            SelectedIndex = 2
        };
        _crop.SelectionChanged += (_, _) =>
        {
            if (_crop.SelectedIndex < 0) return;
            Change(s => s with { Crop = (StabilizationCropMode)_crop.SelectedIndex });
        };
        panel.Children.Add(_crop);

        _zoom = AddSlider(panel, "Extra edge zoom", 0, 20, 2, "%", value => Change(s => s with
            { ExtraZoomPercent = Math.Round(value, 1) }), s => s.ExtraZoomPercent);

        _state = new TextBlock
        {
            Text = "Enable stabilisation to start.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#C4D7EE"),
            FontSize = 11
        };
        panel.Children.Add(_state);
        _progress = new ProgressBar
        {
            Minimum = 0, Maximum = 1, Value = 0, Height = 9,
            IsVisible = false
        };
        panel.Children.Add(_progress);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        _prepare = new Button
        {
            Content = "Analyse & prepare", FontSize = 11
        };
        _prepare.Click += async (_, _) => await _host.PrepareStabilizationAsync();
        _cancel = new Button
        {
            Content = "Cancel", FontSize = 11, IsVisible = false
        };
        _cancel.Click += (_, _) => _host.CancelStabilization();
        actions.Children.Add(_prepare);
        actions.Children.Add(_cancel);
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
        Content = panel;
    }

    private Slider AddSlider(StackPanel parent, string label,
        double min, double max, double initial, string unit, Action<double> apply, Func<VideoStabilizationSettings, double> read)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var name = new TextBlock
        {
            Text = label, Foreground = Brush.Parse("#B8CBE1"),
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center
        };
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = initial,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var value = InspectorNumericEntry.ForSlider(slider, label, unit,
            target: () => InspectorNumericEntry.ClipTarget(_host),
            read: () => _host.SelectedClip is { } clip ? read(clip.Stabilization) : null,
            write: apply, canWrite: () => !_host.IsSyncing && _host.StabilizingClipId is null, applyOnChange: false);
        Grid.SetColumn(value, 1);
        row.Children.Add(name);
        row.Children.Add(value);
        parent.Children.Add(row);
        parent.Children.Add(slider);
        OnRelease(slider, () => InspectorNumericEntry.Apply(slider));
        return slider;
    }

    private static void OnRelease(Slider slider, Action apply)
    {
        slider.PointerReleased += (_, _) => apply();
        slider.LostFocus += (_, _) => apply();
        slider.KeyUp += (_, _) => apply();
    }

    /// <summary>Show how far the running preparation has got.</summary>
    public void ShowProgress(double fraction) => _progress.Value = fraction;

    /// <summary>Copy the clip's recipe and preparation state into the controls. Call while the host is syncing.</summary>
    public void Sync(TimelineClip? clip)
    {
        var project = _host.Project;
        var asset = clip is null ? null :
            project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        var usable = clip is { IsAudio: false, Title: null } &&
            clip.SourceSequenceId is null &&
            asset is { HasVideo: true, IsStillImage: false };
        IsVisible = usable;
        if (!usable)
        {
            foreach (var slider in new[] { _smoothing, _shakiness, _zoom }) InspectorNumericEntry.Refresh(slider);
            return;
        }
        var settings = clip!.Stabilization;
        _enabled.IsChecked = settings.Enabled;
        _smoothing.Value = settings.SmoothingFrames;
        _shakiness.Value = settings.Shakiness;
        _zoom.Value = settings.ExtraZoomPercent;
        _crop.SelectedIndex = (int)settings.Crop;

        var job = _host.StabilizingClipId;
        var busy = job is not null;
        var active = busy && clip.Id == job;
        var ready = settings.Enabled &&
            VideoStabilizationService.ReadyPath(asset!.FilePath, settings) is not null;
        var editable = !project.LockedTracks[clip.TrackIndex] && !busy;
        _prepare.IsEnabled = editable && settings.Enabled && !ready;
        _cancel.IsVisible = busy;
        _cancel.IsEnabled = busy;
        _progress.IsVisible = active;
        foreach (var control in new Control[] { _enabled, _smoothing, _shakiness, _zoom, _crop })
            control.IsEnabled = editable;

        foreach (var slider in new[] { _smoothing, _shakiness, _zoom }) InspectorNumericEntry.Refresh(slider);
        _state.Text = !settings.Enabled
            ? "Off — original media is used."
            : active ? "Analysing / preparing stabilised source…"
            : busy ? "Another stabilisation is in progress…"
            : ready ? "Ready — stabilised footage will be used for preview and export."
            : "Not prepared — preview is original; export requires preparation.";
    }

    private void Change(Func<VideoStabilizationSettings, VideoStabilizationSettings> edit)
    {
        if (_host.IsSyncing) return;
        var clip = _host.SelectedClip;
        if (clip is null || clip.IsAudio || clip.Title is not null ||
            clip.SourceSequenceId is { Length: > 0 } ||
            _host.Project.LockedTracks[clip.TrackIndex]) return;
        var next = edit(clip.Stabilization);
        if (!VideoStabilizationSettings.IsValid(next) || next == clip.Stabilization)
            return;
        _host.CancelStabilization(); // obsolete recipe no longer needed
        _host.BeginEdit();
        clip.Stabilization = next;
        _host.CommitEdit();
        _host.ClipChanged(clip);
        _host.SetStatus(next.Enabled
            ? "Stabilisation settings changed. Analyse & prepare to apply them."
            : "Stabilisation disabled; using original footage.");
    }
}
