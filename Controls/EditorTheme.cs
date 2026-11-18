using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CrypticVideo.Controls;

/// <summary>
/// Shared dark-editor visual tokens for dynamically generated panels.
/// Keep these in sync with the control defaults in App.axaml so floating
/// windows, the clip inspector, effect browser, and main workspaces
/// use the same hierarchy and legible text contrast.
/// </summary>
internal static class EditorTheme
{
    public static readonly IBrush Canvas = Brush.Parse("#111722");
    public static readonly IBrush Panel = Brush.Parse("#192331");
    public static readonly IBrush Surface = Brush.Parse("#243245");
    public static readonly IBrush Raised = Brush.Parse("#2B3B51");
    public static readonly IBrush Border = Brush.Parse("#465C78");
    public static readonly IBrush BorderActive = Brush.Parse("#75A5E5");
    public static readonly IBrush Text = Brush.Parse("#F0F5FF");
    public static readonly IBrush Secondary = Brush.Parse("#C0CEE2");
    public static readonly IBrush Muted = Brush.Parse("#AEBFD7");
    public static readonly IBrush Accent = Brush.Parse("#95BAFF");
    public static readonly IBrush Positive = Brush.Parse("#8DD9C0");

    public static TextBlock SectionLabel(string name) => new()
    {
        Text = name.ToUpperInvariant(), FontSize = 11,
        FontWeight = FontWeight.SemiBold, Foreground = Accent,
        TextWrapping = TextWrapping.Wrap
    };

    public static TextBlock Help(string message) => new()
    {
        Text = message, FontSize = 11, LineHeight = 16,
        Foreground = Secondary, TextWrapping = TextWrapping.Wrap
    };

    public static Border Card(Control content, bool emphasized = false,
        Thickness? padding = null) => new()
    {
        Background = Surface,
        BorderBrush = emphasized ? BorderActive : Border,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = padding ?? new Thickness(11, 10),
        Child = content
    };

    public static Border Badge(string label, bool emphasized = false)
    {
        return new Border
        {
            Background = emphasized ? Brush.Parse("#304B72") : Raised,
            BorderBrush = emphasized ? BorderActive : Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 3),
            Child = new TextBlock
            {
                Text = label, FontSize = 10,
                FontWeight = FontWeight.SemiBold,
                Foreground = emphasized ? Text : Secondary,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }
}
