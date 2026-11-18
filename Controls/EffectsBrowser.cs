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
    private readonly TextBlock _matchCount = EditorTheme.Help("");
    private PointerPressedEventArgs? _dragPress;
    private TimelineEffectDefinition? _dragEffect;
    private Point _dragOrigin;

    public event Action<TimelineEffectDefinition>? EffectActivated;

    public EffectsBrowser()
    {
        var search = new TextBox
        {
            Watermark = "Filter effects by name…",
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var clear = new Button
        {
            Content = "Clear", Classes = { "ghost" }, IsEnabled = false
        };
        clear.Click += (_, _) =>
        {
            search.Text = "";
            search.Focus();
        };
        search.TextChanged += (_, _) =>
        {
            clear.IsEnabled = !string.IsNullOrWhiteSpace(search.Text);
            Populate(search.Text ?? "");
        };
        search.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            search.Text = "";
            e.Handled = true;
        };
        var searchLine = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 7
        };
        searchLine.Children.Add(search);
        Grid.SetColumn(clear, 1);
        searchLine.Children.Add(clear);
        var searchHeader = new StackPanel
        {
            Spacing = 7, Margin = new Thickness(11, 10, 11, 4)
        };
        searchHeader.Children.Add(EditorTheme.SectionLabel("SEARCH EFFECTS"));
        searchHeader.Children.Add(searchLine);
        _matchCount.Margin = new Thickness(12, 0, 12, 1);
        _matchCount.FontSize = 11;

        var help = new TextBlock
        {
            Text = "Drag effects onto a clip, or double-click to add. " +
                   "Drop again to stack multiple independent instances.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = EditorTheme.Secondary,
            FontSize = 11, LineHeight = 16,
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
            Foreground = EditorTheme.Secondary,
            Margin = new Thickness(12, 6, 12, 11)
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto")
        };
        Grid.SetRow(searchHeader, 0);
        Grid.SetRow(help, 1);
        Grid.SetRow(_matchCount, 2);
        Grid.SetRow(scroller, 3);
        Grid.SetRow(foot, 4);
        root.Children.Add(searchHeader);
        root.Children.Add(help);
        root.Children.Add(_matchCount);
        root.Children.Add(scroller);
        root.Children.Add(foot);
        Content = root;

        Populate("");
    }

    private void Populate(string filter)
    {
        ResetDrag();
        _items.Children.Clear();
        var query = filter.Trim();
        var matches = TimelineEffectsCatalog.All.Where(effect =>
            effect.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            effect.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            effect.Description.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        _matchCount.Text = $"{matches.Length} matching effect{(matches.Length == 1 ? "" : "s")}";
        if (matches.Length == 0)
        {
            _items.Children.Add(new TextBlock
            {
                Text = "No matching effects.",
                Margin = new Thickness(8),
                Foreground = EditorTheme.Secondary
            });
            return;
        }
        foreach (var category in matches.GroupBy(effect => effect.Category))
        {
            var categoryTitle = EditorTheme.SectionLabel(category.Key);
            categoryTitle.Margin = new Thickness(6, 12, 6, 2);
            _items.Children.Add(categoryTitle);
            foreach (var effect in category)
                _items.Children.Add(CreateItem(effect));
        }
    }

    private Control CreateItem(TimelineEffectDefinition effect)
    {
        var title = new TextBlock
        {
            Text = effect.Name,
            Foreground = EditorTheme.Text,
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        var description = EditorTheme.Help(effect.Description);
        var heading = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8
        };
        heading.Children.Add(title);
        var hint = EditorTheme.Badge("DRAG", emphasized: false);
        Grid.SetColumn(hint, 1);
        heading.Children.Add(hint);
        var itemContent = new StackPanel
        {
            Spacing = 6,
            Children = { heading, description }
        };
        var row = EditorTheme.Card(itemContent);
        row.Margin = new Thickness(2, 2);
        row.Cursor = new Cursor(StandardCursorType.Hand);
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
