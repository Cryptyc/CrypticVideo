using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Persistent user preferences for timeline rendering and exports.</summary>
internal sealed class OptionsWindow : Window
{
    public OptionsWindow(EditorSettings initial)
    {
        Title = "Options — CrypticVideo";
        Width = 520;
        Height = 380;
        MinWidth = 430;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#171B24");

        var thumbnails = new ComboBox
        {
            ItemsSource = new[]
            {
                "First frame only (recommended, fastest)",
                "Filmstrip (thumbnails throughout every clip)",
                "None (no video thumbnails)"
            },
            SelectedIndex = (int)initial.Thumbnails,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var encoding = new ComboBox
        {
            ItemsSource = new[]
            {
                "Hardware accelerated (GPU first, software fallback)",
                "Software encoding (CPU only)"
            },
            SelectedIndex = (int)initial.ExportEncoding,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var save = new Button { Content = "Save options", MinWidth = 110 };
        var cancel = new Button { Content = "Cancel", MinWidth = 90 };
        save.Click += (_, _) => Close(new EditorSettings(
            (TimelineThumbnailMode)thumbnails.SelectedIndex,
            (ExportEncodingPreference)encoding.SelectedIndex));
        cancel.Click += (_, _) => Close(null);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 9,
            Children = { cancel, save }
        };
        var content = new StackPanel
        {
            Spacing = 13,
            Margin = new Thickness(22, 20),
            Children =
            {
                new TextBlock
                {
                    Text = "TIMELINE THUMBNAILS", FontSize = 11,
                    FontWeight = FontWeight.Bold,
                    Foreground = Brush.Parse("#A5BFF2")
                },
                thumbnails,
                new TextBlock
                {
                    Text = "First frame decodes one image at each clip's trim-in. " +
                           "Filmstrip restores the previous repeated thumbnail view. " +
                           "None disables video thumbnail decoding. Waveforms remain visible.",
                    TextWrapping = TextWrapping.Wrap, FontSize = 11,
                    Foreground = Brush.Parse("#9DA8BA")
                },
                new TextBlock
                {
                    Text = "DEFAULT VIDEO EXPORT ENCODING", FontSize = 11,
                    FontWeight = FontWeight.Bold, Margin = new Thickness(0, 8, 0, 0),
                    Foreground = Brush.Parse("#A5BFF2")
                },
                encoding,
                new TextBlock
                {
                    Text = "Hardware mode checks your GPU and falls back to software if " +
                           "needed. Software mode never requests GPU encoding. " +
                           "You can override either choice for an individual export.",
                    TextWrapping = TextWrapping.Wrap, FontSize = 11,
                    Foreground = Brush.Parse("#9DA8BA")
                },
                buttons
            }
        };
        Content = content;
    }
}
