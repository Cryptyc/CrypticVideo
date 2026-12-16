using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Controls;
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
    private readonly TextBlock _stackCount, _addDescription;
    private readonly Dictionary<string, bool> _expandedRows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _expandedGroups = new(StringComparer.Ordinal);
    private readonly HashSet<string> _selectedEffects = new(StringComparer.Ordinal);
    private readonly Button _groupSelection, _ungroupSelection;
    private TimelineEffectDefinition[] _choices = Array.Empty<TimelineEffectDefinition>();
    private string _searchQuery = "";

    /// <param name="openPresets">Opens the effect preset browser.</param>
    /// <param name="applyEffect">Applies a catalogue effect to a clip as one undo step.</param>
    public EffectStackPanel(IClipEditHost host, Action openPresets,
        Func<TimelineClip, TimelineEffectDefinition, bool> applyEffect)
    {
        _host = host;
        _applyEffect = applyEffect;
        var root = new StackPanel { Spacing = 10 };
        var heading = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto")
        };
        heading.Children.Add(EditorTheme.SectionLabel("ORDERED FILTERS"));
        _stackCount = new TextBlock
        {
            Text = "0 FILTERS", FontSize = 10,
            FontWeight = FontWeight.SemiBold, Foreground = EditorTheme.Secondary,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(_stackCount, 1);
        heading.Children.Add(_stackCount);
        root.Children.Add(heading);
        var presets = new Button
        {
            Content = "Browse / save effect presets…", Classes = { "ghost" },
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        presets.Click += (_, _) => openPresets();
        root.Children.Add(presets);

        root.Children.Add(EditorTheme.Help(
            "Effects run in order. Select neighbouring filters to group them. " +
            "Groups collapse and bypass without losing individual enabled states."));
        var grouping = new WrapPanel { Orientation = Orientation.Horizontal };
        _groupSelection = new Button
        {
            Content = "Group selected", Classes = { "ghost" },
            IsEnabled = false, Margin = new Thickness(0, 0, 6, 5)
        };
        _ungroupSelection = new Button
        {
            Content = "Ungroup selected", Classes = { "ghost" },
            IsEnabled = false, Margin = new Thickness(0, 0, 6, 5)
        };
        _groupSelection.Click += (_, _) => Mutate(clip =>
        {
            var changed = StackEffectGroupEditing.Group(clip, _selectedEffects);
            if (changed) _selectedEffects.Clear();
            return changed;
        });
        _ungroupSelection.Click += (_, _) => Mutate(clip =>
        {
            var groups = clip.EffectStack.Where(e => _selectedEffects.Contains(e.Id))
                .Select(e => e.GroupId).Where(id => id.Length > 0)
                .Distinct(StringComparer.Ordinal).ToArray();
            var changed = false;
            foreach (var id in groups)
                changed |= StackEffectGroupEditing.Ungroup(clip, id);
            if (changed) _selectedEffects.Clear();
            return changed;
        });
        grouping.Children.Add(_groupSelection);
        grouping.Children.Add(_ungroupSelection);
        root.Children.Add(grouping);

        _addPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 110
        };
        _addButton = new Button
        {
            Content = "+ Add filter", Classes = { "accent" }, MinWidth = 94
        };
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
        root.Children.Add(InspectorUi.SectionTitle("ADD A FILTER"));
        var addRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 7
        };
        addRow.Children.Add(_addPicker);
        Grid.SetColumn(_addButton, 1);
        addRow.Children.Add(_addButton);
        root.Children.Add(addRow);
        _addDescription = EditorTheme.Help("Choose a video or audio effect to see what it does.");
        root.Children.Add(_addDescription);
        _addPicker.SelectionChanged += (_, _) => UpdateAddDescription();
        _rows = new StackPanel { Spacing = 9 };
        root.Children.Add(_rows);

        root.Children.Add(EditorTheme.Help(
            "Base look and colour grade run first. Transitions and opacity " +
            "are processed after the ordered effect stack."));
        Content = root;
    }

    /// <summary>
    /// Search the available catalogue and the already-applied stack by effect
    /// name. Only the visible controls are filtered, never clip.EffectStack.
    /// </summary>
    public bool HasNameMatch(TimelineClip? clip, string query)
    {
        if (clip is null) return false;
        if (string.IsNullOrWhiteSpace(query)) return true;
        return clip.EffectStack.Any(effect => EffectName(effect)
                .Contains(query, StringComparison.OrdinalIgnoreCase)) ||
            TimelineEffectsCatalog.All.Any(effect =>
                effect.CreatesStackInstance && effect.CanApply(clip) &&
                effect.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Refresh the filter as the user types. Do not edit the clip
    /// or touch its undo stack, keyframes or selection.</summary>
    public void SetSearchQuery(string? query)
    {
        var next = (query ?? "").Trim();
        if (string.Equals(_searchQuery, next, StringComparison.Ordinal)) return;
        _searchQuery = next;
        Sync(_host.SelectedClip);
    }

    private static string EffectName(StackEffect effect) =>
        StackEffectRules.Label(effect.Kind) +
        (effect.Kind == StackEffectKind.ColourLook && effect.Grade is { } grade
            ? " " + grade.Look : "");

    /// <summary>
    /// Rebuild the add list and one row per effect for the selection. Call
    /// while the host is syncing. The chosen filter in the add list survives
    /// when it still applies to the new selection.
    /// </summary>
    public void Sync(TimelineClip? clip)
    {
        IsVisible = clip is not null;
        if (clip is null) return;

        var editable = !_host.Project.LockedTracks[clip.TrackIndex];
        _selectedEffects.RemoveWhere(id => !clip.EffectStack.Any(e => e.Id == id));
        _groupSelection.IsEnabled = editable &&
            StackEffectGroupEditing.CanGroup(clip, _selectedEffects);
        _ungroupSelection.IsEnabled = editable &&
            clip.EffectStack.Any(e => _selectedEffects.Contains(e.Id) &&
                e.GroupId.Length > 0);
        var filteredStack = clip.EffectStack
            .Select((effect, position) => (Effect: effect, Position: position))
            .Where(item => _searchQuery.Length == 0 ||
                EffectName(item.Effect).Contains(_searchQuery,
                    StringComparison.OrdinalIgnoreCase))
            .ToArray();
        _stackCount.Text = _searchQuery.Length == 0
            ? clip.EffectStack.Count == 1
                ? "1 FILTER" : $"{clip.EffectStack.Count} FILTERS"
            : $"{filteredStack.Length} / {clip.EffectStack.Count} FILTERS";
        // Keep descriptions legible when the track is locked. Disable
        // individual inputs instead of dimming the whole panel.
        var selected = _addPicker.SelectedIndex >= 0 &&
            _addPicker.SelectedIndex < _choices.Length
            ? _choices[_addPicker.SelectedIndex].Id : null;

        _choices = TimelineEffectsCatalog.All.Where(effect =>
            effect.CreatesStackInstance && effect.CanApply(clip) &&
            (_searchQuery.Length == 0 || effect.Name.Contains(_searchQuery,
                StringComparison.OrdinalIgnoreCase))).ToArray();
        _addPicker.ItemsSource = _choices.Select(effect =>
            effect.Name + " · " + effect.Category).ToArray();
        var index = Array.FindIndex(_choices, effect => effect.Id == selected);
        _addPicker.SelectedIndex = index >= 0 ? index :
            _choices.Length > 0 ? 0 : -1;
        _addPicker.IsEnabled = editable && _choices.Length > 0;
        _addButton.IsEnabled = editable && _choices.Length > 0;
        UpdateAddDescription();
        _rows.Children.Clear();

        if (filteredStack.Length == 0)
        {
            _rows.Children.Add(EditorTheme.Card(EditorTheme.Help(
                clip.EffectStack.Count == 0
                    ? "No filters on this clip yet. Choose a matching effect " +
                      "above, or drag one from the Effects Browser."
                    : $"No applied filters match \"{_searchQuery}\". " +
                      "The search only changes what is displayed.")));
            return;
        }

        // Keep contiguous groups as an ordered, collapsible section.
        for (var row = 0; row < filteredStack.Length;)
        {
            var item = filteredStack[row];
            if (item.Effect.GroupId.Length == 0)
            {
                _rows.Children.Add(BuildRow(item.Effect, item.Position,
                    clip.EffectStack.Count, editable));
                row++;
                continue;
            }
            var groupId = item.Effect.GroupId;
            var group = new List<(StackEffect Effect, int Position)>();
            while (row < filteredStack.Length &&
                   filteredStack[row].Effect.GroupId == groupId)
                group.Add(filteredStack[row++]);
            _rows.Children.Add(BuildGroup(groupId, group, clip, editable));
        }
    }

    private Control BuildGroup(string groupId,
        IReadOnlyList<(StackEffect Effect, int Position)> members,
        TimelineClip clip, bool editable)
    {
        var bypassed = StackEffectGroupEditing.IsBypassed(clip, groupId);
        var heading = new TextBlock
        {
            Text = (members[0].Effect.GroupName.Length == 0
                    ? "Effect group" : members[0].Effect.GroupName) +
                $" · {members.Count} filters" +
                (bypassed ? " · BYPASSED" : ""),
            FontSize = 12, FontWeight = FontWeight.SemiBold,
            Foreground = bypassed ? EditorTheme.Secondary : EditorTheme.Text
        };
        var inside = new StackPanel { Spacing = 8 };
        foreach (var entry in members)
            inside.Children.Add(BuildRow(entry.Effect, entry.Position,
                clip.EffectStack.Count, editable));
        var expander = new Expander
        {
            Header = heading, Content = inside,
            IsExpanded = _expandedGroups.TryGetValue(groupId, out var open)
                ? open : true
        };
        expander.PropertyChanged += (_, args) =>
        {
            if (args.Property == Expander.IsExpandedProperty)
                _expandedGroups[groupId] = expander.IsExpanded;
        };
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        void Action(string label, string tooltip, Func<TimelineClip, bool> change)
        {
            var button = new Button
            {
                Content = label, Classes = { "ghost" },
                IsEnabled = editable, Padding = new Thickness(7, 4),
                Margin = new Thickness(0, 0, 5, 5)
            };
            ToolTip.SetTip(button, tooltip);
            button.Click += (_, _) => Mutate(change);
            actions.Children.Add(button);
        }
        Action(bypassed ? "Restore group" : "Bypass group",
            "Temporarily bypass group without losing individual enabled states",
            selected => StackEffectGroupEditing.ToggleBypass(selected, groupId));
        Action("↑", "Move whole group up",
            selected => StackEffectGroupEditing.Move(selected, groupId, -1));
        Action("↓", "Move whole group down",
            selected => StackEffectGroupEditing.Move(selected, groupId, 1));
        Action("Ungroup", "Remove this group but keep filters and settings",
            selected => StackEffectGroupEditing.Ungroup(selected, groupId));
        var rename = new TextBox
        {
            Text = members[0].Effect.GroupName, Width = 112,
            FontSize = 11, IsEnabled = editable,
            Watermark = "Group name", Margin = new Thickness(0, 0, 5, 5)
        };
        void CommitName()
        {
            var requested = (rename.Text ?? "").Trim();
            if (requested.Length is < 1 or > 48) return;
            if (_host.SelectedClip is not { } current ||
                current.EffectStack.FirstOrDefault(e => e.GroupId == groupId)
                    is not { } first ||
                string.Equals(first.GroupName, requested, StringComparison.Ordinal))
                return;
            Mutate(selected => StackEffectGroupEditing.Rename(selected,
                groupId, requested));
        }
        rename.KeyDown += (_, args) =>
        {
            if (args.Key != Avalonia.Input.Key.Enter) return;
            CommitName();
            args.Handled = true;
        };
        rename.LostFocus += (_, _) => CommitName();
        actions.Children.Add(rename);
        var select = new Button
        {
            Content = "Select group", Classes = { "ghost" },
            Margin = new Thickness(0, 0, 5, 5)
        };
        select.Click += (_, _) =>
        {
            foreach (var entry in members) _selectedEffects.Add(entry.Effect.Id);
            Sync(_host.SelectedClip);
        };
        actions.Children.Add(select);
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(actions);
        panel.Children.Add(expander);
        return EditorTheme.Card(panel, emphasized: !bypassed);
    }

    private void UpdateAddDescription()
    {
        var index = _addPicker.SelectedIndex;
        _addDescription.Text = index >= 0 && index < _choices.Length
            ? _choices[index].Description
            : _host.SelectedClip is not null
                ? _searchQuery.Length > 0
                    ? $"No available effects match \"{_searchQuery}\"."
                    : "No more compatible filters can be added to this clip."
                : "Select a timeline clip to add or inspect effects.";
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
            Text = $"{position + 1:00}  {name}",
            Foreground = EditorTheme.Text,
            FontSize = 12, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        var enabled = new CheckBox
        {
            Content = effect.Enabled ? "Enabled" : "Bypassed",
            IsChecked = effect.Enabled,
            IsEnabled = editable && effect.GroupEnabledBeforeBypass is null,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        };
        enabled.IsCheckedChanged += (_, _) =>
            Change(id, e => e with { Enabled = enabled.IsChecked == true });

        var up = new Button { Content = "↑", Classes = { "ghost" },
            Padding = new Thickness(9, 4),
            IsEnabled = editable && effect.GroupId.Length == 0 && position > 0 };
        var down = new Button { Content = "↓", Classes = { "ghost" },
            Padding = new Thickness(9, 4),
            IsEnabled = editable && effect.GroupId.Length == 0 && position < count - 1 };
        var duplicate = new Button
        {
            Content = "Duplicate", Classes = { "ghost" },
            Padding = new Thickness(9, 4),
            IsEnabled = editable && count < StackEffectRules.MaxPerClip
        };
        var remove = new Button
        {
            Content = "Remove", Classes = { "ghost" },
            Padding = new Thickness(9, 4),
            IsEnabled = editable
        };

        ToolTip.SetTip(enabled, "Bypass this effect without deleting its settings");
        ToolTip.SetTip(up, "Move effect earlier in processing order");
        ToolTip.SetTip(down, "Move effect later in processing order");
        ToolTip.SetTip(duplicate, "Create an independent copy of this filter");
        ToolTip.SetTip(remove, "Remove this effect from the clip");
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

        // A two-line header keeps captions and actions legible even in
        // a docked inspector. The actions remain visible while parameters
        // are collapsed, so users can bypass/reorder without scrolling.
        var headingRow = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowSpacing = 7
        };
        headingRow.Children.Add(heading);
        Grid.SetColumn(enabled, 1);
        headingRow.Children.Add(enabled);
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5
        };
        var select = new CheckBox
        {
            Content = "Select", FontSize = 11,
            IsChecked = _selectedEffects.Contains(id)
        };
        select.IsCheckedChanged += (_, _) =>
        {
            if (select.IsChecked == true) _selectedEffects.Add(id);
            else _selectedEffects.Remove(id);
            if (_host.SelectedClip is { } current)
            {
                var unlocked = !_host.Project.LockedTracks[current.TrackIndex];
                _groupSelection.IsEnabled = unlocked &&
                    StackEffectGroupEditing.CanGroup(current, _selectedEffects);
                _ungroupSelection.IsEnabled = unlocked &&
                    current.EffectStack.Any(e => _selectedEffects.Contains(e.Id) &&
                        e.GroupId.Length > 0);
            }
        };
        toolbar.Children.Add(select);
        toolbar.Children.Add(up);
        toolbar.Children.Add(down);
        toolbar.Children.Add(duplicate);
        toolbar.Children.Add(remove);
        Grid.SetRow(toolbar, 1);
        Grid.SetColumnSpan(toolbar, 2);
        headingRow.Children.Add(toolbar);

        var slider = new Slider
        {
            Minimum = range.Min, Maximum = range.Max,
            Value = StackEffectAutomation.Evaluate(effect, PlayheadInSelection()),
            TickFrequency = range.Max - range.Min > 100 ? 10 : .01,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = editable && effect.GroupEnabledBeforeBypass is null
        };
        var value = new TextBlock
        {
            Text = DisplayValue(slider.Value, range.Unit),
            Width = 78, TextAlignment = TextAlignment.Right,
            Foreground = EditorTheme.Text,
            FontSize = 12, FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var sliderRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 9
        };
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
                    AmountEndpoints = null,
                    AmountKeys = StackEffectAutomation.Set(
                        item, PlayheadInSelection(), slider.Value,
                        _host.Project.FrameRate)
                };
            });
        };

        var controls = new StackPanel { Spacing = 8 };
        controls.Children.Add(InspectorUi.SectionTitle("AMOUNT"));
        controls.Children.Add(sliderRow);
        AddExpandedParameters(controls, effect, editable && effect.GroupEnabledBeforeBypass is null);

        // Each video stack filter can have its own amount envelope. The
        // inspector's keyframe section still edits clip transform/strength
        // keys, while these buttons apply only to this filter instance.
        if (!StackEffectRules.IsAudio(effect.Kind))
            AddAmountKeyControls(controls, effect,
                editable && effect.GroupEnabledBeforeBypass is null);

        if (effect.Kind == StackEffectKind.ColourLook &&
            effect.Grade is { } colour)
            controls.Children.Add(LookDetails(id,
                editable && effect.GroupEnabledBeforeBypass is null, colour));

        var keyCount = (effect.AmountKeys?.Count ?? 0)+(effect.Parameter1Keys?.Count ?? 0)+(effect.Parameter2Keys?.Count ?? 0);
        var details = new Expander
        {
            Header = keyCount == 0 ? "Edit parameters · STATIC" :
                $"Edit parameters · ◆ ANIMATED ({keyCount} keys)",
            Content = controls,
            IsExpanded = _expandedRows.TryGetValue(id, out var expanded)
                ? expanded : position == 0
        };
        details.PropertyChanged += (_, e) =>
        {
            if (e.Property == Expander.IsExpandedProperty)
                _expandedRows[id] = details.IsExpanded;
        };

        var card = new StackPanel { Spacing = 8 };
        card.Children.Add(headingRow);
        card.Children.Add(details);
        return EditorTheme.Card(card, emphasized: effect.Enabled);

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
                AmountEndpoints = null,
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
                AmountKeys = remaining,
                AmountEndpoints = null
            };
        });
        keysRow.Children.Add(addKey);
        keysRow.Children.Add(removeKey);
        keysRow.Children.Add(keySummary);
        controls.Children.Add(keysRow);
        AddCurveControls(controls,effect,0,editable);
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

    private void AddExpandedParameters(StackPanel controls, StackEffect effect, bool editable)
    {
        for (var i = 1; i <= 2; i++)
        {
            var slot = i;
            if (StackEffectRules.Parameter(effect.Kind, slot) is not { } range) continue;
            var slider = new Slider
            {
                Minimum = range.Min, Maximum = range.Max,
                Value = StackEffectAutomation.Evaluate(effect,PlayheadInSelection(),slot),
                TickFrequency = range.Max - range.Min > 20 ? 1 : .01,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsEnabled = editable
            };
            var value = new TextBlock
            {
                Text = DisplayValue(slider.Value, range.Unit), Width = 78,
                TextAlignment = TextAlignment.Right,
                Foreground = EditorTheme.Text, VerticalAlignment = VerticalAlignment.Center
            };
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                ColumnSpacing = 9
            };
            row.Children.Add(slider);
            Grid.SetColumn(value, 1);
            row.Children.Add(value);
            controls.Children.Add(InspectorUi.SectionTitle(range.Label.ToUpperInvariant()));
            controls.Children.Add(row);
            slider.ValueChanged += (_, _) =>
            {
                value.Text = DisplayValue(slider.Value, range.Unit);
                ChangeBySlider(effect.Id, item => StackEffectAutomation.Keys(item,slot) is { Count: > 0 }
                    ? StackEffectAutomation.WithKeys(item,slot,StackEffectAutomation.Set(item,PlayheadInSelection(),slider.Value,_host.Project.FrameRate,slot))
                    : StackEffectAutomation.WithValue(item,slot,slider.Value));
            };
            var keys=StackEffectAutomation.Keys(effect,slot) ?? Array.Empty<StackAmountKeyframe>();
            var keyRow=new StackPanel { Orientation=Orientation.Horizontal,Spacing=5 };
            var add=new Button { Content="◆ Set key", IsEnabled=editable };
            var remove=new Button { Content="− Remove", IsEnabled=editable && keys.Count>0 };
            add.Click+=(_,_)=>Change(effect.Id,item=> {
                if(_host.SelectedClip is null)return item;
                var at=PlayheadInSelection(); var fps=_host.Project.FrameRate;
                var existing=StackEffectAutomation.Keys(item,slot) ?? Array.Empty<StackAmountKeyframe>();
                if(existing.Count==0 && at>1d/fps)
                    existing=new[]{new StackAmountKeyframe(0,StackEffectAutomation.BaseValue(item,slot))};
                var seeded=StackEffectAutomation.WithKeys(item,slot,existing);
                return StackEffectAutomation.WithKeys(item,slot,StackEffectAutomation.Set(seeded,at,
                    StackEffectAutomation.Evaluate(item,at,slot),fps,slot));
            });
            remove.Click+=(_,_)=>Change(effect.Id,item=> {
                if(_host.SelectedClip is null)return item;
                var at=PlayheadInSelection();
                var remaining=StackEffectAutomation.RemoveAt(item,at,_host.Project.FrameRate,slot);
                var updated=remaining.Count==0?StackEffectAutomation.WithValue(item,slot,
                    StackEffectAutomation.Evaluate(item,at,slot)):item;
                return StackEffectAutomation.WithKeys(updated,slot,remaining);
            });
            keyRow.Children.Add(add); keyRow.Children.Add(remove);
            keyRow.Children.Add(new TextBlock { Text=$"{keys.Count} key(s)",FontSize=10,
                VerticalAlignment=VerticalAlignment.Center, Foreground=Brush.Parse("#B5D6F4") });
            controls.Children.Add(keyRow);
            AddCurveControls(controls,effect,slot,editable);
        }
    }

    private void AddCurveControls(StackPanel controls,StackEffect effect,int slot,bool editable)
    {
        var keys=StackEffectAutomation.Keys(effect,slot);
        if(keys is null || keys.Count<2) return;
        var segments=keys.Take(keys.Count-1).ToArray();
        var segment=new ComboBox { ItemsSource=segments.Select((k,i)=>
            $"{k.Time:0.###}s → {keys[i+1].Time:0.###}s").ToArray(), SelectedIndex=0,
            IsEnabled=editable, HorizontalAlignment=HorizontalAlignment.Stretch };
        var mode=new ComboBox { ItemsSource=new[]{"Linear","Ease in","Ease out","Ease in + out","Hold","Custom cubic"},
            IsEnabled=editable, HorizontalAlignment=HorizontalAlignment.Stretch };
        var first=new Slider { Minimum=0, Maximum=1, TickFrequency=.01,IsEnabled=editable };
        var second=new Slider { Minimum=0, Maximum=1, TickFrequency=.01,IsEnabled=editable };
        var summary=new TextBlock { FontSize=10,Foreground=EditorTheme.Secondary };
        var graph=new CrypticVideo.Controls.EffectCurvePreview();
        void SyncGraph()
        {
            if(mode.SelectedIndex<0)return;
            summary.Text=$"Control values: {first.Value:0.00} / {second.Value:0.00}";
            graph.Show((KeyframeEasing)mode.SelectedIndex,first.Value,second.Value);
        }
        bool syncing=false;
        void ShowSegment()
        {
            if(segment.SelectedIndex<0)return;
            var k=segments[segment.SelectedIndex];
            syncing=true;
            mode.SelectedIndex=(int)k.Easing;
            first.Value=k.CurveOut;second.Value=k.CurveIn;
            syncing=false;
            SyncGraph();
        }
        segment.SelectionChanged+=(_,_)=>ShowSegment();
        mode.SelectionChanged+=(_,_)=>{if(!syncing)SyncGraph();};
        first.ValueChanged+=(_,_)=>{if(syncing)return;if(first.Value>second.Value)second.Value=first.Value;SyncGraph();};
        second.ValueChanged+=(_,_)=>{if(syncing)return;if(second.Value<first.Value)first.Value=second.Value;SyncGraph();};
        graph.Edited+=(outValue,inValue)=>
        {
            syncing=true;mode.SelectedIndex=(int)KeyframeEasing.Bezier;first.Value=outValue;second.Value=inValue;syncing=false;SyncGraph();
        };
        graph.IsEnabled=editable;
        var seek=new Button { Content="Seek to segment",IsEnabled=editable };
        seek.Click+=(_,_)=>{if(_host.SelectedClip is { } clip && segment.SelectedIndex>=0)
            _host.SeekTo(clip.Start+segments[segment.SelectedIndex].Time);};
        var apply=new Button { Content="Apply curve", IsEnabled=editable };
        apply.Click+=(_,_)=>{if(segment.SelectedIndex>=0 && mode.SelectedIndex>=0)
            Change(effect.Id,item=>StackEffectAutomation.SetCurve(item,slot,segments[segment.SelectedIndex].Time,
                (KeyframeEasing)mode.SelectedIndex,first.Value,second.Value));};
        var panel=new StackPanel {Spacing=4};
        panel.Children.Add(segment);panel.Children.Add(mode);panel.Children.Add(graph);
        panel.Children.Add(new TextBlock {Text="Outgoing control",FontSize=10});panel.Children.Add(first);
        panel.Children.Add(new TextBlock {Text="Incoming control",FontSize=10});panel.Children.Add(second);
        panel.Children.Add(summary);panel.Children.Add(seek);panel.Children.Add(apply);
        controls.Children.Add(new Expander {Header="Edit parameter curve",Content=panel,IsExpanded=false});
        ShowSegment();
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
