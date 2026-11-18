using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

/// <summary>
/// Feature sections built elsewhere in the editor that the inspector lays
/// out in its column. Each owner keeps building and syncing its own section.
/// </summary>
internal sealed record InspectorSections(
    Control AutoReframe,
    Control AdjustmentStrength,
    Control TransitionSettings,
    Action<TimelineClip, int> ApplyVideoTransition,
    Action OpenEffectPresets,
    Func<TimelineClip, TimelineEffectDefinition, bool> ApplyEffect);

/// <summary>
/// The CLIP PROPERTIES column: the selection summary, title editor, effect
/// stack, masks, keying, stabilisation, time remapping, transform, base effects,
/// colour grading, transitions, audio levels, the audio mixer and keyframes,
/// with the feature sections from <see cref="InspectorSections"/> in between. It reads the
/// selected clip through <see cref="IClipEditHost"/> and sends every change
/// back through it, so edits are undoable like any other.
/// </summary>
internal sealed class ClipInspector : UserControl
{
    private readonly IClipEditHost _host;
    private readonly TextBlock _summary;
    private readonly TitleEditor _title;
    private readonly EffectStackPanel _effectStack;
    private readonly TimeRemapPanel _timeRemap;
    private readonly ColorGradePanel _colorGrade;
    private readonly Button _resetAll;
    private readonly StackPanel _videoSection, _transformSection, _audioSection;
    private readonly ComboBox _canvasFit, _effectPreset, _videoTransition, _audioTransition;
    private readonly EffectSlider _rotation, _zoom, _positionX, _positionY, _opacity,
        _videoFadeIn, _videoFadeOut, _volume, _audioFadeIn, _audioFadeOut;

    public KeyframePanel Keyframes { get; }
    public StabilizationPanel Stabilization { get; }
    public MaskPanel Masks { get; }
    public KeyingPanel Keying { get; }
    public AudioMixerPanel AudioMixer { get; }

    public ClipInspector(IClipEditHost host, InspectorSections sections)
    {
        _host = host;
        var root = new Grid { RowDefinitions = new RowDefinitions("44,*") };

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Background = Brush.Parse("#202632"),
            Margin = new Thickness(0)
        };
        toolbar.Children.Add(new TextBlock
        {
            Text = "CLIP PROPERTIES", Margin = new Thickness(14, 12),
            FontSize = 11, FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#DCE4F2")
        });
        _resetAll = new Button { Content = "Reset all", Margin = new Thickness(6, 4, 10, 4) };
        _resetAll.Click += (_, _) => ResetAll();
        Grid.SetColumn(_resetAll, 1);
        toolbar.Children.Add(_resetAll);
        root.Children.Add(toolbar);

        var body = new StackPanel { Spacing = 14, Margin = new Thickness(14, 16, 14, 20) };
        _summary = new TextBlock
        {
            Text = "Select a timeline clip to edit its properties.",
            FontSize = 11, Foreground = Brush.Parse("#A1AEC1"),
            TextWrapping = TextWrapping.Wrap, LineHeight = 17
        };
        body.Children.Add(_summary);
        _title = new TitleEditor(host);
        body.Children.Add(_title);
        // Visible for both video and audio clips; all effects are
        // independently reorderable and maintain stable per-instance IDs.
        _effectStack = new EffectStackPanel(host, sections.OpenEffectPresets, sections.ApplyEffect);
        body.Children.Add(_effectStack);
        Masks = new MaskPanel(host);
        body.Children.Add(Masks);
        Keying = new KeyingPanel(host);
        body.Children.Add(Keying);
        Stabilization = new StabilizationPanel(host);
        body.Children.Add(Stabilization);
        _timeRemap = new TimeRemapPanel(host);
        body.Children.Add(_timeRemap);

