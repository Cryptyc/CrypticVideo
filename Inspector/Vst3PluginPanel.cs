using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

/// <summary>
/// Generic, safe VST3 effect-chain inspector for clip, track and master buses.
/// No vendor DLL ever enters the editor process: metadata and preset loading
/// are delegated to individually bounded, crash-isolated worker invocations.
/// </summary>
internal sealed class Vst3PluginPanel : UserControl
{
    private readonly IClipEditHost _host;
    private readonly ComboBox _scope, _modules, _classes;
    private readonly TextBox _search;
    private readonly StackPanel _chainRows;
    private readonly TextBlock _hint;
    private readonly Button _add;
    private IReadOnlyList<Vst3ModuleCandidate> _catalog =
        Array.Empty<Vst3ModuleCandidate>();
    private readonly Dictionary<string, IReadOnlyList<Vst3PluginParameter>>
        _parameters = new(StringComparer.Ordinal);
    private string? _expandedId;
    private bool _syncing;
    private string[] _busScopes = Array.Empty<string>();
    private string[] _busScopeNames = Array.Empty<string>();

    public Vst3PluginPanel(IClipEditHost host)
    {
        _host = host;
        var root = new StackPanel { Spacing = 8 };
        root.Children.Add(EditorTheme.SectionLabel("VST3 AUDIO EFFECTS"));
        root.Children.Add(EditorTheme.Help(
            "Third-party stereo plug-ins run only in an isolated worker. " +
            "Clip → track → submix → master signal order; enabled chains are prepared " +
            "for identical playback/export results. Instruments are not supported."));
        _scope = new ComboBox
        {
            ItemsSource = new[] { "Selected clip", "Selected clip's track", "Master bus" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _scope.SelectionChanged += (_, _) =>
        {
            if (!_syncing) Sync(_host.SelectedClip);
        };
        root.Children.Add(_scope);

        var catalogControls = new StackPanel { Spacing = 5 };
        _search = new TextBox
        {
            Watermark = "Filter installed VST3 plug-ins…", FontSize = 11
        };
        _search.TextChanged += (_, _) => FilterModules();
        catalogControls.Children.Add(_search);
        var scan = new Button { Content = "Scan installed plug-ins", Classes = { "ghost" } };
        scan.Click += async (_, _) => await ScanAsync();
        catalogControls.Children.Add(scan);
        _modules = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "Choose a VST3 module"
        };
        _modules.SelectionChanged += async (_, _) => await InspectSelectedAsync();
        catalogControls.Children.Add(_modules);
        _classes = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "Choose an audio effect"
        };
        _classes.SelectionChanged += (_, _) =>
        {
            if (_add is not null)
                _add.IsEnabled = _classes.SelectedItem is Vst3PluginClass &&
                    Editable;
        };
        catalogControls.Children.Add(_classes);
        _add = new Button
        {
            Content = "Add VST3 effect", IsEnabled = false,
            Classes = { "ghost" }
        };
        _add.Click += (_, _) => Add();
        catalogControls.Children.Add(_add);
        root.Children.Add(EditorTheme.Card(catalogControls));

        _hint = EditorTheme.Help("The worker is not installed. See docs/VST3_AUDIO_PLUGINS.md.");
        root.Children.Add(_hint);
        _chainRows = new StackPanel { Spacing = 8 };
        root.Children.Add(_chainRows);
        Content = root;
        Sync(host.SelectedClip);
    }

    private int Scope => Math.Max(0, _scope.SelectedIndex);
    private string? BusScope => Scope >= 3 && Scope - 3 < _busScopes.Length ? _busScopes[Scope - 3] : null;

