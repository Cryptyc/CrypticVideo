using Avalonia;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CrypticVideo.Models;

namespace CrypticVideo;

public partial class MainWindow
{
    private readonly List<Action> _audioMixerSync = new();
    private CancellationTokenSource? _mixerRefreshCancellation;
    private ProgressBar? _audioLeftMeter, _audioRightMeter;
    private TextBlock? _audioLeftPeak, _audioRightPeak;

    private Control BuildAudioMixerPanel()
    {
        var body = new StackPanel { Spacing = 9 };
        body.Children.Add(SectionTitle("PROFESSIONAL AUDIO MIXER"));
        body.Children.Add(new TextBlock
        {
            Text = "Mute / solo tracks in the timeline (M / S) or here. " +
                "EQ, denoise and compression process each track after its clips are mixed.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 10, Foreground = Brush.Parse("#92A0B5")
        });
        for (var i = 0; i < _project.Tracks.Count; i++)
        {
            var track = i;
            var content = new StackPanel { Spacing = 7, Margin = new Thickness(6, 8) };
            var toggles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 15 };
            toggles.Children.Add(TrackSwitch(track, "Mute", s => s.Mute,
                (s, v) => s with { Mute = v }));
            toggles.Children.Add(TrackSwitch(track, "Solo", s => s.Solo,
                (s, v) => s with { Solo = v }));
            content.Children.Add(toggles);
            content.Children.Add(TrackSlider(track, "Track gain", -60, 12, "dB",
                s => s.GainDb, (s, v) => s with { GainDb = v }));
            content.Children.Add(TrackSlider(track, "Stereo balance", -1, 1, "",
                s => s.Pan, (s, v) => s with { Pan = v }));
            content.Children.Add(new TextBlock
            {
                Text = "3-BAND EQUALIZER",
                FontWeight = FontWeight.SemiBold, FontSize = 10,
                Foreground = Brush.Parse("#92A0B5")
            });
            content.Children.Add(TrackSlider(track, "Low • 120 Hz", -15, 15, "dB",
                s => s.EqLowDb, (s, v) => s with { EqLowDb = v }));
            content.Children.Add(TrackSlider(track, "Mid • 1 kHz", -15, 15, "dB",
                s => s.EqMidDb, (s, v) => s with { EqMidDb = v }));
            content.Children.Add(TrackSlider(track, "High • 6 kHz", -15, 15, "dB",
                s => s.EqHighDb, (s, v) => s with { EqHighDb = v }));
            content.Children.Add(TrackSwitch(track, "Enable compressor",
                s => s.CompressorEnabled, (s, v) => s with { CompressorEnabled = v }));
            content.Children.Add(TrackSlider(track, "Threshold", -48, 0, "dB",
                s => s.CompressorThresholdDb,
                (s, v) => s with { CompressorThresholdDb = v }));
            content.Children.Add(TrackSlider(track, "Ratio", 1, 10, ":1",
                s => s.CompressorRatio, (s, v) => s with { CompressorRatio = v }));
            content.Children.Add(TrackSwitch(track, "Enable noise reduction",
                s => s.NoiseReductionEnabled,
                (s, v) => s with { NoiseReductionEnabled = v }));
            content.Children.Add(TrackSlider(track, "Noise reduction", 0, 30, "dB",
                s => s.NoiseReductionDb, (s, v) => s with { NoiseReductionDb = v }));
            if (_project.Tracks[track].Kind == TimelineTrackKind.Audio)
            {
                content.Children.Add(SectionTitle("DUCK FROM ANOTHER AUDIO TRACK"));
                content.Children.Add(TrackSwitch(track, "Enable sidechain ducking",
                    s => s.DuckingEnabled,
                    (s, v) => s with { DuckingEnabled = v }));
                content.Children.Add(TrackSlider(track, "Ducking threshold",
                    -60, -6, "dB", s => s.DuckThresholdDb,
                    (s, v) => s with { DuckThresholdDb = v }));
                content.Children.Add(TrackSlider(track, "Ducking ratio",
                    1, 20, ":1", s => s.DuckRatio,
                    (s, v) => s with { DuckRatio = v }));
            }
            body.Children.Add(new Expander
            {
                Header = _project.Tracks[i].Name, Content = content,
                IsExpanded = i == _project.Tracks.Count - 1
            });
        }

