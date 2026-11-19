using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Searchable visual library of reusable native title graphics. All preview
/// bitmaps are produced by the real Skia title rasterizer; animation previews
/// play the exact stored clip transform curves without FFmpeg child processes.
/// </summary>
public partial class MainWindow
{
    private Window? _motionTemplateWindow;

    private void MotionTemplates_Click(object? sender, RoutedEventArgs e)
    {
        if (_motionTemplateWindow is not null)
        {
            _motionTemplateWindow.Activate();
            return;
        }

        var custom = MotionGraphicsTemplateLibrary.LoadCustom();
        var favourites = MotionGraphicsTemplateLibrary.LoadFavourites();
        List<MotionGraphicsTemplate> LibraryItems() =>
            MotionGraphicsTemplateLibrary.BuiltIns()
                .Concat(MotionGraphicsTemplateLibrary.SavedTitleStyles())
                .Concat(custom).ToList();
        var all = LibraryItems();
        var selectedId = all.FirstOrDefault()?.Id ?? "";
        var project = _project;
        var sequenceId = project.ActiveSequenceId;

        var window = new Window
        {
            Title = "Motion Graphics Template Browser — CrypticVideo",
            Width = 1230, Height = 820, MinWidth = 870, MinHeight = 580,
            Background = EditorTheme.Canvas,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _motionTemplateWindow = window;

        var thumbnails = new Dictionary<string, Bitmap>(StringComparer.Ordinal);
        Bitmap Thumbnail(MotionGraphicsTemplate template)
        {
            if (thumbnails.TryGetValue(template.Id, out var image)) return image;
            using var buffer = new MemoryStream(
                GraphicOverlayService.RenderTemplateThumbnail(template.Graphic));
            image = new Bitmap(buffer);
            thumbnails.Add(template.Id, image);
            return image;
        }

        var root = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("3*,2*"),
            ColumnSpacing = 12, Margin = new Thickness(17)
        };
        var library = new DockPanel();
        var filterPanel = new StackPanel { Spacing = 11 };
        Avalonia.Controls.DockPanel.SetDock(filterPanel, Dock.Top);
        filterPanel.Children.Add(new TextBlock
        {
            Text = "MOTION GRAPHICS LIBRARY", FontSize = 19,
            FontWeight = FontWeight.Bold, Foreground = EditorTheme.Text
        });
        filterPanel.Children.Add(new TextBlock
        {
            Text = "Animated lower-thirds, callouts, captions, overlays and motion presets. " +
                "Choose artwork, customise it and insert a native editable title.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11,
            Foreground = EditorTheme.Secondary
        });
        var searchLine = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        var search = new TextBox
        {
            Width = 240, Watermark = "Search templates…"
        };
        var category = new ComboBox
        {
            Width = 160,
            ItemsSource = new[] { "All categories", "Lower Thirds", "Callouts",
                "Captions", "Overlays", "Motion Presets", "Saved Styles", "Custom" },
            SelectedIndex = 0
        };
        var favouritesOnly = new CheckBox
        {
            Content = "★ Favourites", VerticalAlignment = VerticalAlignment.Center
        };
        searchLine.Children.Add(search);
        searchLine.Children.Add(category);
        searchLine.Children.Add(favouritesOnly);
        filterPanel.Children.Add(searchLine);
        library.Children.Add(filterPanel);
        var tiles = new WrapPanel
        {
            Orientation = Orientation.Horizontal
        };
        var tilesScroll = new ScrollViewer
        {
            Content = tiles,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        library.Children.Add(tilesScroll);
        root.Children.Add(library);

        var detailPanel = new StackPanel { Spacing = 9, Margin = new Thickness(12, 0) };
        var detailTitle = new TextBlock
        {
            FontSize = 16, FontWeight = FontWeight.SemiBold,
            Foreground = EditorTheme.Text
        };
        var detailDescription = new TextBlock
        {
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = EditorTheme.Secondary
        };
        detailPanel.Children.Add(detailTitle);
        detailPanel.Children.Add(detailDescription);

        var previewFrame = new Border
        {
            Background = Brush.Parse("#101927"),
            BorderBrush = Brush.Parse("#44546B"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Child = new Grid
            {
                ClipToBounds = true,
                Children =
                {
                    new Image
                    {
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        RenderTransformOrigin = new RelativePoint(.5, .5,
                            RelativeUnit.Relative)
                    }
                }
            }
        };
        var preview = (Image)((Grid)previewFrame.Child!).Children[0];
        previewFrame.Height = 220;
        detailPanel.Children.Add(previewFrame);
        var playbackLabel = new TextBlock
        {
            Text = "Animated preview · native transform keyframes",
            FontSize = 10, Foreground = EditorTheme.Secondary
        };
        detailPanel.Children.Add(playbackLabel);

        var parameterTitle = new TextBlock
        {
            Text = "EDITABLE PARAMETERS", FontWeight = FontWeight.SemiBold,
            FontSize = 12, Foreground = EditorTheme.Text
        };
        detailPanel.Children.Add(parameterTitle);
        TextBox Field(string label, string defaultValue)
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("125,*"),
                ColumnSpacing = 8
            };
            row.Children.Add(new TextBlock
            {
                Text = label, FontSize = 11,
                Foreground = EditorTheme.Secondary,
                VerticalAlignment = VerticalAlignment.Center
            });
            var box = new TextBox
            {
                Text = defaultValue,
                FontSize = 11
            };
            Grid.SetColumn(box, 1);
            row.Children.Add(box);
            detailPanel.Children.Add(row);
            return box;
        }
        var headline = Field("Main text", "Your title");
        var secondary = Field("Second line", "");
        var font = Field("Font", "Arial");
        var size = Field("Text size (px)", "92");
        var textColor = Field("Text colour", "#FFFFFFFF");
        var panelColor = Field("Panel colour", "#AA101726");
        var accentColor = Field("Shape accent", "#FF42C7D5");
        var length = Field("Duration (seconds)", "4");
        var strengthLabel = new TextBlock
        {
            Text = "Motion strength · 100%", FontSize = 11,
            Foreground = EditorTheme.Secondary
        };
        detailPanel.Children.Add(strengthLabel);
        var strength = new Slider
        {
            Minimum = 0, Maximum = 200, Value = 100
        };
        detailPanel.Children.Add(strength);
        var track = new ComboBox
        {
            ItemsSource = project.Tracks.Take(project.VideoTrackCount)
                .Select(t => t.Name).ToArray(),
            SelectedIndex = SelectedClip() is { IsAudio: false } selected &&
                selected.TrackIndex < project.VideoTrackCount
                ? selected.TrackIndex : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var trackLine = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("125,*"),
            ColumnSpacing = 8
        };
        trackLine.Children.Add(new TextBlock
        {
            Text = "Insert on track", FontSize = 11,
            Foreground = EditorTheme.Secondary,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(track, 1);
        trackLine.Children.Add(track);
        detailPanel.Children.Add(trackLine);
        detailPanel.Children.Add(new TextBlock
        {
            Text = "Duration and track apply when inserting a new title. " +
                "Applying to a selected title retains that clip's length, " +
                "its other effects and source position. Edit detailed shape " +
                "layers, typography or keyframes in the clip inspector.",
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = EditorTheme.Secondary
        });

        var previewButton = new Button
        {
            Content = "Refresh animated preview", Classes = { "ghost" }
        };
        detailPanel.Children.Add(previewButton);
        var applyRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        var insertButton = new Button { Content = "Insert at playhead" };
        var applyButton = new Button
        {
            Content = "Apply to selected title", Classes = { "ghost" }
        };
        applyRow.Children.Add(insertButton);
        applyRow.Children.Add(applyButton);
        detailPanel.Children.Add(applyRow);

        var saveHeading = new TextBlock
        {
            Text = "SAVE & SHARE TEMPLATES",
            FontWeight = FontWeight.SemiBold, FontSize = 12,
            Foreground = EditorTheme.Text
        };
        detailPanel.Children.Add(saveHeading);
        var saveName = Field("Template name", "");
        var saveCategory = Field("Category", "Custom");
        var manageRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal
        };
        Button Management(string label)
        {
            var button = new Button
            {
                Content = label, Margin = new Thickness(0, 0, 6, 5),
                Padding = new Thickness(9, 5), Classes = { "ghost" }
            };
            manageRow.Children.Add(button);
            return button;
        }
        var saveCurrent = Management("Save from selected title");
        var saveEdited = Management("Save customised template");
        var import = Management("Import…");
        var export = Management("Export…");
        var remove = Management("Delete custom");
        detailPanel.Children.Add(manageRow);

        var feedback = new TextBlock
        {
            Text = "Select a template to preview and edit.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = EditorTheme.Secondary
        };
        detailPanel.Children.Add(feedback);
        var right = new ScrollViewer
        {
            Content = detailPanel,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        Grid.SetColumn(right, 1);
        root.Children.Add(right);

        MotionGraphicsTemplate? SelectedTemplate() =>
            all.FirstOrDefault(t => t.Id == selectedId);

        bool SameProject() => ReferenceEquals(_project, project) &&
            project.ActiveSequenceId == sequenceId;

        void Message(string message)
        {
            feedback.Text = message;
            SetStatus(message);
        }

        double ParseNumber(TextBox box, double minimum, double maximum, string name)
        {
            if (!double.TryParse(box.Text, NumberStyles.Float,
                    CultureInfo.CurrentCulture, out var result) &&
                !double.TryParse(box.Text, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out result) ||
                !double.IsFinite(result) || result < minimum || result > maximum)
                throw new InvalidDataException(
                    $"{name} must be from {minimum:0.##} to {maximum:0.##}.");
            return result;
        }

        (TitleGraphic Graphic, double Duration, double Strength) Parameters(
            MotionGraphicsTemplate template)
        {
            var original = template.Graphic;
            var text = (headline.Text ?? "").Trim();
            var sub = (secondary.Text ?? "").Trim();
            if (text.Length == 0)
                throw new InvalidDataException("Enter the primary title text.");
            var full = sub.Length == 0 ? text : text + "\n" + sub;
            var family = (font.Text ?? "").Trim();
            var colour = (textColor.Text ?? "").Trim().ToUpperInvariant();
            var panel = (panelColor.Text ?? "").Trim().ToUpperInvariant();
            var accent = (accentColor.Text ?? "").Trim().ToUpperInvariant();
            if (!GraphicOverlayService.IsColor(colour) ||
                !GraphicOverlayService.IsColor(panel) ||
                !GraphicOverlayService.IsColor(accent))
                throw new InvalidDataException(
                    "Use #RRGGBB or #AARRGGBB for colour fields.");
            var shapes = original.Shapes?.Select((shape, i) =>
                i == 0
                    ? shape.Kind == MotionShapeKind.Line
                        ? shape with { Stroke = accent }
                        : shape with { Fill = accent }
                    : shape).ToArray();
            var graphic = original with
            {
                Text = full, FontFamily = family,
                FontSize = ParseNumber(size, 18, 240, "Font size"),
                Color = colour, PanelColor = panel, Shapes = shapes,
                HighlightWordIndex = -1
            };
            GraphicOverlayService.Validate(graphic);
            return (graphic, ParseNumber(length, .5, 120, "Duration"),
                strength.Value / 100);
        }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(42) };
        var clock = Stopwatch.StartNew();
        MotionGraphicsTemplate? activePreview = null;

        void Animate()
        {
            if (activePreview is not { } template || _motionTemplateWindow != window)
                return;
            var time = clock.Elapsed.TotalSeconds % template.Duration;
            var factor = strength.Value / 100;
            double Value(ClipKeyframeProperty property, double basis)
            {
                var points = template.Keys.Where(k => k.Property == property)
                    .OrderBy(k => k.Time).ToArray();
                var played = ClipKeyframeMath.EvaluateSorted(basis, points, time);
                return basis + (played - basis) * factor;
            }
            var zoom = Value(ClipKeyframeProperty.Zoom, template.Zoom);
            var rotation = Value(ClipKeyframeProperty.Rotation, template.Rotation);
            var x = Value(ClipKeyframeProperty.PositionX, template.PositionX);
            var y = Value(ClipKeyframeProperty.PositionY, template.PositionY);
            preview.RenderTransform = new TransformGroup
            {
                Children =
                {
                    new ScaleTransform(zoom, zoom),
                    new RotateTransform(rotation),
                    new TranslateTransform(x * 350 / 1920, y * 190 / 1080)
                }
            };
            var opacity = 1.0;
            if (template.FadeIn > .001)
                opacity = Math.Min(opacity, time / template.FadeIn);
            if (template.FadeOut > .001)
                opacity = Math.Min(opacity,
                    (template.Duration - time) / template.FadeOut);
            preview.Opacity = Math.Clamp(opacity, 0, 1);
            playbackLabel.Text = $"Animated preview · {time:0.0}s / " +
                $"{template.Duration:0.0}s · zoom {zoom:0.00}×";
        }

        void RefreshPreview()
        {
            var template = SelectedTemplate();
            if (template is null) return;
            try
            {
                var values = Parameters(template);
                using var bytes = new MemoryStream(
                    GraphicOverlayService.RenderTemplateThumbnail(values.Graphic));
                var bitmap = new Bitmap(bytes);
                var old = preview.Source as Bitmap;
                preview.Source = bitmap;
                old?.Dispose();
                // The visible preview uses exactly the same duration-scaled
                // keyframe times and fades as application to the timeline.
                activePreview = template with
                {
                    Duration = values.Duration,
                    FadeIn = template.FadeIn * values.Duration / template.Duration,
                    FadeOut = template.FadeOut * values.Duration / template.Duration,
                    Keys = template.Keys.Select(k => k with
                    {
                        Time = k.Time * values.Duration / template.Duration
                    }).ToArray()
                };
                clock.Restart();
                Animate();
                feedback.Text = "Preview updated. Motion uses the saved keyframes " +
                    "and the current strength setting.";
            }
            catch (Exception ex)
            {
                feedback.Text = "Preview settings: " + ex.Message;
            }
        }

        void SelectTemplate(string id)
        {
            selectedId = id;
            var template = SelectedTemplate();
            if (template is null) return;
            detailTitle.Text = template.Name + (favourites.Contains(id) ? "  ★" : "");
            detailDescription.Text = template.Category + " · " +
                template.Description + (template.MotionOnly
                    ? " Motion-only: applying to a title preserves its artwork." : "");
            var lines = template.Graphic.Text.Split('\n', 2);
            headline.Text = lines[0];
            secondary.Text = lines.Length > 1 ? lines[1] : "";
            font.Text = template.Graphic.FontFamily;
            size.Text = template.Graphic.FontSize.ToString("0.#", CultureInfo.InvariantCulture);
            textColor.Text = template.Graphic.Color;
            panelColor.Text = template.Graphic.PanelColor;
            accentColor.Text = template.Graphic.Shapes is { Count: > 0 } shapes
                ? shapes[0].Kind == MotionShapeKind.Line
                    ? shapes[0].Stroke : shapes[0].Fill
                : "#FF42C7D5";
            length.Text = template.Duration.ToString("0.##", CultureInfo.InvariantCulture);
            strength.Value = 100;
            saveName.Text = template.Name + " Custom";
            saveCategory.Text = template.Category;
            remove.IsEnabled = !template.Id.StartsWith(
                "builtin-", StringComparison.Ordinal) &&
                !template.Id.StartsWith("style-", StringComparison.Ordinal);
            RefreshPreview();
        }

        void RefreshCards()
        {
            if (_motionTemplateWindow != window) return;
            tiles.Children.Clear();
            var query = (search.Text ?? "").Trim();
            var group = category.SelectedItem as string;
            var matches = all.Where(t =>
                (group is null or "All categories" ||
                    (group == "Custom" &&
                        !t.Id.StartsWith("builtin-", StringComparison.Ordinal) &&
                        !t.Id.StartsWith("style-", StringComparison.Ordinal)) ||
                    t.Category.Equals(group, StringComparison.OrdinalIgnoreCase)) &&
                (favouritesOnly.IsChecked != true || favourites.Contains(t.Id)) &&
                (query.Length == 0 ||
                    t.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    t.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    t.Description.Contains(query, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(t => favourites.Contains(t.Id))
                .ThenBy(t => t.Category).ThenBy(t => t.Name)
                .ToArray();
            foreach (var template in matches)
            {
                var id = template.Id;
                var tile = new StackPanel
                {
                    Width = 202, Spacing = 4, Margin = new Thickness(5)
                };
                var artwork = new Image
                {
                    Source = Thumbnail(template),
                    Width = 188, Height = 106,
                    Stretch = Stretch.Uniform
                };
                var button = new Button
                {
                    Content = artwork,
                    Background = Brush.Parse("#182131"),
                    BorderBrush = Brush.Parse(id == selectedId ? "#65BAF6" : "#384658"),
                    BorderThickness = new Thickness(id == selectedId ? 2 : 1),
                    Padding = new Thickness(3),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                button.Click += (_, _) =>
                {
                    SelectTemplate(id);
                    RefreshCards();
                };
                tile.Children.Add(button);
                tile.Children.Add(new TextBlock
                {
                    Text = template.Name, FontWeight = FontWeight.SemiBold,
                    FontSize = 11, Foreground = EditorTheme.Text,
                    MaxWidth = 190
                });
                var bottom = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 5
                };
                bottom.Children.Add(new TextBlock
                {
                    Text = $"{template.Category} · {template.Duration:0.#}s",
                    FontSize = 10, Foreground = EditorTheme.Secondary,
                    VerticalAlignment = VerticalAlignment.Center,
                    Width = 155,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                var star = new Button
                {
                    Content = favourites.Contains(id) ? "★" : "☆",
                    Padding = new Thickness(5, 1),
                    Classes = { "ghost" }
                };
                star.Click += (_, _) =>
                {
                    try
                    {
                        if (!favourites.Add(id)) favourites.Remove(id);
                        MotionGraphicsTemplateLibrary.SaveFavourites(favourites);
                        if (selectedId == id) SelectTemplate(id);
                        RefreshCards();
                    }
                    catch (Exception ex) { Message("Favourites: " + ex.Message); }
                };
                bottom.Children.Add(star);
                tile.Children.Add(bottom);
                tiles.Children.Add(tile);
            }
            if (matches.Length == 0)
                tiles.Children.Add(new TextBlock
                {
                    Text = "No matching templates. Change the search or filters.",
                    Margin = new Thickness(14),
                    Foreground = EditorTheme.Secondary
                });
        }

        void StoreCustom(MotionGraphicsTemplate template)
        {
            var updated = custom.Append(template).ToArray();
            MotionGraphicsTemplateLibrary.SaveCustom(updated);
            custom = updated.ToList();
            all = LibraryItems();
            foreach (var old in thumbnails.Values) old.Dispose();
            thumbnails.Clear();
            SelectTemplate(template.Id);
            RefreshCards();
        }

        search.TextChanged += (_, _) => RefreshCards();
        category.SelectionChanged += (_, _) => RefreshCards();
        favouritesOnly.IsCheckedChanged += (_, _) => RefreshCards();
        previewButton.Click += (_, _) => RefreshPreview();
        strength.ValueChanged += (_, _) =>
        {
            strengthLabel.Text = $"Motion strength · {strength.Value:0}%";
            Animate();
        };
        foreach (var input in new[] {
            headline, secondary, font, size, textColor,
            panelColor, accentColor, length })
            input.LostFocus += (_, _) => RefreshPreview();

        insertButton.Click += (_, _) =>
        {
            try
            {
                if (!SameProject())
                    throw new InvalidOperationException("Reopen the browser for the active project/sequence.");
                var template = SelectedTemplate() ??
                    throw new InvalidOperationException("Select a template.");
                var values = Parameters(template);
                var destination = track.SelectedIndex;
                if (destination < 0 || destination >= project.VideoTrackCount ||
                    project.LockedTracks[destination])
                    throw new InvalidOperationException("Select an unlocked video track.");
                CommitEdit();
                BeginEdit();
                try
                {
                    var clip = project.AddTitle(values.Graphic, destination, project.PlayheadSeconds);
                    MotionGraphicsTemplateLibrary.Apply(clip, template, values.Graphic,
                        values.Duration, values.Strength, project.FrameRate);
                    CommitEdit();
                    Timeline.SelectClips(new[] { clip.Id }, clip.Id);
                    RefreshAfterBatchAttributes();
                    Message($"Inserted editable motion graphic: {template.Name}. " +
                        "Use the title inspector to refine its typography and keys.");
                }
                catch
                {
                    RollBackAttributeEdit();
                    throw;
                }
            }
            catch (Exception ex) { Message("Cannot insert template: " + ex.Message); }
        };

        applyButton.Click += (_, _) =>
        {
            try
            {
                if (!SameProject())
                    throw new InvalidOperationException("Reopen the browser for this sequence.");
                var template = SelectedTemplate() ??
                    throw new InvalidOperationException("Select a template.");
                var clip = SelectedClip();
                if (clip?.Title is null || project.LockedTracks[clip.TrackIndex])
                    throw new InvalidOperationException(
                        "Select an unlocked title clip to apply this template.");
                var values = Parameters(template);
                CommitEdit();
                BeginEdit();
                try
                {
                    MotionGraphicsTemplateLibrary.Apply(clip, template,
                        values.Graphic, clip.Duration, values.Strength,
                        project.FrameRate);
                    CommitEdit();
                    RefreshAfterBatchAttributes();
                    Message("Applied " + template.Name + " to " + clip.Name +
                        ". All changes can be undone in one step.");
                }
                catch
                {
                    RollBackAttributeEdit();
                    throw;
                }
            }
            catch (Exception ex) { Message("Cannot apply template: " + ex.Message); }
        };

        saveCurrent.Click += (_, _) =>
        {
            try
            {
                if (!SameProject())
                    throw new InvalidOperationException("Reopen the browser for this sequence.");
                var clip = SelectedClip() ??
                    throw new InvalidOperationException("Select a title clip first.");
                StoreCustom(MotionGraphicsTemplateLibrary.Capture(clip,
                    saveName.Text ?? "", saveCategory.Text ?? "Custom"));
                Message("Saved reusable artwork and keyframe motion from " +
                    clip.Name + ".");
            }
            catch (Exception ex) { Message("Cannot save title template: " + ex.Message); }
        };

        saveEdited.Click += (_, _) =>
        {
            try
            {
                var original = SelectedTemplate() ??
                    throw new InvalidOperationException("Select a template.");
                var values = Parameters(original);
                var named = (saveName.Text ?? "").Trim();
                var group = (saveCategory.Text ?? "").Trim();
                var scaledKeys = original.Keys.Select(k =>
                {
                    var basis = k.Property switch
                    {
                        ClipKeyframeProperty.PositionX => original.PositionX,
                        ClipKeyframeProperty.PositionY => original.PositionY,
                        ClipKeyframeProperty.Zoom => original.Zoom,
                        _ => original.Rotation
                    };
                    return k with
                    {
                        Time = k.Time * values.Duration / original.Duration,
                        Value = ClipKeyframeMath.ClampValue(k.Property,
                            basis + (k.Value - basis) * values.Strength)
                    };
                }).ToArray();
                var saved = original with
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Name = named, Category = group,
                    Description = "Customised motion graphics template.",
                    Graphic = values.Graphic,
                    Duration = values.Duration,
                    FadeIn = original.FadeIn * values.Duration / original.Duration,
                    FadeOut = original.FadeOut * values.Duration / original.Duration,
                    Keys = scaledKeys,
                    MotionOnly = false
                };
                StoreCustom(saved);
                Message("Customised template saved in your reusable library.");
            }
            catch (Exception ex) { Message("Cannot save custom template: " + ex.Message); }
        };

        remove.Click += (_, _) =>
        {
            var template = SelectedTemplate();
            if (template is null ||
                template.Id.StartsWith("builtin-", StringComparison.Ordinal) ||
                template.Id.StartsWith("style-", StringComparison.Ordinal))
                return;
            try
            {
                var updated = custom.Where(t => t.Id != template.Id).ToArray();
                MotionGraphicsTemplateLibrary.SaveCustom(updated);
                custom = updated.ToList();
                favourites.Remove(template.Id);
                MotionGraphicsTemplateLibrary.SaveFavourites(favourites);
                all = LibraryItems();
                thumbnails.Remove(template.Id, out var old);
                old?.Dispose();
                selectedId = all.First().Id;
                SelectTemplate(selectedId);
                RefreshCards();
                Message("Deleted custom template. Existing clips are unchanged.");
            }
            catch (Exception ex) { Message("Cannot delete template: " + ex.Message); }
        };

        import.Click += async (_, _) =>
        {
            try
            {
                var files = await StorageProvider.OpenFilePickerAsync(
                    new FilePickerOpenOptions
                    {
                        Title = "Import a CrypticVideo motion template",
                        AllowMultiple = false,
                        FileTypeFilter = new[]
                        {
                            new FilePickerFileType("CrypticVideo motion template")
                            {
                                Patterns = new[] { "*.crypticmotion" }
                            }
                        }
                    });
                var path = files.FirstOrDefault()?.TryGetLocalPath();
                if (path is null || _motionTemplateWindow != window) return;
                var loaded = MotionGraphicsTemplateLibrary.Import(path);
                StoreCustom(loaded);
                Message("Imported motion template: " + loaded.Name);
            }
            catch (Exception ex) { Message("Template import failed: " + ex.Message); }
        };

        export.Click += async (_, _) =>
        {
            try
            {
                var template = SelectedTemplate() ??
                    throw new InvalidOperationException("Select a template.");
                var file = await StorageProvider.SaveFilePickerAsync(
                    new FilePickerSaveOptions
                    {
                        Title = "Export motion graphics template",
                        SuggestedFileName = template.Name + ".crypticmotion",
                        DefaultExtension = "crypticmotion",
                        ShowOverwritePrompt = true,
                        FileTypeChoices = new[]
                        {
                            new FilePickerFileType("CrypticVideo motion template")
                            {
                                Patterns = new[] { "*.crypticmotion" }
                            }
                        }
                    });
                var path = file?.TryGetLocalPath();
                if (path is null) return;
                if (!path.EndsWith(".crypticmotion", StringComparison.OrdinalIgnoreCase))
                    path += ".crypticmotion";
                MotionGraphicsTemplateLibrary.Export(template, path);
                Message("Exported reusable motion template: " + path);
            }
            catch (Exception ex) { Message("Template export failed: " + ex.Message); }
        };

        window.Content = root;
        window.Closed += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_motionTemplateWindow, window))
                _motionTemplateWindow = null;
            var currentPreview = preview.Source as Bitmap;
            preview.Source = null;
            currentPreview?.Dispose();
            foreach (var image in thumbnails.Values) image.Dispose();
            thumbnails.Clear();
        };
        timer.Tick += (_, _) => Animate();
        SelectTemplate(selectedId);
        RefreshCards();
        timer.Start();
        _ = window.ShowDialog(this);
    }
}
