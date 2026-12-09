using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private async Task OpenIntelligentMediaSearchAsync()
    {
        var project = _project;
        var selected = SelectedMediaAssets().ToArray();
        var window = new Window { Title = "Intelligent media search", Width = 850, Height = 680,
            MinWidth = 480, MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,Auto"), Margin = new Thickness(14) };
        var settings = new StackPanel { Spacing = 5 };
        settings.Children.Add(new TextBlock { Text = "Search source metadata, spoken dialogue and sampled visual/audio content. " +
            "Optional local models run offline; choose trusted Python and model folders. Generated tags do not change your manual tags.",
            TextWrapping = TextWrapping.Wrap });
        string python = "", visual = "", audio = "";
        Button Picker(string label, Func<Task<string?>> pick, Action<string> set)
        {
            var b = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
            b.Click += async (_, _) =>
            {
                try { var value = await pick(); if (value is not null) { set(value); b.Content = label + ": " + value; } }
                catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { b.Content = label + ": " + ex.Message; }
            };
            settings.Children.Add(b); return b;
        }
        async Task<string?> Folder(string title)
        {
            var picked = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
            return picked.FirstOrDefault()?.TryGetLocalPath();
        }
        var pythonButton = Picker("Trusted Python executable", async () =>
        {
            var picked = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Trusted Python with PyTorch / Transformers", AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType("Executable") { Patterns = new[] { "*.exe" } } }
            });
            return picked.FirstOrDefault()?.TryGetLocalPath();
        }, s => python = s);
        var visualButton = Picker("Local CLIP model (optional)", () => Folder("Local CLIP model folder"), s => visual = s);
        var audioButton = Picker("Local AST audio model (optional)", () => Folder("Local AST AudioSet model folder"), s => audio = s);
        root.Children.Add(settings);
        var queryRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,130,Auto"), Margin = new Thickness(0, 8) };
        var query = new TextBox { Watermark = "e.g. dog on a beach, spoken phrase, applause", MaxLength = 512 };
        var kinds = new ComboBox { ItemsSource = new[] { "all", "metadata", "dialogue", "visual", "audio" }, SelectedIndex = 0 };
        var search = new Button { Content = "Search" };
        queryRow.Children.Add(query); Grid.SetColumn(kinds, 1); queryRow.Children.Add(kinds);
        Grid.SetColumn(search, 2); queryRow.Children.Add(search);
        Grid.SetRow(queryRow, 1); root.Children.Add(queryRow);
        var tools = new WrapPanel { Orientation = Orientation.Horizontal };
        var analyze = new Button { Content = "Analyze imported media", Margin = new Thickness(0, 0, 6, 5) };
        var analyzeSelected = new Button { Content = "Analyze selected media", IsEnabled = selected.Length > 0, Margin = new Thickness(0, 0, 6, 5) };
        var force = new CheckBox { Content = "Rebuild existing indexes", Margin = new Thickness(0, 0, 6, 5) };
        var semantic = new CheckBox { Content = "CLIP semantic search", Margin = new Thickness(0, 0, 6, 5) };
        var cancel = new Button { Content = "Cancel job", IsEnabled = false };
        tools.Children.Add(analyze); tools.Children.Add(analyzeSelected); tools.Children.Add(force);
        tools.Children.Add(semantic); tools.Children.Add(cancel);
        Grid.SetRow(tools, 2); root.Children.Add(tools);
        var results = new ListBox();
        Grid.SetRow(results, 3); root.Children.Add(results);
        var status = new TextBlock { Text = "Dialogue uses existing source transcripts. Analyze footage to generate visual/audio tags.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6) };
        Grid.SetRow(status, 4); root.Children.Add(status);
        var select = new Button { Content = "Locate selected source in Media Bin", IsEnabled = false };
        Grid.SetRow(select, 5); root.Children.Add(select);
        window.Content = root;
        CancellationTokenSource? active = null;
        bool closed = false;
        IntelligentMediaSearch.Hit? chosen = null;
        bool Current() => !closed && !_closing && !_loadingProject && ReferenceEquals(project, _project);
        results.SelectionChanged += (_, _) => select.IsEnabled = active is null && results.SelectedItem is IntelligentMediaSearch.Hit;
        select.Click += (_, _) =>
        {
            if (!Current() || results.SelectedItem is not IntelligentMediaSearch.Hit h || !project.Media.Contains(h.Asset)) return;
            chosen = h; window.Close();
        };
        async Task Run(Func<CancellationToken, Task> work)
        {
            if (active is not null || !Current()) return;
            using var cts = new CancellationTokenSource();
            active = cts;
            analyze.IsEnabled = analyzeSelected.IsEnabled = search.IsEnabled = select.IsEnabled = false;
            pythonButton.IsEnabled = visualButton.IsEnabled = audioButton.IsEnabled = false;
            query.IsEnabled = kinds.IsEnabled = semantic.IsEnabled = force.IsEnabled = false;
            cancel.IsEnabled = true;
            try { await work(cts.Token); }
            catch (OperationCanceledException) { if (Current()) status.Text = "Cancelled; completed indexes retained."; }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { if (Current()) status.Text = ex.Message; }
            finally
            {
                active = null;
                if (Current())
                {
                    analyze.IsEnabled = search.IsEnabled = true;
                    analyzeSelected.IsEnabled = selected.Length > 0;
                    pythonButton.IsEnabled = visualButton.IsEnabled = audioButton.IsEnabled = true;
                    query.IsEnabled = kinds.IsEnabled = semantic.IsEnabled = force.IsEnabled = true;
                    cancel.IsEnabled = false; select.IsEnabled = results.SelectedItem is IntelligentMediaSearch.Hit;
                }
            }
        }
        async Task Analyze(MediaAsset[] assets, CancellationToken token)
        {
            if (python.Length == 0 || (visual.Length == 0 && audio.Length == 0))
                throw new InvalidOperationException("Choose trusted Python and at least one model first.");
            var v = visual; var a = audio; var exe = python; var rebuild = force.IsChecked == true;
            var candidates = assets.Where(m => !m.IsMissing &&
                ((v.Length > 0 && (m.HasVideo || m.IsStillImage)) || (a.Length > 0 && m.HasAudio))).ToArray();
            int completed = 0, failed = 0; string lastError = "";
            foreach (var asset in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!Current()) return;
                status.Text = $"Analyzing {completed + failed + 1}/{candidates.Length}: {asset.Name} (low priority)";
                try
                {
                    await Task.Run(() => IntelligentMediaSearch.AnalyzeAsync(asset, exe, v, a, token, rebuild), token);
                    completed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !UiErrorGuard.IsFatal(ex))
                { failed++; lastError = ex.Message; }
            }
            if (Current()) status.Text = $"Indexed {completed}/{candidates.Length}; {failed} failed." +
                (failed > 0 ? " Last error: " + lastError : "") + " Search to refresh results.";
        }
        analyze.Click += async (_, _) => await Run(t => Analyze(project.Media.ToArray(), t));
        analyzeSelected.Click += async (_, _) => await Run(t => Analyze(selected, t));
        async Task Search(CancellationToken token)
        {
            var q = query.Text?.Trim() ?? "";
            if (q.Length == 0) { results.ItemsSource = null; status.Text = "Enter a search phrase."; return; }
            var assets = project.Media.ToArray();
            var kind = kinds.SelectedItem as string ?? "all";
            (string Key, float[] Vector)? embedding = null;
            results.ItemsSource = null;
            status.Text = "Searching media…";
            if (semantic.IsChecked == true && (kind is "all" or "visual"))
                embedding = await Task.Run(() => IntelligentMediaSearch.EmbedAsync(python, visual, q, token), token);
            var found = await Task.Run(() => IntelligentMediaSearch.SearchAsync(assets, q, kind, embedding, token), token);
            if (!Current()) return;
            results.ItemsSource = found;
            status.Text = $"{found.Length} results (maximum 500). Times are source-relative; model labels are approximate.";
        }
        search.Click += async (_, _) => await Run(Search);
        cancel.Click += (_, _) => active?.Cancel();
        window.Closed += (_, _) => { closed = true; active?.Cancel(); };
        await window.ShowDialog(this);
        if (chosen is not { } hit || !ReferenceEquals(project, _project) || !project.Media.Contains(hit.Asset)) return;
        _mediaViewKind = MediaViewKind.All; _mediaViewId = "";
        _mediaSearch = "";
        if (_mediaSearchBox is not null) _mediaSearchBox.Text = "";
        RefreshMediaBin("");
        if (_mediaList is not null)
        {
            _mediaList.SelectedItems?.Clear();
            _mediaList.SelectedItem = hit.Asset;
            _mediaList.ScrollIntoView(hit.Asset);
        }
        SetStatus(hit.Time is double t ? $"Located {hit.Asset.Name} at source time {t:0.###}s." : "Located " + hit.Asset.Name);
    }
}
