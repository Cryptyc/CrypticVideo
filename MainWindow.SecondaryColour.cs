using Avalonia.Controls;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;

namespace CrypticVideo;

public partial class MainWindow
{
    private CheckBox? _secondaryEnabled;
    private Button? _secondaryReset, _secondarySample;
    private ComboBox? _secondarySelector, _secondaryPreset;
    private SecondaryRangeView? _secondaryRange;
    private readonly HashSet<string> _secondarySliderNames = new();
    private int _secondarySlot;
    private bool _syncSecondaryControls;

    private SecondaryColourCorrection CurrentSecondary(ColorGrade grade) =>
        SecondaryColourSlots.Get(grade, _secondarySlot) ?? new();

    private Control BuildSecondaryColourPanel()
    {
        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(SectionTitle("HSL SECONDARY CORRECTIONS"));
        body.Children.Add(new TextBlock
        {
            Text = "Four independent ordered qualifiers. Each sees the result of the preceding slot. " +
                "Hue width is a half-width; feather softens the edges. " +
                "Secondary correction follows primaries, wheels and curves, before the LUT.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11
        });
        _secondarySelector = new ComboBox { ItemsSource = new[] { "Secondary 1", "Secondary 2", "Secondary 3", "Secondary 4" }, SelectedIndex = 0 };
        _secondarySelector.SelectionChanged += (_, _) =>
        {
            if (_syncSecondaryControls || _secondarySelector.SelectedIndex < 0) return;
            _secondarySlot = _secondarySelector.SelectedIndex;
            var clip = ColorTarget();
            SyncSecondaryColourPanel(clip?.Grade ?? new ColorGrade(), clip is not null);
        };
        body.Children.Add(_secondarySelector);
        _secondaryPreset = new ComboBox { ItemsSource = new[] { "Choose qualifier preset…",
            "Skin tones (starting range)", "Blue sky", "Green foliage", "Reds" }, SelectedIndex = 0 };
        _secondaryPreset.SelectionChanged += (_, _) =>
        {
            if (_syncSecondaryControls || _updatingEffects || _secondaryPreset.SelectedIndex <= 0) return;
            var clip = ColorTarget();
            if (clip is not null)
                ApplyWorkspaceGrade(clip, SecondaryColourSlots.With(clip.Grade, _secondarySlot,
                    SecondaryColourSlots.Preset(_secondaryPreset.SelectedIndex, CurrentSecondary(clip.Grade))) with { Look = ColorLook.Custom });
            _syncSecondaryControls = true;
            try { _secondaryPreset.SelectedIndex = 0; } finally { _syncSecondaryControls = false; }
        };
        body.Children.Add(_secondaryPreset);
        _secondaryEnabled = new CheckBox { Content = "Enable selected secondary", IsChecked = true };
        _secondaryEnabled.IsCheckedChanged += (_, _) =>
        {
            if (_updatingEffects || _syncSecondaryControls) return;
            SetWorkspaceGrade(g => SecondaryColourSlots.With(g, _secondarySlot,
                CurrentSecondary(g) with { Enabled = _secondaryEnabled.IsChecked == true }));
        };
        body.Children.Add(_secondaryEnabled);
        _secondaryRange = new SecondaryRangeView();
        _secondaryRange.Changed += value => SetWorkspaceGrade(g => SecondaryColourSlots.With(g, _secondarySlot, value));
        body.Children.Add(new TextBlock { Text = "HSL range graph — click hue centre or nearest saturation/lightness edge", TextWrapping = TextWrapping.Wrap, FontSize = 10 });
        body.Children.Add(_secondaryRange);

        void Add(string name, double min, double max,
            Func<SecondaryColourCorrection, double> read,
            Func<SecondaryColourCorrection, double, SecondaryColourCorrection> write)
        {
            _secondarySliderNames.Add(name);
            AddWorkspaceSlider(body, name, min, max, g => read(CurrentSecondary(g)),
                (g, v) => SecondaryColourSlots.With(g, _secondarySlot, write(CurrentSecondary(g), v)));
        }
        Add("Qualifier hue (°)", 0, 360, s => s.Hue, (s,v) => s with { Hue = v });
        Add("Hue half-width (°)", 1, 180, s => s.HueWidth, (s,v) => s with { HueWidth = v });
        Add("Hue feather (°)", 0, 180, s => s.HueFeather, (s,v) => s with { HueFeather = v });
        Add("Saturation minimum", 0, 1, s => s.SaturationMin,
            (s,v) => s with { SaturationMin = v, SaturationMax = Math.Max(v, s.SaturationMax) });
        Add("Saturation maximum", 0, 1, s => s.SaturationMax,
            (s,v) => s with { SaturationMax = v, SaturationMin = Math.Min(v, s.SaturationMin) });
        Add("Lightness minimum", 0, 1, s => s.LightnessMin,
            (s,v) => s with { LightnessMin = v, LightnessMax = Math.Max(v, s.LightnessMax) });
        Add("Lightness maximum", 0, 1, s => s.LightnessMax,
            (s,v) => s with { LightnessMax = v, LightnessMin = Math.Min(v, s.LightnessMin) });
        Add("Range feather", 0, .5, s => s.RangeFeather, (s,v) => s with { RangeFeather = v });
        Add("Secondary hue shift (°)", -180, 180, s => s.HueShift, (s,v) => s with { HueShift = v });
        Add("Secondary saturation", 0, 2, s => s.SaturationScale, (s,v) => s with { SaturationScale = v });
        Add("Secondary lightness", -.5, .5, s => s.LightnessShift, (s,v) => s with { LightnessShift = v });

        _secondarySample = new Button { Content = "Source eyedropper / qualifier matte…" };
        _secondarySample.Click += async (_, _) => await ShowSecondarySamplerAsync();
        body.Children.Add(_secondarySample);
        _secondaryReset = new Button { Content = "Reset selected secondary" };
        _secondaryReset.Click += (_, _) =>
        {
            var clip = ColorTarget();
            if (clip is not null)
                ApplyWorkspaceGrade(clip, SecondaryColourSlots.With(clip.Grade, _secondarySlot, null));
        };
        body.Children.Add(_secondaryReset);
        return body;
    }

    private void SyncSecondaryColourPanel(ColorGrade grade, bool editable)
    {
        _syncSecondaryControls = true;
        try
        {
            var value = CurrentSecondary(grade);
            if (_secondarySelector is not null) _secondarySelector.IsEnabled = editable;
            if (_secondaryPreset is not null) _secondaryPreset.IsEnabled = editable;
            if (_secondaryEnabled is not null)
            {
                _secondaryEnabled.IsEnabled = editable;
                _secondaryEnabled.IsChecked = value.Enabled;
            }
            if (_secondaryRange is not null)
            {
                _secondaryRange.IsEnabled = editable;
                _secondaryRange.Value = value;
            }
            foreach (var name in _secondarySliderNames)
            {
                var controls = _workspaceGradeSliders[name];
                var v = controls.Read(grade);
                controls.Slider.IsEnabled = editable;
                controls.Slider.Value = v;
                controls.Label.Text = v.ToString("0.00");
            }
            if (_secondaryReset is not null)
                _secondaryReset.IsEnabled = editable && SecondaryColourSlots.Get(grade, _secondarySlot) is not null;
            if (_secondarySample is not null) _secondarySample.IsEnabled = editable;
        }
        finally { _syncSecondaryControls = false; }
    }
}