        var master = new StackPanel { Spacing = 9, Margin = new Thickness(6, 8) };
        master.Children.Add(MasterSlider("Master gain", -24, 12, "dB",
            s => s.GainDb, (s, v) => s with { GainDb = v }));
        master.Children.Add(MasterSwitch("Enable peak limiter",
            s => s.LimiterEnabled, (s, v) => s with { LimiterEnabled = v }));
        master.Children.Add(MasterSlider("Limiter ceiling", -12, 0, "dBFS",
            s => s.LimiterCeilingDb, (s, v) => s with { LimiterCeilingDb = v }));
        master.Children.Add(MasterSwitch("Loudness normalize (EBU R128)",
            s => s.LoudnessNormalizeEnabled,
            (s, v) => s with { LoudnessNormalizeEnabled = v }));
        master.Children.Add(MasterSlider("Loudness target", -30, -8, "LUFS",
            s => s.TargetLufs, (s, v) => s with { TargetLufs = v }));
        master.Children.Add(MasterSlider("Loudness true peak", -9, -.1, "dBTP",
            s => s.TruePeakDb, (s, v) => s with { TruePeakDb = v }));
        master.Children.Add(new TextBlock
        {
            Text = "OUTPUT PEAKS • post-limiter stereo (dBFS)",
            FontSize = 10, Foreground = Brush.Parse("#92A0B5")
        });
        master.Children.Add(MeterRow("L", out _audioLeftMeter, out _audioLeftPeak));
        master.Children.Add(MeterRow("R", out _audioRightMeter, out _audioRightPeak));
        body.Children.Add(new Expander
        {
            Header = "MASTER • Stereo output", Content = master, IsExpanded = true
        });
        return body;
    }

    private static Control MeterRow(string channel, out ProgressBar meter, out TextBlock peak)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("14,*,70"),
            ColumnSpacing = 6
        };
        var name = new TextBlock
        {
            Text = channel, FontSize = 11, VerticalAlignment = VerticalAlignment.Center
        };
        meter = new ProgressBar
        {
            Minimum = 0, Maximum = 60, Value = 0, Height = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        peak = new TextBlock
        {
            Text = "−∞ dBFS", FontSize = 10,
            Foreground = Brush.Parse("#B4DCCB"),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(meter, 1);
        Grid.SetColumn(peak, 2);
        row.Children.Add(name);
        row.Children.Add(meter);
        row.Children.Add(peak);
        return row;
    }

    private CheckBox TrackSwitch(int track, string label,
        Func<AudioTrackSettings, bool> read,
        Func<AudioTrackSettings, bool, AudioTrackSettings> write)
    {
        var toggle = new CheckBox { Content = label, FontSize = 11 };
        void Changed()
        {
            if (_updatingEffects) return;
            UpdateTrackMix(track, s => write(s, toggle.IsChecked == true));
        }
        toggle.IsCheckedChanged += (_, _) => Changed();
        _audioMixerSync.Add(() =>
        {
            if (track < _project.AudioTracks.Length)
                toggle.IsChecked = read(_project.AudioTracks[track]);
        });
        return toggle;
    }

    private CheckBox MasterSwitch(string label,
        Func<MasterAudioSettings, bool> read,
        Func<MasterAudioSettings, bool, MasterAudioSettings> write)
    {
        var toggle = new CheckBox { Content = label, FontSize = 11 };
        void Changed()
        {
            if (_updatingEffects) return;
            UpdateMasterMix(s => write(s, toggle.IsChecked == true));
        }
        toggle.IsCheckedChanged += (_, _) => Changed();
        _audioMixerSync.Add(() => toggle.IsChecked = read(_project.MasterAudio));
        return toggle;
    }

    private Control TrackSlider(int track, string label,
        double min, double max, string unit,
        Func<AudioTrackSettings, double> read,
        Func<AudioTrackSettings, double, AudioTrackSettings> write) =>
        MixerSlider(label, min, max, unit,
            () => read(_project.AudioTracks[track]),
            value => UpdateTrackMix(track, s => write(s, value)));

    private Control MasterSlider(string label,
        double min, double max, string unit,
        Func<MasterAudioSettings, double> read,
        Func<MasterAudioSettings, double, MasterAudioSettings> write) =>
        MixerSlider(label, min, max, unit,
            () => read(_project.MasterAudio),
            value => UpdateMasterMix(s => write(s, value)));

    private Control MixerSlider(string label, double min, double max,
        string unit, Func<double> read, Action<double> write)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("116,*,68"),
            ColumnSpacing = 6
        };
        var caption = new TextBlock
        {
            Text = label, FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = Math.Clamp(0, min, max),
            SmallChange = .5, LargeChange = 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        var valueText = new TextBlock
        {
            FontSize = 10, VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush.Parse("#B6C0D0")
        };
        slider.ValueChanged += (_, _) =>
        {
            valueText.Text = slider.Value.ToString("0.##", CultureInfo.CurrentCulture) +
                (unit.Length == 0 ? "" : " " + unit);
            if (!_updatingEffects) write(slider.Value);
        };
        _audioMixerSync.Add(() =>
        {
            slider.Value = read();
            valueText.Text = slider.Value.ToString("0.##", CultureInfo.CurrentCulture) +
                (unit.Length == 0 ? "" : " " + unit);
        });
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(valueText, 2);
        grid.Children.Add(caption);
        grid.Children.Add(slider);
        grid.Children.Add(valueText);
        return grid;
    }

    private void SyncAudioMixerControls()
    {
        foreach (var sync in _audioMixerSync) sync();
    }

    private void UpdateTrackMix(int track, Func<AudioTrackSettings, AudioTrackSettings> edit)
    {
        if (_updatingEffects || !_project.TrackExists(track)) return;
        var before = _project.AudioTracks[track];
        var after = edit(before);

        // Once a lane is automated, its knots replace the static gain/pan
        // at render time. A normal console fader movement should still be
        // audible: shift the existing envelope by the fader delta, while
        // preserving its shape, instead of changing an inaudible value.
        // Editing the automation itself supplies a NEW points collection,
        // so the shift only applies to genuine static-fader changes.
        if (after.GainDb != before.GainDb &&
            ReferenceEquals(after.GainAutomation, before.GainAutomation) &&
            before.GainAutomation is { Count: > 0 } gains)
        {
            var delta = after.GainDb - before.GainDb;
            after = after with
            {
                GainAutomation = gains.Select(p => p with
                {
                    Value = Math.Clamp(p.Value + delta, -60, 12)
                }).ToArray()
            };
        }
        if (after.Pan != before.Pan &&
            ReferenceEquals(after.PanAutomation, before.PanAutomation) &&
            before.PanAutomation is { Count: > 0 } pans)
        {
            var delta = after.Pan - before.Pan;
            after = after with
            {
                PanAutomation = pans.Select(p => p with
                {
                    Value = Math.Clamp(p.Value + delta, -1, 1)
                }).ToArray()
            };
        }
        if (after == before) return;
        BeginEffectEdit();
        if (after.DuckingEnabled && !before.DuckingEnabled)
        {
            // One sidechain target at a time. Keep the old dialogue/music
            // semantics, but allow any audio lane to become the target.
            for (var i = _project.FirstAudioTrack; i < _project.Tracks.Count; i++)
                if (i != track && _project.AudioTracks[i].DuckingEnabled)
                    _project.AudioTracks[i] =
                        _project.AudioTracks[i] with { DuckingEnabled = false };
        }
        _project.AudioTracks[track] = after;
        MarkDirty();
        Timeline.InvalidateVisual();
        SynchronizeMixerPanels();
        QueueMixerRefresh();
    }

    private void UpdateMasterMix(Func<MasterAudioSettings, MasterAudioSettings> edit)
    {
        if (_updatingEffects) return;
        var before = _project.MasterAudio;
        var after = edit(before);
        if (after == before) return;
        BeginEffectEdit();
        _project.MasterAudio = after;
        MarkDirty();
        SynchronizeMixerPanels();
        QueueMixerRefresh();
    }

    private void SynchronizeMixerPanels()
    {
        // The original inspector and new console edit identical immutable
        // records. Avoid value-changed feedback when synchronizing both.
        var previous = _updatingEffects;
        _updatingEffects = true;
        try
        {
            SyncAudioMixerControls();
            SyncAudioWorkspaceControls();
        }
        finally { _updatingEffects = previous; }
    }

    private void QueueMixerRefresh()
    {
        _mixerRefreshCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _mixerRefreshCancellation = cancellation;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(200, cancellation.Token);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closing || cancellation.IsCancellationRequested) return;
                    if (_playingRequested) PlayCurrentSegment();
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private static double MeterDb(double peak) =>
        peak <= 0 ? -60 : Math.Max(-60, 20 * Math.Log10(peak));

    private void UpdateAudioMeters(int generation, double left, double right)
    {
        if (_closing || !_playingRequested || generation != _activePlaybackGeneration) return;
        if (_audioLeftMeter is not null) _audioLeftMeter.Value = 60 + MeterDb(left);
        if (_audioRightMeter is not null) _audioRightMeter.Value = 60 + MeterDb(right);
        if (_audioLeftPeak is not null) _audioLeftPeak.Text =
            left <= 0 ? "−∞ dBFS" : $"{MeterDb(left):0.0} dBFS";
        if (_audioRightPeak is not null) _audioRightPeak.Text =
            right <= 0 ? "−∞ dBFS" : $"{MeterDb(right):0.0} dBFS";
    }

    private void ResetAudioMeters()
    {
        if (_audioLeftMeter is not null) _audioLeftMeter.Value = 0;
        if (_audioRightMeter is not null) _audioRightMeter.Value = 0;
        if (_audioLeftPeak is not null) _audioLeftPeak.Text = "−∞ dBFS";
        if (_audioRightPeak is not null) _audioRightPeak.Text = "−∞ dBFS";
    }
}
