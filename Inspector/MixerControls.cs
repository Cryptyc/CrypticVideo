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
    private readonly List<Action<IReadOnlyList<CrypticVideo.Services.BusPeak>?>> _busMeters = new();
    internal void ShowBusPeaks(IReadOnlyList<CrypticVideo.Services.BusPeak>? peaks)
    { foreach (var show in _busMeters) show(peaks); }
    private bool _localSync;

    public MixerControls(IClipEditHost host) => _host = host;

    /// <summary>Copy the mix into every control built here. Call while the host is syncing.</summary>
    public void Sync()
    {
        var previous = _localSync;
        _localSync = true;
        try { foreach (var sync in _sync) sync(); }
        finally { _localSync = previous; }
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
            if (_localSync || _host.IsSyncing) return;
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
            if (_localSync || _host.IsSyncing) return;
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
            value => _host.ChangeTrackMix(track, s => write(s, value)), track);

    public Control MasterSlider(string label,
        double min, double max, string unit,
        Func<MasterAudioSettings, double> read,
        Func<MasterAudioSettings, double, MasterAudioSettings> write) =>
        Slider(label, min, max, unit,
            () => read(_host.Project.MasterAudio),
            value => _host.ChangeMasterMix(s => write(s, value)));

    private Control Slider(string label, double min, double max,
        string unit, Func<double?> read, Action<double> write, int? track = null)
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
            SmallChange = max - min <= 2 ? .05 : .5, LargeChange = max - min <= 2 ? .2 : 2,
            VerticalAlignment = VerticalAlignment.Center
        };
        var valueText = InspectorNumericEntry.ForSlider(slider, label, unit, 68,
            target: () => InspectorNumericEntry.ProjectTarget(_host,
                track is { } i && i >= 0 && i < _host.Project.Tracks.Count ? _host.Project.Tracks[i].Id : null),
            read: read, write: write,
            canWrite: () => !_localSync && !_host.IsSyncing, fixedTarget: true);
        _sync.Add(() =>
        {
            if (read() is not { } value) return;
            slider.Value = value;
            InspectorNumericEntry.Refresh(slider);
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
        Avalonia.Automation.AutomationProperties.SetName(box, label);
        T[] current = Array.Empty<T>();
        string[] captions = Array.Empty<string>();
        bool syncing = false;
        box.SelectionChanged += (_, _) =>
        {
            if (syncing || _localSync || _host.IsSyncing || box.SelectedIndex < 0 ||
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
        panel.Children.Add(Choice("Output", () => Bank.Ids().Prepend("Master").ToArray(),
            id => Bank.Name(id), () => Route(track).OutputId,
            id => SetRoute(track, r => r with { OutputBusId = id })));
        panel.Children.Add(TrackSwitch(track, "Aux send", s => s.Routing?.SendEnabled == true,
            (s, v) => s with { Routing = (s.Routing ?? new()) with { SendEnabled = v } }));
        if (compact) return panel;
        panel.Children.Add(Choice("Send destination", () => Bank.Ids().ToArray(),
            id => Bank.Name(id), () => Route(track).SendId,
            id => SetRoute(track, r => r with { SendBusId = id })));
        panel.Children.Add(TrackSlider(track, "Send gain", -60, 12, "dB",
            s => s.Routing?.SendGainDb ?? -12,
            (s, v) => s with { Routing = (s.Routing ?? new()) with { SendGainDb = v } }));
        panel.Children.Add(TrackSwitch(track, "Pre-fader send", s => s.Routing?.PreFader == true,
            (s, v) => s with { Routing = (s.Routing ?? new()) with { PreFader = v } }));
        for (var i = 0; i < TrackAudioRouting.MaxAdditionalSends; i++)
        {
            var slot = i;
            var sendPanel = new StackPanel { Spacing = 4 };
            AudioTrackSettings EditSend(AudioTrackSettings s, Func<MixerSend, MixerSend> edit) =>
                s with { Routing = (s.Routing ?? new()).SetAdditional(slot, edit) };
            sendPanel.Children.Add(TrackSwitch(track, "Enable", s => s.Routing?.Additional(slot).Enabled == true,
                (s, v) => EditSend(s, send => send with { Enabled = v })));
            sendPanel.Children.Add(Choice("Destination", () => Bank.Ids().ToArray(),
                id => Bank.Name(id), () => Route(track).Additional(slot).DestinationId,
                id => SetRoute(track, route => route.SetAdditional(slot, send => send with { DestinationId = id }))));
            sendPanel.Children.Add(TrackSlider(track, "Send gain", -60, 12, "dB",
                s => s.Routing?.Additional(slot).GainDb ?? -12,
                (s, v) => EditSend(s, send => send with { GainDb = v })));
            sendPanel.Children.Add(TrackSwitch(track, "Pre-fader", s => s.Routing?.Additional(slot).PreFader == true,
                (s, v) => EditSend(s, send => send with { PreFader = v })));
            panel.Children.Add(new Expander { Header = "Aux send " + (slot + 2), Content = sendPanel });
        }
        panel.Children.Add(Choice("5.1 master speaker", Enum.GetValues<MixerSpeakerPosition>,
            s => s.ToString(), () => Route(track).MasterSpeaker,
            s => SetRoute(track, r => r with { MasterSpeaker = s })));
        var panPanel = new StackPanel { Spacing = 4 };
        void Pan(string label, double min, double max, Func<SurroundPanSettings, double> read,
            Func<SurroundPanSettings, double, SurroundPanSettings> edit)
        {
            panPanel.Children.Add(Slider(label, min, max, "",
                () => read(Route(track).SurroundPan ?? new()),
                v => SetRoute(track, r => r with { MasterSpeaker = MixerSpeakerPosition.Pan51,
                    SurroundPan = edit(r.SurroundPan ?? new(), v) }), track));
        }
        Pan("Left / right", -1, 1, p => p.X, (p, v) => p with { X = v });
        Pan("Front / rear", -1, 1, p => p.Y, (p, v) => p with { Y = v });
        Pan("Center focus", 0, 1, p => p.CenterFocus, (p, v) => p with { CenterFocus = v });
        Pan("LFE send", 0, 1, p => p.LfeSend, (p, v) => p with { LfeSend = v });
        panel.Children.Add(new Expander { Header = "5.1 object pan (mono sum)", Content = panPanel });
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

    private MixerBusBank Bank => _host.Project.MasterAudio.Buses ?? new();

    public Control BusPanel(MixerDestination destination, bool compact = false) =>
        BusPanel(() => destination.ToString(), compact);

    private Control BusPanel(Func<string> destination, bool compact = false)
    {
        var panel = new StackPanel { Spacing = 6 };
        MixerBusSettings Bus(MasterAudioSettings master) =>
            (master.Buses ?? new()).Get(destination());
        MasterAudioSettings Edit(MasterAudioSettings master,
            Func<MixerBusSettings, MixerBusSettings> change) => master with
        {
            Buses = (master.Buses ?? new()).Set(destination(), change(Bus(master)))
        };
        panel.Children.Add(Choice("Bus output", () => Bank.Ids().Prepend("Master")
            .Where(id => id != destination() &&
                (Bank.Set(destination(), Bank.Get(destination()) with { OutputBusId = id }).Ordered() is not null))
            .ToArray(), id => Bank.Name(id), () => Bank.Get(destination()).OutputBusId,
            id => _host.ChangeMasterMix(master => Edit(master, b => b with { OutputBusId = id }))));
        panel.Children.Add(Choice("5.1 bus layout / speaker", Enum.GetValues<MixerSpeakerPosition>,
            s => s.ToString(), () => Bank.Get(destination()).MasterSpeaker,
            s => _host.ChangeMasterMix(master => Edit(master, b => b with { MasterSpeaker = s }))));
        panel.Children.Add(new TextBlock
        {
            Text = "Source51 or a native incoming route makes this a discrete bed. Bed buses preserve channel positions; speaker/object pan applies only at a stereo-to-bed boundary.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap, FontSize = 10
        });
        var panPanel = new StackPanel { Spacing = 4 };
        void Pan(string label, double min, double max, Func<SurroundPanSettings, double> read,
            Func<SurroundPanSettings, double, SurroundPanSettings> change)
        {
            panPanel.Children.Add(MasterSlider(label, min, max, "", m => read(Bus(m).SurroundPan ?? new()),
                (m, v) => Edit(m, b => b with { MasterSpeaker = MixerSpeakerPosition.Pan51,
                    SurroundPan = change(b.SurroundPan ?? new(), v) })));
        }
        Pan("Left / right", -1, 1, p => p.X, (p, v) => p with { X = v });
        Pan("Front / rear", -1, 1, p => p.Y, (p, v) => p with { Y = v });
        Pan("Center focus", 0, 1, p => p.CenterFocus, (p, v) => p with { CenterFocus = v });
        Pan("LFE send", 0, 1, p => p.LfeSend, (p, v) => p with { LfeSend = v });
        panel.Children.Add(new Expander { Header = "5.1 object pan (mono sum)", Content = panPanel });
        panel.Children.Add(MeterRow("L", out var leftMeter, out var leftValue));
        panel.Children.Add(MeterRow("R", out var rightMeter, out var rightValue));
        _busMeters.Add(peaks =>
        {
            var id = destination();
            var peak = peaks?.FirstOrDefault(p => p.Id == id);
            void Set(ProgressBar meter, TextBlock value, double? sample)
            {
                var db = sample is > 0 ? Math.Clamp(20 * Math.Log10(sample.Value), -60, 12) : -60;
                meter.Value = Math.Clamp(db + 60, 0, 60);
                value.Text = sample is null ? "—" : db <= -60 ? "−∞" : $"{db:0.0} dBFS";
            }
            Set(leftMeter, leftValue, peak?.Id == id ? peak.Value.Left : null);
            Set(rightMeter, rightValue, peak?.Id == id ? peak.Value.Right : null);
        });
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
        reset.Click += (_, _) => _host.ChangeMasterMix(m => Edit(m,
            old => new MixerBusSettings(OutputBusId: old.OutputBusId, Vst3Effects: old.Vst3Effects, MasterSpeaker: old.MasterSpeaker, SurroundPan: old.SurroundPan)));
        panel.Children.Add(reset);
        return panel;
    }

    public Control CustomBusPanel()
    {
        var root = new StackPanel { Spacing = 6 };
        var selected = "";
        string Selected() => Bank.Custom?.Any(b => b.Id == selected) == true ? selected :
            Bank.Custom?.FirstOrDefault()?.Id ?? "";
        var name = new TextBox { Watermark = "Bus name", MaxLength = 80 };
        var details = new StackPanel { Spacing = 6 };
        var choice = Choice("User-defined bus", () => (Bank.Custom ?? Array.Empty<CustomMixerBus>())
            .Select(b => b.Id).ToArray(), id => Bank.Name(id), Selected,
            id => { selected = id; Sync(); });
        root.Children.Add(choice);
        var add = new Button { Content = "Add bus" };
        add.Click += (_, _) =>
        {
            var id = Guid.NewGuid().ToString("N");
            if ((Bank.Custom?.Count ?? 0) >= MixerBusBank.MaxCustomBuses) return;
            selected = id;
            _host.ChangeMasterMix(master =>
            {
                var bank = master.Buses ?? new();
                return master with { Buses = bank with
                {
                    Custom = (bank.Custom ?? Array.Empty<CustomMixerBus>())
                        .Append(new CustomMixerBus(id, "Submix " + ((bank.Custom?.Count ?? 0) + 1), new())).ToArray()
                }};
            });
        };
        root.Children.Add(add);
        details.Children.Add(name);
        var rename = new Button { Content = "Rename bus" };
        rename.Click += (_, _) =>
        {
            var id = Selected();
            var value = name.Text?.Trim();
            if (id.Length == 0 || string.IsNullOrWhiteSpace(value)) return;
            _host.ChangeMasterMix(master =>
            {
                var bank = master.Buses ?? new();
                return master with { Buses = bank with
                {
                    Custom = (bank.Custom ?? Array.Empty<CustomMixerBus>())
                        .Select(b => b.Id == id ? b with { Name = value } : b).ToArray()
                }};
            });
        };
        details.Children.Add(rename);
        details.Children.Add(BusPanel(Selected));
        var remove = new Button { Content = "Remove unused bus" };
        remove.Click += (_, _) =>
        {
            var id = Selected();
            if (id.Length == 0) return;
            if ((Bank.Get(id).Vst3Effects?.Count ?? 0) > 0 ||
                Bank.Ids().Any(other => other != id && Bank.Get(other).OutputBusId == id) ||
                _host.Project.AudioTracks.Any(strip => strip.Routing is { } route &&
                    (route.OutputId == id || route.SendId == id || route.AdditionalSends?.Any(s => s.DestinationId == id) == true)))
            {
                _host.SetStatus("Remove the bus's inserts and reassign all routes/sends before deleting it.");
                return;
            }
            _host.ChangeMasterMix(master =>
            {
                var bank = master.Buses ?? new();
                return master with { Buses = bank with
                {
                    Custom = (bank.Custom ?? Array.Empty<CustomMixerBus>()).Where(b => b.Id != id).ToArray()
                }};
            });
        };
        details.Children.Add(remove);
        root.Children.Add(details);
        _sync.Add(() =>
        {
            var id = Selected();
            details.IsVisible = id.Length != 0;
            add.IsEnabled = (Bank.Custom?.Count ?? 0) < MixerBusBank.MaxCustomBuses;
            // Don't discard an in-progress rename during unrelated mixer edits.
            if (!name.IsFocused) name.Text = id.Length == 0 ? "" : Bank.Name(id);
        });
        Sync();
        return root;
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