        _videoSection = new StackPanel { Spacing = 10 };
        _transformSection = new StackPanel { Spacing = 10 };
        _transformSection.Children.Add(InspectorUi.SectionTitle("VIDEO TRANSFORM"));
        _canvasFit = Picker("Canvas fit: how the clip is sized to the sequence frame",
            new[] { "Fit (whole picture)", "Fill (crop to canvas)", "Stretch" },
            (clip, index) => clip.Fit = (CanvasFit)index);
        _transformSection.Children.Add(_canvasFit);
        _transformSection.Children.Add(sections.AutoReframe);
        _transformSection.Children.Add(_rotation = Slider("Rotation", -180, 180, 0, "°",
            (c, v) => c.RotationDegrees = v));
        _transformSection.Children.Add(_zoom = Slider("Zoom", 0.25, 4, 1, "×",
            (c, v) => c.Zoom = v));
        _transformSection.Children.Add(_positionX = Slider("Position X", -960, 960, 0, "px",
            (c, v) => c.PositionX = v));
        _transformSection.Children.Add(_positionY = Slider("Position Y", -540, 540, 0, "px",
            (c, v) => c.PositionY = v));
        _videoSection.Children.Add(_transformSection);
        _videoSection.Children.Add(InspectorUi.SectionTitle("BASE VIDEO EFFECTS (LEGACY)"));
        _effectPreset = Picker("Base style", Enum.GetNames<ClipEffectPreset>(),
            (clip, index) => clip.EffectPreset = (ClipEffectPreset)index);
        _videoSection.Children.Add(_effectPreset);
        _colorGrade = new ColorGradePanel(host);
        _videoSection.Children.Add(_colorGrade);
        _videoSection.Children.Add(sections.AdjustmentStrength);
        _videoSection.Children.Add(_opacity = Slider("Opacity", 0, 1, 1, "×",
            (c, v) => c.Opacity = v));
        _videoSection.Children.Add(InspectorUi.SectionTitle("VIDEO TRANSITIONS"));
        _videoTransition = Picker("Transition",
            ProfessionalTransitionLibrary.All.Select(d => d.Name).ToArray(),
            sections.ApplyVideoTransition);
        _videoSection.Children.Add(_videoTransition);
        _videoSection.Children.Add(sections.TransitionSettings);
        _videoSection.Children.Add(_videoFadeIn = Slider("Video fade in", 0, 3, 0, "s",
            (c, v) => SetVideoFade(c, true, v)));
        _videoSection.Children.Add(_videoFadeOut = Slider("Video fade out", 0, 3, 0, "s",
            (c, v) => SetVideoFade(c, false, v)));
        body.Children.Add(_videoSection);

        _audioSection = new StackPanel { Spacing = 10 };
        _audioSection.Children.Add(InspectorUi.SectionTitle("AUDIO LEVELS"));
        _audioSection.Children.Add(_volume = Slider("Volume", -60, 12, 0, "dB",
            (c, v) => c.VolumeDb = v));
        _audioSection.Children.Add(InspectorUi.SectionTitle("AUDIO TRANSITIONS"));
        _audioTransition = Picker("Transition",
            new[] { "None", "Fade to/from silence", "Crossfade (overlap)" },
            (clip, index) => clip.AudioTransition = (AudioTransitionKind)index);
        _audioSection.Children.Add(_audioTransition);
        _audioSection.Children.Add(_audioFadeIn = Slider("Audio fade in", 0, 3, 0, "s",
            (c, v) => SetAudioFade(c, true, v)));
        _audioSection.Children.Add(_audioFadeOut = Slider("Audio fade out", 0, 3, 0, "s",
            (c, v) => SetAudioFade(c, false, v)));
        body.Children.Add(_audioSection);
        AudioMixer = new AudioMixerPanel(host);
        body.Children.Add(AudioMixer);

        Keyframes = new KeyframePanel(host);
        body.Children.Add(Keyframes);

        body.Children.Add(new TextBlock
        {
            Text = "Drag blue fade handles on the timeline to adjust transitions. " +
                   "Drag gold keyframe diamonds horizontally, or edit their time/value in the curve graph. " +
                   "Double-click the graph to create a keyframe. Choose easing for the point at the playhead. " +
                   "Overlapping clips are needed for cross dissolves and crossfades.",
            TextWrapping = TextWrapping.Wrap, FontSize = 10, LineHeight = 16,
            Foreground = Brush.Parse("#A6B8D0")
        });

