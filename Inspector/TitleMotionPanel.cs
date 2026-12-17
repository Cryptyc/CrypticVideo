using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

/// <summary>
/// Motion graphics tools inside the title editor: italic, alignment and
/// letter spacing; built-in design templates; saved title styles; and up to
/// 24 shape layers painted behind the text.
/// </summary>
internal sealed class TitleMotionPanel : UserControl
{
    private readonly IClipEditHost _host;
    private readonly TitleEditor _editor;
    private readonly CheckBox _italic;
    private readonly ComboBox _alignment;
    private readonly Slider _tracking;
    private readonly StackPanel _shapeEditors;
    private readonly ComboBox _savedStyles;
    private readonly TextBox _styleName;
    private bool _stylesLoaded;
    private readonly StackPanel _compositionEditors;
    private TitleGraphic? _compositionTitle;
    private TitleGraphic? _displayedShapesTitle;
    private NumericEditTarget? _displayedShapeTarget, _compositionTarget;

    public TitleMotionPanel(IClipEditHost host, TitleEditor editor)
    {
        _host = host;
        _editor = editor;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(InspectorUi.SectionTitle("ADVANCED TYPOGRAPHY"));
        _italic = new CheckBox { Content = "Italic text" };
        _italic.IsCheckedChanged += (_, _) =>
            Edit(t => t with { Italic = _italic.IsChecked == true });
        panel.Children.Add(_italic);
        _alignment = new ComboBox
        {
            ItemsSource = new[] { "Centered", "Left aligned", "Right aligned" },
            SelectedIndex = 0
        };
        _alignment.SelectionChanged += (_, _) =>
        {
            if (_alignment.SelectedIndex >= 0)
                Edit(t => t with
                {
                    Alignment = (TitleTextAlignment)_alignment.SelectedIndex
                });
        };
        panel.Children.Add(_alignment);
        panel.Children.Add(editor.Number("Letter spacing (px)", -5, 30, 0,
            (t, v) => t with { Tracking = v }, out _tracking, t => t.Tracking));

        panel.Children.Add(InspectorUi.SectionTitle("DESIGN TEMPLATES"));
        var browse = new Button
        {
            Content = "Browse animated motion-graphics templates…",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        browse.Click += (_, _) => _host.BrowseMotionTemplates();
        panel.Children.Add(browse);
        var builtIns = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5
        };
        foreach (var (label, id) in new[]
        {
            ("Neon", "neon"), ("Minimal", "minimal"),
            ("Broadcast", "broadcast"), ("Callout", "callout")
        })
        {
            var button = new Button { Content = label, Padding = new Thickness(7, 5) };
            button.Click += (_, _) => ApplyDesign(id);
            builtIns.Children.Add(button);
        }
        panel.Children.Add(builtIns);
        _savedStyles = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "Select a saved title style"
        };
        panel.Children.Add(_savedStyles);
        _styleName = new TextBox { Watermark = "Custom title style name (max 48)" };
        panel.Children.Add(_styleName);
        var stylesRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var save = new Button { Content = "Save style" };
        save.Click += (_, _) =>
        {
            if (_host.SelectedClip?.Title is not { } title) return;
            try
            {
                TitleStyleLibrary.Save(_styleName.Text ?? "", title);
                _stylesLoaded = false;
                RefreshSavedStyles();
                _host.SetStatus("Saved reusable title style.");
            }
            catch (Exception ex) { _host.SetStatus($"Cannot save style: {ex.Message}"); }
        };
        var apply = new Button { Content = "Apply style" };
        apply.Click += (_, _) =>
        {
            if (_savedStyles.SelectedItem is not SavedTitleStyle style) return;
            if (_host.SelectedClip?.Title is not { } current) return;
            // Preserve the title's actual wording; templates store its look.
            Edit(_ => TitleStyleLibrary.Apply(style.Graphic, current));
            _host.RefreshInspector();
        };
        var delete = new Button { Content = "Delete style" };
        delete.Click += (_, _) =>
        {
            if (_savedStyles.SelectedItem is not SavedTitleStyle style) return;
            try
            {
                TitleStyleLibrary.Delete(style.Name);
                _stylesLoaded = false;
                RefreshSavedStyles();
                _host.SetStatus($"Deleted title style: {style.Name}.");
            }
            catch (Exception ex) { _host.SetStatus(ex.Message); }
        };
        stylesRow.Children.Add(save);
        stylesRow.Children.Add(apply);
        stylesRow.Children.Add(delete);
        panel.Children.Add(stylesRow);

