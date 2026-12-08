using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Inspector;

/// <summary>
/// The inspector's PROFESSIONAL AUDIO MIXER: a strip per track (mute, solo,
/// gain, balance, EQ, compressor, noise reduction, and ducking on audio
/// tracks) and the master bus with its output meters. It edits the
/// sequence's mix rather than the selected clip, so it is always shown, and
/// it is rebuilt with the inspector whenever tracks change.
/// </summary>
internal sealed class AudioMixerPanel : UserControl
{
    private readonly MixerControls _controls;
    private readonly ProgressBar _leftMeter, _rightMeter;
    private readonly TextBlock _leftPeak, _rightPeak;

    public AudioMixerPanel(IClipEditHost host)
    {
        _controls = new MixerControls(host);
        var project = host.Project;
        var body = new StackPanel { Spacing = 9 };
        body.Children.Add(InspectorUi.SectionTitle("PROFESSIONAL AUDIO MIXER"));
        body.Children.Add(new TextBlock
        {
            Text = "Mute / solo tracks in the timeline (M / S) or here. " +
                "EQ, denoise and compression process each track after its clips are mixed.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 10, Foreground = Brush.Parse("#92A0B5")
        });
        for (var track = 0; track < project.Tracks.Count; track++)
        {
            body.Children.Add(new Expander
            {
                Header = project.Tracks[track].Name,
                Content = TrackStrip(track, project.Tracks[track].Kind),
                IsExpanded = track == project.Tracks.Count - 1
            });
        }

        foreach (var destination in Enum.GetValues<MixerDestination>().Where(d => d != MixerDestination.Master))
            body.Children.Add(new Expander { Header = destination + " • Submix", Content = _controls.BusPanel(destination) });

        body.Children.Add(new Expander { Header = "User-defined buses", Content = _controls.CustomBusPanel() });

        var master = new StackPanel { Spacing = 9, Margin = new Thickness(6, 8) };
        master.Children.Add(_controls.MasterSlider("Master gain", -24, 12, "dB",
            s => s.GainDb, (s, v) => s with { GainDb = v }));
        master.Children.Add(_controls.MasterSwitch("Enable peak limiter",
            s => s.LimiterEnabled, (s, v) => s with { LimiterEnabled = v }));
        master.Children.Add(_controls.MasterSlider("Limiter ceiling", -12, 0, "dBFS",
            s => s.LimiterCeilingDb, (s, v) => s with { LimiterCeilingDb = v }));
        master.Children.Add(_controls.MasterSwitch("Loudness normalize (EBU R128)",
            s => s.LoudnessNormalizeEnabled,
            (s, v) => s with { LoudnessNormalizeEnabled = v }));
        master.Children.Add(_controls.MasterSlider("Loudness target", -30, -8, "LUFS",
            s => s.TargetLufs, (s, v) => s with { TargetLufs = v }));
        master.Children.Add(_controls.MasterSlider("Loudness true peak", -9, -.1, "dBTP",
            s => s.TruePeakDb, (s, v) => s with { TruePeakDb = v }));
        master.Children.Add(new TextBlock
        {
            Text = "OUTPUT PEAKS • post-limiter stereo (dBFS)",
            FontSize = 10, Foreground = Brush.Parse("#92A0B5")
        });
        master.Children.Add(MixerControls.MeterRow("L", out _leftMeter, out _leftPeak));
        master.Children.Add(MixerControls.MeterRow("R", out _rightMeter, out _rightPeak));
        body.Children.Add(new Expander
        {
            Header = "MASTER • Stereo output", Content = master, IsExpanded = true
        });
        Content = body;
    }

