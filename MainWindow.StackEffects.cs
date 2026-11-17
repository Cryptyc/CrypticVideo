using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private StackPanel? _stackEffectPanel;
    private StackPanel? _stackEffectRows;
    private ComboBox? _stackAddPicker;
    private Button? _stackAddButton;
    private TimelineEffectDefinition[] _stackChoices = Array.Empty<TimelineEffectDefinition>();

    private Control BuildStackEffectsPanel()
    {
        var root = new StackPanel { Spacing = 9 };
        _stackEffectPanel = root;
        root.Children.Add(SectionTitle("ORDERED EFFECT STACK"));
        var presets = new Button
        {
            Content = "Browse / save reusable effect presets…",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        presets.Click += EffectPresets_Click;
        root.Children.Add(presets);

        root.Children.Add(new TextBlock
        {
            Text = "Top to bottom = processing order. Add the same effect " +
                   "more than once; each instance has independent settings.",
            FontSize = 10, Foreground = Brush.Parse("#ACBED5"),
            TextWrapping = TextWrapping.Wrap
        });

        _stackAddPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 110,
            // Tooltip is attached below, after creating the control.
        };
        var add = new Button
        {
            Content = "+ Add", MinWidth = 70
        };
        _stackAddButton = add;
        ToolTip.SetTip(_stackAddPicker, "Select a filter to add to this clip");
        ToolTip.SetTip(add, "Add the selected filter after the last effect");
        add.Click += (_, _) =>
        {
            var clip = SelectedClip();
            if (clip is null || _project.LockedTracks[clip.TrackIndex] ||
                _stackAddPicker.SelectedIndex < 0 ||
                _stackAddPicker.SelectedIndex >= _stackChoices.Length)
                return;
            ApplyTimelineEffect(clip, _stackChoices[_stackAddPicker.SelectedIndex]);
        };
        var addRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        addRow.Children.Add(_stackAddPicker);
        Grid.SetColumn(add, 1);
        addRow.Children.Add(add);
        root.Children.Add(addRow);
        _stackEffectRows = new StackPanel { Spacing = 7 };
        root.Children.Add(_stackEffectRows);

        root.Children.Add(new TextBlock
        {
            Text = "Existing base Style and Colour Grade controls run before this stack. " +
                   "Transitions and opacity are applied afterwards.",
            FontSize = 10, Foreground = Brush.Parse("#A1B4CF"),
            TextWrapping = TextWrapping.Wrap
        });
        return root;
    }

    private void SyncStackEffects(TimelineClip? clip)
    {
        if (_stackEffectPanel is null || _stackEffectRows is null ||
            _stackAddPicker is null) return;

        _stackEffectPanel.IsVisible = clip is not null && clip.Title is null;
        if (clip is null || clip.Title is not null) return;

        var editable = !_project.LockedTracks[clip.TrackIndex];
        // Keep descriptions legible when the track is locked. Disable
        // individual inputs instead of dimming the whole panel.
        var selected = _stackAddPicker.SelectedIndex >= 0 &&
            _stackAddPicker.SelectedIndex < _stackChoices.Length
            ? _stackChoices[_stackAddPicker.SelectedIndex].Id : null;

        _stackChoices = TimelineEffectsCatalog.All.Where(effect =>
            effect.CreatesStackInstance && effect.CanApply(clip)).ToArray();
        _stackAddPicker.ItemsSource = _stackChoices.Select(effect =>
            effect.Name + " · " + effect.Category).ToArray();
        var index = Array.FindIndex(_stackChoices, effect => effect.Id == selected);
        _stackAddPicker.SelectedIndex = index >= 0 ? index :
            _stackChoices.Length > 0 ? 0 : -1;
        _stackAddPicker.IsEnabled = editable && _stackChoices.Length > 0;
        if (_stackAddButton is not null)
            _stackAddButton.IsEnabled = editable && _stackChoices.Length > 0;
        _stackEffectRows.Children.Clear();

        if (clip.EffectStack.Count == 0)
        {
            _stackEffectRows.Children.Add(new TextBlock
            {
                Text = "No stacked effects yet. Drag one from Effects, or select one above.",
                Foreground = Brush.Parse("#B8C9E0"),
                FontSize = 11, TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        for (var n = 0; n < clip.EffectStack.Count; n++)
            _stackEffectRows.Children.Add(BuildStackEffectRow(clip.EffectStack[n], n,
                clip.EffectStack.Count, editable));
    }

    private Control BuildStackEffectRow(StackEffect effect, int position,
        int count, bool editable)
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
            IsEnabled = editable, VerticalAlignment = VerticalAlignment.Center,
            // Tooltip is attached below.
        };
        enabled.IsCheckedChanged += (_, _) =>
            ChangeStack(id, e => e with { Enabled = enabled.IsChecked == true });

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
        up.Click += (_, _) => MutateStack(c =>
        {
            var i = c.EffectStack.FindIndex(item => item.Id == id);
            if (i <= 0) return false;
            (c.EffectStack[i - 1], c.EffectStack[i]) =
                (c.EffectStack[i], c.EffectStack[i - 1]);
            return true;
        });
        down.Click += (_, _) => MutateStack(c =>
        {
            var i = c.EffectStack.FindIndex(item => item.Id == id);
            if (i < 0 || i == c.EffectStack.Count - 1) return false;
            (c.EffectStack[i + 1], c.EffectStack[i]) =
                (c.EffectStack[i], c.EffectStack[i + 1]);
            return true;
        });
        duplicate.Click += (_, _) => MutateStack(c =>
        {
            var i = c.EffectStack.FindIndex(item => item.Id == id);
            if (i < 0 || c.EffectStack.Count >= StackEffectRules.MaxPerClip) return false;
            c.EffectStack.Insert(i + 1,
                c.EffectStack[i] with { Id = Guid.NewGuid().ToString("N") });
            return true;
        });
        remove.Click += (_, _) => MutateStack(c =>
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
            Value = StackEffectAutomation.Evaluate(effect,
                SelectedClip() is { } current ? ClipRelativeTime(current) : 0),
            TickFrequency = range.Max - range.Min > 100 ? 10 : .01,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = editable
        };
        var value = new TextBlock
        {
            Text = DisplayStackValue(slider.Value, range.Unit),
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
            value.Text = DisplayStackValue(slider.Value, range.Unit);
            ChangeStackSlider(id, item =>
            {
                if (StackEffectRules.IsAudio(item.Kind) ||
                    item.AmountKeys is not { Count: > 0 })
                    return item with { Amount = slider.Value };
                var currentClip = SelectedClip();
                if (currentClip is null) return item;
                return item with
                {
                    AmountKeys = StackEffectAutomation.Set(
                        item, ClipRelativeTime(currentClip), slider.Value,
                        _project.FrameRate)
                };
            });
        };

        var controls = new StackPanel { Spacing = 5,
            Children = { headingRow, sliderRow } };

        // Each video stack filter can have its own amount envelope. The
        // existing keyframe toolbar still edits clip transform/strength
        // keys, while these buttons apply only to this filter instance.
        if (!StackEffectRules.IsAudio(effect.Kind))
        {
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
            addKey.Click += (_, _) => ChangeStack(id, item =>
            {
                var clip = SelectedClip();
                if (clip is null) return item;
                var at = ClipRelativeTime(clip);
                var existing = item.AmountKeys ?? Array.Empty<StackAmountKeyframe>();
                // A baseline makes the first late keyframe a deliberate
                // transition instead of retroactively changing all frames.
                var seed = existing.Count == 0 && at > 1d / _project.FrameRate
                    ? new[] { new StackAmountKeyframe(0, item.Amount) }
                    : existing.ToArray();
                return item with
                {
                    AmountKeys = StackEffectAutomation.Set(
                        item with { AmountKeys = seed }, at,
                        StackEffectAutomation.Evaluate(item, at),
                        _project.FrameRate)
                };
            });
            removeKey.Click += (_, _) => ChangeStack(id, item =>
            {
                var clip = SelectedClip();
                if (clip is null) return item;
                var at = ClipRelativeTime(clip);
                var remaining = StackEffectAutomation.RemoveAt(
                    item, at, _project.FrameRate);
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

        if (effect.Kind == StackEffectKind.ColourLook &&
            effect.Grade is { } colour)
        {
            var lookDetails = new StackPanel { Spacing = 6 };
            AddLookSlider(lookDetails, id, editable, "Exposure", -2, 2, colour.Exposure,
                (g, amount) => g with { Exposure = amount });
            AddLookSlider(lookDetails, id, editable, "Contrast", .5, 1.5, colour.Contrast,
                (g, amount) => g with { Contrast = amount });
            AddLookSlider(lookDetails, id, editable, "Saturation", 0, 2, colour.Saturation,
                (g, amount) => g with { Saturation = amount });
            AddLookSlider(lookDetails, id, editable, "Gamma", .5, 2, colour.Gamma,
                (g, amount) => g with { Gamma = amount });
            AddLookSlider(lookDetails, id, editable, "Temperature", -1, 1, colour.Temperature,
                (g, amount) => g with { Temperature = amount });
            AddLookSlider(lookDetails, id, editable, "Tint", -1, 1, colour.Tint,
                (g, amount) => g with { Tint = amount });
            AddLookSlider(lookDetails, id, editable, "Shadows", -1, 1, colour.Shadows,
                (g, amount) => g with { Shadows = amount });
            AddLookSlider(lookDetails, id, editable, "Highlights", -1, 1, colour.Highlights,
                (g, amount) => g with { Highlights = amount });
            AddLookSlider(lookDetails, id, editable, "Vibrance", -1, 1, colour.Vibrance,
                (g, amount) => g with { Vibrance = amount });
            controls.Children.Add(new Expander
            {
                Header = "Adjust colour parameters", Content = lookDetails,
                IsExpanded = false
            });
        }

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

    private static string DisplayStackValue(double amount, string unit) =>
        amount.ToString("0.##", System.Globalization.CultureInfo.CurrentCulture) +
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
            ChangeStackSlider(id, effect => effect with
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

    private void MutateStack(Func<TimelineClip, bool> mutate)
    {
        var clip = SelectedClip();
        if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
        BeginEdit();
        try
        {
            var changed = mutate(clip);
            CommitEdit(); // Refreshes stack list and selection-dependent controls.
            if (changed) QueueEffectRefresh(clip);
        }
        catch (InvalidOperationException ex)
        {
            // Limit errors must not unwind a pointer/slider event with a
            // pending undo transaction still open.
            CommitEdit();
            SetStatus("Cannot edit effect animation: " + ex.Message);
        }
    }

    private void ChangeStack(string id, Func<StackEffect, StackEffect> change) =>
        MutateStack(clip =>
        {
            var i = clip.EffectStack.FindIndex(item => item.Id == id);
            if (i < 0) return false;
            var updated = change(clip.EffectStack[i]);
            if (clip.EffectStack[i] == updated) return false;
            clip.EffectStack[i] = updated;
            return true;
        });

    private void ChangeStackSlider(string id, Func<StackEffect, StackEffect> change)
    {
        if (_updatingEffects) return;
        var clip = SelectedClip();
        if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
        var i = clip.EffectStack.FindIndex(item => item.Id == id);
        if (i < 0) return;
        StackEffect updated;
        try { updated = change(clip.EffectStack[i]); }
        catch (InvalidOperationException ex)
        {
            SetStatus("Cannot edit effect animation: " + ex.Message);
            return;
        }
        if (updated == clip.EffectStack[i]) return;
        BeginEffectEdit();
        clip.EffectStack[i] = updated;
        MarkDirty();
        QueueEffectRefresh(clip);
    }
}
