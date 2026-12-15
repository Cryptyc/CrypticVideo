using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CrypticVideo.Services;
using CrypticVideo.Controls;

namespace CrypticVideo;

/// <summary>
/// Phase 0: on-demand, bounded diagnostics and deterministic FFmpeg compositor
/// benchmark. No instrumentation processes run when this window is closed;
/// the project and render-cache contents are never mutated.
/// </summary>
public partial class MainWindow
{
    private Window? _rendererDiagnosticsWindow;
    private Window? _resourceMonitorWindow;

    private static (StackPanel Panel, Action Refresh) CreateResourceJobPanel()
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(new TextBlock
        {
            Text = "GLOBAL RESOURCE JOBS", FontSize = 13,
            FontWeight = FontWeight.SemiBold, Foreground = EditorTheme.Text
        });
        var resourceSummary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(resourceSummary);
        var jobList = new ListBox { MinHeight = 125, Height = 180 };
        panel.Children.Add(jobList);
        var stopJob = new Button { Content = "Cancel selected job", IsEnabled = false };
        panel.Children.Add(stopJob);
        var listedJobs = Array.Empty<GlobalResourceManager.Job>();
        void RefreshResourceJobs()
        {
            var selected = jobList.SelectedIndex >= 0 && jobList.SelectedIndex < listedJobs.Length
                ? listedJobs[jobList.SelectedIndex].Id : -1;
            var snapshot = GlobalResourceManager.Shared.GetSnapshot();
            resourceSummary.Text = $"CPU units {snapshot.CpuInUse}/{snapshot.CpuLimit} · " +
                $"disk units {snapshot.DiskInUse}/{snapshot.DiskLimit} · " +
                $"{snapshot.Active} active · {snapshot.Waiting} queued (adaptive targets, not OS utilisation)";
            listedJobs = GlobalResourceManager.Shared.GetJobs().ToArray();
            jobList.ItemsSource = listedJobs.Select(j =>
                $"{(j.Cancelling ? "Cancelling" : j.Active ? "Running" : "Queued")} · " +
                $"{j.Priority} · {j.Name} · {j.Seconds:0}s").ToArray();
            jobList.SelectedIndex = Array.FindIndex(listedJobs, j => j.Id == selected);
            stopJob.IsEnabled = jobList.SelectedIndex >= 0 &&
                !listedJobs[jobList.SelectedIndex].Cancelling;
        }
        jobList.SelectionChanged += (_, _) =>
        {
            var index = jobList.SelectedIndex;
            stopJob.IsEnabled = index >= 0 && index < listedJobs.Length &&
                !listedJobs[index].Cancelling;
        };
        stopJob.Click += (_, _) =>
        {
            var index = jobList.SelectedIndex;
            if (index >= 0 && index < listedJobs.Length)
                GlobalResourceManager.Shared.Cancel(listedJobs[index].Id);
            RefreshResourceJobs();
        };
        panel.Children.Add(new TextBlock
        {
            Text = "PERSISTENT DERIVED CACHE", FontSize = 13,
            FontWeight = FontWeight.SemiBold, Foreground = EditorTheme.Text
        });
        var cacheSummary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(cacheSummary);
        var activeCache = PersistentCachePreferences.Active;
        panel.Children.Add(new TextBlock
        {
            Text = "Active root: " + activeCache.Root +
                "\nSet an absolute parent folder (blank = default). Location and capacity apply after all editor instances restart. " +
                "Changing location leaves old disposable data in its original folder.",
            TextWrapping = TextWrapping.Wrap
        });
        var location = new TextBox { Text = activeCache.Location, Watermark = "Default local application data" };
        var capacity = new TextBox
        {
            Text = activeCache.CapacityMiB.ToString(CultureInfo.InvariantCulture),
            Watermark = "Capacity in MiB (64–65536)"
        };
        panel.Children.Add(location);
        panel.Children.Add(new TextBlock { Text = "Capacity (MiB)" });
        panel.Children.Add(capacity);
        var cacheActions = new WrapPanel { Orientation = Orientation.Horizontal };
        var saveCache = new Button { Content = "Save for next restart" };
        var clearCache = new Button { Content = "Clear current derived files" };
        var refreshCache = new Button { Content = "Refresh disk usage" };
        cacheActions.Children.Add(saveCache);
        cacheActions.Children.Add(clearCache);
        cacheActions.Children.Add(refreshCache);
        panel.Children.Add(cacheActions);
        panel.Children.Add(new TextBlock
        {
            Text = "Clearing removes only committed thumbnails, waveforms and generated search data; " +
                "authored project data, proxies and manual renders are retained. Active jobs may regenerate data.",
            TextWrapping = TextWrapping.Wrap
        });
        var cacheMessage = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(cacheMessage);
        void RefreshCacheSummary()
        {
            var stats = PersistentCacheBudget.Shared.Snapshot;
            cacheSummary.Text = $"Disk (last reconciled): {stats.Bytes / 1048576d:0.0}/{stats.Budget / 1048576d:0} MiB · " +
                $"{stats.Entries} entries\nSession: {stats.Hits} hits · {stats.Misses} misses · {stats.Writes} writes · " +
                $"{stats.Evictions} evictions · {stats.Skipped} skipped timeline writes · {stats.Scans} inventory scans";
        }
        async Task CacheAction(Func<Task<string>> action)
        {
            saveCache.IsEnabled = clearCache.IsEnabled = refreshCache.IsEnabled = false;
            try { cacheMessage.Text = await action(); }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { cacheMessage.Text = ex.Message; }
            finally
            {
                saveCache.IsEnabled = clearCache.IsEnabled = refreshCache.IsEnabled = true;
                RefreshCacheSummary();
            }
        }
        saveCache.Click += async (_, _) =>
        {
            if (!int.TryParse(capacity.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mib))
            { cacheMessage.Text = "Enter a whole-number capacity in MiB."; return; }
            var settings = new PersistentCacheSettings(location.Text?.Trim() ?? "", mib);
            await CacheAction(async () =>
            {
                await Task.Run(() => PersistentCachePreferences.Save(settings));
                return "Saved. Close and restart every editor instance to apply.";
            });
        };
        clearCache.Click += async (_, _) => await CacheAction(async () =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            int remaining = await Task.Run(() => PersistentCacheBudget.Shared.ClearAsync(stop.Token));
            return remaining == 0 ? "Committed derived files cleared." :
                $"{remaining} locked entries remain; retry after active jobs finish.";
        });
        refreshCache.Click += async (_, _) => await CacheAction(async () =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await Task.Run(() => PersistentCacheBudget.Shared.MaintainAsync(stop.Token, force: true));
            return "Disk usage reconciled.";
        });
        RefreshResourceJobs();
        RefreshCacheSummary();

        return (panel, () => { RefreshResourceJobs(); RefreshCacheSummary(); });
    }

    private void ResourceMonitor_Click(object? sender, RoutedEventArgs e)
    {
        if (_resourceMonitorWindow is not null)
        {
            _resourceMonitorWindow.Activate();
            return;
        }
        var (panel, refresh) = CreateResourceJobPanel();
        panel.Margin = new Thickness(16);
        var window = new Window
        {
            Title = "Global Resource Jobs · CrypticVideo",
            Width = 620, Height = 390, MinWidth = 420, MinHeight = 330,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = EditorTheme.Canvas,
            Content = new ScrollViewer { Content = panel }
        };
        _resourceMonitorWindow = window;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => refresh();
        window.Closed += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_resourceMonitorWindow, window)) _resourceMonitorWindow = null;
        };
        timer.Start();
        window.Show(this);
    }
    private CancellationTokenSource? _rendererBenchmarkCancel;
    private RenderingBenchmarkService.Report? _lastRenderingBenchmark;

    private void RendererDiagnostics_Click(object? sender, RoutedEventArgs e)
    {
        if (_rendererDiagnosticsWindow is not null)
        {
            _rendererDiagnosticsWindow.Activate();
            return;
        }

        RendererProfiler.Start();
        _compositePlayer.TrackExistingProcessesForProfiler();
        var window = new Window
        {
            Title = "Rendering Diagnostics, Benchmarks & Fidelity · CrypticVideo",
            Width = 935, Height = 815, MinWidth = 700, MinHeight = 580,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = EditorTheme.Canvas
        };
        _rendererDiagnosticsWindow = window;
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(17) };
        root.Children.Add(new TextBlock
        {
            Text = "RENDERING DIAGNOSTICS & BENCHMARKS",
            FontWeight = FontWeight.Bold, FontSize = 19,
            Foreground = EditorTheme.Text
        });
        root.Children.Add(new TextBlock
        {
            Text = "Live timings cover the current FFmpeg preview and its CPU bitmap " +
                "presentation. GPU-engine and dedicated-memory counters are best-effort " +
                "Windows per-process samples. Native D3D11 timestamp execution, decoder " +
                "preparation and DXGI budget pressure are reported separately when available.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = EditorTheme.Secondary
        });

        var liveTitle = new TextBlock
        {
            Text = "LIVE PLAYBACK / PROCESS MEASUREMENTS",
            FontSize = 13, FontWeight = FontWeight.SemiBold,
            Foreground = EditorTheme.Text
        };
        root.Children.Add(liveTitle);
        var live = new TextBox
        {
            Text = "Start playback or scrub to collect samples.",
            IsReadOnly = true, AcceptsReturn = true,
            FontFamily = new FontFamily("Consolas"), FontSize = 11,
            MinHeight = 190, Height = 270,
            TextWrapping = TextWrapping.NoWrap
        };
        root.Children.Add(live);
        var liveActions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        var reset = new Button { Content = "Reset live samples" };
        liveActions.Children.Add(reset);
        var exportLive = new Button { Content = "Export live metrics (.json)…" };
        liveActions.Children.Add(exportLive);
        root.Children.Add(liveActions);
        var timelineRun = new Button { Content = "Run timeline UI acceptance" };
        var timelineStop = new Button { Content = "Cancel timeline acceptance", IsEnabled = false };
        var timelineResult = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = "Use a disposable project, ideally 10,000 clips. Exercises actual scroll and paused preview submission using the currently active backend; restores cursor and scroll position." };
        var timelineActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        timelineActions.Children.Add(timelineRun);
        timelineActions.Children.Add(timelineStop);
        root.Children.Add(timelineActions);
        root.Children.Add(timelineResult);

        var (resourcePanel, RefreshResourceJobs) = CreateResourceJobPanel();
        root.Children.Add(resourcePanel);

        root.Children.Add(new TextBlock
        {
            Text = "REPRODUCIBLE CURRENT-TIMELINE BENCHMARK",
            FontSize = 13, FontWeight = FontWeight.SemiBold,
            Foreground = EditorTheme.Text
        });
        root.Children.Add(new TextBlock
        {
            Text = "Benchmarks render a frozen timeline snapshot starting at the playhead. " +
                "Each run starts a new FFmpeg process, decodes the same frames, applies " +
                "the real preview filter graph and drains its raw BGRA output. " +
                "A warm-up pass is excluded. Playback UI and audio are not benchmarked. " +
                "For comparisons, disable background rendering and keep the machine idle.",
            FontSize = 11, Foreground = EditorTheme.Secondary,
            TextWrapping = TextWrapping.Wrap
        });

        var parameters = new WrapPanel { Orientation = Orientation.Horizontal };
        ComboBox Choice(string label, IReadOnlyList<string> choices, int initial,
            double width)
        {
            var group = new StackPanel
            {
                Margin = new Thickness(0, 0, 12, 7),
                Spacing = 4, Width = width
            };
            group.Children.Add(new TextBlock
            {
                Text = label, Foreground = EditorTheme.Secondary, FontSize = 11
            });
            var box = new ComboBox
            {
                ItemsSource = choices, SelectedIndex = initial,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            group.Children.Add(box);
            parameters.Children.Add(group);
            return box;
        }
        var backend = Choice("Backend", new[] {
            "Software", "D3D11VA-assisted", "CUDA-assisted" }, 0, 190);
        var resolution = Choice("Preview render size", new[] {
            "Full 960×540", "Fast 640×360" }, 0, 150);
        var frameCount = Choice("Frames per run", new[] {
            "60", "120", "240", "480" }, 1, 130);
        var repeats = Choice("Measured runs", new[] {
            "1", "3", "5" }, 1, 125);
        root.Children.Add(parameters);

        var benchmarkActions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        var run = new Button { Content = "Run benchmark", Classes = { "accent" } };
        var cancel = new Button { Content = "Cancel", IsEnabled = false };
        var export = new Button
        {
            Content = "Export benchmark (.json)…", IsEnabled = false
        };
        benchmarkActions.Children.Add(run);
        benchmarkActions.Children.Add(cancel);
        benchmarkActions.Children.Add(export);
        var validateGraph = new Button { Content = "Inspect / validate typed graph" };
        benchmarkActions.Children.Add(validateGraph);
        var exportGraph = new Button
        {
            Content = "Export graph (.json)…", IsEnabled = false
        };
        benchmarkActions.Children.Add(exportGraph);
        var gpuPlanCheck = new Button { Content = "Check GPU FX support" };
        benchmarkActions.Children.Add(gpuPlanCheck);
        root.Children.Add(benchmarkActions);
        var status = new TextBlock
        {
            Text = "No benchmark run yet.", FontSize = 11,
            Foreground = EditorTheme.Secondary,
            TextWrapping = TextWrapping.Wrap
        };
        root.Children.Add(status);
        var benchmarkText = new TextBox
        {
            Text = "Results will appear here.",
            IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas"), FontSize = 11,
            MinHeight = 160, Height = 210
        };
        root.Children.Add(benchmarkText);

        root.Children.Add(new TextBlock
        {
            Text = "RENDERING FIDELITY & PREVIEW/EXPORT PARITY",
            FontSize = 13, FontWeight = FontWeight.SemiBold,
            Foreground = EditorTheme.Text
        });
        root.Children.Add(new TextBlock
        {
            Text = "SAMPLED 960×540 SDR EFFECTS ONLY — not 4K, HDR, encoded " +
                "delivery, all frames or monitor/display colour. The full, " +
                "unsliced export effects graph is compared against software " +
                "preview and actual native D3D11/HLSL pixels. YUV420p export " +
                "conversion is measured separately and never rejects GPU FX. " +
                "Only an actual GPU pixel mismatch can trigger revision-specific " +
                "FFmpeg fallback. Late-playhead reference renders may be expensive.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = EditorTheme.Secondary
        });
        var parityActions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        var parityRun = new Button
        {
            Content = "Validate preview fidelity", Classes = { "accent" }
        };
        var parityCancel = new Button
        {
            Content = "Cancel validation", IsEnabled = false
        };
        var parityExport = new Button
        {
            Content = "Export fidelity report (.json)…", IsEnabled = false
        };
        parityActions.Children.Add(parityRun);
        parityActions.Children.Add(parityCancel);
        parityActions.Children.Add(parityExport);
        root.Children.Add(parityActions);
        var parityStatus = new TextBlock
        {
            Text = "NOT CERTIFIED: Only sampled 960×540 SDR pre-encode effects " +
                "are tested. Run at representative timeline positions.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = EditorTheme.Secondary
        };
        root.Children.Add(parityStatus);
        var parityText = new TextBox
        {
            Text = "Run validation to compare actual pixels from each renderer.",
            IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas"), FontSize = 11,
            MinHeight = 180, Height = 250
        };
        root.Children.Add(parityText);
        window.Content = new ScrollViewer
        {
            Content = root,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };

        WindowsGpuCounters.Sample? lastGpu = null;
        RendererProfiler.Snapshot? lastSnapshot = null;
        bool gpuSampling = false;
        var updates = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        string MiB(long bytes) => (bytes / 1048576.0)
            .ToString("0.0", CultureInfo.InvariantCulture) + " MiB";
        string FormatLive(RendererProfiler.Snapshot sample)
        {
            var rows = new List<string>
            {
                $"Backend: {sample.Backend} · FFmpeg processes launched: {sample.ProcessLaunches}",
                $"Presented/dropped: {sample.PlaybackPresented}/{sample.PlaybackDropped} · " +
                $"drop %: {(sample.PlaybackPresented + sample.PlaybackDropped == 0 ? 0 :
                    sample.PlaybackDropped * 100.0 /
                    (sample.PlaybackPresented + sample.PlaybackDropped)):0.0}% · " +
                $"max last-interval lateness: {sample.PlaybackMaxLatenessMs:0.0} ms",
                "Editor CPU: " + (sample.EditorCpuPercent is { } percent
                    ? percent.ToString("0.0", CultureInfo.InvariantCulture) + "%"
                    : "warming up") +
                $" · editor memory: {MiB(sample.EditorWorkingSetBytes)}",
                $"Child FFmpeg CPU: " +
                (sample.ChildCpuPercent is { } childCpu
                    ? childCpu.ToString("0.0", CultureInfo.InvariantCulture) + "%"
                    : "warming up") +
                $" · cumulative: {sample.CumulativeChildCpuSeconds:0.00} s" +
                $" · RAM: {MiB(sample.ChildrenWorkingSetBytes)} " +
                $" · peak: {MiB(sample.PeakChildWorkingSetBytes)}",
                $"Cache read hits/misses: {sample.CacheHits}/{sample.CacheMisses}" +
                $" · hardware fallbacks: {sample.HardwareFallbacks}",
                "GPU engine activity: " + (sample.GpuEngineActivityPercent is { } gpu
                    ? gpu.ToString("0.0", CultureInfo.InvariantCulture) + "%"
                    : "N/A") +
                " · dedicated process VRAM: " +
                (sample.GpuDedicatedMemoryBytes is { } bytes
                    ? MiB(bytes) : "N/A"),
                "GPU kernel execution time: " + sample.GpuKernelTime,
                "GPU counters: " + sample.GpuCoverage,
                "Native decoder pool: " + NativeGpuCompositor.DecoderPoolDiagnostics,
                "Preview bottleneck: " + PreviewHostCounters.Description,
                $"Proxy preemptions (session): {GpuWorkloadAdmission.Shared.ProxyPreemptions}",
                "",
                "STAGE                           total    p50 ms   p95 ms   p99 ms",
                "---------------------------------------------------------------"
            };
            foreach (var stage in sample.Stages)
                rows.Add($"{stage.Stage,-30} {stage.TotalSamples,6} " +
                    $"{stage.P50Ms,9:0.00} {stage.P95Ms,8:0.00} {stage.P99Ms,8:0.00}");
            rows.Add("");
            rows.Add("Stage percentiles: most recent 512 samples; totals since reset.");
            rows.Add("GPU-assisted pipe durations include CPU/filter/download/IPC overhead.");
            return string.Join("\n", rows);
        }

        updates.Tick += async (_, _) =>
        {
            if (_rendererDiagnosticsWindow != window) return;
            RefreshResourceJobs();
            PreviewHostCounters.Request();
            lastSnapshot = RendererProfiler.Capture(lastGpu?.EngineActivity,
                lastGpu?.DedicatedBytes,
                lastGpu?.Coverage ?? "Sampling Windows GPU counters…");
            live.Text = FormatLive(lastSnapshot);
            if (!gpuSampling)
            {
                gpuSampling = true;
                try
                {
                    var ids = RendererProfiler.TrackedProcessIds();
                    var data = await Task.Run(() => WindowsGpuCounters.Read(ids));
                    if (_rendererDiagnosticsWindow == window) lastGpu = data;
                }
                catch (Exception ex)
                {
                    if (_rendererDiagnosticsWindow == window)
                        lastGpu = new(null, null, "GPU sample failed: " + ex.GetType().Name);
                }
                finally { gpuSampling = false; }
            }
        };

        reset.Click += (_, _) =>
        {
            RendererProfiler.Clear();
            lastGpu = null;
            status.Text = "Live counters reset.";
            lastSnapshot = RendererProfiler.Capture();
            live.Text = FormatLive(lastSnapshot);
        };

        async Task SaveJsonAsync(string title, string name, string data)
        {
            try
            {
                var file = await StorageProvider.SaveFilePickerAsync(
                    new FilePickerSaveOptions
                    {
                        Title = title, SuggestedFileName = name,
                        DefaultExtension = "json",
                        ShowOverwritePrompt = true,
                        FileTypeChoices = new[]
                        {
                            new FilePickerFileType("JSON metrics report")
                            {
                                Patterns = new[] { "*.json" }
                            }
                        }
                    });
                var path = file?.TryGetLocalPath();
                if (path is null) return;
                if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    path += ".json";
                await File.WriteAllTextAsync(path, data);
                status.Text = "Saved metrics: " + path;
            }
            catch (Exception ex) { status.Text = "Cannot export report: " + ex.Message; }
        }
        timelineStop.Click += (_, _) => _rendererBenchmarkCancel?.Cancel();
        timelineRun.Click += async (_, _) =>
        {
            if (_rendererBenchmarkCancel is not null || _rendererFidelityCancel is not null) return;
            using var stop = new CancellationTokenSource();
            _rendererBenchmarkCancel = stop;
            timelineRun.IsEnabled = run.IsEnabled = parityRun.IsEnabled = false;
            timelineStop.IsEnabled = true;
            try
            {
                var report = await RunTimelineUiAcceptanceAsync(stop.Token);
                timelineResult.Text = report;
                if (!stop.IsCancellationRequested && _rendererDiagnosticsWindow == window)
                    await SaveJsonAsync("Export timeline UI acceptance", "timeline-ui-acceptance.json", report);
            }
            catch (OperationCanceledException) { timelineResult.Text = "Timeline acceptance cancelled."; }
            catch (Exception ex) { timelineResult.Text = "Timeline acceptance failed: " + ex.Message; }
            finally
            {
                if (ReferenceEquals(_rendererBenchmarkCancel, stop)) _rendererBenchmarkCancel = null;
                if (_rendererDiagnosticsWindow == window)
                {
                    timelineRun.IsEnabled = run.IsEnabled = parityRun.IsEnabled = true;
                    timelineStop.IsEnabled = false;
                }
            }
        };
        exportLive.Click += async (_, _) =>
        {
            var snapshot = lastSnapshot ?? RendererProfiler.Capture(
                lastGpu?.EngineActivity, lastGpu?.DedicatedBytes,
                lastGpu?.Coverage ?? "Not sampled");
            await SaveJsonAsync("Export live renderer diagnostics",
                "crypticvideo-live-render-metrics.json",
                System.Text.Json.JsonSerializer.Serialize(snapshot,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        };
        export.Click += async (_, _) =>
        {
            if (_lastRenderingBenchmark is { } report)
                await SaveJsonAsync("Export rendering benchmark",
                    "crypticvideo-render-benchmark.json",
                    RenderingBenchmarkService.ToJson(report));
        };

        RenderExecutionGraph? inspectedGraph = null;
        validateGraph.Click += (_, _) =>
        {
            try
            {
                var result = RenderGraphContractTests.Run();
                inspectedGraph = null;
                exportGraph.IsEnabled = false;
                var description = result + Environment.NewLine + Environment.NewLine;
                if (_project.Clips.Count > 0)
                {
                    var capture = CapturePreviewSequence();
                    var settings = new ExportSettings("graph-inspection.mp4",
                        "mpeg4", FfmpegMediaService.PreviewWidth,
                        FfmpegMediaService.PreviewHeight, 1000);
                    inspectedGraph = RenderExecutionGraphBuilder.Build(capture,
                        RenderGraphRequest.From(settings,
                            includeVideo: true, includeAudio: true, padAudio: false));
                    description += RenderGraphContractTests.Summarize(inspectedGraph);
                    exportGraph.IsEnabled = true;
                }
                else
                    description += "Add a clip to inspect this project's graph.";
                benchmarkText.Text = description;
                status.Text = result;
            }
            catch (Exception ex)
            {
                inspectedGraph = null;
                exportGraph.IsEnabled = false;
                status.Text = "Typed graph validation failed: " + ex.Message;
            }
        };
        exportGraph.Click += async (_, _) =>
        {
            if (inspectedGraph is not null)
                await SaveJsonAsync("Export typed render graph",
                    "crypticvideo-typed-render-graph.json",
                    RenderGraphContractTests.ToJson(inspectedGraph));
        };
        gpuPlanCheck.Click += (_, _) =>
        {
            try
            {
                var advancedContracts = GpuAdvancedContractTests.Run();
                var sequence = CapturePreviewSequence();
                var plan = GpuCompositePlan.Build(sequence, _project.Media.ToArray());
                var frame = plan.Evaluate(_project.PlayheadSeconds);
                benchmarkText.Text =
                    advancedContracts + Environment.NewLine + Environment.NewLine +
                    "Phase 5 native HLSL GPU FX eligibility: SUPPORTED" + Environment.NewLine +
                    $"Typed graph output: {plan.VideoOutputNode}" + Environment.NewLine +
                    $"GPU source layers: {plan.Layers.Count}" + Environment.NewLine +
                    $"Active at playhead: {frame.Times.Count(t => t >= 0)}" +
                        Environment.NewLine +
                    $"HLSL uniform bytes/frame: {plan.Layers.Count * 352}" +
                        Environment.NewLine +
                    "GPU output pool: exactly three keyed BGRA8 textures" +
                        Environment.NewLine + Environment.NewLine +
                    "Available operations: animated transforms, advanced transitions, " +
                    "basic/multi-stack colour effects, a polygon mask, Skia " +
                    "PNG motion graphics and source-free adjustment stages." +
                        Environment.NewLine +
                    "This validates the plan only; it does not prove hardware " +
                    "decode, HLSL shader compilation, or GPU runtime support.";
                status.Text = "The current timeline satisfies Phase 4 graph eligibility.";
            }
            catch (Exception ex) when (ex is NotSupportedException or
                InvalidOperationException or ArgumentException)
            {
                benchmarkText.Text = "Phase 5 native GPU FX eligibility: UNSUPPORTED" +
                    Environment.NewLine + ex.Message + Environment.NewLine +
                    "The established FFmpeg preview/export backend remains available. " +
                    "Use Advanced: Prepare GPU for an explicit bounded " +
                    "FFmpeg-baked hybrid SDR preview of complex scenes.";
                status.Text = "GPU FX is not eligible for this timeline.";
            }
        };

        parityExport.Click += async (_, _) =>
        {
            if (_lastFidelityReport is { } report)
                await SaveJsonAsync("Export preview fidelity report",
                    "crypticvideo-render-fidelity.json",
                    RenderingFidelityService.ToJson(report));
        };
        parityCancel.Click += (_, _) => _rendererFidelityCancel?.Cancel();
        parityRun.Click += async (_, _) =>
        {
            if (_rendererFidelityCancel is not null ||
                _rendererBenchmarkCancel is not null) return;
            if (_gpuCompositeChanging ||
                _gpuAdvancedPreparationCancel is not null)
            {
                parityStatus.Text = "Finish GPU FX initialization or " +
                    "advanced GPU preparation before validating fidelity.";
                return;
            }
            var generation = new CancellationTokenSource();
            _rendererFidelityCancel = generation;
            parityRun.IsEnabled = false;
            parityCancel.IsEnabled = true;
            parityExport.IsEnabled = false;
            run.IsEnabled = false;
            _lastFidelityReport = null;
            try
            {
                PausePlayback();
                _seekCancellation?.Cancel();
                // Reference comparison must always use the originals, even
                // when editing proxies or viewer-only FX bypass are enabled.
                var source = TimelineRenderService.Capture(_project);
                var assets = _project.Media.ToArray();
                var project = _project;
                var sequenceId = project.ActiveSequenceId;
                var revision = _revision;
                var proxyRevision = _proxies.Revision;
                var at = _project.PlayheadSeconds;
                parityStatus.Text = "Capturing production and preview graphs…";
                var progress = new Progress<string>(message =>
                {
                    if (_rendererDiagnosticsWindow == window)
                        parityStatus.Text = message;
                });
                var report = await Task.Run(() =>
                    RenderingFidelityService.RunAsync(source, assets,
                        at, 5, progress, generation.Token), generation.Token);
                if (_rendererDiagnosticsWindow != window || _closing)
                    return;
                _lastFidelityReport = report;
                parityText.Text = RenderingFidelityService.Format(report);
                parityExport.IsEnabled = true;
                parityStatus.Text = "Confirming source media content has not changed…";
                var originalMediaUnchanged = await
                    RenderingFidelitySourceIdentity.InputsUnchangedAsync(
                        source, report.MediaFingerprint, generation.Token);
                if (_rendererDiagnosticsWindow != window || _closing) return;
                if (ReferenceEquals(_project, project) &&
                    _project.ActiveSequenceId == sequenceId &&
                    _revision == revision &&
                    _proxies.Revision == proxyRevision &&
                    originalMediaUnchanged)
                {
                    await ApplyFidelityFallbackAsync(report);
                    parityStatus.Text = report.Status switch
                    {
                        "Passed" => "PASS on sampled 960×540 SDR effect frames only. " +
                            "4K/HDR, full timeline, display and encoded exports " +
                            "remain unverified.",
                        "NativeMismatch" => "Native GPU differs from the " +
                            "complete export BGRA reference; GPU FX blocked " +
                            "for this revision.",
                        "NativeCaptureFailed" => "INCONCLUSIVE: GPU capture incomplete; " +
                            "no pixel-mismatch evidence or GPU blacklist.",
                        "SoftwareMismatch" => "Software preview differs " +
                            "from the complete export graph; GPU is not blocked " +
                            "without separate native mismatch evidence.",
                        "MultipleMismatches" => "Both software and native outputs " +
                            "differ from the full export effects graph; GPU FX " +
                            "disabled for this revision.",
                        _ => "FFmpeg comparison complete; native parity " +
                            "could not be verified on this device/sequence."
                    };
                }
                else
                    parityStatus.Text = "Report completed for a changed project, " +
                        "proxy generation or external media file. No fallback " +
                        "decision was applied to the newer contents.";
            }
            catch (OperationCanceledException)
            {
                if (_rendererDiagnosticsWindow == window)
                    parityStatus.Text = "Fidelity validation cancelled; " +
                        "temporary FFmpeg processes have been stopped.";
            }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
            {
                if (_rendererDiagnosticsWindow == window)
                    parityStatus.Text = "Fidelity validation failed: " +
                        ex.Message;
            }
            finally
            {
                if (ReferenceEquals(_rendererFidelityCancel, generation))
                    _rendererFidelityCancel = null;
                generation.Dispose();
                if (_rendererDiagnosticsWindow == window)
                {
                    parityRun.IsEnabled = true;
                    parityCancel.IsEnabled = false;
                    run.IsEnabled = true;
                }
            }
        };

        cancel.Click += (_, _) => _rendererBenchmarkCancel?.Cancel();
        run.Click += async (_, _) =>
        {
            if (_rendererBenchmarkCancel is not null ||
                _rendererFidelityCancel is not null) return;
            var generation = new CancellationTokenSource();
            _rendererBenchmarkCancel = generation;
            run.IsEnabled = false;
            parityRun.IsEnabled = false;
            cancel.IsEnabled = true;
            export.IsEnabled = false;
            _lastRenderingBenchmark = null;
            try
            {
                PausePlayback();
                _seekCancellation?.Cancel();
                var capture = CapturePreviewSequence();
                var options = new RenderingBenchmarkService.Options(
                    _project.PlayheadSeconds,
                    new[] { 60, 120, 240, 480 }[Math.Clamp(frameCount.SelectedIndex, 0, 3)],
                    new[] { 1, 3, 5 }[Math.Clamp(repeats.SelectedIndex, 0, 2)],
                    (RenderingBenchmarkService.Backend)Math.Clamp(backend.SelectedIndex, 0, 2),
                    resolution.SelectedIndex == 1 ? 640 : 960,
                    resolution.SelectedIndex == 1 ? 360 : 540);
                // Capture immutable clip state before awaiting; subsequent
                // timeline edits cannot change this benchmark's graph.
                status.Text = "Preparing immutable timeline snapshot…";
                var progress = new Progress<string>(message => status.Text = message);
                var report = await Task.Run(() =>
                    RenderingBenchmarkService.RunAsync(capture, options,
                        progress, generation.Token), generation.Token);
                if (_rendererDiagnosticsWindow != window) return;
                _lastRenderingBenchmark = report;
                benchmarkText.Text = RenderingBenchmarkService.Format(report);
                export.IsEnabled = true;
                status.Text = "Benchmark complete. Export JSON for later comparisons " +
                    "(includes FFmpeg binary and graph fingerprints).";
            }
            catch (OperationCanceledException)
            {
                if (_rendererDiagnosticsWindow == window)
                    status.Text = "Benchmark cancelled; temporary files and FFmpeg processes cleaned up.";
            }
            catch (Exception ex)
            {
                if (_rendererDiagnosticsWindow == window)
                    status.Text = "Benchmark failed: " + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(_rendererBenchmarkCancel, generation))
                    _rendererBenchmarkCancel = null;
                generation.Dispose();
                if (_rendererDiagnosticsWindow == window)
                {
                    run.IsEnabled = true;
                    parityRun.IsEnabled = true;
                    cancel.IsEnabled = false;
                }
            }
        };

        window.Closed += (_, _) =>
        {
            updates.Stop();
            _rendererBenchmarkCancel?.Cancel();
            _rendererFidelityCancel?.Cancel();
            _rendererDiagnosticsWindow = null;
            RendererProfiler.Stop();
        };
        updates.Start();
        _ = window.ShowDialog(this);
    }
}
