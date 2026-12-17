using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Services;
using CrypticVideo.Models;

namespace CrypticVideo;

public partial class MainWindow
{
    private Dictionary<string, string> _editingShortcuts = EditingShortcuts.Load();

    private async void Shortcuts_Click(object? sender, RoutedEventArgs e)
    {
        var window = new KeyboardShortcutsWindow(_editingShortcuts);
        await window.ShowDialog<bool>(this);
        if (window.UpdatedBindings is { } saved)
        {
            _editingShortcuts = saved;
            UpdateProfessionalShortcutHints();
            SetStatus("Keyboard shortcuts saved. New bindings are active.");
        }
    }

    private void TimelineContextCommand(string command)
    {
        if (command.StartsWith("ToggleTrackTarget:", StringComparison.Ordinal) &&
            int.TryParse(command["ToggleTrackTarget:".Length..], out var targetRow))
        {
            if (_project.TrackExists(targetRow))
                ChangeProfessionalTrackPolicy(targetRow, target: !_project.Tracks[targetRow].Targeted);
            return;
        }
        if (command.StartsWith("ToggleTrackSync:", StringComparison.Ordinal) &&
            int.TryParse(command["ToggleTrackSync:".Length..], out var syncRow))
        {
            if (_project.TrackExists(syncRow))
                ChangeProfessionalTrackPolicy(syncRow, sync: !_project.Tracks[syncRow].SyncLocked);
            return;
        }
        if (command.StartsWith("SelectTrack:", StringComparison.Ordinal) &&
            int.TryParse(command["SelectTrack:".Length..], out var track))
        {
            var ids = _project.Clips.Where(c => c.TrackIndex == track)
                .Select(c => c.Id).ToArray();
            Timeline.SelectClips(ids);
            SetStatus($"Selected {ids.Length} clips on track {_project.Tracks[track].Name}.");
            return;
        }
        if (command.StartsWith("SelectRight:", StringComparison.Ordinal))
        {
            var sourceId = command["SelectRight:".Length..];
            var clip = _project.Clips.FirstOrDefault(c => c.Id == sourceId);
            if (clip is null) return;
            var ids = _project.Clips.Where(c =>
                c.TrackIndex == clip.TrackIndex &&
                c.Start >= clip.Start - 1e-7).Select(c => c.Id);
            Timeline.SelectClips(ids, clip.Id);
            SetStatus("Selected clips to the right; linked partners remain selected.");
            return;
        }
        switch (command)
        {
            case "Split": Split_Click(null, new RoutedEventArgs()); break;
            case "Copy": CopyClips_Click(null, new RoutedEventArgs()); break;
            case "Paste": PasteClips_Click(null, new RoutedEventArgs()); break;
            case "CopyAttributes": CopyAttributes_Click(null, new RoutedEventArgs()); break;
            case "MatchColours": MatchColours_Click(null, new RoutedEventArgs()); break;
            case "MotionTemplates": MotionTemplates_Click(null, new RoutedEventArgs()); break;
            case "BeatEditor": BeatEditor_Click(null, new RoutedEventArgs()); break;
            case "PasteAttributes": PasteAttributes_Click(null, new RoutedEventArgs()); break;
            case "BatchEffects": BatchEffects_Click(null, new RoutedEventArgs()); break;
            case "PasteInsert": PasteInsert_Click(null, new RoutedEventArgs()); break;
            case "PasteOverwrite": PasteOverwrite_Click(null, new RoutedEventArgs()); break;
            case "PreciseTrim": PreciseTrim_Click(null, new RoutedEventArgs()); break;
            case "PrecisionEdit": TimelinePrecisionEdit_Click(); break;
            case "SnapClipEdges":
                Timeline.SnapToClipEdges = !Timeline.SnapToClipEdges;
                SetStatus(Timeline.SnapToClipEdges ?
                    "Clip-edge snapping enabled." : "Clip-edge snapping disabled.");
                break;
            case "SnapMarkers":
                Timeline.SnapToMarkers = !Timeline.SnapToMarkers;
                SetStatus(Timeline.SnapToMarkers ?
                    "Marker snapping enabled." : "Marker snapping disabled.");
                break;
            case "SnapPlayhead":
                Timeline.SnapToPlayhead = !Timeline.SnapToPlayhead;
                SetStatus(Timeline.SnapToPlayhead ?
                    "Playhead snapping enabled." : "Playhead snapping disabled.");
                break;
            case "SnapStronger":
                Timeline.SnapStrengthPixels = Math.Min(24, Timeline.SnapStrengthPixels + 3);
                SetStatus($"Snap magnet threshold: {Timeline.SnapStrengthPixels} pixels.");
                break;
            case "SnapWeaker":
                Timeline.SnapStrengthPixels = Math.Max(2, Timeline.SnapStrengthPixels - 3);
                SetStatus($"Snap magnet threshold: {Timeline.SnapStrengthPixels} pixels.");
                break;
            case "SourceRecord": SourceRecord_Click(null, new RoutedEventArgs()); break;
            case "NextGap": NextGap_Click(null, new RoutedEventArgs()); break;
            case "PreviousGap": PreviousGap_Click(null, new RoutedEventArgs()); break;
            case "RemoveGap": RemoveGap_Click(null, new RoutedEventArgs()); break;
            case "ZoomSelection": ZoomToSelection_Click(null, new RoutedEventArgs()); break;
            case "ZoomFit": ZoomToFit_Click(null, new RoutedEventArgs()); break;
            case "ZoomIn": StepTimelineZoom(1); break;
            case "ZoomOut": StepTimelineZoom(-1); break;
            case "ZoomFrames": ZoomToFrames(); break;
            case "Delete": Delete_Click(null, new RoutedEventArgs()); break;
            case "RippleDelete": RippleDelete_Click(null, new RoutedEventArgs()); break;
            case "Link": LinkClips_Click(null, new RoutedEventArgs()); break;
            case "Unlink": UnlinkClips_Click(null, new RoutedEventArgs()); break;
            case "SeparateVideoAudio": SeparateVideoAudio_Click(); break;
            case "Marker": ToggleMarker_Click(null, new RoutedEventArgs()); break;
            case "SelectAll": SelectAllClips_Click(null, new RoutedEventArgs()); break;
            case "ManageTracks": ManageTracks_Click(null, new RoutedEventArgs()); break;
            case "AddVideoTrack": AddVideoTrack_Click(null, new RoutedEventArgs()); break;
            case "AddAudioTrack": AddAudioTrack_Click(null, new RoutedEventArgs()); break;
            case "LargerTracks": SetTrackHeight(Timeline.TrackHeightPixels + 12); break;
            case "SmallerTracks": SetTrackHeight(Timeline.TrackHeightPixels - 12); break;
            case "ResetTracks": SetTrackHeight(64); break;
        }
    }

