using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Controls;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Local, portable, non-executable effect-preset manager.
/// The library lives in LocalAppData; applying a preset to a clip creates a
/// normal undoable project edit and independent effect/mask instance IDs.</summary>
public partial class MainWindow
{
    private Window? _effectPresetsWindow;
    private List<VideoEffectPreset> _effectPresetLibrary = new();
    private ListBox? _effectPresetList;
    private TextBox? _effectPresetSearch, _effectPresetName, _effectPresetNewCategory;
    private ComboBox? _effectPresetCategoryFilter;
    private TextBlock? _effectPresetDetails, _effectPresetFeedback;
    private string[] _effectPresetVisibleIds = Array.Empty<string>();
    private bool _effectPresetSyncing;

    private void EffectPresets_Click(object? sender, RoutedEventArgs e)
    {
        if (_effectPresetsWindow is not null)
        {
            _effectPresetsWindow.Activate();
            RefreshEffectPresetBrowser();
            return;
        }
        _effectPresetLibrary = EffectPresetLibrary.Load();
        var window = new Window
        {
            Title = "Effect Presets — CrypticVideo",
            Width = 795, Height = 725, MinWidth = 620, MinHeight = 480,
            Background = EditorTheme.Canvas,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        _effectPresetsWindow = window;
        var root = new StackPanel { Spacing = 13, Margin = new Thickness(19) };
        root.Children.Add(new TextBlock
        {
            Text = "REUSABLE EFFECT PRESETS", FontWeight = FontWeight.Bold,
            FontSize = 19, Foreground = EditorTheme.Text
        });
        root.Children.Add(new TextBlock
        {
            Text = "Save the current clip's base grade, ordered video filter stack, " +
                "opacity and visual masks. Apply that look to any video clip or " +
                "adjustment layer without changing its timeline position.",
            Foreground = EditorTheme.Secondary, TextWrapping = TextWrapping.Wrap
        });
        var filters = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9
        };
        _effectPresetSearch = new TextBox
        {
            Width = 290, Watermark = "Search by name, category or effect"
        };
        _effectPresetCategoryFilter = new ComboBox { Width = 170 };
        _effectPresetSearch.TextChanged += (_, _) => RefreshEffectPresetBrowser();
        _effectPresetCategoryFilter.SelectionChanged += (_, _) =>
            RefreshEffectPresetBrowser();
        filters.Children.Add(_effectPresetSearch);
        filters.Children.Add(_effectPresetCategoryFilter);
        root.Children.Add(filters);

        _effectPresetList = new ListBox { Height = 205 };
        _effectPresetList.SelectionChanged += (_, _) => RefreshEffectPresetDetails();
        root.Children.Add(_effectPresetList);
        _effectPresetDetails = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MinHeight = 55,
            Foreground = EditorTheme.Text
        };
        root.Children.Add(_effectPresetDetails);

        var capture = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        _effectPresetName = new TextBox { Width = 230,
            Watermark = "New preset name", MaxLength = 90 };
        _effectPresetNewCategory = new TextBox { Width = 140,
            Text = "My Presets", MaxLength = 48 };
        capture.Children.Add(_effectPresetName);
        capture.Children.Add(_effectPresetNewCategory);
        var save = new Button { Content = "Save from selected clip" };
        save.Click += (_, _) => CaptureEffectPreset();
        capture.Children.Add(save);
        root.Children.Add(capture);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        Button Action(string name, Action click)
        {
            var b = new Button { Content = name };
            b.Click += (_, _) => click();
            actions.Children.Add(b);
            return b;
        }
        Action("Apply to selected clip", ApplyEffectPreset);
        Action("Duplicate", DuplicateEffectPreset);
        Action("Delete", DeleteEffectPreset);
        root.Children.Add(actions);