    internal void SyncBusScopes()
    {
        var bank = _host.Project.MasterAudio.Buses ?? new MixerBusBank();
        var ids = bank.Ids().ToArray();
        var names = ids.Select(id => bank.Name(id) + " • submix").ToArray();
        if (_busScopes.SequenceEqual(ids) && _busScopeNames.SequenceEqual(names)) return;
        var oldScope = Scope;
        var oldBus = BusScope;
        var previous = _syncing;
        _syncing = true;
        try
        {
            _busScopes = ids;
            _busScopeNames = names;
            _scope.ItemsSource = new[] { "Selected clip", "Selected clip's track", "Master bus" }
                .Concat(names).ToArray();
            var index = oldBus is null ? -1 : Array.IndexOf(ids, oldBus);
            _scope.SelectedIndex = oldScope < 3 ? oldScope : index >= 0 ? index + 3 : 2;
        }
        finally { _syncing = previous; }
        if (!previous) Sync(_host.SelectedClip);
    }
    private int Track => _host.SelectedClip?.TrackIndex ?? 0;
    private bool Editable => Scope >= 2 ||
        _host.SelectedClip is { } clip &&
        Track < _host.Project.LockedTracks.Length &&
        !_host.Project.LockedTracks[Track];
    private IReadOnlyList<Vst3EffectInstance> Chain => Scope switch
    {
        0 => _host.SelectedClip is { } clip
            ? clip.Vst3Effects : Array.Empty<Vst3EffectInstance>(),
        1 => Track < _host.Project.AudioTracks.Length
            ? _host.Project.AudioTracks[Track].Vst3Effects ??
                Array.Empty<Vst3EffectInstance>()
            : Array.Empty<Vst3EffectInstance>(),
        2 => _host.Project.MasterAudio.Vst3Effects ?? Array.Empty<Vst3EffectInstance>(),
        _ => BusScope is { } id ? (_host.Project.MasterAudio.Buses ?? new MixerBusBank())
            .Get(id).Vst3Effects ?? Array.Empty<Vst3EffectInstance>() : Array.Empty<Vst3EffectInstance>()
    };

    public void Sync(TimelineClip? clip)
    {
        _syncing = true;
        try
        {
            SyncBusScopes();
            _hint.Text = Vst3HostClient.Available
                ? "Worker ready • 48kHz stereo • sandboxed process. " +
                  "The plugin's saved project state is never automatically deleted."
                : "Worker unavailable: publish/install the optional " +
                  "VST3 worker to enable scanning, preview and export.";
            _add.IsEnabled = Editable && _classes.SelectedItem is Vst3PluginClass &&
                Chain.Count < Vst3EffectInstance.MaxPerChain;
            _chainRows.Children.Clear();
            var items = Chain;
            if (items.Count == 0)
                _chainRows.Children.Add(EditorTheme.Help(
                    "No VST3 effects on this " + (Scope == 0 ? "clip" :
                        Scope == 1 ? "track" : Scope == 2 ? "master bus" : "submix bus") + "."));
            for (var i = 0; i < items.Count; i++)
                _chainRows.Children.Add(BuildRow(items[i], i, items.Count));
        }
        finally { _syncing = false; }
    }

    private async Task ScanAsync()
    {
        if (!Vst3HostClient.Available)
        {
            _host.SetStatus("VST3 worker is not installed. " +
                "Run scripts/Build-Vst3Worker.ps1 on Windows.");
            return;
        }
        try
        {
            _host.SetStatus("Scanning installed VST 3 modules (no plug-in code loaded)...");
            _catalog = await Vst3HostClient.ScanAsync();
            FilterModules();
            _host.SetStatus($"Found {_catalog.Count} VST3 modules. " +
                "Choose a module to inspect its available effects.");
        }
        catch (Exception ex)
        {
            _host.SetStatus("VST3 scan failed: " + ex.Message);
        }
    }

