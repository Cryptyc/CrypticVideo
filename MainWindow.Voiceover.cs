using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private sealed record VoiceoverInput(int Device, string Name)
    {
        public override string ToString() => Name;
    }
    private sealed record VoiceoverLane(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private Window? _voiceoverWindow;
    private TextBlock? _voiceoverFeedback;
    private ProgressBar? _voiceoverPeak;
    private Button? _voiceoverRecordButton, _voiceoverPunchButton, _voiceoverStopButton,
        _voiceoverDiscardButton;
    private DispatcherTimer? _voiceoverTimer;
    private CancellationTokenSource? _voiceoverCountIn;
    private VoiceoverRecordingService? _voiceoverRecorder;
    private bool _voiceoverCounting, _voiceoverFinishing, _voiceoverIsPunch;
    private bool _voiceoverUsePlayback, _voiceoverReplace;
    private double _voiceoverIn, _voiceoverOut, _voiceoverCorrectionSeconds;
    private double? _voiceoverCapturedAtIn;
    private string _voiceoverTrackId = "", _voiceoverSequenceId = "";
    private string _voiceoverTakeName = "Voiceover";
    private EditorProject? _voiceoverProject;

    private void Voiceover_Click(object? sender, RoutedEventArgs e)
    {
        if (_voiceoverWindow is { } previous)
        {
            previous.Activate();
            return;
        }
        var dialog = new Window
        {
            Title = "Voiceover Recording & Punch-In",
            Width = 535, Height = 625, MinWidth = 480, MinHeight = 510,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _voiceoverWindow = dialog;
        var content = new StackPanel { Spacing = 11, Margin = new Thickness(19) };
        content.Children.Add(new TextBlock
        {
            Text = "MICROPHONE VOICEOVER",
            FontWeight = FontWeight.Bold, FontSize = 15,
            Foreground = Brush.Parse("#ECF4FF")
        });
        content.Children.Add(new TextBlock
        {
            Text = "Record a WAV take while watching and listening to the timeline. " +
                "Use headphones to avoid speaker bleed. Microphone monitoring is off.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#BFD3E9")
        });

        TextBlock Caption(string value) => new()
        {
            Text = value, FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#D7E7FA"), FontSize = 12
        };
        content.Children.Add(Caption("Input device"));
        var inputs = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        try
        {
            inputs.ItemsSource = VoiceoverRecordingService.InputDevices()
                .Select(d => new VoiceoverInput(d.Device, d.Name)).ToArray();
            inputs.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            inputs.ItemsSource = Array.Empty<VoiceoverInput>();
            SetStatus("Unable to enumerate microphones: " + ex.Message);
        }
        content.Children.Add(inputs);
        content.Children.Add(Caption("Destination audio track"));
        var lanes = _project.Tracks.Where(t => t.Kind == TimelineTrackKind.Audio)
            .Select(t => new VoiceoverLane(t.Id, t.Name)).ToArray();
        var tracks = new ComboBox
        {
            ItemsSource = lanes,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var selectedTrackId = SelectedClip() is { IsAudio: true } selected
            ? _project.Tracks[selected.TrackIndex].Id : null;
        tracks.SelectedIndex = Math.Max(0,
            Array.FindIndex(lanes, t => t.Id == selectedTrackId));
        content.Children.Add(tracks);
        content.Children.Add(Caption("Take name"));
        var name = new TextBox { Text = "Voiceover", Watermark = "Take name" };
        content.Children.Add(name);

        var range = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 12 };
        var startColumn = new StackPanel { Spacing = 4 };
        var endColumn = new StackPanel { Spacing = 4 };
        startColumn.Children.Add(Caption("Punch in (seconds)"));
        endColumn.Children.Add(Caption("Punch out (seconds)"));
        var at = Math.Min(_project.PlayheadSeconds,
            Math.Max(0, _project.ActiveSequence.DurationSeconds - 1 / _project.FrameRate));
        var until = Math.Min(_project.ActiveSequence.DurationSeconds, at + 10);
        var punchIn = new TextBox { Text = at.ToString("0.###", CultureInfo.CurrentCulture) };
        var punchOut = new TextBox { Text = until.ToString("0.###", CultureInfo.CurrentCulture) };
        startColumn.Children.Add(punchIn);
        endColumn.Children.Add(punchOut);
        range.Children.Add(startColumn);
        Grid.SetColumn(endColumn, 1);
        range.Children.Add(endColumn);
        content.Children.Add(range);
        var prerollRow = new StackPanel { Orientation = Orientation.Horizontal,
            Spacing = 12 };
        prerollRow.Children.Add(Caption("Pre-roll"));
        var preRoll = new ComboBox
        {
            ItemsSource = new[] { "0 seconds", "3 seconds", "5 seconds" },
            SelectedIndex = 1, Width = 130
        };
        prerollRow.Children.Add(preRoll);
        var replace = new CheckBox
        {
            Content = "Replace audio on this track within the recorded interval",
            IsChecked = true
        };
        content.Children.Add(prerollRow);
        content.Children.Add(replace);
        content.Children.Add(new TextBlock
        {
            Text = "Punch-in/out keeps audio before and after the range; " +
                "other tracks are unchanged. Uncheck Replace to layer a new take. " +
                "Every take can be undone, trimmed, mixed, or exported normally.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11, Foreground = Brush.Parse("#B3C8E2")
        });

        var latency = new StackPanel { Orientation = Orientation.Horizontal,
            Spacing = 12 };
        latency.Children.Add(Caption("Input sync correction (ms)"));
        var correction = new NumericUpDown
        {
            Minimum = -500, Maximum = 500, Increment = 10,
            Value = 0, Width = 95, FormatString = "0"
        };
        latency.Children.Add(correction);
        content.Children.Add(latency);
        content.Children.Add(new TextBlock
        {
            Text = "Positive values trim later into the microphone recording; " +
                "adjust if the take leads or lags the reference audio.",
            Foreground = Brush.Parse("#AFC4DD"), FontSize = 10,
            TextWrapping = TextWrapping.Wrap
        });

        var meterRow = new StackPanel { Orientation = Orientation.Horizontal,
            Spacing = 10 };
        meterRow.Children.Add(Caption("Input level"));
        _voiceoverPeak = new ProgressBar { Minimum = 0, Maximum = 100,
            Width = 275, Height = 13 };
        meterRow.Children.Add(_voiceoverPeak);
        content.Children.Add(meterRow);
        _voiceoverFeedback = new TextBlock
        {
            Text = "Ready. Record from the playhead, or punch in/out in a selected range.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#DAE9FC"),
            MinHeight = 35
        };
        content.Children.Add(_voiceoverFeedback);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _voiceoverRecordButton = new Button { Content = "● Record" };
        _voiceoverPunchButton = new Button { Content = "● Punch in/out" };
        _voiceoverStopButton = new Button { Content = "■ Stop & save", IsEnabled = false };
        var discard = new Button { Content = "Discard", IsEnabled = false };
        _voiceoverDiscardButton = discard;
        _voiceoverRecordButton.Click += async (_, _) => await StartVoiceoverAsync(false);
        _voiceoverPunchButton.Click += async (_, _) => await StartVoiceoverAsync(true);
        _voiceoverStopButton.Click += (_, _) => _ = FinishVoiceoverAsync(true);
        discard.Click += (_, _) => CancelVoiceoverTake();
        actions.Children.Add(_voiceoverRecordButton);
        actions.Children.Add(_voiceoverPunchButton);
        actions.Children.Add(_voiceoverStopButton);
        actions.Children.Add(discard);
        content.Children.Add(actions);

        var close = new Button
        {
            Content = "Close", HorizontalAlignment = HorizontalAlignment.Right
        };
        close.Click += (_, _) => dialog.Close();
        content.Children.Add(close);
        var scroll = new ScrollViewer { Content = content };
        dialog.Content = scroll;
        _voiceoverTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(40)
        };
        // This handler is added only when the timer is first constructed.
        if (!_voiceoverTimerInitialized)
        {
            _voiceoverTimer.Tick += VoiceoverTick;
            _voiceoverTimerInitialized = true;
        }
        dialog.Closed += (_, _) =>
        {
            if (_voiceoverRecorder is not null || _voiceoverCounting)
                CancelVoiceoverTake();
            _voiceoverWindow = null;
            _voiceoverFeedback = null;
            _voiceoverPeak = null;
            _voiceoverRecordButton = null;
            _voiceoverPunchButton = null;
            _voiceoverStopButton = null;
            _voiceoverDiscardButton = null;
        };
        dialog.Show(this);

        static bool ReadTime(string? raw, out double seconds)
        {
            return (double.TryParse(raw, NumberStyles.Float, CultureInfo.CurrentCulture,
                        out seconds) ||
                    double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture,
                        out seconds)) &&
                   double.IsFinite(seconds);
        }

        async Task StartVoiceoverAsync(bool punch)
        {
            if (_voiceoverRecorder is not null || _voiceoverCounting ||
                _voiceoverFinishing) return;
            if (inputs.SelectedItem is not VoiceoverInput device ||
                tracks.SelectedItem is not VoiceoverLane lane)
            {
                VoiceoverMessage("Select an available microphone and audio track.");
                return;
            }
            var track = _project.Tracks.FindIndex(t => t.Id == lane.Id);
            if (track < 0 || _project.LockedTracks[track])
            {
                VoiceoverMessage("Unlock the chosen audio track before recording.");
                return;
            }
            if (!ReadTime(punchIn.Text, out var from) ||
                !ReadTime(punchOut.Text, out var to))
            {
                VoiceoverMessage("Enter valid numeric punch in/out times.");
                return;
            }
            if (punch && (from < 0 || to - from < 1 / _project.FrameRate ||
                to > _project.ActiveSequence.DurationSeconds + .00001))
            {
                VoiceoverMessage("Punch out must follow punch in and stay within the timeline.");
                return;
            }
            PausePlayback();
            _voiceoverProject = _project;
            _voiceoverSequenceId = _project.ActiveSequenceId;
            _voiceoverTrackId = lane.Id;
            _voiceoverTakeName = string.IsNullOrWhiteSpace(name.Text) ?
                "Voiceover" : name.Text.Trim();
            _voiceoverIsPunch = punch;
            _voiceoverReplace = replace.IsChecked == true;
            _voiceoverCorrectionSeconds = (double)(correction.Value ?? 0) / 1000.0;
            _voiceoverIn = punch
                ? TimelineEditing.Quantize(_project, from)
                : TimelineEditing.Quantize(_project, _project.PlayheadSeconds);
            _voiceoverOut = punch ? TimelineEditing.Quantize(_project, to) : double.PositiveInfinity;
            if (punch && _voiceoverOut - _voiceoverIn < 1 / _project.FrameRate - 1e-7)
            {
                VoiceoverMessage("The punch range must span at least one timeline frame.");
                return;
            }
            _voiceoverCapturedAtIn = null;
            _voiceoverUsePlayback = _project.ActiveSequence.DurationSeconds >
                _voiceoverIn + 1.0 / _project.FrameRate;
            if (punch)
            {
                var seconds = preRoll.SelectedIndex switch
                {
                    2 => 5.0, 1 => 3.0, _ => 0.0
                };
                SeekTo(Math.Max(0, _voiceoverIn - seconds));
            }
            else if (_voiceoverUsePlayback)
                SeekTo(_voiceoverIn);

            _voiceoverCounting = true;
            _voiceoverCountIn = new CancellationTokenSource();
            SetVoiceoverButtons(recording: true);
            discard.IsEnabled = true;
            try
            {
                for (var seconds = 3; seconds > 0; seconds--)
                {
                    VoiceoverMessage($"Microphone recording starts in {seconds}…");
                    await Task.Delay(1000, _voiceoverCountIn.Token);
                }
                if (_closing || _voiceoverWindow != dialog ||
                    !ReferenceEquals(_project, _voiceoverProject) ||
                    _project.ActiveSequenceId != _voiceoverSequenceId)
                    throw new OperationCanceledException();
                var temp = Path.Combine(Path.GetTempPath(), "CrypticVideo",
                    "VoiceoverCapture", Guid.NewGuid().ToString("N") + ".wav");
                var recorder = new VoiceoverRecordingService(device.Device, temp);
                _voiceoverRecorder = recorder;
                _voiceoverCounting = false;
                // A disk-write failure or unplugged microphone stops the device
                // on its own. End the take straight away instead of leaving the
                // UI showing a running recording until the user presses Stop.
                _ = recorder.Stopped.ContinueWith(_ => Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_voiceoverRecorder, recorder) && !_voiceoverFinishing)
                        _ = FinishVoiceoverAsync(true);
                }), TaskScheduler.Default);
                if (_voiceoverUsePlayback)
                {
                    _playingRequested = true;
                    SetPlayButtons();
                    PlayCurrentSegment();
                    if (!_playingRequested)
                        throw new InvalidOperationException("Reference playback failed to start.");
                }
                else _voiceoverCapturedAtIn = 0;
                _voiceoverTimer?.Start();
                VoiceoverMessage(punch
                    ? "Recording pre-roll. Punch-in will start at the marked timeline time."
                    : "Recording. The video/audio timeline is the reference if available.");
            }
            catch (OperationCanceledException)
            {
                if (!_voiceoverFinishing) _ = FinishVoiceoverAsync(false);
            }
            catch (Exception ex)
            {
                VoiceoverMessage("Unable to begin microphone recording: " + ex.Message);
                _ = FinishVoiceoverAsync(false);
            }
        }

        void SetVoiceoverButtons(bool recording)
        {
            if (_voiceoverRecordButton is not null) _voiceoverRecordButton.IsEnabled = !recording;
            if (_voiceoverPunchButton is not null) _voiceoverPunchButton.IsEnabled = !recording;
            if (_voiceoverStopButton is not null) _voiceoverStopButton.IsEnabled = recording;
            discard.IsEnabled = recording;
        }
    }

    private bool _voiceoverTimerInitialized;

    private void VoiceoverMessage(string message)
    {
        if (_voiceoverFeedback is not null) _voiceoverFeedback.Text = message;
        SetStatus(message);
    }

    private void SetVoiceoverActive(bool active)
    {
        if (_voiceoverRecordButton is not null) _voiceoverRecordButton.IsEnabled = !active;
        if (_voiceoverPunchButton is not null) _voiceoverPunchButton.IsEnabled = !active;
        if (_voiceoverStopButton is not null) _voiceoverStopButton.IsEnabled = active;
        if (_voiceoverDiscardButton is not null) _voiceoverDiscardButton.IsEnabled = active;
    }

    /// <summary>Called from the actual FFmpeg or GPU-first presentation clock,
    /// not from PlayCurrentSegment (which may buffer for several seconds).</summary>
    private void ObserveVoiceoverPlaybackFrame(double timelineTime)
    {
        if (_voiceoverRecorder is not { } recorder || !_voiceoverUsePlayback ||
            _voiceoverCapturedAtIn is not null ||
            timelineTime < _voiceoverIn - 0.5 / _project.FrameRate)
            return;
        // If the first observable frame straddled the in point, compensate
        // for the fraction of the timeline that advanced before this callback.
        _voiceoverCapturedAtIn = Math.Max(0, recorder.ElapsedSeconds -
            Math.Max(0, timelineTime - _voiceoverIn));
    }

    private void VoiceoverTick(object? sender, EventArgs e)
    {
        if (_voiceoverRecorder is not { } recorder) return;
        if (_voiceoverPeak is not null)
            _voiceoverPeak.Value = Math.Clamp(recorder.Peak * 100, 0, 100);
        if (!ReferenceEquals(_project, _voiceoverProject) ||
            _project.ActiveSequenceId != _voiceoverSequenceId)
        {
            CancelVoiceoverTake();
            return;
        }
        if (_voiceoverUsePlayback)
        {
            var time = _project.PlayheadSeconds;
            if (_voiceoverIsPunch && time >= _voiceoverOut - 0.5 / _project.FrameRate)
            {
                _ = FinishVoiceoverAsync(true);
                return;
            }
        }
        if (_voiceoverFeedback is not null)
            _voiceoverFeedback.Text = _voiceoverIsPunch && _voiceoverCapturedAtIn is null
                ? $"Recording pre-roll • {_project.PlayheadSeconds:0.00}s / {_voiceoverIn:0.00}s"
                : $"● REC  {_project.PlayheadSeconds:0.00}s • " +
                    $"{recorder.DurationSeconds:0.0}s captured • use Stop & save to finish.";
    }

    private void CancelVoiceoverTake()
    {
        if (_voiceoverRecorder is not null || _voiceoverCounting)
            _ = FinishVoiceoverAsync(false);
    }

    /// <summary>
    /// Pause, seek and edits that stop playback end the take like Stop & save
    /// rather than throwing it away. Only an unstarted count-in, or a full
    /// take whose reference playback never reached the in point, is dropped.
    /// Discard and window close still go through CancelVoiceoverTake.
    /// </summary>
    private void StopVoiceoverForPause()
    {
        if (_voiceoverFinishing) return;
        if (_voiceoverCounting)
            CancelVoiceoverTake();
        else if (_voiceoverRecorder is not null)
            _ = FinishVoiceoverAsync(_voiceoverIsPunch ||
                _voiceoverCapturedAtIn is not null);
    }

    private async Task FinishVoiceoverAsync(bool keep)
    {
        if (_voiceoverFinishing || (_voiceoverRecorder is null && !_voiceoverCounting))
            return;
        _voiceoverFinishing = true;
        _voiceoverCountIn?.Cancel();
        _voiceoverCounting = false;
        _voiceoverTimer?.Stop();
        var recorder = _voiceoverRecorder;
        _voiceoverRecorder = null;
        var wasPlaying = _voiceoverUsePlayback && _playingRequested;
        var outTime = _project.PlayheadSeconds;
        if (wasPlaying) PausePlayback();

        try
        {
            if (recorder is null)
            {
                VoiceoverMessage("Recording cancelled before capture began.");
                return;
            }
            var recorded = await recorder.StopAsync(discard: !keep);
            if (!keep)
            {
                VoiceoverMessage("Voiceover take discarded.");
                return;
            }
            if (_closing || !ReferenceEquals(_project, _voiceoverProject) ||
                _project.ActiveSequenceId != _voiceoverSequenceId)
            {
                File.Delete(recorder.FilePath);
                VoiceoverMessage("Voiceover discarded because the active project changed.");
                return;
            }
            if (_voiceoverIsPunch && _voiceoverCapturedAtIn is null)
            {
                File.Delete(recorder.FilePath);
                VoiceoverMessage("Recording stopped before the punch-in point; no take was placed.");
                return;
            }
            var offset = Math.Clamp(
                (_voiceoverCapturedAtIn ?? 0) + _voiceoverCorrectionSeconds,
                0, recorded);
            var desired = _voiceoverIsPunch
                ? Math.Max(0, Math.Min(_voiceoverOut, outTime) - _voiceoverIn)
                : _voiceoverUsePlayback
                    ? Math.Max(0, outTime - _voiceoverIn)
                    : recorded;
            var available = Math.Min(desired, recorded - offset);
            var duration = Math.Floor((available + 1e-7) * _project.FrameRate) /
                _project.FrameRate;
            if (duration < 1.0 / _project.FrameRate - 1e-7)
            {
                File.Delete(recorder.FilePath);
                VoiceoverMessage("Take was shorter than one timeline frame; nothing was added.");
                return;
            }
            var directory = !string.IsNullOrEmpty(_projectPath)
                ? Path.Combine(Path.GetDirectoryName(_projectPath)!, "Voiceovers")
                : Path.Combine(Environment.GetFolderPath(
                    Environment.SpecialFolder.MyDocuments), "CrypticVideo", "Voiceovers");
            Directory.CreateDirectory(directory);
            var safeName = new string(_voiceoverTakeName.Take(48)
                .Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'
                    ? c : '_').ToArray()).Trim('_');
            if (safeName.Length == 0) safeName = "Voiceover";
            var destination = Path.Combine(directory, safeName + "_" +
                DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) +
                "_" + Guid.NewGuid().ToString("N")[..6] + ".wav");
            File.Copy(recorder.FilePath, destination);
            File.Delete(recorder.FilePath);

            var asset = new MediaAsset
            {
                FilePath = destination,
                DurationSeconds = recorded,
                HasAudio = true,
                HasVideo = false,
                AudioSampleRate = 48000,
                AudioCodec = "pcm_s16le",
                AudioChannelLayout = "mono"
            };
            CommitEdit();
            BeginEdit();
            try
            {
                // Make the media resolvable before clip collection callbacks
                // rebuild the timeline/inspector for each overwrite split.
                _project.Media.Add(asset);
                var inserted = VoiceoverPunchEditing.PlaceTake(_project,
                    asset, _voiceoverTrackId, _voiceoverIn, offset, duration,
                    _voiceoverReplace);
                Timeline.SelectClips(inserted.Select(c => c.Id), inserted[0].Id);
                CommitEdit();
                _stillCache.Clear();
                Timeline.Refresh();
                QueueStillPreview();
                VoiceoverMessage($"Saved {duration:0.00}s voiceover on " +
                    "the audio timeline. The WAV is in your project media bin; Ctrl+Z undoes placement.");
            }
            catch
            {
                _project.Media.Remove(asset);
                if (_pendingEdit is { } old)
                {
                    _pendingEdit = null;
                    RestoreTimelineState(old, restoreSelection: true);
                    RefreshClipViews();
                }
                throw;
            }
        }
        catch (Exception ex)
        {
            var detail = ex.InnerException is { } inner
                ? ex.Message + " " + inner.Message : ex.Message;
            // Only point at the capture file if it still exists; failed
            // captures are deleted by the recorder.
            VoiceoverMessage("Could not save voiceover take: " + detail +
                (recorder is not null && File.Exists(recorder.FilePath)
                    ? " Capture file: " + recorder.FilePath : ""));
        }
        finally
        {
            _voiceoverFinishing = false;
            _voiceoverCountIn?.Dispose();
            _voiceoverCountIn = null;
            _voiceoverUsePlayback = false;
            _voiceoverProject = null;
            SetVoiceoverActive(false);
            if (_voiceoverPeak is not null) _voiceoverPeak.Value = 0;
        }
    }
}
