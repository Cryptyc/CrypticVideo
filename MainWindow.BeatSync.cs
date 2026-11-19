using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Cancellable beat analysis and beat-driven editing, backed by persistent
/// ordinary timeline markers. All actions use normal timeline history.
/// </summary>
public partial class MainWindow
{
    private Window? _beatWindow;
    private CancellationTokenSource? _beatCancellation;

    private void BeatEditor_Click(object? sender, RoutedEventArgs e)
    {
        if (_beatWindow is not null)
        {
            _beatWindow.Activate();
            return;
        }
        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var sources = project.Clips
            .Where(clip => clip.IsAudio &&
                string.IsNullOrEmpty(clip.SourceSequenceId) &&
                project.Media.Any(media => media.Id == clip.MediaId &&
                    media.HasAudio && !media.IsMissing) &&
                clip.Duration >= 2)
            .OrderBy(clip => clip.Start).ThenBy(clip => clip.TrackIndex)
            .ToArray();
        if (sources.Length == 0)
        {
            SetStatus("Add an online music clip to an audio track before analysing beats.");
            return;
        }
        var selectedId = SelectedClip()?.Id;
        var suggested = Array.FindIndex(sources, s => s.Id == selectedId);
        if (suggested < 0) suggested = sources
            .Select((clip, index) => (clip, index))
            .Where(c => c.clip.TrackIndex == project.FirstAudioTrack)
            .Select(c => c.index).DefaultIfEmpty(0).First();

        var dialog = AttributeDialog("Music Beat Sync", 650, 675);
        _beatWindow = dialog;
        var body = DialogBody("BEAT DETECTION & MUSIC-SYNCHRONISED EDITING",
            "Music analysis · tempo map · montage tools",
            "Analyse an audio clip, then use its beat markers for magnetic " +
            "snapping, automatic montage cuts and beat-aligned transitions.");
        body.Children.Add(DialogHint("MUSIC SOURCE"));
        var sourcePicker = new ComboBox
        {
            ItemsSource = sources.Select(s => s.Name + "  ·  " +
                project.Tracks[s.TrackIndex].Name +
                "  ·  " + s.Start.ToString("0.#") + "s").ToArray(),
            SelectedIndex = suggested,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(sourcePicker);
        var stats = DialogHint("No music analysed yet.");
        body.Children.Add(stats);
        var progress = new ProgressBar
        {
            Minimum = 0, Maximum = 100, Value = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch, Height = 9
        };
        body.Children.Add(progress);
        body.Children.Add(DialogHint(
            "Local FFmpeg PCM analysis · first 15 minutes maximum · 4/4 downbeats estimated " +
            "from accents · tempo segments estimated every 16 seconds. " +
            "Analysed marks are project-persistent and editable."));

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        var detect = new Button { Content = "Analyse music and place markers" };
        var clear = new Button { Content = "Clear beat grid", Classes = { "ghost" } };
        controls.Children.Add(detect);
        controls.Children.Add(clear);
        body.Children.Add(controls);

        var beatSnap = new CheckBox
        {
            Content = "Snap clip edits to detected beats",
            IsChecked = Timeline.SnapToBeats
        };
        beatSnap.IsCheckedChanged += (_, _) =>
        {
            Timeline.SnapToBeats = beatSnap.IsChecked == true;
            Timeline.InvalidateVisual();
            SetStatus(Timeline.SnapToBeats ?
                "Beat snapping enabled." : "Beat snapping disabled.");
        };
        body.Children.Add(beatSnap);

        body.Children.Add(DialogHint("AUTOMATIC MONTAGE"));
        var onlyDownbeats = new CheckBox
        {
            Content = "Cut on downbeats only (strongest of every four beats)",
            IsChecked = true
        };
        body.Children.Add(onlyDownbeats);
        var interval = new ComboBox
        {
            ItemsSource = new[] {
                "Every beat / downbeat", "Every 2nd selected beat", "Every 4th selected beat",
                "Every 8th selected beat" },
            SelectedIndex = 0
        };
        body.Children.Add(interval);
        var transitions = new CheckBox
        {
            Content = "Add short dissolve transitions at resulting beat cuts",
            IsChecked = true
        };
        body.Children.Add(transitions);
        var transitionSeconds = new Slider
        {
            Minimum = 0.05, Maximum = 0.35, Value = 0.14,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var transitionLabel = DialogHint("Transition length: 0.14s (capped to adjacent clips)");
        transitionSeconds.ValueChanged += (_, _) => transitionLabel.Text =
            $"Transition length: {transitionSeconds.Value:0.00}s (capped to adjacent clips)";
        body.Children.Add(transitionLabel);
        body.Children.Add(transitionSeconds);
        var editActions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        var montage = new Button { Content = "Cut selected video at beats" };
        var alignTransitions = new Button
        {
            Content = "Align selected transitions", Classes = { "ghost" }
        };
        editActions.Children.Add(montage);
        editActions.Children.Add(alignTransitions);
        body.Children.Add(editActions);
        body.Children.Add(DialogHint(
            "Select video clips on the main timeline before cutting or aligning. " +
            "These actions preserve source timing, linked audio, keyframes and track locks. " +
            "Each batch is one undo step; existing clips are not rearranged."));

        body.Children.Add(DialogHint("OPTIONAL MUSIC DUCKING"));
        var duck = new Button
        {
            Content = "Enable dialogue-triggered music ducking",
            Classes = { "ghost" }
        };
        body.Children.Add(duck);
        body.Children.Add(DialogHint("Uses the existing A2 music / A1 dialogue " +
            "sidechain compressor with the Audio workspace's threshold, ratio, attack " +
            "and release. This is dialogue-driven, not beat-driven."));

        var feedback = DialogFeedback();
        body.Children.Add(feedback);
        var footer = DialogActions();
        var close = DialogButton("Close", () =>
        {
            _beatCancellation?.Cancel();
            dialog.Close();
        });
        footer.Children.Add(close);
        body.Children.Add(footer);

        bool ValidProject() =>
            ReferenceEquals(_project, project) &&
            project.ActiveSequenceId == sequenceId;

        void UpdateGridLabel()
        {
            if (!ValidProject()) return;
            var grid = project.Markers.Where(MusicBeatDetection.IsBeat).ToArray();
            var downbeats = grid.Count(MusicBeatDetection.IsDownbeat);
            var tempoChanges = grid.Count(MusicBeatDetection.IsTempoChange);
            stats.Text = grid.Length == 0
                ? "No detected beats on this sequence."
                : $"{grid.Length} beats · {downbeats} downbeats · " +
                  $"{tempoChanges} tempo changes. Markers are saved with the project.";
        }
        UpdateGridLabel();

        detect.Click += async (_, _) =>
        {
            if (_beatCancellation is not null || !ValidProject() ||
                sourcePicker.SelectedIndex < 0) return;
            var music = sources[sourcePicker.SelectedIndex];
            var asset = project.Media.FirstOrDefault(m => m.Id == music.MediaId);
            if (asset is null || asset.IsMissing || !asset.HasAudio ||
                !project.Clips.Contains(music))
            {
                feedback.Text = "The music file is unavailable. Relink the source first.";
                return;
            }
            var revision = _revision;
            var cancellation = new CancellationTokenSource();
            _beatCancellation = cancellation;
            detect.IsEnabled = false;
            sourcePicker.IsEnabled = false;
            close.Content = "Cancel analysis";
            PausePlayback();
            try
            {
                feedback.Text = "Analysing music transients and tempo sections…";
                var reporter = new Progress<int>(percent =>
                {
                    if (_beatWindow == dialog && !cancellation.IsCancellationRequested)
                        progress.Value = percent;
                });
                // SourceAt handles trimmed and retimed source positions.
                // Reverse and speed ramps are projected back to timeline
                // coordinates when building the markers.
                var range = music.SourceRange();
                var from = Math.Max(0, range.Minimum);
                var length = Math.Min(asset.DurationSeconds - from,
                    Math.Min(900, Math.Max(0, range.Maximum - from)));
                if (length < 2)
                    throw new InvalidOperationException("Music source range is too short.");
                var analysis = await MusicBeatDetection.AnalyzeAsync(
                    asset.FilePath, from, length, cancellation.Token,
                    percent => ((IProgress<int>)reporter).Report(percent));
                cancellation.Token.ThrowIfCancellationRequested();
                if (!ValidProject() || _revision != revision)
                {
                    feedback.Text = "Project changed during analysis. No markers were written.";
                    return;
                }
                var markers = MusicBeatDetection.ProjectMarkers(project, music, analysis);
                var existing = project.Markers.Count(m => !MusicBeatDetection.IsBeat(m));
                var available = Math.Max(0, 10000 - existing);
                if (markers.Count == 0 || available == 0)
                    throw new InvalidOperationException(
                        "No usable beat markers were found within the clip or the marker limit.");
                BeginEdit();
                try
                {
                    project.Markers.RemoveAll(MusicBeatDetection.IsBeat);
                    project.Markers.AddRange(markers.Take(available));
                    project.Markers.Sort((a, b) => a.Time.CompareTo(b.Time));
                    CommitEdit();
                }
                catch
                {
                    RollBackAttributeEdit();
                    throw;
                }
                Timeline.Refresh();
                UpdateGridLabel();
                feedback.Text = $"Detected {markers.Count} beats across {analysis.TempoSections} " +
                    $"tempo section(s), approximately {analysis.AverageBpm:0} BPM. " +
                    "Beat markers added; Ctrl+Z to undo.";
                SetStatus(feedback.Text);
            }
            catch (OperationCanceledException)
            {
                feedback.Text = "Analysis cancelled. No beat markers were changed.";
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Write("Music beat analysis failed", ex);
                feedback.Text = "Beat analysis failed: " + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(_beatCancellation, cancellation))
                    _beatCancellation = null;
                cancellation.Dispose();
                if (_beatWindow == dialog)
                {
                    detect.IsEnabled = true;
                    sourcePicker.IsEnabled = true;
                    close.Content = "Close";
                }
            }
        };

        clear.Click += (_, _) =>
        {
            if (!ValidProject() || _beatCancellation is not null) return;
            if (!project.Markers.Any(MusicBeatDetection.IsBeat)) return;
            BeginEdit();
            project.Markers.RemoveAll(MusicBeatDetection.IsBeat);
            CommitEdit();
            Timeline.Refresh();
            UpdateGridLabel();
            feedback.Text = "Detected beat markers cleared (undoable).";
            SetStatus(feedback.Text);
        };

        void ApplyEdits(bool cut)
        {
            if (!ValidProject() || _beatCancellation is not null)
            {
                feedback.Text = "Select the original active sequence before editing.";
                return;
            }
            var selected = AttributeTargets()
                .Where(c => !c.IsAudio).Select(c => c.Id).ToArray();
            if (selected.Length == 0)
            {
                feedback.Text = "Select video clips on the timeline first.";
                return;
            }
            if (!project.Markers.Any(MusicBeatDetection.IsBeat))
            {
                feedback.Text = "Analyse a music clip to create a beat grid first.";
                return;
            }
            BeginEdit();
            try
            {
                var count = cut
                    ? BeatSyncEditing.CutToBeats(project, selected,
                        onlyDownbeats.IsChecked == true,
                        new[] { 1, 2, 4, 8 }[Math.Clamp(interval.SelectedIndex, 0, 3)],
                        transitions.IsChecked == true, transitionSeconds.Value)
                    : BeatSyncEditing.AddTransitions(project, selected,
                        transitionSeconds.Value);
                CommitEdit();
                if (count > 0)
                {
                    RefreshAfterBatchAttributes();
                    Timeline.Refresh();
                }
                feedback.Text = cut
                    ? $"Created {count} beat-aligned montage cuts " +
                      "(and optional dissolves). Undo as one step."
                    : $"Updated {count} beat-aligned transitions. Undo as one step.";
                SetStatus(feedback.Text);
            }
            catch (Exception ex)
            {
                RollBackAttributeEdit();
                feedback.Text = "Cannot edit montage: " + ex.Message;
            }
        }
        montage.Click += (_, _) => ApplyEdits(true);
        alignTransitions.Click += (_, _) => ApplyEdits(false);

        duck.Click += (_, _) =>
        {
            if (!ValidProject()) return;
            var music = sources[Math.Clamp(sourcePicker.SelectedIndex, 0, sources.Length - 1)];
            var musicTrack = project.FirstAudioTrack;
            if (music.TrackIndex != musicTrack)
            {
                feedback.Text = "Move the music clip to the first audio (A2 music) lane " +
                    "before enabling its sidechain ducking.";
                return;
            }
            if (project.LockedTracks[musicTrack])
            {
                feedback.Text = "Unlock the music audio track first.";
                return;
            }
            var settings = project.AudioTracks[musicTrack];
            if (settings.DuckingEnabled)
            {
                feedback.Text = "Music ducking is already enabled for this lane.";
                return;
            }
            BeginEdit();
            project.AudioTracks[musicTrack] = settings with { DuckingEnabled = true };
            CommitEdit();
            RefreshAfterBatchAttributes();
            SyncAudioWorkspaceControls();
            feedback.Text = "Dialogue sidechain music ducking enabled. " +
                "Adjust dynamics in the Audio workspace; Ctrl+Z to undo.";
            SetStatus(feedback.Text);
        };

        dialog.Content = new ScrollViewer { Content = body };
        dialog.Closed += (_, _) =>
        {
            _beatCancellation?.Cancel();
            if (ReferenceEquals(_beatWindow, dialog)) _beatWindow = null;
        };
        _ = dialog.ShowDialog(this);
    }
}