    private void FilterModules()
    {
        var query = (_search.Text ?? "").Trim();
        _modules.ItemsSource = _catalog
            .Where(m => query.Length == 0 ||
                m.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private async Task InspectSelectedAsync()
    {
        _classes.ItemsSource = null;
        _add.IsEnabled = false;
        if (_modules.SelectedItem is not Vst3ModuleCandidate selected)
            return;
        try
        {
            var classes = await Vst3HostClient.InspectAsync(selected.Path);
            if (_modules.SelectedItem is not Vst3ModuleCandidate current ||
                current.Path != selected.Path) return;
            _classes.ItemsSource = classes;
            if (classes.Count > 0) _classes.SelectedIndex = 0;
            else _host.SetStatus("This VST3 module contains no audio effects " +
                "(instruments/MIDI generators are not currently supported).");
        }
        catch (Exception ex)
        {
            _host.SetStatus("VST3 module failed to load and was isolated: " +
                ex.Message);
        }
    }

    private void Add()
    {
        if (!Editable || Chain.Count >= Vst3EffectInstance.MaxPerChain ||
            _modules.SelectedItem is not Vst3ModuleCandidate module ||
            _classes.SelectedItem is not Vst3PluginClass clazz)
            return;
        var item = new Vst3EffectInstance(Guid.NewGuid().ToString("N"),
            module.Path, clazz.ClassId, clazz.Name);
        Mutate(chain => chain.Add(item));
    }

    private void Mutate(Action<List<Vst3EffectInstance>> change)
    {
        if (!Editable) return;
        var list = Chain.ToList();
        change(list);
        if (!Vst3EffectRules.Valid(list)) return;
        if (Scope == 0 && _host.SelectedClip is { } clip)
        {
            _host.BeginEdit();
            clip.Vst3Effects.Clear();
            clip.Vst3Effects.AddRange(list);
            _host.CommitEdit();
            _host.ClipChanged(clip);
        }
        else if (Scope == 1)
            _host.ChangeTrackMix(Track, strip =>
                strip with { Vst3Effects = list.ToArray() });
        else if (Scope == 2)
            _host.ChangeMasterMix(master => master with { Vst3Effects = list.ToArray() });
        else if (BusScope is { } id)
            _host.ChangeMasterMix(master =>
            {
                var bank = master.Buses ?? new MixerBusBank();
                if (!bank.Contains(id)) return master;
                return master with { Buses = bank.Set(id, bank.Get(id) with { Vst3Effects = list.ToArray() }) };
            });
        Sync(_host.SelectedClip);
    }

    private Control BuildRow(Vst3EffectInstance effect, int index, int total)
    {
        var body = new StackPanel { Spacing = 5 };
        body.Children.Add(new TextBlock
        {
            Text = effect.Name + (effect.Active ? "" : " · BYPASSED"),
            FontSize = 12, FontWeight = FontWeight.SemiBold,
            Foreground = EditorTheme.Text, TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(EditorTheme.Help(
            Path.GetFileName(effect.ModulePath) +
            (File.Exists(effect.ModulePath) || Directory.Exists(effect.ModulePath)
                ? "" : " · OFFLINE / missing")));
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        void Add(string label, Action callback, bool enabled = true)
        {
            var button = new Button
            {
                Content = label, Classes = { "ghost" },
                IsEnabled = Editable && enabled,
                Padding = new Thickness(7, 4),
                Margin = new Thickness(0, 0, 5, 5)
            };
            button.Click += (_, _) => callback();
            actions.Children.Add(button);
        }
        Add(effect.Enabled ? "Bypass" : "Enable", () =>
            Mutate(chain => chain[index] = chain[index] with
                { Enabled = !chain[index].Enabled }));
        Add("↑", () => Mutate(chain =>
            (chain[index - 1], chain[index]) =
                (chain[index], chain[index - 1])), index > 0);
        Add("↓", () => Mutate(chain =>
            (chain[index], chain[index + 1]) =
                (chain[index + 1], chain[index])), index < total - 1);
        Add("Remove", () => Mutate(chain => chain.RemoveAt(index)));
        Add("Parameters", () => _ = ToggleParametersAsync(effect), effect.Enabled);
        Add("Load preset", () => _ = LoadPresetAsync(effect), effect.Enabled);
        Add("Save preset", () => _ = SavePresetAsync(effect), effect.Enabled);
        body.Children.Add(actions);
        if (_expandedId == effect.Id &&
            _parameters.TryGetValue(effect.Id, out var parameters))
            body.Children.Add(BuildParameters(effect, parameters));
        return EditorTheme.Card(body);
    }

    private async Task ToggleParametersAsync(Vst3EffectInstance effect)
    {
        if (_expandedId == effect.Id)
        {
            _expandedId = null;
            Sync(_host.SelectedClip);
            return;
        }
        try
        {
            if (!_parameters.ContainsKey(effect.Id))
                _parameters[effect.Id] = await Vst3HostClient.ParametersAsync(effect);
            _expandedId = effect.Id;
            Sync(_host.SelectedClip);
        }
        catch (Exception ex) { _host.SetStatus("VST3 parameter read failed: " + ex.Message); }
    }

    private Control BuildParameters(Vst3EffectInstance effect,
        IReadOnlyList<Vst3PluginParameter> parameters)
    {
        var controls = new StackPanel { Spacing = 6 };
        NumericEditTarget Target() => Scope switch
        {
            0 => InspectorNumericEntry.ClipTarget(_host, (Scope, effect.Id)),
            1 => InspectorNumericEntry.ProjectTarget(_host, (Scope, Track < _host.Project.Tracks.Count ? _host.Project.Tracks[Track].Id : "", effect.Id)),
            _ => InspectorNumericEntry.ProjectTarget(_host, (Scope, BusScope, effect.Id))
        };
        var bound = Target();
        bool Current() => !_syncing && !_host.IsSyncing && Editable && bound.Matches(Target()) &&
            TopLevel.GetTopLevel(controls) is not null && Chain.Any(item => item.Id == effect.Id);
        var editable = parameters.Where(p => !p.IsHidden && !p.IsReadOnly)
            .Take(48).ToArray();
        foreach (var parameter in editable)
        {
            var current = effect.Parameters?.FirstOrDefault(v =>
                v.ParameterId == parameter.Id);
            var normalized = current?.Value ?? parameter.NormalizedValue;
            var header = new TextBlock
            {
                Text = parameter.Title + (parameter.Units.Length > 0
                    ? " (" + parameter.Units + ")" : "") +
                    (current?.Keys is { Count: > 0 } ? " · ◆ ANIMATED" : " · STATIC"),
                Foreground = EditorTheme.Text, FontSize = 10
            };
            controls.Children.Add(header);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var entry = new TextBox
            {
                Text = normalized.ToString("0.000", CultureInfo.InvariantCulture),
                Width = 64, FontSize = 11
            };
            Avalonia.Automation.AutomationProperties.SetName(entry, parameter.Title + " normalized value");
            ToolTip.SetTip(entry, "Normalized value 0–1. Enter commits; Escape cancels. Use a decimal point.");
            void Reset()
            {
                var actual = bound.Matches(Target()) ? Chain.FirstOrDefault(item => item.Id == effect.Id)?.Parameters
                    ?.FirstOrDefault(item => item.ParameterId == parameter.Id)?.Value : null;
                entry.Text = (actual ?? normalized).ToString("0.000", CultureInfo.InvariantCulture);
            }
            void Commit()
            {
                if (!Current()) { Reset(); return; }
                if (!InspectorNumericEntry.TryRead(entry.Text, 0, 1, CultureInfo.InvariantCulture, out var number))
                { Reset(); _host.SetStatus("Enter a finite normalized VST3 value between 0 and 1."); return; }
                try { SetParameter(effect.Id, parameter.Id, number, key: false); }
                finally { Reset(); }
            }
            entry.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { Reset(); e.Handled = true; return; }
                if (e.Key != Key.Enter) return;
                Commit();
                e.Handled = true;
            };
            row.Children.Add(entry);
            if (parameter.CanAutomate)
            {
                var addKey = new Button { Content = "◆ Key", Classes = { "ghost" } };
                addKey.Click += (_, _) =>
                {
                    if (!Current()) { Reset(); return; }
                    if (!InspectorNumericEntry.TryRead(entry.Text, 0, 1, CultureInfo.InvariantCulture, out var v))
                    { _host.SetStatus("Enter a finite normalized VST3 value between 0 and 1."); return; }
                    try { SetParameter(effect.Id, parameter.Id, v, key: true); }
                    finally { Reset(); }
                };
                row.Children.Add(addKey);
                if (current?.Keys is { Count: > 0 })
                {
                    var clear = new Button { Content = "Clear keys", Classes = { "ghost" } };
                    clear.Click += (_, _) =>
                    {
                        if (!Current()) return;
                        Mutate(chain =>
                    {
                        var i = chain.FindIndex(c => c.Id == effect.Id);
                        if (i < 0) return;
                        var values = (chain[i].Parameters ??
                            Array.Empty<Vst3ParameterSetting>()).ToList();
                        var n = values.FindIndex(p => p.ParameterId == parameter.Id);
                        if (n < 0) return;
                        values[n] = values[n] with { Keys = null };
                        chain[i] = chain[i] with { Parameters = values };
                    });
                    };
                    row.Children.Add(clear);
                }
            }
            controls.Children.Add(row);
        }
        if (editable.Length == 48)
            controls.Children.Add(EditorTheme.Help(
                "Showing the first 48 editable parameters to keep the inspector responsive."));
        controls.Children.Add(EditorTheme.Help(
            "Normalized values 0–1. Keyframes interpolate linearly at 512-sample " +
            "blocks. Clip keys are local; track/master keys use sequence seconds."));
        return controls;
    }

    private void SetParameter(string instanceId, uint parameterId,
        double value, bool key)
    {
        if (!double.IsFinite(value) || value < 0 || value > 1) return;
        Mutate(chain =>
        {
            var i = chain.FindIndex(c => c.Id == instanceId);
            if (i < 0) return;
            var values = (chain[i].Parameters ??
                Array.Empty<Vst3ParameterSetting>()).ToList();
            var p = values.FindIndex(x => x.ParameterId == parameterId);
            var setting = p < 0
                ? new Vst3ParameterSetting(parameterId, value)
                : values[p] with { Value = value };
            if (key)
            {
                var time = Scope == 0 && _host.SelectedClip is { } clip
                    ? Math.Clamp(_host.Project.PlayheadSeconds - clip.Start,
                        0, clip.Duration) : Math.Max(0, _host.Project.PlayheadSeconds);
                var keys = setting.Keys?.ToList() ?? new List<Vst3AutomationPoint>();
                keys.RemoveAll(k => Math.Abs(k.Time - time) < 1.0 / 48000);
                keys.Add(new Vst3AutomationPoint(time, value));
                setting = setting with { Keys = keys.OrderBy(k => k.Time).ToArray() };
            }
            if (p < 0) values.Add(setting);
            else values[p] = setting;
            chain[i] = chain[i] with { Parameters = values.ToArray() };
        });
    }

    private async Task SavePresetAsync(Vst3EffectInstance effect)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export VST3 preset from " + effect.Name,
            SuggestedFileName = effect.Name + ".vstpreset",
            DefaultExtension = "vstpreset",
            ShowOverwritePrompt = true,
            FileTypeChoices = new[]
            {
                new FilePickerFileType("Steinberg VST 3 preset")
                    { Patterns = new[] { "*.vstpreset" } }
            }
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var current = Chain.FirstOrDefault(item => item.Id == effect.Id);
            if (current is null) return;
            await Vst3HostClient.SavePresetAsync(current, path);
            _host.SetStatus("Saved VST3 preset to " + Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            _host.SetStatus("VST3 preset export failed: " + ex.Message);
        }
    }

    private async Task LoadPresetAsync(Vst3EffectInstance effect)
    {
        var project = _host.Project;
        var sequenceId = project.ActiveSequenceId;
        var scope = Scope;
        var bus = BusScope;
        var clip = _host.SelectedClip;
        var track = Track;
        bool SameScope() => ReferenceEquals(project, _host.Project) && project.ActiveSequenceId == sequenceId &&
            Scope == scope && BusScope == bus && (scope >= 2 || (scope == 1 ? Track == track : ReferenceEquals(clip, _host.SelectedClip)));
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load VST3 preset into " + effect.Name,
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Steinberg VST 3 preset")
                    { Patterns = new[] { "*.vstpreset" } }
            }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            var state = await Vst3HostClient.PresetStateAsync(effect, path);
            if (!SameScope() || !Chain.Any(p => p == effect)) return;
            Mutate(chain =>
            {
                var index = chain.FindIndex(p => p.Id == effect.Id);
                if (index < 0) return;
                chain[index] = chain[index] with
                {
                    StateBase64 = state, Parameters = null
                };
            });
            _host.SetStatus("Loaded VST3 state from " + Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            _host.SetStatus("VST3 preset rejected or worker failed: " + ex.Message);
        }
    }
}
