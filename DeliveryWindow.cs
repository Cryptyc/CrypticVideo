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
internal sealed partial class DeliveryWindow : Window
{
    private sealed class DeliveryJob
    {
        public required string Name { get; init; }
        public required RenderSequence Sequence { get; init; }
        public required ExportSettings Settings { get; init; }
        public bool RunQc { get; init; }
        public ExportQcReport? QcReport { get; set; }
        public string QcReportPath { get; set; } = "";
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
    private readonly List<ExportProfile> _profiles =
        ExportProfiles.BuiltIn.Prepend(ExportProfiles.MatchSequenceProfile).ToList();
    /// <summary>"Match sequence" first, then the fixed delivery sizes.</summary>
    private static readonly IReadOnlyList<ExportResolution> Resolutions =
        ExportProfiles.Resolutions.Prepend(ExportProfiles.MatchSequence).ToArray();
    private readonly Func<SequenceSettings> _sequenceSettings;
    private readonly List<ExportProfile> _userProfiles = new();
    private readonly ComboBox _resolution = new();
    private readonly ComboBox _codec = new();
    private readonly ComboBox _audioBitrate = new();
    private readonly TextBox _videoBitrate = new();
    private readonly TextBox _presetName = new() { Watermark = "New preset name", Width = 185 };
    private readonly ComboBox _mode = new();
    private readonly ComboBox _colour = new();
    private readonly ComboBox _professionalFormat = new();
    private readonly ComboBox _masterProfile = new();
    private readonly CheckBox _twoPass = new() { Content = "Two-pass x264 (MP4 H.264 only)" };
    private readonly CheckBox _qualityCheck = new()
    {
        Content = "Run post-export quality control (decode, black frames, silence, peaks and A/V timing)",
        IsChecked = true
    };
    private readonly Button _recheck = new() { Content = "QC selected export" };
    private readonly Button _report = new() { Content = "View QC report" };
    private readonly TextBox _subtitleFile = new() { Watermark = "Optional external SRT to embed" };
    private readonly ComboBox _captionDelivery = new();
    private readonly TextBlock _formatHint = new()
    {
        TextWrapping = TextWrapping.Wrap,
        Foreground = Brush.Parse("#B7C8DD"), FontSize = 11
    };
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

    private static string PresetsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "delivery-presets.json");

