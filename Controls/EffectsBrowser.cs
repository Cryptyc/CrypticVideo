using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

/// <summary>
/// Searchable collection of existing clip effects. A drag transmits only a
/// catalog ID, never raw filter text. Double-tap is an accessible alternative
/// to dragging onto the selected timeline clip.
/// </summary>
internal sealed class EffectsBrowser : UserControl
{
    private readonly StackPanel _items = new() { Spacing = 8 };
    private PointerPressedEventArgs? _dragPress;
    private TimelineEffectDefinition? _dragEffect;
    private Point _dragOrigin;

    public event Action<TimelineEffectDefinition>? EffectActivated;

    public EffectsBrowser()
    {
        var search = new TextBox
        {
            Watermark = "Find effects or transitions…",
            Margin = new Thickness(11, 10, 11, 5),
            FontSize = 12
        };
        search.TextChanged += (_, _) => Populate(search.Text ?? "");

        var help = new TextBlock
        {
            Text = "Drag effects onto a clip, or double-click to add. " +
                   "Drop again to stack multiple independent instances.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#94A5BE"),
            FontSize = 11,
            Margin = new Thickness(12, 5)
        };

        var scroller = new ScrollViewer
        {
            Content = _items,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Margin = new Thickness(8, 3, 8, 3)
        };
        var foot = new TextBlock
        {
            Text = "Effects run in stack order. Adjust, bypass, duplicate " +
                   "or reorder each instance in Clip Properties.",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 10,
            Foreground = Brush.Parse("#A4B7D0"),
            Margin = new Thickness(12, 6, 12, 11)
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto")
        };
        Grid.SetRow(search, 0);
        Grid.SetRow(help, 1);
        Grid.SetRow(scroller, 2);
        Grid.SetRow(foot, 3);
        root.Children.Add(search);
        root.Children.Add(help);
        root.Children.Add(scroller);
        root.Children.Add(foot);
        Content = root;

        Populate("");
    }

    private void Populate(string filter)
    {
        ResetDrag();
        _items.Children.Clear();
        var matches = TimelineEffectsCatalog.All.Where(effect =>
            effect.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            effect.Category.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            effect.Description.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
        {
            _items.Children.Add(new TextBlock
            {
                Text = "No matching effects.",
                Margin = new Thickness(8),
                Foreground = Brush.Parse("#AFC2D8")
            });
            return;
        }
        foreach (var category in matches.GroupBy(effect => effect.Category))
        {
            _items.Children.Add(new TextBlock
            {
                Text = category.Key,
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = Brush.Parse("#8CA7D7"),
                Margin = new Thickness(6, 11, 6, 1)
            });
            foreach (var effect in category)
                _items.Children.Add(CreateItem(effect));
        }
    }

    private Control CreateItem(TimelineEffectDefinition effect)
    {
        var title = new TextBlock
        {
            Text = "✥  " + effect.Name,
            Foreground = Brush.Parse("#DCE4F2"),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold
        };
        var description = new TextBlock
        {
            Text = effect.Description,
            FontSize = 10,
            Foreground = Brush.Parse("#A9BCD6"),
            TextWrapping = TextWrapping.Wrap
        };
        var row = new Border
        {
            Background = Brush.Parse("#252F41"),
            BorderBrush = Brush.Parse("#40506A"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 8),
            Margin = new Thickness(2, 1),
            Child = new StackPanel { Spacing = 4, Children = { title, description } },
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        ToolTip.SetTip(row, $"Drag {effect.Name} onto a compatible unlocked timeline clip.");
        row.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
            _dragEffect = effect;
            _dragOrigin = e.GetPosition(row);
            _dragPress = e;
        };
        row.PointerMoved += async (_, e) =>
        {
            if (_dragEffect != effect || _dragPress is null) return;
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
            {
                ResetDrag();
                return;
            }
            var point = e.GetPosition(row);
            if (Math.Abs(point.X - _dragOrigin.X) < 6 &&
                Math.Abs(point.Y - _dragOrigin.Y) < 6) return;

            var start = _dragPress;
            ResetDrag();
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(TimelineEffectDragData.EffectId, effect.Id));
            try
            {
                await DragDrop.DoDragDropAsync(start, data, DragDropEffects.Copy);
            }
            catch (Exception ex)
            {
                // A canceled drag must never modify the selected clip.
                // The user can double-click instead.
                DiagnosticsLog.LogIgnored("Effect drag", ex);
            }
        };
        row.PointerReleased += (_, _) => ResetDrag();
        row.DoubleTapped += (_, _) => EffectActivated?.Invoke(effect);
        return row;
    }

    private void ResetDrag()
    {
        _dragEffect = null;
        _dragPress = null;
    }
}
