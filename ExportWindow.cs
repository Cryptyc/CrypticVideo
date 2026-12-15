using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Export setup and render progress in one modal dialog. Encoders are queried
/// from the installed/bundled FFmpeg executable, so LGPL-only bundles do not
/// advertise encoders such as libx264 unless they actually contain them.
/// </summary>
internal sealed class ExportWindow : Window
{
    private readonly RenderSequence _sequence;
    private readonly string _projectName;
    private readonly ComboBox _encoder;
    private readonly ComboBox _profile, _codec, _mode, _audioBitrate, _audioLayout;
    private readonly ComboBox _outputColour;
    private readonly TextBlock _outputColourHint;
    private readonly TextBlock _profileDescription;
    private readonly Control _manualEncoderField;
    private readonly ComboBox _resolution;
    private readonly ComboBox _quality;
    private readonly TextBox _bitrate;
    private IReadOnlyList<ExportEncoder> _availableEncoders = Array.Empty<ExportEncoder>();
    private bool _applyingProfile, _settingBitrate;
    private readonly ProgressBar _progressBar;
    private readonly CheckBox _postExportQc = new()
    {
        Content = "Run export quality control (black frames, clipping, silence, sync and file validation)",
        IsChecked = true
    };
    private readonly TextBlock _progressText;
    private readonly TextBlock _estimateText;
    private readonly Button _startButton;
    private readonly Button _cancelButton;
    private CancellationTokenSource? _renderCancellation;
    private bool _busy;
    private bool _finished;
    public string? ExportedPath { get; private set; }

    // Standard presets plus the sequence's own canvas when it is not a preset.
    private readonly IReadOnlyList<ExportResolution> Resolutions;
    private static readonly int[] AudioBitrates = { 128, 192, 256, 320 };
    private static readonly string[] Modes =
    {
        "Automatic — GPU first, software fallback",
        "GPU only — no software fallback",
        "Software only",
        "Specific FFmpeg encoder (advanced)"
    };

    private static readonly string[] QualityNames =
    {
        "Draft — smaller files", "Standard — balanced",
        "High — detailed video", "Maximum — larger files"
    };

