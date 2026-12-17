using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private enum MediaViewKind { All, Preset, Folder, Unsorted, Smart }
    private sealed record MediaViewOption(
        MediaViewKind Kind, string Id, string Label, string Query = "")
    {
        public override string ToString() => Label;
    }

    private ComboBox? _mediaViewPicker;
    private TextBlock? _mediaDetails;
    private Button? _mediaEditMetadataButton;
    private bool _syncingMediaViews;
    private MediaViewKind _mediaViewKind = MediaViewKind.All;
    private string _mediaViewId = "";
    private CancellationTokenSource? _mediaOperationCancellation;

    private string SelectedImportBinId() =>
        _mediaViewKind == MediaViewKind.Folder &&
        _project.MediaBins.Any(b => b.Id == _mediaViewId)
            ? _mediaViewId : "";

    private IReadOnlyList<MediaViewOption> MediaViews()
    {
        var views = new List<MediaViewOption>
        {
            new(MediaViewKind.All, "", "All media"),
            new(MediaViewKind.Preset, "missing", "⚠ Missing sources", "status:missing"),
            new(MediaViewKind.Preset, "unused", "Unused in timelines", "usage:unused"),
            new(MediaViewKind.Preset, "favorite", "★ Rated 4–5", "rating>=4"),
            new(MediaViewKind.Preset, "duplicates", "Exact duplicates", "duplicates"),
            new(MediaViewKind.Preset, "video", "Video footage", "type:video"),
            new(MediaViewKind.Preset, "audio", "Audio only", "type:audio"),
            new(MediaViewKind.Preset, "stills", "Still images", "type:image"),
            new(MediaViewKind.Unsorted, "", "Unsorted / root")
        };
        foreach (var bin in MediaOrganization.Flatten(_project.MediaBins))
        {
            var depth = MediaOrganization.Depth(_project.MediaBins, bin.Id);
            views.Add(new MediaViewOption(MediaViewKind.Folder, bin.Id,
                new string(' ', Math.Min(12, Math.Max(0, depth - 1) * 2)) +
                (depth > 1 ? "↳ " : "") + "📁 " + bin.Name));
        }
        foreach (var smart in _project.SmartCollections
                     .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            views.Add(new MediaViewOption(MediaViewKind.Smart, smart.Id,
                "⌕ " + smart.Name, smart.Query));
        return views;
    }

    private void RefreshMediaViewOptions()
    {
        if (_mediaViewPicker is null) return;
        _syncingMediaViews = true;
        try
        {
            var views = MediaViews();
            _mediaViewPicker.ItemsSource = views;
            var found = views.FirstOrDefault(view =>
                view.Kind == _mediaViewKind && view.Id == _mediaViewId);
            if (found is null)
            {
                _mediaViewKind = MediaViewKind.All;
                _mediaViewId = "";
                found = views[0];
            }
            _mediaViewPicker.SelectedItem = found;
        }
        finally { _syncingMediaViews = false; }
    }

    private Control BuildAdvancedMediaPanel()
    {
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("46,42,78,*,90,82")
        };
        _mediaSearchBox = new TextBox
        {
            Watermark = "Search tag:, dialogue:, visual:, audio:, scene:…",
            Margin = new Thickness(10, 8, 10, 3),
            FontSize = 11
        };
        _mediaSearchBox.TextChanged += (_, _) =>
            RefreshMediaBin(_mediaSearchBox.Text);
        root.Children.Add(_mediaSearchBox);

        var head = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(10, 5)
        };
        _mediaViewPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinWidth = 100, FontSize = 11
        };
        _mediaViewPicker.SelectionChanged += (_, _) =>
        {
            if (_syncingMediaViews ||
                _mediaViewPicker.SelectedItem is not MediaViewOption view)
                return;
            _mediaViewKind = view.Kind;
            _mediaViewId = view.Id;
            RefreshMediaBin();
        };
        head.Children.Add(_mediaViewPicker);
        _mediaCount = new TextBlock
        {
            FontSize = 10, Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush.Parse("#BED0E8")
        };
        Grid.SetColumn(_mediaCount, 1);
        head.Children.Add(_mediaCount);
        Grid.SetRow(head, 1);
        root.Children.Add(head);

        var tools = new WrapPanel { Orientation = Orientation.Horizontal,
            Margin = new Thickness(9, 2, 6, 0) };
        Button Tool(string title, Action click)
        {
            var button = new Button
            {
                Content = title, FontSize = 10, Padding = new Thickness(7, 5),
                Margin = new Thickness(1, 1, 3, 3)
            };
            button.Click += (_, _) => click();
            tools.Children.Add(button);
            return button;
        }
        Tool("+ Bin", () => _ = CreateMediaBinAsync());
        Tool("+ Smart", () => _ = CreateSmartCollectionAsync());
        Tool("Organize", () => _ = OrganizeMediaAsync());
        Tool("Find duplicates", () => _ = ScanMediaDuplicatesAsync());
        Tool("Find missing", () => _ = FindMissingMediaAsync());
        Tool("Intelligent search…", () => _ = OpenIntelligentMediaSearchAsync());
        Grid.SetRow(tools, 2);
        root.Children.Add(tools);

        _mediaList = new ListBox
        {
            Margin = new Thickness(8, 1),
            SelectionMode = SelectionMode.Multiple
        };
        _mediaList.ItemTemplate = new FuncDataTemplate<MediaAsset>((asset, _) =>
        {
            if (asset is null)
                return new TextBlock { Text = "(unknown media)" };
            var label = new TextBlock
            {
                Text = asset.Name +
                    (asset.IsConformed ? "  [CONFORMED]" : "") +
                    (asset.IsMissing ? "  [OFFLINE]" : ""),
                FontSize = 12, FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse(asset.IsMissing ? "#FFB78D" : "#E6EEFA"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var kind = asset.IsStillImage ? "STILL" :
                asset.HasVideo ? "VIDEO" : "AUDIO";
            var hashLabel = _mediaViewKind == MediaViewKind.Preset &&
                _mediaViewId == "duplicates" &&
                MediaLibraryService.FingerprintCurrent(asset)
                    ? " • SHA " + asset.ContentSha256[..10] : "";
            var colourBadge = asset.ColourInfo.Detected switch
            {
                SourceColourOverride.Rec2020Pq => " • HDR10 / PQ",
                SourceColourOverride.Rec2020Hlg => " • HLG",
                _ => asset.ColourInfo.BitDepth > 8
                    ? $" • {asset.ColourInfo.BitDepth}-bit" : ""
            };
            var metadata = new TextBlock
            {
                Text = $"{kind} • {asset.DurationSeconds:0.##}s" +
                    colourBadge +
                    (asset.Width > 0 ? $" • {asset.Width}×{asset.Height}" : "") +
                    (asset.Rating > 0 ? $" • {new string('★', asset.Rating)}" : "") +
                    (asset.Tags.Length > 0 ? $" • {asset.Tags}" : "") +
                    hashLabel,
                FontSize = 10, Foreground = Brush.Parse("#B9CCEA"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            var content = new Border
            {
                Background = Brush.Parse("#243046"),
                BorderBrush = Brush.Parse("#405777"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 7),
                Margin = new Thickness(0, 2),
                Child = new StackPanel
                {
                    Spacing = 3, Children = { label, metadata }
                }
            };
            content.PointerPressed += (_, e) => MediaPointerPressed(asset, content, e);
            content.PointerMoved += (_, e) => MediaPointerMoved(asset, content, e);
            content.PointerReleased += (_, _) => ResetMediaDrag();
            return content;
        });
        _mediaList.SelectionChanged += (_, _) => UpdateMediaDetails();
        _mediaList.DoubleTapped += (_, _) => AddSelectedMediaToTimeline();
        Grid.SetRow(_mediaList, 3);
        root.Children.Add(_mediaList);

        var details = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Margin = new Thickness(10, 5),
            Background = Brush.Parse("#1F2B3C")
        };
        _mediaDetails = new TextBlock
        {
            Text = "Select media to edit tags, rating and notes.",
            Foreground = Brush.Parse("#CEE0F8"), FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(9, 5)
        };
        details.Children.Add(_mediaDetails);
        _mediaEditMetadataButton = new Button
        {
            Content = "Edit tags / rating / notes",
            FontSize = 10, Margin = new Thickness(7, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            IsEnabled = false
        };
        _mediaEditMetadataButton.Click += async (_, _) =>
            await EditSelectedMediaMetadataAsync();
        Grid.SetRow(_mediaEditMetadataButton, 1);
        details.Children.Add(_mediaEditMetadataButton);
        Grid.SetRow(details, 4);
        root.Children.Add(details);

        var footer = new StackPanel { Spacing = 4, Margin = new Thickness(8, 4) };
        var titles = new WrapPanel { Orientation = Orientation.Horizontal };
        var title = new Button { Content = "+ Title", FontSize = 10 };
        title.Click += (_, _) => AddTitleToTimeline(false);
        var lower = new Button { Content = "+ Lower third", FontSize = 10 };
        lower.Click += (_, _) => AddTitleToTimeline(true);
        titles.Children.Add(title);
        titles.Children.Add(lower);
        footer.Children.Add(titles);

        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        var import = new Button { Content = "+ Import", FontSize = 10 };
        import.Click += Import_Click;
        var ingest = new Button { Content = "Inspect / Conform", FontSize = 10 };
        ingest.Click += MediaIngest_Click;
        var relink = new Button { Content = "Relink", FontSize = 10 };
        relink.Click += RelinkMedia_Click;
        var add = new Button { Content = "Add to timeline", FontSize = 10 };
        add.Click += (_, _) => AddSelectedMediaToTimeline();
        actions.Children.Add(import);
        actions.Children.Add(ingest);
        actions.Children.Add(relink);
        actions.Children.Add(add);
        var sourceWorkflow = new Button { Content = "Source workflow…", FontSize = 10 };
        sourceWorkflow.Click += async (_, _) => await OpenSourceWorkflowAsync();
        actions.Children.Add(sourceWorkflow);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 5);
        root.Children.Add(footer);

        DragDrop.SetAllowDrop(root, true);
        DragDrop.AddDragOverHandler(root, ExplorerDragOver);
        DragDrop.AddDragLeaveHandler(root, (_, _) => SetExplorerDropHighlight(false));
        DragDrop.AddDropHandler(root, ExplorerDrop);
        _mediaDropFrame = PanelFrame("media", root);
        RefreshMediaBin();
        return _mediaDropFrame;
    }

    private bool _mediaFilterPending;
    private HashSet<string> _pendingMediaSelection = new(StringComparer.Ordinal);
    private EditorProject? _pendingMediaProject;

    private async void RefreshAdvancedMediaBin(string? query = null)
    {
        if (_mediaList is null || _closing) return;
        var list = _mediaList;
        _generatedTagSearch?.Cancel();
        _generatedTagSearch = null;
        _mediaSearch = query ?? _mediaSearch;
        var project = _project;
        var selected = _mediaFilterPending && ReferenceEquals(_pendingMediaProject, project)
            ? _pendingMediaSelection
            : list.SelectedItems?.OfType<MediaAsset>().Where(project.Media.Contains)
                .Select(a => a.Id).ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        RefreshMediaViewOptions();
        var view = _mediaViewPicker?.SelectedItem as MediaViewOption;
        IEnumerable<MediaAsset> media = project.Media;
        if (view is { Kind: MediaViewKind.Folder })
        {
            var descendants = MediaOrganization.Descendants(project.MediaBins, view.Id);
            media = media.Where(asset => descendants.Contains(asset.BinId));
        }
        else if (view is { Kind: MediaViewKind.Unsorted })
            media = media.Where(asset => asset.BinId.Length == 0);
        var filter = string.Join(" ", new[] { view?.Query, _mediaSearch }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var terms = MediaLibraryService.Terms(filter);
        var candidates = media.ToArray();
        void Publish(MediaAsset[] found)
        {
            _mediaFilterPending = false;
            _pendingMediaProject = null;
            _pendingMediaSelection = new(StringComparer.Ordinal);
            list.SelectedItems?.Clear();
            list.ItemsSource = found;
            list.IsEnabled = true;
            foreach (var item in found.Where(asset => selected.Contains(asset.Id))) list.SelectedItems?.Add(item);
            if (_mediaCount is not null) _mediaCount.Text = $"{found.Length}/{project.Media.Count}";
            UpdateMediaDetails();
        }
        if (terms.Length == 0)
        {
            Publish(candidates.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToArray());
            return;
        }

        // Clear both items and selections before yielding; commands cannot act
        // on a previous filter or a previous project's asset while matching.
        _pendingMediaProject = project;
        _pendingMediaSelection = selected;
        _mediaFilterPending = true;
        ResetMediaDrag();
        list.IsEnabled = false;
        list.SelectedItems?.Clear();
        list.ItemsSource = Array.Empty<MediaAsset>();
        UpdateMediaDetails();
        if (_mediaCount is not null) _mediaCount.Text = "Searching…";
        using var cts = new CancellationTokenSource();
        _generatedTagSearch = cts;
        bool Current() => ReferenceEquals(_generatedTagSearch, cts) && ReferenceEquals(project, _project) &&
            ReferenceEquals(list, _mediaList) && !_closing;
        try
        {
            var snapshots = candidates.Select(MediaLibraryService.Snapshot).ToArray();
            var all = terms.Any(t => t.Equals("duplicates", StringComparison.OrdinalIgnoreCase) ||
                t.Equals("duplicate", StringComparison.OrdinalIgnoreCase))
                ? project.Media.Select(MediaLibraryService.Snapshot).ToArray() : snapshots;
            var used = MediaLibraryService.UsedMedia(project);
            await Task.Delay(120, cts.Token);
            var ids = await Task.Run(() => MediaLibraryService.FilterAsync(snapshots, all, terms, used, cts.Token), cts.Token);
            if (!Current() || cts.IsCancellationRequested) return;
            var live = project.Media.ToHashSet();
            var byId = candidates.Where(live.Contains).ToDictionary(a => a.Id, StringComparer.Ordinal);
            Publish(ids.Where(byId.ContainsKey).Select(id => byId[id]).ToArray());
        }
        catch (OperationCanceledException) { if (Current()) Publish(Array.Empty<MediaAsset>()); }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        {
            if (Current()) { Publish(Array.Empty<MediaAsset>()); SetStatus("Media search failed: " + ex.Message); }
        }
        finally { if (ReferenceEquals(_generatedTagSearch, cts)) _generatedTagSearch = null; }
    }

    private IReadOnlyList<MediaAsset> SelectedMediaAssets()
    {
        if (_mediaFilterPending || _closing || _loadingProject) return Array.Empty<MediaAsset>();
        var multiple = _mediaList?.SelectedItems?.OfType<MediaAsset>().Where(_project.Media.Contains).ToArray();
        return multiple is { Length: > 0 } ? multiple :
            _mediaList?.SelectedItem is MediaAsset single && _project.Media.Contains(single)
                ? new[] { single } : Array.Empty<MediaAsset>();
    }

    private MediaAsset? SelectedCurrentMedia() =>
        !_mediaFilterPending && !_closing && !_loadingProject &&
        _mediaList?.SelectedItem is MediaAsset asset && _project.Media.Contains(asset) ? asset : null;

    private void UpdateMediaDetails()
    {
        var chosen = SelectedMediaAssets();
        if (_mediaEditMetadataButton is not null)
            _mediaEditMetadataButton.IsEnabled = chosen.Count > 0;
        if (_mediaDetails is null) return;
        if (chosen.Count == 0)
        {
            _mediaDetails.Text = "Select media to edit tags, rating and notes. " +
                "Ctrl-click for multi-select.";
            return;
        }
        if (chosen.Count > 1)
        {
            _mediaDetails.Text = $"{chosen.Count} items selected • " +
                "metadata changes can apply to all selected media.";
            return;
        }
        var asset = chosen[0];
        _mediaDetails.Text = $"{asset.Name} • " +
            (asset.IsMissing ? "OFFLINE" :
                asset.IsConformed ? "CONFORMED " + asset.Kind : asset.Kind) +
            (asset.FramesPerSecond > 0 ? $" • {asset.FramesPerSecond:0.##}fps" : "") +
            (asset.Rating > 0 ? $" • {asset.Rating}/5 ★" : "") +
            (asset.VideoCodec.Length > 0 ? "\nVideo: " + asset.VideoCodec +
                $" • {asset.PixelFormat} • nominal {asset.NominalFramesPerSecond:0.###}fps" : "") +
            (asset.AudioCodec.Length > 0 ? "\nAudio: " + asset.AudioCodec +
                $" • {asset.AudioSampleRate} Hz • {asset.AudioChannelLayout}" : "") +
            (asset.RotationDegrees != 0 ? $"\nRotation: {asset.RotationDegrees}°" : "") +
            (asset.SourceTimecode.Length > 0 ? "\nTimecode: " + asset.SourceTimecode : "") +
            (asset.Camera.ToString().Length > 0 ? "\nCamera: " + asset.Camera : "") +
            $"\nSource: {asset.SourceSettings.MarkerList.Count} markers • {asset.SourceSettings.SubclipList.Count} subclips" +
            (asset.IsConformed ? "\nOriginal: " + asset.OriginalFilePath : "") +
            (asset.Tags.Length > 0 ? "\nTags: " + asset.Tags : "") +
            (asset.Notes.Length > 0 ? "\n" + asset.Notes : "");
    }

    private async Task EditSelectedMediaMetadataAsync()
    {
        var selected = SelectedMediaAssets();
        if (selected.Count == 0) return;
        var project = _project;
        var dialog = new Window
        {
            Title = selected.Count == 1 ? "Media metadata" :
                $"Edit metadata for {selected.Count} assets",
            Width = 540, Height = 440, MinWidth = 410,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#192335")
        };
        var sample = selected[0];
        var tags = new TextBox { Text = sample.Tags,
            MaxLength = 1024, Watermark = "e.g. Interview, B-roll, Scene 12" };
        var ratings = new ComboBox
        {
            ItemsSource = Enumerable.Range(0, 6)
                .Select(n => n == 0 ? "Unrated" : $"{n} / 5  {new string('★', n)}")
                .ToArray(), SelectedIndex = sample.Rating,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var notes = new TextBox
        {
            Text = sample.Notes, MaxLength = 4000,
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 90,
            Watermark = "Production notes, camera details, scene or take…"
        };
        var apply = new Button { Content = "Save metadata" };
        var cancel = new Button { Content = "Cancel" };
        apply.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, apply }
        };
        dialog.Content = new StackPanel
        {
            Spacing = 10, Margin = new Thickness(16),
            Children =
            {
                new TextBlock
                {
                    Text = selected.Count == 1 ? sample.FilePath :
                        "These values will replace metadata on all selected assets.",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 11, Foreground = Brush.Parse("#BFD3E9")
                },
                new TextBlock { Text = "Tags (comma separated)" }, tags,
                new TextBlock { Text = "Rating" }, ratings,
                new TextBlock { Text = "Notes" }, notes, actions
            }
        };
        if (await dialog.ShowDialog<bool>(this) != true ||
            !ReferenceEquals(project, _project)) return;
        var normalizedTags = MediaOrganization.NormalizeTags(tags.Text ?? "");
        var note = (notes.Text ?? "").Trim();
        var rating = Math.Clamp(ratings.SelectedIndex, 0, 5);
        foreach (var original in selected)
        {
            if (!project.Media.Contains(original)) continue;
            original.Tags = normalizedTags;
            original.Rating = rating;
            original.Notes = note;
        }
        MarkDirty();
        RefreshMediaBin();
        SetStatus($"Updated tags, rating and notes for {selected.Count} source(s).");
    }

    private async Task<string?> AskMediaTextAsync(string title, string label,
        string initial, int maxLength, Window? owner = null)
    {
        var dialog = new Window
        {
            Title = title, Width = 460, Height = 220,
            MinWidth = 330, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#192335")
        };
        var input = new TextBox
        {
            Text = initial, MaxLength = maxLength,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var error = new TextBlock { Foreground = Brush.Parse("#F4AC96"),
            FontSize = 11 };
        var okay = new Button { Content = "Save" };
        var cancel = new Button { Content = "Cancel" };
        okay.Click += (_, _) =>
        {
            if (!MediaOrganization.ValidName(input.Text?.Trim(), maxLength))
            {
                error.Text = $"Enter a name between 1 and {maxLength} characters.";
                return;
            }
            dialog.Close(input.Text!.Trim());
        };
        cancel.Click += (_, _) => dialog.Close(null);
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 11,
            Children =
            {
                new TextBlock { Text = label, FontSize = 12 }, input, error,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8, Children = { cancel, okay }
                }
            }
        };
        return await dialog.ShowDialog<string?>(owner ?? this);
    }

    private async Task CreateMediaBinAsync()
    {
        if (_project.MediaBins.Count >= MediaOrganization.MaxBins)
        {
            SetStatus("Maximum of 256 media folders reached.");
            return;
        }
        var project = _project;
        var parent = SelectedImportBinId();
        var name = await AskMediaTextAsync("New media bin",
            parent.Length > 0 ? "New subfolder name" : "New media folder name",
            "New Bin", 100);
        if (name is null || !ReferenceEquals(project, _project)) return;
        var folder = new MediaBin(Guid.NewGuid().ToString("N"), name, parent);
        project.MediaBins.Add(folder);
        MarkDirty();
        _mediaViewKind = MediaViewKind.Folder;
        _mediaViewId = folder.Id;
        RefreshMediaBin();
        SetStatus($"Created {(parent.Length > 0 ? "subfolder" : "bin")} '{name}'.");
    }

    private async Task CreateSmartCollectionAsync()
    {
        if (_project.SmartCollections.Count >= MediaOrganization.MaxSmartCollections)
        {
            SetStatus("Maximum of 128 smart collections reached.");
            return;
        }
        var project = _project;
        var name = await AskMediaTextAsync("New smart collection",
            "Name for this saved, live-updating search",
            "Smart Collection", 100);
        if (name is null || !ReferenceEquals(project, _project)) return;
        var query = await AskMediaTextAsync("Saved search criteria",
            "Query — examples: visual:beach audio:applause dialogue:\"hello\" scene:* rating>=4",
            _mediaSearch.Length > 0 ? _mediaSearch : "rating>=4", 512);
        if (query is null || !ReferenceEquals(project, _project)) return;
        var smart = new MediaSmartCollection(Guid.NewGuid().ToString("N"),
            name, query);
        project.SmartCollections.Add(smart);
        _mediaViewKind = MediaViewKind.Smart;
        _mediaViewId = smart.Id;
        MarkDirty();
        RefreshMediaBin();
        SetStatus($"Saved smart collection '{name}' — matches update automatically.");
    }

    private async Task OrganizeMediaAsync()
    {
        var project = _project;
        var selected = SelectedMediaAssets().ToArray();
        var isFolder = _mediaViewKind == MediaViewKind.Folder;
        var isSmart = _mediaViewKind == MediaViewKind.Smart;
        var dialog = new Window
        {
            Title = "Organize media library", Width = 510, Height = 300,
            MinWidth = 380, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#192335")
        };
        var folders = new[] { new MediaViewOption(MediaViewKind.Unsorted, "",
                "Unsorted / root") }
            .Concat(MediaViews().Where(view => view.Kind == MediaViewKind.Folder))
            .ToArray();
        var destination = new ComboBox
        {
            ItemsSource = folders,
            SelectedIndex = Math.Max(0, Array.FindIndex(folders, option =>
                option.Id == (selected.FirstOrDefault()?.BinId ?? "") &&
                (option.Kind == MediaViewKind.Folder ||
                 option.Kind == MediaViewKind.Unsorted))),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var move = new Button
        {
            Content = $"Move {selected.Length} selected to bin", IsEnabled = selected.Length > 0
        };
        move.Click += (_, _) =>
        {
            if (!ReferenceEquals(project, _project) ||
                destination.SelectedItem is not MediaViewOption folder) return;
            foreach (var asset in selected)
                if (project.Media.Contains(asset)) asset.BinId = folder.Id;
            MarkDirty();
            dialog.Close();
            RefreshMediaBin();
            SetStatus($"Moved {selected.Length} media source(s) into {folder.Label}.");
        };
        var rename = new Button
        {
            Content = isFolder ? "Rename current bin" : isSmart ?
                "Rename smart collection" : "Rename selected collection",
            IsEnabled = isFolder || isSmart
        };
        rename.Click += async (_, _) =>
        {
            if (!ReferenceEquals(project, _project)) return;
            var bin = project.MediaBins.FirstOrDefault(b => b.Id == _mediaViewId);
            var smart = project.SmartCollections.FirstOrDefault(c => c.Id == _mediaViewId);
            var original = bin?.Name ?? smart?.Name;
            if (original is null) return;
            var name = await AskMediaTextAsync("Rename collection", "New name",
                original, 100, dialog);
            if (name is null || !ReferenceEquals(project, _project)) return;
            if (bin is not null)
                project.MediaBins[project.MediaBins.IndexOf(bin)] =
                    bin with { Name = name };
            else if (smart is not null)
                project.SmartCollections[project.SmartCollections.IndexOf(smart)] =
                    smart with { Name = name };
            MarkDirty();
            dialog.Close();
            RefreshMediaBin();
        };
        var changeQuery = new Button
        {
            Content = "Edit smart query", IsEnabled = isSmart
        };
        changeQuery.Click += async (_, _) =>
        {
            if (!ReferenceEquals(project, _project)) return;
            var smart = project.SmartCollections.FirstOrDefault(c => c.Id == _mediaViewId);
            if (smart is null) return;
            var query = await AskMediaTextAsync("Edit live search", "Smart query",
                smart.Query, 512, dialog);
            if (query is null || !ReferenceEquals(project, _project)) return;
            project.SmartCollections[project.SmartCollections.IndexOf(smart)] =
                smart with { Query = query };
            MarkDirty();
            dialog.Close();
            RefreshMediaBin();
        };
        var delete = new Button
        {
            Content = "Delete current collection", IsEnabled = isFolder || isSmart
        };
        delete.Click += async (_, _) =>
        {
            if (!ReferenceEquals(project, _project)) return;
            var confirmed = await ConfirmMediaCollectionDeleteAsync(dialog, isFolder);
            if (!confirmed || !ReferenceEquals(project, _project)) return;
            if (isFolder)
            {
                var bin = project.MediaBins.FirstOrDefault(b => b.Id == _mediaViewId);
                if (bin is null) return;
                foreach (var asset in project.Media.Where(a => a.BinId == bin.Id))
                    asset.BinId = bin.ParentId;
                for (var j = 0; j < project.MediaBins.Count; j++)
                    if (project.MediaBins[j].ParentId == bin.Id)
                        project.MediaBins[j] = project.MediaBins[j] with
                        { ParentId = bin.ParentId };
                project.MediaBins.Remove(bin);
            }
            else project.SmartCollections.RemoveAll(c => c.Id == _mediaViewId);
            _mediaViewKind = MediaViewKind.All;
            _mediaViewId = "";
            MarkDirty();
            dialog.Close();
            RefreshMediaBin();
        };
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18), Spacing = 11,
            Children =
            {
                new TextBlock
                {
                    Text = "Organize imported media without moving any files on disk.",
                    FontSize = 11, Foreground = Brush.Parse("#C7D9EF")
                },
                destination, move,
                new WrapPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { rename, changeQuery, delete }
                },
                close
            }
        };
        await dialog.ShowDialog(this);
    }

    private async Task<bool> ConfirmMediaCollectionDeleteAsync(
        Window owner, bool isFolder)
    {
        var confirmation = new Window
        {
            Title = "Delete media collection",
            Width = 470, Height = 215, MinWidth = 340,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#192335")
        };
        var message = new TextBlock
        {
            Text = isFolder
                ? "Delete this bin? Its media and child folders will move " +
                  "into the parent. No footage or timeline clips will be deleted."
                : "Remove this saved smart search? Source footage is unaffected.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#E0EAF8")
        };
        var delete = new Button { Content = "Delete collection" };
        var cancel = new Button { Content = "Cancel" };
        delete.Click += (_, _) => confirmation.Close(true);
        cancel.Click += (_, _) => confirmation.Close(false);
        confirmation.Content = new StackPanel
        {
            Margin = new Thickness(17), Spacing = 14,
            Children =
            {
                message,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { cancel, delete }
                }
            }
        };
        return await confirmation.ShowDialog<bool>(owner);
    }

    private async Task ScanMediaDuplicatesAsync()
    {
        if (_mediaOperationCancellation is not null) return;
        var project = _project;
        var assets = project.Media.ToArray();
        var cts = new CancellationTokenSource();
        _mediaOperationCancellation = cts;
        var (dialog, status, meter) = OpenMediaProgress(
            "Find exact duplicate media", cts);
        try
        {
            var progress = new Progress<MediaLibraryProgress>(update =>
            {
                if (!ReferenceEquals(_mediaOperationCancellation, cts)) return;
                meter.Maximum = Math.Max(1, update.Total);
                meter.Value = Math.Clamp(update.Completed, 0, meter.Maximum);
                status.Text = update.Detail;
            });
            var fingerprints = await MediaLibraryService.ScanDuplicatesAsync(
                assets, progress, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(project, _project)) return;
            var changed = 0;
            foreach (var result in fingerprints)
            {
                var asset = project.Media.FirstOrDefault(a => a.Id == result.Id);
                if (asset is null ||
                    !string.Equals(asset.FilePath, result.FilePath,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                if (asset.ContentSha256 == result.Sha256 &&
                    asset.FingerprintSize == result.Size &&
                    asset.FingerprintWriteTicks == result.LastWriteTicks)
                    continue;
                asset.ContentSha256 = result.Sha256;
                asset.FingerprintSize = result.Size;
                asset.FingerprintWriteTicks = result.LastWriteTicks;
                changed++;
            }
            if (changed > 0) MarkDirty();
            var duplicateIds = MediaLibraryService.DuplicateIds(project.Media);
            _mediaViewKind = MediaViewKind.Preset;
            _mediaViewId = "duplicates";
            RefreshMediaBin();
            SetStatus($"{duplicateIds.Count} files belong to exact-duplicate groups. " +
                "Files were only read; nothing was removed.");
        }
        catch (OperationCanceledException)
        {
            if (!_closing) SetStatus("Duplicate scan cancelled.");
        }
        catch (Exception ex)
        {
            if (!_closing) await ShowMessageAsync("Duplicate scan failed", ex.Message);
        }
        finally
        {
            _mediaOperationCancellation = null;
            dialog.Close();
            cts.Dispose();
        }
    }

    private async Task FindMissingMediaAsync()
    {
        if (_mediaOperationCancellation is not null) return;
        var project = _project;
        var missing = project.Media.Where(a => a.IsMissing).ToArray();
        if (missing.Length == 0)
        {
            SetStatus("All source media is online.");
            return;
        }
        var folders = await StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions
            {
                Title = "Find missing source footage in a folder",
                AllowMultiple = false
            });
        var root = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(root)) return;
        if (!ReferenceEquals(project, _project)) return;
        var required = missing.ToDictionary(asset => asset.Id,
            asset => MediaLibraryService.RequiredSourceEnd(project, asset), StringComparer.Ordinal);
        var cts = new CancellationTokenSource();
        _mediaOperationCancellation = cts;
        var (dialog, status, meter) = OpenMediaProgress("Search missing media", cts);
        try
        {
            var progress = new Progress<MediaLibraryProgress>(update =>
            {
                if (!ReferenceEquals(_mediaOperationCancellation, cts)) return;
                meter.Maximum = Math.Max(1, update.Total);
                meter.Value = Math.Clamp(update.Completed, 0, meter.Maximum);
                status.Text = update.Detail;
            });
            var candidates = await MediaLibraryService.FindRelinksAsync(
                missing, root, required, progress, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(project, _project)) return;
            // Never map two old media IDs to the same recovered file, or
            // auto-select a path already attached to another online asset.
            var suggestions = candidates.GroupBy(s => s.Path,
                    StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() == 1)
                .Select(group => group.Single())
                .Where(s => !project.Media.Any(asset => asset.Id != s.AssetId &&
                    !asset.IsMissing &&
                    string.Equals(asset.FilePath, s.Path,
                        StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            // Closing this progress window cancels its token. Hide it for
            // confirmation so commit-time cancellation checks remain meaningful.
            dialog.Hide();
            if (suggestions.Length == 0)
            {
                SetStatus("No unambiguous, stream-compatible missing sources were found.");
                return;
            }
            var answer = await AskAsync("Relink found media",
                $"Found {suggestions.Length} of {missing.Length} missing files " +
                "with matching filenames and compatible streams. " +
                "Relink them now? No source files will be moved or modified. Unresolved EDL timecodes will be rebased against the verified source origin. Unverified recordings invalidate sampled audio analysis and incompatible history.",
                "Relink", "Cancel");
            cts.Token.ThrowIfCancellationRequested();
            if (answer != "Relink" || !ReferenceEquals(project, _project)) return;
            var updated = 0;
            var changed = 0;
            var removedHistory = 0;
            var invalidatedAudio = 0;
            foreach (var suggestion in suggestions)
            {
                var existing = project.Media.FirstOrDefault(a => a.Id == suggestion.AssetId);
                if (existing is null || !existing.IsMissing ||
                    !suggestion.Stamp.Matches(suggestion.Probe.FilePath) ||
                    MediaLibraryService.HasConflictingPath(project, existing, suggestion.Path) ||
                    !MediaLibraryService.IsSuitableReplacement(existing, suggestion.Probe,
                        MediaLibraryService.RequiredSourceEnd(project, existing), strictDuration: true))
                { changed++; continue; }
                try
                {
                    var result = PublishMediaSourceSwitch(existing,
                        MediaLibraryService.WithRelinkedFile(existing, suggestion.Probe));
                    removedHistory += result.RemovedHistory;
                    invalidatedAudio += result.InvalidatedAudio;
                    updated++;
                }
                catch (InvalidOperationException ex)
                { changed++; DiagnosticsLog.Write("Relink candidate rejected: " + ex.Message); }
            }
            if (updated > 0) RefreshAfterMediaSourceSwitch();
            SetStatus($"Relinked {updated}/{missing.Length} missing sources. " +
                "Unmatched or ambiguous files remain offline." +
                (changed > 0 ? $" {changed} candidate(s) changed or were no longer compatible at commit." : "") +
                SourceSwitchNotice(removedHistory, invalidatedAudio));
        }
        catch (OperationCanceledException)
        {
            if (!_closing) SetStatus("Missing-media search cancelled.");
        }
        catch (Exception ex)
        {
            if (!_closing) await ShowMessageAsync("Relink search failed", ex.Message);
        }
        finally
        {
            _mediaOperationCancellation = null;
            dialog.Close();
            cts.Dispose();
        }
    }

    private (Window Window, TextBlock Status, ProgressBar Bar) OpenMediaProgress(
        string title, CancellationTokenSource cancellation)
    {
        var window = new Window
        {
            Title = title, Width = 465, Height = 180, MinWidth = 350,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#192335")
        };
        var status = new TextBlock
        {
            Text = "Scanning files…", Foreground = Brush.Parse("#D9E8F9"),
            TextWrapping = TextWrapping.Wrap
        };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1 };
        var cancel = new Button { Content = "Cancel", Width = 90,
            HorizontalAlignment = HorizontalAlignment.Right };
        cancel.Click += (_, _) => cancellation.Cancel();
        window.Closed += (_, _) => cancellation.Cancel();
        window.Content = new StackPanel
        {
            Margin = new Thickness(19), Spacing = 12,
            Children = { status, bar, cancel }
        };
        window.Show(this);
        return (window, status, bar);
    }

    private void ResetMediaManagement()
    {
        _mediaOperationCancellation?.Cancel();
        _mediaViewKind = MediaViewKind.All;
        _mediaViewId = "";
    }
}
