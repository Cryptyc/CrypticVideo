using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private StackPanel? _keyingPanel;
    private ComboBox? _keyModePicker;
    private TextBox? _keyColorField;
    private Border? _keyColorSwatch;
    private StackPanel? _keyChromaControls, _keyLumaControls;
    private Slider? _keySimilarity, _keyBlend, _keyDespill;
    private Slider? _keyLumaThreshold, _keyLumaTolerance, _keyLumaSoftness;
    private Slider? _keyEdgeFeather;
    private KeyColorPickerOverlay? _keyColorPicker;
    private string? _keyPickClipId, _keyPickSequenceId;
    private Button? _keyPickButton;

    private Control BuildKeyingPanel()
    {
        var panel = new StackPanel { Spacing = 9 };
        _keyingPanel = panel;
        panel.Children.Add(SectionTitle("ADVANCED KEYING"));
        panel.Children.Add(new TextBlock
        {
            Text = "Remove a background by its colour or brightness. " +
                "Combine with polygon roto masks for precise foreground edges.",
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B8CBE4")
        });
        _keyModePicker = new ComboBox
        {
            ItemsSource = new[]
            {
                "Off — original image", "Chroma key — green / blue screen",
                "Luma key — brightness"
            },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _keyModePicker.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || _keyModePicker.SelectedIndex < 0) return;
            ChangeVideoKey(s => s with
                { Mode = (VideoKeyMode)_keyModePicker.SelectedIndex });
            UpdateKeyModeVisibility();
        };
        panel.Children.Add(_keyModePicker);

        _keyChromaControls = new StackPanel { Spacing = 7 };
        _keyChromaControls.Children.Add(new TextBlock
        {
            Text = "Screen colour", FontSize = 11,
            Foreground = Brush.Parse("#CADFF4")
        });
        var colorRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6
        };
        _keyColorSwatch = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(4),
            Background = Brush.Parse("#00FF00")
        };
        _keyColorField = new TextBox
        {
            Text = "#00FF00", Width = 105, MaxLength = 7
        };
        _keyColorField.LostFocus += (_, _) => ApplyKeyColorText();
        var apply = new Button { Content = "Set colour" };
        apply.Click += (_, _) => ApplyKeyColorText();
        _keyPickButton = new Button { Content = "Pick in viewer" };
        _keyPickButton.Click += (_, _) => ToggleKeyColorPicker();
        colorRow.Children.Add(_keyColorSwatch);
        colorRow.Children.Add(_keyColorField);
        colorRow.Children.Add(apply);
        colorRow.Children.Add(_keyPickButton);
        _keyChromaControls.Children.Add(colorRow);
        _keySimilarity = AddKeySlider(_keyChromaControls, "Similarity", .01, 1, .18,
            value => ChangeVideoKey(s => s with { Similarity = value }));
        _keyBlend = AddKeySlider(_keyChromaControls, "Edge blend", 0, 1, .06,
            value => ChangeVideoKey(s => s with { Blend = value }));
        _keyDespill = AddKeySlider(_keyChromaControls, "Green / blue despill", 0, 1, .4,
            value => ChangeVideoKey(s => s with { Despill = value }));
        panel.Children.Add(_keyChromaControls);

        _keyLumaControls = new StackPanel { Spacing = 7 };
        _keyLumaThreshold = AddKeySlider(_keyLumaControls, "Luma threshold", 0, 1, .5,
            value => ChangeVideoKey(s => s with { LumaThreshold = value }));
        _keyLumaTolerance = AddKeySlider(_keyLumaControls, "Luma tolerance", 0, 1, .1,
            value => ChangeVideoKey(s => s with { LumaTolerance = value }));
        _keyLumaSoftness = AddKeySlider(_keyLumaControls, "Luma softness", 0, 1, .06,
            value => ChangeVideoKey(s => s with { LumaSoftness = value }));
        panel.Children.Add(_keyLumaControls);

        _keyEdgeFeather = AddKeySlider(panel, "Matte edge feather (pixels)", 0, 12, 0,
            value => ChangeVideoKey(s => s with
                { EdgeFeather = (int)Math.Round(value) }));
        panel.Children.Add(new TextBlock
        {
            Text = "Larger similarity removes a wider range of screen colours. " +
                "Despill reduces green/blue reflections; edge feather smooths " +
                "transparency only. Results appear over lower video tracks.",
            FontSize = 10, Foreground = Brush.Parse("#A7BED9"),
            TextWrapping = TextWrapping.Wrap
        });
        UpdateKeyModeVisibility();
        return panel;
    }

    private static Slider AddKeySlider(StackPanel parent, string name,
        double min, double max, double initial, Action<double> onChanged)
    {
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto")
        };
        header.Children.Add(new TextBlock
        {
            Text = name, FontSize = 11,
            Foreground = Brush.Parse("#C4D5E9"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var display = new TextBlock
        {
            Text = initial.ToString("0.###", CultureInfo.InvariantCulture),
            FontSize = 11, Foreground = Brush.Parse("#E4ECFC")
        };
        Grid.SetColumn(display, 1);
        header.Children.Add(display);
        parent.Children.Add(header);
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = initial,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        slider.ValueChanged += (_, _) =>
        {
            display.Text = slider.Value.ToString("0.###", CultureInfo.InvariantCulture);
            onChanged(slider.Value);
        };
        parent.Children.Add(slider);
        return slider;
    }

    private void ChangeVideoKey(
        Func<VideoKeySettings, VideoKeySettings> edit)
    {
        if (_updatingEffects) return;
        var clip = SelectedClip();
        var asset = clip is null ? null : _project.Media.FirstOrDefault(a =>
            a.Id == clip.MediaId);
        if (clip is null || clip.IsAudio || clip.Title is not null ||
            clip.SourceSequenceId is not null ||
            asset is not { HasVideo: true, IsStillImage: false } ||
            _project.LockedTracks[clip.TrackIndex])
            return;
        var updated = edit(clip.VideoKey);
        if (!VideoKeySettings.IsValid(updated) || updated == clip.VideoKey)
            return;
        BeginEffectEdit();
        clip.VideoKey = updated;
        MarkDirty();
        QueueEffectRefresh(clip);
    }

    private void ApplyKeyColorText()
    {
        if (_updatingEffects || _keyColorField is null) return;
        var color = (_keyColorField.Text ?? "").Trim().ToUpperInvariant();
        if (!VideoKeySettings.IsValid(new VideoKeySettings(ScreenColor: color)))
        {
            if (SelectedClip() is { } clip)
                _keyColorField.Text = clip.VideoKey.ScreenColor;
            SetStatus("Key colour must be #RRGGBB (for example #00FF00).");
            return;
        }
        ChangeVideoKey(s => s with { ScreenColor = color });
        if (_keyColorSwatch is not null)
            _keyColorSwatch.Background = Brush.Parse(color);
    }

    private void UpdateKeyModeVisibility()
    {
        var mode = _keyModePicker?.SelectedIndex ?? 0;
        if (_keyChromaControls is not null)
            _keyChromaControls.IsVisible = mode == (int)VideoKeyMode.Chroma;
        if (_keyLumaControls is not null)
            _keyLumaControls.IsVisible = mode == (int)VideoKeyMode.Luma;
        if (_keyEdgeFeather is not null)
            _keyEdgeFeather.IsVisible = mode != (int)VideoKeyMode.Off;
    }

    private void SyncKeyingPanel(TimelineClip? clip, MediaAsset? asset)
    {
        if (_keyingPanel is null) return;
        var applicable = clip is { IsAudio: false, Title: null } &&
            clip.SourceSequenceId is null &&
            asset is { HasVideo: true, IsStillImage: false };
        _keyingPanel.IsVisible = applicable;
        if (!applicable)
        {
            CancelKeyColorPicker();
            return;
        }
        var settings = clip!.VideoKey;
        if (_keyModePicker is not null)
            _keyModePicker.SelectedIndex = (int)settings.Mode;
        if (_keyColorField is not null && !_keyColorField.IsKeyboardFocusWithin)
            _keyColorField.Text = settings.ScreenColor;
        if (_keyColorSwatch is not null)
            _keyColorSwatch.Background = Brush.Parse(settings.ScreenColor);
        void Value(Slider? control, double value)
        {
            if (control is not null) control.Value = value;
        }
        Value(_keySimilarity, settings.Similarity);
        Value(_keyBlend, settings.Blend);
        Value(_keyDespill, settings.Despill);
        Value(_keyLumaThreshold, settings.LumaThreshold);
        Value(_keyLumaTolerance, settings.LumaTolerance);
        Value(_keyLumaSoftness, settings.LumaSoftness);
        Value(_keyEdgeFeather, settings.EdgeFeather);
        var editable = !_project.LockedTracks[clip.TrackIndex];
        foreach (var control in new Control?[]
        {
            _keyModePicker, _keyColorField, _keySimilarity, _keyBlend,
            _keyDespill, _keyLumaThreshold, _keyLumaTolerance,
            _keyLumaSoftness, _keyEdgeFeather, _keyPickButton
        })
            if (control is not null) control.IsEnabled = editable;
        UpdateKeyModeVisibility();
    }

    private void ToggleKeyColorPicker()
    {
        if (_keyColorPicker is null) return;
        if (_keyColorPicker.Active)
        {
            CancelKeyColorPicker();
            return;
        }
        var clip = SelectedClip();
        if (clip is null || clip.IsAudio ||
            _project.LockedTracks[clip.TrackIndex])
            return;
        PausePlayback();
        _keyPickClipId = clip.Id;
        _keyPickSequenceId = _project.ActiveSequenceId;
        _keyColorPicker.Active = true;
        if (_maskOverlay is not null) _maskOverlay.IsHitTestVisible = false;
        if (_keyPickButton is not null) _keyPickButton.Content = "Cancel pick";
        SetStatus("Click the green/blue backdrop in the viewer to sample its colour.");
    }

    private void CancelKeyColorPicker()
    {
        if (_keyColorPicker is not null) _keyColorPicker.Active = false;
        if (_maskOverlay is not null)
            _maskOverlay.IsHitTestVisible = _maskOverlay.Editable;
        if (_keyPickButton is not null) _keyPickButton.Content = "Pick in viewer";
        _keyPickClipId = null;
        _keyPickSequenceId = null;
    }

    private async Task SampleKeyColorAsync(double x, double y)
    {
        var id = _keyPickClipId;
        var sequence = _keyPickSequenceId;
        var project = _project;
        var clip = project.Clips.FirstOrDefault(c => c.Id == id);
        var source = clip is null ? null :
            project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
        CancelKeyColorPicker();
        if (clip is null || source is null || source.IsMissing ||
            sequence != project.ActiveSequenceId) return;
        try
        {
            // Sample the unkeyed source, not the composited preview, so the
            // eyedropper cannot accidentally pick a lower timeline layer.
            var raw = await TimelineMediaDecoder.ReadVideoFrameAsync(
                source.FilePath, clip.SourceIn +
                Math.Clamp(project.PlayheadSeconds - clip.Start, 0, clip.Duration),
                CancellationToken.None);
            if (_closing || !ReferenceEquals(project, _project) ||
                project.ActiveSequenceId != sequence ||
                !project.Clips.Contains(clip)) return;
            var px = Math.Clamp((int)(x * TimelineMediaDecoder.ThumbnailWidth),
                0, TimelineMediaDecoder.ThumbnailWidth - 1);
            var py = Math.Clamp((int)(y * TimelineMediaDecoder.ThumbnailHeight),
                0, TimelineMediaDecoder.ThumbnailHeight - 1);
            var offset = (py * TimelineMediaDecoder.ThumbnailWidth + px) * 4;
            var color = $"#{raw[offset + 2]:X2}{raw[offset + 1]:X2}{raw[offset]:X2}";
            if (SelectedClip()?.Id != clip.Id)
            {
                SetStatus("Key colour sample discarded because selection changed.");
                return;
            }
            ChangeVideoKey(s => s with
            {
                ScreenColor = color, Mode = VideoKeyMode.Chroma
            });
            UpdateInspector();
            SetStatus("Sampled backdrop colour " + color +
                ". Adjust similarity and despill to refine the matte.");
        }
        catch (Exception ex)
        {
            if (!_closing) SetStatus("Cannot sample source colour: " + ex.Message);
        }
    }
}