    private void SetTrackHeight(double value)
    {
        Timeline.TrackHeightPixels = value;
        Timeline.Refresh();
        UpdateTimelineViewport();
        SetStatus($"Timeline tracks: {Timeline.TrackHeightPixels:0} px. " +
            "Save a workspace layout to reuse this size.");
    }

    private void TrackHeightPicker_SelectionChanged(object? sender,
        SelectionChangedEventArgs e)
    {
        if (Timeline is null || TrackHeightPicker is null || TrackHeightPicker.SelectedIndex < 0) return;
        SetTrackHeight(TrackHeightPicker.SelectedIndex switch
        {
            0 => 60, 1 => 64, 2 => 88, _ => 112
        });
    }

    private WorkspaceLayoutPreset CaptureWorkspaceLayout(string name)
    {
        var root = (Grid)Content!;
        return new WorkspaceLayoutPreset(name,
            Math.Clamp(WorkspaceGrid.ColumnDefinitions[0].ActualWidth, 150, 1200),
            Math.Clamp(WorkspaceGrid.ColumnDefinitions[4].ActualWidth, 150, 1200),
            _timelineWindow is null
                ? Math.Clamp(root.RowDefinitions[4].ActualHeight, 200, 850)
                : Math.Clamp(_timelineDockHeight.Value, 200, 850),
            Timeline.TrackHeightPixels, _swapped,
            _audioWorkspaceVisible ? "Audio" :
            _colourWorkspaceVisible ? "Color" :
            _effectsBrowserVisible ? "Effects" : "Editing")
        {
            TimelineFloating = _timelineWindow is not null,
            TimelineWindowWidth =
                _timelineWindow is { WindowState: WindowState.Normal } floating
                    ? Math.Clamp(floating.Bounds.Width, 720, 8192)
                    : _timelineFloatWidth,
            TimelineWindowHeight =
                _timelineWindow is { WindowState: WindowState.Normal } detached
                    ? Math.Clamp(detached.Bounds.Height, 300, 8192)
                    : _timelineFloatHeight
        };
    }

