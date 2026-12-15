using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private Window? _multicamMonitor;
    private string? _multicamMonitorGroupId, _multicamMonitorSequenceId;
    private readonly DispatcherTimer _multicamMonitorTimer = new()
        { Interval = TimeSpan.FromMilliseconds(650) };
    private CancellationTokenSource? _multicamThumbnailCancel;
    private Task? _multicamThumbnailTask;
    private int _multicamThumbnailBucket = -1;
    private TextBlock? _multicamMonitorStatus;
    private readonly Dictionary<string, (Image Image, Button Button, TextBlock Caption)>
        _multicamTiles = new(StringComparer.Ordinal);

    private async void OpenMulticam_Click(object? sender, RoutedEventArgs e)
    {
        var clip = MulticamEditing.ActiveClip(_project, _project.PlayheadSeconds);
        var selected = SelectedClip();
        var groupId = clip?.MulticamGroupId ??
            (selected?.MulticamGroupId is { Length: > 0 } id ? id : null);
        var groups = _project.MulticamGroups.ToArray();
        if (groups.Length == 0)
        {
            SetStatus("Create a multicam edit first (Multicam → Create multicam edit).");
            return;
        }
        MulticamGroup? group = groups.FirstOrDefault(g => g.Id == groupId);
        if (group is null && groups.Length == 1) group = groups[0];
        if (group is null)
        {
            var chooser = new Window
            {
                Title = "Open multicam monitor", Width = 410, Height = 180,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                CanResize = false
            };
            var picker = new ComboBox
            {
                ItemsSource = groups.Select(g => g.Name).ToArray(),
                SelectedIndex = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var open = new Button { Content = "Open" };
            open.Click += (_, _) =>
                chooser.Close(groups[Math.Max(0, picker.SelectedIndex)]);
            var cancel = new Button { Content = "Cancel" };
            cancel.Click += (_, _) => chooser.Close(null);
            chooser.Content = new StackPanel
            {
                Margin = new Thickness(18), Spacing = 11,
                Children = { picker, open, cancel }
            };
            group = await chooser.ShowDialog<MulticamGroup?>(this);
        }
        if (group is not null) OpenMulticamMonitor(group);
    }

    private void OpenMulticamMonitor(MulticamGroup group)
    {
        _multicamMonitor?.Close();
        _multicamMonitorGroupId = group.Id;
        _multicamMonitorSequenceId = _project.ActiveSequenceId;
        _multicamThumbnailBucket = -1;
        _multicamTiles.Clear();
        var window = new Window
        {
            Title = "CrypticVideo — Multicam: " + group.Name,
            Width = 880, Height = 560, MinWidth = 520, MinHeight = 330,
            Background = Brush.Parse("#151B26"),
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _multicamMonitor = window;
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        var heading = new StackPanel
        {
            Margin = new Thickness(16, 13), Spacing = 7,
            Children =
            {
                new TextBlock
                {
                    Text = group.Name + "  ·  " + group.Angles.Count +
                        " cameras  ·  " + group.SyncMethod,
                    FontSize = 15, FontWeight = FontWeight.SemiBold,
                    Foreground = Brush.Parse("#E3EEFC")
                },
                new TextBlock
                {
                    Text = "Click an angle or press keys 1–8 to cut at the " +
                        "playhead. Video switches; master audio remains on its " +
                        "independent track. All cuts support undo, trim and export.",
                    FontSize = 11, TextWrapping = TextWrapping.Wrap,
                    Foreground = Brush.Parse("#B8CBE3")
                }
            }
        };
        root.Children.Add(heading);
        var tiles = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        foreach (var angle in group.Angles.Select((value, index) => (value, index)))
        {
            var media = _project.Media.FirstOrDefault(m => m.Id == angle.value.MediaId);
            if (media is null) continue;
            var image = new Image
            {
                Width = 240, Height = 135, Stretch = Stretch.Uniform
            };
            var label = new TextBlock
            {
                Text = $"{angle.index + 1}  ·  {media.Name}",
                FontSize = 11, Foreground = Brush.Parse("#E4EBFA"),
                MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis
            };
            var offset = new TextBlock
            {
                Text = "Source offset: " + angle.value.OffsetSeconds.ToString("0.00") + "s",
                FontSize = 10, Foreground = Brush.Parse("#AFC1D8")
            };
            var content = new StackPanel
            {
                Spacing = 7, Children = { image, label, offset }
            };
            var button = new Button
            {
                Content = content, MinWidth = 260, MinHeight = 187,
                Margin = new Thickness(7), Padding = new Thickness(10),
                Background = Brush.Parse("#222D3D"),
                BorderBrush = Brush.Parse("#455973"),
                BorderThickness = new Thickness(2)
            };
            var index = angle.index;
            button.Click += (_, _) => SelectMulticamAngle(index);
            tiles.Children.Add(button);
            _multicamTiles[angle.value.Id] = (image, button, label);
        }
        var scroll = new ScrollViewer
        {
            Content = tiles,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        _multicamMonitorStatus = new TextBlock
        {
            Text = "Move the playhead onto a multicam clip to choose an angle.",
            Margin = new Thickness(16, 12),
            Foreground = Brush.Parse("#B8CBE3"), TextWrapping = TextWrapping.Wrap
        };
        Grid.SetRow(_multicamMonitorStatus, 2);
        root.Children.Add(_multicamMonitorStatus);
        window.Content = root;
        window.KeyDown += (_, args) =>
        {
            var index = args.Key switch
            {
                Key.D1 or Key.NumPad1 => 0,
                Key.D2 or Key.NumPad2 => 1,
                Key.D3 or Key.NumPad3 => 2,
                Key.D4 or Key.NumPad4 => 3,
                Key.D5 or Key.NumPad5 => 4,
                Key.D6 or Key.NumPad6 => 5,
                Key.D7 or Key.NumPad7 => 6,
                Key.D8 or Key.NumPad8 => 7,
                _ => -1
            };
            if (index < 0 || index >= group.Angles.Count) return;
            SelectMulticamAngle(index);
            args.Handled = true;
        };
        window.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_multicamMonitor, window)) return;
            _multicamMonitor = null;
            _multicamMonitorTimer.Stop();
            _multicamThumbnailCancel?.Cancel();
            _multicamTiles.Clear();
            _multicamMonitorStatus = null;
            _multicamMonitorGroupId = null;
            _multicamMonitorSequenceId = null;
        };
        _multicamMonitorTimer.Stop();
        _multicamMonitorTimer.Tick -= MulticamMonitorTimerTick;
        _multicamMonitorTimer.Tick += MulticamMonitorTimerTick;
        _multicamMonitorTimer.Start();
        window.Show(this);
        RefreshMulticamMonitor();
    }

    private void MulticamMonitorTimerTick(object? sender, EventArgs e) =>
        RefreshMulticamMonitor();

    private void RefreshMulticamMonitor()
    {
        if (_multicamMonitor is null || _closing) return;
        if (_multicamMonitorSequenceId != _project.ActiveSequenceId)
        {
            _multicamMonitor.Close();
            return;
        }
        var group = _project.MulticamGroups.FirstOrDefault(
            g => g.Id == _multicamMonitorGroupId);
        if (group is null)
        {
            _multicamMonitor.Close();
            return;
        }
        var current = MulticamEditing.ActiveClip(_project,
            _project.PlayheadSeconds, group.Id);
        var selectedAngle = current is null ? null :
            group.FindAngle(current.MulticamAngleId);
        foreach (var angle in group.Angles)
            if (_multicamTiles.TryGetValue(angle.Id, out var tile))
            {
                var active = angle.Id == selectedAngle?.Id;
                tile.Button.BorderBrush = Brush.Parse(
                    active ? "#61D9B0" : "#455973");
                tile.Button.Background = Brush.Parse(
                    active ? "#244339" : "#222D3D");
                tile.Button.IsEnabled = current is not null &&
                    !_project.LockedTracks[current.TrackIndex] &&
                    (angle.Id == current.MulticamAngleId ||
                        AngleHasFootage(group, current, angle,
                            _project.PlayheadSeconds));
            }
        if (_multicamMonitorStatus is not null)
            _multicamMonitorStatus.Text = current is null
                ? "Move the playhead into this group's video clip to switch angles."
                : $"{_project.PlayheadSeconds:0.00}s • " +
                  $"Camera {group.Angles.ToList().FindIndex(a => a.Id == current.MulticamAngleId) + 1} " +
                  $"• {group.SyncMethod} sync • " +
                  (_playingRequested ? "LIVE CUT READY" : "Paused • select angle to cut");

        if (current is null) return;
        var commonTime = current.SourceIn - selectedAngle!.OffsetSeconds +
            _project.PlayheadSeconds - current.Start;
        var bucket = (int)Math.Floor(Math.Max(0, commonTime) / 2);
        if (bucket == _multicamThumbnailBucket) return;
        // Let slower multi-camera batches complete rather than repeatedly
        // killing the last camera's decoder every two seconds. A large seek
        // still takes priority over an obsolete batch.
        if (_multicamThumbnailTask is { IsCompleted: false } &&
            _multicamThumbnailBucket >= 0 &&
            Math.Abs(bucket - _multicamThumbnailBucket) < 4)
            return;
        _multicamThumbnailBucket = bucket;
        _multicamThumbnailCancel?.Cancel();
        var cancellation = new CancellationTokenSource();
        _multicamThumbnailCancel = cancellation;
        _multicamThumbnailTask = RefreshMulticamThumbnailsAsync(
            group, Math.Max(0, commonTime), cancellation);
    }

    private bool AngleHasFootage(MulticamGroup group, TimelineClip current,
        MulticamAngle candidate, double time)
    {
        var from = group.FindAngle(current.MulticamAngleId);
        var asset = _project.Media.FirstOrDefault(m => m.Id == candidate.MediaId);
        if (from is null || asset is null) return false;
        var groupTime = current.SourceIn - from.OffsetSeconds + time - current.Start;
        return candidate.OffsetSeconds + groupTime >= 0 &&
            candidate.OffsetSeconds + groupTime +
                current.Duration - Math.Max(0, time - current.Start) <=
                asset.DurationSeconds + 1.0 / _project.FrameRate * .1;
    }

    private async Task RefreshMulticamThumbnailsAsync(MulticamGroup group,
        double commonTime, CancellationTokenSource cancellation)
    {
        try
        {
            foreach (var angle in group.Angles)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var media = _project.Media.FirstOrDefault(m => m.Id == angle.MediaId);
                if (media is null || !_multicamTiles.TryGetValue(angle.Id, out var tile))
                    continue;
                var second = angle.OffsetSeconds + commonTime;
                if (second >= media.DurationSeconds - .03) continue;
                var input = _proxies.GetReadyProxy(media) ?? media.FilePath;
                var raw = await TimelineMediaDecoder.ReadVideoFrameAsync(
                    input, Math.Max(0, second), cancellation.Token);
                if (cancellation.IsCancellationRequested || _closing ||
                    _multicamMonitor is null || group.Id != _multicamMonitorGroupId)
                    return;
                var bitmap = new WriteableBitmap(
                    new PixelSize(TimelineMediaDecoder.ThumbnailWidth,
                        TimelineMediaDecoder.ThumbnailHeight),
                    new Vector(96, 96), PixelFormats.Bgra8888,
                    AlphaFormat.Opaque);
                using (var buffer = bitmap.Lock())
                {
                    var stride = TimelineMediaDecoder.ThumbnailWidth * 4;
                    if (buffer.RowBytes == stride)
                        Marshal.Copy(raw, 0, buffer.Address, raw.Length);
                    else
                        for (var row = 0; row < TimelineMediaDecoder.ThumbnailHeight; row++)
                            Marshal.Copy(raw, row * stride,
                                IntPtr.Add(buffer.Address, row * buffer.RowBytes),
                                stride);
                }
                tile.Image.Source = bitmap;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_multicamMonitorStatus is not null &&
                ReferenceEquals(_multicamThumbnailCancel, cancellation))
                _multicamMonitorStatus.Text =
                    "Angle thumbnail unavailable: " + ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_multicamThumbnailCancel, cancellation))
                _multicamThumbnailCancel = null;
            cancellation.Dispose();
        }
    }

    private void SelectMulticamAngle(int index)
    {
        if (_closing || _multicamMonitorSequenceId != _project.ActiveSequenceId)
            return;
        var group = _project.MulticamGroups.FirstOrDefault(
            g => g.Id == _multicamMonitorGroupId);
        if (group is null || index < 0 || index >= group.Angles.Count) return;
        var current = MulticamEditing.ActiveClip(_project,
            _project.PlayheadSeconds, group.Id);
        if (current is null)
        {
            SetStatus("Move the playhead inside the multicam video before cutting.");
            return;
        }
        if (current.MulticamAngleId == group.Angles[index].Id) return;

        try
        {
            BeginEdit();
            TimelineClip result;
            try
            {
                result = MulticamEditing.SwitchAngle(_project, current,
                    group, group.Angles[index], _project.PlayheadSeconds);
                Timeline.SelectClips(new[] { result.Id }, result.Id);
            }
            finally { CommitEdit(); }
            // Replace only the picture compositor; preserve the WaveOut
            // audio clock and continuous master-audio stream. CommitEdit
            // already kept the audio when the cut leaves it unchanged; swap
            // now rather than after the effect-refresh debounce. A cut that
            // changes the audio was already stopped and restarts here.
            _seekCancellation?.Cancel();
            _seekBurstActive = false;
            _stillCache.Clear();
            if (_playingRequested)
            {
                try
                {
                    if (!TryReplacePlaybackVideo())
                    {
                        _activePlaybackGeneration = -1;
                        StopCompositeTransport();
                        PlayCurrentSegment();
                    }
                }
                catch (Exception ex)
                {
                    SetStatus("Multicam preview update failed: " + ex.Message);
                    _activePlaybackGeneration = -1;
                    StopCompositeTransport();
                    PlayCurrentSegment();
                }
            }
            else QueueStillPreview();
            SetStatus($"Multicam cut at {_project.PlayheadSeconds:0.00}s " +
                $"→ angle {index + 1}. Ctrl+Z to undo.");
            _multicamThumbnailBucket = -1;
            RefreshMulticamMonitor();
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or ArgumentException)
        {
            SetStatus("Cannot switch multicam angle: " + ex.Message);
        }
    }

    private void CloseMulticamMonitor()
    {
        _multicamMonitor?.Close();
        _multicamSyncCancellation?.Cancel();
    }
}
