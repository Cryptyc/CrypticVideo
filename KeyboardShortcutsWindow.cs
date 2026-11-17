using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Services;

namespace CrypticVideo;

internal sealed class KeyboardShortcutsWindow : Window
{
    internal KeyboardShortcutsWindow(IReadOnlyDictionary<string, string> current)
    {
        Title = "Keyboard Shortcuts — CrypticVideo";
        Width = 620; Height = 740; MinWidth = 470; MinHeight = 400;
        Background = Brush.Parse("#171B24");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var fields = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        var entries = new StackPanel { Spacing = 9, Margin = new Thickness(18) };
        entries.Children.Add(new TextBlock
        {
            Text = "EDITING KEYBOARD SHORTCUTS",
            FontSize = 17, FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#E2E9F6")
        });
        entries.Children.Add(new TextBlock
        {
            Text = "Enter shortcuts such as Ctrl+K, Shift+Delete, PageUp, or J. " +
                   "Each gesture must be unique. Changes take effect immediately after saving.",
            Foreground = Brush.Parse("#AFC0D8"),
            TextWrapping = TextWrapping.Wrap
        });
        var search = new TextBox { Watermark = "Search shortcuts by name or key…" };
        entries.Children.Add(search);
        var rows = new List<(EditingShortcuts.Command Command, Grid Row)>();
        foreach (var cmd in EditingShortcuts.Commands)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,190") };
            row.Children.Add(new TextBlock
            {
                Text = cmd.Label, Foreground = Brush.Parse("#D3DEEC"),
                VerticalAlignment = VerticalAlignment.Center
            });
            var entry = new TextBox
            {
                Text = current.TryGetValue(cmd.Id, out var value) ? value : cmd.Default
            };
            Grid.SetColumn(entry, 1);
            row.Children.Add(entry);
            fields[cmd.Id] = entry;
            entries.Children.Add(row);
            rows.Add((cmd, row));
        }
        search.TextChanged += (_, _) =>
        {
            var term = (search.Text ?? "").Trim();
            foreach (var (command, row) in rows)
            {
                row.IsVisible = term.Length == 0 ||
                    command.Label.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    command.Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    (fields[command.Id].Text ?? "").Contains(
                        term, StringComparison.OrdinalIgnoreCase);
            }
        };

        var error = new TextBlock
        {
            Foreground = Brush.Parse("#F1A2A2"), TextWrapping = TextWrapping.Wrap
        };
        var restore = new Button { Content = "Restore defaults" };
        restore.Click += (_, _) =>
        {
            foreach (var cmd in EditingShortcuts.Commands)
                fields[cmd.Id].Text = cmd.Default;
            error.Text = "";
        };
        var save = new Button { Content = "Save shortcuts" };
        save.Click += (_, _) =>
        {
            var values = EditingShortcuts.Commands.ToDictionary(
                cmd => cmd.Id, cmd => fields[cmd.Id].Text?.Trim() ?? "",
                StringComparer.Ordinal);
            if (!EditingShortcuts.Validate(values, out var problem))
            {
                error.Text = problem;
                return;
            }
            try
            {
                EditingShortcuts.Save(values);
                UpdatedBindings = EditingShortcuts.Load();
                Close(true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                        or ArgumentException)
            {
                error.Text = ex.Message;
            }
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => Close(false);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(18, 8, 18, 16),
            Children = { restore, cancel, save }
        };
        var frame = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto") };
        frame.Children.Add(new ScrollViewer { Content = entries });
        Grid.SetRow(error, 1); error.Margin = new Thickness(18, 3);
        frame.Children.Add(error);
        Grid.SetRow(buttons, 2); frame.Children.Add(buttons);
        Content = frame;
    }

    internal Dictionary<string, string>? UpdatedBindings { get; private set; }
}
