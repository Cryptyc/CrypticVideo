using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo;

/// <summary>
/// Track editing is a sequence-level operation. Tracks are identified by
/// stable IDs and the corresponding clip indices, mixer strips and lock flags
/// move together. Every operation is an ordinary undoable timeline edit.
/// </summary>
public partial class MainWindow
{
    private void RebuildTrackDependentPanels()
    {
        if (_panels.Count == 0) return;
        _audioWorkspaceMix = null;
        _audioChannelStrips.Clear();
        _selectedAudioTrack = Math.Clamp(_selectedAudioTrack,
            0, _project.Tracks.Count - 1);
        _panels["inspector"] = BuildInspectorPanel();
        _panels["audio"] = BuildAudioWorkspacePanel();
        _panels["audio-analysis"] = BuildAudioAnalysisPanel();
        // Floating docks own their controls separately from the three
        // regular presenters. Replace that content as well; otherwise a
        // floated audio console keeps stale channel strips after a reorder.
        foreach (var key in new[] { "inspector", "audio", "audio-analysis" })
        {
            if (!_floating.TryGetValue(key, out var window)) continue;
            window.Content = null;
            window.Content = _panels[key];
        }
        DockAll();
    }

    private void EditTracks(Action edit, string message, bool rebuild = true)
    {
        PausePlayback();
        BeginEdit();
        try
        {
            edit();
            if (rebuild) RebuildTrackDependentPanels();
            CommitEdit();
            Timeline.Refresh();
            QueueStillPreview();
            SetStatus(message);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            CommitEdit();
            SetStatus("Track edit rejected: " + ex.Message);
        }
    }

    private void AddVideoTrack_Click(object? sender, RoutedEventArgs e) =>
        EditTracks(() => _project.InsertTrack(TimelineTrackKind.Video),
            "Added a video layer at the top of the timeline.");

    private void AddAudioTrack_Click(object? sender, RoutedEventArgs e) =>
        EditTracks(() => _project.InsertTrack(TimelineTrackKind.Audio),
            "Added an audio track before the existing audio lanes.");

    private async Task<bool> ConfirmDeleteTrackAsync(Window owner, int index)
    {
        var hasClips = _project.Clips.Any(c => c.TrackIndex == index);
        if (!hasClips) return true;
        var popup = new Window
        {
            Title = "Delete track and its clips?", Width = 460, Height = 205,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };
        var content = new StackPanel { Margin = new Thickness(20), Spacing = 16 };
        content.Children.Add(new TextBlock
        {
            Text = "Remove '" + _project.Tracks[index].Name +
                "' and every clip on that track? You can undo this after deleting.",
            TextWrapping = TextWrapping.Wrap
        });
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var cancel = new Button { Content = "Keep track" };
        cancel.Click += (_, _) => popup.Close(false);
        var remove = new Button { Content = "Delete track and clips" };
        remove.Click += (_, _) => popup.Close(true);
        actions.Children.Add(cancel);
        actions.Children.Add(remove);
        content.Children.Add(actions);
        popup.Content = content;
        return await popup.ShowDialog<bool>(owner);
    }

