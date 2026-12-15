using Avalonia.Controls;
using Avalonia.Interactivity;
using CrypticVideo.Inspector;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Hosts the clip inspector (<see cref="ClipInspector"/>). The inspector
/// owns its own controls; the editor supplies the selection and routes its
/// edits into undo history and preview refresh. Feature sections built in
/// other partials (auto reframe, adjustment strength, transition settings) are passed in
/// and keep syncing themselves from <see cref="UpdateInspector"/>.
/// </summary>
public partial class MainWindow : IClipEditHost
{
    private ClipInspector? _inspector;

    private Control BuildInspectorPanel()
    {
        // Feature sections first: the inspector lays them out among its own.
        var sections = new InspectorSections(
            AutoReframe: BuildAutoReframeButton(),
            AdjustmentStrength: BuildAdjustmentStrengthPanel(),
            TransitionSettings: BuildProfessionalTransitionSettings(),
            ApplyVideoTransition: SelectTransitionInInspector,
            OpenEffectPresets: () => EffectPresets_Click(null, new RoutedEventArgs()),
            ApplyEffect: ApplyTimelineEffect);
        _inspector = new ClipInspector(this, sections);
        return PanelFrame("inspector", _inspector);
    }

    private void UpdateInspector()
    {
        // Selection changes and setting combo boxes can trigger their own
        // Avalonia change events. Guard the *entire* model-to-view update,
        // not just Sync(), to prevent a refresh from writing transform
        // values back into the clip or restarting the edit history.
        if (_inspector is null || _updatingEffects) return;
        _updatingEffects = true;
        try
        {
            var clip = SelectedClip();
            var asset = clip?.MediaId is { } mediaId ?
                TimelineMediaLookup.For(_project.Media).GetValueOrDefault(mediaId) : null;
            if (_adjustmentStrengthPanel is not null)
                _adjustmentStrengthPanel.IsVisible = clip?.IsAdjustmentLayer == true;
            _inspector.ShowSelection(clip, asset);
            _inspector.Sync(clip);
            var values = clip is null ? null : clip.GetEffectsAt(ClipRelativeTime(clip));
            _adjustmentStrengthSlider?.Show(values?.AdjustmentStrength ?? 1, clip?.Id);
            if (_adjustmentStrengthSlider is { } strength)
            {
                var points = clip?.Keyframes.Where(key =>
                    key.Property == ClipKeyframeProperty.AdjustmentStrength)
                    .ToArray() ?? Array.Empty<ClipKeyframe>();
                var at = clip is null ? 0 : ClipRelativeTime(clip);
                strength.ShowAnimationState(points.Length > 0,
                    points.Any(key => Math.Abs(key.Time - at) <=
                        .5 / Math.Max(1, _project.FrameRate) + 1e-6));
            }
            SyncColorWorkspaceControls(clip);
            SyncProfessionalTransitionSettings(clip);
            _audioWorkspaceMix?.Sync();
            SyncAudioWorkspaceControls();
            UpdateViewerTransformOverlay();
        }
        finally { _updatingEffects = false; }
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
    void IClipEditHost.MarkDirty() => MarkLiveTimelineDirty();
    void IClipEditHost.RefreshInspector() => UpdateInspector();
    void IClipEditHost.BrowseMotionTemplates() =>
        MotionTemplates_Click(null, new RoutedEventArgs());
    void IClipEditHost.SetStatus(string message) => SetStatus(message);
    void IClipEditHost.SeekTo(double seconds) => SeekTo(seconds);
    void IClipEditHost.PausePlayback() => PausePlayback();

    void IClipEditHost.RefreshStill(bool dropCachedStills, bool stopSeekBurst)
    {
        if (stopSeekBurst)
        {
            _seekCancellation?.Cancel();
            _seekBurstActive = false;
        }
        if (dropCachedStills) _stillCache.Clear();
        Timeline.Refresh();
        QueueStillPreview();
    }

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
