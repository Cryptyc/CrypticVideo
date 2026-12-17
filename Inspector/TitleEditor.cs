using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Controls;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

/// <summary>
/// The inspector's TEXT / TITLE GRAPHIC section, shown for title clips:
/// text, layout, font, colours, shadow and panel, one-click animations and
/// the motion graphics tools (<see cref="TitleMotionPanel"/>).
/// </summary>
internal sealed class TitleEditor : UserControl
{
    private readonly IClipEditHost _host;
    private readonly TextBox _text, _font, _color, _outlineColor, _shadowColor, _panelColor;
    private readonly ComboBox _layout, _weight;
    private readonly Slider _size, _outline, _shadowX, _shadowY, _shadowBlur;
    private readonly TitleMotionPanel _motion;

    public TitleEditor(IClipEditHost host)
    {
        _host = host;
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(InspectorUi.SectionTitle("TEXT / TITLE GRAPHIC"));

        _text = new TextBox
        {
            Text = "Your title", AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 76, MaxHeight = 125, FontSize = 12,
            Watermark = "Enter your title or lower-third text…"
        };
        _text.TextChanged += (_, _) => Edit(t => t with { Text = _text.Text ?? "" });
        panel.Children.Add(_text);

        panel.Children.Add(new TextBlock
        {
            Text = "Title layout", FontSize = 11,
            Foreground = Brush.Parse("#DCE4F2")
        });
        _layout = new ComboBox
        {
            ItemsSource = new[] { "Centred title", "Lower third", "Top title", "Captions" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _layout.SelectionChanged += (_, _) =>
        {
            if (_layout.SelectedIndex >= 0)
                Edit(t => t with { Layout = (TitleLayout)_layout.SelectedIndex });
        };
        panel.Children.Add(_layout);

        var fontRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 5 };
        _font = new TextBox { Text = "Arial", Watermark = "Font family", FontSize = 12 };
        void CommitFont()
        {
            var family = (_font.Text ?? "").Trim();
            if (family.Length > 0)
                Edit(t => t with { FontFamily = family });
        }
        _font.LostFocus += (_, _) => CommitFont();
        _font.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitFont();
            e.Handled = true;
        };
        _weight = new ComboBox { ItemsSource = new[] { "Regular", "Bold" },
            SelectedIndex = 1, Width = 95 };
        _weight.SelectionChanged += (_, _) =>
        {
            if (_weight.SelectedIndex >= 0)
                Edit(t => t with { Bold = _weight.SelectedIndex == 1 });
        };
        Grid.SetColumn(_weight, 1);
        fontRow.Children.Add(_font);
        fontRow.Children.Add(_weight);
        panel.Children.Add(fontRow);

        panel.Children.Add(Number("Font size (1080p px)", 18, 240, 92,
            (t, n) => t with { FontSize = n }, out _size, t => t.FontSize));
        panel.Children.Add(Color("Text colour", "#FFFFFFFF",
            (t, c) => t with { Color = c }, out _color));
        panel.Children.Add(Color("Outline colour", "#D9000000",
            (t, c) => t with { OutlineColor = c }, out _outlineColor));
        panel.Children.Add(Number("Outline width", 0, 24, 4,
            (t, n) => t with { OutlineWidth = n }, out _outline, t => t.OutlineWidth));

        panel.Children.Add(InspectorUi.SectionTitle("SHADOW AND PANEL"));
        panel.Children.Add(Color("Shadow colour", "#99000000",
            (t, c) => t with { ShadowColor = c }, out _shadowColor));
        panel.Children.Add(Number("Shadow X", -32, 32, 5,
            (t, n) => t with { ShadowX = n }, out _shadowX, t => t.ShadowX));
        panel.Children.Add(Number("Shadow Y", -32, 32, 6,
            (t, n) => t with { ShadowY = n }, out _shadowY, t => t.ShadowY));
        panel.Children.Add(Number("Shadow blur", 0, 24, 3,
            (t, n) => t with { ShadowBlur = n }, out _shadowBlur, t => t.ShadowBlur));
        panel.Children.Add(Color("Lower-third panel", "#AA101726",
            (t, c) => t with { PanelColor = c }, out _panelColor));

        panel.Children.Add(InspectorUi.SectionTitle("ONE-CLICK TITLE ANIMATION"));
        panel.Children.Add(AnimationRow(new Thickness(8, 5),
            ("Fade", "fade"), ("Slide up", "slide"), ("Pop", "pop")));
        panel.Children.Add(AnimationRow(new Thickness(7, 5),
            ("Fly left", "fly-left"), ("Fly right", "fly-right"),
            ("Drift", "drift"), ("Spin", "spin")));

        _motion = new TitleMotionPanel(host, this);
        panel.Children.Add(_motion);

        panel.Children.Add(new TextBlock
        {
            Text = "Use #RRGGBB or #AARRGGBB hex colours. Position, zoom, " +
                   "rotation, opacity and video fades below animate this title " +
                   "using the standard keyframe graph.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11,
            Foreground = EditorTheme.Secondary
        });
        Content = panel;
    }