    private static string HistoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "delivery-history.json");

    public DeliveryWindow(Func<(RenderSequence Sequence, string Name)> snapshot,
        Func<SequenceSettings> sequenceSettings, ExportEncodingPreference defaultEncoding)
    {
        _snapshot = snapshot;
        _sequenceSettings = sequenceSettings;
        _encodingPreference = defaultEncoding;
        Title = "Delivery — CrypticVideo";
        Width = 900;
        Height = 780;
        MinWidth = 690;
        MinHeight = 510;
        Background = Brush.Parse("#171B24");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        LoadUserPresets();
        // Non-16:9 sequences start on Match sequence; 16:9 keeps Web / YouTube.
        var initialProfile = Math.Abs(sequenceSettings().AspectRatio - 16 / 9.0) > .01 ? 0 : 2;
        _preset.ItemsSource = _profiles;
        _preset.SelectedIndex = initialProfile;
        _resolution.ItemsSource = Resolutions;
        _codec.ItemsSource = new[] { "H.264 / AVC", "H.265 / HEVC" };
        _audioBitrate.ItemsSource = new[] { "128 kbps AAC", "192 kbps AAC",
            "256 kbps AAC", "320 kbps AAC" };
        _preset.SelectionChanged += (_, _) =>
        {
            if (_preset.SelectedItem is ExportProfile profile) ApplyPreset(profile);
        };
        ApplyPreset(_profiles[initialProfile]);
        _mode.ItemsSource = new[] { "Automatic (GPU then software)", "GPU only",
            "Software only" };
        _mode.SelectedIndex = defaultEncoding == ExportEncodingPreference.SoftwareOnly
            ? 2 : 0;
        _colour.ItemsSource = new[] { "Rec.709 SDR / 8-bit H.264 or HEVC",
            "Rec.2020 HDR10 PQ / 10-bit HEVC",
            "Rec.2020 HLG / 10-bit HEVC" };
        _colour.SelectedIndex = 0;
        _professionalFormat.ItemsSource = new[]
        {
            "MP4 • H.264 / HEVC", "MOV • ProRes intermediate",
            "MOV • DNxHR intermediate", "PNG frame sequence"
        };
        _professionalFormat.SelectedIndex = 0;
        _masterProfile.ItemsSource = new[]
        {
            "Standard", "High quality", "10-bit / maximum quality"
        };
        _masterProfile.SelectedIndex = 1;
        _captionDelivery.ItemsSource = new[]
        {
            "Burn subtitles into picture", "Embed current captions (MP4)",
            "Create SRT sidecar"
        };
        _captionDelivery.SelectedIndex = 0;
        _captionDelivery.SelectionChanged += (_, _) => UpdateProfessionalOptions();
        _professionalFormat.SelectionChanged += (_, _) => UpdateProfessionalOptions();
        _codec.SelectionChanged += (_, _) => UpdateProfessionalOptions();
        _colour.SelectionChanged += (_, _) => UpdateProfessionalOptions();
        _mode.SelectionChanged += (_, _) => UpdateProfessionalOptions();
        _twoPass.IsCheckedChanged += (_, _) => UpdateProfessionalOptions();
        _subtitleFile.TextChanged += (_, _) => UpdateProfessionalOptions();
        UpdateProfessionalOptions();

        var body = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        body.Children.Add(new TextBlock { Text = "EXPORT & DELIVERY",
            FontSize = 20, FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#EEF3FD") });
        body.Children.Add(new TextBlock {
            Text = "Queue MP4, ProRes/DNxHR MOV masters or PNG image sequences " +
                   "while continuing to edit. Jobs snapshot the timeline when queued.",
            Foreground = Brush.Parse("#BAC9E0"), TextWrapping = TextWrapping.Wrap });
        var options = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,1*,2*"),
            ColumnSpacing = 12 };
        AddField(options, "Delivery preset", _preset, 0);
        AddField(options, "Encoder", _mode, 1);
        AddField(options, "Output colour", _colour, 2);
        body.Children.Add(options);
        var quality = new Grid { ColumnDefinitions = new ColumnDefinitions("2*,1*,1*,1*"),
            ColumnSpacing = 12 };
        AddField(quality, "Output resolution", _resolution, 0);
        AddField(quality, "Codec (SDR)", _codec, 1);
        AddField(quality, "Video Mbps", _videoBitrate, 2);
        AddField(quality, "Audio", _audioBitrate, 3);
        body.Children.Add(quality);
        var professional = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("2*,1*,2*"),
            ColumnSpacing = 12
        };
        AddField(professional, "Delivery format", _professionalFormat, 0);
        AddField(professional, "Master quality profile", _masterProfile, 1);
        AddField(professional, "Optional embedded captions", _subtitleFile, 2);
        body.Children.Add(professional);
        var professionalRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10
        };
        professionalRow.Children.Add(_twoPass);
        professionalRow.Children.Add(new TextBlock
        {
            Text = "Subtitle delivery", VerticalAlignment = VerticalAlignment.Center
        });
        professionalRow.Children.Add(_captionDelivery);
        var chooseSubtitle = new Button { Content = "Choose SRT…" };
        chooseSubtitle.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Choose SubRip subtitles to embed",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("SubRip subtitle") { Patterns = new[] { "*.srt" } }
                    }
                });
            var file = files.FirstOrDefault()?.TryGetLocalPath();
            if (file is not null) _subtitleFile.Text = file;
        };
        professionalRow.Children.Add(chooseSubtitle);
        var clearSubtitle = new Button { Content = "Clear SRT" };
        clearSubtitle.Click += (_, _) => _subtitleFile.Text = "";
        professionalRow.Children.Add(clearSubtitle);
        body.Children.Add(professionalRow);
        body.Children.Add(_qualityCheck);
        body.Children.Add(_formatHint);
        var presetsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        presetsRow.Children.Add(_presetName);
        var savePreset = new Button { Content = "Save custom preset" };
        savePreset.Click += SavePreset_Click;
        presetsRow.Children.Add(savePreset);
        body.Children.Add(presetsRow);
        _add.Click += Add_Click;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(_add);
        var legacy = new Button { Content = "Advanced single export…" };
        legacy.Click += async (_, _) =>
        {
            if (_workerRunning)
            {
                _status.Text = "The queue is rendering. Wait until it finishes before using advanced single export.";
                return;
            }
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
            else if (job is { State: "Checking" })
            {
                job.State = "Canceling";
                job.Cancellation?.Cancel();
            }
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
        _recheck.Click += async (_, _) => await RecheckSelectedAsync();
        _report.Click += (_, _) => ShowSelectedQcReport();
        tools.Children.Add(_recheck);
        tools.Children.Add(_report);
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
            $"{_jobs.Count(j => j.State is "Rendering" or "Canceling" or "Checking")} active  •  " +
            $"{_jobs.Count(j => j.State == "Completed")} completed";
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        var job = Selected();
        var running = job?.State is "Rendering" or "Canceling" or "Checking";
        _cancel.IsEnabled = job?.State is "Queued" or "Rendering" or "Checking";
        _retry.IsEnabled = job?.State is "Canceled" or "Failed";
        _recheck.IsEnabled = job?.State == "Completed" && !_workerRunning;
        _report.IsEnabled = job?.QcReport is not null;
        _remove.IsEnabled = job is not null && !running;
        _up.IsEnabled = job?.State == "Queued" && _queue.SelectedIndex > 0 &&
            _jobs[_queue.SelectedIndex - 1].State == "Queued";
        _down.IsEnabled = job?.State == "Queued" && _queue.SelectedIndex < _jobs.Count - 1 &&
            _jobs[_queue.SelectedIndex + 1].State == "Queued";
        _progress.Value = (job?.Fraction ?? 0) * 100;
        _selectedDetail.Text = job is null ? "Select a render to inspect its output and progress." :
            $"{job.State} • {job.Name} • {job.Settings.Width}×{job.Settings.Height} • " +
            $"{job.Sequence.FrameRate.Label} • {job.Settings.Format} • " +
            $"{job.Settings.OutputColour}\n{job.Settings.Destination}\n{job.Detail}" +
            (job.QcReport is null ? "" :
                $"\nQC: {job.QcReport.Summary}" +
                (job.QcReportPath.Length == 0 ? "" : "\n" + job.QcReportPath));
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
            var profile = _preset.SelectedItem as ExportProfile ?? _profiles[2];
            var resolution = Resolutions[Math.Clamp(
                _resolution.SelectedIndex, 0, Resolutions.Count - 1)];
            if (resolution == ExportProfiles.MatchSequence)
                resolution = new ExportResolution(sequence.Settings.Width,
                    sequence.Settings.Height, sequence.Settings.Summary);
            var bitrate = ParseVideoBitrate();
            var format = SelectedProfessionalFormat();
            var extension = ProfessionalRenderService.Extension(format);
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = format == ProfessionalExportFormat.PngSequence
                    ? "Choose a name for a new PNG frame-sequence folder"
                    : "Queue professional delivery",
                DefaultExtension = extension.TrimStart('.'),
                SuggestedFileName = SafeName(name) + "-" + profile.Id + extension,
                FileTypeChoices = new[]
                {
                    new FilePickerFileType(ProfessionalRenderService.Label(format))
                    {
                        Patterns = new[] { "*" + extension }
                    }
                },
                ShowOverwritePrompt = true
            });
            var output = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(output)) return;
            if (!output.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                output += extension;
            output = Path.GetFullPath(output);
            if (_jobs.Any(j => j.State is "Queued" or "Rendering" or "Canceling" &&
                string.Equals(j.Settings.Destination, output,
                    StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("An active queued export already targets that file.");
            var colour = (VideoColourSpace)Math.Clamp(_colour.SelectedIndex, 0, 2);
            var codec = colour == VideoColourSpace.Rec709
                ? (ExportVideoCodec)Math.Clamp(_codec.SelectedIndex, 0, 1)
                : ExportVideoCodec.Hevc;
            var subtitleFile = (_subtitleFile.Text ?? "").Trim();
            var delivery = (SubtitleDeliveryMode)Math.Clamp(
                _captionDelivery.SelectedIndex, 0, 2);
            var projectCues = CaptionDeliveryService.SnapshotCues(sequence);
            if (delivery != SubtitleDeliveryMode.BurnIn &&
                projectCues.Count == 0)
                throw new InvalidOperationException(
                    "Create captions in the subtitle workspace before embedding or writing a sidecar.");
            if (delivery == SubtitleDeliveryMode.EmbedMovText &&
                format != ProfessionalExportFormat.Mp4)
                throw new InvalidOperationException(
                    "Selectable subtitle streams require MP4 output.");
            if (delivery == SubtitleDeliveryMode.SidecarSrt &&
                format == ProfessionalExportFormat.PngSequence)
                throw new InvalidOperationException(
                    "SRT sidecars require a video output.");
            if (delivery == SubtitleDeliveryMode.SidecarSrt &&
                File.Exists(Path.ChangeExtension(output, ".srt")))
                throw new IOException(
                    "An SRT sidecar already exists beside this output. Choose a different name.");
            // Each queued delivery owns its own subtitle payload. Editing
            // the source SRT after queuing cannot change a running job.
            string? subtitleText = null;
            if (delivery == SubtitleDeliveryMode.BurnIn &&
                format != ProfessionalExportFormat.PngSequence &&
                subtitleFile.Length != 0)
            {
                if (!File.Exists(subtitleFile) ||
                    new FileInfo(subtitleFile).Length > 10 * 1024 * 1024)
                    throw new ArgumentException("Choose a valid SRT file under 10 MiB.");
                subtitleText = await File.ReadAllTextAsync(subtitleFile);
                CaptionService.ParseSrt(subtitleText);
            }
            var settings = new ExportSettings(output, "auto", resolution.Width,
                resolution.Height, bitrate, SelectedAudioBitrate(),
                codec, (ExportEncoderMode)Math.Clamp(_mode.SelectedIndex, 0, 2),
                OutputColour: colour, Format: format,
                MasterProfile: (ProfessionalMasterProfile)Math.Clamp(
                    _masterProfile.SelectedIndex, 0, 2),
                TwoPass: _twoPass.IsChecked == true,
                SubtitleFile: delivery == SubtitleDeliveryMode.BurnIn &&
                    format != ProfessionalExportFormat.PngSequence &&
                    subtitleFile.Length > 0 ? subtitleFile : null,
                SubtitleSrtText: delivery == SubtitleDeliveryMode.EmbedMovText
                    ? CaptionService.WriteSrt(projectCues) : subtitleText,
                CaptionDelivery: delivery,
                CaptionSidecarText: delivery == SubtitleDeliveryMode.SidecarSrt
                    ? CaptionService.WriteSrt(projectCues) : null);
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
            RunQc = _qualityCheck.IsChecked == true,
                Settings = settings };
            _jobs.Add(job);
            RefreshQueue(_jobs.Count - 1);
            _status.Text = format == ProfessionalExportFormat.PngSequence
                ? $"Queued image sequence {Path.GetFileNameWithoutExtension(output)}_frames. The editor remains usable."
                : $"Queued {Path.GetFileName(output)}. The editor remains usable.";
            StartQueue();
        }
        catch (Exception ex)
        {
            _status.Text = "Cannot queue delivery: " + ex.Message;
        }
    }

    private ProfessionalExportFormat SelectedProfessionalFormat() =>
        (ProfessionalExportFormat)Math.Clamp(_professionalFormat.SelectedIndex, 0, 3);

    private void UpdateProfessionalOptions()
    {
        var format = SelectedProfessionalFormat();
        var mp4 = format == ProfessionalExportFormat.Mp4;
        if (_captionDelivery.SelectedIndex == 1 && !mp4)
            _captionDelivery.SelectedIndex = 0;
        if (_captionDelivery.SelectedIndex == 2 &&
            format == ProfessionalExportFormat.PngSequence)
            _captionDelivery.SelectedIndex = 0;
        _captionDelivery.IsEnabled =
            format != ProfessionalExportFormat.PngSequence;
        if (_mode.SelectedIndex == 1 &&
            (!mp4 || _captionDelivery.SelectedIndex == 1 ||
             !string.IsNullOrWhiteSpace(_subtitleFile.Text)))
            _mode.SelectedIndex = 2;
        _videoBitrate.IsEnabled = mp4;
        _audioBitrate.IsEnabled = format != ProfessionalExportFormat.PngSequence;
        _masterProfile.IsEnabled = !mp4 &&
            format != ProfessionalExportFormat.PngSequence;
        _codec.IsEnabled = mp4;
        _mode.IsEnabled = mp4;
        _twoPass.IsEnabled = mp4 && _codec.SelectedIndex == 0 &&
            _colour.SelectedIndex == 0 && _mode.SelectedIndex != 1;
        if (!_twoPass.IsEnabled) _twoPass.IsChecked = false;
        _subtitleFile.IsEnabled =
            format != ProfessionalExportFormat.PngSequence &&
            _captionDelivery.SelectedIndex == 0;
        if (format != ProfessionalExportFormat.Mp4 && _colour.SelectedIndex != 0)
            _colour.SelectedIndex = 0;
        _colour.IsEnabled = mp4;
        _formatHint.Text = format switch
        {
            ProfessionalExportFormat.MovProRes =>
                "ProRes MOV: 10-bit 4:2:2 intermediate, 24-bit PCM audio; " +
                "software prores_ks required. Profiles: 422, 422 HQ, 4444. " +
                "ProRes 4444 is encoded with an opaque alpha plane because " +
                "CrypticVideo's compositor currently renders an opaque canvas.",
            ProfessionalExportFormat.MovDnxHr =>
                "DNxHR MOV: SQ/HQ 8-bit 4:2:2 or HQX 10-bit 4:2:2; " +
                "24-bit PCM audio. Software dnxhd required.",
            ProfessionalExportFormat.PngSequence =>
                "PNG frames are delivered in a NEW *_frames folder, beginning at " +
                "frame_000001.png. No audio or embedded subtitles; the existing " +
                "destination folder will never be overwritten.",
            _ => "MP4 offers normal hardware/software H.264/HEVC, " +
                "optional two-pass x264, and selectable mov_text subtitles. " +
                "Choose Burn-in, selectable MP4 subtitles, or an SRT sidecar. " +
                "Selectable/sidecar exports omit burned-in caption graphics."
        };
    }

    private void ApplyPreset(ExportProfile profile)
    {
        _resolution.SelectedIndex = Resolutions.ToList().FindIndex(
            r => r.Width == profile.Width && r.Height == profile.Height);
        _codec.SelectedIndex = (int)profile.Codec;
        var bitrate = profile == ExportProfiles.MatchSequenceProfile
            ? ExportProfiles.SuggestedBitrateKbps(_sequenceSettings())
            : profile.VideoBitrateKbps;
        _videoBitrate.Text = (bitrate / 1000.0)
            .ToString("0.###", CultureInfo.CurrentCulture);
        _audioBitrate.SelectedIndex = profile.AudioBitrateKbps switch
        {
            128 => 0, 256 => 2, 320 => 3, _ => 1
        };
        if (_professionalFormat.ItemsSource is not null)
        {
            _professionalFormat.SelectedIndex = (int)profile.Format;
            _masterProfile.SelectedIndex = (int)profile.MasterProfile;
            _twoPass.IsChecked = profile.TwoPass;
            UpdateProfessionalOptions();
        }
    }

    private int SelectedAudioBitrate() => _audioBitrate.SelectedIndex switch
    {
        0 => 128, 2 => 256, 3 => 320, _ => 192
    };

    private int ParseVideoBitrate()
    {
        if (!double.TryParse(_videoBitrate.Text, NumberStyles.Float,
                CultureInfo.CurrentCulture, out var mbps) ||
            !double.IsFinite(mbps) || mbps is < 0.5 or > 120)
            throw new ArgumentException("Video bitrate must be 0.5 to 120 Mbps.");
        return (int)Math.Round(mbps * 1000);
    }

    private void SavePreset_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var label = _presetName.Text?.Trim() ?? "";
            if (label.Length is < 1 or > 50)
                throw new ArgumentException("Enter a preset name (1–50 characters).");
            var resolution = Resolutions[Math.Clamp(
                _resolution.SelectedIndex, 0, Resolutions.Count - 1)];
            var profile = new ExportProfile(Guid.NewGuid().ToString("N"), label,
                "User-defined delivery settings.", resolution.Width,
                resolution.Height, ParseVideoBitrate(), SelectedAudioBitrate(),
                (ExportVideoCodec)Math.Clamp(_codec.SelectedIndex, 0, 1),
                SelectedProfessionalFormat(),
                (ProfessionalMasterProfile)Math.Clamp(_masterProfile.SelectedIndex, 0, 2),
                _twoPass.IsChecked == true);
            if (_userProfiles.Count >= 30)
                throw new InvalidOperationException("Maximum 30 custom presets.");
            _userProfiles.Add(profile);
            _profiles.Add(profile);
            Directory.CreateDirectory(Path.GetDirectoryName(PresetsPath)!);
            File.WriteAllText(PresetsPath, JsonSerializer.Serialize(_userProfiles));
            _preset.ItemsSource = _profiles.ToArray();
            _preset.SelectedIndex = _profiles.Count - 1;
            _status.Text = $"Saved reusable preset: {label}.";
        }
        catch (Exception ex) { _status.Text = "Could not save preset: " + ex.Message; }
    }

    private void LoadUserPresets()
    {
        try
        {
            if (!File.Exists(PresetsPath)) return;
            var items = JsonSerializer.Deserialize<List<ExportProfile>>(
                File.ReadAllText(PresetsPath)) ?? new();
            foreach (var p in items.Take(30))
            {
                if (p is null || string.IsNullOrWhiteSpace(p.Label) ||
                    !Resolutions.Any(r => r.Width == p.Width && r.Height == p.Height) ||
                    p.VideoBitrateKbps is < 500 or > 120000 ||
                    p.AudioBitrateKbps is < 64 or > 320 ||
                    !Enum.IsDefined(p.Codec) ||
                    !Enum.IsDefined(p.Format) ||
                    !Enum.IsDefined(p.MasterProfile) ||
                    (p.TwoPass && (p.Format != ProfessionalExportFormat.Mp4 ||
                                   p.Codec != ExportVideoCodec.H264))) continue;
                _userProfiles.Add(p);
                _profiles.Add(p);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                    or JsonException) { }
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
                    if (job.Settings.CaptionDelivery == SubtitleDeliveryMode.SidecarSrt)
                        await WriteSubtitleSidecarAsync(job.Settings, job.Cancellation.Token);
                    job.Fraction = 1;
                    job.State = "Completed";
                    job.Detail = $"Encoder: {result.Encoder}" +
                        (result.FellBack ? " (fallback)" : "") +
                        $" • elapsed {job.Watch.Elapsed:hh\\:mm\\:ss}";
                    if (job.RunQc)
                        await RunJobQcAsync(job, job.Cancellation.Token);
                    RecordHistory(job);
                }
                catch (OperationCanceledException)
                {
                    job.State = "Canceled";
                    job.Detail = "Canceled; existing destination retained.";
                }
                catch (Exception ex)
                {
                    DiagnosticsLog.Write("Delivery failed (" +
                        job.Settings.Format + ")", ex);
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
        finally
        {
            _workerRunning = false;
            RefreshQueue(); // Re-enable manual QC when the delivery queue is idle.
        }
    }

    private static async Task WriteSubtitleSidecarAsync(
        ExportSettings settings, CancellationToken token)
    {
        var target = Path.ChangeExtension(settings.Destination, ".srt");
        if (string.IsNullOrWhiteSpace(settings.CaptionSidecarText))
            throw new InvalidOperationException("No SRT captions were captured for sidecar export.");
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary,
                settings.CaptionSidecarText, System.Text.Encoding.UTF8, token);
            token.ThrowIfCancellationRequested();
            // Never silently overwrite a pre-existing subtitle deliverable.
            File.Move(temporary, target, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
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
