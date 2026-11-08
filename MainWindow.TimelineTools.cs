using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Timeline tool selection, marker management and keyboard transport.</summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _reverseTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(125)
    };
    private bool _reverseActive;

    private void TimelineToolChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Timeline is null || TimelineToolPicker is null) return;
        if (TimelineToolPicker.SelectedIndex is >= 0 and <= 4)
            SetTimelineTool((TimelineTool)TimelineToolPicker.SelectedIndex);
    }

    private void SetTimelineTool(TimelineTool tool)
    {
        if (Timeline is null) return;
        Timeline.Tool = tool;
        if (TimelineToolPicker is not null &&
            TimelineToolPicker.SelectedIndex != (int)tool)
            TimelineToolPicker.SelectedIndex = (int)tool;
        Timeline.InvalidateVisual();
        SetStatus(tool switch
        {
            TimelineTool.Ripple => "Ripple: drag a clip edge; later clips and markers follow the edit.",
            TimelineTool.Roll => "Roll: drag a shared cut between adjacent clips.",
            TimelineTool.Slip => "Slip: drag a clip to change source in/out without moving it.",
            TimelineTool.Slide => "Slide: drag a clip between adjoining clips while keeping sequence duration.",
            _ => "Select: drag clips to move, and drag their edges to trim."
        });
    }

    private void ToggleTrackLock(int track, bool locked)
    {
        if (track is < 0 or > 4) return;
        if (_project.LockedTracks[track] == locked) return;
        BeginEdit();
        _project.LockedTracks[track] = locked;
        CommitEdit();
        Timeline.Refresh();
        var trackName = track switch
        {
            0 => "V3", 1 => "V2", 2 => "V1", 3 => "A2", _ => "A1"
        };
        SetStatus($"{trackName} {(locked ? "locked" : "unlocked")}. Linked edit operations cannot cross locked tracks.");
    }

    private void ToggleMarker_Click(object? sender, RoutedEventArgs e)
    {
        BeginEdit();
        var created = TimelineEditing.ToggleMarker(_project, _project.PlayheadSeconds);
        CommitEdit();
        Timeline.Refresh();
        SetStatus(created ? "Added a marker at the playhead (double-click to rename, drag to move)." :
            "Removed the marker at the playhead.");
    }

    private async Task RenameMarkerAsync(TimelineMarker marker)
    {
        var editor = new Window
        {
            Title = "Rename timeline marker",
            Width = 380, Height = 160, MinWidth = 320,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };
        var input = new TextBox { Text = marker.Name, MaxLength = 128 };
        var save = new Button { Content = "Rename", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        save.Click += (_, _) => editor.Close((input.Text ?? "").Trim());
        cancel.Click += (_, _) => editor.Close(null);
        var buttons = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            Spacing = 8
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        editor.Content = new StackPanel
        {
            Spacing = 12, Margin = new Thickness(16),
            Children =
            {
                new TextBlock { Text = "Marker name" }, input, buttons
            }
        };
        var name = await editor.ShowDialog<string?>(this);
        if (string.IsNullOrWhiteSpace(name) || name == marker.Name) return;
        var index = _project.Markers.FindIndex(m => m.Id == marker.Id);
        if (index < 0) return;
        BeginEdit();
        _project.Markers[index] = _project.Markers[index] with { Name = name };
        CommitEdit();
        Timeline.Refresh();
        SetStatus($"Renamed marker to {name}.");
    }

    private void JumpEditPoint(EditNavigation direction)
    {
        var destination = TimelineEditing.Navigate(direction, _project,
            _project.PlayheadSeconds);
        if (destination is null) { SetStatus("No more edit boundaries in that direction."); return; }
        SeekTo(destination.Value);
    }

    private void JumpMarker(EditNavigation direction)
    {
        var frame = 1.0 / _project.FrameRate;
        var times = _project.Markers.Select(m => m.Time).OrderBy(t => t).ToArray();
        double? destination = direction == EditNavigation.Previous
            ? times.Where(t => t < _project.PlayheadSeconds - frame * .5)
                .Select(t => (double?)t).LastOrDefault()
            : times.Where(t => t > _project.PlayheadSeconds + frame * .5)
                .Select(t => (double?)t).FirstOrDefault();
        if (destination is null) { SetStatus("No more markers in that direction."); return; }
        SeekTo(destination.Value);
    }

    private void PreviousEditPoint_Click(object? sender, RoutedEventArgs e) =>
        JumpEditPoint(EditNavigation.Previous);
    private void NextEditPoint_Click(object? sender, RoutedEventArgs e) =>
        JumpEditPoint(EditNavigation.Next);
    private void PreviousMarker_Click(object? sender, RoutedEventArgs e) =>
        JumpMarker(EditNavigation.Previous);
    private void NextMarker_Click(object? sender, RoutedEventArgs e) =>
        JumpMarker(EditNavigation.Next);

    private void StartReverseShuttle()
    {
        if (_reverseActive) return;
        PausePlayback();
        _reverseActive = true;
        _reverseTimer.Start();
        SetStatus("Reverse shuttle: J rewinds; K stops; L plays forward.");
    }

    private void StopReverseShuttle()
    {
        _reverseTimer.Stop();
        _reverseActive = false;
    }

    private void AdvanceReverseShuttle()
    {
        if (!_reverseActive || _closing) return;
        // Reverse preview is a series of bounded still-frame seeks, not a
        // reversed FFmpeg audio pipeline. Forward playback remains realtime.
        _project.PlayheadSeconds = Math.Max(0,
            _project.PlayheadSeconds - _reverseTimer.Interval.TotalSeconds);
        UpdateTimecode();
        Timeline.Refresh();
        UpdateInspector();
        QueueStillPreview();
        if (_project.PlayheadSeconds <= 0) StopReverseShuttle();
    }
}