    /// <summary>Copy a title's look into the controls. Call while the host is syncing.</summary>
    public void Sync(TitleGraphic? title)
    {
        _text.Text = title?.Text ?? "";
        _font.Text = title?.FontFamily ?? "Arial";
        _layout.SelectedIndex = (int)(title?.Layout ?? TitleLayout.Center);
        _weight.SelectedIndex = (title?.Bold ?? true) ? 1 : 0;
        _color.Text = title?.Color ?? "#FFFFFFFF";
        _outlineColor.Text = title?.OutlineColor ?? "#D9000000";
        _shadowColor.Text = title?.ShadowColor ?? "#99000000";
        _panelColor.Text = title?.PanelColor ?? "#AA101726";
        _size.Value = title?.FontSize ?? 92;
        _outline.Value = title?.OutlineWidth ?? 4;
        _shadowX.Value = title?.ShadowX ?? 5;
        _shadowY.Value = title?.ShadowY ?? 6;
        _shadowBlur.Value = title?.ShadowBlur ?? 3;
        foreach (var slider in new[] { _size, _outline, _shadowX, _shadowY, _shadowBlur }) InspectorNumericEntry.Refresh(slider);
        _motion.Sync(title);
    }

    /// <summary>
    /// Change the selected title. Invalid results are refused with a status
    /// message. Typing and dragging coalesce into one undo step. A layout
    /// other than captions drops word-level caption timing.
    /// </summary>
    internal void Edit(Func<TitleGraphic, TitleGraphic> update)
    {
        if (_host.IsSyncing) return;
        var clip = _host.SelectedClip;
        if (clip?.Title is not { } current || _host.Project.LockedTracks[clip.TrackIndex]) return;
        var updated = update(current);
        if (updated == current) return;
        try
        {
            updated = MotionCompositionService.MigrateArtwork(current, updated);
            GraphicOverlayService.Validate(updated);
            if (updated.Composition is { } composition)
                MotionCompositionService.Plan(updated with { Composition = null }, composition.Settings,
                    composition.SourceDuration, _host.Project.FrameRate, composition.ExitDuration);
        }
        catch (InvalidDataException ex)
        {
            _host.SetStatus(ex.Message);
            return;
        }
        _host.BeginEffectEdit();
        clip.Title = updated;
        if (updated.Layout != TitleLayout.Caption)
        {
            clip.CaptionWords.Clear();
            clip.CaptionGroupId = "";
            clip.Title = clip.Title with { HighlightWordIndex = -1 };
        }
        _host.MarkDirty();
        _host.ClipChangedLive(clip);
    }

