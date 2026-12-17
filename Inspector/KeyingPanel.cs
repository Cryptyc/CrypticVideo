using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Inspector;

/// <summary>
/// The inspector's ADVANCED KEYING section: chroma and luma keys with screen
/// colour, similarity, blend, despill, luma range and matte feather. The
/// viewer eyedropper behind "Pick in viewer" belongs to the editor, which
/// owns the preview surface (see <see cref="IClipEditHost.ToggleKeyColorPicker"/>).
/// Shown only for video clips with moving footage.
/// </summary>
internal sealed class KeyingPanel : UserControl
{
    private const string PickLabel = "Pick in viewer", CancelPickLabel = "Cancel pick";

    private readonly IClipEditHost _host;
    private readonly ComboBox _mode;
    private readonly TextBox _colorField;
    private readonly Border _colorSwatch;
    private readonly StackPanel _chromaControls, _lumaControls;
    private readonly Slider _similarity, _blend, _despill;
    private readonly Slider _lumaThreshold, _lumaTolerance, _lumaSoftness;
    private readonly Slider _edgeFeather;
    private readonly Button _pick;

    public KeyingPanel(IClipEditHost host)
    {
        _host = host;
        var panel = new StackPanel { Spacing = 9 };
        panel.Children.Add(InspectorUi.SectionTitle("ADVANCED KEYING"));
        panel.Children.Add(new TextBlock
        {
            Text = "Remove a background by its colour or brightness. " +
                "Combine with polygon roto masks for precise foreground edges.",
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B8CBE4")
        });
        _mode = new ComboBox
        {
            ItemsSource = new[]
            {
                "Off — original image", "Chroma key — green / blue screen",
                "Luma key — brightness"
            },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _mode.SelectionChanged += (_, _) =>
        {
            if (_host.IsSyncing || _mode.SelectedIndex < 0) return;
            Change(s => s with { Mode = (VideoKeyMode)_mode.SelectedIndex });
            UpdateModeVisibility();
        };
        panel.Children.Add(_mode);

        _chromaControls = new StackPanel { Spacing = 7 };
        _chromaControls.Children.Add(new TextBlock
        {
            Text = "Screen colour", FontSize = 11,
            Foreground = Brush.Parse("#CADFF4")
        });
        var colorRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6
        };
        _colorSwatch = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(4),
            Background = Brush.Parse("#00FF00")
        };
        _colorField = new TextBox
        {
            Text = "#00FF00", Width = 105, MaxLength = 7
        };
        _colorField.LostFocus += (_, _) => ApplyColorText();
        var apply = new Button { Content = "Set colour" };
        apply.Click += (_, _) => ApplyColorText();
        _pick = new Button { Content = PickLabel };
        _pick.Click += (_, _) => _host.ToggleKeyColorPicker();
        colorRow.Children.Add(_colorSwatch);
        colorRow.Children.Add(_colorField);
        colorRow.Children.Add(apply);
        colorRow.Children.Add(_pick);
        _chromaControls.Children.Add(colorRow);
        _similarity = AddSlider(_chromaControls, "Similarity", .01, 1, .18,
            value => Change(s => s with { Similarity = value }), s => s.Similarity);
        _blend = AddSlider(_chromaControls, "Edge blend", 0, 1, .06,
            value => Change(s => s with { Blend = value }), s => s.Blend);
        _despill = AddSlider(_chromaControls, "Green / blue despill", 0, 1, .4,
            value => Change(s => s with { Despill = value }), s => s.Despill);
        panel.Children.Add(_chromaControls);

        _lumaControls = new StackPanel { Spacing = 7 };
        _lumaThreshold = AddSlider(_lumaControls, "Luma threshold", 0, 1, .5,
            value => Change(s => s with { LumaThreshold = value }), s => s.LumaThreshold);
        _lumaTolerance = AddSlider(_lumaControls, "Luma tolerance", 0, 1, .1,
            value => Change(s => s with { LumaTolerance = value }), s => s.LumaTolerance);
        _lumaSoftness = AddSlider(_lumaControls, "Luma softness", 0, 1, .06,
            value => Change(s => s with { LumaSoftness = value }), s => s.LumaSoftness);
        panel.Children.Add(_lumaControls);