    private Control TrackStrip(int track, TimelineTrackKind kind)
    {
        var content = new StackPanel { Spacing = 7, Margin = new Thickness(6, 8) };
        var toggles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 15 };
        toggles.Children.Add(_controls.TrackSwitch(track, "Mute", s => s.Mute,
            (s, v) => s with { Mute = v }));
        toggles.Children.Add(_controls.TrackSwitch(track, "Solo", s => s.Solo,
            (s, v) => s with { Solo = v }));
        content.Children.Add(toggles);
        content.Children.Add(InspectorUi.SectionTitle("ROUTING & SENDS"));
        content.Children.Add(_controls.RoutingPanel(track));
        content.Children.Add(_controls.TrackSlider(track, "Track gain", -60, 12, "dB",
            s => s.GainDb, (s, v) => s with { GainDb = v }));
        content.Children.Add(_controls.TrackSlider(track, "Stereo balance", -1, 1, "",
            s => s.Pan, (s, v) => s with { Pan = v }));
        content.Children.Add(new TextBlock
        {
            Text = "3-BAND EQUALIZER",
            FontWeight = FontWeight.SemiBold, FontSize = 10,
            Foreground = Brush.Parse("#92A0B5")
        });
        content.Children.Add(_controls.TrackSlider(track, "Low • 120 Hz", -15, 15, "dB",
            s => s.EqLowDb, (s, v) => s with { EqLowDb = v }));
        content.Children.Add(_controls.TrackSlider(track, "Mid • 1 kHz", -15, 15, "dB",
            s => s.EqMidDb, (s, v) => s with { EqMidDb = v }));
        content.Children.Add(_controls.TrackSlider(track, "High • 6 kHz", -15, 15, "dB",
            s => s.EqHighDb, (s, v) => s with { EqHighDb = v }));
        content.Children.Add(_controls.TrackSwitch(track, "Enable compressor",
            s => s.CompressorEnabled, (s, v) => s with { CompressorEnabled = v }));
        content.Children.Add(_controls.TrackSlider(track, "Threshold", -48, 0, "dB",
            s => s.CompressorThresholdDb,
            (s, v) => s with { CompressorThresholdDb = v }));
        content.Children.Add(_controls.TrackSlider(track, "Ratio", 1, 10, ":1",
            s => s.CompressorRatio, (s, v) => s with { CompressorRatio = v }));
        content.Children.Add(_controls.TrackSwitch(track, "Enable noise reduction",
            s => s.NoiseReductionEnabled,
            (s, v) => s with { NoiseReductionEnabled = v }));
        content.Children.Add(_controls.TrackSlider(track, "Noise reduction", 0, 30, "dB",
            s => s.NoiseReductionDb, (s, v) => s with { NoiseReductionDb = v }));
        if (kind == TimelineTrackKind.Audio)
        {
            content.Children.Add(InspectorUi.SectionTitle("DUCK FROM ANOTHER AUDIO TRACK"));
            content.Children.Add(_controls.TrackSwitch(track, "Enable sidechain ducking",
                s => s.DuckingEnabled,
                (s, v) => s with { DuckingEnabled = v }));
            content.Children.Add(_controls.TrackSlider(track, "Ducking threshold",
                -60, -6, "dB", s => s.DuckThresholdDb,
                (s, v) => s with { DuckThresholdDb = v }));
            content.Children.Add(_controls.TrackSlider(track, "Ducking ratio",
                1, 20, ":1", s => s.DuckRatio,
                (s, v) => s with { DuckRatio = v }));
        }
        return content;
    }

    /// <summary>Copy the sequence's mix into the strips. Call while the host is syncing.</summary>
    public void Sync() => _controls.Sync();
    internal void ShowBusPeaks(IReadOnlyList<CrypticVideo.Services.BusPeak>? peaks) => _controls.ShowBusPeaks(peaks);

    /// <summary>Show post-limiter peaks (linear, 0–1) from playback.</summary>
    public void ShowPeaks(double left, double right)
    {
        _leftMeter.Value = 60 + MeterDb(left);
        _rightMeter.Value = 60 + MeterDb(right);
        _leftPeak.Text = left <= 0 ? "−∞ dBFS" : $"{MeterDb(left):0.0} dBFS";
        _rightPeak.Text = right <= 0 ? "−∞ dBFS" : $"{MeterDb(right):0.0} dBFS";
    }

    public void ResetMeters()
    {
        _leftMeter.Value = 0;
        _rightMeter.Value = 0;
        _leftPeak.Text = "−∞ dBFS";
        _rightPeak.Text = "−∞ dBFS";
    }

    private static double MeterDb(double peak) =>
        peak <= 0 ? -60 : Math.Max(-60, 20 * Math.Log10(peak));
}
