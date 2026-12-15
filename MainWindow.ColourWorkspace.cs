using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Dedicated grading workflow: its controls edit the SAME immutable
/// ColorGrade record exposed by the ordinary inspector. All changes
/// use the existing effect undo/preview/export pipeline.
/// </summary>
public partial class MainWindow
{
    private bool _colourWorkspaceVisible;
    private VideoScopesView? _videoScopes;
    private ComboBox? _workspaceLookPicker;
    private CheckBox? _workspaceGradeEnabled;
    private TextBlock? _workspaceGradeHint;
    private TextBlock? _workspaceLutName;
    private Button? _workspaceRemoveLut, _workspaceImportLut,
        _workspaceResetCurves, _workspaceResetAdvanced, _workspaceResetGrade;
    private ComboBox? _workspaceCurveChannel;
    private ColorCurvesView? _workspaceCurve;
    private readonly Dictionary<string, (Slider Slider, TextBlock Label, Func<ColorGrade, double> Read)>
        _workspaceGradeSliders = new();
    private readonly Dictionary<int, (ColorWheelView Wheel, Slider Level, TextBlock Value)>
        _workspaceWheels = new();
    private int _lastScopeFrame = -1;

    private Control BuildColorWorkspacePanel()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("44,*") };
        var header = new Border
        {
            Background = Brush.Parse("#202632"),
            Child = new TextBlock
            {
                Text = "COLOUR GRADING", FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse("#E7EEF9"), Margin = new Thickness(13, 13)
            }
        };
        root.Children.Add(header);
        var body = new StackPanel { Spacing = 10, Margin = new Thickness(12) };
        _workspaceGradeHint = new TextBlock
        {
            Text = "Select an unlocked video clip to grade.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B5C7DF"), FontSize = 11
        };
        body.Children.Add(_workspaceGradeHint);
        var autoMatch = new Button
        {
            Content = "Match colours to reference clip…",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        ToolTip.SetTip(autoMatch,
            "Analyse several frames from two or more Rec.709 clips, then " +
            "match exposure, contrast, saturation and white balance. " +
            "Selected clips are updated together in one undo step.");
        autoMatch.Click += MatchColours_Click;
        body.Children.Add(autoMatch);
        body.Children.Add(BuildHdrColourPanel());

        var look = new ComboBox { ItemsSource = Enum.GetNames<ColorLook>(), MinWidth = 128 };
        _workspaceLookPicker = look;
        look.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || look.SelectedIndex < 0) return;
            var clip = ColorTarget();
            if (clip is null) return;
            var preset = (ColorLook)look.SelectedIndex;
            if (preset == clip.Grade.Look) return;
            var grade = preset == ColorLook.Custom
                ? clip.Grade with { Look = ColorLook.Custom }
                : ColorGrade.FromLook(preset, clip.Grade.Enabled) with
                {
                    Curves = clip.Grade.Curves,
                    Wheels = clip.Grade.Wheels,
                    CubeLutPath = clip.Grade.CubeLutPath,
                    Secondary = clip.Grade.Secondary,
                    AdditionalSecondaries = clip.Grade.AdditionalSecondaries
                };
            ApplyWorkspaceGrade(clip, grade);
        };
        var lookLine = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        lookLine.Children.Add(new TextBlock
        {
            Text = "Look preset", FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(look, 1);
        lookLine.Children.Add(look);
        body.Children.Add(lookLine);

        _workspaceGradeEnabled = new CheckBox { Content = "Enable grade", IsChecked = true };
        _workspaceGradeEnabled.IsCheckedChanged += (_, _) =>
        {
            var clip = ColorTarget();
            if (clip is null || _updatingEffects) return;
            SetWorkspaceGrade(g => g with
            {
                Enabled = _workspaceGradeEnabled.IsChecked == true
            });
        };
        body.Children.Add(_workspaceGradeEnabled);
        _workspaceResetGrade = new Button { Content = "Reset complete grade" };
        _workspaceResetGrade.Click += (_, _) =>
        {
            var clip = ColorTarget();
            if (clip is not null)
                ApplyWorkspaceGrade(clip, new ColorGrade());
        };
        body.Children.Add(_workspaceResetGrade);

        body.Children.Add(SectionTitle("PRIMARY CORRECTION"));
        AddWorkspaceSlider(body, "Exposure", -2, 2, g => g.Exposure,
            (g, v) => g with { Exposure = v });
        AddWorkspaceSlider(body, "Contrast", .5, 1.5, g => g.Contrast,
            (g, v) => g with { Contrast = v });
        AddWorkspaceSlider(body, "Saturation", 0, 2, g => g.Saturation,
            (g, v) => g with { Saturation = v });
        AddWorkspaceSlider(body, "Vibrance", -1, 1, g => g.Vibrance,
            (g, v) => g with { Vibrance = v });
        AddWorkspaceSlider(body, "Gamma", .5, 2, g => g.Gamma,
            (g, v) => g with { Gamma = v });
        AddWorkspaceSlider(body, "Temperature", -1, 1, g => g.Temperature,
            (g, v) => g with { Temperature = v });
        AddWorkspaceSlider(body, "Tint", -1, 1, g => g.Tint,
            (g, v) => g with { Tint = v });
        AddWorkspaceSlider(body, "Shadows", -1, 1, g => g.Shadows,
            (g, v) => g with { Shadows = v });
        AddWorkspaceSlider(body, "Highlights", -1, 1, g => g.Highlights,
            (g, v) => g with { Highlights = v });

        body.Children.Add(SectionTitle("LIFT · GAMMA · GAIN WHEELS"));
        for (var i = 0; i < 3; i++)
        {
            var wheelIndex = i;
            var name = new[] { "Lift / shadows", "Gamma / midtones",
                "Gain / highlights" }[i];
            body.Children.Add(new TextBlock
            {
                Text = name, FontSize = 11, FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse("#D6E5F8")
            });
            var wheel = new ColorWheelView();
            var level = new Slider
            {
                Minimum = -1, Maximum = 1, Value = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var value = new TextBlock
            {
                Text = "0", FontSize = 11, Width = 44,
                Foreground = Brush.Parse("#D4E4F8"),
                VerticalAlignment = VerticalAlignment.Center
            };
            wheel.Changed += (x, y) => SetWorkspaceGrade(grade =>
            {
                var wheels = grade.Wheels ?? new ThreeWayWheels();
                var current = wheels.Get(wheelIndex);
                return grade with
                {
                    Wheels = wheels.With(wheelIndex,
                        current with { X = x, Y = y })
                };
            });
            level.ValueChanged += (_, _) =>
            {
                value.Text = level.Value.ToString("0.00");
                SetWorkspaceGrade(grade =>
                {
                    var wheels = grade.Wheels ?? new ThreeWayWheels();
                    return grade with
                    {
                        Wheels = wheels.With(wheelIndex,
                            wheels.Get(wheelIndex) with { Level = level.Value })
                    };
                });
            };
            var wheelRow = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8,
                Children =
                {
                    wheel,
                    new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        Spacing = 4, Width = 125,
                        Children =
                        {
                            new TextBlock
                            {
                                Text = "Luminance", FontSize = 10,
                                Foreground = Brush.Parse("#B7C9E1")
                            },
                            level, value
                        }
                    }
                }
            };
            body.Children.Add(wheelRow);
            _workspaceWheels[i] = (wheel, level, value);
        }

        body.Children.Add(SectionTitle("MASTER / RGB CURVES"));
        _workspaceCurveChannel = new ComboBox
        {
            ItemsSource = new[] { "Master / all", "Red", "Green", "Blue" },
            SelectedIndex = 0
        };
        _workspaceCurve = new ColorCurvesView();
        _workspaceCurveChannel.SelectionChanged += (_, _) =>
        {
            if (_workspaceCurve is not null)
                _workspaceCurve.Channel =
                    Math.Max(0, _workspaceCurveChannel.SelectedIndex);
        };
        _workspaceCurve.Changed += curves => SetWorkspaceGrade(
            grade => grade with { Curves = curves });
        var resetCurves = new Button { Content = "Reset curves" };
        _workspaceResetCurves = resetCurves;
        resetCurves.Click += (_, _) =>
        {
            var clip = ColorTarget();
            if (clip is not null)
                ApplyWorkspaceGrade(clip, clip.Grade with { Curves = null });
        };
        body.Children.Add(_workspaceCurveChannel);
        body.Children.Add(_workspaceCurve);
        body.Children.Add(resetCurves);
        body.Children.Add(new TextBlock
        {
            Text = "Drag the three curve handles vertically. Fixed input points " +
                "prevent invalid or inverted output curves.",
            Foreground = Brush.Parse("#AFC2DB"), TextWrapping = TextWrapping.Wrap,
            FontSize = 10
        });

        body.Children.Add(BuildSecondaryColourPanel());

        body.Children.Add(SectionTitle("3D LUT · .CUBE"));
        _workspaceLutName = new TextBlock
        {
            Text = "No LUT selected", TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B8CCE3"), FontSize = 11
        };
        body.Children.Add(_workspaceLutName);
        var import = new Button { Content = "Import .cube LUT" };
        _workspaceImportLut = import;
        import.Click += ImportCubeLut_Click;
        _workspaceRemoveLut = new Button { Content = "Remove LUT" };
        _workspaceRemoveLut.Click += (_, _) =>
        {
            var clip = ColorTarget();
            if (clip is not null && clip.Grade.CubeLutPath is not null)
                ApplyWorkspaceGrade(clip, clip.Grade with { CubeLutPath = null });
        };
        body.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children = { import, _workspaceRemoveLut }
        });
        var resetAdvanced = new Button { Content = "Reset curves, wheels, secondary and LUT" };
        _workspaceResetAdvanced = resetAdvanced;
        resetAdvanced.Click += (_, _) =>
        {
            var clip = ColorTarget();
            if (clip is not null)
                ApplyWorkspaceGrade(clip, clip.Grade with
                {
                    Curves = null, Wheels = null, CubeLutPath = null, Secondary = null, AdditionalSecondaries = null
                });
        };
        body.Children.Add(resetAdvanced);

        var scroll = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        return PanelFrame("color", root);
    }

    private Control BuildVideoScopesPanel()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("44,Auto,*,Auto") };
        root.Children.Add(new Border
        {
            Background = Brush.Parse("#202632"),
            Child = new TextBlock
            {
                Text = "LIVE VIDEO SCOPES", FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse("#E7EEF9"),
                Margin = new Thickness(12, 13)
            }
        });
        var picker = new ComboBox
        {
            ItemsSource = new[] { "All scopes", "RGB histogram",
                "Luma waveform", "Vectorscope (UV)", "RGB parade" },
            SelectedIndex = 0, Margin = new Thickness(10, 9)
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (_videoScopes is not null)
                _videoScopes.Mode = (ScopeDisplayMode)Math.Max(0,
                    picker.SelectedIndex);
        };
        Grid.SetRow(picker, 1);
        root.Children.Add(picker);
        _videoScopes = new VideoScopesView
        {
            Mode = ScopeDisplayMode.All, MinHeight = 180
        };
        Grid.SetRow(_videoScopes, 2);
        root.Children.Add(_videoScopes);
        var note = new TextBlock
        {
            Text = "Analysing the composited 8-bit preview (BT.709 chroma " +
                "approximation), sampled up to 10×/s. Not HDR scopes.",
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B0C1D9"),
            Margin = new Thickness(12, 8)
        };
        Grid.SetRow(note, 3);
        root.Children.Add(note);
        _professionalScopesNote = note;
        RefreshProfessionalScopesStatus();
        return PanelFrame("scopes", root);
    }

    private void AddWorkspaceSlider(StackPanel body, string title,
        double minimum, double maximum, Func<ColorGrade, double> read,
        Func<ColorGrade, double, ColorGrade> update)
    {
        var slider = new Slider
        {
            Minimum = minimum, Maximum = maximum,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var label = new TextBlock
        {
            Text = "0.00", Width = 46, TextAlignment = TextAlignment.Right,
            FontSize = 11, Foreground = Brush.Parse("#D9E8F8")
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(slider);
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        body.Children.Add(new TextBlock
        {
            Text = title, FontSize = 11,
            Foreground = Brush.Parse("#C4D4E9")
        });
        body.Children.Add(row);
        _workspaceGradeSliders[title] = (slider, label, read);
        slider.ValueChanged += (_, _) =>
        {
            label.Text = slider.Value.ToString("0.00");
            SetWorkspaceGrade(grade => update(grade, slider.Value));
        };
    }

    private TimelineClip? ColorTarget()
    {
        var clip = SelectedClip();
        return clip is { IsAudio: false, Title: null } &&
            !_project.LockedTracks[clip.TrackIndex] ? clip : null;
    }

    private void SetWorkspaceGrade(Func<ColorGrade, ColorGrade> transform)
    {
        if (_updatingEffects || _syncSecondaryControls) return;
        var clip = ColorTarget();
        if (clip is null) return;
        var previous = clip.Grade;
        var next = transform(previous);
        if (next == clip.Grade) return;
        BeginEffectEdit();
        clip.Grade = next with { Look = ColorLook.Custom };
        if (next.Secondary != previous.Secondary || next.AdditionalSecondaries != previous.AdditionalSecondaries)
            SyncSecondaryColourPanel(clip.Grade, true);
        MarkDirty();
        QueueEffectRefresh(clip);
    }

    private void ApplyWorkspaceGrade(TimelineClip clip, ColorGrade grade)
    {
        if (ColorTarget() != clip || grade == clip.Grade) return;
        BeginEdit();
        clip.Grade = grade;
        CommitEdit();
        UpdateInspector();
        QueueEffectRefresh(clip);
    }

    private async void ImportCubeLut_Click(object? sender, RoutedEventArgs e)
    {
        var clip = ColorTarget();
        if (clip is null) return;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import a 3D .cube colour LUT",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("3D colour LUT")
                    {
                        Patterns = new[] { "*.cube" }
                    }
                }
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrEmpty(path)) return;
            await Task.Run(() => CubeLutService.Validate(path));
            if (!_project.Clips.Contains(clip)) return;
            ApplyWorkspaceGrade(clip,
                clip.Grade with { CubeLutPath = Path.GetFullPath(path) });
            SetStatus("3D colour LUT imported: " + Path.GetFileName(path));
        }
        catch (Exception ex)
        {
            SetStatus("Unable to import .cube LUT: " + ex.Message);
        }
    }

    private void SyncColorWorkspaceControls(TimelineClip? selected)
    {
        SyncHdrControls();
        if (_workspaceLookPicker is null) return;
        var clip = selected is { IsAudio: false, Title: null } ? selected : null;
        var grade = clip?.Grade ?? new ColorGrade();
        var editable = clip is not null && !_project.LockedTracks[clip.TrackIndex];

        _workspaceGradeHint!.Text = clip is null
            ? "Select a video clip on the timeline to edit its grade."
            : editable ? "Editing " + clip.Name :
                "Track locked. Unlock it to change the grade.";
        _workspaceLookPicker.IsEnabled = editable;
        _workspaceLookPicker.SelectedIndex = (int)grade.Look;
        if (_workspaceGradeEnabled is not null)
        {
            _workspaceGradeEnabled.IsEnabled = editable;
            _workspaceGradeEnabled.IsChecked = grade.Enabled;
        }
        foreach (var controls in _workspaceGradeSliders.Values)
        {
            var value = controls.Read(grade);
            controls.Slider.IsEnabled = editable;
            controls.Slider.Value = value;
            controls.Label.Text = value.ToString("0.00");
        }
        SyncSecondaryColourPanel(grade, editable);
        var wheels = grade.Wheels ?? new ThreeWayWheels();
        foreach (var (index, controls) in _workspaceWheels)
        {
            var value = wheels.Get(index);
            controls.Wheel.IsEnabled = editable;
            controls.Wheel.SetValue(value.X, value.Y);
            controls.Level.IsEnabled = editable;
            controls.Level.Value = value.Level;
            controls.Value.Text = value.Level.ToString("0.00");
        }
        if (_workspaceCurve is not null)
        {
            _workspaceCurve.Curves = grade.Curves ?? new RgbCurves();
            _workspaceCurve.IsEnabled = editable;
        }
        if (_workspaceCurveChannel is not null)
            _workspaceCurveChannel.IsEnabled = editable;
        if (_workspaceLutName is not null)
            _workspaceLutName.Text = grade.CubeLutPath is { Length: > 0 } path
                ? Path.GetFileName(path) : "No LUT selected";
        if (_workspaceRemoveLut is not null)
            _workspaceRemoveLut.IsEnabled = editable &&
                !string.IsNullOrEmpty(grade.CubeLutPath);
        if (_workspaceImportLut is not null)
            _workspaceImportLut.IsEnabled = editable;
        if (_workspaceResetCurves is not null)
            _workspaceResetCurves.IsEnabled = editable &&
                !(grade.Curves?.IsNeutral ?? true);
        if (_workspaceResetAdvanced is not null)
            _workspaceResetAdvanced.IsEnabled = editable &&
                (!(grade.Curves?.IsNeutral ?? true) ||
                 !(grade.Wheels?.IsNeutral ?? true) ||
                 grade.Secondary is not null || grade.AdditionalSecondaries is not null ||
                 !string.IsNullOrEmpty(grade.CubeLutPath));
        if (_workspaceResetGrade is not null)
            _workspaceResetGrade.IsEnabled = editable &&
                grade != new ColorGrade();
    }

    private void UpdateVideoScopes(PreviewFrame frame)
    {
        RefreshProfessionalScopesStatus();
        if ((HasEligibleHdrFirstPlan() && _embeddedHdr!.ShowingHdr) || ProfessionalGpuDisplayActive() ||
            !_colourWorkspaceVisible || _videoScopes is null) return;
        var current = (int)Math.Round(frame.TimelineTime * _project.FrameRate);
        if (frame.Generation >= 0)
        {
            if (current == _lastScopeFrame ||
                (_lastScopeFrame >= 0 && Math.Abs(current - _lastScopeFrame) < 3))
                return;
        }
        _lastScopeFrame = current;
        // Analyse only the sequence canvas, not letterbox/pillarbox bars.
        const int frameWidth = FfmpegMediaService.PreviewWidth;
        const int frameHeight = FfmpegMediaService.PreviewHeight;
        var (width, height) = _project.SequenceSettings.FitWithin(frameWidth, frameHeight);
        var pixels = frame.Pixels;
        if (width != frameWidth || height != frameHeight)
        {
            var left = (frameWidth - width) / 2;
            var top = (frameHeight - height) / 2;
            pixels = new byte[width * height * 4];
            for (var row = 0; row < height; row++)
                Buffer.BlockCopy(frame.Pixels, ((top + row) * frameWidth + left) * 4,
                    pixels, row * width * 4, width * 4);
        }
        _videoScopes.Update(ColorScopeAnalyzer.Analyze(pixels, width, height));
    }
}
