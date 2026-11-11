using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private CheckBox? _motionItalic;
    private ComboBox? _motionAlignment;
    private Slider? _motionTracking;
    private StackPanel? _motionShapeEditors;
    private ComboBox? _motionSavedStyles;
    private TextBox? _motionStyleName;
    private bool _motionStylesLoaded;
    private TitleGraphic? _displayedShapesTitle;

    private Control BuildMotionGraphicsPanel()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(SectionTitle("ADVANCED TYPOGRAPHY"));
        _motionItalic = new CheckBox { Content = "Italic text" };
        _motionItalic.IsCheckedChanged += (_, _) =>
            EditTitle(t => t with { Italic = _motionItalic.IsChecked == true });
        panel.Children.Add(_motionItalic);
        _motionAlignment = new ComboBox
        {
            ItemsSource = new[] { "Centered", "Left aligned", "Right aligned" },
            SelectedIndex = 0
        };
        _motionAlignment.SelectionChanged += (_, _) =>
        {
            if (_motionAlignment.SelectedIndex >= 0)
                EditTitle(t => t with
                {
                    Alignment = (TitleTextAlignment)_motionAlignment.SelectedIndex
                });
        };
        panel.Children.Add(_motionAlignment);
        panel.Children.Add(TitleNumber("Letter spacing (px)", -5, 30, 0,
            (t, v) => t with { Tracking = v }, out _motionTracking));

        panel.Children.Add(SectionTitle("DESIGN TEMPLATES"));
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
            button.Click += (_, _) => ApplyTitleDesign(id);
            builtIns.Children.Add(button);
        }
        panel.Children.Add(builtIns);
        _motionSavedStyles = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            PlaceholderText = "Select a saved title style"
        };
        panel.Children.Add(_motionSavedStyles);
        _motionStyleName = new TextBox { Watermark = "Custom title style name (max 48)" };
        panel.Children.Add(_motionStyleName);
        var stylesRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var save = new Button { Content = "Save style" };
        save.Click += (_, _) =>
        {
            var clip = SelectedClip();
            if (clip?.Title is not { } title) return;
            try
            {
                TitleStyleLibrary.Save(_motionStyleName?.Text ?? "", title);
                _motionStylesLoaded = false;
                RefreshSavedTitleStyles();
                SetStatus("Saved reusable title style.");
            }
            catch (Exception ex) { SetStatus($"Cannot save style: {ex.Message}"); }
        };
        var apply = new Button { Content = "Apply style" };
        apply.Click += (_, _) =>
        {
            if (_motionSavedStyles?.SelectedItem is not SavedTitleStyle style) return;
            var clip = SelectedClip();
            if (clip?.Title is not { } current) return;
            // Preserve the title's actual wording; templates store its look.
            EditTitle(_ => style.Graphic with { Text = current.Text });
            UpdateInspector();
        };
        var delete = new Button { Content = "Delete style" };
        delete.Click += (_, _) =>
        {
            if (_motionSavedStyles?.SelectedItem is not SavedTitleStyle style) return;
            try
            {
                TitleStyleLibrary.Delete(style.Name);
                _motionStylesLoaded = false;
                RefreshSavedTitleStyles();
                SetStatus($"Deleted title style: {style.Name}.");
            }
            catch (Exception ex) { SetStatus(ex.Message); }
        };
        stylesRow.Children.Add(save);
        stylesRow.Children.Add(apply);
        stylesRow.Children.Add(delete);
        panel.Children.Add(stylesRow);

        panel.Children.Add(SectionTitle("SHAPE LAYERS"));
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        foreach (var (name, kind) in new[]
        {
            ("+ Rectangle", MotionShapeKind.Rectangle),
            ("+ Ellipse", MotionShapeKind.Ellipse),
            ("+ Line", MotionShapeKind.Line)
        })
        {
            var button = new Button { Content = name, Padding = new Thickness(6, 5) };
            button.Click += (_, _) =>
            {
                var title = SelectedClip()?.Title;
                if (title is null || (title.Shapes?.Count ?? 0) >= 24)
                {
                    SetStatus("Select a title with fewer than 24 shapes."); return;
                }
                var shapes = title.Shapes?.ToList() ?? new();
                shapes.Add(new MotionShape(Kind: kind,
                    X: 960, Y: title.Layout == TitleLayout.LowerThird ? 840 : 540,
                    Width: kind == MotionShapeKind.Line ? 440 : 380,
                    Height: kind == MotionShapeKind.Ellipse ? 180 : 100,
                    Fill: kind == MotionShapeKind.Ellipse ? "#885C36FF" : "#8849C9FF",
                    Stroke: "#FFFFFFFF", StrokeWidth:
                    kind == MotionShapeKind.Line ? 7 : 0));
                EditTitle(t => t with { Shapes = shapes.ToArray() });
                RefreshShapeEditors(SelectedClip()?.Title);
            };
            addRow.Children.Add(button);
        }
        panel.Children.Add(addRow);
        _motionShapeEditors = new StackPanel { Spacing = 8 };
        panel.Children.Add(_motionShapeEditors);
        panel.Children.Add(new TextBlock
        {
            Text = "Shapes are painted behind text and follow the title clip's " +
                "position, zoom, rotation and fade keyframes. All shapes render " +
                "into the same transparent graphic for preview and export.",
            TextWrapping = TextWrapping.Wrap, FontSize = 10,
            Foreground = Brush.Parse("#A9BBD4")
        });
        return panel;
    }

    private void RefreshMotionGraphicsPanel(TitleGraphic? title)
    {
        if (_motionItalic is not null) _motionItalic.IsChecked = title?.Italic ?? false;
        if (_motionAlignment is not null)
            _motionAlignment.SelectedIndex = (int)(title?.Alignment ??
                TitleTextAlignment.Center);
        if (_motionTracking is not null) _motionTracking.Value = title?.Tracking ?? 0;
        RefreshShapeEditors(title);
        RefreshSavedTitleStyles();
    }

    private void RefreshSavedTitleStyles()
    {
        if (_motionSavedStyles is null || _motionStylesLoaded) return;
        _motionStylesLoaded = true;
        var previous = (_motionSavedStyles.SelectedItem as SavedTitleStyle)?.Name;
        var styles = TitleStyleLibrary.Load();
        _motionSavedStyles.ItemsSource = styles;
        _motionSavedStyles.SelectedItem = styles.FirstOrDefault(s => s.Name == previous);
    }

    private void EditMotionShape(int index, Func<MotionShape, MotionShape> edit)
    {
        EditTitle(title =>
        {
            var shapes = title.Shapes?.ToArray() ?? Array.Empty<MotionShape>();
            if (index < 0 || index >= shapes.Length) return title;
            shapes[index] = edit(shapes[index]);
            return title with { Shapes = shapes };
        });
    }

    private Control ShapeValue(string name, int index, double min, double max,
        double current, Func<MotionShape, double, MotionShape> update)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("90,*"),
            ColumnSpacing = 5 };
        row.Children.Add(new TextBlock { Text = name, FontSize = 11,
            Foreground = Brush.Parse("#C9D9EE"),
            VerticalAlignment = VerticalAlignment.Center });
        var slider = new Slider { Minimum = min, Maximum = max, Value = current,
            SmallChange = 1, LargeChange = 10 };
        slider.ValueChanged += (_, _) =>
            EditMotionShape(index, shape => update(shape, Math.Round(slider.Value, 1)));
        Grid.SetColumn(slider, 1);
        row.Children.Add(slider);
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
                SetStatus("Shape colour must be #RRGGBB or #AARRGGBB.");
                field.Text = current;
                return;
            }
            EditMotionShape(index, shape => update(shape, value.ToUpperInvariant()));
        };
        Grid.SetColumn(field, 1);
        row.Children.Add(field);
        return row;
    }

    private void RefreshShapeEditors(TitleGraphic? title)
    {
        if (_motionShapeEditors is null ||
            ReferenceEquals(title, _displayedShapesTitle)) return;
        _displayedShapesTitle = title;
        _motionShapeEditors.Children.Clear();
        var shapes = title?.Shapes ?? Array.Empty<MotionShape>();
        if (shapes.Count == 0)
        {
            _motionShapeEditors.Children.Add(new TextBlock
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
                EditTitle(t => t with
                {
                    Shapes = t.Shapes?.Where((_, j) => j != i).ToArray()
                });
                RefreshShapeEditors(SelectedClip()?.Title);
            });
            block.Children.Add(row);
            block.Children.Add(ShapeValue("X", i, -1920, 3840, shape.X,
                (s, v) => s with { X = v }));
            block.Children.Add(ShapeValue("Y", i, -1080, 2160, shape.Y,
                (s, v) => s with { Y = v }));
            block.Children.Add(ShapeValue("Width", i, 1, 3840, shape.Width,
                (s, v) => s with { Width = v }));
            block.Children.Add(ShapeValue("Height", i, 1, 2160, shape.Height,
                (s, v) => s with { Height = v }));
            block.Children.Add(ShapeValue("Rotation", i, -360, 360, shape.Rotation,
                (s, v) => s with { Rotation = v }));
            block.Children.Add(ShapeValue("Roundness", i, 0, 300, shape.CornerRadius,
                (s, v) => s with { CornerRadius = v }));
            block.Children.Add(ShapeValue("Outline px", i, 0, 60, shape.StrokeWidth,
                (s, v) => s with { StrokeWidth = v }));
            block.Children.Add(ShapeColor("Fill", i, shape.Fill,
                (s, v) => s with { Fill = v }));
            block.Children.Add(ShapeColor("Outline", i, shape.Stroke,
                (s, v) => s with { Stroke = v }));
            _motionShapeEditors.Children.Add(new Border
            {
                BorderBrush = Brush.Parse("#394458"), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5), Child = block
            });
        }
    }

    private void MoveShape(int index, int direction)
    {
        var title = SelectedClip()?.Title;
        if (title?.Shapes is not { } shapes) return;
        var other = index + direction;
        if (other < 0 || other >= shapes.Count) return;
        var reordered = shapes.ToArray();
        (reordered[index], reordered[other]) = (reordered[other], reordered[index]);
        EditTitle(t => t with { Shapes = reordered });
        RefreshShapeEditors(SelectedClip()?.Title);
    }

    private void ApplyTitleDesign(string id)
    {
        var clip = SelectedClip();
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
        EditTitle(_ => template);
        UpdateInspector();
        SetStatus($"Applied {id} graphic template to {clip.Name}.");
    }
}
