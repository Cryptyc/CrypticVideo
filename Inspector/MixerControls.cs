using System.Globalization;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Inspector;

/// <summary>
/// Builds switches and sliders bound to a track's mixer strip or the master
/// bus, and keeps them in step with the project. The inspector's mixer and
/// the audio workspace each use their own instance, rebuilt with their
/// panels when tracks change. Changes go through the host so every console
/// and the timeline show the same mix.
/// </summary>
internal sealed class MixerControls
{
    private readonly IClipEditHost _host;
    private readonly List<Action> _sync = new();

    public MixerControls(IClipEditHost host) => _host = host;

    /// <summary>Copy the mix into every control built here. Call while the host is syncing.</summary>
    public void Sync()
    {
        foreach (var sync in _sync) sync();
    }

    // Undo can shrink the track list before the panels are rebuilt for it:
    // a strip for a track that has gone is left alone until then.
    private AudioTrackSettings? Track(int track) =>
        track < _host.Project.AudioTracks.Length ? _host.Project.AudioTracks[track] : null;

    public CheckBox TrackSwitch(int track, string label,
        Func<AudioTrackSettings, bool> read,
        Func<AudioTrackSettings, bool, AudioTrackSettings> write)
    {
        var toggle = new CheckBox { Content = label, FontSize = 11 };
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_host.IsSyncing) return;
            _host.ChangeTrackMix(track, s => write(s, toggle.IsChecked == true));
        };
        _sync.Add(() =>
        {
            if (Track(track) is { } settings) toggle.IsChecked = read(settings);
        });
        return toggle;
    }

    public CheckBox MasterSwitch(string label,
        Func<MasterAudioSettings, bool> read,
        Func<MasterAudioSettings, bool, MasterAudioSettings> write)
    {
        var toggle = new CheckBox { Content = label, FontSize = 11 };
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (_host.IsSyncing) return;
            _host.ChangeMasterMix(s => write(s, toggle.IsChecked == true));
        };
        _sync.Add(() => toggle.IsChecked = read(_host.Project.MasterAudio));
        return toggle;
    }

    public Control TrackSlider(int track, string label,
        double min, double max, string unit,
        Func<AudioTrackSettings, double> read,
        Func<AudioTrackSettings, double, AudioTrackSettings> write) =>
        Slider(label, min, max, unit,
            () => Track(track) is { } settings ? read(settings) : null,
            value => _host.ChangeTrackMix(track, s => write(s, value)));

    public Control MasterSlider(string label,
        double min, double max, string unit,
        Func<MasterAudioSettings, double> read,
        Func<MasterAudioSettings, double, MasterAudioSettings> write) =>
        Slider(label, min, max, unit,
            () => read(_host.Project.MasterAudio),
            value => _host.ChangeMasterMix(s => write(s, value)));

    private Control Slider(string label, double min, double max,
        string unit, Func<double?> read, Action<double> write)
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
        string Format() => slider.Value.ToString("0.##", CultureInfo.CurrentCulture) +
            (unit.Length == 0 ? "" : " " + unit);
        slider.ValueChanged += (_, _) =>
        {
            valueText.Text = Format();
            if (!_host.IsSyncing) write(slider.Value);
        };
        _sync.Add(() =>
        {
            if (read() is not { } value) return;
            slider.Value = value;
            valueText.Text = Format();
        });
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(valueText, 2);
        grid.Children.Add(caption);
        grid.Children.Add(slider);
        grid.Children.Add(valueText);
        return grid;
    }

    /// <summary>A labelled peak meter row: channel name, bar (0–60 dB) and peak readout.</summary>
    public static Control MeterRow(string channel, out ProgressBar meter, out TextBlock peak)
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
}