        var scroll = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Content = root;
    }

    /// <summary>
    /// Show which sections apply to the selection and whether it can be
    /// edited. Runs before the values are synced, so a keyframe property
    /// switch here behaves like a user's switch.
    /// </summary>
    public void ShowSelection(TimelineClip? clip, MediaAsset? asset)
    {
        var project = _host.Project;
        _summary.Text = clip is null
            ? "No selection\n\nChoose a clip in the timeline to adjust its video and audio properties."
            : clip.Title is not null
            ? $"EDITABLE TITLE  {clip.Name}\nTRACK  {project.Tracks[clip.TrackIndex].Name}\nSTART {clip.Start:0.000}s  LENGTH {clip.Duration:0.000}s"
            : $"SOURCE  {clip.Name}\nTRACK  {project.Tracks[clip.TrackIndex].Name}\n" +
              $"START  {clip.Start:0.000}s   LENGTH  {clip.Duration:0.000}s";

        _title.IsVisible = clip?.Title is not null;
        _videoSection.IsVisible = clip is { IsAudio: false };
        _transformSection.IsVisible = clip?.IsAdjustmentLayer != true;
        _audioSection.IsVisible = clip is not null &&
            (clip.IsAudio || (asset?.HasAudio ?? false));
        var unlocked = clip is not null && !project.LockedTracks[clip.TrackIndex];
        _title.IsEnabled = unlocked;
        _videoSection.IsEnabled = unlocked;
        _audioSection.IsEnabled = unlocked;
        _resetAll.IsEnabled = unlocked;
        Keyframes.ShowSelection(clip, unlocked);
    }

    /// <summary>Copy the clip's values into the controls. Call while the host is syncing.</summary>
    public void Sync(TimelineClip? clip)
    {
        _title.Sync(clip?.Title);
        _effectStack.Sync(clip);
        Keying.Sync(clip);
        Stabilization.Sync(clip);
        _timeRemap.Sync(clip);
        _colorGrade.Sync(clip);
        AudioMixer.Sync();
        var values = clip?.GetEffectsAt(clip is null ? 0 : EffectSlider.ClipTime(_host.Project, clip));
        _rotation.Show(values?.RotationDegrees ?? 0);
        _zoom.Show(values?.Zoom ?? 1);
        _positionX.Show(values?.PositionX ?? 0);
        _positionY.Show(values?.PositionY ?? 0);
        _volume.Show(values?.VolumeDb ?? 0);
        _opacity.Show(clip?.Opacity ?? 1);
        // Draggable transition handles can exceed the old fixed 3-second
        // preset range, so the property sliders must show their real value.
        var maxFade = Math.Max(3, clip?.Duration ?? 3);
        _videoFadeIn.Maximum = maxFade;
        _videoFadeOut.Maximum = maxFade;
        _audioFadeIn.Maximum = maxFade;
        _audioFadeOut.Maximum = maxFade;
        _videoFadeIn.Show(clip?.VideoFadeIn ?? 0);
        _videoFadeOut.Show(clip?.VideoFadeOut ?? 0);
        _audioFadeIn.Show(clip?.AudioFadeIn ?? 0);
        _audioFadeOut.Show(clip?.AudioFadeOut ?? 0);
        _effectPreset.SelectedIndex = (int)(clip?.EffectPreset ?? ClipEffectPreset.None);
        _canvasFit.SelectedIndex = (int)(clip?.Fit ?? CanvasFit.Fit);
        _videoTransition.SelectedIndex = (int)(clip?.VideoTransition ?? VideoTransitionKind.None);
        _audioTransition.SelectedIndex = (int)(clip?.AudioTransition ?? AudioTransitionKind.None);
        Keyframes.Sync(clip);
        Masks.Sync(clip);
    }

    private void ResetAll()
    {
        var clip = _host.SelectedClip;
        if (clip is null || _host.Project.LockedTracks[clip.TrackIndex]) return;
        _host.BeginEdit();
        clip.ResetEffects();
        _host.CommitEdit();
        _host.RefreshInspector();
        _host.ClipChanged(clip);
        _host.SetStatus($"Reset video and audio effects on {clip.Name}.");
    }

    private EffectSlider Slider(string title, double minimum, double maximum,
        double defaultValue, string unit, Action<TimelineClip, double> write) =>
        EffectSlider.ForClip(_host, title, minimum, maximum, defaultValue, unit, write);

    /// <summary>A picker whose every change is one undo step on the selected clip.</summary>
    private ComboBox Picker(string label, string[] options, Action<TimelineClip, int> setter)
    {
        var picker = new ComboBox
        {
            ItemsSource = options,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (_host.IsSyncing || picker.SelectedIndex < 0) return;
            var clip = _host.SelectedClip;
            if (clip is null) return;
            _host.BeginEdit();
            setter(clip, picker.SelectedIndex);
            _host.CommitEdit();
            _host.ClipChanged(clip);
        };
        ToolTip.SetTip(picker, label);
        return picker;
    }

    /// <summary>A fade implies a transition: dissolve unless one is already chosen.</summary>
    private static void SetVideoFade(TimelineClip clip, bool incoming, double seconds)
    {
        if (incoming) clip.VideoFadeIn = Math.Min(seconds, clip.Duration);
        else clip.VideoFadeOut = Math.Min(seconds, clip.Duration);
        if (seconds > 0 && clip.VideoTransition == VideoTransitionKind.None)
            clip.VideoTransition = VideoTransitionKind.Dissolve;
        clip.ClampTransitionsToDuration(clip.Duration);
    }

    private static void SetAudioFade(TimelineClip clip, bool incoming, double seconds)
    {
        if (incoming) clip.AudioFadeIn = Math.Min(seconds, clip.Duration);
        else clip.AudioFadeOut = Math.Min(seconds, clip.Duration);
        if (seconds > 0 && clip.AudioTransition == AudioTransitionKind.None)
            clip.AudioTransition = AudioTransitionKind.Fade;
        clip.ClampTransitionsToDuration(clip.Duration);
    }
}

/// <summary>Shared look for inspector sections.</summary>
internal static class InspectorUi
{
    public static TextBlock SectionTitle(string title) => new()
    {
        Text = title, FontSize = 10, FontWeight = FontWeight.Bold,
        Foreground = Brush.Parse("#8CA7D7"), Margin = new Thickness(0, 5, 0, 0)
    };
}