    private (double Left, double Right, double Timeline) FitDockDimensions(double left, double right, double timeline) =>
        WorkspaceLayouts.Fit(left, right, timeline, ClientSize.Width, ClientSize.Height);

    private void ApplyFittedDockDimensions(double left, double right)
    {
        var fitted = FitDockDimensions(left, right, _timelineDockHeight.Value);
        WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(fitted.Left);
        WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(fitted.Right);
    }

    private void ConstrainDockDimensionsToClient()
    {
        if (_closing || WorkspaceGrid is null || EditorRootGrid is null) return;
        var left = WorkspaceGrid.ColumnDefinitions[0].Width.Value;
        var right = WorkspaceGrid.ColumnDefinitions[4].Width.Value;
        var fitted = FitDockDimensions(left, right, _timelineDockHeight.Value);
        if (Math.Abs(left - fitted.Left) > .5) WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(fitted.Left);
        if (Math.Abs(right - fitted.Right) > .5) WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(fitted.Right);
        if (_timelineWindow is null)
        {
            var actual = EditorRootGrid.RowDefinitions[4].Height.Value;
            var timeline = FitDockDimensions(left, right, actual).Timeline;
            if (Math.Abs(actual - timeline) > .5) EditorRootGrid.RowDefinitions[4].Height = new GridLength(timeline);
            _timelineDockHeight = new GridLength(timeline);
        }
        else _timelineDockHeight = new GridLength(fitted.Timeline);
    }

    private void ApplyWorkspaceLayout(WorkspaceLayoutPreset preset)
    {
        if (!WorkspaceLayouts.Valid(preset)) return;
        // A preset restores the docked arrangement; existing floating
        // windows must be closed first to avoid one control having two hosts.
        DockTimeline();
        foreach (var floating in _floating.Values.ToArray()) floating.Close();
        var fitted = FitDockDimensions(preset.LeftWidth, preset.RightWidth, preset.TimelineHeight);
        WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(fitted.Left);
        WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(fitted.Right);
        _timelineDockHeight = new GridLength(fitted.Timeline);
        EditorRootGrid.RowDefinitions[4].Height = _timelineDockHeight;
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var scale = screen?.Scaling ?? 1;
        var maxWidth = screen is null ? ClientSize.Width : screen.WorkingArea.Width / scale;
        var maxHeight = screen is null ? ClientSize.Height : screen.WorkingArea.Height / scale;
        _timelineFloatWidth = Math.Min(preset.TimelineWindowWidth, Math.Max(720, maxWidth));
        _timelineFloatHeight = Math.Min(preset.TimelineWindowHeight, Math.Max(300, maxHeight));
        _swapped = preset.Swapped;
        if (TrackHeightPicker is not null)
        {
            var heights = new[] { 60d, 64d, 88d, 112d };
            var nearest = Array.IndexOf(heights,
                heights.OrderBy(h => Math.Abs(h - preset.TrackHeight)).First());
            TrackHeightPicker.SelectedIndex = nearest;
        }
        Timeline.TrackHeightPixels = preset.TrackHeight;
        _effectsBrowserVisible = preset.Workspace == "Effects";
        _colourWorkspaceVisible = preset.Workspace == "Color";
        _audioWorkspaceVisible = preset.Workspace == "Audio";
        DockAll();
        UpdateEffectsWorkspaceButtons();
        Timeline.Refresh();
        UpdateTimelineViewport();
        if (preset.TimelineFloating) DetachTimeline();
        if (_colourWorkspaceVisible && !_playingRequested) QueueStillPreview();
        SetStatus($"Applied workspace layout: {preset.Name}.");
    }

