using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Viewer-only interaction and effects comparison. All drag edits go through
/// TimelineState history and the existing effect/keyframe model. Snapshot,
/// bypass and guides are never persisted and never enter export capture.
/// </summary>
public partial class MainWindow
{
    private ViewerTransformOverlay? _viewerTransform;
    private KeyframeMotionPath? _viewerMotionPath;
    private bool _viewerMotionPathEnabled;
    private ViewerComparisonOverlay? _viewerComparison;
    private Button? _viewerTransformButton, _viewerGuidesButton,
        _viewerSnapButton, _viewerComparisonButton,
        _viewerCaptureButton, _viewerBypassButton;
    private Slider? _viewerCompareSplit;
    private TextBlock? _viewerPreviewFeedback;
    private bool _viewerTransformEnabled, _viewerGuidesEnabled;
    private bool _viewerSnapEnabled = true, _viewerBypassEffects;
    private string? _viewerBypassClipId, _viewerBypassSequenceId;
    private string? _viewerDragClipId;
    private string? _viewerSnapshotClipId, _viewerSnapshotSequenceId;
    private long _viewerSnapshotFrame = -1;
    private long _viewerDisplayedFrame = -1;
    private bool _viewerDisplayedFrameValid;

    private Control BuildViewerInteractionToolbar()
    {
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 2)
        };
        Button Tool(string title, string tip, Action action)
        {
            var button = new Button
            {
                Content = title, Classes = { "ghost" },
                Padding = new Thickness(9, 5), FontSize = 11
            };
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) => action();
            tools.Children.Add(button);
            return button;
        }

        _viewerTransformButton = Tool("Transform: Off",
            "Drag inside the clip to move it, corner handles to zoom, or the " +
            "round handle to rotate. Shift bypasses snapping.",
            ToggleViewerTransform);
        Tool("Motion path", "Toggle interactive position path. Use + Transform keys to add synchronized X/Y points.", () =>
        {
            _viewerMotionPathEnabled = !_viewerMotionPathEnabled;
            if (_viewerMotionPathEnabled)
            {
                _viewerTransformEnabled = false;
                if (_keyColorPicker?.Active == true) CancelKeyColorPicker();
            }
            UpdateViewerTransformOverlay();
            UpdateViewerToolButtons();
            if(_viewerMotionPathEnabled)SeekTo(_project.PlayheadSeconds);
            SetStatus(_viewerMotionPathEnabled ? "Motion path enabled." : "Motion path hidden.");
        });
        Tool("+ Transform keys",
            "Create Rotation, Zoom, Position X and Position Y keyframes at " +
            "the playhead; handles then edit the keyed values.",
            AddViewerTransformKeys);
        Tool("Reset transform",
            "Reset selected clip rotation, zoom and position at the playhead " +
            "in one undo step, preserving animated keys.",
            ResetViewerTransform);
        _viewerGuidesButton = Tool("Guides: Off",
            "Show a rule-of-thirds crop/composition grid (not exported).",
            () =>
            {
                _viewerGuidesEnabled = !_viewerGuidesEnabled;
                if (_viewerTransform is not null)
                    _viewerTransform.Guides = _viewerGuidesEnabled;
                UpdateViewerToolButtons();
            });
        _viewerSnapButton = Tool("Snap: On",
            "Snap moved clips to canvas centre and angles to 15° increments. " +
            "Hold Shift while dragging to bypass snapping.",
            () =>
            {
                _viewerSnapEnabled = !_viewerSnapEnabled;
                if (_viewerTransform is not null)
                    _viewerTransform.Snapping = _viewerSnapEnabled;
                UpdateViewerToolButtons();
            });
        _viewerCaptureButton = Tool("Capture A",
            "Freeze the current composited frame for before/after comparison. " +
            "A is an on-screen snapshot, not a saved render or project edit.",
            CaptureViewerSnapshot);
        _viewerComparisonButton = Tool("Compare: B",
            "Cycle between live B, adjustable A/B split and frozen A. " +
            "Comparison requires a snapshot from the same clip and frame.",
            CycleViewerComparison);
        _viewerCompareSplit = new Slider
        {
            Minimum = 0, Maximum = 100, Value = 50, Width = 100,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = false
        };
        ToolTip.SetTip(_viewerCompareSplit, "A/B split position (left = A, right = B)");
        _viewerCompareSplit.ValueChanged += (_, _) =>
        {
            if (_viewerComparison is not null)
                _viewerComparison.Split = _viewerCompareSplit.Value / 100;
        };
        tools.Children.Add(_viewerCompareSplit);
        _viewerBypassButton = Tool("Bypass FX: Off",
            "Temporarily preview the selected clip without its video effects, " +
            "transforms, grade, keying, masks or blend. Never changes export.",
            ToggleViewerBypass);
        var clear = Tool("Clear A", "Discard the temporary A snapshot.",
            ClearViewerSnapshot);
        AddProfessionalViewerTools(tools);
        _viewerPreviewFeedback = new TextBlock
        {
            Text = "Preview ready", FontSize = 11,
            Foreground = EditorTheme.Secondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        tools.Children.Add(_viewerPreviewFeedback);
        var scroll = new ScrollViewer
        {
            Content = tools,
            HorizontalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        ToolTip.SetTip(clear, "Clear the captured comparison reference frame.");
        UpdateViewerToolButtons();
        return scroll;
    }

    private void UpdateViewerToolButtons()
    {
        if (_viewerTransformButton is not null)
            _viewerTransformButton.Content = _viewerTransformEnabled
                ? "Transform: On" : "Transform: Off";
        if (_viewerGuidesButton is not null)
            _viewerGuidesButton.Content = _viewerGuidesEnabled
                ? "Guides: On" : "Guides: Off";
        if (_viewerSnapButton is not null)
            _viewerSnapButton.Content = _viewerSnapEnabled
                ? "Snap: On" : "Snap: Off";
        if (_viewerBypassButton is not null)
            _viewerBypassButton.Content = _viewerBypassEffects
                ? "Bypass FX: On" : "Bypass FX: Off";
        if (_viewerComparisonButton is not null)
        {
            var mode = _viewerComparison?.Mode ?? ViewerComparisonMode.After;
            _viewerComparisonButton.Content = mode switch
            {
                ViewerComparisonMode.Split => "Compare: Split",
                ViewerComparisonMode.Before => "Compare: A",
                _ => "Compare: B"
            };
        }
        if (_viewerCompareSplit is not null)
            _viewerCompareSplit.IsEnabled =
                _viewerComparison?.Mode == ViewerComparisonMode.Split;
        if (_viewerCaptureButton is not null)
            _viewerCaptureButton.IsEnabled = _viewerDisplayedFrameValid &&
                _viewerImage?.IsVisible == true;
        RefreshProfessionalViewerTools();
    }

    private void SetViewerPreviewFeedback(string status)
    {
        if (_viewerPreviewFeedback is not null)
            _viewerPreviewFeedback.Text = status;
    }

    private void ConfigureViewerMotionPath()
    {
        if (_viewerMotionPath is not { } path) return;
        path.SeekRequested += SeekTo;
        path.EditStarting += () => { PausePlayback(); BeginEdit(); };
        path.Edited += () =>
        {
            if (SelectedClip() is not { } clip) return;
            MarkLiveTimelineDirty();
            _inspector?.Keyframes.InvalidateCurve();
            QueueEffectRefresh(clip);
        };
        path.EditCompleted += () => { CommitEdit(); UpdateInspector(); };
    }

    private void ConfigureViewerTransform()
    {
        if (_viewerTransform is null) return;
        _viewerTransform.EditStarted += () =>
        {
            var clip = SelectedClip();
            if (clip is null || clip.IsAudio ||
                _project.LockedTracks[clip.TrackIndex]) return;
            PausePlayback();
            _viewerDragClipId = clip.Id;
            BeginEdit();
        };
        _viewerTransform.Edited += (action, values) =>
        {
            var clip = SelectedClip();
            if (clip is null || clip.Id != _viewerDragClipId ||
                _project.LockedTracks[clip.TrackIndex] ||
                !(_project.PlayheadSeconds >= clip.Start &&
                  _project.PlayheadSeconds < clip.Start + clip.Duration))
                return;
            var localTime = ClipRelativeTime(clip);
            void Apply(ClipKeyframeProperty property, double value) =>
                ClipTransformEditing.Set(clip, property, localTime, value);
            switch (action)
            {
                case ViewerTransformAction.Move:
                    Apply(ClipKeyframeProperty.PositionX, values.PositionX);
                    Apply(ClipKeyframeProperty.PositionY, values.PositionY);
                    break;
                case ViewerTransformAction.Scale:
                    Apply(ClipKeyframeProperty.Zoom, values.Zoom);
                    break;
                case ViewerTransformAction.Rotate:
                    Apply(ClipKeyframeProperty.Rotation, values.Rotation);
                    break;
            }
            MarkLiveTimelineDirty();
            _inspector?.Keyframes.InvalidateCurve();
            QueueEffectRefresh(clip);
            UpdateInspector();
        };
        _viewerTransform.EditFinished += () =>
        {
            if (_viewerDragClipId is null) return;
            _viewerDragClipId = null;
            CommitEdit();
            UpdateInspector();
            SetStatus("Updated clip transform with one undo step.");
        };
    }

    private void ToggleViewerTransform()
    {
        if (!_viewerTransformEnabled)
        {
            if (!CanEditViewerTransform(SelectedClip())) return;
            if (_keyColorPicker?.Active == true) CancelKeyColorPicker();
        }
        _viewerTransformEnabled = !_viewerTransformEnabled;
        if (_viewerTransformEnabled) _viewerMotionPathEnabled = false;
        UpdateViewerTransformOverlay();
        UpdateViewerToolButtons();
    }

    private void AddViewerTransformKeys()
    {
        var clip = SelectedClip();
        if (!CanEditViewerTransform(clip)) return;
        var time = ClipRelativeTime(clip!);
        BeginEdit();
        var before=clip!.Keyframes.ToArray();
        foreach (var property in new[]
        {
            ClipKeyframeProperty.Rotation, ClipKeyframeProperty.Zoom,
            ClipKeyframeProperty.PositionX, ClipKeyframeProperty.PositionY
        })
            if(!ClipKeyframeMath.InsertEvaluated(clip,property,time))
            {
                clip.Keyframes.Clear();clip.Keyframes.AddRange(before);
                CommitEdit();SetStatus("Cannot add all transform keys within the animation limit.");return;
            }
        CommitEdit();
        QueueEffectRefresh(clip!);
        UpdateInspector();
        SetStatus("Added rotation, zoom and position keyframes at the playhead.");
    }

    private void ResetViewerTransform()
    {
        var clip = SelectedClip();
        if (!CanEditViewerTransform(clip)) return;
        var time = ClipRelativeTime(clip!);
        BeginEdit();
        ClipTransformEditing.Set(clip!, ClipKeyframeProperty.Rotation, time, 0);
        ClipTransformEditing.Set(clip!, ClipKeyframeProperty.Zoom, time, 1);
        ClipTransformEditing.Set(clip!, ClipKeyframeProperty.PositionX, time, 0);
        ClipTransformEditing.Set(clip!, ClipKeyframeProperty.PositionY, time, 0);
        CommitEdit();
        QueueEffectRefresh(clip!);
        UpdateInspector();
        SetStatus("Reset selected clip transform at playhead (undoable).");
    }

    private bool CanEditViewerTransform(TimelineClip? clip)
    {
        if (clip is not { IsAudio: false, IsAdjustmentLayer: false } ||
            _project.LockedTracks[clip.TrackIndex] ||
            _project.PlayheadSeconds < clip.Start ||
            _project.PlayheadSeconds >= clip.Start + clip.Duration)
        {
            SetStatus("Place the playhead inside an unlocked video/title clip.");
            return false;
        }
        return true;
    }

    private void UpdateViewerTransformOverlay()
    {
        if (_viewerTransform is null) return;
        var clip = SelectedClip();
        var settings = _project.SequenceSettings;
        var positionSpace = settings.FitWithin(
            FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
        var aspect = settings.AspectRatio;
        var asset = clip is null ? null :
            _project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        var sourceAspect = asset is { Width: > 0, Height: > 0 }
            ? Math.Abs(asset.RotationDegrees) % 180 == 90
                ? asset.Height / (double)asset.Width
                : asset.Width / (double)asset.Height
            : aspect;
        var local = clip is null ? 0 : ClipRelativeTime(clip);
        var values = clip?.GetEffectsAt(local);
        _viewerTransform.Show(clip?.Id,
            new ViewerTransformValues(
                values?.RotationDegrees ?? 0, values?.Zoom ?? 1,
                values?.PositionX ?? 0, values?.PositionY ?? 0),
            sourceAspect, aspect, clip?.Fit ?? CanvasFit.Fit,
            positionSpace.Width, positionSpace.Height,
            _viewerTransformEnabled && clip is { IsAudio: false, IsAdjustmentLayer: false } &&
            _project.PlayheadSeconds >= clip.Start &&
            _project.PlayheadSeconds < clip.Start + clip.Duration &&
            !_project.LockedTracks[clip.TrackIndex] &&
            _keyColorPicker?.Active != true);
        if (_viewerMotionPath is { } path)
        {
            var visible = _viewerMotionPathEnabled && !_viewerTransformEnabled &&
                _keyColorPicker?.Active != true && clip is { IsAudio: false, IsAdjustmentLayer: false };
            if (!visible || (clip is not null && _project.LockedTracks[clip.TrackIndex])) path.FinishGesture();
            path.IsVisible = visible;
            path.IsHitTestVisible = visible && clip is not null && !_project.LockedTracks[clip.TrackIndex];
            path.CanvasAspect = aspect;
            path.PositionWidth = positionSpace.Width;
            path.PositionHeight = positionSpace.Height;
            path.Show(visible ? clip : null, _project.PlayheadSeconds);
        }
        if (_maskOverlay is not null)
            _maskOverlay.IsHitTestVisible =
                !_viewerTransformEnabled && !_viewerMotionPathEnabled && _keyColorPicker?.Active != true &&
                _maskOverlay.Editable;
        RefreshViewerComparisonValidity();
    }

    private void OnViewerSelectionChanged()
    {
        var clipId = SelectedClip()?.Id;
        var sequenceId = _project.ActiveSequenceId;
        var resetBypass = _viewerBypassEffects &&
            (clipId != _viewerBypassClipId ||
             sequenceId != _viewerBypassSequenceId);
        if (resetBypass)
        {
            _viewerBypassEffects = false;
            _viewerBypassClipId = _viewerBypassSequenceId = null;
            InvalidateViewerPreview();
        }
        if (_viewerComparison?.HasSnapshot == true &&
            (clipId != _viewerSnapshotClipId ||
             sequenceId != _viewerSnapshotSequenceId))
            ClearViewerSnapshot();
        UpdateViewerTransformOverlay();
        UpdateViewerToolButtons();
    }

    private void OnViewerFramePresented(double frameTime, bool currentRevision)
    {
        _viewerDisplayedFrame = SequenceTimecode.FrameAt(
            frameTime, _project.SequenceSettings.FrameRate);
        var captureAvailabilityChanged =
            _viewerDisplayedFrameValid != currentRevision;
        _viewerDisplayedFrameValid = currentRevision;
        _timelineAcceptanceSubmission?.Invoke(_viewerDisplayedFrame, "Software submission", currentRevision);
        RefreshViewerComparisonValidity(_viewerDisplayedFrame);
        if (captureAvailabilityChanged)
            UpdateViewerToolButtons();
        if (currentRevision)
        {
            var clip = SelectedClip();
            if (_viewerMotionPath?.IsVisible == true) _viewerMotionPath.Show(clip, frameTime);
            var localTime = clip is null ? 0 :
                Math.Clamp(SequenceTimecode.SnapSeconds(
                    Math.Max(0, frameTime - clip.Start),
                    _project.SequenceSettings.FrameRate), 0, clip.Duration);
            var values = clip?.GetEffectsAt(localTime);
            var render = _viewerBypassEffects ? "BYPASSED (viewer)" : "Rendered";
            SetViewerPreviewFeedback(values is null
                ? $"{render} · composite"
                : $"{render} · R {values.RotationDegrees:0.#}° " +
                  $"Z {values.Zoom:0.##}× · " +
                  $"{clip!.EffectStack.Count(effect => effect.Enabled)} FX");
        }
    }

    private void CaptureViewerSnapshot()
    {
        if (SelectedClip() is null)
        {
            SetStatus("Select a clip before capturing a comparison reference.");
            return;
        }
        if (_viewerComparison is null || _previewBitmap is null ||
            !_viewerDisplayedFrameValid || _viewerImage?.IsVisible != true)
        {
            SetStatus("Wait for the current preview frame before capturing A.");
            return;
        }
        // Stop the picture/audio clock first so A and B refer to one
        // exact timeline frame rather than two moving moments.
        PausePlayback();
        var width = FfmpegMediaService.PreviewWidth;
        var height = FfmpegMediaService.PreviewHeight;
        var buffer = new byte[width * height * 4];
        using (var bitmap = _previewBitmap.Lock())
        {
            var rowBytes = width * 4;
            if (bitmap.RowBytes == rowBytes)
                Marshal.Copy(bitmap.Address, buffer, 0, buffer.Length);
            else
                for (var row = 0; row < height; row++)
                    Marshal.Copy(IntPtr.Add(bitmap.Address, row * bitmap.RowBytes),
                        buffer, row * rowBytes, rowBytes);
        }
        _viewerComparison.Capture(buffer, width, height);
        _viewerSnapshotClipId = SelectedClip()?.Id;
        _viewerSnapshotSequenceId = _project.ActiveSequenceId;
        _viewerSnapshotFrame = _viewerDisplayedFrame;
        _viewerComparison.Mode = ViewerComparisonMode.Split;
        RefreshViewerComparisonValidity();
        UpdateViewerToolButtons();
        SetStatus("Captured A. Adjust an effect, then compare frozen A with live B.");
    }

    private void ClearViewerSnapshot()
    {
        _viewerComparison?.Clear();
        _viewerSnapshotFrame = -1;
        _viewerSnapshotClipId = _viewerSnapshotSequenceId = null;
        UpdateViewerToolButtons();
    }

    private void RefreshViewerComparisonValidity(long? displayedFrame = null)
    {
        if (_viewerComparison?.HasSnapshot != true) return;
        var frame = displayedFrame ?? SequenceTimecode.FrameAt(
            _project.PlayheadSeconds, _project.SequenceSettings.FrameRate);
        if ((_viewerSnapshotFrame != frame ||
             _viewerSnapshotSequenceId != _project.ActiveSequenceId ||
             _viewerSnapshotClipId != SelectedClip()?.Id) &&
            _viewerComparison.Mode != ViewerComparisonMode.After)
        {
            _viewerComparison.Mode = ViewerComparisonMode.After;
            UpdateViewerToolButtons();
        }
    }

    private void CycleViewerComparison()
    {
        if (_viewerComparison?.HasSnapshot != true)
        {
            SetStatus("Capture A at the current frame to enable comparison.");
            return;
        }
        var frame = SequenceTimecode.FrameAt(
            _project.PlayheadSeconds, _project.SequenceSettings.FrameRate);
        if (_viewerSnapshotFrame != frame ||
            _viewerSnapshotClipId != SelectedClip()?.Id ||
            _viewerSnapshotSequenceId != _project.ActiveSequenceId)
        {
            SetStatus("A is from another frame or clip. Capture a new A here.");
            return;
        }
        _viewerComparison.Mode = _viewerComparison.Mode switch
        {
            ViewerComparisonMode.After => ViewerComparisonMode.Split,
            ViewerComparisonMode.Split => ViewerComparisonMode.Before,
            _ => ViewerComparisonMode.After
        };
        UpdateViewerToolButtons();
    }

    private void ToggleViewerBypass()
    {
        var clip = SelectedClip();
        if (clip is null || clip.IsAudio || clip.IsAdjustmentLayer)
        {
            SetStatus("Select a video or title clip for temporary FX bypass.");
            return;
        }
        PausePlayback();
        _viewerBypassEffects = !_viewerBypassEffects;
        _viewerBypassClipId = _viewerBypassEffects ? clip.Id : null;
        _viewerBypassSequenceId = _viewerBypassEffects ?
            _project.ActiveSequenceId : null;
        InvalidateViewerPreview();
        UpdateViewerToolButtons();
        SetStatus(_viewerBypassEffects
            ? "FX bypass is on for the selected clip's preview only; export stays unchanged."
            : "Normal clip effects restored in preview.");
    }

    private void InvalidateViewerPreview()
    {
        _scrubSnapshots.Clear();
        _effectRefreshCancellation?.Cancel();
        _renderCache.SetManualViewerBypass(_viewerBypassEffects);
        if (_nativeCachePlayback is not null) InvalidateGpuPlanForEdit();
        _seekCancellation?.Cancel();
        _seekBurstActive = false;
        _stillCache.Clear();
        // Bypass/comparison changes the rendered graph without a new
        // project revision, so a refined paused frame is stale too.
        ClearHighFidelityStill();
        _viewerDisplayedFrameValid = false;
        SetViewerPreviewFeedback("Refreshing composite…");
        if (_playingRequested) PlayCurrentSegment();
        else QueueStillPreview();
    }

    /// <summary>
    /// Neutralise only the selected clip in an immutable viewer snapshot.
    /// The project, undo history, normal export capture and background
    /// rendering semantics are never modified.
    /// </summary>
    private RenderSequence ApplyViewerEffectBypass(RenderSequence sequence)
    {
        if (!_viewerBypassEffects ||
            _project.ActiveSequenceId != _viewerBypassSequenceId)
            return sequence;
        var selected = SelectedClip();
        if (selected is null || selected.Id != _viewerBypassClipId) return sequence;
        var index = _project.Clips.IndexOf(selected);
        if (index < 0 || index >= sequence.Clips.Count) return sequence;
        var clips = sequence.Clips.ToArray();
        var video = clips[index];
        if (video.IsAudio) return sequence;
        clips[index] = video with
        {
            Effects = video.Effects with
            {
                RotationDegrees = 0, Zoom = 1, PositionX = 0, PositionY = 0,
                EffectPreset = ClipEffectPreset.None,
                Grade = new ColorGrade(), Opacity = 1,
                EffectStack = Array.Empty<StackEffect>(),
                Masks = Array.Empty<ClipMask>(),
                Key = new VideoKeySettings()
            },
            Keyframes = video.Keyframes.Where(key =>
                key.Property is not (ClipKeyframeProperty.Rotation or
                    ClipKeyframeProperty.Zoom or ClipKeyframeProperty.PositionX or
                    ClipKeyframeProperty.PositionY)).ToArray(),
            Fit = CanvasFit.Fit,
            BlendMode = ClipBlendMode.Normal
        };
        return sequence with { Clips = clips };
    }
}
