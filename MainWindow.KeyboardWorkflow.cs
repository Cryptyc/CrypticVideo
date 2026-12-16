using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private double? _keyboardMarkIn;
    private double? _keyboardMarkOut;
    private string? _keyboardMarkSequenceId;
    private string _keyboardHoveredPanelKey = "viewer";

    private void StepKeyboardFrames(int frames)
    {
        var fps = Math.Max(1, _project.FrameRate);
        var current = (long)Math.Round(_project.PlayheadSeconds * fps,
            MidpointRounding.AwayFromZero);
        var end = Math.Max(0L, (long)Math.Ceiling(
            _project.ActiveSequence.DurationSeconds * fps));
        var next = Math.Clamp(current + frames, 0L, end);
        SeekTo(next / (double)fps);
    }

    private void JumpTimelineBoundary(bool end)
    {
        var last = Math.Max(0, _project.ActiveSequence.DurationSeconds);
        var fps = Math.Max(1, _project.FrameRate);
        SeekTo(end ? Math.Ceiling(last * fps) / fps : 0);
    }

    private void SetKeyboardMark(bool markIn)
    {
        if (_keyboardMarkSequenceId != _project.ActiveSequenceId)
        {
            _keyboardMarkIn = null;
            _keyboardMarkOut = null;
            _keyboardMarkSequenceId = _project.ActiveSequenceId;
        }
        var time = TimelineEditing.Quantize(_project, _project.PlayheadSeconds);
        if (markIn) _keyboardMarkIn = time;
        else _keyboardMarkOut = time;
        SetStatus($"Marked {(markIn ? "In" : "Out")} at " +
            $"{time:0.000}s • " +
            $"In: {_keyboardMarkIn?.ToString("0.000") ?? "—"} • " +
            $"Out: {_keyboardMarkOut?.ToString("0.000") ?? "—"}");
    }

    private bool HasValidMarkedRange(out double start, out double end)
    {
        start = _keyboardMarkIn ?? 0;
        end = _keyboardMarkOut ?? 0;
        return _keyboardMarkSequenceId == _project.ActiveSequenceId &&
            _keyboardMarkIn.HasValue && _keyboardMarkOut.HasValue &&
            end > start + TimelineEditing.Frame(_project) * .5;
    }

    private void SelectMarkedRange()
    {
        if (!HasValidMarkedRange(out var start, out var end))
        {
            SetStatus("Set In (I) and Out (O) on this sequence first."); return;
        }
        var clips = _project.Clips.Where(c =>
            c.Start < end - 1e-7 && c.Start + c.Duration > start + 1e-7);
        var ids = TimelineEditing.WithLinkedClips(_project,
            clips.Select(c => c.Id)).Select(c => c.Id).ToArray();
        Timeline.SelectClips(ids);
        SetStatus($"Selected {ids.Length} clips intersecting the marked range.");
    }

    private void RippleDeleteMarkedRange()
    {
        if (!HasValidMarkedRange(out var start, out var end))
        {
            SetStatus("Set In (I) and Out (O) on this sequence first."); return;
        }
        var succeeded = false;
        TimelineKeyboardEdit(() =>
        {
            var tracks = ProfessionalTrimEditing.MarkedRippleTracks(_project, start);
            if (tracks.Count == 0) return false;
            succeeded = TimelineEditing.RippleDeleteRange(_project, start, end, tracks);
            if (succeeded)
            {
                var old = _project.PlayheadSeconds;
                _project.PlayheadSeconds = Math.Clamp(old >= end
                    ? old - (end - start)
                    : Math.Min(old, start), 0,
                    _project.ActiveSequence.DurationSeconds);
            }
            return succeeded;
        }, "Ripple deleted the marked range.",
            "Ripple delete blocked: no targeted content, incompatible links, locked tracks or invalid interval.");
        if (succeeded)
        {
            _keyboardMarkIn = null;
            _keyboardMarkOut = null;
            UpdateTimecode();
            Timeline.Refresh();
        }
    }

    private async void GoToTimecodeKeyboard()
    {
        var dialog = new Window
        {
            Title = "Go to timecode", Width = 380, Height = 175,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var entry = new TextBox
        {
            Watermark = "HH:MM:SS:FF",
            Text = SequenceTimecode.Format(_project.PlayheadSeconds,
                _project.SequenceSettings)
        };
        var message = new TextBlock
        {
            Text = "Enter hours:minutes:seconds:frames",
            TextWrapping = TextWrapping.Wrap
        };
        var go = new Button { Content = "Go" };
        var cancel = new Button { Content = "Cancel" };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, go }
        };
        var body = new StackPanel
        {
            Margin = new Thickness(16), Spacing = 9,
            Children = { entry, message, buttons }
        };
        cancel.Click += (_, _) => dialog.Close((double?)null);
        void Submit()
        {
            var settings = _project.SequenceSettings;
            if (SequenceTimecode.TryParseFrame(entry.Text ?? "", settings, out var frame))
            {
                dialog.Close((double?)SequenceTimecode.SecondsAt(frame, settings.FrameRate));
                return;
            }
            message.Text = "Invalid timecode. Use HH:MM:SS:FF within the sequence frame rate" +
                (settings.UsesDropFrame ? " (drop-frame skips ;00 and ;01 on most minutes)." : ".");
        }
        go.Click += (_, _) => Submit();
        entry.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Submit();
            e.Handled = true;
        };
        dialog.Content = body;
        var target = await dialog.ShowDialog<double?>(this);
        if (target is not null)
            SeekTo(Math.Clamp(target.Value, 0,
                _project.ActiveSequence.DurationSeconds));
    }

    private void SelectClipAtPlayheadKeyboard()
    {
        var time = _project.PlayheadSeconds;
        var clip = _project.Clips.Where(c => _project.Tracks[c.TrackIndex].Targeted && c.Start <= time + 1e-7 &&
                c.Start + c.Duration > time + 1e-7)
            .OrderBy(c => c.TrackIndex).FirstOrDefault();
        if (clip is null)
        {
            SetStatus("No clip at the playhead."); return;
        }
        var linked = TimelineEditing.WithLinkedClips(_project,
            new[] { clip.Id });
        Timeline.SelectClips(linked.Select(c => c.Id), clip.Id);
        Timeline.Focus();
    }

    private void TimelineKeyboardEdit(Func<bool> action, string success, string failure)
    {
        ExecuteTimelineCommand(action, success, failure);
    }

    private void KeyboardNudge(int frames) =>
        TimelineKeyboardEdit(() => KeyboardWorkflowEditing.Nudge(_project,
            Timeline.SelectedClipIds, frames),
            $"Nudged selected clips {frames:+#;-#} frame(s).",
            "Select unlocked clips with room to nudge.");

    private void KeyboardMoveTrack(int direction) =>
        TimelineKeyboardEdit(() => KeyboardWorkflowEditing.MoveTrack(_project,
            Timeline.SelectedClipIds, direction),
            "Moved selected clips one compatible track.",
            "Track move blocked: destination is locked, missing, or wrong media type.");

    private void KeyboardDuplicate() =>
        TimelineKeyboardEdit(() => KeyboardWorkflowEditing.Duplicate(_project,
            Timeline.SelectedClipIds),
            "Duplicated selected clips with linked audio preserved.",
            "Cannot duplicate: select unlocked clips with a free destination range.");

    private void KeyboardRippleTrim(bool start)
    {
        var selected = SelectedClip();
        var clipStart = selected?.Start ?? 0;
        var changed = false;
        TimelineKeyboardEdit(() =>
        {
            changed = KeyboardWorkflowEditing.RippleTrim(_project,
                Timeline.SelectedClipId, start);
            if (changed)
                _project.PlayheadSeconds = Math.Clamp(
                    start ? clipStart : _project.PlayheadSeconds,
                    0, _project.ActiveSequence.DurationSeconds);
            return changed;
        }, "Ripple trimmed to playhead on the edit and sync-locked tracks.",
            "Place playhead inside selected clip; all affected tracks must be unlocked.");
        if (changed)
        {
            UpdateTimecode();
            Timeline.Refresh();
        }
    }

    private void KeyboardKeyframe(bool add)
    {
        var clip = SelectedClip();
        if (clip is null || TimelineEditing.WithLinkedClips(_project,
                new[] { clip.Id }).Any(c => _project.LockedTracks[c.TrackIndex]))
        {
            SetStatus("Select an unlocked clip to edit keyframes."); return;
        }
        if (add) AddKeyframeAtPlayhead();
        else RemoveKeyframeAtPlayhead();
    }

    private TimelineClip? SelectedAudioClip()
    {
        var selected = SelectedClip();
        if (selected is null) return null;
        if (selected.IsAudio) return selected;
        return TimelineEditing.WithLinkedClips(_project,
            new[] { selected.Id }).FirstOrDefault(c => c.IsAudio);
    }

    private void KeyboardAudioKeyframe()
    {
        var clip = SelectedAudioClip();
        if (clip is null || _project.LockedTracks[clip.TrackIndex] ||
            _project.PlayheadSeconds < clip.Start ||
            _project.PlayheadSeconds > clip.Start + clip.Duration)
        {
            SetStatus("Select an unlocked audio clip and place the playhead inside it.");
            return;
        }
        var time = Math.Clamp(TimelineEditing.Quantize(_project,
            _project.PlayheadSeconds - clip.Start), 0, clip.Duration);
        TimelineKeyboardEdit(() =>
        {
            var before=clip.Keyframes.ToArray();
            if(!ClipKeyframeMath.InsertEvaluated(clip,ClipKeyframeProperty.VolumeDb,time))return false;
            if(LinkedAnimationEditing.TryMirror(_project,clip,before))return true;
            clip.Keyframes.Clear();clip.Keyframes.AddRange(before);
            return false;
        }, "Added audio volume keyframe.", "Unable to add volume keyframe.");
    }

    private void KeyboardAudioFade(bool incoming)
    {
        var clip = SelectedAudioClip();
        if (clip is null || _project.LockedTracks[clip.TrackIndex])
        {
            SetStatus("Select an unlocked audio clip."); return;
        }
        TimelineKeyboardEdit(() =>
        {
            var duration = Math.Min(.35, clip.Duration / 2);
            if (incoming) clip.AudioFadeIn = duration;
            else clip.AudioFadeOut = duration;
            clip.AudioTransition = AudioTransitionKind.Fade;
            clip.ClampTransitionsToDuration(clip.Duration);
            return true;
        }, incoming ? "Added audio fade-in." : "Added audio fade-out.",
            "Unable to add audio fade.");
    }

    private void KeyboardMuteSelectedTrack()
    {
        var clip = SelectedAudioClip();
        if (clip is null || _project.LockedTracks[clip.TrackIndex])
        {
            SetStatus("Select an audio clip on an unlocked track."); return;
        }
        var track = clip.TrackIndex;
        TimelineKeyboardEdit(() =>
        {
            _project.AudioTracks[track] = _project.AudioTracks[track] with
            { Mute = !_project.AudioTracks[track].Mute };
            return true;
        }, "Toggled mute on selected audio track.", "Cannot mute track.");
    }

    private void KeyboardNormalizeMaster() =>
        TimelineKeyboardEdit(() =>
        {
            _project.MasterAudio = _project.MasterAudio with
            {
                LoudnessNormalizeEnabled =
                    !_project.MasterAudio.LoudnessNormalizeEnabled
            };
            return true;
        }, "Toggled master loudness normalization.", "Cannot normalize master.");

    private void KeyboardWorkspace(string workspace)
    {
        var e = new RoutedEventArgs();
        switch (workspace)
        {
            case "Editing": EditingWorkspace_Click(null, e); break;
            case "Colour": ColorWorkspace_Click(null, e); break;
            case "Audio": AudioWorkspace_Click(null, e); break;
            case "Effects": EffectsWorkspace_Click(null, e); break;
        }
    }

    private void KeyboardPreviewWindow(bool fullscreen)
    {
        if (!_floating.TryGetValue("viewer", out var window))
        {
            FloatPanel("viewer");
            _floating.TryGetValue("viewer", out window);
            if (window is not null)
            {
                window.KeyDown += (_, e) =>
                {
                    if (e.Source is TextBox or ComboBox or Slider or NumericUpDown)
                        return;
                    var command = EditingShortcuts.Match(_editingShortcuts,
                        e.Key, e.KeyModifiers);
                    if (command == "FullscreenPreview")
                    {
                        KeyboardPreviewWindow(true);
                        e.Handled = true;
                    }
                    else if (e.Key == Key.Escape)
                    {
                        window.WindowState = WindowState.Normal;
                        DockPanel("viewer");
                        e.Handled = true;
                    }
                };
            }
        }
        if (window is null) return;
        var desired = fullscreen ? WindowState.FullScreen : WindowState.Maximized;
        window.WindowState = window.WindowState == desired
            ? WindowState.Normal : desired;
        window.Activate();
    }

    private void MaximizeHoveredPanel()
    {
        var key = _keyboardHoveredPanelKey;
        if (key == "timeline")
        {
            if (_timelineWindow is null) DetachTimeline();
            if (_timelineWindow is not { } timelineWindow) return;
            timelineWindow.WindowState =
                timelineWindow.WindowState == WindowState.Maximized
                    ? WindowState.Normal : WindowState.Maximized;
            timelineWindow.Activate();
            return;
        }
        if (!_panels.ContainsKey(key)) key = "viewer";
        if (!_floating.TryGetValue(key, out var window))
        {
            FloatPanel(key);
            _floating.TryGetValue(key, out window);
        }
        if (window is null) return;
        window.WindowState = window.WindowState == WindowState.Maximized
            ? WindowState.Normal : WindowState.Maximized;
        window.Activate();
    }

    private bool DispatchKeyboardWorkflow(string command)
    {
        switch (command)
        {
            case "ProfessionalTrim": ProfessionalTrim_Click(null, new RoutedEventArgs()); break;
            case "StepFiveBack": StepKeyboardFrames(-5); break;
            case "StepFiveForward": StepKeyboardFrames(5); break;
            case "StepSecondBack": StepKeyboardFrames(-_project.SequenceSettings.FrameRate.TimecodeBase); break;
            case "StepSecondForward": StepKeyboardFrames(_project.SequenceSettings.FrameRate.TimecodeBase); break;
            case "TimelineStart": JumpTimelineBoundary(false); break;
            case "TimelineEnd": JumpTimelineBoundary(true); break;
            case "GoTimecode": GoToTimecodeKeyboard(); break;
            case "MarkIn": SetKeyboardMark(true); break;
            case "MarkOut": SetKeyboardMark(false); break;
            case "RippleTrimStart": KeyboardRippleTrim(true); break;
            case "RippleTrimEnd": KeyboardRippleTrim(false); break;
            case "SelectMarkedRange": SelectMarkedRange(); break;
            case "RippleDeleteMarked": RippleDeleteMarkedRange(); break;
            case "NudgeLeft": KeyboardNudge(-1); break;
            case "NudgeRight": KeyboardNudge(1); break;
            case "MoveTrackUp": KeyboardMoveTrack(-1); break;
            case "MoveTrackDown": KeyboardMoveTrack(1); break;
            case "DuplicateClip": KeyboardDuplicate(); break;
            case "SelectAtPlayhead": SelectClipAtPlayheadKeyboard(); break;
            case "AddKeyframe": KeyboardKeyframe(true); break;
            case "RemoveKeyframe": KeyboardKeyframe(false); break;
            case "PreviousKeyframe": JumpKeyframe(-1); break;
            case "NextKeyframe": JumpKeyframe(1); break;
            case "MuteAudioTrack": KeyboardMuteSelectedTrack(); break;
            case "NormalizeMaster": KeyboardNormalizeMaster(); break;
            case "AudioKeyframe": KeyboardAudioKeyframe(); break;
            case "AudioFadeIn": KeyboardAudioFade(true); break;
            case "AudioFadeOut": KeyboardAudioFade(false); break;
            case "WorkspaceEditing": KeyboardWorkspace("Editing"); break;
            case "WorkspaceColour": KeyboardWorkspace("Colour"); break;
            case "WorkspaceAudio": KeyboardWorkspace("Audio"); break;
            case "WorkspaceEffects": KeyboardWorkspace("Effects"); break;
            case "FocusTimeline": Timeline.Focus(); break;
            case "FullscreenPreview": KeyboardPreviewWindow(true); break;
            case "MaximizeViewer": MaximizeHoveredPanel(); break;
            default: return false;
        }
        return true;
    }
}
