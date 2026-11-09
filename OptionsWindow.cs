using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
        Height = 535;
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
        var renderCache = new CheckBox
        {
            Content = "Enable automatic background preview rendering",
            IsChecked = initial.BackgroundRenderEnabled
        };
        var cacheLimit = new ComboBox
        {
            ItemsSource = new[] { "512 MB", "2 GB (recommended)", "8 GB" },
            SelectedIndex = initial.RenderCacheMegabytes switch
            {
                512 => 0, 8192 => 2, _ => 1
            },
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var save = new Button { Content = "Save options", MinWidth = 110 };
        var cancel = new Button { Content = "Cancel", MinWidth = 90 };
        save.Click += (_, _) => Close(new EditorSettings(
            (TimelineThumbnailMode)thumbnails.SelectedIndex,
            (ExportEncodingPreference)encoding.SelectedIndex,
            renderCache.IsChecked == true,
            cacheLimit.SelectedIndex switch { 0 => 512, 2 => 8192, _ => 2048 }));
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
                new TextBlock
                {
                    Text = "BACKGROUND RENDERING & PREVIEW CACHE", FontSize = 11,
                    FontWeight = FontWeight.Bold, Margin = new Thickness(0, 7, 0, 0),
                    Foreground = Brush.Parse("#A5BFF2")
                },
                renderCache,
                new TextBlock
                {
                    Text = "Cache disk space limit", FontSize = 11,
                    Foreground = Brush.Parse("#AABDD8")
                },
                cacheLimit,
                new TextBlock
                {
                    Text = "Lossless rendered sections are cached near the playhead. " +
                           "Only sections whose sources or visual effects change are rerendered. " +
                           "Use Options → Clear preview render cache to free disk space.",
                    TextWrapping = TextWrapping.Wrap, FontSize = 11,
                    Foreground = Brush.Parse("#9DA8BA")
                },
            }
        };
        // The cache settings add controls to an already dense options
        // dialog. Keep Save/Cancel visible while descriptive text scrolls
        // on smaller displays or increased Windows UI scaling.
        var layout = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        layout.Children.Add(new ScrollViewer
        {
            Content = content,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        Grid.SetRow(buttons, 1);
        buttons.Margin = new Thickness(22, 8, 22, 18);
        layout.Children.Add(buttons);
        Content = layout;
    }
}
