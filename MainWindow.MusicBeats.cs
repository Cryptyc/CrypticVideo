using System.Globalization;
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
/// Modeless music editing workspace: preserves timeline selection changes,
/// reports cancellable offline analysis and commits each editing action
/// through existing sequence history. Nothing runs on the playback thread.
/// </summary>
public partial class MainWindow
{
    private Window? _beatEditingWindow;
    private CancellationTokenSource? _beatAnalysisCancellation;
    private Button? _beatSnapButton;

    private void ToggleBeatSnap_Click(object? sender, RoutedEventArgs e) =>
        ToggleBeatSnap();

    private void ToggleBeatSnap()
    {
        Timeline.SnapToBeats = !Timeline.SnapToBeats;
        if (_beatSnapButton is not null)
            _beatSnapButton.Content = Timeline.SnapToBeats
                ? "Beat snapping: ON" : "Beat snapping: OFF";
        Timeline.InvalidateVisual();
        SetStatus(Timeline.SnapToBeats
            ? "Magnetic snapping includes music beats and estimated downbeats."
            : "Music-beat snapping disabled; other snap targets remain active.");
    }

    private void MusicEditing_Click(object? sender, RoutedEventArgs e)
    {
        if (_beatEditingWindow is not null)
        {
            _beatEditingWindow.Activate();
            return;
        }
        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var candidates = project.Clips
            .Where(c => MusicBeatAnalyzer.CanAnalyze(c,
                project.Media.FirstOrDefault(m => m.Id == c.MediaId)))
            .OrderBy(c => c.TrackIndex).ThenBy(c => c.Start).ToArray();
        var window = AttributeDialog("Music Beats & Montage Editing", 660, 790);
        window.MinHeight = 540;
        _beatEditingWindow = window;
        var body = DialogBody("BEAT DETECTION & MUSIC-SYNCHRONISED EDITING",
            "Audio analysis · Beat grid · Montage editing",
            "Analyse a music clip to display pulses, estimated 4/4 downbeats " +
            "and tempo changes on the timeline. This is a modeless tool: select " +
            "different video clips on the timeline while it stays open.");
        bool Current() =>
            ReferenceEquals(_project, project) &&
            project.ActiveSequenceId == sequenceId && !_closing;
        var info = DialogFeedback();
        body.Children.Add(info);

        body.Children.Add(DialogHint("1 · MUSIC SOURCE"));
        var sourcePicker = new ComboBox
        {
            ItemsSource = candidates.Select(c => c.Name + "  ·  " +
                project.Tracks[c.TrackIndex].Name + "  ·  " +
                TimeSpan.FromSeconds(c.Start).ToString(@"mm\:ss")).ToArray(),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var selected = SelectedClip();
        var defaultIndex = Array.FindIndex(candidates,
            c => c.Id == selected?.Id);
        var analyzedId = project.ActiveSequence.BeatGrid?.SourceClipId;
        if (defaultIndex < 0)
            defaultIndex = Array.FindIndex(candidates, c => c.Id == analyzedId);
        sourcePicker.SelectedIndex = defaultIndex >= 0 ? defaultIndex :
            candidates.Length > 0 ? 0 : -1;
        body.Children.Add(sourcePicker);
        body.Children.Add(DialogHint(
            "Use a normal-speed audio clip (typically A2 Music). " +
            "Up to the first 10 minutes of the selected clip are analysed. " +
            "The original file is not changed."));
        var analyzeButton = new Button
        {
            Content = "Analyse music / refresh beat markers",
            IsEnabled = candidates.Length > 0
        };
        var cancelButton = new Button
        {
            Content = "Cancel analysis", IsEnabled = false
        };
        var clearButton = new Button
        {
            Content = "Clear beat grid", Classes = { "ghost" }
        };
        var analyzeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7,
            Children = { analyzeButton, cancelButton, clearButton }
        };
        body.Children.Add(analyzeRow);

        void ShowGridStatus()
        {
            if (!Current())
            {
                info.Text = "Project or sequence changed. Reopen Music Editing.";
                return;
            }
            if (MusicBeatGridTools.Active(project) is { } active)
            {
                var tempo = active.Grid.TempoChanges[0].Bpm;
                var last = active.Grid.TempoChanges[^1].Bpm;
                info.Text = $"{active.Grid.Beats.Count} beats · " +
                    $"{active.Grid.Beats.Count(b => b.Downbeat)} estimated downbeats · " +
                    $"{active.Grid.TempoChanges.Count} tempo segment(s) · " +
                    $"{tempo:0.#}" +
                    (Math.Abs(last - tempo) > 1 ? $"–{last:0.#}" : "") +
                    " BPM. Markers follow the source clip when moved.";
            }
            else
                info.Text = project.ActiveSequence.BeatGrid is not null
                    ? "Beat grid is stale (music source trimmed/missing). Reanalyse the music clip."
                    : "No beat grid yet. Select an audio source and analyse it.";
        }
        ShowGridStatus();

        cancelButton.Click += (_, _) => _beatAnalysisCancellation?.Cancel();
        analyzeButton.Click += async (_, _) =>
        {
            if (!Current() || _beatAnalysisCancellation is not null) return;
            if (sourcePicker.SelectedIndex < 0 ||
                sourcePicker.SelectedIndex >= candidates.Length)
            {
                info.Text = "Choose a compatible music clip to analyse."; return;
            }
            var chosen = project.Clips.FirstOrDefault(c =>
                c.Id == candidates[sourcePicker.SelectedIndex].Id);
            var media = chosen is null ? null :
                project.Media.FirstOrDefault(m => m.Id == chosen.MediaId);
            if (!MusicBeatAnalyzer.CanAnalyze(chosen, media))
            {
                info.Text = "The source is offline, too short or has changed since opening.";
                return;
            }
            // Immutable analysis inputs: moving a clip during decoding cannot
            // corrupt the output. A changed project revision rejects it.
            var snapshot = new TimelineClip
            {
                Id = chosen!.Id, MediaId = chosen.MediaId, Name = chosen.Name,
                TrackIndex = chosen.TrackIndex, IsAudio = true,
                Start = chosen.Start, SourceIn = chosen.SourceIn,
                Duration = chosen.Duration, TimeRemap = chosen.TimeRemap.DeepCopy()
            };
            var revision = _revision;
            var cts = new CancellationTokenSource();
            _beatAnalysisCancellation = cts;
            analyzeButton.IsEnabled = false;
            cancelButton.IsEnabled = true;
            sourcePicker.IsEnabled = false;
            try
            {
                var grid = await MusicBeatAnalyzer.AnalyzeAsync(snapshot, media!,
                    status => info.Text = status, cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                var unchanged = Current() && revision == _revision &&
                    MusicBeatAnalyzer.CanAnalyze(
                        project.Clips.FirstOrDefault(c => c.Id == snapshot.Id),
                        project.Media.FirstOrDefault(m => m.Id == snapshot.MediaId));
                if (!unchanged)
                {
                    info.Text = "Project/clip changed during analysis. No beat markers applied.";
                    return;
                }
                BeginEdit();
                try
                {
                    project.ActiveSequence.BeatGrid = grid;
                    CommitEdit();
                }
                catch
                {
                    RollBackAttributeEdit();
                    throw;
                }
                Timeline.Refresh();
                ShowGridStatus();
                SetStatus($"Detected {grid.Beats.Count} music beats and " +
                    $"{grid.TempoChanges.Count} tempo segments. " +
                    "Beat snapping and montage tools are ready.");
            }
            catch (OperationCanceledException)
            {
                if (_beatEditingWindow == window)
                    info.Text = "Analysis cancelled; the existing beat grid was preserved.";
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Write("Music beat detection", ex);
                if (_beatEditingWindow == window)
                    info.Text = "Unable to analyse beats: " + ex.Message;
                SetStatus("Music beat analysis failed without changing the project.");
            }
            finally
            {
                if (ReferenceEquals(_beatAnalysisCancellation, cts))
                    _beatAnalysisCancellation = null;
                cts.Dispose();
                if (_beatEditingWindow == window)
                {
                    analyzeButton.IsEnabled = candidates.Length > 0;
                    cancelButton.IsEnabled = false;
                    sourcePicker.IsEnabled = true;
                }
            }
        };
        clearButton.Click += (_, _) =>
        {
            if (!Current() || _beatAnalysisCancellation is not null) return;
            if (project.ActiveSequence.BeatGrid is null) return;
            BeginEdit();
            project.ActiveSequence.BeatGrid = null;
            CommitEdit();
            Timeline.Refresh();
            ShowGridStatus();
            SetStatus("Removed the beat grid. Undo restores it.");
        };

        body.Children.Add(DialogHint("2 · BEAT SNAPPING"));
        _beatSnapButton = new Button
        {
            Content = Timeline.SnapToBeats ? "Beat snapping: ON" :
                "Beat snapping: OFF"
        };
        _beatSnapButton.Click += (_, _) => ToggleBeatSnap();
        body.Children.Add(_beatSnapButton);
        body.Children.Add(DialogHint(
            "When global snapping is enabled, moving, trimming, " +
            "dropping the playhead and precision edits can snap to beat or downbeat ticks. " +
            "Shift bypasses snapping during a drag."));

        body.Children.Add(DialogHint("3 · AUTOMATIC MONTAGE"));
        body.Children.Add(DialogHint(
            "Select one or more original video clips in the timeline to use " +
            "as shot sources. New silent video-only snippets are assembled " +
            "on a free video track at musical cut points. Originals and music stay intact."));
        var videoTrackIds = project.Tracks.Take(project.VideoTrackCount)
            .Select(t => t.Id).ToArray();
        var trackPicker = new ComboBox
        {
            ItemsSource = project.Tracks.Take(project.VideoTrackCount)
                .Select((track, i) => $"V{i + 1}: {track.Name}" +
                    (project.LockedTracks[i] ? " (locked)" : "")).ToArray(),
            SelectedIndex = Enumerable.Range(0, project.VideoTrackCount)
                .FirstOrDefault(t => !project.LockedTracks[t]),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var beatsPerShot = new ComboBox
        {
            ItemsSource = new[]
            {
                "1 beat / shot", "2 beats / shot",
                "4 beats / shot (one estimated bar)", "8 beats / shot"
            },
            SelectedIndex = 2
        };
        var shotCount = new ComboBox
        {
            ItemsSource = new[] { "4 shots", "8 shots", "12 shots", "16 shots", "24 shots" },
            SelectedIndex = 1
        };
        var dissolve = new CheckBox
        {
            Content = "Beat-aligned cross-dissolves between shots", IsChecked = true
        };
        var dissolveSeconds = new ComboBox
        {
            ItemsSource = new[] { "0.10 s", "0.20 s", "0.35 s" },
            SelectedIndex = 1
        };
        body.Children.Add(DialogHint("Destination video track"));
        body.Children.Add(trackPicker);
        body.Children.Add(DialogHint("Cut pacing"));
        body.Children.Add(beatsPerShot);
        body.Children.Add(DialogHint("Montage length"));
        body.Children.Add(shotCount);
        body.Children.Add(dissolve);
        body.Children.Add(DialogHint("Dissolve overlap (completes on the beat)"));
        body.Children.Add(dissolveSeconds);

        var montage = new Button { Content = "Create montage from selected footage" };
        montage.Click += (_, _) =>
        {
            if (!Current()) { ShowGridStatus(); return; }
            var ids = Timeline.SelectedClipIds.ToArray();
            if (trackPicker.SelectedIndex < 0 ||
                trackPicker.SelectedIndex >= project.VideoTrackCount ||
                project.Tracks[trackPicker.SelectedIndex].Id !=
                    videoTrackIds[trackPicker.SelectedIndex])
            {
                info.Text = "Video tracks changed. Reopen Music Editing."; return;
            }
            var beatsPer = new[] { 1, 2, 4, 8 }[Math.Max(0, beatsPerShot.SelectedIndex)];
            var count = new[] { 4, 8, 12, 16, 24 }[Math.Max(0, shotCount.SelectedIndex)];
            var seconds = dissolve.IsChecked == true
                ? new[] { .10, .20, .35 }[Math.Max(0, dissolveSeconds.SelectedIndex)] : 0;
            try
            {
                var plan = BeatMontageEditor.Plan(project, ids,
                    trackPicker.SelectedIndex, project.PlayheadSeconds,
                    beatsPer, count, seconds);
                BeginEdit();
                try
                {
                    // Batch insertion is a single transaction. Suppress
                    // hundreds of intermediate collection refreshes while
                    // the timeline would otherwise show incomplete edits.
                    var wasReplaying = _replayingEdit;
                    _replayingEdit = true;
                    try
                    {
                        foreach (var snippet in plan.Shots)
                            project.Clips.Add(snippet);
                    }
                    finally { _replayingEdit = wasReplaying; }
                    CommitEdit();
                }
                catch
                {
                    RollBackAttributeEdit();
                    throw;
                }
                RefreshAfterBatchAttributes();
                info.Text = $"Created {plan.Shots.Count} music-synchronised shots " +
                    $"from {plan.OriginalSources} source clip(s), " +
                    $"{plan.Start:0.##}–{plan.End:0.##} seconds. Undo is one step.";
                SetStatus(info.Text);
            }
            catch (Exception ex)
            {
                info.Text = "Unable to create montage: " + ex.Message;
                SetStatus("No montage created. " + ex.Message);
            }
        };
        body.Children.Add(montage);
        var cut = new Button
        {
            Content = "Split selected existing video clips on every beat",
            Classes = { "ghost" }
        };
        cut.Click += (_, _) =>
        {
            if (!Current()) { ShowGridStatus(); return; }
            BeginEdit();
            try
            {
                int cuts;
                var wasReplaying = _replayingEdit;
                _replayingEdit = true;
                try
                {
                    cuts = BeatMontageEditor.CutSelection(
                        project, Timeline.SelectedClipIds.ToArray());
                }
                finally { _replayingEdit = wasReplaying; }
                CommitEdit();
                RefreshAfterBatchAttributes();
                info.Text = $"Split footage at {cuts} beat point(s), including linked " +
                    "audio partners. All cuts undo together.";
                SetStatus(info.Text);
            }
            catch (Exception ex)
            {
                RollBackAttributeEdit();
                info.Text = "Could not split on beats: " + ex.Message;
            }
        };
        body.Children.Add(cut);

        body.Children.Add(DialogHint("4 · OPTIONAL MUSIC DUCKING"));
        body.Children.Add(DialogHint(
            "Use existing FFmpeg audio sidechain compression on the analysed " +
            "music track to lower music during dialogue. Audio preview and " +
            "export use the same mixer settings. Adjust ducking threshold, " +
            "ratio and attack/release in the Audio mixer."));
        var duck = new Button { Content = "Enable / disable music ducking" };
        duck.Click += (_, _) =>
        {
            if (!Current() || MusicBeatGridTools.Active(project) is not { } active)
            {
                ShowGridStatus(); return;
            }
            var track = active.Clip.TrackIndex;
            if (!project.TrackExists(track) || project.LockedTracks[track])
            {
                info.Text = "Unlock the music track before changing ducking."; return;
            }
            var enable = !project.AudioTracks[track].DuckingEnabled;
            UpdateTrackMix(track, s => s with { DuckingEnabled = enable });
            CommitEdit();
            info.Text = $"Music ducking {(enable ? "enabled" : "disabled")} " +
                $"on {project.Tracks[track].Name}. " +
                "The dialogue signal on other audio lanes triggers attenuation.";
            SetStatus(info.Text);
        };
        body.Children.Add(duck);

        body.Children.Add(DialogHint("Beat and downbeat estimates are best-effort " +
            "for rhythm-driven music; manually verify unusual time signatures, " +
            "live performances and tempo ramps before final export."));

        window.Content = new ScrollViewer { Content = body };
        window.Closed += (_, _) =>
        {
            _beatAnalysisCancellation?.Cancel();
            if (ReferenceEquals(_beatEditingWindow, window))
            {
                _beatEditingWindow = null;
                _beatSnapButton = null;
            }
        };
        window.Show(this);
    }
}
