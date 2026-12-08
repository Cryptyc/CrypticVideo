using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Modeless, sequence-aware subtitle workspace. Caption content lives
/// in normal title clips, so edits use the existing project and render engine.</summary>
public partial class MainWindow
{
    private Window? _captionWindow;
    private ListBox? _captionList;
    private TextBox? _captionText, _captionStart, _captionEnd;
    private ComboBox? _captionStyle;
    private TextBlock? _captionStatus;
    private CancellationTokenSource? _captionTranscription;
    private string[] _captionListIds = Array.Empty<string>();
    private bool _captionSyncing;
    private bool _captionBulkEditing;

    private void Captions_Click(object? sender, RoutedEventArgs e)
    {
        if (_captionWindow is not null)
        {
            _captionWindow.Activate();
            return;
        }
        var window = new Window
        {
            Title = "Captions & Transcription — CrypticVideo",
            Width = 800, Height = 780, MinWidth = 600, MinHeight = 510,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#171B24")
        };
        _captionWindow = window;
        var content = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        content.Children.Add(new TextBlock
        {
            Text = "SUBTITLES & CAPTIONS", FontWeight = FontWeight.Bold,
            FontSize = 20, Foreground = Brush.Parse("#E5F0FF")
        });
        content.Children.Add(new TextBlock
        {
            Text = "Captions are editable clips on a dedicated CC video track. " +
                "Import/export SRT, WebVTT or ASS, refine word timings and styles, or transcribe " +
                "a selected audio/video clip with local whisper.cpp.",
            Foreground = Brush.Parse("#BACAE2"),
            TextWrapping = TextWrapping.Wrap
        });

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        void Action(string label, Action handler)
        {
            var button = new Button { Content = label };
            button.Click += (_, _) => handler();
            controls.Children.Add(button);
        }
        Action("+ Add caption", AddCaption);
        Action("Delete", DeleteCaption);
        Action("Preview", PreviewCaption);
        var importButton = new Button { Content = "Import SRT / VTT / ASS…" };
        importButton.Click += async (_, _) => await ImportCaptionsAsync();
        controls.Children.Add(importButton);
        var exportButton = new Button { Content = "Export SRT / VTT / ASS…" };
        exportButton.Click += async (_, _) => await ExportCaptionsAsync();
        controls.Children.Add(exportButton);
        content.Children.Add(controls);

        _captionList = new ListBox { MinHeight = 200, Height = 265 };
        _captionList.SelectionChanged += (_, _) => PopulateCaptionFields();
        content.Children.Add(_captionList);

        var timeRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            ColumnSpacing = 12
        };
        _captionStart = new TextBox { Text = "00:00:00.000" };
        _captionEnd = new TextBox { Text = "00:00:02.500" };
        _captionStyle = new ComboBox
        {
            ItemsSource = new[] { "Classic", "High contrast", "Neon", "Documentary", "Social", "Broadcast" },
            SelectedIndex = 0
        };
        void Field(string label, Control editor, int index)
        {
            var group = new StackPanel { Spacing = 4 };
            group.Children.Add(new TextBlock
            {
                Text = label, FontSize = 11,
                Foreground = Brush.Parse("#CADAF0")
            });
            group.Children.Add(editor);
            Grid.SetColumn(group, index);
            timeRow.Children.Add(group);
        }
        Field("Start (hh:mm:ss.fff)", _captionStart, 0);
        Field("End (hh:mm:ss.fff)", _captionEnd, 1);
        Field("Caption style", _captionStyle, 2);
        content.Children.Add(timeRow);
        _captionText = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 80, MaxHeight = 155,
            Watermark = "Caption text (up to 800 characters)"
        };
        content.Children.Add(_captionText);
        var applyButton = new Button
        {
            Content = "Apply caption changes",
            HorizontalAlignment = HorizontalAlignment.Right
        };
        applyButton.Click += (_, _) => ApplyCaptionChanges();
        content.Children.Add(applyButton);
        content.Children.Add(BuildAdvancedCaptionTools());

        content.Children.Add(new TextBlock
        {
            Text = "OFFLINE SPEECH TRANSCRIPTION",
            FontSize = 12, FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#DAE8FD")
        });
        content.Children.Add(new TextBlock
        {
            Text = "Select an audio/video clip on the timeline, then choose a " +
                "whisper.cpp whisper-cli.exe and a compatible GGML model. " +
                "FFmpeg extracts that clip's audio. Transcription runs locally; " +
                "nothing is uploaded.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#AABDD6")
        });
        var transcribeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        var transcribeButton = new Button { Content = "Transcribe selected clip…" };
        transcribeButton.Click += async (_, _) => await TranscribeSelectedClipAsync();
        transcribeRow.Children.Add(transcribeButton);
        var cancel = new Button { Content = "Cancel transcription" };
        cancel.Click += (_, _) => _captionTranscription?.Cancel();
        transcribeRow.Children.Add(cancel);
        content.Children.Add(transcribeRow);
        _captionStatus = new TextBlock
        {
            Text = "Ready. Select a caption to edit or import an SRT file.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B0D8F5"), FontSize = 11
        };
        content.Children.Add(_captionStatus);

        window.Content = new ScrollViewer { Content = content };
        window.Closed += (_, _) =>
        {
            CloseAdvancedCaptionTools();
            _captionTranscription?.Cancel();
            _captionWindow = null;
            _captionList = null;
            _captionText = null;
            _captionStart = null;
            _captionEnd = null;
            _captionStyle = null;
            _captionStatus = null;
            _captionListIds = Array.Empty<string>();
        };
        RefreshCaptionWorkspace();
        window.Show(this);
    }

    private TimelineClip? SelectedCaption()
    {
        var i = _captionList?.SelectedIndex ?? -1;
        if (i < 0 || i >= _captionListIds.Length) return null;
        return _project.Clips.FirstOrDefault(c =>
            c.Id == _captionListIds[i] && CaptionService.IsCaption(c));
    }

    private void CaptionMessage(string message)
    {
        if (_captionStatus is not null) _captionStatus.Text = message;
        SetStatus(message);
    }

    private void RefreshCaptionWorkspace(string? selectId = null)
    {
        if (_captionList is null || _captionBulkEditing || _captionSyncing) return;
        _captionSyncing = true;
        try
        {
            var previously = selectId ?? SelectedCaption()?.Id;
            var clips = CaptionService.Captions(_project.ActiveSequence);
            _captionListIds = clips.Select(c => c.Id).ToArray();
            _captionList.ItemsSource = clips.Select((c, i) =>
                $"{i + 1:000}  {CaptionTime(c.Start)} → " +
                $"{CaptionTime(c.Start + c.Duration)}    " +
                c.Title!.Text.Replace("\r", "").Replace("\n", " / "))
                .ToArray();
            var index = Array.IndexOf(_captionListIds, previously);
            _captionList.SelectedIndex = index;
            if (index < 0)
            {
                if (_captionText is not null) _captionText.Text = "";
            }
        }
        finally { _captionSyncing = false; }
        PopulateCaptionFields();
    }

    private static string CaptionTime(double seconds) =>
        TimeSpan.FromMilliseconds(Math.Round(seconds * 1000))
            .ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    private static bool TryCaptionTime(string? source, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(source)) return false;
        if (TimeSpan.TryParse(source.Trim().Replace(',', '.'),
                CultureInfo.InvariantCulture, out var parsed))
        {
            seconds = parsed.TotalSeconds;
            return double.IsFinite(seconds) && seconds >= 0;
        }
        return double.TryParse(source, NumberStyles.Float,
                CultureInfo.InvariantCulture, out seconds) &&
            double.IsFinite(seconds) && seconds >= 0;
    }

    private void PopulateCaptionFields()
    {
        if (_captionSyncing) return;
        var caption = SelectedCaption();
        if (caption?.Title is not { } graphic) return;
        _captionSyncing = true;
        try
        {
            if (_captionStart is not null)
                _captionStart.Text = CaptionTime(caption.Start);
            if (_captionEnd is not null)
                _captionEnd.Text = CaptionTime(caption.Start + caption.Duration);
            if (_captionText is not null) _captionText.Text = graphic.Text;
        }
        finally { _captionSyncing = false; }
        SyncAdvancedCaptionTools();
    }

    private void MutateCaptions(Action action)
    {
        CommitEdit();
        BeginEdit();
        _captionBulkEditing = true;
        try { action(); }
        finally
        {
            _captionBulkEditing = false;
            CommitEdit();
            RebuildTrackDependentPanels();
            Timeline.Refresh();
            _stillCache.Clear();
            MarkDirty();
            QueueStillPreview();
            RefreshCaptionWorkspace();
        }
    }

    private void AddCaption()
    {
        try
        {
            var start = _project.PlayheadSeconds;
            var caption = new CaptionCue(start, start + 2.5, "New caption");
            string? created = null;
            MutateCaptions(() =>
            {
                created = CaptionService.Import(_project, new[] { caption },
                    style: CaptionService.CaptionStyle.Classic)[0].Id;
            });
            RefreshCaptionWorkspace(created);
            CaptionMessage("Caption added. Select it to edit the text or timing.");
        }
        catch (Exception ex) { CaptionMessage("Could not add caption: " + ex.Message); }
    }

    private void ApplyCaptionChanges()
    {
        var clip = SelectedCaption();
        if (clip is null || clip.Title is null)
        {
            CaptionMessage("Select a caption first.");
            return;
        }
        if (_project.LockedTracks[clip.TrackIndex])
        {
            CaptionMessage("Unlock the caption track before editing.");
            return;
        }
        if (!TryCaptionTime(_captionStart?.Text, out var start) ||
            !TryCaptionTime(_captionEnd?.Text, out var end) ||
            end <= start || end > 24 * 3600)
        {
            CaptionMessage("Enter valid start/end times with end after start.");
            return;
        }
        var words = (_captionText?.Text ?? "").Trim();
        if (words.Length is < 1 or > 800)
        {
            CaptionMessage("Caption text must be 1–800 characters.");
            return;
        }
        var fps = _project.FrameRate;
        start = Math.Round(start * fps) / fps;
        end = Math.Max(start + 1d / fps, Math.Round(end * fps) / fps);
        var style = (CaptionService.CaptionStyle)
            Math.Clamp(_captionStyle?.SelectedIndex ?? 0, 0, 5);
        var id = clip.Id;
        MutateCaptions(() =>
        {
            CaptionAdvancedService.SetCaptionBounds(_project, clip,
                start, end, snap: false);
            if (!System.Text.RegularExpressions.Regex.Matches(
                    clip.Title!.Text, @"\S+").Select(m => m.Value)
                .SequenceEqual(System.Text.RegularExpressions.Regex.Matches(
                    words, @"\S+").Select(m => m.Value), StringComparer.Ordinal))
                clip.CaptionWords.Clear();
            clip.Title = clip.CaptionPreset == (int)style
                ? clip.Title with { Text = words,
                    HighlightWordIndex = clip.Title.HighlightWordIndex >= 0 &&
                        clip.CaptionWords.Count == 0 ? -1 :
                        clip.Title.HighlightWordIndex }
                : CaptionService.ApplyStyle(clip.Title with
                    { Text = words, HighlightWordIndex = -1 }, style);
            clip.CaptionPreset = (int)style;
        });
        RefreshCaptionWorkspace(id);
        CaptionMessage("Caption text, timing and style updated.");
    }

    private void DeleteCaption()
    {
        var clip = SelectedCaption();
        if (clip is null) return;
        if (_project.LockedTracks[clip.TrackIndex])
        {
            CaptionMessage("Unlock the caption track before deleting.");
            return;
        }
        MutateCaptions(() => _project.Clips.Remove(clip));
        CaptionMessage("Caption removed.");
    }

    private void PreviewCaption()
    {
        var caption = SelectedCaption();
        if (caption is null) return;
        Timeline.SelectClips(new[] { caption.Id }, caption.Id);
        SeekTo(caption.Start + Math.Min(.15, caption.Duration * .5));
    }

    private async Task ImportCaptionsAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import subtitle file (.srt, .vtt, .ass, .ssa)",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Subtitle files")
                    {
                        Patterns = new[] { "*.srt", "*.vtt", "*.ass", "*.ssa" }
                    }
                }
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (path is null) return;
            if (new FileInfo(path).Length > 10 * 1024 * 1024)
                throw new InvalidDataException("Subtitle file exceeds 10 MiB.");
            var format = CaptionFormatService.FromPath(path);
            var cues = CaptionFormatService.Parse(await File.ReadAllTextAsync(path), format);
            var style = (CaptionService.CaptionStyle)
                Math.Clamp(_captionStyle?.SelectedIndex ?? 0, 0, 5);
            MutateCaptions(() => CaptionService.Import(_project, cues, style: style));
            CaptionMessage($"Imported {cues.Count} {format} subtitles into the caption track.");
        }
        catch (Exception ex) { CaptionMessage("Subtitle import failed: " + ex.Message); }
    }

    private async Task ExportCaptionsAsync()
    {
        try
        {
            var cues = CaptionService.LogicalCues(_project.ActiveSequence);
            if (cues.Count == 0)
            {
                CaptionMessage("No captions to export.");
                return;
            }
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export subtitle file (.srt, .vtt or .ass)",
                DefaultExtension = "srt",
                SuggestedFileName = _project.ActiveSequence.Name + ".srt",
                FileTypeChoices = new[]
                {
                    new FilePickerFileType("SubRip (.srt)")
                    {
                        Patterns = new[] { "*.srt" }
                    },
                    new FilePickerFileType("WebVTT (.vtt)")
                    {
                        Patterns = new[] { "*.vtt" }
                    },
                    new FilePickerFileType("Advanced SubStation Alpha (.ass)")
                    {
                        Patterns = new[] { "*.ass", "*.ssa" }
                    }
                },
                ShowOverwritePrompt = true
            });
            var path = file?.TryGetLocalPath();
            if (path is null) return;
            if (Path.GetExtension(path).Length == 0) path += ".srt";
            var format = CaptionFormatService.FromPath(path);
            var output = CaptionFormatService.Write(cues, format);
            // Replacing an existing subtitle file must never leave it half-written.
            await AtomicFile.WriteAllTextAsync(path, output, encoding: System.Text.Encoding.UTF8);
            CaptionMessage($"Exported {cues.Count} {format} subtitles to {path}.");
        }
        catch (Exception ex) { CaptionMessage("Subtitle export failed: " + ex.Message); }
    }

    private async Task TranscribeSelectedClipAsync()
    {
        if (_captionTranscription is not null)
        {
            CaptionMessage("A transcription is already running.");
            return;
        }
        var clip = _project.Clips.FirstOrDefault(c =>
            c.Id == Timeline.SelectedClipId);
        var media = clip is null ? null :
            _project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        if (clip is null || media is null || !media.HasAudio)
        {
            CaptionMessage("Select a source audio/video clip containing speech on the timeline.");
            return;
        }
        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var revision = _revision;
        using var cancellation = new CancellationTokenSource();
        _captionTranscription = cancellation;
        void CheckCurrent()
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (_closing || !ReferenceEquals(project, _project) ||
                project.ActiveSequenceId != sequenceId || revision != _revision ||
                !project.Clips.Contains(clip) || !project.Media.Contains(media))
                throw new InvalidOperationException("Project or source changed during transcription. Retry.");
        }
        try
        {
            var exe = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose whisper.cpp whisper-cli.exe",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Executable") { Patterns = new[] { "*.exe" } }
                }
            });
            var executable = exe.FirstOrDefault()?.TryGetLocalPath();
            if (executable is null) return;
            CheckCurrent();
            var model = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a whisper.cpp GGML speech model",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("GGML model") { Patterns = new[] { "*.bin" } }
                }
            });
            var modelPath = model.FirstOrDefault()?.TryGetLocalPath();
            if (modelPath is null) return;
            CheckCurrent();
            var progress = new Progress<string>(message =>
            {
                if (!_closing && ReferenceEquals(_captionTranscription, cancellation) &&
                    ReferenceEquals(project, _project) && !cancellation.IsCancellationRequested)
                    CaptionMessage(message);
            });
            var captions = await LocalTranscriptionService.TranscribeAsync(
                clip, media, executable, modelPath, progress, cancellation.Token);
            CheckCurrent();
            MutateCaptions(() =>
            {
                var imported = CaptionService.Import(_project, captions, offset: clip.Start);
                foreach (var item in imported)
                {
                    try
                    {
                        item.CaptionWords.AddRange(CaptionAdvancedService.EstimateWords(
                            item.Title!.Text, item.Duration, _project.FrameRate));
                    }
                    catch (InvalidOperationException) { /* More words than frames in this cue. */ }
                }
            });
            CaptionMessage($"Transcription complete: {captions.Count} editable captions. " +
                "Word boundaries are estimated from cue timings; refine them against audio.");
        }
        catch (OperationCanceledException)
        {
            CaptionMessage("Transcription canceled; no captions were imported.");
        }
        catch (Exception ex)
        {
            CaptionMessage("Transcription failed: " + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_captionTranscription, cancellation)) _captionTranscription = null;
        }
    }
}
