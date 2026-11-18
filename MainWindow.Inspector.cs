using Avalonia.Controls;
using CrypticVideo.Inspector;
using CrypticVideo.Models;

namespace CrypticVideo;

/// <summary>
/// Hosts the clip inspector (<see cref="ClipInspector"/>). The inspector
/// owns its own controls; the editor supplies the selection and routes its
/// edits into undo history and preview refresh. Feature sections built in
/// other partials (title editor, masks, keying, grading...) are passed in
/// and keep syncing themselves from <see cref="UpdateInspector"/>.
/// </summary>
public partial class MainWindow : IClipEditHost
{
    private ClipInspector? _inspector;

    private Control BuildInspectorPanel()
    {
        // Feature sections first: the inspector lays them out among its own.
        var sections = new InspectorSections(
            TitleEditor: BuildTitleEditor(),
            EffectStack: BuildStackEffectsPanel(),
            Masks: BuildMaskPanel(),
            Keying: BuildKeyingPanel(),
            Stabilization: BuildStabilizationPanel(),
            TimeRemap: BuildTimeRemapPanel(),
            AutoReframe: BuildAutoReframeButton(),
            ColorGrade: BuildColorGradePanel(),
            AdjustmentStrength: BuildAdjustmentStrengthPanel(),
            TransitionSettings: BuildProfessionalTransitionSettings(),
            AudioMixer: BuildAudioMixerPanel(),
            ApplyVideoTransition: SelectTransitionInInspector);
        _inspector = new ClipInspector(this, sections);
        return PanelFrame("inspector", _inspector);
    }

    private void UpdateInspector()
    {
        if (_inspector is null) return;
        var clip = SelectedClip();
        var asset = clip is null ? null : _project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        var unlocked = clip is not null && !_project.LockedTracks[clip.TrackIndex];
        if (_titleEffectsSection is not null)
        {
            _titleEffectsSection.IsVisible = clip?.Title is not null;
            _titleEffectsSection.IsEnabled = unlocked;
        }
        if (_adjustmentStrengthPanel is not null)
            _adjustmentStrengthPanel.IsVisible = clip?.IsAdjustmentLayer == true;
        _inspector.ShowSelection(clip, asset);

        _updatingEffects = true;
        try
        {
            SyncTitleEditor(clip?.Title);
            RefreshMotionGraphicsPanel(clip?.Title);
            _inspector.Sync(clip);
            var values = clip is null ? null : clip.GetEffectsAt(ClipRelativeTime(clip));
            _adjustmentStrengthSlider?.Show(values?.AdjustmentStrength ?? 1);
            SyncColorGradeControls(clip);
            SyncColorWorkspaceControls(clip);
            SyncStackEffects(clip);
            SyncMaskPanel(clip);
            SyncKeyingPanel(clip, asset);
            SyncStabilizationPanel(clip, asset);
            SyncTimeRemapPanel(clip);
            SyncProfessionalTransitionSettings(clip);
            SyncAudioMixerControls();
            SyncAudioWorkspaceControls();
        }
        finally { _updatingEffects = false; }
    }

    private void SyncTitleEditor(TitleGraphic? title)
    {
        if (_titleText is not null) _titleText.Text = title?.Text ?? "";
        if (_titleFont is not null) _titleFont.Text = title?.FontFamily ?? "Arial";
        if (_titleLayout is not null)
            _titleLayout.SelectedIndex = (int)(title?.Layout ?? TitleLayout.Center);
        if (_titleWeight is not null)
            _titleWeight.SelectedIndex = (title?.Bold ?? true) ? 1 : 0;
        if (_titleColor is not null) _titleColor.Text = title?.Color ?? "#FFFFFFFF";
        if (_titleOutlineColor is not null)
            _titleOutlineColor.Text = title?.OutlineColor ?? "#D9000000";
        if (_titleShadowColor is not null)
            _titleShadowColor.Text = title?.ShadowColor ?? "#99000000";
        if (_titlePanelColor is not null)
            _titlePanelColor.Text = title?.PanelColor ?? "#AA101726";
        if (_titleSize is not null) _titleSize.Value = title?.FontSize ?? 92;
        if (_titleOutline is not null)
            _titleOutline.Value = title?.OutlineWidth ?? 4;
        if (_titleShadowX is not null) _titleShadowX.Value = title?.ShadowX ?? 5;
        if (_titleShadowY is not null) _titleShadowY.Value = title?.ShadowY ?? 6;
        if (_titleShadowBlur is not null)
            _titleShadowBlur.Value = title?.ShadowBlur ?? 3;
    }

    /// <summary>An effect slider for a feature section, editing the selected clip.</summary>
    private EffectSlider BuildEffectControl(string title, double minimum, double maximum,
        double defaultValue, string unit, Action<TimelineClip, double> write) =>
        EffectSlider.ForClip(this, title, minimum, maximum, defaultValue, unit, write);

    private static TextBlock SectionTitle(string title) => InspectorUi.SectionTitle(title);

    private double ClipRelativeTime(TimelineClip clip) => EffectSlider.ClipTime(_project, clip);

    // Keyboard shortcuts act on the inspector's active keyframe property.
    private void AddKeyframeAtPlayhead() => _inspector?.Keyframes.AddAtPlayhead();
    private void RemoveKeyframeAtPlayhead() => _inspector?.Keyframes.RemoveAtPlayhead();
    private void JumpKeyframe(int direction) => _inspector?.Keyframes.Jump(direction);

    EditorProject IClipEditHost.Project => _project;
    TimelineClip? IClipEditHost.SelectedClip => SelectedClip();
    bool IClipEditHost.IsSyncing => _updatingEffects;
    void IClipEditHost.BeginEdit() => BeginEdit();
    void IClipEditHost.BeginEffectEdit() => BeginEffectEdit();
    void IClipEditHost.CommitEdit() => CommitEdit();
    void IClipEditHost.MarkDirty() => MarkDirty();
    void IClipEditHost.RefreshInspector() => UpdateInspector();
    void IClipEditHost.SetStatus(string message) => SetStatus(message);
    void IClipEditHost.SeekTo(double seconds) => SeekTo(seconds);

    void IClipEditHost.ClipChanged(TimelineClip clip)
    {
        _inspector?.Keyframes.InvalidateCurve();
        QueueEffectRefresh(clip);
    }

    void IClipEditHost.ClipChangedLive(TimelineClip clip)
    {
        _stillCache.Clear(); // Dragging changes the same revision until commit.
        QueueEffectRefresh(clip);
    }

    void IClipEditHost.KeyframePropertyChanged(ClipKeyframeProperty property)
    {
        Timeline.ActiveKeyframeProperty = property;
        Timeline.InvalidateVisual();
    }
}
