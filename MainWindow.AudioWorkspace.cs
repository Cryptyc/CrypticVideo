using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Inspector;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private bool _audioWorkspaceVisible;
    private bool _surroundMonitoring;
    private bool _fullAudioHistory;
    private bool _exportReferenceMonitoring;
    private TextBlock? _surroundMeter;
    private int _selectedAudioTrack = 4;
    private int _automationMode;
    private AudioAutomationCurveView? _audioAutomationCurve;
    private AudioSpectrumView? _audioSpectrum;
    private ComboBox? _audioAutomationModePicker;
    private TextBlock? _audioAutomationTitle, _audioMeterLeft, _audioMeterRight,
        _audioMomentary, _audioShort, _audioIntegrated, _audioRange, _audioPeakHold, _audioTruePeak;
    private ProgressBar? _audioWorkspacePeakLeft, _audioWorkspacePeakRight;
    private Button? _audioKeyAdd, _audioKeyDelete, _audioKeyPrev,
        _audioKeyNext;
    private readonly Dictionary<int, (Slider Fader, Slider Pan, TextBlock GainValue,
        TextBlock PanValue, TextBlock MeterHint, Button Select)> _audioChannelStrips = new();

    private string AudioChannelName(int track) => _project.Tracks[track].Name;

    private Control BuildAudioWorkspacePanel()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("44,*") };
        root.Children.Add(new Border
        {
            Background = Brush.Parse("#202A39"),
            Child = new TextBlock
            {
                Text = "AUDIO MIXING CONSOLE",
                Margin = new Thickness(12, 13), FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse("#ECF4FF")
            }
        });
        var stack = new StackPanel { Spacing = 12, Margin = new Thickness(10) };
        stack.Children.Add(new TextBlock
        {
            Text = "One independent strip per timeline track, plus master output. " +
                "Select a channel to edit its automation at right.",
            Foreground = Brush.Parse("#B8CBE1"), FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        });
        var channels = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        for (var track = 0; track < _project.Tracks.Count; track++)
            channels.Children.Add(BuildAudioChannelStrip(track));

        foreach (var destination in Enum.GetValues<MixerDestination>().Where(d => d != MixerDestination.Master))
        {
            var bus = new StackPanel { Width = 230, Spacing = 6 };
            bus.Children.Add(new TextBlock { Text = destination + " • BUS", FontWeight = FontWeight.SemiBold });
            bus.Children.Add(WorkspaceMix.BusPanel(destination));
            channels.Children.Add(bus);
        }
        channels.Children.Add(new StackPanel { Width = 230, Children =
        {
            new TextBlock { Text = "CUSTOM BUSES", FontWeight = FontWeight.SemiBold },
            WorkspaceMix.CustomBusPanel()
        }});
        channels.Children.Add(BuildAudioMasterStrip());
        stack.Children.Add(new ScrollViewer
        {
            Content = channels,
            HorizontalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        });
        var surround = new CheckBox { Content = "Monitor discrete 5.1 (WASAPI)", IsChecked = _surroundMonitoring };
        surround.IsCheckedChanged += (_, _) =>
        {
            var enabled = surround.IsChecked == true;
            if (enabled == _surroundMonitoring) return;
            if (_playingRequested) PausePlayback();
            _surroundMonitoring = enabled;
            ResetAudioWorkspaceTelemetry();
            SetStatus(enabled ? "5.1 monitoring selected. Requires a six-channel Windows endpoint; stereo master VST3 inserts must be bypassed."
                : "Stereo monitoring selected.");
        };
        stack.Children.Add(surround);
        var history = new CheckBox { Content = "Full-history managed DSP seeks (slower startup)", IsChecked = _fullAudioHistory };
        history.IsCheckedChanged += (_, _) =>
        {
            var enabled = history.IsChecked == true;
            if (enabled == _fullAudioHistory) return;
            if (_playingRequested) PausePlayback();
            _fullAudioHistory = enabled;
            SetStatus(enabled ? "Managed DSP will replay from sequence zero before starting playback. Cancel by pausing."
                : "Fast bounded audio seek preroll selected.");
        };
        stack.Children.Add(history);
        var reference = new CheckBox { Content = "Export-reference monitor (full graph, slower startup)", IsChecked = _exportReferenceMonitoring };
        reference.IsCheckedChanged += (_, _) =>
        {
            var enabled = reference.IsChecked == true;
            if (enabled == _exportReferenceMonitoring) return;
            if (_playingRequested) PausePlayback();
            _exportReferenceMonitoring = enabled;
            SetStatus(enabled ? "Monitor the full export audio graph from sequence zero. Limited to small graphs; trim loops use ordinary playback."
                : "Ordinary audio preview selected.");
        };
        stack.Children.Add(reference);
        stack.Children.Add(SectionTitle("EXISTING EQ · COMPRESSION · NOISE REDUCTION"));
        stack.Children.Add(new TextBlock
        {
            Text = "Each channel retains its independent EQ, compressor, " +
                "noise reduction, gain and pan settings in Clip Properties. " +
                "Track automation is applied after those filters.",
            Foreground = Brush.Parse("#AFC3DC"), FontSize = 10,
            TextWrapping = TextWrapping.Wrap
        });
        var details = new Button { Content = "Edit full mixer in Clip Properties" };
        details.Click += (_, _) =>
        {
            SwitchEffectsBrowser(false);
            SetStatus("Editing workspace: full audio channel EQ and dynamics " +
                "remain in the Clip Properties mixer.");
        };
        stack.Children.Add(details);
        var saveMix = new Button { Content = "Save mixer configuration…" };
        saveMix.Click += SaveMixerConfiguration_Click;
        stack.Children.Add(saveMix);
        var loadMix = new Button { Content = "Load mixer configuration…" };
        loadMix.Click += LoadMixerConfiguration_Click;
        stack.Children.Add(loadMix);
        var stems = new Button { Content = "Export audio stems…" };
        stems.Click += ExportAudioStems_Click;
        stack.Children.Add(stems);
        var cancelStems = new Button { Content = "Cancel audio stem export" };
        cancelStems.Click += CancelAudioStemExport_Click;
        stack.Children.Add(cancelStems);
        var cleanup = new Button { Content = "Open Dialogue Cleanup for selected clips…" };
        cleanup.Click += DialogueCleanup_Click;
        stack.Children.Add(cleanup);
        var voiceover = new Button { Content = "● Voiceover recording & punch-in…" };
        voiceover.Click += Voiceover_Click;
        stack.Children.Add(voiceover);
        var scroll = new ScrollViewer
        {
            Content = stack,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        return PanelFrame("audio", root);
    }

    private Control BuildAudioChannelStrip(int track)
    {
        var body = new StackPanel { Width = 128, Spacing = 7 };
        var select = new Button
        {
            Content = AudioChannelName(track), FontSize = 10,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(3, 6)
        };
        select.Click += (_, _) =>
        {
            _selectedAudioTrack = track;
            SyncAudioWorkspaceControls();
        };
        body.Children.Add(select);

        var switches = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            Children =
            {
                WorkspaceMix.TrackSwitch(track, "M", s => s.Mute,
                    (s, v) => s with { Mute = v }),
                WorkspaceMix.TrackSwitch(track, "S", s => s.Solo,
                    (s, v) => s with { Solo = v })
            }
        };
        body.Children.Add(switches);
        body.Children.Add(WorkspaceMix.RoutingPanel(track, compact: true));
        var fader = new Slider
        {
            Minimum = -60, Maximum = 12, Value = 0,
            Orientation = Orientation.Vertical, Height = 162,
            Width = 32, HorizontalAlignment = HorizontalAlignment.Center,
            SmallChange = .5
        };
        var faderValue = new TextBlock
        {
            Text = "0.0 dB", FontSize = 11, TextAlignment = TextAlignment.Center,
            Foreground = Brush.Parse("#DAE9FC")
        };
        fader.ValueChanged += (_, _) =>
        {
            faderValue.Text = fader.Value.ToString("0.0") + " dB";
            if (!_updatingEffects)
                UpdateTrackMix(track, strip => strip with { GainDb = fader.Value });
        };
        body.Children.Add(fader);
        body.Children.Add(faderValue);
        body.Children.Add(new TextBlock
        {
            Text = "Pan  L ◀ ▶ R", FontSize = 10, TextAlignment = TextAlignment.Center,
            Foreground = Brush.Parse("#A9C3E4")
        });
        var pan = new Slider { Minimum = -1, Maximum = 1, Value = 0 };
        var panValue = new TextBlock
        {
            Text = "C", FontSize = 10, Foreground = Brush.Parse("#CEE0F4"),
            TextAlignment = TextAlignment.Center
        };
        pan.ValueChanged += (_, _) =>
        {
            panValue.Text = Math.Abs(pan.Value) < .01 ? "C" :
                pan.Value < 0 ? "L " + Math.Abs(pan.Value).ToString("0.00") :
                "R " + pan.Value.ToString("0.00");
            if (!_updatingEffects)
                UpdateTrackMix(track, strip => strip with { Pan = pan.Value });
        };
        body.Children.Add(pan);
        body.Children.Add(panValue);
        var hint = new TextBlock
        {
            Text = "Select to automate", FontSize = 10,
            Foreground = Brush.Parse("#AFC5DF"), TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(hint);
        _audioChannelStrips[track] = (fader, pan, faderValue,
            panValue, hint, select);
        return new Border
        {
            Background = Brush.Parse("#253246"),
            BorderBrush = Brush.Parse("#546B89"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7),
            Child = body
        };
    }

    private Control BuildAudioMasterStrip()
    {
        var body = new StackPanel { Width = 118, Spacing = 9 };
        body.Children.Add(new TextBlock
        {
            Text = "MASTER", FontWeight = FontWeight.Bold,
            TextAlignment = TextAlignment.Center,
            Foreground = Brush.Parse("#D4E9FE")
        });
        body.Children.Add(WorkspaceMix.MasterSlider("Gain", -24, 12, "dB",
            s => s.GainDb, (s, v) => s with { GainDb = v }));
        body.Children.Add(WorkspaceMix.MasterSwitch("Limiter",
            s => s.LimiterEnabled,
            (s, v) => s with { LimiterEnabled = v }));
        body.Children.Add(new TextBlock
        {
            Text = "Post-master peak", FontSize = 10,
            Foreground = Brush.Parse("#B8CCE5")
        });
        body.Children.Add(MixerControls.MeterRow("L", out _audioWorkspacePeakLeft,
            out _audioMeterLeft));
        body.Children.Add(MixerControls.MeterRow("R", out _audioWorkspacePeakRight,
            out _audioMeterRight));
        return new Border
        {
            Background = Brush.Parse("#263D55"),
            BorderBrush = Brush.Parse("#819FC5"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7),
            Child = body
        };
    }

    private Control BuildAudioAnalysisPanel()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("44,*") };
        root.Children.Add(new Border
        {
            Background = Brush.Parse("#202A39"),
            Child = new TextBlock
            {
                Text = "LIVE ANALYSIS & AUTOMATION", Margin = new Thickness(12, 13),
                FontWeight = FontWeight.SemiBold, FontSize = 11,
                Foreground = Brush.Parse("#ECF4FF")
            }
        });
        var body = new StackPanel { Spacing = 11, Margin = new Thickness(11) };
        body.Children.Add(SectionTitle("MUSIC BEATS & RHYTHM"));
        var beatTool = new Button
        {
            Content = "Analyse music / edit to beats…",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        beatTool.Click += BeatEditor_Click;
        body.Children.Add(beatTool);
        body.Children.Add(new TextBlock
        {
            Text = "Detect beats, estimated downbeats and tempo changes. " +
                "Show timeline guides, snap to rhythm and cut video montages.",
            Foreground = Brush.Parse("#AFC1D8"),
            TextWrapping = TextWrapping.Wrap, FontSize = 10
        });
        body.Children.Add(SectionTitle("24-BAND FRONT-PAIR AUDIO SPECTRUM"));
        _audioSpectrum = new AudioSpectrumView();
        body.Children.Add(_audioSpectrum);
        body.Children.Add(SectionTitle("POST-MASTER LOUDNESS"));
        _audioMomentary = new TextBlock
        {
            Text = "Momentary (400 ms)  —", Foreground = Brush.Parse("#E3EEFC")
        };
        _audioShort = new TextBlock
        {
            Text = "Short-term (3 s)  —", Foreground = Brush.Parse("#E3EEFC")
        };
        _audioIntegrated = new TextBlock
        {
            Text = "Integrated (this play)  —", Foreground = Brush.Parse("#E3EEFC")
        };
        body.Children.Add(_audioMomentary);
        body.Children.Add(_audioShort);
        body.Children.Add(_audioIntegrated);
        _audioRange = new TextBlock { Text = "Loudness range  —", Foreground = Brush.Parse("#E3EEFC") };
        _audioPeakHold = new TextBlock { Text = "Sample peak hold  —", Foreground = Brush.Parse("#E3EEFC") };
        body.Children.Add(_audioRange);
        body.Children.Add(_audioPeakHold);
        _audioTruePeak = new TextBlock { Text = "True peak estimate (4×)  —", Foreground = Brush.Parse("#E3EEFC") };
        body.Children.Add(_audioTruePeak);
        _surroundMeter = new TextBlock { Text = "5.1 channel peaks  —", TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#E3EEFC") };
        body.Children.Add(_surroundMeter);
        body.Children.Add(new TextBlock
        {
            Text = "K-weighted, gated LUFS from actual output PCM. " +
                "For final loudness compliance, analyse the exported file.",
            Foreground = Brush.Parse("#AFC1D8"),
            TextWrapping = TextWrapping.Wrap, FontSize = 10
        });

        body.Children.Add(SectionTitle("TRACK AUTOMATION"));
        _audioAutomationTitle = new TextBlock
        {
            Text = "A1 • dialogue", Foreground = Brush.Parse("#D9E9FC"),
            FontWeight = FontWeight.SemiBold
        };
        body.Children.Add(_audioAutomationTitle);
        _audioAutomationModePicker = new ComboBox
        {
            ItemsSource = new[] { "Gain · dB", "Pan · L/R" },
            SelectedIndex = 0
        };
        _audioAutomationModePicker.SelectionChanged += (_, _) =>
        {
            if (_audioAutomationModePicker.SelectedIndex < 0) return;
            _automationMode = _audioAutomationModePicker.SelectedIndex;
            SyncAudioWorkspaceControls();
        };
        body.Children.Add(_audioAutomationModePicker);
        _audioAutomationCurve = new AudioAutomationCurveView();
        _audioAutomationCurve.PointMoved += MoveAutomationPoint;
        body.Children.Add(_audioAutomationCurve);

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5
        };
        _audioKeyPrev = new Button { Content = "◀", Padding = new Thickness(7, 5) };
        _audioKeyNext = new Button { Content = "▶", Padding = new Thickness(7, 5) };
        _audioKeyAdd = new Button { Content = "+ Key", Padding = new Thickness(7, 5) };
        _audioKeyDelete = new Button { Content = "− Key", Padding = new Thickness(7, 5) };
        _audioKeyPrev.Click += (_, _) => JumpAudioKey(-1);
        _audioKeyNext.Click += (_, _) => JumpAudioKey(1);
        _audioKeyAdd.Click += (_, _) => AddAudioKey();
        _audioKeyDelete.Click += (_, _) => DeleteAudioKey();
        controls.Children.Add(_audioKeyPrev);
        controls.Children.Add(_audioKeyNext);
        controls.Children.Add(_audioKeyAdd);
        controls.Children.Add(_audioKeyDelete);
        body.Children.Add(controls);
        body.Children.Add(new TextBlock
        {
            Text = "Automation uses absolute sequence time. Add at the " +
                "playhead, then drag a curve point in time or value.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 10, Foreground = Brush.Parse("#B0C4DE")
        });

        body.Children.Add(SectionTitle("DIALOGUE → MUSIC DUCKING"));
        var musicTrack = _project.FirstAudioTrack;
        body.Children.Add(WorkspaceMix.TrackSwitch(musicTrack, "Duck against another audio track",
            s => s.DuckingEnabled, (s, enabled) => s with
            {
                DuckingEnabled = enabled
            }));
        body.Children.Add(WorkspaceMix.TrackSlider(musicTrack, "Threshold", -60, -6, "dB",
            s => s.DuckThresholdDb, (s, v) => s with { DuckThresholdDb = v }));
        body.Children.Add(WorkspaceMix.TrackSlider(musicTrack, "Ratio", 1, 20, ":1",
            s => s.DuckRatio, (s, v) => s with { DuckRatio = v }));
        body.Children.Add(WorkspaceMix.TrackSlider(musicTrack, "Attack", 1, 1000, "ms",
            s => s.DuckAttackMs, (s, v) => s with { DuckAttackMs = v }));
        body.Children.Add(WorkspaceMix.TrackSlider(musicTrack, "Release", 20, 3000, "ms",
            s => s.DuckReleaseMs, (s, v) => s with { DuckReleaseMs = v }));
        body.Children.Add(new TextBlock
        {
            Text = "Sidechain compressor on this audio lane, keyed from another audible audio lane. " +
                "Reduction varies with dialogue level; the ratio is " +
                "not a fixed attenuation in dB.",
            TextWrapping = TextWrapping.Wrap, FontSize = 10,
            Foreground = Brush.Parse("#ADC2D9")
        });

        body.Children.Add(SectionTitle("MASTER LOUDNESS NORMALIZATION"));
        body.Children.Add(WorkspaceMix.MasterSwitch("Enable EBU R128 normalization",
            s => s.LoudnessNormalizeEnabled, (s, enabled) => s with
            {
                LoudnessNormalizeEnabled = enabled
            }));
        body.Children.Add(WorkspaceMix.MasterSlider("Target", -30, -8, "LUFS",
            s => s.TargetLufs, (s, v) => s with { TargetLufs = v }));
        body.Children.Add(WorkspaceMix.MasterSlider("True peak", -9, -.1, "dBTP",
            s => s.TruePeakDb, (s, v) => s with { TruePeakDb = v }));
        body.Children.Add(new TextBlock
        {
            Text = "The same one-pass loudnorm filter is used in preview " +
                "and export. Preview operates in short windows; the full " +
                "export measures the complete sequence.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B0C4DE"), FontSize = 10
        });

        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        return PanelFrame("audio-analysis", root);
    }

    private IReadOnlyList<AudioAutomationPoint>? CurrentAutomation() =>
        _automationMode == 0 ?
            _project.AudioTracks[_selectedAudioTrack].GainAutomation :
            _project.AudioTracks[_selectedAudioTrack].PanAutomation;

    private void AddAudioKey()
    {
        if (_project.LockedTracks[_selectedAudioTrack]) return;
        var time = Math.Round(_project.PlayheadSeconds * _project.FrameRate) /
            _project.FrameRate;
        var strip = _project.AudioTracks[_selectedAudioTrack];
        var old = CurrentAutomation();
        if (old is { Count: >= AudioAutomation.MaxPoints }) return;
        var value = AudioAutomation.At(old, time,
            _automationMode == 0 ? strip.GainDb : strip.Pan);
        if (old?.Any(key => Math.Abs(key.Time - time) <=
            AudioAutomation.Tolerance) == true) return;
        UpdateTrackMix(_selectedAudioTrack, s => _automationMode == 0
            ? s with { GainAutomation = AudioAutomation.Put(old, time, value) }
            : s with { PanAutomation = AudioAutomation.Put(old, time, value) });
        SyncAudioWorkspaceControls();
    }

    private void DeleteAudioKey()
    {
        if (_project.LockedTracks[_selectedAudioTrack]) return;
        var keys = CurrentAutomation();
        if (keys is not { Count: > 0 }) return;
        var time = _project.PlayheadSeconds;
        var nearest = keys.MinBy(k => Math.Abs(k.Time - time));
        if (nearest is null || Math.Abs(nearest.Time - time) > .25)
        {
            SetStatus("Move the playhead within 0.25 seconds of a " +
                "track-automation point to remove it.");
            return;
        }
        UpdateTrackMix(_selectedAudioTrack, s => _automationMode == 0
            ? s with { GainAutomation = AudioAutomation.Remove(
                s.GainAutomation, nearest.Time) }
            : s with { PanAutomation = AudioAutomation.Remove(
                s.PanAutomation, nearest.Time) });
        SyncAudioWorkspaceControls();
    }

    private void JumpAudioKey(int direction)
    {
        var keys = CurrentAutomation();
        if (keys is not { Count: > 0 }) return;
        var time = _project.PlayheadSeconds;
        var target = direction < 0
            ? keys.Where(k => k.Time < time - .01)
                .OrderByDescending(k => k.Time).FirstOrDefault()
            : keys.Where(k => k.Time > time + .01)
                .OrderBy(k => k.Time).FirstOrDefault();
        if (target is not null) SeekTo(target.Time);
    }

    private void MoveAutomationPoint(int index, double time, double value)
    {
        if (_project.LockedTracks[_selectedAudioTrack]) return;
        UpdateTrackMix(_selectedAudioTrack, strip =>
        {
            var current = (_automationMode == 0
                ? strip.GainAutomation : strip.PanAutomation)?.ToArray();
            if (current is null || index < 0 || index >= current.Length)
                return strip;
            current[index] = new AudioAutomationPoint(time, value);
            if (!AudioAutomation.Valid(current,
                _automationMode == 0 ? -60 : -1,
                _automationMode == 0 ? 12 : 1))
                return strip;
            return _automationMode == 0
                ? strip with { GainAutomation = current }
                : strip with { PanAutomation = current };
        });
    }

    private void SyncAudioWorkspaceControls()
    {
        if (_audioAutomationCurve is null) return;
        var previously = _updatingEffects;
        _updatingEffects = true;
        try
        {
            _selectedAudioTrack = Math.Clamp(_selectedAudioTrack, 0,
                _project.Tracks.Count - 1);
            for (var i = 0; i < _project.Tracks.Count; i++)
            {
                if (!_audioChannelStrips.TryGetValue(i, out var controls))
                    continue;
                var strip = _project.AudioTracks[i];
                controls.Fader.Value = strip.GainDb;
                controls.Pan.Value = strip.Pan;
                controls.Fader.IsEnabled = !_project.LockedTracks[i];
                controls.Pan.IsEnabled = !_project.LockedTracks[i];
                controls.GainValue.Text = strip.GainDb.ToString("0.0") + " dB";
                controls.PanValue.Text = Math.Abs(strip.Pan) < .01 ? "C" :
                    strip.Pan < 0 ? "L " + (-strip.Pan).ToString("0.00") :
                    "R " + strip.Pan.ToString("0.00");
                controls.Select.Background = i == _selectedAudioTrack
                    ? Brush.Parse("#4167A2") : Brush.Parse("#2C384B");
                controls.MeterHint.Text = i == _selectedAudioTrack
                    ? "EDITING" : "Select to automate";
            }
            var selected = _project.AudioTracks[_selectedAudioTrack];
            var locked = _project.LockedTracks[_selectedAudioTrack];
            if (_audioAutomationTitle is not null)
                _audioAutomationTitle.Text =
                    AudioChannelName(_selectedAudioTrack) +
                    (locked ? " · LOCKED" : "");
            _audioAutomationCurve.IsEnabled = !locked;
            _audioAutomationCurve.SetCurve(CurrentAutomation(),
                Math.Max(10, _project.ActiveSequence.DurationSeconds),
                _automationMode == 0 ? -60 : -1,
                _automationMode == 0 ? 12 : 1,
                _automationMode == 0 ? selected.GainDb : selected.Pan,
                _project.FrameRate);
            if (_audioKeyAdd is not null)
                _audioKeyAdd.IsEnabled = !locked &&
                    (CurrentAutomation()?.Count ?? 0) < AudioAutomation.MaxPoints;
            if (_audioKeyDelete is not null)
                _audioKeyDelete.IsEnabled = !locked;
            if (_audioKeyPrev is not null)
                _audioKeyPrev.IsEnabled = (CurrentAutomation()?.Count ?? 0) > 0;
            if (_audioKeyNext is not null)
                _audioKeyNext.IsEnabled = (CurrentAutomation()?.Count ?? 0) > 0;
        }
        finally { _updatingEffects = previously; }
    }

    private void UpdateAudioWorkspaceTelemetry(
        int generation, AudioMonitorSnapshot snapshot)
    {
        if (_closing || !_playingRequested ||
            !_audioWorkspaceVisible || generation != _activePlaybackGeneration)
            return;

        if (snapshot.SurroundPeaks is { Length: 6 } peaks)
        {
            if (_surroundMeter is not null)
                _surroundMeter.Text = string.Join("  ", new[] { "FL", "FR", "FC", "LFE", "BL", "BR" }
                    .Select((name, i) => name + ": " + (peaks[i] > 0 ? (20 * Math.Log10(peaks[i])).ToString("0.0") : "−∞"))) + " dBFS";
        }
        _audioSpectrum?.Update(snapshot.Spectrum);
        if (_audioMomentary is not null)
            _audioMomentary.Text = $"Momentary (400 ms)  {snapshot.MomentaryLufs:0.0} LUFS";
        if (_audioShort is not null)
            _audioShort.Text = $"Short-term (3 s)  {snapshot.ShortTermLufs:0.0} LUFS";
        if (_audioIntegrated is not null)
            _audioIntegrated.Text = $"Integrated (this play)  {snapshot.IntegratedLufs:0.0} LUFS";
        if (_audioRange is not null)
            _audioRange.Text = snapshot.LoudnessRangeLu is double range
                ? $"Loudness range  {range:0.0} LU" : "Loudness range  —";
        if (_audioPeakHold is not null)
            _audioPeakHold.Text = snapshot.SessionPeak > 0
                ? $"Sample peak hold  {20 * Math.Log10(snapshot.SessionPeak):0.0} dBFS" : "Sample peak hold  −∞ dBFS";
        if (_audioTruePeak is not null)
            _audioTruePeak.Text = snapshot.TruePeakEstimate > 0
                ? $"True peak estimate (4×)  {20 * Math.Log10(snapshot.TruePeakEstimate):0.0} dBTP"
                : "True peak estimate (4×)  −∞ dBTP";
        var l = snapshot.LeftPeak <= 0 ? -60 : 20 * Math.Log10(snapshot.LeftPeak);
        var r = snapshot.RightPeak <= 0 ? -60 : 20 * Math.Log10(snapshot.RightPeak);
        if (_audioWorkspacePeakLeft is not null)
            _audioWorkspacePeakLeft.Value = 60 + Math.Max(-60, l);
        if (_audioWorkspacePeakRight is not null)
            _audioWorkspacePeakRight.Value = 60 + Math.Max(-60, r);
        if (_audioMeterLeft is not null)
            _audioMeterLeft.Text = l <= -60 ? "−∞" : l.ToString("0.0") + " dBFS";
        if (_audioMeterRight is not null)
            _audioMeterRight.Text = r <= -60 ? "−∞" : r.ToString("0.0") + " dBFS";
    }

    private void ResetAudioWorkspaceTelemetry()
    {
        _audioSpectrum?.Reset();
        if (_surroundMeter is not null) _surroundMeter.Text = "5.1 channel peaks  —";
        if (_audioMomentary is not null)
            _audioMomentary.Text = "Momentary (400 ms)  —";
        if (_audioShort is not null)
            _audioShort.Text = "Short-term (3 s)  —";
        if (_audioIntegrated is not null)
            _audioIntegrated.Text = "Integrated (this play)  —";
        if (_audioRange is not null) _audioRange.Text = "Loudness range  —";
        if (_audioPeakHold is not null) _audioPeakHold.Text = "Sample peak hold  —";
        if (_audioTruePeak is not null) _audioTruePeak.Text = "True peak estimate (4×)  —";
        if (_audioWorkspacePeakLeft is not null) _audioWorkspacePeakLeft.Value = 0;
        if (_audioWorkspacePeakRight is not null) _audioWorkspacePeakRight.Value = 0;
        if (_audioMeterLeft is not null) _audioMeterLeft.Text = "−∞ dBFS";
        if (_audioMeterRight is not null) _audioMeterRight.Text = "−∞ dBFS";
    }
}
