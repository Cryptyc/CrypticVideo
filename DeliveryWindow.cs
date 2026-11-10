using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Services;
using CrypticVideo.Models;

namespace CrypticVideo;

/// <summary>
/// Modeless delivery workspace. Every queued job holds its own immutable
/// render snapshot: editing, switching sequences and saving the live project
/// cannot change a render that is already queued.
/// </summary>
internal sealed class DeliveryWindow : Window
{
    private sealed class DeliveryJob
    {
        public required string Name { get; init; }
        public required RenderSequence Sequence { get; init; }
        public required ExportSettings Settings { get; init; }
        public string State { get; set; } = "Queued";
        public string Detail { get; set; } = "";
        public double Fraction { get; set; }
        public DateTimeOffset Added { get; init; } = DateTimeOffset.Now;
        public CancellationTokenSource? Cancellation { get; set; }
        public Stopwatch Watch { get; } = new();
        public string Label => $"{State,-10} {Fraction,5:P0}   {Name} — {Path.GetFileName(Settings.Destination)}";
    }

    private readonly Func<(RenderSequence Sequence, string Name)> _snapshot;
    private readonly ExportEncodingPreference _encodingPreference;
    private readonly List<DeliveryJob> _jobs = new();
    private readonly List<string> _log = new();
    private readonly ComboBox _preset = new();
    private readonly ComboBox _mode = new();
    private readonly ComboBox _colour = new();
    private readonly ListBox _queue = new() { MinHeight = 210 };
    private readonly TextBlock _selectedDetail = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _queueSummary = new();
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, Height = 13 };
    private readonly Button _cancel = new() { Content = "Cancel selected" };
    private readonly Button _retry = new() { Content = "Retry failed" };
    private readonly Button _remove = new() { Content = "Remove" };
    private readonly Button _up = new() { Content = "Move up" };
    private readonly Button _down = new() { Content = "Move down" };
    private readonly Button _add = new() { Content = "Add current sequence…" };
    private readonly TextBlock _history = new() { TextWrapping = TextWrapping.Wrap };
    private bool _workerRunning;
    private bool _reallyClosing;

    private static string HistoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "delivery-history.json");

    public DeliveryWindow(Func<(RenderSequence Sequence, string Name)> snapshot,
        ExportEncodingPreference defaultEncoding)
    {
        _snapshot = snapshot;
        _encodingPreference = defaultEncoding;
        Title = "Delivery — CrypticVideo";
        Width = 900;
        Height = 780;
        MinWidth = 690;
        MinHeight = 510;
        Background = Brush.Parse("#171B24");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _preset.ItemsSource = ExportProfiles.BuiltIn;
        _preset.SelectedIndex = 1;
        _mode.ItemsSource = new[] { "Automatic (GPU then software)", "GPU only",
            "Software only" };
        _mode.SelectedIndex = defaultEncoding == ExportEncodingPreference.SoftwareOnly
            ? 2 : 0;
        _colour.ItemsSource = new[] { "Rec.709 SDR / 8-bit H.264 or HEVC",
            "Rec.2020 HDR10 PQ / 10-bit HEVC",
            "Rec.2020 HLG / 10-bit HEVC" };
        _colour.SelectedIndex = 0;

        var body = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        body.Children.Add(new TextBlock { Text = "EXPORT & DELIVERY",
            FontSize = 20, FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#EEF3FD") });
        body.Children.Add(new TextBlock {
            Text = "Queue full-resolution MP4 exports while you continue editing. " +
                   "Each job captures its sequence and audio, effects and colour settings when added.",
            Foreground = Brush.Parse("#BAC9E0"), TextWrapping = TextWrapping.Wrap });
        var options = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,1*,2*"),
            ColumnSpacing = 12 };
        AddField(options, "Delivery preset", _preset, 0);
        AddField(options, "Encoder", _mode, 1);
        AddField(options, "Output colour", _colour, 2);
        body.Children.Add(options);
        _add.Click += Add_Click;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(_add);
        var legacy = new Button { Content = "Advanced single export…" };
        legacy.Click += async (_, _) =>
        {
            try
            {
                var (sequence, name) = _snapshot();
                var dialog = new ExportWindow(sequence, name, _encodingPreference);
                if (Owner is Window owner) await dialog.ShowDialog(owner);
                else await dialog.ShowDialog(this);
            }
            catch (Exception ex) { _status.Text = "Cannot prepare export: " + ex.Message; }
        };
        actions.Children.Add(legacy);
        body.Children.Add(actions);

        body.Children.Add(new TextBlock { Text = "RENDER QUEUE",
            FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#E6EAF3") });
        _queue.SelectionChanged += (_, _) => RefreshSelection();
        body.Children.Add(_queue);
        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        _cancel.Click += (_, _) =>
        {
            var job = Selected();
            if (job is { State: "Rendering" })
            {
                job.State = "Canceling";
                job.Cancellation?.Cancel();
            }
            else if (job is { State: "Queued" })
                job.State = "Canceled";
            RefreshQueue();
        };
        _retry.Click += (_, _) =>
        {
            var job = Selected();
            if (job is null || job.State is not ("Failed" or "Canceled")) return;
            job.State = "Queued"; job.Detail = ""; job.Fraction = 0;
            RefreshQueue(); StartQueue();
        };
        _remove.Click += (_, _) =>
        {
            var job = Selected();
            if (job is null || job.State is "Rendering" or "Canceling") return;
            _jobs.Remove(job); RefreshQueue();
        };
        _up.Click += (_, _) => Move(-1);
        _down.Click += (_, _) => Move(1);
        foreach (var b in new[] { _cancel, _retry, _remove, _up, _down })
            tools.Children.Add(b);
        body.Children.Add(tools);
        body.Children.Add(_queueSummary);
        body.Children.Add(_progress);
        body.Children.Add(_selectedDetail);
        body.Children.Add(_status);
        body.Children.Add(new TextBlock { Text = "RECENT DELIVERY HISTORY",
            FontWeight = FontWeight.SemiBold, Foreground = Brush.Parse("#DDE6F5") });
        body.Children.Add(_history);
        var dismiss = new Button { Content = "Return to editor",
            HorizontalAlignment = HorizontalAlignment.Right };
        dismiss.Click += (_, _) => Hide();
        body.Children.Add(dismiss);
        Content = new ScrollViewer { Content = body };

        Closing += (_, e) =>
        {
            if (_reallyClosing) return;
            // Closing the delivery workspace must not silently abandon
            // an active background export or kill its progress state.
            e.Cancel = true;
            Hide();
        };
        RefreshQueue();
        LoadHistory();
    }

    public void CloseForOwner()
    {
        _reallyClosing = true;
        foreach (var job in _jobs) job.Cancellation?.Cancel();
        Close();
    }

    private static void AddField(Grid grid, string title, Control picker, int column)
    {
        var container = new StackPanel { Spacing = 5 };
        container.Children.Add(new TextBlock { Text = title, FontSize = 12,
            Foreground = Brush.Parse("#D7E1EF") });
        container.Children.Add(picker);
        Grid.SetColumn(container, column);
        grid.Children.Add(container);
    }

    private DeliveryJob? Selected() => _queue.SelectedIndex is var index &&
        index >= 0 && index < _jobs.Count ? _jobs[index] : null;

    private void RefreshQueue(int? index = null)
    {
        var selectedIndex = index ?? _queue.SelectedIndex;
        _queue.ItemsSource = _jobs.Select(j => j.Label).ToArray();
        _queue.SelectedIndex = Math.Clamp(selectedIndex, -1, _jobs.Count - 1);
        _queueSummary.Text = $"{_jobs.Count(j => j.State == "Queued")} queued  •  " +
            $"{_jobs.Count(j => j.State is "Rendering" or "Canceling")} active  •  " +
            $"{_jobs.Count(j => j.State == "Completed")} completed";
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        var job = Selected();
        var running = job?.State is "Rendering" or "Canceling";
        _cancel.IsEnabled = job?.State is "Queued" or "Rendering";
        _retry.IsEnabled = job?.State is "Canceled" or "Failed";
        _remove.IsEnabled = job is not null && !running;
        _up.IsEnabled = job?.State == "Queued" && _queue.SelectedIndex > 0 &&
            _jobs[_queue.SelectedIndex - 1].State == "Queued";
        _down.IsEnabled = job?.State == "Queued" && _queue.SelectedIndex < _jobs.Count - 1 &&
            _jobs[_queue.SelectedIndex + 1].State == "Queued";
        _progress.Value = (job?.Fraction ?? 0) * 100;
        _selectedDetail.Text = job is null ? "Select a render to inspect its output and progress." :
            $"{job.State} • {job.Name} • {job.Settings.Width}×{job.Settings.Height} • " +
            $"{job.Sequence.FramesPerSecond} fps • {job.Settings.Codec} • " +
            $"{job.Settings.OutputColour}\n{job.Settings.Destination}\n{job.Detail}";
    }

    private void Move(int direction)
    {
        var index = _queue.SelectedIndex;
        var other = index + direction;
        if (index < 0 || other < 0 || other >= _jobs.Count ||
            _jobs[index].State != "Queued" || _jobs[other].State != "Queued")
            return;
        (_jobs[index], _jobs[other]) = (_jobs[other], _jobs[index]);
        RefreshQueue(other);
    }

    private async void Add_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            // Capture on the UI thread before asking the user for an output path.
            // No later timeline edits can mutate this render job.
            var (sequence, name) = _snapshot();
            if (sequence.DurationSeconds <= 0)
                throw new InvalidOperationException("The active sequence is empty.");
            var profile = ExportProfiles.BuiltIn[Math.Clamp(_preset.SelectedIndex,
                0, ExportProfiles.BuiltIn.Count - 1)];
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Queue MP4 delivery",
                DefaultExtension = "mp4",
                SuggestedFileName = SafeName(name) + "-" + profile.Id + ".mp4",
                FileTypeChoices = new[] {
                    new FilePickerFileType("MP4 video") { Patterns = new[] { "*.mp4" } }
                },
                ShowOverwritePrompt = true
            });
            var output = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(output)) return;
            if (!output.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
                output += ".mp4";
            output = Path.GetFullPath(output);
            if (_jobs.Any(j => j.State is "Queued" or "Rendering" or "Canceling" &&
                string.Equals(j.Settings.Destination, output,
                    StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("An active queued export already targets that file.");
            var colour = (VideoColourSpace)Math.Clamp(_colour.SelectedIndex, 0, 2);
            var codec = colour == VideoColourSpace.Rec709
                ? profile.Codec : ExportVideoCodec.Hevc;
            var settings = new ExportSettings(output, "auto", profile.Width,
                profile.Height, profile.VideoBitrateKbps, profile.AudioBitrateKbps,
                codec, (ExportEncoderMode)Math.Clamp(_mode.SelectedIndex, 0, 2),
                OutputColour: colour);
            TimelineRenderService.ValidateSettings(sequence, settings);
            var missing = TimelineNestedGraph.LeafInputs(sequence)
                .Where(c => !string.IsNullOrWhiteSpace(c.SourcePath) &&
                    !File.Exists(c.SourcePath))
                .Select(c => c.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException("Missing source media: " +
                    string.Join(", ", missing));
            var job = new DeliveryJob { Name = name, Sequence = sequence,
                Settings = settings };
            _jobs.Add(job);
            RefreshQueue(_jobs.Count - 1);
            _status.Text = $"Queued {Path.GetFileName(output)}. The editor remains usable.";
            StartQueue();
        }
        catch (Exception ex)
        {
            _status.Text = "Cannot queue delivery: " + ex.Message;
        }
    }

    private void StartQueue()
    {
        if (!_workerRunning) _ = ProcessQueueAsync();
    }

    private async Task ProcessQueueAsync()
    {
        if (_workerRunning) return;
        _workerRunning = true;
        try
        {
            while (true)
            {
                var job = _jobs.FirstOrDefault(j => j.State == "Queued");
                if (job is null) break;
                job.State = "Rendering";
                job.Cancellation = new CancellationTokenSource();
                job.Watch.Restart();
                RefreshQueue();
                var lastUi = Stopwatch.StartNew();
                var progress = new Progress<RenderProgress>(sample =>
                {
                    if (job.State != "Rendering") return;
                    job.Fraction = Math.Clamp(sample.Fraction, 0, 1);
                    job.Detail = sample.Detail;
                    if (lastUi.ElapsedMilliseconds < 250 && sample.Fraction < 1) return;
                    lastUi.Restart();
                    RefreshQueue();
                });
                try
                {
                    // RenderAsync already handles encoder probes, GPU fallback,
                    // temporary-file cleanup and atomic replacement on success.
                    var result = await TimelineRenderService.RenderAsync(job.Sequence,
                        job.Settings, progress, job.Cancellation.Token,
                        background: true);
                    job.Fraction = 1;
                    job.State = "Completed";
                    job.Detail = $"Encoder: {result.Encoder}" +
                        (result.FellBack ? " (fallback)" : "") +
                        $" • elapsed {job.Watch.Elapsed:hh\\:mm\\:ss}";
                    RecordHistory(job);
                }
                catch (OperationCanceledException)
                {
                    job.State = "Canceled";
                    job.Detail = "Canceled; existing destination retained.";
                }
                catch (Exception ex)
                {
                    job.State = "Failed";
                    job.Detail = ex.Message;
                }
                finally
                {
                    job.Watch.Stop();
                    job.Cancellation.Dispose();
                    job.Cancellation = null;
                    RefreshQueue();
                    _status.Text = $"{job.Name}: {job.State}. {job.Detail}";
                }
            }
        }
        finally { _workerRunning = false; }
    }

    private void RecordHistory(DeliveryJob job)
    {
        _log.Insert(0, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm} • {job.Name} • " +
            $"{job.Settings.Width}×{job.Settings.Height} • {job.Settings.Destination}");
        if (_log.Count > 30) _log.RemoveRange(30, _log.Count - 30);
        _history.Text = string.Join("\n", _log.Take(5));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HistoryPath)!);
            File.WriteAllText(HistoryPath, JsonSerializer.Serialize(_log));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void LoadHistory()
    {
        try
        {
            if (File.Exists(HistoryPath))
                _log.AddRange(JsonSerializer.Deserialize<List<string>>(
                    File.ReadAllText(HistoryPath))?.Take(30) ?? Array.Empty<string>());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                    or JsonException) { }
        _history.Text = _log.Count == 0 ? "No completed deliveries yet." :
            string.Join("\n", _log.Take(5));
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var text = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(text) ? "CrypticVideo" : text;
    }
}