        _edgeFeather = AddSlider(panel, "Matte edge feather (pixels)", 0, 12, 0,
            value => Change(s => s with { EdgeFeather = (int)Math.Round(value) }), s => s.EdgeFeather);
        panel.Children.Add(new TextBlock
        {
            Text = "Larger similarity removes a wider range of screen colours. " +
                "Despill reduces green/blue reflections; edge feather smooths " +
                "transparency only. Results appear over lower video tracks.",
            FontSize = 10, Foreground = Brush.Parse("#A7BED9"),
            TextWrapping = TextWrapping.Wrap
        });
        UpdateModeVisibility();
        Content = panel;
    }

    private Slider AddSlider(StackPanel parent, string name,
        double min, double max, double initial, Action<double> onChanged, Func<VideoKeySettings, double> read)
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
        var slider = new Slider
        {
            Minimum = min, Maximum = max, Value = initial,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var display = InspectorNumericEntry.ForSlider(slider, name, "",
            target: () => InspectorNumericEntry.ClipTarget(_host),
            read: () => _host.SelectedClip is { } clip ? read(clip.VideoKey) : null,
            write: onChanged, canWrite: () => !_host.IsSyncing);
        Grid.SetColumn(display, 1);
        header.Children.Add(display);
        var row = new StackPanel { Spacing = 3 };
        row.Children.Add(header); row.Children.Add(slider); parent.Children.Add(row);
        slider.PropertyChanged += (_, e) => { if (e.Property == Control.IsVisibleProperty) row.IsVisible = slider.IsVisible; };
        return slider;
    }

    /// <summary>Copy the clip's key into the controls. Call while the host is syncing.</summary>
    public void Sync(TimelineClip? clip)
    {
        var project = _host.Project;
        var asset = clip is null ? null :
            project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        var applicable = clip is { IsAudio: false, Title: null } &&
            clip.SourceSequenceId is null &&
            asset is { HasVideo: true, IsStillImage: false };
        IsVisible = applicable;
        if (!applicable)
        {
            foreach (var slider in new[] { _similarity, _blend, _despill, _lumaThreshold, _lumaTolerance, _lumaSoftness, _edgeFeather })
                InspectorNumericEntry.Refresh(slider);
            _host.CancelKeyColorPicker();
            return;
        }
        var settings = clip!.VideoKey;
        _mode.SelectedIndex = (int)settings.Mode;
        if (!_colorField.IsKeyboardFocusWithin)
            _colorField.Text = settings.ScreenColor;
        _colorSwatch.Background = Brush.Parse(settings.ScreenColor);
        _similarity.Value = settings.Similarity;
        _blend.Value = settings.Blend;
        _despill.Value = settings.Despill;
        _lumaThreshold.Value = settings.LumaThreshold;
        _lumaTolerance.Value = settings.LumaTolerance;
        _lumaSoftness.Value = settings.LumaSoftness;
        _edgeFeather.Value = settings.EdgeFeather;
        var editable = !project.LockedTracks[clip.TrackIndex];
        foreach (var control in new Control[]
        {
            _mode, _colorField, _similarity, _blend, _despill, _lumaThreshold,
            _lumaTolerance, _lumaSoftness, _edgeFeather, _pick
        })
            control.IsEnabled = editable;
        foreach (var slider in new[] { _similarity, _blend, _despill, _lumaThreshold, _lumaTolerance, _lumaSoftness, _edgeFeather })
            InspectorNumericEntry.Refresh(slider);
        ShowPicking(_host.IsPickingKeyColor);
        UpdateModeVisibility();
    }

    /// <summary>The viewer eyedropper was armed or disarmed.</summary>
    public void ShowPicking(bool picking) =>
        _pick.Content = picking ? CancelPickLabel : PickLabel;

    /// <summary>Use a colour sampled by the viewer eyedropper as the chroma key.</summary>
    public void ApplySampledColor(string color) =>
        Change(s => s with { ScreenColor = color, Mode = VideoKeyMode.Chroma });

    private void UpdateModeVisibility()
    {
        var mode = _mode.SelectedIndex;
        _chromaControls.IsVisible = mode == (int)VideoKeyMode.Chroma;
        _lumaControls.IsVisible = mode == (int)VideoKeyMode.Luma;
        _edgeFeather.IsVisible = mode != (int)VideoKeyMode.Off;
    }

    private void ApplyColorText()
    {
        if (_host.IsSyncing) return;
        var color = (_colorField.Text ?? "").Trim().ToUpperInvariant();
        if (!VideoKeySettings.IsValid(new VideoKeySettings(ScreenColor: color)))
        {
            if (_host.SelectedClip is { } clip)
                _colorField.Text = clip.VideoKey.ScreenColor;
            _host.SetStatus("Key colour must be #RRGGBB (for example #00FF00).");
            return;
        }
        Change(s => s with { ScreenColor = color });
        _colorSwatch.Background = Brush.Parse(color);
    }

    /// <summary>Apply a key change to the selected clip, coalescing slider drags into one undo step.</summary>
    private void Change(Func<VideoKeySettings, VideoKeySettings> edit)
    {
        if (_host.IsSyncing) return;
        var project = _host.Project;
        var clip = _host.SelectedClip;
        var asset = clip is null ? null : project.Media.FirstOrDefault(a =>
            a.Id == clip.MediaId);
        if (clip is null || clip.IsAudio || clip.Title is not null ||
            clip.SourceSequenceId is not null ||
            asset is not { HasVideo: true, IsStillImage: false } ||
            project.LockedTracks[clip.TrackIndex])
            return;
        var updated = edit(clip.VideoKey);
        if (!VideoKeySettings.IsValid(updated) || updated == clip.VideoKey)
            return;
        _host.BeginEffectEdit();
        clip.VideoKey = updated;
        _host.MarkDirty();
        _host.ClipChanged(clip);
    }
}
