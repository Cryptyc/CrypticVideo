using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Effects workspace: a dockable browser with drag-to-clip and
/// double-click-to-selected-clip. Properties use the existing render
/// pipeline, project persistence and timeline edit history.
/// </summary>
public partial class MainWindow
{
    private bool _effectsBrowserVisible;

    private Control BuildEffectsPanel()
    {
        var browser = new EffectsBrowser();
        browser.EffectActivated += effect =>
        {
            var clip = SelectedClip();
            if (clip is null)
            {
                SetStatus("Select a timeline clip first, or drag the effect onto one.");
                return;
            }
            ApplyTimelineEffect(clip, effect);
        };
        return PanelFrame("effects", browser);
    }

    private void EditingWorkspace_Click(object? sender, RoutedEventArgs e) =>
        SwitchEffectsBrowser(false);

    private void EffectsWorkspace_Click(object? sender, RoutedEventArgs e) =>
        SwitchEffectsBrowser(true);

    private void SwitchEffectsBrowser(bool visible)
    {
        var changed = _effectsBrowserVisible != visible ||
            _colourWorkspaceVisible || _audioWorkspaceVisible;
        _effectsBrowserVisible = visible;
        _colourWorkspaceVisible = false;
        _audioWorkspaceVisible = false;
        if (changed) DockAll();
        UpdateEffectsWorkspaceButtons();
        SetStatus(visible
            ? "Effects Browser: drag a style, colour look or fade onto an unlocked timeline clip."
            : "Editing workspace: Media Bin restored. Effects can be edited in Clip Properties.");
    }

    private void ColorWorkspace_Click(object? sender, RoutedEventArgs e)
    {
        var changed = !_colourWorkspaceVisible || _audioWorkspaceVisible;
        _effectsBrowserVisible = false;
        _audioWorkspaceVisible = false;
        _colourWorkspaceVisible = true;
        if (changed) DockAll();
        _lastScopeFrame = -1;
        UpdateEffectsWorkspaceButtons();
        UpdateInspector();
        if (!_playingRequested) QueueStillPreview();
        SetStatus("Colour workspace: grade the selected video clip; " +
            "scopes monitor the composited preview.");
    }

    private void AudioWorkspace_Click(object? sender, RoutedEventArgs e)
    {
        var changed = !_audioWorkspaceVisible;
        _effectsBrowserVisible = false;
        _colourWorkspaceVisible = false;
        _audioWorkspaceVisible = true;
        if (changed) DockAll();
        UpdateEffectsWorkspaceButtons();
        UpdateInspector();
        SetStatus("Audio workspace: mix channel strips, automate gain/pan, " +
            "duck A2 under A1 dialogue, and inspect live loudness.");
    }

    private void UpdateEffectsWorkspaceButtons()
    {
        if (EditingWorkspaceButton is null ||
            EffectsWorkspaceButton is null || ColorWorkspaceButton is null ||
            AudioWorkspaceButton is null)
            return;
        var selected = Brush.Parse("#29334A");
        var activeText = Brush.Parse("#C1D6FF");
        var inactiveText = Brush.Parse("#A7B7CE");
        void Set(Button button, bool active)
        {
            button.Background = active ? selected : Brushes.Transparent;
            button.Foreground = active ? activeText : inactiveText;
        }
        Set(EditingWorkspaceButton,
            !_effectsBrowserVisible && !_colourWorkspaceVisible &&
            !_audioWorkspaceVisible);
        Set(EffectsWorkspaceButton, _effectsBrowserVisible);
        Set(ColorWorkspaceButton, _colourWorkspaceVisible);
        Set(AudioWorkspaceButton, _audioWorkspaceVisible);
    }

    private void OnTimelineEffectDropped(TimelineClip clip,
        TimelineEffectDefinition effect, double timelineTime)
    {
        var applied = ApplyTimelineEffect(clip, effect);
        // A drop should reveal its effect immediately, even if the
        // playhead was elsewhere. Don't interrupt actively playing video.
        if (applied && !_playingRequested && _project.Clips.Contains(clip) &&
            (timelineTime < _project.PlayheadSeconds - .04 ||
             timelineTime > _project.PlayheadSeconds + .04))
            SeekTo(Math.Clamp(timelineTime, clip.Start,
                clip.Start + Math.Max(0, clip.Duration - 0.001)));
    }

    private bool ApplyTimelineEffect(TimelineClip clip,
        TimelineEffectDefinition effect)
    {
        if (!_project.Clips.Contains(clip)) return false;
        if (_project.LockedTracks[clip.TrackIndex])
        {
            SetStatus("Unlock this timeline track before applying effects.");
            return false;
        }
        if (effect.Kind == TimelineEffectKind.VideoKey &&
            _project.Media.FirstOrDefault(asset => asset.Id == clip.MediaId)
                is not { HasVideo: true, IsStillImage: false })
        {
            SetStatus("Chroma/luma keying requires moving video footage.");
            return false;
        }
        if (effect.Kind == TimelineEffectKind.VideoStabilization &&
            _project.Media.FirstOrDefault(asset => asset.Id == clip.MediaId)
                is { IsStillImage: true })
        {
            SetStatus("Video stabilisation requires moving footage, not a still image.");
            return false;
        }
        if (!effect.CanApply(clip))
        {
            SetStatus(clip.EffectStack.Count >= StackEffectRules.MaxPerClip &&
                effect.CreatesStackInstance
                ? $"A clip supports at most {StackEffectRules.MaxPerClip} stacked effects."
                : $"'{effect.Name}' is not compatible with this clip type.");
            return false;
        }

        // One drop corresponds to exactly one undoable edit. Existing
        // pending slider edits must be completed before this transaction.
        BeginEdit();
        var changed = effect.Apply(clip);
        CommitEdit();
        if (!changed)
        {
            SetStatus($"{effect.Name} is already set on {clip.Name}.");
            return false;
        }

        QueueEffectRefresh(clip);
        SetStatus(effect.Kind == TimelineEffectKind.VideoStabilization
            ? $"Enabled stabilisation for {clip.Name}. " +
              "Use Analyse & prepare in Clip Properties to process the source."
            : $"Applied {effect.Name} to {clip.Name}. " +
              "Adjust the result in Clip Properties; Ctrl+Z to undo.");
        return true;
    }
}
