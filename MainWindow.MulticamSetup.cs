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
    private CancellationTokenSource? _multicamSyncCancellation;

    private sealed record MulticamSetup(
        string Name, string[] MediaIds, double[] ManualOffsets,
        MulticamSyncMethod Sync, string AudioMediaId, int VideoTrack);

    private async void CreateMulticam_Click(object? sender, RoutedEventArgs e)
    {
        var available = _project.Media
            .Where(media => media.HasVideo && !media.IsStillImage && !media.IsMissing)
            .ToArray();
        if (available.Length < 2)
        {
            SetStatus("Import at least two online camera recordings to create a multicam edit.");
            return;
        }
        var setup = await PromptMulticamSetupAsync(available);
        if (setup is null || _multicamSyncCancellation is not null) return;
        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var sources = setup.MediaIds.Select(id =>
            project.Media.First(media => media.Id == id)).ToArray();
        var cts = new CancellationTokenSource();
        _multicamSyncCancellation = cts;

        var progressWindow = new Window
        {
            Title = "Synchronising multicam footage", Width = 465, Height = 190,
            MinWidth = 380, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var status = new TextBlock
        {
            Text = "Preparing camera alignment…", TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#D8E7F7")
        };
        var meter = new ProgressBar { Minimum = 0, Maximum = sources.Length, Value = 0 };
        var cancel = new Button { Content = "Cancel", Width = 100 };
        cancel.Click += (_, _) => cts.Cancel();
        var body = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                status, meter,
                new TextBlock
                {
                    Text = "This does not alter the original media.",
                    FontSize = 11, Foreground = Brush.Parse("#A7BAD0")
                },
                cancel
            }
        };
        progressWindow.Content = body;
        progressWindow.Closed += (_, _) =>
        {
            if (ReferenceEquals(_multicamSyncCancellation, cts)) cts.Cancel();
        };
        progressWindow.Show(this);
        var progress = new Progress<MulticamSyncProgress>(update =>
        {
            if (!ReferenceEquals(cts, _multicamSyncCancellation) || _closing) return;
            meter.Value = update.Completed;
            status.Text = update.Message;
        });

        try
        {
            var synced = await MulticamSyncService.SynchronizeAsync(
                sources, setup.Sync, setup.ManualOffsets, progress, cts.Token);
            if (cts.IsCancellationRequested || _closing ||
                !ReferenceEquals(project, _project) ||
                project.ActiveSequenceId != sequenceId)
            {
                SetStatus("Multicam setup discarded because the active project changed.");
                return;
            }
            BeginEdit();
            (MulticamGroup Group, TimelineClip Video) created;
            try
            {
                created = MulticamEditing.Create(project, setup.Name, setup.Sync,
                    synced, setup.AudioMediaId, setup.VideoTrack,
                    project.PlayheadSeconds);
            }
            finally { CommitEdit(); }
            Timeline.SelectClips(new[] { created.Video.Id }, created.Video.Id);
            UpdateInspector();
            QueueStillPreview();
            SetStatus($"Multicam '{setup.Name}' ready — {sources.Length} aligned angles. " +
                "Select cameras in the multicam monitor to cut.");
            OpenMulticamMonitor(created.Group);
        }
        catch (OperationCanceledException)
        {
            if (!_closing) SetStatus("Multicam synchronisation cancelled.");
        }
        catch (Exception ex)
        {
            if (!_closing) SetStatus("Multicam synchronisation failed: " + ex.Message);
        }
        finally
        {
            _multicamSyncCancellation = null;
            progressWindow.Close();
            cts.Dispose();
        }
    }

    private async Task<MulticamSetup?> PromptMulticamSetupAsync(
        MediaAsset[] available)
    {
        var dialog = new Window
        {
            Title = "Create multicam edit", Width = 700, Height = 690,
            MinWidth = 550, MinHeight = 465,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var contents = new StackPanel { Spacing = 10, Margin = new Thickness(17) };
        contents.Children.Add(new TextBlock
        {
            Text = "MULTICAM SOURCE SETUP", FontWeight = FontWeight.Bold,
            FontSize = 12, Foreground = Brush.Parse("#CADFFC")
        });
        contents.Children.Add(new TextBlock
        {
            Text = "Select 2–8 imported video sources. Timecode sync needs " +
                "matching embedded camera timecodes; audio sync matches the " +
                "recorded sound; manual offsets choose each source's starting time.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B5C6DE")
        });
        contents.Children.Add(new TextBlock { Text = "Group name", FontSize = 11 });
        var name = new TextBox { Text = "Multicam " +
            (_project.MulticamGroups.Count + 1).ToString("00"), MaxLength = 80 };
        contents.Children.Add(name);
        var method = new ComboBox
        {
            ItemsSource = new[]
            {
                "Manual source offsets",
                "Embedded SMPTE timecode",
                "Audio waveform synchronisation"
            },
            SelectedIndex = available.Take(2).All(source => source.HasAudio) ? 2 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        contents.Children.Add(new TextBlock
        {
            Text = "Synchronisation method", FontSize = 11
        });
        contents.Children.Add(method);
        contents.Children.Add(new TextBlock
        {
            Text = "CAMERA ANGLES  •  Source offset (seconds) for manual sync",
            FontSize = 11, FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#C0D3EA")
        });

        var inputs = new List<(MediaAsset Media, CheckBox Selected, TextBox Offset)>();
        foreach (var source in available)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,95"),
                ColumnSpacing = 10, Margin = new Thickness(0, 1) };
            var selected = new CheckBox
            {
                Content = source.Name + "  (" +
                    TimeSpan.FromSeconds(source.DurationSeconds).ToString(@"mm\:ss") +
                    (source.HasAudio ? " • sound)" : " • silent)"),
                IsChecked = inputs.Count < 2
            };
            var offset = new TextBox
            {
                Text = "0", IsEnabled = false, Watermark = "seconds"
            };
            Grid.SetColumn(offset, 1);
            row.Children.Add(selected);
            row.Children.Add(offset);
            contents.Children.Add(row);
            inputs.Add((source, selected, offset));
        }
        method.SelectionChanged += (_, _) =>
        {
            foreach (var item in inputs)
                item.Offset.IsEnabled = method.SelectedIndex == 0;
        };

        contents.Children.Add(new TextBlock { Text = "Master audio source", FontSize = 11 });
        var audioOptions = new[] { "No master audio" }
            .Concat(available.Where(m => m.HasAudio).Select(m => m.Name)).ToArray();
        var audioIds = new[] { "" }
            .Concat(available.Where(m => m.HasAudio).Select(m => m.Id)).ToArray();
        var audio = new ComboBox
        {
            ItemsSource = audioOptions,
            SelectedIndex = audioIds.Length > 1 ? 1 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        contents.Children.Add(audio);

        contents.Children.Add(new TextBlock { Text = "Destination video track", FontSize = 11 });
        var tracks = Enumerable.Range(0, _project.VideoTrackCount).ToArray();
        var picker = new ComboBox
        {
            ItemsSource = tracks.Select(i => _project.Tracks[i].Name).ToArray(),
            SelectedIndex = tracks.Length - 1,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        contents.Children.Add(picker);
        var warning = new TextBlock
        {
            Foreground = Brush.Parse("#F0B4B4"), FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        };
        contents.Children.Add(warning);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var create = new Button { Content = "Synchronise & create" };
        var cancel = new Button { Content = "Cancel" };
        create.Click += (_, _) =>
        {
            var chosen = inputs.Where(i => i.Selected.IsChecked == true).ToArray();
            if (chosen.Length is < 2 or > 8)
            {
                warning.Text = "Select between two and eight different camera recordings.";
                return;
            }
            if (string.IsNullOrWhiteSpace(name.Text) || name.Text.Trim().Length > 80)
            {
                warning.Text = "Enter a group name of 1–80 characters.";
                return;
            }
            var offsets = new double[chosen.Length];
            for (var i = 0; i < chosen.Length; i++)
            {
                if (!double.TryParse(chosen[i].Offset.Text, NumberStyles.Float,
                        CultureInfo.CurrentCulture, out var value) ||
                    !double.IsFinite(value) || value < 0 ||
                    value >= chosen[i].Media.DurationSeconds)
                {
                    warning.Text = "Manual offsets must be non-negative seconds " +
                        "within each source duration.";
                    return;
                }
                offsets[i] = value;
            }
            var audioId = audioIds[Math.Max(0, audio.SelectedIndex)];
            if (audioId.Length > 0 && chosen.All(i => i.Media.Id != audioId))
            {
                warning.Text = "Choose master audio from one of the selected camera angles.";
                return;
            }
            var videoTrack = tracks[Math.Max(0, picker.SelectedIndex)];
            if (_project.LockedTracks[videoTrack] ||
                audioId.Length > 0 && _project.LockedTracks[
                    _project.LinkedAudioTrackForVideo(videoTrack)])
            {
                warning.Text = "Unlock the destination video and master-audio tracks.";
                return;
            }
            dialog.Close(new MulticamSetup(name.Text.Trim(),
                chosen.Select(i => i.Media.Id).ToArray(), offsets,
                (MulticamSyncMethod)method.SelectedIndex, audioId, videoTrack));
        };
        cancel.Click += (_, _) => dialog.Close(null);
        actions.Children.Add(cancel);
        actions.Children.Add(create);
        contents.Children.Add(actions);
        dialog.Content = new ScrollViewer
        {
            Content = contents,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        return await dialog.ShowDialog<MulticamSetup?>(this);
    }
}
