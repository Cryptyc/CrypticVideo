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

public partial class MainWindow
{
    private Window? _professionalTranscriptWindow;
    private CancellationTokenSource? _professionalTranscriptCancellation;

    private void ProfessionalTranscript_Click(object? sender, RoutedEventArgs e)
    {
        if (_professionalTranscriptWindow is not null) { _professionalTranscriptWindow.Activate(); return; }
        var origin = _project;
        var window = new Window { Title = "Professional transcript editing", Width = 1050,
            Height = 800, MinWidth = 720, MinHeight = 520,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        _professionalTranscriptWindow = window;
        var root = new DockPanel { Margin = new Thickness(16), LastChildFill = true };
        var toolbar = new StackPanel { Spacing = 8 };
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var active = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.Bold };
        var sources = new ComboBox { MinWidth = 280 };
        var sourceButtons = new WrapPanel();
        var import = new Button { Content = "Import source SRT…" };
        var importJson = new Button { Content = "Import timed JSON…" };
        var transcribe = new Button { Content = "Transcribe full source…" };
        var cancel = new Button { Content = "Cancel analysis", IsEnabled = false };
        foreach (var control in new Control[] { sources, import, importJson, transcribe, cancel }) sourceButtons.Children.Add(control);
        toolbar.Children.Add(sourceButtons);
        toolbar.Children.Add(new TextBlock { Text = "Source timestamps start at zero. Single-word cues are timed; multi-word SRT cues have estimated word boundaries. Estimated or clipped words cannot drive cuts. Ripple removes time from ALL tracks, including overlays and music.", TextWrapping = TextWrapping.Wrap });
        var words = new CheckBox { Content = "Word view" };
        var query = new TextBox { Watermark = "Search transcript" };
        var list = new ListBox { SelectionMode = SelectionMode.Multiple };
        var commands = new WrapPanel();
        var refresh = new Button { Content = "Refresh sequence" };
        var seek = new Button { Content = "Seek to selection" };
        var fillers = new Button { Content = "Select timed fillers" };
        var ripple = new Button { Content = "Delete selection…" };
        var closeGap = new CheckBox { Content = "Ripple (close gap)", IsChecked = true };
        var silence = new Button { Content = "Review clip silence…" };
        foreach (var c in new Control[] { words, refresh, seek, fillers, closeGap, ripple, silence }) commands.Children.Add(c);
        toolbar.Children.Add(commands);
        toolbar.Children.Add(query);
        var editRow = new WrapPanel();
        var speaker = new TextBox { Watermark = "Speaker label", Width = 160, MaxLength = 128 };
        var correction = new TextBox { Watermark = "Correct passage text", Width = 300, MaxLength = 4096 };
        var saveText = new Button { Content = "Save passage / speaker" };
        foreach (var c in new Control[] { speaker, correction, saveText }) editRow.Children.Add(c);
        toolbar.Children.Add(editRow);
        toolbar.Children.Add(active);
        toolbar.Children.Add(status);
        root.Children.Add(list);
        window.Content = root;
        var rows = Array.Empty<TranscriptEditingService.Row>();
        var wordRows = Array.Empty<TranscriptEditingService.Row>();
        var sequence = "";
        long documentRevision = -1;
        var closed = false;
        var busy = false;
        bool Current() => !closed && ReferenceEquals(origin, _project);
        TranscriptEditingService.Row[] Selected() => list.SelectedItems?.OfType<TranscriptEditingService.Row>().ToArray() ?? Array.Empty<TranscriptEditingService.Row>();
        void Filter()
        {
            var q = query.Text?.Trim() ?? "";
            list.ItemsSource = rows.Where(r => q.Length == 0 ||
                r.Text.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Speaker.Contains(q, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        void Refresh()
        {
            if (!Current()) { window.Close(); return; }
            sequence = origin.ActiveSequenceId;
            documentRevision = _documentRevision;
            var previous = sources.SelectedItem as MediaAsset;
            var available = origin.Media.Where(m => m.HasAudio && !m.IsMissing).ToArray();
            sources.ItemsSource = available;
            sources.SelectedItem = available.Contains(previous) ? previous : available.FirstOrDefault();
            rows = TranscriptEditingService.Rows(origin, words.IsChecked == true);
            wordRows = words.IsChecked == true ? rows : TranscriptEditingService.Rows(origin, true);
            Filter();
            status.Text = $"{rows.Length} transcript rows in active sequence. Select rows to seek or edit.";
        }
        bool SelectionCurrent(TranscriptEditingService.Row[] selected) => Current() &&
            origin.ActiveSequenceId == sequence && selected.Length > 0 &&
            selected.All(r => TranscriptEditingService.Current(origin, r));

        async Task<string?> Pick(string title, string pattern)
        {
            var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title, AllowMultiple = false,
                FileTypeFilter = new[] { new FilePickerFileType(title) { Patterns = new[] { pattern } } }
            });
            return picked.FirstOrDefault()?.TryGetLocalPath();
        }
        async Task Analyze(Func<CancellationToken, Task> action)
        {
            if (busy || !Current()) return;
            busy = true;
            import.IsEnabled = importJson.IsEnabled = transcribe.IsEnabled = silence.IsEnabled = ripple.IsEnabled = saveText.IsEnabled = false;
            cancel.IsEnabled = true;
            using var cts = new CancellationTokenSource();
            _professionalTranscriptCancellation = cts;
            try { await action(cts.Token); }
            catch (OperationCanceledException) { if (Current()) status.Text = "Analysis cancelled."; }
            catch (Exception ex) { if (Current()) status.Text = ex.Message; }
            finally
            {
                _professionalTranscriptCancellation = null;
                busy = false;
                import.IsEnabled = importJson.IsEnabled = transcribe.IsEnabled = silence.IsEnabled = ripple.IsEnabled = saveText.IsEnabled = true;
                cancel.IsEnabled = false;
            }
        }
        void Publish(MediaAsset media, SourceMediaSettings before, MediaSourceFileStamp stamp, SourceTranscript transcript)
        {
            if (!Current() || !origin.Media.Contains(media) || !ReferenceEquals(before, media.SourceSettings) ||
                !stamp.Matches(media.FilePath)) throw new InvalidOperationException("Source or project changed during analysis.");
            CommitSourceSettings(media, before with { Transcript = transcript }, "Source transcript");
            Refresh();
        }
        import.Click += async (_, _) => await Analyze(async token =>
        {
            if (sources.SelectedItem is not MediaAsset media) return;
            var before = media.SourceSettings;
            var stamp = MediaSourceFileStamp.Capture(media.FilePath);
            var path = await Pick("Source-relative SubRip transcript", "*.srt");
            if (path is null) return;
            if (new FileInfo(path).Length > 8 * 1024 * 1024) throw new InvalidDataException("SRT exceeds 8 MiB.");
            var cues = CaptionService.ParseSrt(await File.ReadAllTextAsync(path, token));
            token.ThrowIfCancellationRequested();
            if (cues.Count == 0) throw new InvalidDataException("No timed cues found.");
            Publish(media, before, stamp, TranscriptEditingService.Import(media, cues));
        });
        importJson.Click += async (_, _) => await Analyze(async token =>
        {
            if (sources.SelectedItem is not MediaAsset media) return;
            var before = media.SourceSettings;
            var stamp = MediaSourceFileStamp.Capture(media.FilePath);
            var path = await Pick("Timed Whisper / WhisperX JSON", "*.json");
            if (path is null) return;
            if (new FileInfo(path).Length > 32 * 1024 * 1024) throw new InvalidDataException("JSON exceeds 32 MiB.");
            var json = await File.ReadAllTextAsync(path, token);
            var transcript = await Task.Run(() => TranscriptEditingService.ImportJson(media, json), token);
            token.ThrowIfCancellationRequested();
            Publish(media, before, stamp, transcript);
        });
        transcribe.Click += async (_, _) => await Analyze(async token =>
        {
            if (sources.SelectedItem is not MediaAsset media) return;
            var before = media.SourceSettings;
            var stamp = MediaSourceFileStamp.Capture(media.FilePath);
            var exe = await Pick("whisper-cli executable", "*.exe");
            if (exe is null) return;
            var model = await Pick("Whisper GGML model", "*.bin");
            if (model is null) return;
            token.ThrowIfCancellationRequested();
            var clip = new TimelineClip { MediaId = media.Id, Duration = media.DurationSeconds, IsAudio = true };
            var cues = await LocalTranscriptionService.TranscribeAsync(clip, media, exe, model,
                new Progress<string>(s => { if (Current()) status.Text = s; }), token, wordCues: true);
            token.ThrowIfCancellationRequested();
            if (cues.Count == 0) throw new InvalidDataException("No speech recognized.");
            Publish(media, before, stamp, TranscriptEditingService.Import(media, cues, joinWordCues: true));
        });
        cancel.Click += (_, _) => _professionalTranscriptCancellation?.Cancel();
        refresh.Click += (_, _) => Refresh();
        words.IsCheckedChanged += (_, _) => Refresh();
        query.TextChanged += (_, _) => Filter();
        list.SelectionChanged += (_, _) =>
        {
            if (Selected().FirstOrDefault() is not { } r) return;
            var p = r.Transcript.Passages[r.Passage];
            speaker.Text = p.Speaker;
            correction.Text = p.Text;
        };
        seek.Click += (_, _) =>
        {
            var selected = Selected();
            if (SelectionCurrent(selected)) SeekTo(selected.Min(r => r.Start));
            else status.Text = "Selection changed; refresh sequence.";
        };
        fillers.Click += (_, _) =>
        {
            words.IsChecked = true;
            query.Text = "";
            Refresh();
            list.SelectedItems?.Clear();
            foreach (var r in rows.Where(r => !r.Estimated && TranscriptEditingService.Filler(r)).Take(500))
                list.SelectedItems?.Add(r);
            status.Text = "Review the selected timed fillers before applying any edit.";
        };
        saveText.Click += (_, _) =>
        {
            try
            {
                var selected = Selected();
                if (!SelectionCurrent(selected) || selected.Select(r => (r.MediaId, r.Passage)).Distinct().Count() != 1)
                    throw new InvalidOperationException("Select one source passage and refresh if needed.");
                var row = selected[0];
                var media = origin.Media.First(m => m.Id == row.MediaId);
                var passages = row.Transcript.Passages.ToArray();
                var p = passages[row.Passage];
                var text = correction.Text?.Trim() ?? "";
                if (text.Length == 0) throw new InvalidOperationException("Passage cannot be empty.");
                // Editing the wording invalidates its previously recognised word boundaries.
                var next = p with { Text = text, Speaker = speaker.Text?.Trim() ?? "" };
                if (text != p.Text)
                {
                    var tokens = System.Text.RegularExpressions.Regex.Matches(text, @"\S+").Select(m => m.Value).ToArray();
                    next = next with { Words = tokens.Select((w, i) => new TranscriptWord(w,
                        p.Start + (p.End - p.Start) * i / tokens.Length,
                        p.Start + (p.End - p.Start) * (i + 1) / tokens.Length, true)).ToArray() };
                }
                passages[row.Passage] = next;
                CommitSourceSettings(media, media.SourceSettings with { Transcript = row.Transcript with { Passages = passages } }, "Correct transcript passage");
                Refresh();
            }
            catch (Exception ex) { status.Text = ex.Message; }
        };
        ripple.Click += async (_, _) =>
        {
            var selected = Selected();
            if (!SelectionCurrent(selected) || selected.Any(r => r.Estimated) || selected.Length > 500)
            { status.Text = "Select 1–500 current, precisely timed rows. Refresh after timeline changes."; return; }
            var doRipple = closeGap.IsChecked == true;
            var verb = doRipple ? "Ripple delete" : "Lift";
            var answer = await AskAsync(verb + " transcript?",
                "Remove the selected time intervals from ALL tracks in the active sequence, including other audio and overlays? " +
                (doRipple ? "Later clips move left. " : "Leave gaps; later clips stay in place. ") +
                "Locked or incompatible linked clips reject the entire edit. Source transcripts and files remain unchanged.",
                verb, "Cancel");
            if (answer != verb || !SelectionCurrent(selected)) return;
            PausePlayback();
            var changed = TryTimelineEdit(() =>
            {
                if (!TranscriptEditingService.Ripple(origin, selected, doRipple)) return false;
                Timeline.ClearSelection();
                origin.PlayheadSeconds = Math.Min(selected.Min(r => r.Start), origin.ActiveSequence.DurationSeconds);
                return true;
            }, out var error);
            if (changed) QueueStillPreview();
            Refresh();
            status.Text = changed ? "Transcript edit applied. Undo restores the timeline." : error ?? "Edit rejected; no edits applied.";
        };
        silence.Click += async (_, _) => await Analyze(async token =>
        {
            var clip = origin.Clips.FirstOrDefault(c => c.Id == Timeline.SelectedClipId);
            var media = clip is null ? null : origin.Media.FirstOrDefault(m => m.Id == clip.MediaId);
            if (clip is null || media is null || !TranscriptEditingService.Eligible(origin, clip))
                throw new InvalidOperationException("Select an ordinary audio clip on the timeline.");
            var start = clip.Start; var length = clip.Duration; var sourceIn = clip.SourceIn;
            var seq = origin.ActiveSequenceId; var fps = origin.FrameRate;
            var stamp = MediaSourceFileStamp.Capture(media.FilePath);
            var frozen = clip.Copy(start, length, sourceIn);
            var voiced = await SmartEditingService.DetectSilenceAsync(frozen, media, -35, .45, .12, fps, token);
            var gaps = TranscriptEditingService.SilenceGaps(voiced, length, .2);
            token.ThrowIfCancellationRequested();
            bool Valid() => Current() && origin.ActiveSequenceId == seq && origin.FrameRate == fps &&
                origin.Clips.Contains(clip) && origin.Media.Contains(media) && stamp.Matches(media.FilePath) &&
                clip.Start == start && clip.Duration == length && clip.SourceIn == sourceIn && TranscriptEditingService.Eligible(origin, clip);
            if (!Valid()) throw new InvalidOperationException("Timeline changed during silence analysis.");
            if (gaps.Count == 0) { status.Text = "No padded silence intervals found."; return; }
            var review = new Window { Title = "Review silence (raw source audio)", Width = 520, Height = 500,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var panel = new DockPanel { Margin = new Thickness(12) };
            var apply = new Button { Content = "Ripple selected silence across all tracks" };
            DockPanel.SetDock(apply, Dock.Bottom); panel.Children.Add(apply);
            var choices = new ListBox { SelectionMode = SelectionMode.Multiple,
                ItemsSource = gaps.Select(g => $"{start + g.Start:0.000}–{start + g.End:0.000}").ToArray() };
            panel.Children.Add(choices); review.Content = panel;
            apply.Click += (_, _) => review.Close(choices.SelectedItems?.Cast<string>().ToArray() ?? Array.Empty<string>());
            var chosen = await review.ShowDialog<string[]?>(window);
            token.ThrowIfCancellationRequested();
            if (chosen is null || chosen.Length == 0 || !Valid()) return;
            var ranges = gaps.Where(g => chosen.Contains($"{start + g.Start:0.000}–{start + g.End:0.000}"))
                .Select(g => (start + g.Start, start + g.End)).ToArray();
            var answer = await AskAsync("Ripple silence?", "Remove selected silence intervals across all tracks? Review other audio and video first.", "Ripple delete", "Cancel");
            if (answer != "Ripple delete" || !Valid()) return;
            PausePlayback();
            var changed = TryTimelineEdit(() => TranscriptEditingService.RippleRanges(origin, ranges), out var error);
            if (changed) QueueStillPreview();
            Refresh();
            status.Text = changed ? "Silence ripple applied." : error ?? "Silence ripple rejected.";
        });
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            if (!Current()) { window.Close(); return; }
            if (origin.ActiveSequenceId != sequence || documentRevision != _documentRevision) Refresh();
            var time = origin.PlayheadSeconds;
            var hit = wordRows.FirstOrDefault(r => r.Start <= time && r.End > time && TranscriptEditingService.Current(origin, r));
            active.Text = hit is null ? $"Playhead {time:0.000}s" :
                $"Playhead {time:0.000}s  •  {hit.Speaker}  •  {hit.Text}" + (hit.Estimated ? " [estimated]" : "");
        };
        window.Closed += (_, _) =>
        {
            closed = true; timer.Stop(); _professionalTranscriptCancellation?.Cancel();
            _professionalTranscriptWindow = null;
        };
        Refresh();
        timer.Start();
        window.Show(this);
    }
}