    private async void WorkspaceLayouts_Click(object? sender, RoutedEventArgs e)
    {
        var presets = WorkspaceLayouts.Load();
        var dialog = new Window
        {
            Title = "Workspace Layouts — CrypticVideo",
            Width = 530, Height = 470, MinWidth = 430, MinHeight = 370,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#171B24")
        };
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = "SAVED WORKSPACE LAYOUTS", FontSize = 17,
            FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#E6EDF8")
        });
        root.Children.Add(new TextBlock
        {
            Text = "Save and restore panel widths, Media/Inspector placement, " +
                "active workspace, timeline size and track height. " +
                "Layouts are stored on this computer, not inside projects.",
            Foreground = Brush.Parse("#AFBDD3"), TextWrapping = TextWrapping.Wrap
        });
        var items = new ListBox { Height = 175 };
        void Refresh()
        {
            items.ItemsSource = presets.Select(p =>
                $"{p.Name}  •  {p.Workspace}  •  {p.TrackHeight:0}px tracks").ToArray();
        }
        Refresh();
        root.Children.Add(items);
        var name = new TextBox { Watermark = "New layout name" };
        root.Children.Add(name);
        var feedback = new TextBlock
        {
            Foreground = Brush.Parse("#D9AD86"), TextWrapping = TextWrapping.Wrap
        };
        root.Children.Add(feedback);
        var restore = new CheckBox { Content = "Restore last workspace on startup", IsChecked = _usability.RestoreWorkspace };
        restore.IsCheckedChanged += (_, _) =>
        {
            if (SaveUsability(_usability with { RestoreWorkspace = restore.IsChecked == true }))
                feedback.Text = "Startup workspace preference saved.";
            else feedback.Text = "Could not save startup workspace preference.";
        };
        root.Children.Add(restore);
        var buttons = new StackPanel { Spacing = 8,
            Orientation = Orientation.Horizontal };
        var save = new Button { Content = "Save current" };
        save.Click += (_, _) =>
        {
            try
            {
                var label = name.Text?.Trim() ?? "";
                if (label.Length is < 1 or > 48)
                {
                    feedback.Text = "Enter a layout name of 1–48 characters.";
                    return;
                }
                var preset = CaptureWorkspaceLayout(label);
                var existing = presets.FindIndex(p =>
                    string.Equals(p.Name, label, StringComparison.OrdinalIgnoreCase));
                var updated = presets.ToList();
                if (existing >= 0) updated[existing] = preset;
                else updated.Add(preset);
                WorkspaceLayouts.Save(updated);
                presets = updated;
                Refresh();
                items.SelectedIndex = existing >= 0 ? existing : presets.Count - 1;
                feedback.Text = $"Saved layout: {label}.";
            }
            catch (Exception ex) { feedback.Text = ex.Message; }
        };
        var apply = new Button { Content = "Apply selected" };
        apply.Click += (_, _) =>
        {
            if (items.SelectedIndex < 0 || items.SelectedIndex >= presets.Count) return;
            ApplyWorkspaceLayout(presets[items.SelectedIndex]);
            dialog.Close();
        };
        var delete = new Button { Content = "Delete selected" };
        delete.Click += (_, _) =>
        {
            var index = items.SelectedIndex;
            if (index < 0 || index >= presets.Count) return;
            var updated = presets.ToList();
            updated.RemoveAt(index);
            try { WorkspaceLayouts.Save(updated); presets = updated; Refresh(); }
            catch (Exception ex) { feedback.Text = ex.Message; }
        };
        var reset = new Button { Content = "Standard layout" };
        reset.Click += (_, _) =>
        {
            ApplyWorkspaceLayout(new WorkspaceLayoutPreset(
                "Standard", 310, 290, 390, 64, false, "Editing"));
            dialog.Close();
        };
        foreach (var button in new[] { save, apply, delete, reset })
            buttons.Children.Add(button);
        root.Children.Add(buttons);
        dialog.Content = new ScrollViewer { Content = root };
        await dialog.ShowDialog(this);
    }

    private void DispatchShortcut(string command, RoutedEventArgs e)
    {
        if (DispatchKeyboardWorkflow(command)) return;
        switch (command)
        {
            case "CommandPalette": CommandPalette_Click(null, e); break;
            case "Save": SaveProject_Click(null, e); break;
            case "SaveAs": SaveAsProject_Click(null, e); break;
            case "Open": OpenProject_Click(null, e); break;
            case "New": NewProject_Click(null, e); break;
            case "Export": Export_Click(null, e); break;
            case "Undo": Undo_Click(null, e); break;
            case "Redo": Redo_Click(null, e); break;
            case "Copy": CopyClips_Click(null, e); break;
            case "Paste": PasteClips_Click(null, e); break;
            case "CopyAttributes": CopyAttributes_Click(null, e); break;
            case "MatchColours": MatchColours_Click(null, e); break;
            case "MotionTemplates": MotionTemplates_Click(null, e); break;
            case "BeatEditor": BeatEditor_Click(null, e); break;
            case "BeatSnap":
                Timeline.SnapToBeats = !Timeline.SnapToBeats;
                Timeline.InvalidateVisual();
                SetStatus(Timeline.SnapToBeats ? "Beat snapping enabled." :
                    "Beat snapping disabled.");
                break;
            case "PasteAttributes": PasteAttributes_Click(null, e); break;
            case "BatchEffects": BatchEffects_Click(null, e); break;
            case "PasteInsert": PasteInsert_Click(null, e); break;
            case "PasteOverwrite": PasteOverwrite_Click(null, e); break;
            case "SourceRecord": SourceRecord_Click(null, e); break;
            case "PreciseTrim": PreciseTrim_Click(null, e); break;
            case "TransitionLibrary": OpenTransitionLibrary_Click(null, e); break;
            case "PrecisionEdit": TimelinePrecisionEdit_Click(); break;
            case "NextGap": NextGap_Click(null, e); break;
            case "PreviousGap": PreviousGap_Click(null, e); break;
            case "RemoveGap": RemoveGap_Click(null, e); break;
            case "ZoomFit": ZoomToFit_Click(null, e); break;
            case "ZoomSelection": ZoomToSelection_Click(null, e); break;
            case "ZoomIn": StepTimelineZoom(1); break;
            case "ZoomOut": StepTimelineZoom(-1); break;
            case "ZoomFrames": ZoomToFrames(); break;
            case "SelectAll": SelectAllClips_Click(null, e); break;
            case "Split": Split_Click(null, e); break;
            case "Delete": Delete_Click(null, e); break;
            case "RippleDelete": RippleDelete_Click(null, e); break;
            case "Link": LinkClips_Click(null, e); break;
            case "Unlink": UnlinkClips_Click(null, e); break;
            case "Snap": ToggleSnapping_Click(null, e); break;
            case "ToggleTimelineWindow": ToggleTimelineWindow_Click(null, e); break;
            case "Marker": ToggleMarker_Click(null, e); break;
            case "SelectTool": SetTimelineTool(TimelineTool.Select); break;
            case "RippleTool": SetTimelineTool(TimelineTool.Ripple); break;
            case "RollTool": SetTimelineTool(TimelineTool.Roll); break;
            case "SlipTool": SetTimelineTool(TimelineTool.Slip); break;
            case "SlideTool": SetTimelineTool(TimelineTool.Slide); break;
            case "ShuttleBack": StartReverseShuttle(); break;
            case "ShuttleStop": PausePlayback(); break;
            case "ShuttleForward": PausePlayback(); Play_Click(null, e); break;
            case "StepBack": StepBack_Click(null, e); break;
            case "StepForward": StepForward_Click(null, e); break;
            case "PrevEdit": JumpEditPoint(EditNavigation.Previous); break;
            case "NextEdit": JumpEditPoint(EditNavigation.Next); break;
            case "PrevMarker": JumpMarker(EditNavigation.Previous); break;
            case "NextMarker": JumpMarker(EditNavigation.Next); break;
            case "Play": Play_Click(null, e); break;
        }
    }
}
