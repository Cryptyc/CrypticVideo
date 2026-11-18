using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Controls;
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
    private readonly StackPanel _videoSection, _transformSection, _transitionSection, _audioSection;
    private readonly Border _titleCard, _effectsCard, _lookCard, _transitionCard,
        _transformCard, _maskCard, _keyingCard, _stabilizationCard, _timeRemapCard,
        _audioCard, _mixerCard, _keyframesCard;
    private readonly ComboBox _sectionFilter;
    private readonly TextBlock _summaryDetails, _selectionState;
    private TimelineClip? _currentClip;
    private MediaAsset? _currentAsset;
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
        var root = new Grid { RowDefinitions = new RowDefinitions("49,*") };

        // Compact, persistent header. Keep descriptive text inside the
        // scrolling region so a narrow/undocked inspector remains usable.
        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Background = EditorTheme.Panel
        };
        toolbar.Children.Add(new TextBlock
        {
            Text = "EFFECTS & PROPERTIES", Margin = new Thickness(13, 0),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12, FontWeight = FontWeight.SemiBold,
            Foreground = EditorTheme.Text
        });
        _resetAll = new Button
        {
            Content = "Reset all", Classes = { "ghost" },
            Margin = new Thickness(4, 6, 10, 6),
            Padding = new Thickness(9, 5)
        };
        ToolTip.SetTip(_resetAll, "Reset all settings on the selected unlocked clip (undoable)");
        _resetAll.Click += (_, _) => ResetAll();
        Grid.SetColumn(_resetAll, 1);
        toolbar.Children.Add(_resetAll);
        root.Children.Add(toolbar);

        var body = new StackPanel
        {
            Spacing = 11, Margin = new Thickness(11, 12, 11, 18)
        };
        var selection = new StackPanel { Spacing = 5 };
        selection.Children.Add(EditorTheme.SectionLabel("CURRENT SELECTION"));
        _summary = new TextBlock
        {
            Text = "No clip selected", FontSize = 14,
            FontWeight = FontWeight.SemiBold, Foreground = EditorTheme.Text,
            TextWrapping = TextWrapping.Wrap
        };
        _summaryDetails = EditorTheme.Help("Select a timeline clip to inspect or adjust its effects.");
        _selectionState = new TextBlock
        {
            Text = "READY", FontSize = 10, FontWeight = FontWeight.SemiBold,
            Foreground = EditorTheme.Positive
        };
        selection.Children.Add(_summary);
        selection.Children.Add(_summaryDetails);
        selection.Children.Add(_selectionState);
        body.Children.Add(EditorTheme.Card(selection, emphasized: true));

        // Section navigation avoids a dense, unbroken list of controls.
        // This changes only which already-created controls are visible;
        // effect values, selection and undo history are untouched.
        var navigation = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 9
        };
        navigation.Children.Add(new TextBlock
        {
            Text = "SHOW", FontSize = 11, FontWeight = FontWeight.SemiBold,
            Foreground = EditorTheme.Muted,
            VerticalAlignment = VerticalAlignment.Center
        });
        _sectionFilter = new ComboBox
        {
            ItemsSource = new[]
            {
                "All sections", "Effects & looks", "Motion & transforms",
                "Audio", "Keyframes"
            },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Grid.SetColumn(_sectionFilter, 1);
        navigation.Children.Add(_sectionFilter);
        body.Children.Add(navigation);

        _title = new TitleEditor(host);
        _titleCard = InspectorUi.SectionCard("Title & text",
            "Typography, layout and animated graphics", _title);
        body.Children.Add(_titleCard);

        _effectStack = new EffectStackPanel(
            host, sections.OpenEffectPresets, sections.ApplyEffect);
        _effectsCard = InspectorUi.SectionCard("Effect stack",
            "Ordered, non-destructive filters · toggle or reorder individually",
            _effectStack, expanded: true);
        body.Children.Add(_effectsCard);

        _videoSection = new StackPanel { Spacing = 11 };
        _effectPreset = Picker("Base style", Enum.GetNames<ClipEffectPreset>(),
            (clip, index) => clip.EffectPreset = (ClipEffectPreset)index);
        _videoSection.Children.Add(InspectorUi.SectionTitle("BASE LOOK"));
        _videoSection.Children.Add(_effectPreset);
        _colorGrade = new ColorGradePanel(host);
        _videoSection.Children.Add(_colorGrade);
        _videoSection.Children.Add(sections.AdjustmentStrength);
        _videoSection.Children.Add(_opacity = Slider("Opacity", 0, 1, 1, "×",
            (c, v) => c.Opacity = v));
        _lookCard = InspectorUi.SectionCard("Colour & appearance",
            "Base look, grading, opacity and layer strength", _videoSection);
        body.Children.Add(_lookCard);

        _transitionSection = new StackPanel { Spacing = 10 };
        _videoTransition = Picker("Transition",
            ProfessionalTransitionLibrary.All.Select(d => d.Name).ToArray(),
            sections.ApplyVideoTransition);
        _transitionSection.Children.Add(_videoTransition);
        _transitionSection.Children.Add(sections.TransitionSettings);
        _transitionSection.Children.Add(_videoFadeIn = Slider("Video fade in", 0, 3, 0, "s",
            (c, v) => SetVideoFade(c, true, v)));
        _transitionSection.Children.Add(_videoFadeOut = Slider("Video fade out", 0, 3, 0, "s",
            (c, v) => SetVideoFade(c, false, v)));
        _transitionCard = InspectorUi.SectionCard("Video transitions",
            "Entrance, exit, wipes and motion reveals", _transitionSection);
        body.Children.Add(_transitionCard);

        _transformSection = new StackPanel { Spacing = 10 };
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
        _transformCard = InspectorUi.SectionCard("Transform & framing",
            "Fit, position, rotation, zoom and auto reframe", _transformSection);
        body.Children.Add(_transformCard);

        Masks = new MaskPanel(host);
        _maskCard = InspectorUi.SectionCard("Masks & tracking",
            "Shape masks, feathering and tracking", Masks);
        body.Children.Add(_maskCard);
        Keying = new KeyingPanel(host);
        _keyingCard = InspectorUi.SectionCard("Keying & matte",
            "Remove backgrounds and refine transparency", Keying);
        body.Children.Add(_keyingCard);
        Stabilization = new StabilizationPanel(host);
        _stabilizationCard = InspectorUi.SectionCard("Stabilisation",
            "Smooth camera motion on source footage", Stabilization);
        body.Children.Add(_stabilizationCard);
        _timeRemap = new TimeRemapPanel(host);
        _timeRemapCard = InspectorUi.SectionCard("Speed & time",
            "Retime, speed ramp, reverse and freeze", _timeRemap);
        body.Children.Add(_timeRemapCard);

        _audioSection = new StackPanel { Spacing = 10 };
        _audioSection.Children.Add(_volume = Slider("Volume", -60, 12, 0, "dB",
            (c, v) => c.VolumeDb = v));
        _audioTransition = Picker("Transition",
            new[] { "None", "Fade to/from silence", "Crossfade (overlap)" },
            (clip, index) => clip.AudioTransition = (AudioTransitionKind)index);
        _audioSection.Children.Add(_audioTransition);
        _audioSection.Children.Add(_audioFadeIn = Slider("Audio fade in", 0, 3, 0, "s",
            (c, v) => SetAudioFade(c, true, v)));
        _audioSection.Children.Add(_audioFadeOut = Slider("Audio fade out", 0, 3, 0, "s",
            (c, v) => SetAudioFade(c, false, v)));
        _audioCard = InspectorUi.SectionCard("Clip audio",
            "Clip level and audio fade envelopes", _audioSection);
        body.Children.Add(_audioCard);
        AudioMixer = new AudioMixerPanel(host);
        _mixerCard = InspectorUi.SectionCard("Audio mixer",
            "Track levels and audio processing", AudioMixer);
        body.Children.Add(_mixerCard);

        Keyframes = new KeyframePanel(host);
        _keyframesCard = InspectorUi.SectionCard("Keyframe animation",
            "Animate clip properties at the playhead", Keyframes);
        body.Children.Add(_keyframesCard);

        body.Children.Add(EditorTheme.Help(
            "TIP  Drag the transition handles on the timeline to resize fades. " +
            "Click a section heading to open it. Use Show to focus on one area."));

        var scroll = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Content = root;

        _sectionFilter.SelectionChanged += (_, _) =>
            UpdateSectionVisibility(_currentClip, _currentAsset);
    }

    /// <summary>
    /// Show which sections apply to the selection and whether it can be
    /// edited. Runs before the values are synced, so a keyframe property
    /// switch here behaves like a user's switch.
    /// </summary>
    public void ShowSelection(TimelineClip? clip, MediaAsset? asset)
    {
        _currentClip = clip;
        _currentAsset = asset;
        var project = _host.Project;
        _summary.Text = clip?.Name ?? "No clip selected";
        if (clip is null)
        {
            _summaryDetails.Text =
                "Choose a video, audio, title or adjustment clip on the timeline.";
            _selectionState.Text = "NO SELECTION";
            _selectionState.Foreground = EditorTheme.Muted;
        }
        else
        {
            var kind = clip.IsAdjustmentLayer ? "ADJUSTMENT LAYER" :
                clip.Title is not null ? "TITLE GRAPHIC" :
                clip.IsAudio ? "AUDIO" : "VIDEO";
            _summaryDetails.Text =
                $"{kind}  ·  {project.Tracks[clip.TrackIndex].Name}\n" +
                $"IN  {clip.Start:0.00}s   ·   DURATION  {clip.Duration:0.00}s";
            var locked = project.LockedTracks[clip.TrackIndex];
            _selectionState.Text = locked ? "TRACK LOCKED  ·  READ ONLY" :
                "EDITABLE  ·  CHANGES ARE UNDOABLE";
            _selectionState.Foreground = locked ? EditorTheme.Muted :
                EditorTheme.Positive;
        }

        var unlocked = clip is not null && !project.LockedTracks[clip.TrackIndex];
        _title.IsEnabled = unlocked;
        _videoSection.IsEnabled = unlocked;
        _transformSection.IsEnabled = unlocked;
        _transitionSection.IsEnabled = unlocked;
        _audioSection.IsEnabled = unlocked;
        _resetAll.IsEnabled = unlocked;
        Keyframes.ShowSelection(clip, unlocked);
        UpdateSectionVisibility(clip, asset);
    }

    private void UpdateSectionVisibility(TimelineClip? clip, MediaAsset? asset)
    {
        var mode = _sectionFilter.SelectedIndex;
        var all = mode <= 0;
        var effects = all || mode == 1;
        var motion = all || mode == 2;
        var audio = all || mode == 3;
        var animation = all || mode == 4;
        var videoClip = clip is { IsAudio: false };
        var sound = clip is not null &&
            (clip.IsAudio || (asset?.HasAudio ?? false));
        var sourceClip = clip is not null && !clip.IsAdjustmentLayer &&
            clip.Title is null && !string.IsNullOrEmpty(clip.MediaId);

        _titleCard.IsVisible = motion && clip?.Title is not null;
        _effectsCard.IsVisible = effects && clip is not null &&
            clip.Title is null;
        _lookCard.IsVisible = effects && videoClip;
        _transitionCard.IsVisible = effects && videoClip;
        _transformCard.IsVisible = motion && videoClip &&
            clip?.IsAdjustmentLayer != true;
        _maskCard.IsVisible = effects && videoClip;
        _keyingCard.IsVisible = effects && sourceClip && videoClip;
        _stabilizationCard.IsVisible = motion && sourceClip && videoClip;
        _timeRemapCard.IsVisible = motion && sourceClip;
        _audioCard.IsVisible = audio && sound;
        _mixerCard.IsVisible = audio;
        _keyframesCard.IsVisible = animation;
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
        _rotation.Show(values?.RotationDegrees ?? 0, clip?.Id);
        _zoom.Show(values?.Zoom ?? 1, clip?.Id);
        _positionX.Show(values?.PositionX ?? 0, clip?.Id);
        _positionY.Show(values?.PositionY ?? 0, clip?.Id);
        _volume.Show(values?.VolumeDb ?? 0, clip?.Id);
        _opacity.Show(clip?.Opacity ?? 1, clip?.Id);
        // Draggable transition handles can exceed the old fixed 3-second
        // preset range, so the property sliders must show their real value.
        var maxFade = Math.Max(3, clip?.Duration ?? 3);
        _videoFadeIn.Maximum = maxFade;
        _videoFadeOut.Maximum = maxFade;
        _audioFadeIn.Maximum = maxFade;
        _audioFadeOut.Maximum = maxFade;
        _videoFadeIn.Show(clip?.VideoFadeIn ?? 0, clip?.Id);
        _videoFadeOut.Show(clip?.VideoFadeOut ?? 0, clip?.Id);
        _audioFadeIn.Show(clip?.AudioFadeIn ?? 0, clip?.Id);
        _audioFadeOut.Show(clip?.AudioFadeOut ?? 0, clip?.Id);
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

/// <summary>
/// Shared layout grammar for dynamic inspector sections. A standard
/// collapsible card keeps the editing inspector compact without hiding
/// any existing controls or changing their binding and undo behaviour.
/// </summary>
internal static class InspectorUi
{
    public static TextBlock SectionTitle(string title) => new()
    {
        Text = title, FontSize = 11, FontWeight = FontWeight.SemiBold,
        Foreground = EditorTheme.Accent,
        Margin = new Thickness(0, 5, 0, 2),
        TextWrapping = TextWrapping.Wrap
    };

    public static Border SectionCard(string title, string description,
        Control content, bool expanded = false)
    {
        var header = new StackPanel { Spacing = 3 };
        header.Children.Add(EditorTheme.SectionLabel(title));
        header.Children.Add(new TextBlock
        {
            Text = description, FontSize = 11,
            Foreground = EditorTheme.Secondary,
            TextWrapping = TextWrapping.Wrap, LineHeight = 15
        });
        var expander = new Expander
        {
            Header = header,
            Content = new Border
            {
                Padding = new Thickness(0, 10, 0, 3), Child = content
            },
            IsExpanded = expanded,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        return EditorTheme.Card(expander);
    }
}
