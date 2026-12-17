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
    private sealed record TranscriptGapChoice(double Start, double End, string Label)
    {
        public override string ToString() => $"{Start:0.000}–{End:0.000} ({End - Start:0.000}s)  {Label}";
    }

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
        Avalonia.Controls.DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var active = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.Bold };
        var sources = new ComboBox { MinWidth = 280 };
        var sourceButtons = new WrapPanel();
        var import = new Button { Content = "Import source SRT…" };
        var importJson = new Button { Content = "Import timed JSON…" };
        var clearTranscript = new Button { Content = "Clear source transcript…" };
        var transcribe = new Button { Content = "Transcribe full source…" };
        var aligned = new Button { Content = "Aligned speech analysis…" };
        var cancel = new Button { Content = "Cancel analysis", IsEnabled = false };
        foreach (var control in new Control[] { sources, import, importJson, transcribe, aligned, clearTranscript, cancel }) sourceButtons.Children.Add(control);
        toolbar.Children.Add(sourceButtons);
        toolbar.Children.Add(new TextBlock { Text = "Source timestamps start at zero. Single-word cues are timed; multi-word SRT cues have estimated word boundaries. Aligned analysis detects speaker turns and speech activity. Estimated or clipped words cannot drive cuts. Ripple removes time from ALL tracks, including overlays and music.", TextWrapping = TextWrapping.Wrap });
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
        var speechGaps = new Button { Content = "Review sequence speech gaps…" };
        foreach (var c in new Control[] { words, refresh, seek, fillers, closeGap, ripple, silence, speechGaps }) commands.Children.Add(c);
        toolbar.Children.Add(commands);
        toolbar.Children.Add(query);
        var editRow = new WrapPanel();
        var speaker = new TextBox { Watermark = "Speaker label", Width = 160, MaxLength = 128 };
        var correction = new TextBox { Watermark = "Correct passage text", Width = 300, MaxLength = 4096 };
        var saveText = new Button { Content = "Save passage / speaker" };
        var refine = new Button { Content = "Refine word timing / speaker…" };
        foreach (var c in new Control[] { speaker, correction, saveText, refine }) editRow.Children.Add(c);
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
        bool Current() => !closed && !_closing && !_loadingProject && ReferenceEquals(origin, _project);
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
            var available = origin.Media.Where(m => m.HasAudio && (!m.IsMissing || m.SourceSettings.Transcript is not null)).ToArray();
            sources.ItemsSource = available;
            sources.SelectedItem = available.Contains(previous) ? previous : available.FirstOrDefault();
            try
            {
                rows = TranscriptEditingService.Rows(origin, words.IsChecked == true);
                wordRows = words.IsChecked == true ? rows : TranscriptEditingService.Rows(origin, true);
                Filter();
                status.Text = $"{rows.Length} transcript rows in active sequence. Select rows to seek or edit. Stale/offline recordings require reimport or analysis before cuts.";
            }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
            {
                rows = wordRows = Array.Empty<TranscriptEditingService.Row>();
                Filter(); status.Text = ex.Message;
            }
        }
        bool SelectionCurrent(TranscriptEditingService.Row[] selected)
        {
            if (!Current() || _pendingEdit is not null || origin.ActiveSequenceId != sequence || documentRevision != _documentRevision || selected.Length == 0) return false;
            try { return TranscriptEditingService.CurrentRows(origin, selected); }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { status.Text = ex.Message; return false; }
        }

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
            clearTranscript.IsEnabled = import.IsEnabled = importJson.IsEnabled = transcribe.IsEnabled = aligned.IsEnabled = speechGaps.IsEnabled = silence.IsEnabled = ripple.IsEnabled = saveText.IsEnabled = refine.IsEnabled = false;
            cancel.IsEnabled = true;
            using var cts = new CancellationTokenSource();
            _professionalTranscriptCancellation = cts;
            try { await action(cts.Token); }
            catch (OperationCanceledException) { if (Current()) status.Text = "Analysis cancelled."; }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { if (Current()) status.Text = ex.Message; }
            finally
            {
                if (ReferenceEquals(_professionalTranscriptCancellation, cts)) _professionalTranscriptCancellation = null;
                busy = false;
                clearTranscript.IsEnabled = import.IsEnabled = importJson.IsEnabled = transcribe.IsEnabled = aligned.IsEnabled = speechGaps.IsEnabled = silence.IsEnabled = ripple.IsEnabled = saveText.IsEnabled = refine.IsEnabled = true;
                cancel.IsEnabled = false;
            }
        }
        void Publish(MediaAsset media, SourceMediaSettings before, MediaSourceFileStamp stamp, SourceTranscript transcript)
        {
            if (!Current() || !origin.Media.Contains(media) || !ReferenceEquals(before, media.SourceSettings) ||
                !stamp.Matches(media.FilePath)) throw new InvalidOperationException("Source or project changed during analysis.");
            CommitSourceSettings(media, before with { Transcript = transcript with {
                RecordingStamp = new TranscriptRecordingStamp(stamp.Size, stamp.LastWriteTicks) } }, "Source transcript");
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
            Publish(media, before, stamp, TranscriptEditingService.Import(media, cues, joinWordCues: true, trustSingleWordCues: false));
            status.Text = "Whisper.cpp cue boundaries are approximate; use aligned analysis or confirm measured word timing before individual cuts.";
        });
        aligned.Click += async (_, _) => await Analyze(async token =>
        {
            if (sources.SelectedItem is not MediaAsset media) return;
            var before = media.SourceSettings;
            var stamp = MediaSourceFileStamp.Capture(media.FilePath);
            var options = new Window { Title = "Local aligned speech analysis", Width = 560, Height = 330,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var optionsPanel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
            optionsPanel.Children.Add(new TextBlock { Text =
                "Choose a trusted Python environment containing WhisperX and silero-vad. Models may download on first use; speech runs locally on CPU. Speaker diarisation needs Hugging Face sign-in and accepted model terms. Existing transcript corrections will be replaced (undo is available).",
                TextWrapping = TextWrapping.Wrap });
            var models = new ComboBox { ItemsSource = new[] { "tiny", "base", "small", "medium", "large-v3" }, SelectedIndex = 2 };
            var diarize = new CheckBox { Content = "Automatically identify speaker turns" };
            var begin = new Button { Content = "Choose Python and analyze" };
            var back = new Button { Content = "Cancel" };
            optionsPanel.Children.Add(models); optionsPanel.Children.Add(diarize);
            optionsPanel.Children.Add(begin); optionsPanel.Children.Add(back);
            options.Content = optionsPanel;
            begin.Click += (_, _) => options.Close(true);
            back.Click += (_, _) => options.Close(false);
            if (!await options.ShowDialog<bool>(window)) return;
            var python = await Pick("Trusted Python interpreter", "*.exe");
            if (python is null) return;
            token.ThrowIfCancellationRequested();
            var result = await AdvancedTranscriptAnalysis.AnalyzeAsync(media, python,
                (string)models.SelectedItem!, diarize.IsChecked == true,
                new Progress<string>(s => { if (Current()) status.Text = s; }), token);
            token.ThrowIfCancellationRequested();
            Publish(media, before, stamp, result);
            status.Text = $"Aligned {result.Passages.Count} passages; {result.SpeechRegions?.Count ?? 0} speech regions. Review timings and speaker labels.";
        });
        clearTranscript.Click += async (_, _) => await Analyze(async token =>
        {
            if (sources.SelectedItem is not MediaAsset media || media.SourceSettings.Transcript is null) return;
            var before = media.SourceSettings;
            var answer = await AskAsync("Clear source transcript?", "Remove this recording's transcript and speech analysis? Timeline clips are unchanged; undo restores the transcript.", "Clear", "Cancel");
            token.ThrowIfCancellationRequested();
            if (answer != "Clear" || !Current() || !origin.Media.Contains(media) ||
                !ReferenceEquals(before, media.SourceSettings)) return;
            CommitSourceSettings(media, before with { Transcript = null }, "Clear source transcript");
            Refresh();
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
                if (next.Speaker != p.Speaker)
                    next = next with { Words = p.Words.Select(w => w with { Speaker = "" }).ToArray() };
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
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { status.Text = ex.Message; }
        };
        refine.Click += async (_, _) => await Analyze(async token =>
        {
            var selected = Selected();
            if (selected.Length != 1 || selected[0].Word < 0 || !SelectionCurrent(selected))
                throw new InvalidOperationException("Select exactly one word in Word view.");
            var row = selected[0];
            var media = origin.Media.First(m => m.Id == row.MediaId);
            var before = media.SourceSettings;
            var word = row.Transcript.Passages[row.Passage].Words[row.Word];
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var dialog = new Window { Title = "Refine source word", Width = 460, Height = 340,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var panel = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = $"{word.Text} — source seconds, not sequence seconds. Listen to the source and enter the actual word boundaries.",
                TextWrapping = TextWrapping.Wrap });
            var from = new TextBox { Text = word.Start.ToString("0.######", culture), Watermark = "Source start (seconds)" };
            var to = new TextBox { Text = word.End.ToString("0.######", culture), Watermark = "Source end (seconds)" };
            var label = new TextBox { Text = row.Speaker, MaxLength = 128, Watermark = "Speaker" };
            var apply = new Button { Content = "Confirm measured timing" };
            var dismiss = new Button { Content = "Cancel" };
            foreach (var control in new Control[] { from, to, label, apply, dismiss }) panel.Children.Add(control);
            dialog.Content = panel;
            apply.Click += (_, _) => dialog.Close(true);
            dismiss.Click += (_, _) => dialog.Close(false);
            if (!await dialog.ShowDialog<bool>(window)) return;
            token.ThrowIfCancellationRequested();
            if (!SelectionCurrent(selected) || !ReferenceEquals(media.SourceSettings, before))
                throw new InvalidOperationException("Source or sequence changed.");
            if (!double.TryParse(from.Text, System.Globalization.NumberStyles.Float, culture, out var a) ||
                !double.TryParse(to.Text, System.Globalization.NumberStyles.Float, culture, out var b) || b <= a)
                throw new ArgumentException("Enter valid start and end times.");
            var result = TranscriptEditingService.RefineWord(media, row.Transcript, row.Passage,
                row.Word, a, b, label.Text?.Trim() ?? "");
            CommitSourceSettings(media, before with { Transcript = result }, "Refine source word");
            Refresh();
        });
        ripple.Click += async (_, _) => await Analyze(async token =>
        {
            var selected = Selected();
            if (!SelectionCurrent(selected) || selected.Any(r => r.Estimated) || selected.Length > 500)
            { status.Text = "Select 1–500 current, precisely timed rows. Refresh after timeline changes."; return; }
            var editRevision = _documentRevision;
            var editSequence = origin.ActiveSequenceId;
            var doRipple = closeGap.IsChecked == true;
            var verb = doRipple ? "Ripple delete" : "Lift";
            var answer = await AskAsync(verb + " transcript?",
                "Remove the selected time intervals from ALL tracks in the active sequence, including other audio and overlays? " +
                (doRipple ? "Later clips move left. " : "Leave gaps; later clips stay in place. ") +
                "Locked or incompatible linked clips reject the entire edit. Source transcripts and files remain unchanged.",
                verb, "Cancel");
            token.ThrowIfCancellationRequested();
            if (answer != verb || editRevision != _documentRevision || editSequence != origin.ActiveSequenceId || !SelectionCurrent(selected)) return;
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
        });
        async Task ReviewGaps(TranscriptGapChoice[] gaps, Func<bool> valid, CancellationToken token, string title)
        {
            if (gaps.Length == 0) { status.Text = "No eligible intervals found."; return; }
            var review = new Window { Title = title, Width = 620, Height = 500,
                WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var panel = new DockPanel { Margin = new Thickness(12) };
            var buttons = new WrapPanel();
            var apply = new Button { Content = "Ripple selected intervals…" };
            var all = new Button { Content = "Select first 500" };
            var dismiss = new Button { Content = "Cancel" };
            buttons.Children.Add(apply); buttons.Children.Add(all); buttons.Children.Add(dismiss);
            Avalonia.Controls.DockPanel.SetDock(buttons, Dock.Bottom); panel.Children.Add(buttons);
            var choices = new ListBox { SelectionMode = SelectionMode.Multiple, ItemsSource = gaps };
            panel.Children.Add(choices); review.Content = panel;
            apply.Click += (_, _) => review.Close(choices.SelectedItems?.OfType<TranscriptGapChoice>().ToArray() ?? Array.Empty<TranscriptGapChoice>());
            dismiss.Click += (_, _) => review.Close(Array.Empty<TranscriptGapChoice>());
            all.Click += (_, _) =>
            {
                choices.SelectedItems?.Clear();
                foreach (var gap in gaps.Take(500)) choices.SelectedItems?.Add(gap);
            };
            var chosen = await review.ShowDialog<TranscriptGapChoice[]?>(window);
            token.ThrowIfCancellationRequested();
            if (chosen is null || chosen.Length == 0) return;
            if (!valid()) throw new InvalidOperationException("Sequence changed; review again.");
            if (chosen.Length > 500) throw new InvalidOperationException("Select at most 500 intervals.");
            var answer = await AskAsync("Ripple selected intervals?",
                "Remove selected time across ALL tracks? Non-speech may still contain music, effects or missed words. Review the source and sequence first.",
                "Ripple delete", "Cancel");
            token.ThrowIfCancellationRequested();
            if (answer != "Ripple delete" || !valid()) return;
            PausePlayback();
            var changed = TryTimelineEdit(() =>
            {
                if (!TranscriptEditingService.RippleRanges(origin, chosen.Select(g => (g.Start, g.End)))) return false;
                Timeline.ClearSelection();
                origin.PlayheadSeconds = Math.Min(chosen.Min(g => g.Start), origin.ActiveSequence.DurationSeconds);
                return true;
            }, out var error);
            if (changed) QueueStillPreview();
            Refresh();
            status.Text = changed ? "Selected intervals removed." : error ?? "Edit rejected; no edits applied.";
        }

        speechGaps.Click += async (_, _) => await Analyze(async token =>
        {
            var seq = origin.ActiveSequenceId;
            var revision = _documentRevision;
            // Preserve 120 ms on either side of detected speech, and only
            // suggest gaps that are at least 450 ms after that padding.
            var gaps = TranscriptProjection.NonSpeech(origin, .45, .12)
                .Select(g => new TranscriptGapChoice(g.Start, g.End, g.Label)).ToArray();
            bool Valid()
            {
                if (!Current() || _pendingEdit is not null || origin.ActiveSequenceId != seq || _documentRevision != revision) return false;
                return TranscriptProjection.NonSpeech(origin, .45, .12)
                    .Select(g => new TranscriptGapChoice(g.Start, g.End, g.Label)).SequenceEqual(gaps);
            }
            await ReviewGaps(gaps, Valid,
                token, "Neural speech gaps — review before deleting");
        });
        silence.Click += async (_, _) => await Analyze(async token =>
        {
            var clip = origin.Clips.FirstOrDefault(c => c.Id == Timeline.SelectedClipId);
            var media = clip is null ? null : origin.Media.FirstOrDefault(m => m.Id == clip.MediaId);
            if (clip is null || media is null || !TranscriptEditingService.Eligible(origin, clip))
                throw new InvalidOperationException("Select an ordinary audio clip on the timeline.");
            var start = clip.Start; var length = clip.Duration; var sourceIn = clip.SourceIn;
            var seq = origin.ActiveSequenceId; var fps = origin.FrameRate; var revision = _documentRevision;
            var stamp = MediaSourceFileStamp.Capture(media.FilePath);
            var frozen = clip.Copy(start, length, sourceIn);
            var voiced = await SmartEditingService.DetectSilenceAsync(frozen, media, -35, .45, .12, fps, token);
            var gaps = TranscriptEditingService.SilenceGaps(voiced, length, .2);
            token.ThrowIfCancellationRequested();
            bool Valid() => Current() && _pendingEdit is null && origin.ActiveSequenceId == seq && origin.FrameRate == fps && _documentRevision == revision &&
                origin.Clips.Contains(clip) && origin.Media.Contains(media) && stamp.Matches(media.FilePath) &&
                clip.Start == start && clip.Duration == length && clip.SourceIn == sourceIn && TranscriptEditingService.Eligible(origin, clip);
            if (!Valid()) throw new InvalidOperationException("Timeline changed during silence analysis.");
            await ReviewGaps(gaps.Select(g => new TranscriptGapChoice(start + g.Start, start + g.End, g.Label)).ToArray(),
                Valid, token, "Review silence (raw source audio)");
        });
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            if (!Current()) { window.Close(); return; }
            if (!busy && _pendingEdit is null && (origin.ActiveSequenceId != sequence || documentRevision != _documentRevision)) Refresh();
            var time = origin.PlayheadSeconds;
            var hit = wordRows.FirstOrDefault(r => r.Start <= time && r.End > time);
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
