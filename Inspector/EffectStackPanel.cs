using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

/// <summary>
/// The inspector's ORDERED EFFECT STACK: filters applied top to bottom,
/// each an independent instance that can be bypassed, reordered,
/// duplicated, removed, keyed over time and (for colour looks) tuned.
/// Hidden for titles.
/// </summary>
internal sealed class EffectStackPanel : UserControl
{
    private readonly IClipEditHost _host;
    private readonly Func<TimelineClip, TimelineEffectDefinition, bool> _applyEffect;
    private readonly StackPanel _rows;
    private readonly ComboBox _addPicker;
    private readonly Button _addButton;
    private TimelineEffectDefinition[] _choices = Array.Empty<TimelineEffectDefinition>();

    /// <param name="openPresets">Opens the effect preset browser.</param>
    /// <param name="applyEffect">Applies a catalogue effect to a clip as one undo step.</param>
    public EffectStackPanel(IClipEditHost host, Action openPresets,
        Func<TimelineClip, TimelineEffectDefinition, bool> applyEffect)
    {
        _host = host;
        _applyEffect = applyEffect;
        var root = new StackPanel { Spacing = 9 };
        root.Children.Add(InspectorUi.SectionTitle("ORDERED EFFECT STACK"));
        var presets = new Button
        {
            Content = "Browse / save reusable effect presets…",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        presets.Click += (_, _) => openPresets();
        root.Children.Add(presets);

        root.Children.Add(new TextBlock
        {
            Text = "Top to bottom = processing order. Add the same effect " +
                   "more than once; each instance has independent settings.",
            FontSize = 10, Foreground = Brush.Parse("#ACBED5"),
            TextWrapping = TextWrapping.Wrap
        });

        _addPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 110
        };
        _addButton = new Button { Content = "+ Add", MinWidth = 70 };
        ToolTip.SetTip(_addPicker, "Select a filter to add to this clip");
        ToolTip.SetTip(_addButton, "Add the selected filter after the last effect");
        _addButton.Click += (_, _) =>
        {
            var clip = _host.SelectedClip;
            if (clip is null || _host.Project.LockedTracks[clip.TrackIndex] ||
                _addPicker.SelectedIndex < 0 ||
                _addPicker.SelectedIndex >= _choices.Length)
                return;
            _applyEffect(clip, _choices[_addPicker.SelectedIndex]);
        };
        var addRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        addRow.Children.Add(_addPicker);
        Grid.SetColumn(_addButton, 1);
        addRow.Children.Add(_addButton);
        root.Children.Add(addRow);
        _rows = new StackPanel { Spacing = 7 };
        root.Children.Add(_rows);

        root.Children.Add(new TextBlock
        {
            Text = "Existing base Style and Colour Grade controls run before this stack. " +
                   "Transitions and opacity are applied afterwards.",
            FontSize = 10, Foreground = Brush.Parse("#A1B4CF"),
            TextWrapping = TextWrapping.Wrap
        });
        Content = root;
    }

