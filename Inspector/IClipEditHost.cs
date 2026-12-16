using CrypticVideo.Models;

namespace CrypticVideo.Inspector;

/// <summary>
/// What the clip inspector needs from the editor. The inspector reads the
/// selected clip and project, and makes every change through these calls so
/// edits land in the editor's undo history and refresh the preview, exactly
/// as edits made anywhere else do.
/// </summary>
internal interface IClipEditHost
{
    EditorProject Project { get; }
    TimelineClip? SelectedClip { get; }

    /// <summary>
    /// True while the editor copies model values into the controls. Control
    /// changes during that time are not user edits and must be ignored.
    /// </summary>
    bool IsSyncing { get; }

    /// <summary>Start one undo step (pickers, buttons).</summary>
    void BeginEdit();

    /// <summary>Start or extend an undo step that coalesces a slider drag.</summary>
    void BeginEffectEdit();

    void CommitEdit();
    void MarkDirty();

    /// <summary>A clip's effect values changed: redraw graphs and refresh the preview.</summary>
    void ClipChanged(TimelineClip clip);

    /// <summary>A drag in progress changed a clip without a new revision: drop cached stills too.</summary>
    void ClipChangedLive(TimelineClip clip);

    /// <summary>Re-read every inspector section from the model.</summary>
    void RefreshInspector();

    /// <summary>Open the searchable motion-graphics template browser.</summary>
    void BrowseMotionTemplates();

    void SetStatus(string message);
    void SeekTo(double seconds);
    void PausePlayback();

    /// <summary>
    /// A clip's timing changed: redraw the timeline and the preview frame.
    /// <paramref name="dropCachedStills"/> when the same revision now shows
    /// different frames; <paramref name="stopSeekBurst"/> when a seek in
    /// flight would otherwise paint a stale frame.
    /// </summary>
    void RefreshStill(bool dropCachedStills, bool stopSeekBurst);

    /// <summary>The clip whose stabilised footage is being prepared, or null when none is.</summary>
    string? StabilizingClipId { get; }

    /// <summary>
    /// Prepare stabilised footage for the selected clip in the background.
    /// The editor owns the job, so it keeps running if the inspector is rebuilt.
    /// </summary>
    Task PrepareStabilizationAsync();

    void CancelStabilization();

    /// <summary>True while the viewer eyedropper waits for a click to sample a key colour.</summary>
    bool IsPickingKeyColor { get; }

    /// <summary>Arm the viewer eyedropper for the selected clip, or disarm it.</summary>
    void ToggleKeyColorPicker();

    void CancelKeyColorPicker();

    /// <summary>
    /// Change one track's mixer strip as part of a coalesced undo step. Every
    /// console showing the mix is updated, and playback picks it up.
    /// </summary>
    void ChangeTrackMix(int track, Func<AudioTrackSettings, AudioTrackSettings> edit);

    void ChangeMasterMix(Func<MasterAudioSettings, MasterAudioSettings> edit);

    /// <summary>
    /// The mask, polygon vertex and tracking target being worked on. The
    /// editor owns it because the viewer's mask overlay shares it.
    /// </summary>
    MaskSelection MaskSelection { get; }

    /// <summary>True while a motion-tracking pass runs; the masks cannot be edited meanwhile.</summary>
    bool IsTrackingMask { get; }

    /// <summary>
    /// Track the selected clip's active mask from the playhead in the
    /// background. The editor owns the job, so it keeps running if the inspector is rebuilt.
    /// </summary>
    Task TrackMaskAsync(bool backwards);
    Task IsolateSubjectAsync();
    Task RotoscopeSubjectAsync() => Task.CompletedTask;
    Task DenseSubjectAsync() => Task.CompletedTask;
    Task ConfigureSubjectModelAsync() => Task.CompletedTask;

    void CancelMaskTracking();

    /// <summary>Show the active mask of the selected clip in the viewer overlay.</summary>
    void RefreshMaskOverlay();

    /// <summary>The animated property shown in the inspector changed; the timeline shows the same lane.</summary>
    void KeyframePropertyChanged(ClipKeyframeProperty property);
}
