using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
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
    private Action<int, double>? _professionalTrimLoopEnded;
    private Action<int, int>? _professionalTrimLoopStarted;
    private Action<string>? _professionalTrimLoopFailed;
    private double? _professionalTrimPlaybackStart;
    private double? _professionalTrimPlaybackEnd;
    private int _matchFrameSerial;
    private CancellationTokenSource? _matchFrameCancel;

    private void ChangeProfessionalTrackPolicy(int track, bool? target = null, bool? sync = null)
    {
        if (!_project.TrackExists(track)) return;
        var current = _project.Tracks[track];
        var updated = current with { Targeted = target ?? current.Targeted,
            SyncLocked = sync ?? current.SyncLocked };
        if (updated == current) return;
        BeginEdit();
        _project.Tracks[track] = updated;
        CommitEdit();
        SetStatus($"{updated.Name}: target {(updated.Targeted ? "on" : "off")}, sync lock {(updated.SyncLocked ? "on" : "off")}.");
    }

    private async void ProfessionalTrackSettings_Click(object? sender, RoutedEventArgs e)
    {
        var project = _project;
        var sequence = project.ActiveSequenceId;
        var dialog = new Window { Title = "Track targeting and sync lock", Width = 560,
            Height = 460, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "Target tracks for edit navigation and source placement. Sync-lock tracks follow ripple edits; explicit edit lanes always follow. Linked groups cannot be partially moved.", TextWrapping = TextWrapping.Wrap });
        var rows = new List<(string Id, CheckBox Target, CheckBox Sync)>();
        foreach (var track in project.Tracks)
        {
            var target = new CheckBox { Content = "Target", IsChecked = track.Targeted };
            var sync = new CheckBox { Content = "Sync lock", IsChecked = track.SyncLocked };
            rows.Add((track.Id, target, sync));
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12,
                Children = { new TextBlock { Text = track.Name, Width = 220 }, target, sync } });
        }
        var apply = new Button { Content = "Apply", HorizontalAlignment = HorizontalAlignment.Right };
        apply.Click += (_, _) =>
        {
            if (!ReferenceEquals(project, _project) || sequence != project.ActiveSequenceId) { dialog.Close(); return; }
            BeginEdit();
            foreach (var row in rows)
            {
                var i = project.Tracks.FindIndex(t => t.Id == row.Id);
                if (i >= 0) project.Tracks[i] = project.Tracks[i] with { Targeted = row.Target.IsChecked == true,
                    SyncLocked = row.Sync.IsChecked == true };
            }
            CommitEdit();
            dialog.Close();
        };
        panel.Children.Add(apply);
        dialog.Content = new ScrollViewer { Content = panel };
        await dialog.ShowDialog(this);
    }

    private async void ProfessionalMatchFrame_Click(object? sender, RoutedEventArgs e)
    {
        var project = _project;
        var sequence = project.ActiveSequenceId;
        var candidates = ProfessionalTrimEditing.MatchCandidates(project, Timeline.SelectedClipId);
        if (candidates.Length == 0)
        { SetStatus("No available direct video source on a visible targeted track at the playhead."); return; }
        var clip = candidates[0];
        if (candidates.Length > 1 && clip.Id != Timeline.SelectedClipId)
        {
            var dialog = new Window { Title = "Match source frame", Width = 520, Height = 220,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var choices = new ComboBox { ItemsSource = candidates.Select(c =>
                $"{project.Tracks[c.TrackIndex].Name} • {c.Name}").ToArray(), SelectedIndex = 0 };
            var match = new Button { Content = "Match Frame" };
            match.Click += (_, _) => dialog.Close(choices.SelectedIndex);
            dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 12,
                Children = { new TextBlock { Text = "Choose an overlapping source at the playhead." }, choices, match } };
            var index = await dialog.ShowDialog<int?>(this);
            if (index is not int i || i < 0 || i >= candidates.Length) return;
            clip = candidates[i];
        }
        if (_closing || !ReferenceEquals(project, _project) || sequence != project.ActiveSequenceId ||
            !ProfessionalTrimEditing.MatchCandidates(project, clip.Id).Contains(clip)) return;
        var media = ProfessionalTrimEditing.Source(project, clip);
        if (media is null) return;
        var time = ProfessionalTrimEditing.SourceTime(project, clip, project.PlayheadSeconds - clip.Start);
        var at = project.PlayheadSeconds;
        var serial = ++_matchFrameSerial;
        _matchFrameCancel?.Cancel();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _matchFrameCancel = cancel;
        SetStatus("Resolving source frame timestamp…");
        try
        {
            var frame = await Task.Run(async () =>
            {
                using var decoder = new TrimSourceFrameCache();
                return await decoder.ReadFrameAsync(media, time, cancel.Token);
            });
            if (_closing || serial != _matchFrameSerial || !ReferenceEquals(project, _project) ||
                sequence != project.ActiveSequenceId || Math.Abs(at - project.PlayheadSeconds) > 1e-7 ||
                !ProfessionalTrimEditing.MatchCandidates(project, clip.Id).Contains(clip) ||
                !ReferenceEquals(media, ProfessionalTrimEditing.Source(project, clip)) ||
                Math.Abs(time - ProfessionalTrimEditing.SourceTime(project, clip, at - clip.Start)) > 1e-7) return;
            if (frame is null) { SetStatus("Match Frame: video timestamp unavailable."); return; }
            SourceRecord_Click(sender, e);
            _sourceWindow?.MatchSource(media, frame.Time, frame.Pixels);
            SetStatus($"Match Frame: {media.Name} at verified source {frame.Time:0.000000}s.");
        }
        catch (OperationCanceledException)
        { if (!_closing && serial == _matchFrameSerial) SetStatus("Match Frame canceled or timed out."); }
        catch (Exception ex)
        { if (!_closing && serial == _matchFrameSerial) SetStatus("Match Frame failed: " + ex.Message); }
        finally { if (ReferenceEquals(_matchFrameCancel, cancel)) _matchFrameCancel = null; }
    }

    private async void ProfessionalReplace_Click(object? sender, RoutedEventArgs e)
    {
        var project = _project;
        var sequence = project.ActiveSequenceId;
        var selected = SelectedClip();
        if (selected is null) { SetStatus("Select a clip to replace."); return; }
        var dialog = new Window { Title = "Replace edit", Width = 560, Height = 380,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var sources = project.Media.Where(m => !m.IsMissing && (selected.IsAudio ? m.HasAudio : m.HasVideo)).ToArray();
        var picker = new ComboBox { ItemsSource = sources.Select(m => m.Name).ToArray(), SelectedIndex = sources.Length > 0 ? 0 : -1 };
        var sourceIn = new TextBox { Text = "0", Watermark = "Source In (seconds)" };
        var reset = new CheckBox { Content = "Reset editorial attributes (optional)", IsChecked = false };
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var apply = new Button { Content = "Replace" };
        apply.Click += (_, _) =>
        {
            if (!ReferenceEquals(project, _project) || sequence != project.ActiveSequenceId ||
                !project.Clips.Contains(selected) || picker.SelectedIndex < 0 ||
                !double.TryParse(sourceIn.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var time))
            { feedback.Text = "Choose a valid source and source In."; return; }
            PausePlayback();
            var ok = TryTimelineEdit(() =>
                ProfessionalTrimEditing.Replace(project, selected, sources[picker.SelectedIndex], time,
                    reset.IsChecked == true), out var error);
            if (!ok)
            {
                if (error is not null) { SetStatus("Replacement failed: " + error); dialog.Close(); return; }
                feedback.Text = "Replacement blocked by source duration, stream compatibility, ambiguous linked media or locks.";
                return;
            }
            QueueStillPreview(); dialog.Close(); SetStatus("Replaced clip without changing timeline duration.");
        };
        dialog.Content = new StackPanel { Margin = new Thickness(16), Spacing = 10,
            Children = { new TextBlock { Text = "Replace media without shifting the edit or changing its duration. Editorial attributes are retained. Source tracking, stabilisation and sampled audio analysis are invalidated when the source changes; independently linked media is retained.", TextWrapping = TextWrapping.Wrap },
                picker, new TextBlock { Text = "Source In (seconds)" }, sourceIn, reset, apply, feedback } };
        await dialog.ShowDialog(this);
    }

    private async void ProfessionalTrim_Click(object? sender, RoutedEventArgs e)
    {
        var project = _project;
        var sequence = project.ActiveSequenceId;
        var chosen = SelectedClip();
        if (chosen is null) { SetStatus("Select a clip to trim."); return; }
        var clip = chosen.IsAudio ? TimelineEditing.WithLinkedClips(project, new[] { chosen.Id })
            .FirstOrDefault(c => !c.IsAudio) ?? chosen : chosen;
        PausePlayback();
        StopReverseShuttle();
        var originalPlayhead = project.PlayheadSeconds;
        var dialog = new Window { Title = "Professional trim monitor", Width = 800, Height = 680,
            MinWidth = 600, MinHeight = 480, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var mode = new ComboBox { ItemsSource = new[] { "Ripple In", "Ripple Out", "Roll In", "Roll Out", "Slip", "Slide" }, SelectedIndex = 3 };
        var frames = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"),
            RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 8, RowSpacing = 8 };
        var info = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var loop = new Button { Content = "Loop cut in program viewer" };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        var gate = new SemaphoreSlim(1);
        CancellationTokenSource? request = null;
        var decoder = new TrimSourceFrameCache();
        var decoderIdle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        var cards = new List<(StackPanel Panel, Image Image, TextBlock Label)>();
        var displayed = new WriteableBitmap?[4];
        for (var i = 0; i < displayed.Length; i++)
        {
            var image = new Image { Height = 176, Stretch = Stretch.Uniform };
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var card = new StackPanel { Spacing = 4,
                Children = { label, new Border { Background = Brushes.Black, Child = image } } };
            Grid.SetRow(card, i / 2); Grid.SetColumn(card, i % 2);
            frames.Children.Add(card);
            cards.Add((card, image, label));
        }
        bool closed = false, looping = false;
        decoderIdle.Tick += async (_, _) =>
        {
            if (closed || !gate.Wait(0)) return;
            try { await Task.Run(decoder.ReleaseIdlePipes); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Trim decoder idle cleanup", ex); }
            finally { gate.Release(); }
        };
        decoderIdle.Start();
        double loopStart = 0, loopEnd = 0;
        bool Valid() => !closed && !_closing && ReferenceEquals(_project, project) && sequence == project.ActiveSequenceId && project.Clips.Contains(clip);
        TimelineTool Tool() => mode.SelectedIndex switch { 0 or 1 => TimelineTool.Ripple, 2 or 3 => TimelineTool.Roll, 4 => TimelineTool.Slip, _ => TimelineTool.Slide };
        bool Left() => mode.SelectedIndex is 0 or 2;
        double Cut() => Left() || Tool() is TimelineTool.Slip or TimelineTool.Slide ? clip.Start : clip.Start + clip.Duration;
        int loopGeneration = -1, loopStartSerial = -1;
        bool naturalEnd = false;
        var progressWatch = new System.Diagnostics.Stopwatch();
        long lastProgress = 0;
        void StopLoop(string? reason = null, bool pause = true)
        {
            // The dialog owns an indefinitely repeating PCM stream, not
            // a one-shot segment. Stop even if the project/clip is invalid
            // or a restart has temporarily detached the generation.
            var ownsLoop = looping && _professionalTrimPlaybackEnd.HasValue;
            looping = false;
            timer.Stop();
            _professionalTrimLoopEnded = null;
            _professionalTrimLoopStarted = null;
            _professionalTrimLoopFailed = null;
            naturalEnd = false;
            _professionalTrimPlaybackStart = null;
            _professionalTrimPlaybackEnd = null;
            loop.Content = "Loop cut in program viewer";
            if (ownsLoop || (pause && Valid())) PausePlayback();
            if (reason is not null) info.Text = reason;
        }
        void RestartLoop()
        {
            if (!Valid()) { StopLoop(pause: false); return; }
            if (_renderInPlaceHandover) { StopLoop("Renderer is busy."); return; }
            var cut = Cut();
            (loopStart, loopEnd) = ProfessionalTrimEditing.LoopRange(cut,
                project.ActiveSequence.DurationSeconds, project.FrameRate);
            if (loopEnd - loopStart < TimelineEditing.Frame(project))
            { StopLoop("Loop range is too short."); return; }
            naturalEnd = false;
            loopGeneration = -1;
            SeekTo(loopStart);
            _professionalTrimPlaybackStart = loopStart;
            _professionalTrimPlaybackEnd = loopEnd;
            lastProgress = _compositePlayer.PresentationTicks;
            progressWatch.Restart();
            _playingRequested = true;
            SetPlayButtons();
            _professionalTrimLoopStarted = (generation, serial) =>
            {
                if (!looping || !Valid()) return;
                loopGeneration = generation;
                loopStartSerial = serial;
                lastProgress = _compositePlayer.PresentationTicks;
                progressWatch.Restart();
            };
            _professionalTrimLoopFailed = error => StopLoop("Loop stopped: " + error);
            _professionalTrimLoopEnded = (generation, end) =>
            {
                if (looping && Valid() && _gpuQualityStartSerial == loopStartSerial &&
                    (loopGeneration < 0 || loopGeneration == generation) &&
                    end >= loopEnd - TimelineEditing.Frame(project) * .5)
                    naturalEnd = true;
            };
            PlayCurrentSegment();
            // Asynchronous GPU quality or VST preparation may legitimately
            // start the generation later; the start callback owns the lease.
            if (loopGeneration < 0) loopStartSerial = _gpuQualityStartSerial;
        }
        timer.Tick += (_, _) =>
        {
            if (!looping || !Valid()) { StopLoop(pause: false); return; }
            if (naturalEnd) { RestartLoop(); return; }
            if (!_playingRequested || !_professionalTrimPlaybackEnd.HasValue)
            { StopLoop("Loop stopped: playback ended unexpectedly or was interrupted.", pause: false); return; }
            if (_activePlaybackGeneration < 0 && loopGeneration >= 0)
            {
                // An edit may re-prime the same owned loop. Its new start
                // callback renews the generation without abandoning the In.
                loopGeneration = -1;
                progressWatch.Restart();
            }
            if (loopGeneration < 0)
            {
                var limit = _vstAudioPrepareCancel is { IsCancellationRequested: false }
                    ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(40);
                if (progressWatch.Elapsed > limit)
                    StopLoop("Loop stopped: playback did not start.");
                return;
            }
            if (_gpuQualityStartSerial != loopStartSerial || loopGeneration != _activePlaybackGeneration)
            { StopLoop("Loop stopped: playback generation changed.", pause: false); return; }
            if (_compositePlayer.PresentationTicks != lastProgress)
            {
                lastProgress = _compositePlayer.PresentationTicks;
                progressWatch.Restart();
            }
            else if (progressWatch.Elapsed > TimeSpan.FromSeconds(40))
                StopLoop("Loop stopped: playback stopped advancing.");
        };
        void ToggleLoop()
        {
            if (looping) { StopLoop(); return; }
            looping = true;
            loop.Content = "Stop loop";
            RestartLoop();
            if (looping) timer.Start();
        }
        loop.Click += (_, _) => ToggleLoop();
        async Task RefreshFrames()
        {
            if (!Valid()) return;
            request?.Cancel();
            var cancel = new CancellationTokenSource();
            request = cancel;
            var token = cancel.Token;
            var specs = ProfessionalTrimEditing.Boundaries(project, clip, Tool(), Left());
            var labels = new string[specs.Length];
            for (var i = 0; i < cards.Count; i++)
            {
                var card = cards[i];
                card.Panel.IsVisible = i < specs.Length;
                if (i >= specs.Length) continue;
                var spec = specs[i];
                labels[i] = spec.Media is null ? spec.Label + " • unavailable" :
                    $"{spec.Label} • {spec.Media.Name} • {spec.Time:0.000}s";
                card.Image.IsVisible = spec.Media is not null && displayed[i] is not null;
                card.Label.Text = spec.Media is null ? labels[i] :
                    labels[i] + (card.Image.IsVisible ? " • loading (previous frame shown)" : " • loading");
            }
            try
            {
                await Task.Delay(45, token);
                await gate.WaitAsync(token);
                try
                {
                    for (var i = 0; i < specs.Length; i++)
                    {
                        var spec = specs[i];
                        var card = cards[i];
                        if (spec.Media is null) continue;
                        try
                        {
                            var decoded = await Task.Run(() => decoder.ReadFrameAsync(spec.Media, spec.Time, token));
                            var pixels = decoded?.Pixels;
                            if (!Valid() || token.IsCancellationRequested || !ReferenceEquals(request, cancel)) return;
                            if (pixels is null || pixels.Length < FfmpegMediaService.FrameByteCount)
                            {
                                card.Image.IsVisible = false;
                                card.Label.Text = labels[i] + " • decode unavailable";
                                continue;
                            }
                            var bitmap = displayed[i] ??= new WriteableBitmap(new PixelSize(
                                FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight),
                                new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
                            using (var locked = bitmap.Lock())
                            {
                                var stride = FfmpegMediaService.PreviewWidth * 4;
                                for (var y = 0; y < FfmpegMediaService.PreviewHeight; y++)
                                    Marshal.Copy(pixels, y * stride, IntPtr.Add(locked.Address, y * locked.RowBytes), stride);
                            }
                            card.Image.Source = bitmap;
                            card.Image.IsVisible = true;
                            card.Image.InvalidateVisual();
                            card.Label.Text = $"{spec.Label} • {spec.Media.Name} • {decoded!.Time:0.000000}s • verified";
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            if (!token.IsCancellationRequested && Valid() && ReferenceEquals(request, cancel))
                            {
                                card.Image.IsVisible = false;
                                card.Label.Text = labels[i] + " • " + ex.Message;
                            }
                        }
                    }
                }
                finally { gate.Release(); }
            }
            catch (OperationCanceledException) { }
            finally { if (ReferenceEquals(request, cancel)) request = null; cancel.Dispose(); }
        }

        async Task DisposeDecoderAsync()
        {
            await gate.WaitAsync();
            try { await Task.Run(decoder.Dispose); }
            catch (Exception ex) { DiagnosticsLog.LogIgnored("Trim decoder disposal", ex); }
            finally { gate.Release(); }
        }

        void ApplyTrim(int delta)
        {
            if (!Valid()) return;
            PausePlayback();
            var applied = 0;
            var ok = TryTimelineEdit(() =>
                TimelinePrecisionEditing.ApplyAdvancedFrames(project, clip, Tool(), Left(), delta, out applied), out var error);
            info.Text = ok ? $"Applied {applied:+#;-#;0} frames • cut {Cut():0.000}s" :
                error ?? "Trim blocked by source handles, track locks, linked clips or missing adjacent edits.";
            if (!Valid()) { if (error is not null) SetStatus("Trim failed: " + error); StopLoop(pause: false); dialog.Close(); return; }
            if (ok) _ = RefreshFrames();
            if (looping) RestartLoop(); else SeekTo(Cut());
        }
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var delta in new[] { -5, -1, 1, 5 })
        {
            var button = new Button { Content = $"{delta:+#;-#} frame(s)" };
            button.Click += (_, _) => ApplyTrim(delta);
            controls.Children.Add(button);
        }
        dialog.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Handled || !Valid()) return;
            var command = EditingShortcuts.Match(_editingShortcuts, e.Key, e.KeyModifiers);
            switch (command)
            {
                case "TrimMonitorBack": ApplyTrim(-1); break;
                case "TrimMonitorForward": ApplyTrim(1); break;
                case "TrimMonitorFiveBack": ApplyTrim(-5); break;
                case "TrimMonitorFiveForward": ApplyTrim(5); break;
                case "TrimMonitorRippleIn": mode.SelectedIndex = 0; break;
                case "TrimMonitorRippleOut": mode.SelectedIndex = 1; break;
                case "TrimMonitorRollIn": mode.SelectedIndex = 2; break;
                case "TrimMonitorRollOut": mode.SelectedIndex = 3; break;
                case "TrimMonitorSlip": mode.SelectedIndex = 4; break;
                case "TrimMonitorSlide": mode.SelectedIndex = 5; break;
                case "TrimMonitorLoop": ToggleLoop(); break;
                default: return;
            }
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        controls.Children.Add(loop);
        mode.SelectionChanged += (_, _) => { if (Valid()) { _ = RefreshFrames(); if (looping) RestartLoop(); } };
        dialog.Closed += (_, _) =>
        {
            closed = true; decoderIdle.Stop(); StopLoop(pause: false); request?.Cancel();
            foreach (var card in cards) card.Image.Source = null;
            foreach (var bitmap in displayed) bitmap?.Dispose();
            _ = DisposeDecoderAsync();
            if (!_closing && ReferenceEquals(_project, project) && sequence == project.ActiveSequenceId)
                SeekTo(Math.Min(originalPlayhead, project.ActiveSequence.DurationSeconds));
        };
        dialog.Content = new ScrollViewer { Content = new StackPanel { Margin = new Thickness(16), Spacing = 10,
            Children = { new TextBlock { Text = clip.Name, FontSize = 18, FontWeight = FontWeight.Bold },
                new TextBlock { Text = "Source boundary views • edits commit individually and can be undone. Loop previews the actual program around the cut in the main viewer.", TextWrapping = TextWrapping.Wrap },
                mode, frames, controls, info } } };
        _ = RefreshFrames();
        await dialog.ShowDialog(this);
    }
}
