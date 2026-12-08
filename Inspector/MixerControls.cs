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

    private TrackAudioRouting Route(int track) => Track(track)?.Routing ?? new();

    private void SetRoute(int track, Func<TrackAudioRouting, TrackAudioRouting> edit) =>
        _host.ChangeTrackMix(track, s => s with { Routing = edit(s.Routing ?? new()) });

    private Control Choice<T>(string label, Func<T[]> values, Func<T, string> display,
        Func<T> read, Action<T> write)
    {
        var box = new ComboBox { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Stretch };
        T[] current = Array.Empty<T>();
        string[] captions = Array.Empty<string>();
        bool syncing = false;
        box.SelectionChanged += (_, _) =>
        {
            if (syncing || _host.IsSyncing || box.SelectedIndex < 0 ||
                box.SelectedIndex >= current.Length) return;
            write(current[box.SelectedIndex]);
        };
        void SyncChoice()
        {
            syncing = true;
            try
            {
                var next = values();
                var names = next.Select(display).ToArray();
                if (!current.SequenceEqual(next) || !captions.SequenceEqual(names))
                {
                    current = next; captions = names;
                    box.ItemsSource = captions;
                }
                box.SelectedIndex = Array.IndexOf(current, read());
            }
            finally { syncing = false; }
        }
        _sync.Add(SyncChoice);
        SyncChoice();
        return new StackPanel
        {
            Spacing = 2,
            Children = { new TextBlock { Text = label, FontSize = 10 }, box }
        };
    }

    public Control RoutingPanel(int track, bool compact = false)
    {
        var panel = new StackPanel { Spacing = 5 };
        panel.Children.Add(Choice("Output", Enum.GetValues<MixerDestination>,
            d => d.ToString(), () => Route(track).Output,
            d => SetRoute(track, r => r with { Output = d })));
        panel.Children.Add(TrackSwitch(track, "Aux send", s => s.Routing?.SendEnabled == true,
            (s, v) => s with { Routing = (s.Routing ?? new()) with { SendEnabled = v } }));
        if (compact) return panel;
        panel.Children.Add(Choice("Send destination",
            () => Enum.GetValues<MixerDestination>().Where(d => d != MixerDestination.Master).ToArray(),
            d => d.ToString(), () => Route(track).Send,
            d => SetRoute(track, r => r with { Send = d })));
        panel.Children.Add(TrackSlider(track, "Send gain", -60, 12, "dB",
            s => s.Routing?.SendGainDb ?? -12,
            (s, v) => s with { Routing = (s.Routing ?? new()) with { SendGainDb = v } }));
        panel.Children.Add(TrackSwitch(track, "Pre-fader send", s => s.Routing?.PreFader == true,
            (s, v) => s with { Routing = (s.Routing ?? new()) with { PreFader = v } }));
        panel.Children.Add(Choice("Channel mapping", Enum.GetValues<MixerChannelMapping>,
            d => d.ToString(), () => Route(track).ChannelMapping,
            d => SetRoute(track, r => r with { ChannelMapping = d })));
        if (_host.Project.Tracks[track].Kind == TimelineTrackKind.Audio)
        {
            string[] DetectorIds()
            {
                var ids = _host.Project.Tracks.Where((t, i) => i != track &&
                    t.Kind == TimelineTrackKind.Audio).Select(t => t.Id).Prepend("").ToList();
                var selected = Route(track).DetectorTrackId;
                if (!ids.Contains(selected)) ids.Add(selected);
                return ids.ToArray();
            }
            string DetectorName(string id) => id.Length == 0 ? "Automatic (legacy)" :
                _host.Project.Tracks.FirstOrDefault(t => t.Id == id)?.Name ?? "Unavailable track";
            panel.Children.Add(Choice("Sidechain detector", DetectorIds, DetectorName,
                () => Route(track).DetectorTrackId,
                id => SetRoute(track, r => r with { DetectorTrackId = id })));
        }
        return panel;
    }

    public Control BusPanel(MixerDestination destination, bool compact = false)
    {
        var panel = new StackPanel { Spacing = 6 };
        MixerBusSettings Bus(MasterAudioSettings master) =>
            (master.Buses ?? new()).Get(destination);
        MasterAudioSettings Edit(MasterAudioSettings master,
            Func<MixerBusSettings, MixerBusSettings> change) => master with
        {
            Buses = (master.Buses ?? new()).Set(destination, change(Bus(master)))
        };
        panel.Children.Add(MasterSwitch("Mute bus", m => Bus(m).Mute,
            (m, v) => Edit(m, b => b with { Mute = v })));
        panel.Children.Add(MasterSlider("Bus gain", -60, 12, "dB", m => Bus(m).GainDb,
            (m, v) => Edit(m, b => b with { GainDb = v })));
        if (compact) return panel;
        panel.Children.Add(MasterSlider("Low EQ", -15, 15, "dB", m => Bus(m).EqLowDb,
            (m, v) => Edit(m, b => b with { EqLowDb = v })));
        panel.Children.Add(MasterSlider("Mid EQ", -15, 15, "dB", m => Bus(m).EqMidDb,
            (m, v) => Edit(m, b => b with { EqMidDb = v })));
        panel.Children.Add(MasterSlider("High EQ", -15, 15, "dB", m => Bus(m).EqHighDb,
            (m, v) => Edit(m, b => b with { EqHighDb = v })));
        panel.Children.Add(MasterSwitch("Compressor", m => Bus(m).CompressorEnabled,
            (m, v) => Edit(m, b => b with { CompressorEnabled = v })));
        panel.Children.Add(MasterSlider("Threshold", -48, 0, "dB", m => Bus(m).ThresholdDb,
            (m, v) => Edit(m, b => b with { ThresholdDb = v })));
        panel.Children.Add(MasterSlider("Ratio", 1, 10, ":1", m => Bus(m).Ratio,
            (m, v) => Edit(m, b => b with { Ratio = v })));
        var reset = new Button { Content = "Reset bus", FontSize = 11 };
        reset.Click += (_, _) => _host.ChangeMasterMix(m => Edit(m, _ => new()));
        panel.Children.Add(reset);
        return panel;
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