    /// <summary>A labelled slider for a numeric title property, rounded to 0.1.</summary>
    internal Control Number(string label, double min, double max, double initial,
        Func<TitleGraphic, double, TitleGraphic> transform, out Slider slider, Func<TitleGraphic, double> read)
    {
        var field = new StackPanel { Spacing = 3 };
        field.Children.Add(new TextBlock
        {
            Text = label, FontSize = 11, Foreground = Brush.Parse("#DCE4F2")
        });
        var control = new Slider
        {
            Minimum = min, Maximum = max, Value = initial,
            SmallChange = 1, LargeChange = 5
        };
        var numberRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6 };
        numberRow.Children.Add(control);
        var numberEntry = InspectorNumericEntry.ForSlider(control, label, "",
            target: () => InspectorNumericEntry.ClipTarget(_host),
            read: () => _host.SelectedClip?.Title is { } title ? read(title) : null,
            write: value => Edit(t => transform(t, Math.Round(value, 1))), canWrite: () => !_host.IsSyncing);
        Grid.SetColumn(numberEntry, 1);
        numberRow.Children.Add(numberEntry);
        field.Children.Add(numberRow);
        slider = control;
        return field;
    }

    private Control Color(string label, string initial,
        Func<TitleGraphic, string, TitleGraphic> transform, out TextBox box)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110"), ColumnSpacing = 6 };
        row.Children.Add(new TextBlock
        {
            Text = label, FontSize = 11,
            Foreground = Brush.Parse("#DCE4F2"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var entry = new TextBox { Text = initial, FontSize = 11 };
        void Commit()
        {
            var color = (entry.Text ?? "").Trim();
            if (!GraphicOverlayService.IsColor(color))
            {
                _host.SetStatus("Enter a colour using #RRGGBB or #AARRGGBB.");
                _host.RefreshInspector();
                return;
            }
            Edit(t => transform(t, color.ToUpperInvariant()));
        }
        entry.LostFocus += (_, _) => Commit();
        entry.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Commit();
            e.Handled = true;
        };
        Grid.SetColumn(entry, 1);
        row.Children.Add(entry);
        box = entry;
        return row;
    }

    private StackPanel AnimationRow(Thickness padding, params (string Name, string Preset)[] presets)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        foreach (var (name, preset) in presets)
        {
            var button = new Button { Content = name, Padding = padding };
            button.Click += (_, _) => ApplyAnimation(preset);
            row.Children.Add(button);
        }
        return row;
    }

    /// <summary>
    /// One undo step: a dissolve in and out, plus keys that move the title
    /// into its current place over the first 0.65 s.
    /// </summary>
    private void ApplyAnimation(string preset)
    {
        var clip = _host.SelectedClip;
        if (clip?.Title is null) return;
        _host.CommitEdit(); // Close any pending text/slider transaction first.
        _host.BeginEdit();
        var seconds = Math.Min(.65, clip.Duration / 2);
        clip.VideoTransition = VideoTransitionKind.Dissolve;
        clip.VideoFadeIn = Math.Min(.4, clip.Duration / 3);
        clip.VideoFadeOut = Math.Min(.4, clip.Duration / 3);
        if (preset == "slide")
        {
            clip.Keyframes.RemoveAll(k => k.Property == ClipKeyframeProperty.PositionY);
            clip.SetKeyframe(ClipKeyframeProperty.PositionY, 0,
                Math.Clamp(clip.PositionY + 130, -540, 540),
                KeyframeEasing.EaseOut);
            clip.SetKeyframe(ClipKeyframeProperty.PositionY, seconds, clip.PositionY);
        }
        else if (preset == "pop" || preset == "drift")
        {
            clip.Keyframes.RemoveAll(k => k.Property == ClipKeyframeProperty.Zoom);
            clip.SetKeyframe(ClipKeyframeProperty.Zoom, 0,
                Math.Clamp(clip.Zoom * (preset == "drift" ? 1.2 : .7), .25, 4),
                KeyframeEasing.EaseOut);
            clip.SetKeyframe(ClipKeyframeProperty.Zoom, seconds, clip.Zoom);
        }
        else if (preset == "fly-left" || preset == "fly-right")
        {
            clip.Keyframes.RemoveAll(k => k.Property == ClipKeyframeProperty.PositionX);
            clip.SetKeyframe(ClipKeyframeProperty.PositionX, 0,
                Math.Clamp(clip.PositionX + (preset == "fly-left" ? -460 : 460),
                    -960, 960), KeyframeEasing.EaseOut);
            clip.SetKeyframe(ClipKeyframeProperty.PositionX, seconds, clip.PositionX);
        }
        else if (preset == "spin")
        {
            clip.Keyframes.RemoveAll(k => k.Property == ClipKeyframeProperty.Rotation);
            clip.SetKeyframe(ClipKeyframeProperty.Rotation, 0,
                Math.Clamp(clip.RotationDegrees - 45, -180, 180),
                KeyframeEasing.EaseOut);
            clip.SetKeyframe(ClipKeyframeProperty.Rotation, seconds,
                clip.RotationDegrees);
        }
        _host.CommitEdit();
        _host.ClipChanged(clip);
        _host.SetStatus($"Applied {preset} animation to {clip.Name}.");
    }
}
