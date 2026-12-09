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
    private readonly SemaphoreSlim _mediaAnalysisGate = new(1, 1);
    private readonly Queue<(EditorProject Project, MediaAsset Asset, MediaSearchSettings Settings)> _mediaAnalysisQueue = new();
    private CancellationTokenSource? _backgroundMediaSearch, _manualMediaSearch, _generatedTagSearch;
    private (EditorProject Project, MediaAsset Asset, MediaSearchSettings Settings)? _activeAutomaticMedia;

    private void CancelIntelligentMediaJobs()
    {
        StopAutomaticMediaSearch();
        _manualMediaSearch?.Cancel();
        _generatedTagSearch?.Cancel();
    }

    private void StopAutomaticMediaSearch()
    {
        _mediaAnalysisQueue.Clear();
        _backgroundMediaSearch?.Cancel();
    }

    private bool SearchSourceCurrent(EditorProject project, MediaAsset asset) =>
        !_closing && !_loadingProject && ReferenceEquals(project, _project) && project.Media.Contains(asset);

    private void QueueAutomaticMediaSearch(IEnumerable<MediaAsset> assets)
    {
        if (_closing || _loadingProject) return;
        var settings = MediaSearchPreferences.Load();
        if (!settings.AutoAnalyze) return;
        foreach (var asset in assets)
            if (settings.Applies(asset) && !_mediaAnalysisQueue.Any(x => ReferenceEquals(x.Asset, asset)))
                _mediaAnalysisQueue.Enqueue((_project, asset, settings));
        StartAutomaticMediaSearch();
    }

    private void StartAutomaticMediaSearch()
    {
        if (_closing || _backgroundMediaSearch is not null || _manualMediaSearch is not null || _mediaAnalysisQueue.Count == 0) return;
        _ = RunAutomaticMediaSearchAsync();
    }

    private async Task RunAutomaticMediaSearchAsync()
    {
        using var cts = new CancellationTokenSource();
        _backgroundMediaSearch = cts;
        try
        {
            // Never analyze or publish a transcript reentrantly from the media collection event.
            await Task.Yield();
            while (_mediaAnalysisQueue.Count > 0)
            {
                cts.Token.ThrowIfCancellationRequested();
                var (project, asset, settings) = _mediaAnalysisQueue.Dequeue();
                if (!SearchSourceCurrent(project, asset)) continue;
                try
                {
                    _activeAutomaticMedia = (project, asset, settings);
                    await AnalyzeIntelligentAssetAsync(project, asset, settings, false, cts.Token, background: true);
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { throw; }
                catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
                {
                    DiagnosticsLog.Write("Automatic media analysis: " + asset.Name, ex);
                    if (SearchSourceCurrent(project, asset)) SetStatus("Media analysis incomplete: " + asset.Name + " — " + ex.Message);
                }
                finally { _activeAutomaticMedia = null; }
                if (SearchSourceCurrent(project, asset)) RefreshMediaBin();
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _backgroundMediaSearch = null;
            StartAutomaticMediaSearch();
        }
    }

    private async Task AnalyzeIntelligentAssetAsync(EditorProject project, MediaAsset asset,
        MediaSearchSettings settings, bool rebuild, CancellationToken token, bool background = false)
    {
        await _mediaAnalysisGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (!SearchSourceCurrent(project, asset)) return;
            var analysisAsset = MediaLibraryService.Snapshot(asset);
            if (await Task.Run(() => analysisAsset.IsMissing, token)) return;
            var errors = new List<string>();
            if ((settings.Scenes && asset.HasVideo && !asset.IsStillImage) ||
                (settings.HasModels && ((settings.Visual.Length > 0 && (asset.HasVideo || asset.IsStillImage)) ||
                    (settings.Audio.Length > 0 && asset.HasAudio))))
            {
                try
                {
                    await Task.Run(() => IntelligentMediaSearch.AnalyzeAsync(analysisAsset, settings.Python,
                        settings.HasModels ? settings.Visual : "", settings.HasModels ? settings.Audio : "",
                        token, rebuild, settings.Scenes, background), token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !UiErrorGuard.IsFatal(ex))
                { errors.Add(ex.Message); }
            }
            token.ThrowIfCancellationRequested();
            // Never replace corrections, or a transcript imported while this job was waiting.
            if (SearchSourceCurrent(project, asset) && settings.HasSpeech && asset.HasAudio &&
                asset.SourceSettings.Transcript is null)
            {
                try
                {
                    var snapshot = MediaLibraryService.Snapshot(asset);
                    await Task.Run(() => IntelligentMediaSearch.AnalyzeSpeechAsync(snapshot, settings,
                        rebuild, background, token), token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !UiErrorGuard.IsFatal(ex))
                { errors.Add(ex.Message); }
            }
            if (errors.Count > 0) throw new InvalidOperationException(string.Join("; ", errors));
        }
        finally { _mediaAnalysisGate.Release(); }
    }

    private async Task OpenIntelligentMediaSearchAsync()
    {
        var project = _project;
        var selected = SelectedMediaAssets().ToArray();
        var window = new Window { Title = "Intelligent media search", Width = 900, Height = 760,
            MinWidth = 480, MinHeight = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,Auto"), Margin = new Thickness(14) };
        var settings = new StackPanel { Spacing = 5 };
        var saved = MediaSearchPreferences.Load();
        var status = new TextBlock { Text = "Search metadata, source dialogue, scene boundaries and generated tags. Generated speech stays local until explicitly adopted.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6) };
        settings.Children.Add(new TextBlock { Text = "Scene detection needs only bundled FFmpeg. Optional local models run offline. " +
            "Install PyTorch, Transformers, Pillow and NumPy in a trusted Python environment; select CLIP or AST AudioSet safetensors folders. " +
            "For speech choose whisper-cli and its GGML model. Save to enable automatic analysis of new imports.",
            TextWrapping = TextWrapping.Wrap });
        async Task<string?> Folder(string title)
        {
            var picked = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
            return picked.FirstOrDefault()?.TryGetLocalPath();
        }
        async Task<string?> FilePicker(string title, string pattern)
        {
            var picked = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title, AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType(title) { Patterns = new[] { pattern } } }
            });
            return picked.FirstOrDefault()?.TryGetLocalPath();
        }
        TextBox PathRow(string label, string initial, Func<Task<string?>> pick)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 5 };
            var box = new TextBox { Text = initial, Watermark = label, MaxLength = 4096, IsReadOnly = true };
            var choose = new Button { Content = "Choose " + label };
            var clear = new Button { Content = "Clear" };
            choose.Click += async (_, _) =>
            {
                try { var value = await pick(); if (value is not null) box.Text = value; }
                catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { status.Text = ex.Message; }
            };
            clear.Click += (_, _) => box.Text = "";
            row.Children.Add(box); Grid.SetColumn(choose, 1); row.Children.Add(choose);
            Grid.SetColumn(clear, 2); row.Children.Add(clear); settings.Children.Add(row);
            return box;
        }
        var python = PathRow("Python", saved.Python, () => FilePicker("Trusted Python", "*.exe"));
        var visual = PathRow("CLIP", saved.Visual, () => Folder("Local CLIP model"));
        var audio = PathRow("AST", saved.Audio, () => Folder("Local AST AudioSet model"));
        var whisper = PathRow("whisper-cli", saved.Whisper, () => FilePicker("Trusted whisper-cli", "*.exe"));
        var whisperModel = PathRow("GGML model", saved.WhisperModel, () => FilePicker("Whisper GGML model", "*.bin"));
        var scenes = new CheckBox { Content = "Detect scene boundaries (FFmpeg)", IsChecked = saved.Scenes };
        var automatic = new CheckBox { Content = "Automatically analyze newly imported media (opt-in)", IsChecked = saved.AutoAnalyze };
        var save = new Button { Content = "Validate paths and save settings" };
        var stopAuto = new Button { Content = "Cancel queued automatic analysis" };
        var settingsActions = new WrapPanel { Orientation = Orientation.Horizontal, Children = { scenes, automatic, save, stopAuto } };
        settings.Children.Add(settingsActions);
        var setup = new Expander { Header = "Local analysis setup and automatic indexing", IsExpanded = false,
            Content = new ScrollViewer { Content = settings, MaxHeight = 350 } };
        root.Children.Add(setup);
        MediaSearchSettings ReadSettings() => new(python.Text ?? "", visual.Text ?? "", audio.Text ?? "",
            whisper.Text ?? "", whisperModel.Text ?? "", scenes.IsChecked == true, automatic.IsChecked == true);
        save.Click += (_, _) =>
        {
            try
            {
                var value = ReadSettings();
                MediaSearchPreferences.Save(value);
                StopAutomaticMediaSearch();
                status.Text = value.AutoAnalyze ? "Saved. New imports will be analyzed automatically." : "Saved. Automatic analysis is disabled.";
            }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { status.Text = ex.Message; }
        };
        stopAuto.Click += (_, _) => { StopAutomaticMediaSearch(); status.Text = "Queued automatic analysis cancelled."; };

        var queryRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,130,Auto"), Margin = new Thickness(0, 8) };
        var query = new TextBox { Watermark = "e.g. dog on a beach, spoken phrase, applause, scene", MaxLength = 512 };
        var kinds = new ComboBox { ItemsSource = new[] { "all", "metadata", "dialogue", "visual", "audio", "scene" }, SelectedIndex = 0 };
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
        Grid.SetRow(status, 4); root.Children.Add(status);
        var select = new Button { Content = "Locate in Media Bin", IsEnabled = false };
        var seek = new Button { Content = "Open source monitor at result", IsEnabled = false };
        var adopt = new Button { Content = "Adopt generated transcript for editing", IsEnabled = false };
        var navigation = new WrapPanel { Orientation = Orientation.Horizontal, Children = { select, seek, adopt } };
        Grid.SetRow(navigation, 5); root.Children.Add(navigation);
        window.Content = root;
        CancellationTokenSource? active = null;
        bool closed = false, openSource = false;
        IntelligentMediaSearch.Hit? chosen = null;
        bool Current() => !closed && !_closing && !_loadingProject && ReferenceEquals(project, _project);
        void EnableNavigation()
        {
            select.IsEnabled = active is null && results.SelectedItem is IntelligentMediaSearch.Hit;
            adopt.IsEnabled = active is null && results.SelectedItem is IntelligentMediaSearch.Hit { GeneratedDialogue: true };
            seek.IsEnabled = active is null && results.SelectedItem is IntelligentMediaSearch.Hit h &&
                !h.Asset.IsMissing && (h.Asset.HasVideo || h.Asset.HasAudio);
        }
        results.SelectionChanged += (_, _) => EnableNavigation();
        void Choose(bool open)
        {
            if (!Current() || active is not null || results.SelectedItem is not IntelligentMediaSearch.Hit h ||
                !project.Media.Contains(h.Asset) || !IntelligentMediaSearch.HitCurrent(h))
            { status.Text = "Search result is stale. Search again."; return; }
            chosen = h; openSource = open; window.Close();
        }
        select.Click += (_, _) => Choose(false);
        seek.Click += (_, _) => Choose(true);
        results.DoubleTapped += (_, _) => { if (seek.IsEnabled) Choose(true); };
        async Task Run(Func<CancellationToken, Task> work)
        {
            if (active is not null || !Current()) return;
            using var cts = new CancellationTokenSource();
            active = _manualMediaSearch = cts;
            // Preempt background work rather than waiting behind a low-priority lease.
            if (_backgroundMediaSearch is { IsCancellationRequested: false } backgroundJob)
            {
                if (_activeAutomaticMedia is { } pending && SearchSourceCurrent(pending.Project, pending.Asset))
                    _mediaAnalysisQueue.Enqueue(pending);
                backgroundJob.Cancel();
            }
            analyze.IsEnabled = analyzeSelected.IsEnabled = search.IsEnabled = select.IsEnabled = seek.IsEnabled = adopt.IsEnabled = false;
            settings.IsEnabled = false;
            query.IsEnabled = kinds.IsEnabled = semantic.IsEnabled = force.IsEnabled = false;
            cancel.IsEnabled = true;
            try { await work(cts.Token); }
            catch (OperationCanceledException) { if (Current()) status.Text = "Cancelled; completed indexes retained."; }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { if (Current()) status.Text = ex.Message; }
            finally
            {
                active = null;
                if (ReferenceEquals(_manualMediaSearch, cts)) _manualMediaSearch = null;
                StartAutomaticMediaSearch();
                if (Current())
                {
                    analyze.IsEnabled = search.IsEnabled = true;
                    analyzeSelected.IsEnabled = selected.Length > 0;
                    settings.IsEnabled = true;
                    query.IsEnabled = kinds.IsEnabled = semantic.IsEnabled = force.IsEnabled = true;
                    cancel.IsEnabled = false; EnableNavigation();
                }
            }
        }
        async Task Analyze(MediaAsset[] assets, CancellationToken token)
        {
            var configuration = ReadSettings();
            MediaSearchPreferences.ValidateSetup(configuration);
            var rebuild = force.IsChecked == true;
            var candidates = assets.Where(configuration.Applies).ToArray();
            int completed = 0, failed = 0; string lastError = "";
            foreach (var asset in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (!Current()) return;
                status.Text = $"Analyzing {completed + failed + 1}/{candidates.Length}: {asset.Name} (manual priority)";
                try
                {
                    await AnalyzeIntelligentAssetAsync(project, asset, configuration, rebuild, token);
                    completed++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !UiErrorGuard.IsFatal(ex))
                { failed++; lastError = ex.Message; }
                if (Current()) RefreshMediaBin();
            }
            if (Current()) status.Text = $"Analyzed {completed}/{candidates.Length}; {failed} incomplete." +
                (failed > 0 ? " Last error: " + lastError : "") + " Search to refresh results.";
        }
        adopt.Click += async (_, _) => await Run(async token =>
        {
            if (results.SelectedItem is not IntelligentMediaSearch.Hit { GeneratedDialogue: true } h ||
                !SearchSourceCurrent(project, h.Asset) || h.Asset.SourceSettings.Transcript is not null) return;
            var snapshot = MediaLibraryService.Snapshot(h.Asset);
            var transcript = await Task.Run(() => IntelligentMediaSearch.GeneratedTranscriptAsync(snapshot, token), token);
            token.ThrowIfCancellationRequested();
            if (transcript is null || !Current() || !SearchSourceCurrent(project, h.Asset) ||
                h.Asset.SourceSettings.Transcript is not null || !IntelligentMediaSearch.HitCurrent(h) ||
                _pendingEdit is not null)
            { status.Text = "Source or edit changed. Search again before adopting."; return; }
            // Explicit user action, not background indexing: normal undo/redo
            // semantics and project size validation intentionally apply.
            CommitSourceSettings(h.Asset, h.Asset.SourceSettings with { Transcript = transcript }, "Adopt generated transcript");
            results.ItemsSource = null;
            status.Text = "Transcript adopted. Open Professional Transcript to correct or edit it.";
        });
        analyze.Click += async (_, _) => await Run(t => Analyze(project.Media.ToArray(), t));
        analyzeSelected.Click += async (_, _) => await Run(t => Analyze(selected, t));
        async Task Search(CancellationToken token)
        {
            var q = query.Text?.Trim() ?? "";
            var kind = kinds.SelectedItem as string ?? "all";
            if (q.Length == 0 && kind == "scene") q = "scene";
            if (q.Length == 0) { results.ItemsSource = null; status.Text = "Enter a search phrase."; return; }
            var originals = project.Media.ToDictionary(a => a.Id, StringComparer.Ordinal);
            var assets = originals.Values.Select(MediaLibraryService.Snapshot).ToArray();
            var configuration = ReadSettings();
            (string Key, float[] Vector)? embedding = null;
            results.ItemsSource = null;
            status.Text = "Searching media…";
            if (semantic.IsChecked == true && (kind is "all" or "visual"))
                embedding = await Task.Run(() => IntelligentMediaSearch.EmbedAsync(configuration.Python, configuration.Visual, q, token), token);
            var found = await Task.Run(() => IntelligentMediaSearch.SearchAsync(assets, q, kind, embedding, token), token);
            if (!Current()) return;
            var live = project.Media.ToHashSet();
            results.ItemsSource = found.Where(h => originals.TryGetValue(h.Asset.Id, out var a) && live.Contains(a) &&
                ReferenceEquals(a.SourceSettings, h.Asset.SourceSettings))
                .Select(h => h with { Asset = originals[h.Asset.Id] }).ToArray();
            status.Text = $"{((IntelligentMediaSearch.Hit[])results.ItemsSource).Length} results (maximum 500). Source times and model labels are approximate.";
        }
        search.Click += async (_, _) => await Run(Search);
        cancel.Click += (_, _) => active?.Cancel();
        window.Closed += (_, _) => { closed = true; active?.Cancel(); };
        await window.ShowDialog(this);
        if (chosen is not { } hit || !SearchSourceCurrent(project, hit.Asset) || !IntelligentMediaSearch.HitCurrent(hit)) return;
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
        if (openSource && !hit.Asset.IsMissing && (hit.Asset.HasVideo || hit.Asset.HasAudio))
        {
            if (_sourceWindow is null)
            {
                _sourceWindow = new SourceRecordWindow(() => _project, PlaceFromSource, hit.Asset, SourceAnnotationsChanged);
                _sourceWindow.Closed += (_, _) => _sourceWindow = null;
                _sourceWindow.Show(this);
            }
            _sourceWindow.MatchSource(hit.Asset, Math.Clamp(hit.Time ?? 0, 0, Math.Max(0, hit.Asset.DurationSeconds)));
            _sourceWindow.Activate();
        }
        SetStatus(hit.Time is double t ? $"Located {hit.Asset.Name} at source time {t:0.###}s." : "Located " + hit.Asset.Name);
    }
}