        var files = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        var import = new Button { Content = "Import .crypticfx…" };
        import.Click += async (_, _) => await ImportEffectPresetAsync();
        var export = new Button { Content = "Export .crypticfx…" };
        export.Click += async (_, _) => await ExportEffectPresetAsync();
        var reset = new Button { Content = "Restore starter presets…" };
        reset.Click += async (_, _) => await ResetEffectPresetLibraryAsync();
        files.Children.Add(import); files.Children.Add(export);
        files.Children.Add(reset);
        root.Children.Add(files);
        root.Children.Add(new TextBlock
        {
            Text = "A preset is a safe, editable recipe, not a raw FFmpeg script. " +
                "Applying one replaces the selected clip's base colour grade, " +
                "ordered video effects, masks and opacity, but preserves its " +
                "source footage, position, trim and existing keyframes. " +
                "Mask tracking must fit the destination duration.",
            Foreground = EditorTheme.Secondary,
            TextWrapping = TextWrapping.Wrap, FontSize = 11
        });
        _effectPresetFeedback = new TextBlock
        {
            Foreground = EditorTheme.Positive,
            TextWrapping = TextWrapping.Wrap, MinHeight = 35
        };
        root.Children.Add(_effectPresetFeedback);
        window.Content = new ScrollViewer { Content = root };
        window.Closed += (_, _) =>
        {
            _effectPresetsWindow = null;
            _effectPresetList = null;
            _effectPresetSearch = _effectPresetName = _effectPresetNewCategory = null;
            _effectPresetCategoryFilter = null;
            _effectPresetDetails = _effectPresetFeedback = null;
            _effectPresetVisibleIds = Array.Empty<string>();
        };
        RefreshEffectPresetBrowser();
        window.Show(this);
    }

    private VideoEffectPreset? SelectedVideoEffectPreset()
    {
        var index = _effectPresetList?.SelectedIndex ?? -1;
        return index < 0 || index >= _effectPresetVisibleIds.Length
            ? null : _effectPresetLibrary.FirstOrDefault(p =>
                p.Id == _effectPresetVisibleIds[index]);
    }

    private void EffectPresetMessage(string message)
    {
        if (_effectPresetFeedback is not null) _effectPresetFeedback.Text = message;
        SetStatus(message);
    }

    private void RefreshEffectPresetBrowser(string? focusId = null)
    {
        if (_effectPresetsWindow is null || _effectPresetList is null ||
            _effectPresetSyncing) return;
        var wanted = focusId ?? SelectedVideoEffectPreset()?.Id;
        _effectPresetSyncing = true;
        try
        {
            var categories = new[] { "All categories" }.Concat(
                _effectPresetLibrary.Select(p => p.Category).Distinct(
                    StringComparer.OrdinalIgnoreCase)
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)).ToArray();
            var previous = _effectPresetCategoryFilter?.SelectedItem as string;
            if (_effectPresetCategoryFilter is not null)
            {
                _effectPresetCategoryFilter.ItemsSource = categories;
                var cat = Array.FindIndex(categories, c =>
                    c.Equals(previous, StringComparison.OrdinalIgnoreCase));
                _effectPresetCategoryFilter.SelectedIndex = Math.Max(0, cat);
            }
            var category = _effectPresetCategoryFilter?.SelectedItem as string;
            var search = (_effectPresetSearch?.Text ?? "").Trim();
            var matches = _effectPresetLibrary.Where(p =>
                (category is null or "All categories" ||
                    p.Category.Equals(category, StringComparison.OrdinalIgnoreCase)) &&
                (search.Length == 0 ||
                    p.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    p.Category.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    p.Stack.Any(e => StackEffectRules.Label(e.Kind).Contains(
                        search, StringComparison.OrdinalIgnoreCase))))
                .OrderBy(p => p.Category).ThenBy(p => p.Name).ToArray();
            _effectPresetVisibleIds = matches.Select(p => p.Id).ToArray();
            _effectPresetList.ItemsSource = matches.Select(p =>
                $"{p.Category}  •  {p.Name}  ({p.Stack.Count} filters, " +
                $"{p.Masks.Count} masks)").ToArray();
            _effectPresetList.SelectedIndex = Array.IndexOf(_effectPresetVisibleIds, wanted);
            if (_effectPresetList.SelectedIndex < 0 && matches.Length > 0)
                _effectPresetList.SelectedIndex = 0;
        }
        finally { _effectPresetSyncing = false; }
        RefreshEffectPresetDetails();
    }

    private void RefreshEffectPresetDetails()
    {
        if (_effectPresetDetails is null || _effectPresetSyncing) return;
        var preset = SelectedVideoEffectPreset();
        _effectPresetDetails.Text = preset is null
            ? "Select an effect preset to inspect or apply it."
            : $"{preset.Name} — {preset.Category}\n" +
              $"Base style: {preset.Style}; " +
              $"filters: {(preset.Stack.Count == 0 ? "none" :
                  string.Join(", ", preset.Stack.Select(e =>
                      StackEffectRules.Label(e.Kind))))}\n" +
              $"Masks: {preset.Masks.Count} · Opacity: {preset.Opacity:P0}" +
              $" · Adjustment strength: {preset.AdjustmentStrength:P0}";
    }

    private void SaveEffectPresetLibrary(IReadOnlyList<VideoEffectPreset> items)
    {
        EffectPresetLibrary.Save(items);
        _effectPresetLibrary = items.ToList();
    }

    private void CaptureEffectPreset()
    {
        try
        {
            var clip = SelectedClip() ??
                throw new InvalidOperationException(
                    "Select an ordinary video clip or adjustment layer first.");
            var preset = EffectPresetLibrary.Capture(clip,
                _effectPresetName?.Text ?? "", _effectPresetNewCategory?.Text ?? "");
            SaveEffectPresetLibrary(_effectPresetLibrary.Append(preset).ToArray());
            RefreshEffectPresetBrowser(preset.Id);
            EffectPresetMessage("Saved a reusable preset based on " + clip.Name + ".");
        }
        catch (Exception ex) { EffectPresetMessage("Preset save failed: " + ex.Message); }
    }

    private void ApplyEffectPreset()
    {
        try
        {
            var preset = SelectedVideoEffectPreset() ??
                throw new InvalidOperationException("Choose a preset first.");
            var clip = SelectedClip() ??
                throw new InvalidOperationException(
                    "Select a video clip or adjustment layer on the timeline.");
            if (_project.LockedTracks[clip.TrackIndex])
                throw new InvalidOperationException("Unlock the destination track.");
            // Validate before starting history so a rejected preset never
            // leaves a half-edited effect stack or empty undo step.
            if (clip.IsAudio || clip.Title is not null ||
                preset.Masks.Any(m => !ClipMask.IsValid(m, clip.Duration)))
                throw new InvalidOperationException(
                    "This preset needs a video/adjustment clip with sufficient " +
                    "duration for its stored mask tracking.");
            CommitEdit();
            BeginEdit();
            EffectPresetLibrary.Apply(clip, preset);
            CommitEdit();
            QueueEffectRefresh(clip);
            UpdateInspector();
            EffectPresetMessage($"Applied {preset.Name} to {clip.Name}. " +
                "Undo/redo preserves the original stack.");
        }
        catch (Exception ex) { EffectPresetMessage("Cannot apply preset: " + ex.Message); }
    }

    private void DuplicateEffectPreset()
    {
        try
        {
            var selected = SelectedVideoEffectPreset() ??
                throw new InvalidOperationException("Choose a preset.");
            var copy = selected with
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = selected.Name.Length > 80
                    ? selected.Name[..80] + " Copy" : selected.Name + " Copy",
                Stack = selected.Stack.Select(e => e with
                    { Id = Guid.NewGuid().ToString("N") }).ToArray(),
                Masks = selected.Masks.Select(m => m.DeepCopy() with
                    { Id = Guid.NewGuid().ToString("N") }).ToArray()
            };
            SaveEffectPresetLibrary(_effectPresetLibrary.Append(copy).ToArray());
            RefreshEffectPresetBrowser(copy.Id);
            EffectPresetMessage("Duplicated preset. Edit its look on a clip, " +
                "then save your changes as another preset.");
        }
        catch (Exception ex) { EffectPresetMessage("Cannot duplicate: " + ex.Message); }
    }

    private void DeleteEffectPreset()
    {
        try
        {
            var preset = SelectedVideoEffectPreset() ??
                throw new InvalidOperationException("Choose a preset.");
            SaveEffectPresetLibrary(_effectPresetLibrary
                .Where(p => p.Id != preset.Id).ToArray());
            RefreshEffectPresetBrowser();
            EffectPresetMessage($"Deleted preset {preset.Name}. " +
                "Existing clip effects are unchanged.");
        }
        catch (Exception ex) { EffectPresetMessage("Cannot delete: " + ex.Message); }
    }

    private async Task ImportEffectPresetAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Import an effect preset",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("CrypticVideo effect preset")
                        {
                            Patterns = new[] { "*.crypticfx" }
                        }
                    }
                });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (path is null) return;
            var preset = EffectPresetLibrary.Import(path);
            SaveEffectPresetLibrary(_effectPresetLibrary.Append(preset).ToArray());
            RefreshEffectPresetBrowser(preset.Id);
            EffectPresetMessage("Imported " + preset.Name + " as a separate preset.");
        }
        catch (Exception ex) { EffectPresetMessage("Preset import failed: " + ex.Message); }
    }

    private async Task ExportEffectPresetAsync()
    {
        try
        {
            var preset = SelectedVideoEffectPreset() ??
                throw new InvalidOperationException("Choose a preset.");
            var file = await StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions
                {
                    Title = "Export an effect preset",
                    SuggestedFileName = preset.Name + ".crypticfx",
                    DefaultExtension = "crypticfx",
                    ShowOverwritePrompt = true,
                    FileTypeChoices = new[]
                    {
                        new FilePickerFileType("CrypticVideo effect preset")
                        {
                            Patterns = new[] { "*.crypticfx" }
                        }
                    }
                });
            var path = file?.TryGetLocalPath();
            if (path is null) return;
            if (!path.EndsWith(".crypticfx", StringComparison.OrdinalIgnoreCase))
                path += ".crypticfx";
            EffectPresetLibrary.Export(preset, path);
            EffectPresetMessage("Exported effect preset: " + path);
        }
        catch (Exception ex) { EffectPresetMessage("Preset export failed: " + ex.Message); }
    }

    private async Task ResetEffectPresetLibraryAsync()
    {
        var dialog = new Window
        {
            Title = "Restore starter effects?",
            Width = 460, Height = 205, MinWidth = 380, MinHeight = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#171E2C")
        };
        var content = new StackPanel
        {
            Margin = new Thickness(15), Spacing = 13,
            Children =
            {
                new TextBlock
                {
                    Text = "This will replace your saved preset library with " +
                        "the six starter looks. Applied clip effects will not change.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brush.Parse("#E0EAF8")
                }
            }
        };
        var choices = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10
        };
        var restore = new Button { Content = "Restore starters" };
        restore.Click += (_, _) => dialog.Close(true);
        var cancel = new Button { Content = "Cancel" };
        cancel.Click += (_, _) => dialog.Close(false);
        choices.Children.Add(restore); choices.Children.Add(cancel);
        content.Children.Add(choices);
        dialog.Content = content;
        if (await dialog.ShowDialog<bool>(_effectPresetsWindow ?? this))
        {
            try
            {
                SaveEffectPresetLibrary(EffectPresetLibrary.Defaults());
                RefreshEffectPresetBrowser();
                EffectPresetMessage("Restored six starter effect presets.");
            }
            catch (Exception ex)
            {
                EffectPresetMessage("Unable to restore presets: " + ex.Message);
            }
        }
    }
}