    private async void ManageTracks_Click(object? sender, RoutedEventArgs e)
    {
        var sequenceId = _project.ActiveSequenceId;
        var dialog = new Window
        {
            Title = "Manage video and audio tracks",
            Width = 830, Height = 615, MinWidth = 650, MinHeight = 430,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var rows = new StackPanel { Spacing = 7, Margin = new Thickness(14) };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        var intro = new TextBlock
        {
            Text = "Reorder within video/audio lanes, rename, hide video layers, " +
                "change layer opacity or assign a visual group. " +
                "Edits are saved immediately and can be undone.",
            Margin = new Thickness(17, 12), TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#C7D8EC")
        };
        root.Children.Add(intro);
        var scroll = new ScrollViewer
        {
            Content = rows,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10,
            Margin = new Thickness(17, 9)
        };
        var addVideo = new Button { Content = "+ Video track" };
        var addAudio = new Button { Content = "+ Audio track" };
        var close = new Button { Content = "Close" };
        addVideo.Click += (_, _) =>
        {
            EditTracks(() => _project.InsertTrack(TimelineTrackKind.Video),
                "Added video track.");
            RefreshRows();
        };
        addAudio.Click += (_, _) =>
        {
            EditTracks(() => _project.InsertTrack(TimelineTrackKind.Audio),
                "Added audio track.");
            RefreshRows();
        };
        close.Click += (_, _) => dialog.Close();
        footer.Children.Add(addVideo);
        footer.Children.Add(addAudio);
        footer.Children.Add(close);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        dialog.Content = root;

        void RefreshRows()
        {
            rows.Children.Clear();
            if (_project.ActiveSequenceId != sequenceId)
            {
                dialog.Close();
                return;
            }
            addVideo.IsEnabled = addAudio.IsEnabled =
                _project.Tracks.Count < EditorProject.MaxTracks;

            for (var i = 0; i < _project.Tracks.Count; i++)
            {
                var index = i;
                var definition = _project.Tracks[index];
                var kind = definition.Kind == TimelineTrackKind.Video;
                var strip = new StackPanel { Spacing = 6 };
                var firstRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8
                };
                var kindName = kind ? "VIDEO" : "AUDIO";
                firstRow.Children.Add(new TextBlock
                {
                    Text = kindName + " " + (index + 1),
                    Width = 68, VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 10, Foreground = Brush.Parse("#A8C5E5")
                });
                var name = new TextBox { Text = definition.Name, Width = 170 };
                name.LostFocus += (_, _) =>
                {
                    if (!_project.TrackExists(index) ||
                        _project.Tracks[index].Id != definition.Id) return;
                    var value = name.Text?.Trim() ?? "";
                    if (value.Length is < 1 or > 80) return;
                    if (_project.Tracks[index].Name == value) return;
                    EditTracks(() =>
                        _project.Tracks[index] = _project.Tracks[index] with
                            { Name = value }, "Renamed track: " + value, rebuild: false);
                    // Rebuild after leaving the text box rather than while
                    // typing, so keyboard focus and selection remain stable.
                    RebuildTrackDependentPanels();
                    Timeline.InvalidateVisual();
                };
                firstRow.Children.Add(name);
                var up = new Button { Content = "↑", Width = 35,
                    IsEnabled = index > 0 &&
                        _project.Tracks[index - 1].Kind == definition.Kind };
                var down = new Button { Content = "↓", Width = 35,
                    IsEnabled = index + 1 < _project.Tracks.Count &&
                        _project.Tracks[index + 1].Kind == definition.Kind };
                up.Click += (_, _) =>
                {
                    EditTracks(() => _project.MoveTrack(index, index - 1),
                        "Moved track up.");
                    RefreshRows();
                };
                down.Click += (_, _) =>
                {
                    EditTracks(() => _project.MoveTrack(index, index + 1),
                        "Moved track down.");
                    RefreshRows();
                };
                firstRow.Children.Add(up);
                firstRow.Children.Add(down);
                var remove = new Button
                {
                    Content = "Remove",
                    IsEnabled = !_project.LockedTracks[index] &&
                        _project.Tracks.Count(t => t.Kind == definition.Kind) > 1
                };
                remove.Click += async (_, _) =>
                {
                    if (!await ConfirmDeleteTrackAsync(dialog, index)) return;
                    EditTracks(() => _project.DeleteTrack(index),
                        "Removed track and its contents.");
                    Timeline.ClearSelection();
                    RefreshRows();
                };
                firstRow.Children.Add(remove);
                strip.Children.Add(firstRow);

                var second = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8
                };
                var group = new TextBox
                {
                    Text = definition.GroupId, Width = 155,
                    Watermark = "Group name (optional)"
                };
                group.LostFocus += (_, _) =>
                {
                    if (!_project.TrackExists(index) ||
                        _project.Tracks[index].Id != definition.Id) return;
                    var value = group.Text?.Trim() ?? "";
                    if (value.Length > 80 ||
                        _project.Tracks[index].GroupId == value) return;
                    EditTracks(() =>
                        _project.Tracks[index] = _project.Tracks[index] with
                            { GroupId = value }, "Updated track group.",
                        rebuild: false);
                    Timeline.InvalidateVisual();
                };
                second.Children.Add(group);
                if (kind)
                {
                    var visible = new CheckBox
                    {
                        Content = "Visible", IsChecked = definition.Visible,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    visible.IsCheckedChanged += (_, _) =>
                    {
                        if (!_project.TrackExists(index) ||
                            _project.Tracks[index].Id != definition.Id) return;
                        EditTracks(() =>
                            _project.Tracks[index] = _project.Tracks[index] with
                            { Visible = visible.IsChecked == true },
                            "Updated video track visibility.", rebuild: false);
                        Timeline.InvalidateVisual();
                    };
                    second.Children.Add(visible);
                    second.Children.Add(new TextBlock
                    {
                        Text = "Opacity", VerticalAlignment = VerticalAlignment.Center
                    });
                    var opacity = new Slider
                    {
                        Minimum = 0, Maximum = 1, Value = definition.Opacity,
                        Width = 116
                    };
                    var percent = new TextBlock
                    {
                        Text = (definition.Opacity * 100).ToString("0") + "%",
                        Width = 38, VerticalAlignment = VerticalAlignment.Center
                    };
                    opacity.ValueChanged += (_, _) =>
                        percent.Text = (opacity.Value * 100).ToString("0") + "%";
                    void StoreOpacity()
                    {
                        if (!_project.TrackExists(index) ||
                            _project.Tracks[index].Id != definition.Id) return;
                        var value = Math.Round(opacity.Value, 3);
                        if (Math.Abs(_project.Tracks[index].Opacity - value) < .0001)
                            return;
                        EditTracks(() =>
                            _project.Tracks[index] = _project.Tracks[index] with
                                { Opacity = value },
                            "Updated track compositing opacity.", rebuild: false);
                    }
                    opacity.PointerReleased += (_, _) => StoreOpacity();
                    opacity.LostFocus += (_, _) => StoreOpacity();
                    second.Children.Add(opacity);
                    second.Children.Add(percent);
                }
                strip.Children.Add(second);
                rows.Children.Add(new Border
                {
                    Background = Brush.Parse(kind ? "#202B3A" : "#20322F"),
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(12, 9), Child = strip
                });
            }
        }

        RefreshRows();
        await dialog.ShowDialog(this);
    }
}