        panel.Children.Add(InspectorUi.SectionTitle("GROUPED MOTION COMPOSITION"));
        _compositionEditors = new StackPanel { Spacing = 5 };
        panel.Children.Add(_compositionEditors);
        panel.Children.Add(InspectorUi.SectionTitle("SHAPE LAYERS"));
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        foreach (var (name, kind) in new[]
        {
            ("+ Rectangle", MotionShapeKind.Rectangle),
            ("+ Ellipse", MotionShapeKind.Ellipse),
            ("+ Line", MotionShapeKind.Line)
        })
        {
            var button = new Button { Content = name, Padding = new Thickness(6, 5) };
            button.Click += (_, _) => AddShape(kind);
            addRow.Children.Add(button);
        }
        panel.Children.Add(addRow);
        _shapeEditors = new StackPanel { Spacing = 8 };
        panel.Children.Add(_shapeEditors);
        panel.Children.Add(new TextBlock
        {
            Text = "Shapes are painted behind text and follow the title clip's " +
                "position, zoom, rotation and fade keyframes. All shapes render " +
                "into the same transparent graphic for preview and export.",
            TextWrapping = TextWrapping.Wrap, FontSize = 10,
            Foreground = Brush.Parse("#A9BBD4")
        });
        Content = panel;
    }

    /// <summary>Copy a title's motion settings into the controls. Call while the host is syncing.</summary>
    public void Sync(TitleGraphic? title)
    {
        _italic.IsChecked = title?.Italic ?? false;
        _alignment.SelectedIndex = (int)(title?.Alignment ?? TitleTextAlignment.Center);
        _tracking.Value = title?.Tracking ?? 0;
        InspectorNumericEntry.Refresh(_tracking);
        RefreshShapeEditors(title);
        RefreshCompositionEditors(title);
        RefreshSavedStyles();
    }

    private void Edit(Func<TitleGraphic, TitleGraphic> update) => _editor.Edit(update);

    private void RefreshCompositionEditors(TitleGraphic? title)
    {
        var target = InspectorNumericEntry.ClipTarget(_host);
        if (ReferenceEquals(title, _compositionTitle) && _compositionTarget?.Matches(target) == true) return;
        _compositionTitle = title;
        _compositionTarget = target;
        var boundClip = _host.SelectedClip;
        bool Current() => boundClip is not null && ReferenceEquals(_host.SelectedClip, boundClip) &&
            ReferenceEquals(boundClip.Title, title) && ReferenceEquals(_compositionTitle, title);
        void BoundEdit(Func<TitleGraphic, TitleGraphic> update)
        { if (Current()) Edit(update); }
        _compositionEditors.Children.Clear();
        if (title?.Composition is not { } composition)
        {
            _compositionEditors.Children.Add(new TextBlock { Text = "Insert a grouped template to edit its internal layers.",
                TextWrapping = TextWrapping.Wrap, FontSize = 11 });
            return;
        }
        var settings = composition.Settings;
        MotionCompositionLayer[] layers;
        try
        {
            layers = MotionCompositionService.Plan(title with { Composition = null }, settings,
                composition.SourceDuration, _host.Project.FrameRate, composition.ExitDuration);
        }
        catch (InvalidDataException ex)
        {
            _compositionEditors.Children.Add(new TextBlock { Text = ex.Message, TextWrapping = TextWrapping.Wrap });
            return;
        }
        _compositionEditors.Children.Add(new TextBlock { Text = $"{layers.Length} internal layers · one timeline clip" });
        var canvasEditor = new Button { Content = "Open visual composition editor…" };
        canvasEditor.Click += async (_, _) =>
        {
            if (!Current() || _host.SelectedClip is not { } selected || _host.Project.LockedTracks[selected.TrackIndex] ||
                TopLevel.GetTopLevel(this) is not Window owner) return;
            try
            {
                var window = new MotionCompositionEditorWindow(title, _host.Project.ActiveSequence.Settings,
                    _host.Project.PlayheadSeconds - selected.Start + selected.SourceIn);
                var result = await window.ShowDialog<TitleGraphic?>(owner);
                if (result is null) return;
                if (!ReferenceEquals(_host.SelectedClip, selected) || !ReferenceEquals(selected.Title, title) ||
                    _host.Project.LockedTracks[selected.TrackIndex])
                { _host.SetStatus("Composition changed while the editor was open."); return; }
                Edit(_ => result);
                _host.CommitEdit();
                _host.RefreshInspector();
            }
            catch (Exception ex) { _host.SetStatus("Composition editor: " + ex.Message); }
        };
        _compositionEditors.Children.Add(canvasEditor);
        var image = new Image { Height = 145, Stretch = Stretch.Uniform };
        var previewCache = new GraphicOverlayService.CompositionPreviewCache();
        var position = new Slider { Minimum = 0, Maximum = composition.SourceDuration,
            Value = Math.Min(composition.SourceDuration, Math.Max(0,
                _host.Project.PlayheadSeconds - (_host.SelectedClip?.Start ?? 0) + (_host.SelectedClip?.SourceIn ?? 0))) };
        void Draw()
        {
            try
            {
                using var bytes = new MemoryStream(GraphicOverlayService.RenderCompositionThumbnail(
                    layers, Math.Min(position.Value, composition.SourceDuration - 1e-6),
                    _host.Project.ActiveSequence.Settings, previewCache));
                var old = image.Source as Avalonia.Media.Imaging.Bitmap;
                image.Source = new Avalonia.Media.Imaging.Bitmap(bytes);
                old?.Dispose();
            }
            catch (Exception ex) { _host.SetStatus("Composition preview: " + ex.Message); }
        }
        image.DetachedFromVisualTree += (_, _) =>
        {
            previewCache.Dispose();
            (image.Source as Avalonia.Media.Imaging.Bitmap)?.Dispose();
            image.Source = null;
        };
        position.ValueChanged += (_, _) => Draw();
        _compositionEditors.Children.Add(image);
        _compositionEditors.Children.Add(position);
        _compositionEditors.Children.Add(InspectorNumericEntry.ForSlider(position, "Composition preview position", "s", target: () => InspectorNumericEntry.ClipTarget(_host), fixedTarget: true));
        Draw();
        void Update(Func<LayeredMotionSettings, LayeredMotionSettings> edit) =>
            BoundEdit(t => t.Composition is { } c ? t with { Composition = c with { Settings = edit(c.Settings) } } : t);
        void Number(string label, double value, double min, double max, Action<double> change)
        {
            var field = new TextBox { Text = value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) };
            _compositionEditors.Children.Add(new TextBlock { Text = label, FontSize = 11 });
            _compositionEditors.Children.Add(field);
            field.LostFocus += (_, _) =>
            {
                if (!Current()) return;
                if (!double.TryParse(field.Text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || v < min || v > max)
                { _host.SetStatus("Invalid " + label); return; }
                if (Math.Abs(v - value) > 1e-9) change(v);
            };
        }
        void Choice<T>(string label, T[] values, T selected, Action<T> change) where T : struct, Enum
        {
            _compositionEditors.Children.Add(new TextBlock { Text = label, FontSize = 11 });
            var control = new ComboBox { ItemsSource = values, SelectedItem = selected };
            control.SelectionChanged += (_, _) =>
            {
                if (control.SelectedItem is T value && !value.Equals(selected)) change(value);
            };
            _compositionEditors.Children.Add(control);
        }
        Choice("Entrance preset", Enum.GetValues<MotionEntrancePreset>(), settings.Preset,
            v => Update(s => s with { Preset = v }));
        Choice("Exit preset", Enum.GetValues<MotionExitPreset>(), settings.Exit,
            v => Update(s => s with { Exit = v }));
        Choice("Entrance easing", new[] { KeyframeEasing.Linear, KeyframeEasing.EaseIn,
            KeyframeEasing.EaseOut, KeyframeEasing.EaseInOut }, settings.Easing,
            v => Update(s => s with { Easing = v }));
        Number("Layer stagger (s)", settings.Stagger, 0, 2, v => Update(s => s with { Stagger = v }));
        Number("Entrance (s)", settings.Entrance, .05, 3, v => Update(s => s with { Entrance = v }));
        Number("Entrance travel (px)", settings.Travel, -540, 540, v => Update(s => s with { Travel = v }));
        Number("Exit duration (s)", composition.ExitDuration, 0, 3,
            v => BoundEdit(t => t.Composition is { } c ? t with { Composition = c with { ExitDuration = v } } : t));
        foreach (var (layer, index) in layers.Select((l, i) => (l, i)))
        {
            var placement = layer.Placement;
            _compositionEditors.Children.Add(new TextBlock { Text = layer.Name, FontWeight = FontWeight.SemiBold });
            void Set(Func<MotionLayerOverride, MotionLayerOverride> edit) => Update(s =>
            {
                var current = s.Overrides?.FirstOrDefault(o => o.Index == index) ?? new MotionLayerOverride(index);
                var values = (s.Overrides ?? Array.Empty<MotionLayerOverride>())
                    .Where(o => o.Index != index).Append(edit(current)).OrderBy(o => o.Index).ToArray();
                return s with { Overrides = values };
            });
            var visible = new CheckBox { Content = "Visible", IsChecked = placement.Visible };
            visible.IsCheckedChanged += (_, _) => Set(o => o with { Visible = visible.IsChecked == true });
            _compositionEditors.Children.Add(visible);
            Number("X", placement.X, -960, 960, v => Set(o => o with { X = v }));
            Number("Y", placement.Y, -540, 540, v => Set(o => o with { Y = v }));
            Number("Zoom", placement.Zoom, .25, 4, v => Set(o => o with { Zoom = v }));
            Number("Rotation", placement.Rotation, -180, 180, v => Set(o => o with { Rotation = v }));
            Number("Opacity", placement.Opacity, 0, 1, v => Set(o => o with { Opacity = v }));
            Choice("Blend mode", Enum.GetValues<ClipBlendMode>(), placement.Blend,
                v => Set(o => o with { Blend = v }));
            var maskEnabled = new CheckBox { Content = "Source-space mask", IsChecked = placement.Mask is not null };
            maskEnabled.IsCheckedChanged += (_, _) => Set(o => o with { Mask = maskEnabled.IsChecked == true
                ? o.Mask ?? new MotionLayerMask() : null });
            _compositionEditors.Children.Add(maskEnabled);
            if (placement.Mask is { } mask)
            {
                void Mask(Func<MotionLayerMask, MotionLayerMask> edit) => Set(o => o with { Mask = edit(o.Mask ?? mask) });
                Choice("Mask shape", Enum.GetValues<MotionLayerMaskKind>(), mask.Kind, v => Mask(m => m with { Kind = v }));
                Number("Mask left (0–1)", mask.X, 0, 1, v => Mask(m => m with { X = v }));
                Number("Mask top (0–1)", mask.Y, 0, 1, v => Mask(m => m with { Y = v }));
                Number("Mask width (0–1)", mask.Width, .001, 1, v => Mask(m => m with { Width = v }));
                Number("Mask height (0–1)", mask.Height, .001, 1, v => Mask(m => m with { Height = v }));
                Number("Mask feather (0–0.25)", mask.Feather, 0, .25, v => Mask(m => m with { Feather = v }));
                var keyTime = new TextBox { Text = "0" };
                var keyX = new TextBox { Text = (mask.X + mask.Width / 2).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) };
                var keyY = new TextBox { Text = (mask.Y + mask.Height / 2).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) };
                _compositionEditors.Children.Add(new TextBlock { Text = "Animated mask centre: time fraction, X, Y (0–1)", TextWrapping = TextWrapping.Wrap });
                _compositionEditors.Children.Add(keyTime);
                _compositionEditors.Children.Add(keyX);
                _compositionEditors.Children.Add(keyY);
                var addKey = new Button { Content = "Add / replace mask centre key" };
                addKey.Click += (_, _) =>
                {
                    bool Parse(TextBox f, out double v) => double.TryParse(f.Text,
                        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v) &&
                        double.IsFinite(v) && v is >= 0 and <= 1;
                    if (!Parse(keyTime, out var time) || !Parse(keyX, out var x) || !Parse(keyY, out var y))
                    { _host.SetStatus("Mask time and centre coordinates must be 0–1."); return; }
                    Mask(m => m with { CenterKeys = (m.CenterKeys ?? Array.Empty<MaskTrackPoint>())
                        .Where(k => Math.Abs(k.Time - time) > 1e-7)
                        .Append(new MaskTrackPoint(time, x, y)).OrderBy(k => k.Time).ToArray() });
                };
                _compositionEditors.Children.Add(addKey);
                foreach (var key in mask.CenterKeys ?? Array.Empty<MaskTrackPoint>())
                {
                    var remove = new Button { Content = $"Remove key {key.Time:0.###} · ({key.X:0.##}, {key.Y:0.##})" };
                    remove.Click += (_, _) => Mask(m => m with { CenterKeys = m.CenterKeys?.Where(k => k.Time != key.Time).ToArray() });
                    _compositionEditors.Children.Add(remove);
                }
                var invert = new CheckBox { Content = "Invert mask", IsChecked = mask.Invert };
                invert.IsCheckedChanged += (_, _) => Mask(m => m with { Invert = invert.IsChecked == true });
                _compositionEditors.Children.Add(invert);
            }
            var keyButton = new Button { Content = "Edit layer curves…" };
            keyButton.Click += (_, _) => { if (Current()) OpenLayerCurves(title, layer, index); };
            _compositionEditors.Children.Add(keyButton);
        }
    }

    private void OpenLayerCurves(TitleGraphic title, MotionCompositionLayer layer, int index)
    {
        if (_host.SelectedClip is not { } selected || _host.Project.LockedTracks[selected.TrackIndex]) return;
        // The graph edits a private temporary clip. Nothing touches the actual
        // project until Apply, so cancel and graph drags are transaction-safe.
        var temp = new TimelineClip { Duration = layer.Duration,
            PositionX = layer.Placement.X, PositionY = layer.Placement.Y,
            Zoom = layer.Placement.Zoom, RotationDegrees = layer.Placement.Rotation };
        temp.Keyframes.AddRange(MotionCompositionService.Keys(layer));
        var properties = new[] { ClipKeyframeProperty.PositionX, ClipKeyframeProperty.PositionY,
            ClipKeyframeProperty.Zoom, ClipKeyframeProperty.Rotation };
        var picker = new ComboBox { ItemsSource = properties, SelectedIndex = 0 };
        var curve = new CrypticVideo.Controls.KeyframeCurveEditor
        {
            EditedClip = temp, Property = properties[0], FrameRate = _host.Project.FrameRate,
            Height = 230
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is ClipKeyframeProperty property) curve.Property = property;
            curve.InvalidateVisual();
        };
        var velocity = new CheckBox { Content = "Velocity graph" };
        velocity.IsCheckedChanged += (_, _) => curve.ShowVelocity = velocity.IsChecked == true;
        var apply = new Button { Content = "Apply layer curves" };
        var reset = new Button { Content = "Restore preset curves" };
        var cancel = new Button { Content = "Cancel" };
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock { Text = layer.Name + " · custom animation", FontWeight = FontWeight.SemiBold });
        panel.Children.Add(picker);
        panel.Children.Add(velocity);
        panel.Children.Add(curve);
        var easing = new ComboBox { ItemsSource = Enum.GetValues<KeyframeEasing>(), SelectedIndex = 0 };
        var setEasing = new Button { Content = "Set interpolation for selected lane" };
        setEasing.Click += (_, _) =>
        {
            if (easing.SelectedItem is not KeyframeEasing mode) return;
            for (var i = 0; i < temp.Keyframes.Count; i++)
                if (temp.Keyframes[i].Property == curve.Property)
                    temp.Keyframes[i] = temp.Keyframes[i] with { Easing = mode };
            curve.InvalidateVisual();
        };
        panel.Children.Add(easing);
        panel.Children.Add(setEasing);
        panel.Children.Add(apply); panel.Children.Add(reset); panel.Children.Add(cancel);
        var window = new Window { Title = "Motion layer curves", Width = 660, Height = 570, Content = panel };
        void Save(IReadOnlyList<ClipKeyframe>? keys)
        {
            if (!ReferenceEquals(_host.SelectedClip, selected) || !ReferenceEquals(selected.Title, title) ||
                _host.Project.LockedTracks[selected.TrackIndex])
            { _host.SetStatus("The composition changed; reopen its curve editor."); window.Close(); return; }
            if (!MotionCompositionService.ValidCustomKeys(keys))
            { _host.SetStatus("Invalid layer curves (maximum 128 keys)."); return; }
            Edit(t =>
            {
                var c = t.Composition!;
                var values = c.Settings.Overrides ?? Array.Empty<MotionLayerOverride>();
                var existing = values.FirstOrDefault(o => o.Index == index) ?? new MotionLayerOverride(index);
                return t with { Composition = c with { Settings = c.Settings with
                    { Overrides = values.Where(o => o.Index != index).Append(existing with { Keys = keys, ReplacedLanes = keys is null ? null : properties }).ToArray() } } };
            });
            _host.CommitEdit();
            _host.RefreshInspector();
            window.Close();
        }
        apply.Click += (_, _) => Save(temp.Keyframes.Select(k => k with { Time = k.Time / layer.Duration }).ToArray());
        reset.Click += (_, _) => Save(null);
        cancel.Click += (_, _) => window.Close();
        if (TopLevel.GetTopLevel(this) is Window owner) _ = window.ShowDialog(owner);
        else window.Show();
    }

    private void RefreshSavedStyles()
    {
        if (_stylesLoaded) return;
        _stylesLoaded = true;
        var previous = (_savedStyles.SelectedItem as SavedTitleStyle)?.Name;
        var styles = TitleStyleLibrary.Load();
        _savedStyles.ItemsSource = styles;
        _savedStyles.SelectedItem = styles.FirstOrDefault(s => s.Name == previous);
    }

    private void AddShape(MotionShapeKind kind)
    {
        var title = _host.SelectedClip?.Title;
        if (title is null || (title.Shapes?.Count ?? 0) >= 24)
        {
            _host.SetStatus("Select a title with fewer than 24 shapes."); return;
        }
        var shapes = title.Shapes?.ToList() ?? new();
        shapes.Add(new MotionShape(Kind: kind,
            X: 960, Y: title.Layout == TitleLayout.LowerThird ? 840 : 540,
            Width: kind == MotionShapeKind.Line ? 440 : 380,
            Height: kind == MotionShapeKind.Ellipse ? 180 : 100,
            Fill: kind == MotionShapeKind.Ellipse ? "#885C36FF" : "#8849C9FF",
            Stroke: "#FFFFFFFF", StrokeWidth:
            kind == MotionShapeKind.Line ? 7 : 0));
        Edit(t => t with { Shapes = shapes.ToArray() });
        RefreshShapeEditors(_host.SelectedClip?.Title);
    }

    private void EditShape(int index, Func<MotionShape, MotionShape> edit)
    {
        Edit(title =>
        {
            var shapes = title.Shapes?.ToArray() ?? Array.Empty<MotionShape>();
            if (index < 0 || index >= shapes.Length) return title;
            shapes[index] = edit(shapes[index]);
            return title with { Shapes = shapes };
        });
    }

    private Control ShapeValue(string name, int index, double min, double max,
        double current, Func<MotionShape, double, MotionShape> update, Func<MotionShape, double> read)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("90,*,Auto"),
            ColumnSpacing = 5 };
        row.Children.Add(new TextBlock { Text = name, FontSize = 11,
            Foreground = Brush.Parse("#C9D9EE"),
            VerticalAlignment = VerticalAlignment.Center });
        var slider = new Slider { Minimum = min, Maximum = max, Value = current,
            SmallChange = 1, LargeChange = 10 };
        Grid.SetColumn(slider, 1);
        row.Children.Add(slider);
        var entry = InspectorNumericEntry.ForSlider(slider, name, "", 68,
            target: () => InspectorNumericEntry.ClipTarget(_host, index),
            read: () => _host.SelectedClip?.Title?.Shapes is { } shapes && index < shapes.Count ? read(shapes[index]) : null,
            write: requested => EditShape(index, shape => update(shape, Math.Round(requested, 1))),
            canWrite: () => !_host.IsSyncing, fixedTarget: true);
        Grid.SetColumn(entry, 2);
        row.Children.Add(entry);
        return row;
    }

    private Control ShapeColor(string name, int index, string current,
        Func<MotionShape, string, MotionShape> update)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("90,*"),
            ColumnSpacing = 5 };
        row.Children.Add(new TextBlock { Text = name, FontSize = 11,
            Foreground = Brush.Parse("#C9D9EE"),
            VerticalAlignment = VerticalAlignment.Center });
        var field = new TextBox { Text = current, FontSize = 11 };
        field.LostFocus += (_, _) =>
        {
            var value = (field.Text ?? "").Trim();
            if (!GraphicOverlayService.IsColor(value))
            {
                _host.SetStatus("Shape colour must be #RRGGBB or #AARRGGBB.");
                field.Text = current;
                return;
            }
            EditShape(index, shape => update(shape, value.ToUpperInvariant()));
        };
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        return row;
    }

    /// <summary>Rebuilt only when the title record changes, so focus survives syncs.</summary>
    private void RefreshShapeEditors(TitleGraphic? title)
    {
        var target = InspectorNumericEntry.ClipTarget(_host);
        if (ReferenceEquals(title, _displayedShapesTitle) && _displayedShapeTarget?.Matches(target) == true) return;
        _displayedShapesTitle = title;
        _displayedShapeTarget = target;
        _shapeEditors.Children.Clear();
        var shapes = title?.Shapes ?? Array.Empty<MotionShape>();
        if (shapes.Count == 0)
        {
            _shapeEditors.Children.Add(new TextBlock
            {
                Text = "No shapes. Add a rectangle, ellipse, or line.",
                FontSize = 11, Foreground = Brush.Parse("#A5B7D0")
            });
            return;
        }
        for (var index = 0; index < shapes.Count; index++)
        {
            var i = index;
            var shape = shapes[i];
            var block = new StackPanel { Spacing = 4, Margin = new Thickness(4, 5) };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
            row.Children.Add(new TextBlock
            {
                Text = $"{i + 1}. {shape.Kind}", FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse("#DAE5F7"),
                VerticalAlignment = VerticalAlignment.Center
            });
            void Command(string label, int column, Action action)
            {
                var button = new Button { Content = label, Padding = new Thickness(7, 3) };
                button.Click += (_, _) => action();
                Grid.SetColumn(button, column); row.Children.Add(button);
            }
            Command("↑", 1, () => MoveShape(i, -1));
            Command("↓", 2, () => MoveShape(i, 1));
            Command("×", 3, () =>
            {
                Edit(t => t with
                {
                    Shapes = t.Shapes?.Where((_, j) => j != i).ToArray()
                });
                RefreshShapeEditors(_host.SelectedClip?.Title);
            });
            block.Children.Add(row);
            block.Children.Add(ShapeValue("X", i, -1920, 3840, shape.X,
                (s, v) => s with { X = v }, s => s.X));
            block.Children.Add(ShapeValue("Y", i, -1080, 2160, shape.Y,
                (s, v) => s with { Y = v }, s => s.Y));
            block.Children.Add(ShapeValue("Width", i, 1, 3840, shape.Width,
                (s, v) => s with { Width = v }, s => s.Width));
            block.Children.Add(ShapeValue("Height", i, 1, 2160, shape.Height,
                (s, v) => s with { Height = v }, s => s.Height));
            block.Children.Add(ShapeValue("Rotation", i, -360, 360, shape.Rotation,
                (s, v) => s with { Rotation = v }, s => s.Rotation));
            block.Children.Add(ShapeValue("Roundness", i, 0, 300, shape.CornerRadius,
                (s, v) => s with { CornerRadius = v }, s => s.CornerRadius));
            block.Children.Add(ShapeValue("Outline px", i, 0, 60, shape.StrokeWidth,
                (s, v) => s with { StrokeWidth = v }, s => s.StrokeWidth));
            block.Children.Add(ShapeColor("Fill", i, shape.Fill,
                (s, v) => s with { Fill = v }));
            block.Children.Add(ShapeColor("Outline", i, shape.Stroke,
                (s, v) => s with { Stroke = v }));
            _shapeEditors.Children.Add(new Border
            {
                BorderBrush = Brush.Parse("#394458"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5), Child = block
            });
        }
    }

    private void MoveShape(int index, int direction)
    {
        var title = _host.SelectedClip?.Title;
        if (title?.Shapes is not { } shapes) return;
        var other = index + direction;
        if (other < 0 || other >= shapes.Count) return;
        var reordered = shapes.ToArray();
        (reordered[index], reordered[other]) = (reordered[other], reordered[index]);
        Edit(t => t with { Shapes = reordered });
        RefreshShapeEditors(_host.SelectedClip?.Title);
    }

    private void ApplyDesign(string id)
    {
        var clip = _host.SelectedClip;
        if (clip?.Title is not { } original) return;
        TitleGraphic template = id switch
        {
            "neon" => original with
            {
                FontFamily = "Arial", Bold = true, Italic = false,
                Color = "#FFFFFFFF", OutlineColor = "#FF27B8FF",
                OutlineWidth = 5, ShadowColor = "#C06424FF",
                ShadowBlur = 14, ShadowX = 2, ShadowY = 4,
                Tracking = 6, Alignment = TitleTextAlignment.Center,
                Shapes = new MotionShape[]
                {
                    new(Kind: MotionShapeKind.Rectangle, X: 960, Y: 540,
                        Width: 1400, Height: 210, Fill: "#99141935",
                        Stroke: "#FFB15BFF", StrokeWidth: 4, CornerRadius: 30)
                }
            },
            "minimal" => original with
            {
                Bold = false, Italic = false, Color = "#FFFFFFFF",
                OutlineWidth = 0, ShadowColor = "#00000000", Tracking = 2,
                Shapes = Array.Empty<MotionShape>()
            },
            "broadcast" => original with
            {
                Layout = TitleLayout.LowerThird, FontSize = 66, Bold = true,
                Italic = false, Tracking = 1, Color = "#FFFFFFFF",
                PanelColor = "#D012223C",
                Shapes = new MotionShape[]
                {
                    new(Kind: MotionShapeKind.Rectangle, X: 960, Y: 984,
                        Width: 1660, Height: 11, Fill: "#FF22D0DC",
                        CornerRadius: 3)
                }
            },
            _ => original with
            {
                Bold = true, Color = "#FFFFFFFF", Tracking = 2,
                Shapes = new MotionShape[]
                {
                    new(Kind: MotionShapeKind.Ellipse, X: 960, Y: 540,
                        Width: 940, Height: 290, Fill: "#B04F42EE",
                        Stroke: "#FFFFFFFF", StrokeWidth: 3)
                }
            }
        };
        Edit(_ => template);
        _host.RefreshInspector();
        _host.SetStatus($"Applied {id} graphic template to {clip.Name}.");
    }
}