    public ExportWindow(RenderSequence sequence, string projectName,
        ExportEncodingPreference defaultEncoding = ExportEncodingPreference.HardwarePreferred)
    {
        _sequence = sequence;
        _projectName = projectName;
        var canvas = sequence.Settings;
        Resolutions = ExportProfiles.Resolutions.Any(r =>
                r.Width == canvas.Width && r.Height == canvas.Height)
            ? ExportProfiles.Resolutions
            : ExportProfiles.Resolutions.Prepend(new ExportResolution(canvas.Width,
                canvas.Height, $"Sequence · {canvas.Width} × {canvas.Height}")).ToArray();
        Title = "Export Video — CrypticVideo";
        Width = 620;
        Height = 740;
        MinWidth = 565;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#171B24");

        var body = new StackPanel
        {
            Spacing = 13, Margin = new Thickness(22, 18, 22, 20)
        };
        body.Children.Add(new TextBlock
        {
            Text = "RENDER VIDEO",
            Foreground = Brush.Parse("#E2E9F6"),
            FontWeight = FontWeight.Bold, FontSize = 17
        });
        var durationText = TimeSpan.FromSeconds(sequence.DurationSeconds)
            .ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        body.Children.Add(new TextBlock
        {
            Text = $"Complete timeline • {sequence.Clips.Count} clips • " +
                   $"{durationText} • {sequence.FrameRate.Label}",
            Foreground = Brush.Parse("#B2C2D8"), FontSize = 11
        });

        _profile = new ComboBox
        {
            ItemsSource = ExportProfiles.BuiltIn.Select(p => p.Label)
                .Append("Custom settings").ToArray(),
            SelectedIndex = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(Field("Export preset", _profile));
        _profileDescription = new TextBlock
        {
            Foreground = Brush.Parse("#B1C9E9"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11
        };
        body.Children.Add(_profileDescription);

        _codec = new ComboBox
        {
            ItemsSource = new[] { "H.264 / AVC", "H.265 / HEVC", "AV1" },
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(Field("Video codec", _codec));
        _outputColour = new ComboBox
        {
            ItemsSource = new[]
            {
                "Rec.709 SDR / 8-bit MP4",
                "Rec.2020 HDR10 PQ / 10-bit HEVC",
                "Rec.2020 HLG / 10-bit HEVC"
            },
            SelectedIndex = (int)(sequence.ColourSettings?.WorkingSpace ??
                VideoColourSpace.Rec709),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(Field("Output colour and bit depth", _outputColour));
        _outputColourHint = new TextBlock
        {
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B7CEE9")
        };
        body.Children.Add(_outputColourHint);

        _mode = new ComboBox
        {
            ItemsSource = Modes,
            SelectedIndex = defaultEncoding == ExportEncodingPreference.SoftwareOnly
                ? (int)ExportEncoderMode.SoftwareOnly
                : (int)ExportEncoderMode.Automatic,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(Field("Encoding acceleration", _mode));

        _encoder = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = false,
            PlaceholderText = "Detecting available FFmpeg encoders…"
        };
        _manualEncoderField = Field("Specific FFmpeg encoder", _encoder);
        _manualEncoderField.IsVisible = false;
        body.Children.Add(_manualEncoderField);

        _resolution = new ComboBox
        {
            ItemsSource = Resolutions.Select(r => r.Label).ToArray(),
            SelectedIndex = 1, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(Field("Output resolution", _resolution));

        _quality = new ComboBox
        {
            ItemsSource = QualityNames,
            SelectedIndex = 1, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(Field("Quality preset", _quality));

        _bitrate = new TextBox
        {
            Watermark = "Video bitrate in Mbps",
            Text = "8", FontSize = 12
        };
        body.Children.Add(Field("Video bitrate (Mbps)", _bitrate));

        _audioBitrate = new ComboBox
        {
            ItemsSource = AudioBitrates.Select(v => $"{v} kbps AAC").ToArray(),
            SelectedIndex = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(Field("Audio quality", _audioBitrate));
        _audioLayout = new ComboBox { ItemsSource = new[] { "Stereo", "5.1 surround (FL FR FC LFE BL BR)" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(Field("Audio channel layout", _audioLayout));
        body.Children.Add(new TextBlock { Text = "5.1 uses the master-speaker assignment on each direct track or submix output. Stereo monitoring is unchanged.",
            TextWrapping = TextWrapping.Wrap, FontSize = 10 });

        // Export uses the same master-bus snapshot as preview. Make the
        // selected loudness setting visible before a long encode begins.
        var masterAudio = sequence.MasterAudio ?? new MasterAudioSettings();
        body.Children.Add(new TextBlock
        {
            Text = masterAudio.LoudnessNormalizeEnabled
                ? $"Master loudness normalization: ON · {masterAudio.TargetLufs:0.#} LUFS · " +
                  $"true peak {masterAudio.TruePeakDb:0.#} dBTP (Audio workspace)"
                : "Master loudness normalization: OFF · configure it in the Audio workspace",
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B9D5F0")
        });

        _estimateText = new TextBlock
        {
            Foreground = Brush.Parse("#AFC0D8"), FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        };
        body.Children.Add(_estimateText);
        body.Children.Add(_postExportQc);
        body.Children.Add(new TextBlock
        {
            Text = "Automatic mode tests the GPU at export resolution and " +
                   "falls back to software if necessary. FFmpeg's encoder list " +
                   "only indicates compiled support, not compatible drivers. " +
                   "All video layers, transitions, colour and audio tracks export.",
            Foreground = Brush.Parse("#B0C0D9"), FontSize = 11,
            TextWrapping = TextWrapping.Wrap, LineHeight = 16
        });

        _progressBar = new ProgressBar
        {
            Minimum = 0, Maximum = 100, Value = 0,
            Height = 14, IsVisible = false
        };
        body.Children.Add(_progressBar);
        _progressText = new TextBlock
        {
            Foreground = Brush.Parse("#A8BCE0"), FontSize = 11,
            TextWrapping = TextWrapping.Wrap, Text = ""
        };
        body.Children.Add(_progressText);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10, Margin = new Thickness(0, 7, 0, 0)
        };
        _cancelButton = new Button { Content = "Close", MinWidth = 100 };
        _startButton = new Button { Content = "Export MP4…", MinWidth = 138,
            IsEnabled = false };
        _startButton.Click += Start_Click;
        _cancelButton.Click += Cancel_Click;
        buttons.Children.Add(_cancelButton);
        buttons.Children.Add(_startButton);
        body.Children.Add(buttons);
        Content = new ScrollViewer { Content = body };

        _profile.SelectionChanged += (_, _) =>
        {
            if (_applyingProfile || _profile.SelectedIndex < 0) return;
            if (_profile.SelectedIndex < ExportProfiles.BuiltIn.Count)
                ApplyProfile(ExportProfiles.BuiltIn[_profile.SelectedIndex]);
            else
                _profileDescription.Text =
                    "Custom output. Resolution, codec, bitrate and audio can be adjusted.";
        };
        _resolution.SelectionChanged += (_, _) =>
        {
            if (_applyingProfile) return;
            UpdateRecommendedBitrate();
            MarkCustom();
            UpdateEncoderAvailability();
        };
        _quality.SelectionChanged += (_, _) =>
        {
            if (_applyingProfile) return;
            UpdateRecommendedBitrate();
            MarkCustom();
        };
        _outputColour.SelectionChanged += (_, _) =>
        {
            if (_outputColour.SelectedIndex > 0) _codec.SelectedIndex = 1;
            _codec.IsEnabled = _outputColour.SelectedIndex == 0 &&
                EncodingMode() != ExportEncoderMode.Manual;
            UpdateColourOutputHint();
            if (!_applyingProfile) MarkCustom();
            UpdateEncoderAvailability();
            UpdateEstimate();
        };
        _codec.SelectionChanged += (_, _) =>
        {
            if (_outputColour.SelectedIndex > 0 && _codec.SelectedIndex != 1)
            {
                _codec.SelectedIndex = 1;
                return;
            }
            if (!_applyingProfile) MarkCustom();
            UpdateEncoderAvailability();
        };
        _mode.SelectionChanged += (_, _) =>
        {
            _manualEncoderField.IsVisible =
                EncodingMode() == ExportEncoderMode.Manual;
            _codec.IsEnabled = EncodingMode() != ExportEncoderMode.Manual &&
                OutputColour() == VideoColourSpace.Rec709;
            UpdateEncoderAvailability();
        };
        _encoder.SelectionChanged += (_, _) => UpdateEncoderAvailability();
        _audioBitrate.SelectionChanged += (_, _) =>
        {
            if (!_applyingProfile) MarkCustom();
            UpdateEstimate();
        };
        _bitrate.PropertyChanged += (_, args) =>
        {
            if (args.Property != TextBox.TextProperty) return;
            if (!_settingBitrate && !_applyingProfile) MarkCustom();
            UpdateEstimate();
        };
        Opened += async (_, _) => await DiscoverEncodersAsync();
        Closing += (_, e) =>
        {
            if (!_busy) return;
            // The dialog stays open until FFmpeg exits and the temporary MP4
            // has been cleaned up; the window's close button also cancels.
            e.Cancel = true;
            _cancelButton.IsEnabled = false;
            _cancelButton.Content = "Canceling…";
            _renderCancellation?.Cancel();
        };
        ApplyProfile(ExportProfiles.BuiltIn[1]);
        // A non-16:9 sequence (vertical, square, 4:3...) defaults to its own
        // canvas rather than a letterboxed 1080p frame.
        var chosen = Resolutions[Math.Clamp(_resolution.SelectedIndex, 0, Resolutions.Count - 1)];
        if (Math.Abs(chosen.Width / (double)chosen.Height - canvas.AspectRatio) > .001)
            _resolution.SelectedIndex = Resolutions.ToList().FindIndex(r =>
                r.Width == canvas.Width && r.Height == canvas.Height);
        UpdateColourOutputHint();
    }

    private static Control Field(string title, Control control)
    {
        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(new TextBlock
        {
            Text = title, Foreground = Brush.Parse("#CFD8E8"),
            FontSize = 12, FontWeight = FontWeight.SemiBold
        });
        stack.Children.Add(control);
        return stack;
    }

    private void ApplyProfile(ExportProfile profile)
    {
        _applyingProfile = true;
        try
        {
            _resolution.SelectedIndex = Resolutions.ToList().FindIndex(r =>
                r.Width == profile.Width && r.Height == profile.Height);
            _codec.SelectedIndex = _outputColour.SelectedIndex > 0
                ? (int)ExportVideoCodec.Hevc : (int)profile.Codec;
            _quality.SelectedIndex = 1;
            _audioBitrate.SelectedIndex = Array.IndexOf(AudioBitrates,
                profile.AudioBitrateKbps);
            SetBitrate(profile.VideoBitrateKbps);
            _profileDescription.Text = profile.Description;
        }
        finally { _applyingProfile = false; }
        UpdateEstimate();
        UpdateEncoderAvailability();
    }

    private void MarkCustom()
    {
        if (_applyingProfile || _profile.SelectedIndex == ExportProfiles.BuiltIn.Count)
            return;
        _applyingProfile = true;
        try
        {
            _profile.SelectedIndex = ExportProfiles.BuiltIn.Count;
            _profileDescription.Text =
                "Custom output. Resolution, codec, bitrate and audio can be adjusted.";
        }
        finally { _applyingProfile = false; }
    }

    private void SetBitrate(int kbps)
    {
        _settingBitrate = true;
        try
        {
            _bitrate.Text = (kbps / 1000d).ToString("0.###",
                CultureInfo.CurrentCulture);
        }
        finally { _settingBitrate = false; }
    }

    private void UpdateRecommendedBitrate()
    {
        var resolution = Resolutions[Math.Clamp(_resolution.SelectedIndex, 0,
            Resolutions.Count - 1)];
        var quality = Math.Clamp(_quality.SelectedIndex, 0, QualityNames.Length - 1);
        SetBitrate(TimelineRenderService.RecommendedBitrateKbps(
            resolution.Width, resolution.Height, quality));
        UpdateEstimate();
    }

    private ExportEncoderMode EncodingMode() =>
        (ExportEncoderMode)Math.Clamp(_mode.SelectedIndex, 0, Modes.Length - 1);

    private ExportVideoCodec OutputCodec() =>
        (ExportVideoCodec)Math.Clamp(_codec.SelectedIndex, 0, 2);

    private VideoColourSpace OutputColour() =>
        (VideoColourSpace)Math.Clamp(_outputColour.SelectedIndex, 0, 2);

    private void UpdateColourOutputHint()
    {
        var profile = OutputColour();
        _outputColourHint.Text = profile == VideoColourSpace.Rec709
            ? "Rec.709 SDR 8-bit. HDR projects are tone-mapped " +
              "the same way as the SDR monitor."
            : "10-bit HEVC, Rec.2020 primaries and " +
              (profile == VideoColourSpace.Rec2020Pq ? "PQ / HDR10" : "HLG") +
              " transfer. HDR-capable display required. HDR10 metadata " +
              "values are declared in the Colour workspace; legacy grading " +
              "filters may reduce precision internally.";
    }

    private int AudioBitrateKbps() =>
        AudioBitrates[Math.Clamp(_audioBitrate.SelectedIndex, 0, AudioBitrates.Length - 1)];

    private void UpdateEncoderAvailability(bool showHint = true)
    {
        if (_busy || _finished) return;
        var mode = EncodingMode();
        var selected = _encoder.SelectedItem as ExportEncoder;
        var resolution = Resolutions[Math.Clamp(_resolution.SelectedIndex, 0, Resolutions.Count - 1)];
        var test = new ExportSettings("check.mp4",
            selected?.Name ?? "auto", resolution.Width, resolution.Height, 8000,
            Codec: OutputCodec(), Mode: mode,
            OutputColour: OutputColour());
        var candidates = ExportProfiles.Candidates(test, _availableEncoders);
        // The isolated native encoder has its own pinned shared runtime.
        // CLI enumeration is not proof of native availability or absence.
        var nativeCandidate = NativeGpuExportService.ShouldTry(_sequence, test, background: false);
        _startButton.IsEnabled = candidates.Count > 0 || nativeCandidate;
        _encoder.IsEnabled = mode == ExportEncoderMode.Manual &&
            _availableEncoders.Count > 0;
        if (!showHint) return;
        if (candidates.Count == 0 && nativeCandidate)
            _progressText.Text = "Native GPU export will be attempted. No matching CLI fallback was detected.";
        else if (_availableEncoders.Count > 0 && candidates.Count == 0)
            _progressText.Text = "No matching FFmpeg encoder found. Change codec or mode.";
        else if (_availableEncoders.Count > 0)
            _progressText.Text = mode switch
            {
                ExportEncoderMode.Automatic =>
                    "Automatic: test GPU encoders first, then use software if needed.",
                ExportEncoderMode.HardwareOnly =>
                    "GPU only: an available graphics driver is required.",
                ExportEncoderMode.SoftwareOnly =>
                    "CPU encoding with no GPU dependency.",
                _ => "Specific encoder: driver/device support is tested at export."
            };
    }

    private void UpdateEstimate()
    {
        var bitrate = ParseBitrate();
        if (bitrate is null)
        {
            _estimateText.Text = "Enter a video bitrate from 0.5 to 120 Mbps.";
            return;
        }
        var audioKbps = TimelineRenderService.HasAudio(_sequence) ?
            AudioBitrateKbps() : 0;
        var estimatedMB = (bitrate.Value + audioKbps) *
            _sequence.DurationSeconds / (8d * 1024);
        var resolution = Resolutions[Math.Clamp(_resolution.SelectedIndex, 0,
            Resolutions.Count - 1)];
        _estimateText.Text = $"Estimated file size: ~{estimatedMB:0} MB " +
            $"• {resolution.Width}×{resolution.Height} • {_sequence.FrameRate.Label}" +
            (OutputColour() == VideoColourSpace.Rec709
                ? " • SDR 8-bit" : " • HDR 10-bit") +
            (audioKbps > 0 ? $" • {audioKbps} kbps AAC" : " • no audio") +
            ". Actual size depends on content.";
    }

    private int? ParseBitrate()
    {
        if (!double.TryParse(_bitrate.Text, NumberStyles.Float,
                CultureInfo.CurrentCulture, out var value) ||
            !double.IsFinite(value) || value is < 0.5 or > 120)
            return null;
        return (int)Math.Round(value * 1000);
    }

    private async Task DiscoverEncodersAsync()
    {
        try
        {
            var available = await TimelineRenderService.DetectEncodersAsync();
            if (_finished) return;
            _availableEncoders = available;
            _encoder.ItemsSource = available;
            if (available.Count == 0)
            {
                _progressText.Text = "FFmpeg has no compatible MP4 video encoder. " +
                                     "Check the bundled FFmpeg build.";
                UpdateEncoderAvailability();
                return;
            }

            var preferred = new[] { "libx264", "libopenh264", "mpeg4", "h264_mf" };
            var selection = preferred.Select(name =>
                    available.FirstOrDefault(e => e.Name == name))
                .FirstOrDefault(e => e is not null) ?? available[0];
            _encoder.SelectedItem = selection;
            UpdateEncoderAvailability();
        }
        catch (Exception ex)
        {
            _progressText.Text = $"Unable to detect video encoders: {ex.Message}";
            UpdateEncoderAvailability();
        }
    }

    private async void Start_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy || _finished) return;
        var mode = EncodingMode();
        var encoder = _encoder.SelectedItem as ExportEncoder;
        if (mode == ExportEncoderMode.Manual && encoder is null)
        {
            _progressText.Text = "Choose a specific FFmpeg encoder.";
            return;
        }
        var bitrate = ParseBitrate();
        if (bitrate is null)
        {
            _progressText.Text = "Video bitrate must be between 0.5 and 120 Mbps.";
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export timeline as MP4",
            DefaultExtension = "mp4",
            SuggestedFileName = SafeName(_projectName) + ".mp4",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("MP4 video") { Patterns = new[] { "*.mp4" } }
            },
            ShowOverwritePrompt = true
        });
        var destination = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(destination)) return;
        if (!destination.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
            destination += ".mp4";

        var resolution = Resolutions[Math.Clamp(_resolution.SelectedIndex, 0,
            Resolutions.Count - 1)];
        var settings = new ExportSettings(destination,
            mode == ExportEncoderMode.Manual ? encoder!.Name : "auto",
            resolution.Width, resolution.Height, bitrate.Value,
            AudioBitrateKbps(), OutputCodec(), mode,
            OutputColour: OutputColour(), AudioLayout: _audioLayout.SelectedIndex == 1
                ? AudioDeliveryLayout.Surround51 : AudioDeliveryLayout.Stereo);

        try
        {
            TimelineRenderService.ValidateSettings(_sequence, settings);
            _busy = true;
            _progressBar.IsVisible = true;
            _startButton.IsEnabled = false;
            _encoder.IsEnabled = false;
            _profile.IsEnabled = false;
            _codec.IsEnabled = false;
            _outputColour.IsEnabled = false;
            _mode.IsEnabled = false;
            _audioBitrate.IsEnabled = false;
            _audioLayout.IsEnabled = false;
            _resolution.IsEnabled = false;
            _quality.IsEnabled = false;
            _bitrate.IsEnabled = false;
            _cancelButton.Content = "Cancel render / quality check";
            _postExportQc.IsEnabled = false;
            _progressText.Text = "Preparing timeline export…";

            _renderCancellation = new CancellationTokenSource();
            var progress = new Progress<RenderProgress>(status =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_busy) return;
                    _progressBar.Value = status.Fraction * 100;
                    _progressText.Text = $"{status.Fraction:P0} — {status.Detail}";
                });
            });
            var result = await TimelineRenderService.RenderAsync(
                _sequence, settings, progress, _renderCancellation.Token);
            ExportedPath = destination;
            _progressBar.Value = 100;
            var detail = result.UsedGpu ? "GPU encoding" :
                result.CompatibilityCodec ? "MPEG-4 compatibility encoding" :
                "software/system encoding";
            detail += result.UsedNativeGpuCompositing
                ? ", native D3D11/HLSL GPU compositing"
                : result.UsedGpuCompositing
                    ? ", CUDA GPU layer compositing" : ", CPU layer compositing";
            _progressText.Text = $"Export complete: {destination} " +
                $"({result.Encoder}, {detail}" +
                (result.FellBack ? ", fallback used" : "") + ").";
            _finished = true;
            if (_postExportQc.IsChecked == true)
            {
                try
                {
                    _progressText.Text += "\nRunning independent export quality check…";
                    var qc = await ExportQualityControlService.AnalyseAsync(
                        destination, new ExportQcOptions(), _sequence.DurationSeconds,
                        settings.Width, settings.Height, _sequence.FramesPerSecond,
                        TimelineRenderService.HasAudio(_sequence),false,null,
                        _renderCancellation.Token);
                    var reportFile = await ExportQualityControlService.SaveReportAsync(
                        qc, _renderCancellation.Token);
                    _progressText.Text += "\nQC: " + qc.Summary +
                        "\nReport: " + reportFile +
                        (qc.Issues.Count>0?"\nFirst finding: "+qc.Issues[0].Message:"");
                }
                catch (OperationCanceledException)
                {
                    _progressText.Text += "\nQC canceled; finished export was retained.";
                }
                catch (Exception ex)
                {
                    _progressText.Text += "\nQC failed: " + ex.Message +
                        "\nExported video was retained.";
                }
            }
        }
        catch (OperationCanceledException)
        {
            _progressText.Text = "Render canceled. No existing export was replaced.";
        }
        catch (Exception ex)
        {
            _progressText.Text = $"Render failed: {ex.Message}";
        }
        finally
        {
            _busy = false;
            _renderCancellation?.Dispose();
            _renderCancellation = null;
            _cancelButton.Content = "Close";
            _cancelButton.IsEnabled = true;
            _postExportQc.IsEnabled = !_finished;
            if (!_finished)
            {
                _profile.IsEnabled = true;
                _codec.IsEnabled = EncodingMode() != ExportEncoderMode.Manual &&
                    OutputColour() == VideoColourSpace.Rec709;
                _outputColour.IsEnabled = true;
                _mode.IsEnabled = true;
                _audioBitrate.IsEnabled = true;
                _audioLayout.IsEnabled = true;
                _resolution.IsEnabled = true;
                _quality.IsEnabled = true;
                _bitrate.IsEnabled = true;
                UpdateEncoderAvailability(showHint: false);
            }
        }
    }

    private void Cancel_Click(object? sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            _cancelButton.IsEnabled = false;
            _cancelButton.Content = "Canceling…";
            _renderCancellation?.Cancel();
            return;
        }
        Close();
    }

    private static string SafeName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var text = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(text) ? "CrypticVideo-export" : text;
    }
}