    /// <summary>
    /// Rebuild the add list and one row per effect for the selection. Call
    /// while the host is syncing. The chosen filter in the add list survives
    /// when it still applies to the new selection.
    /// </summary>
    public void Sync(TimelineClip? clip)
    {
        IsVisible = clip is not null && clip.Title is null;
        if (clip is null || clip.Title is not null) return;

        var editable = !_host.Project.LockedTracks[clip.TrackIndex];
        // Keep descriptions legible when the track is locked. Disable
        // individual inputs instead of dimming the whole panel.
        var selected = _addPicker.SelectedIndex >= 0 &&
            _addPicker.SelectedIndex < _choices.Length
            ? _choices[_addPicker.SelectedIndex].Id : null;

        _choices = TimelineEffectsCatalog.All.Where(effect =>
            effect.CreatesStackInstance && effect.CanApply(clip)).ToArray();
        _addPicker.ItemsSource = _choices.Select(effect =>
            effect.Name + " · " + effect.Category).ToArray();
        var index = Array.FindIndex(_choices, effect => effect.Id == selected);
        _addPicker.SelectedIndex = index >= 0 ? index :
            _choices.Length > 0 ? 0 : -1;
        _addPicker.IsEnabled = editable && _choices.Length > 0;
        _addButton.IsEnabled = editable && _choices.Length > 0;
        _rows.Children.Clear();

        if (clip.EffectStack.Count == 0)
        {
            _rows.Children.Add(new TextBlock
            {
                Text = "No stacked effects yet. Drag one from Effects, or select one above.",
                Foreground = Brush.Parse("#B8C9E0"),
                FontSize = 11, TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        for (var n = 0; n < clip.EffectStack.Count; n++)
            _rows.Children.Add(BuildRow(clip.EffectStack[n], n,
                clip.EffectStack.Count, editable));
    }

    private double PlayheadInSelection() =>
        _host.SelectedClip is { } clip ? EffectSlider.ClipTime(_host.Project, clip) : 0;

    private Control BuildRow(StackEffect effect, int position, int count, bool editable)
    {
        var id = effect.Id;
        var range = StackEffectRules.Range(effect.Kind);
        var name = StackEffectRules.Label(effect.Kind) +
            (effect.Kind == StackEffectKind.ColourLook &&
             effect.Grade is { } grade ? " · " + grade.Look : "");

        var heading = new TextBlock
        {
            Text = $"{position + 1}.  {name}",
            Foreground = Brush.Parse("#E7F0FC"),
            FontSize = 11, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var enabled = new CheckBox
        {
            Content = "On", IsChecked = effect.Enabled,
            IsEnabled = editable, VerticalAlignment = VerticalAlignment.Center
        };
        enabled.IsCheckedChanged += (_, _) =>
            Change(id, e => e with { Enabled = enabled.IsChecked == true });

        var up = new Button { Content = "↑", Padding = new Thickness(6, 2),
            IsEnabled = editable && position > 0 };
        var down = new Button { Content = "↓", Padding = new Thickness(6, 2),
            IsEnabled = editable && position < count - 1 };
        var duplicate = new Button
        {
            Content = "⧉", Padding = new Thickness(6, 2),
            IsEnabled = editable && count < StackEffectRules.MaxPerClip
        };
        var remove = new Button { Content = "×", Padding = new Thickness(6, 2),
            IsEnabled = editable };

        ToolTip.SetTip(enabled, "Bypass this effect instance");
        ToolTip.SetTip(up, "Move effect up");
        ToolTip.SetTip(down, "Move effect down");
        ToolTip.SetTip(duplicate, "Duplicate as an independent effect instance");
        ToolTip.SetTip(remove, "Remove this effect instance");
        up.Click += (_, _) => Mutate(c =>
        {
            var i = c.EffectStack.FindIndex(item => item.Id == id);
            if (i <= 0) return false;
            (c.EffectStack[i - 1], c.EffectStack[i]) =
                (c.EffectStack[i], c.EffectStack[i - 1]);
            return true;
        });
        down.Click += (_, _) => Mutate(c =>
        {
            var i = c.EffectStack.FindIndex(item => item.Id == id);
            if (i < 0 || i == c.EffectStack.Count - 1) return false;
            (c.EffectStack[i + 1], c.EffectStack[i]) =
                (c.EffectStack[i], c.EffectStack[i + 1]);
            return true;
        });
        duplicate.Click += (_, _) => Mutate(c =>
        {
            var i = c.EffectStack.FindIndex(item => item.Id == id);
            if (i < 0 || c.EffectStack.Count >= StackEffectRules.MaxPerClip) return false;
            c.EffectStack.Insert(i + 1,
                c.EffectStack[i] with { Id = Guid.NewGuid().ToString("N") });
            return true;
        });
        remove.Click += (_, _) => Mutate(c =>
            c.EffectStack.RemoveAll(item => item.Id == id) > 0);

        var headingRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto,Auto"),
        };
        headingRow.Children.Add(heading);
        foreach (var (control, col) in new (Control, int)[]
        {
            (enabled, 1), (up, 2), (down, 3), (duplicate, 4), (remove, 5)
        })
        {
            Grid.SetColumn(control, col);
            headingRow.Children.Add(control);
        }

        var slider = new Slider
        {
            Minimum = range.Min, Maximum = range.Max,
            Value = StackEffectAutomation.Evaluate(effect, PlayheadInSelection()),
            TickFrequency = range.Max - range.Min > 100 ? 10 : .01,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = editable
        };
        var value = new TextBlock
        {
            Text = DisplayValue(slider.Value, range.Unit),
            Width = 78, TextAlignment = TextAlignment.Right,
            Foreground = Brush.Parse("#D2E1F6"),
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center
        };
        var sliderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        sliderRow.Children.Add(slider);
        Grid.SetColumn(value, 1);
        sliderRow.Children.Add(value);

        slider.ValueChanged += (_, _) =>
        {
            value.Text = DisplayValue(slider.Value, range.Unit);
            ChangeBySlider(id, item =>
            {
                if (StackEffectRules.IsAudio(item.Kind) ||
                    item.AmountKeys is not { Count: > 0 })
                    return item with { Amount = slider.Value };
                if (_host.SelectedClip is null) return item;
                return item with
                {
                    AmountKeys = StackEffectAutomation.Set(
                        item, PlayheadInSelection(), slider.Value,
                        _host.Project.FrameRate)
                };
            });
        };

        var controls = new StackPanel { Spacing = 5,
            Children = { headingRow, sliderRow } };

        // Each video stack filter can have its own amount envelope. The
        // inspector's keyframe section still edits clip transform/strength
        // keys, while these buttons apply only to this filter instance.
        if (!StackEffectRules.IsAudio(effect.Kind))
            AddAmountKeyControls(controls, effect, editable);

        if (effect.Kind == StackEffectKind.ColourLook &&
            effect.Grade is { } colour)
            controls.Children.Add(LookDetails(id, editable, colour));

        return new Border
        {
            Background = Brush.Parse("#243043"),
            BorderBrush = Brush.Parse("#50647F"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7),
            Child = controls
        };
    }

    private void AddAmountKeyControls(StackPanel controls, StackEffect effect, bool editable)
    {
        var id = effect.Id;
        var amountKeys = effect.AmountKeys ?? Array.Empty<StackAmountKeyframe>();
        var keysRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        var addKey = new Button
        {
            Content = "◆ Set amount key", IsEnabled = editable
        };
        var removeKey = new Button
        {
            Content = "− Remove key", IsEnabled = editable && amountKeys.Count > 0
        };
        var keySummary = new TextBlock
        {
            Text = $"{amountKeys.Count} key(s) · frame-snapped",
            FontSize = 10, Foreground = Brush.Parse("#B5D6F4"),
            VerticalAlignment = VerticalAlignment.Center
        };
        addKey.Click += (_, _) => Change(id, item =>
        {
            if (_host.SelectedClip is null) return item;
            var at = PlayheadInSelection();
            var frameRate = _host.Project.FrameRate;
            var existing = item.AmountKeys ?? Array.Empty<StackAmountKeyframe>();
            // A baseline makes the first late keyframe a deliberate
            // transition instead of retroactively changing all frames.
            var seed = existing.Count == 0 && at > 1d / frameRate
                ? new[] { new StackAmountKeyframe(0, item.Amount) }
                : existing.ToArray();
            return item with
            {
                AmountKeys = StackEffectAutomation.Set(
                    item with { AmountKeys = seed }, at,
                    StackEffectAutomation.Evaluate(item, at), frameRate)
            };
        });
        removeKey.Click += (_, _) => Change(id, item =>
        {
            if (_host.SelectedClip is null) return item;
            var at = PlayheadInSelection();
            var remaining = StackEffectAutomation.RemoveAt(
                item, at, _host.Project.FrameRate);
            return item with
            {
                Amount = remaining.Count == 0
                    ? StackEffectAutomation.Evaluate(item, at)
                    : item.Amount,
                AmountKeys = remaining
            };
        });
        keysRow.Children.Add(addKey);
        keysRow.Children.Add(removeKey);
        keysRow.Children.Add(keySummary);
        controls.Children.Add(keysRow);
        if (amountKeys.Count > 0)
            controls.Children.Add(new TextBlock
            {
                Text = "With amount keys, moving this slider writes a " +
                    "keyframe at the playhead. Filters blend between " +
                    "their keyed endpoint appearances.",
                FontSize = 10, Foreground = Brush.Parse("#AABDD5"),
                TextWrapping = TextWrapping.Wrap
            });
    }

    private Expander LookDetails(string id, bool editable, ColorGrade colour)
    {
        var details = new StackPanel { Spacing = 6 };
        void Add(string label, double min, double max, double initial,
            Func<ColorGrade, double, ColorGrade> change) =>
            AddLookSlider(details, id, editable, label, min, max, initial, change);
        Add("Exposure", -2, 2, colour.Exposure, (g, amount) => g with { Exposure = amount });
        Add("Contrast", .5, 1.5, colour.Contrast, (g, amount) => g with { Contrast = amount });
        Add("Saturation", 0, 2, colour.Saturation, (g, amount) => g with { Saturation = amount });
        Add("Gamma", .5, 2, colour.Gamma, (g, amount) => g with { Gamma = amount });
        Add("Temperature", -1, 1, colour.Temperature, (g, amount) => g with { Temperature = amount });
        Add("Tint", -1, 1, colour.Tint, (g, amount) => g with { Tint = amount });
        Add("Shadows", -1, 1, colour.Shadows, (g, amount) => g with { Shadows = amount });
        Add("Highlights", -1, 1, colour.Highlights, (g, amount) => g with { Highlights = amount });
        Add("Vibrance", -1, 1, colour.Vibrance, (g, amount) => g with { Vibrance = amount });
        return new Expander
        {
            Header = "Adjust colour parameters", Content = details,
            IsExpanded = false
        };
    }

    private static string DisplayValue(double amount, string unit) =>
        amount.ToString("0.##", CultureInfo.CurrentCulture) +
        (unit.Length > 0 ? " " + unit : "");

    private void AddLookSlider(StackPanel controls, string id, bool editable, string label,
        double min, double max, double initial,
        Func<ColorGrade, double, ColorGrade> change)
    {
        var title = new TextBlock
        {
            Text = label, FontSize = 10,
            Foreground = Brush.Parse("#C6D5EA")
        };
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = initial,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = editable
        };
        var value = new TextBlock
        {
            Text = initial.ToString("0.##"), Width = 48,
            TextAlignment = TextAlignment.Right, FontSize = 10,
            Foreground = Brush.Parse("#D5E5FA")
        };
        slider.ValueChanged += (_, _) =>
        {
            value.Text = slider.Value.ToString("0.##");
            ChangeBySlider(id, effect => effect with
            {
                Grade = change(effect.Grade!, slider.Value) with
                {
                    Look = ColorLook.Custom
                }
            });
        };
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        line.Children.Add(slider);
        Grid.SetColumn(value, 1);
        line.Children.Add(value);
        controls.Children.Add(title);
        controls.Children.Add(line);
    }

    /// <summary>One undo step for a button or checkbox; rows rebuild on commit.</summary>
    private void Mutate(Func<TimelineClip, bool> mutate)
    {
        var clip = _host.SelectedClip;
        if (clip is null || _host.Project.LockedTracks[clip.TrackIndex]) return;
        _host.BeginEdit();
        try
        {
            var changed = mutate(clip);
            _host.CommitEdit(); // Refreshes stack list and selection-dependent controls.
            if (changed) _host.ClipChanged(clip);
        }
        catch (InvalidOperationException ex)
        {
            // Limit errors must not unwind a pointer/slider event with a
            // pending undo transaction still open.
            _host.CommitEdit();
            _host.SetStatus("Cannot edit effect animation: " + ex.Message);
        }
    }

    private void Change(string id, Func<StackEffect, StackEffect> change) =>
        Mutate(clip =>
        {
            var i = clip.EffectStack.FindIndex(item => item.Id == id);
            if (i < 0) return false;
            var updated = change(clip.EffectStack[i]);
            if (clip.EffectStack[i] == updated) return false;
            clip.EffectStack[i] = updated;
            return true;
        });

    /// <summary>A slider drag: coalesced into one undo step, rows not rebuilt mid-drag.</summary>
    private void ChangeBySlider(string id, Func<StackEffect, StackEffect> change)
    {
        if (_host.IsSyncing) return;
        var clip = _host.SelectedClip;
        if (clip is null || _host.Project.LockedTracks[clip.TrackIndex]) return;
        var i = clip.EffectStack.FindIndex(item => item.Id == id);
        if (i < 0) return;
        StackEffect updated;
        try { updated = change(clip.EffectStack[i]); }
        catch (InvalidOperationException ex)
        {
            _host.SetStatus("Cannot edit effect animation: " + ex.Message);
            return;
        }
        if (updated == clip.EffectStack[i]) return;
        _host.BeginEffectEdit();
        clip.EffectStack[i] = updated;
        _host.MarkDirty();
        _host.ClipChanged(clip);
    }
}
