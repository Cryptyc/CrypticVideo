using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Precision timing, word-level editing, visual styling and subtitle
/// quality control. Every mutating command uses the standard caption undo
/// transaction, so preview/export receive the same persisted title clips.</summary>
public partial class MainWindow
{
    private CaptionTimingView? _captionTiming;
    private ListBox? _captionWordList, _captionQcList;
    private TextBox? _captionWordText, _captionWordStart, _captionWordEnd;
    private TextBox? _captionFontName, _captionFontSize, _captionFontColor,
        _captionPanelColor, _captionOutlineColor, _captionOutlineWidth,
        _captionSpeakerName, _captionHighlightColor;
    private ComboBox? _captionAlignment;
    private CheckBox? _captionFade;
    private TextBlock? _captionActiveWord;
    private DispatcherTimer? _captionWordTimer;
    private Action? _captionWaveformRefresh;
    private Action<IReadOnlyCollection<object>>? _captionMediaConsumersUpdated;
    private bool _captionAdvancedSync;
    private CaptionAdvancedService.Finding[] _captionFindings =
        Array.Empty<CaptionAdvancedService.Finding>();

    private Control BuildAdvancedCaptionTools()
    {
        var tabs = new TabControl
        {
            MinHeight = 330, Height = 390,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var timing = new StackPanel { Spacing = 8, Margin = new Thickness(8) };
        timing.Children.Add(new TextBlock
        {
            Text = "Drag gold handles to trim a caption against the actual PCM waveform. " +
                "Snap to timeline edges or click the ruler to seek.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#C6D8EE")
        });
        _captionTiming = new CaptionTimingView();
        _captionTiming.SeekRequested += SeekTo;
        _captionTiming.TrimCommitted += (from, to) =>
        {
            var clip = SelectedCaption();
            if (clip is null) return;
            try
            {
                var id = clip.Id;
                MutateCaptions(() => CaptionAdvancedService.SetCaptionBounds(
                    _project, clip, from, to, snap: true));
                RefreshCaptionWorkspace(id);
            }
            catch (Exception ex) { CaptionMessage("Cannot trim caption: " + ex.Message); }
        };
        timing.Children.Add(_captionTiming);
        var editRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        Button Edit(string label, Action action)
        {
            var button = new Button { Content = label };
            button.Click += (_, _) => action();
            editRow.Children.Add(button);
            return button;
        }
        Edit("Split at playhead", SplitSelectedCaption);
        Edit("Merge with next", MergeNextCaption);
        Edit("Estimate word timings", EstimateCaptionWords);
        timing.Children.Add(editRow);

        _captionActiveWord = new TextBlock
        {
            Text = "WORD HIGHLIGHT: —",
            Foreground = Brush.Parse("#F5D48A"), FontWeight = FontWeight.SemiBold
        };
        timing.Children.Add(_captionActiveWord);
        _captionWordList = new ListBox { Height = 85 };
        _captionWordList.SelectionChanged += (_, _) => SyncSelectedWordFields();
        timing.Children.Add(_captionWordList);

        var wordRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _captionWordText = new TextBox { Width = 150, Watermark = "Word" };
        _captionWordStart = new TextBox { Width = 85, Watermark = "Start (s)" };
        _captionWordEnd = new TextBox { Width = 85, Watermark = "End (s)" };
        wordRow.Children.Add(_captionWordText);
        wordRow.Children.Add(_captionWordStart);
        wordRow.Children.Add(_captionWordEnd);
        var applyWord = new Button { Content = "Apply word" };
        applyWord.Click += (_, _) => ApplyCaptionWord();
        wordRow.Children.Add(applyWord);
        timing.Children.Add(wordRow);
        var karaokeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        _captionHighlightColor = new TextBox
        {
            Width = 125, Text = "#FFFFD45A"
        };
        karaokeRow.Children.Add(new TextBlock
        {
            Text = "Highlight colour", Foreground = Brush.Parse("#D7E7FA"),
            VerticalAlignment = VerticalAlignment.Center
        });
        karaokeRow.Children.Add(_captionHighlightColor);
        var highlight = new Button { Content = "Generate word-highlight clips" };
        highlight.Click += (_, _) => GenerateCaptionHighlightClips();
        karaokeRow.Children.Add(highlight);
        timing.Children.Add(karaokeRow);
        timing.Children.Add(new TextBlock
        {
            Text = "SRT/whisper.cpp cue timestamps have no forced word alignment. " +
                "Estimated word boundaries are editable before generating real " +
                "per-word highlighted title segments for preview and export. " +
                "Generating increases title inputs; the 256-input safety limit applies.",
            FontSize = 10, Foreground = Brush.Parse("#AFC1D9"),
            TextWrapping = TextWrapping.Wrap
        });

        var appearance = new StackPanel { Margin = new Thickness(8), Spacing = 9 };
        appearance.Children.Add(new TextBlock
        {
            Text = "Use the preset picker above, or apply custom typography " +
                "and speaker colour. Fade animation uses the existing title transitions.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#BCD2EA")
        });
        _captionFontName = new TextBox { Text = "Arial", Width = 195 };
        _captionFontSize = new TextBox { Text = "54", Width = 72 };
        _captionAlignment = new ComboBox
        {
            ItemsSource = new[] { "Center", "Left", "Right" }, SelectedIndex = 0,
            Width = 100
        };
        var typography = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10
        };
        typography.Children.Add(new TextBlock { Text = "Font", VerticalAlignment = VerticalAlignment.Center });
        typography.Children.Add(_captionFontName);
        typography.Children.Add(new TextBlock { Text = "Size", VerticalAlignment = VerticalAlignment.Center });
        typography.Children.Add(_captionFontSize);
        typography.Children.Add(_captionAlignment);
        appearance.Children.Add(typography);

        _captionFontColor = new TextBox { Text = "#FFFFFFFF", Width = 130 };
        _captionOutlineColor = new TextBox { Text = "#EF000000", Width = 130 };
        _captionOutlineWidth = new TextBox { Text = "3", Width = 68 };
        _captionPanelColor = new TextBox { Text = "#B5101726", Width = 130 };
        var colors = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        colors.Children.Add(new TextBlock { Text = "Text", VerticalAlignment = VerticalAlignment.Center });
        colors.Children.Add(_captionFontColor);
        colors.Children.Add(new TextBlock { Text = "Outline", VerticalAlignment = VerticalAlignment.Center });
        colors.Children.Add(_captionOutlineColor);
        colors.Children.Add(_captionOutlineWidth);
        appearance.Children.Add(colors);
        var panelRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
        panelRow.Children.Add(new TextBlock { Text = "Panel", VerticalAlignment = VerticalAlignment.Center });
        panelRow.Children.Add(_captionPanelColor);
        _captionSpeakerName = new TextBox
        {
            Width = 160, Watermark = "Speaker name (optional)"
        };
        panelRow.Children.Add(_captionSpeakerName);
        appearance.Children.Add(panelRow);
        _captionFade = new CheckBox { Content = "Animate entrance and exit with a short fade" };
        appearance.Children.Add(_captionFade);
        var applyAppearance = new Button { Content = "Apply typography, speaker and animation" };
        applyAppearance.Click += (_, _) => ApplyCaptionAppearance();
        appearance.Children.Add(applyAppearance);
        var preset = new Button { Content = "Apply chosen preset to this caption" };
        preset.Click += (_, _) => ApplyCaptionPreset();
        appearance.Children.Add(preset);
        appearance.Children.Add(new TextBlock
        {
            Text = "Hex colours use #RRGGBB or #AARRGGBB. Speaker names are " +
                "included in WebVTT/ASS deliveries and colour can be changed " +
                "independently for each speaker.",
            Foreground = Brush.Parse("#B7CDE5"),
            FontSize = 11, TextWrapping = TextWrapping.Wrap
        });

        var qc = new StackPanel { Margin = new Thickness(8), Spacing = 8 };
        var qcButton = new Button { Content = "Scan captions for timing and readability" };
        qcButton.Click += (_, _) => RunSubtitleQc();
        qc.Children.Add(qcButton);
        qc.Children.Add(new TextBlock
        {
            Text = "Detects overlaps, missing text, programme overrun, >2 lines, " +
                "long lines, fast reading speed, extreme durations and invalid " +
                "word timings. Select a finding and jump to its source caption.",
            Foreground = Brush.Parse("#BED2E6"), TextWrapping = TextWrapping.Wrap
        });
        _captionQcList = new ListBox { Height = 250 };
        _captionQcList.SelectionChanged += (_, _) =>
        {
            var index = _captionQcList.SelectedIndex;
            if (index < 0 || index >= _captionFindings.Length) return;
            var finding = _captionFindings[index];
            var clip = _project.Clips.FirstOrDefault(c => c.Id == finding.ClipId);
            if (clip is null) return;
            RefreshCaptionWorkspace(clip.Id);
            Timeline.SelectClips(new[] { clip.Id }, clip.Id);
            SeekTo(finding.Time);
        };
        qc.Children.Add(_captionQcList);

        var batch = BuildSubtitleBatchPanel();
        var delivery = new StackPanel { Margin = new Thickness(8), Spacing = 8 };
        delivery.Children.Add(new TextBlock
        {
            Text = "SRT and WebVTT preserve caption text and timing. ASS/SSA " +
                "also carries typography, speaker labels and karaoke timings. " +
                "Generated word-highlight clips are folded into logical cues.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#C5D8EB")
        });
        delivery.Children.Add(new TextBlock
        {
            Text = "Choose Import/Export above for .srt, .vtt, .ass or .ssa. " +
                "In Delivery choose Burn-in, selectable MP4 subtitles or " +
                "an independent SRT sidecar. Burn-in includes visual highlights.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#BCD1EA")
        });
        tabs.ItemsSource = new[]
        {
            new TabItem { Header = "Timing + words",
                Content = new ScrollViewer { Content = timing } },
            new TabItem { Header = "Appearance",
                Content = new ScrollViewer { Content = appearance } },
            new TabItem { Header = "Quality control", Content = qc },
            new TabItem { Header = "Batch editing",
                Content = new ScrollViewer { Content = batch } },
            new TabItem { Header = "Delivery", Content = delivery }
        };
        tabs.SelectedIndex = 0;
        _captionWordTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(125)
        };
        _captionWordTimer.Tick += (_, _) => UpdateCaptionWordPreview();
        _captionWordTimer.Start();
        _captionWaveformRefresh = () => _captionTiming?.InvalidateVisual();
        _timelineMediaCache.Updated += _captionWaveformRefresh;
        _captionMediaConsumersUpdated = consumers =>
        {
            if (_captionTiming is { } timingView && timingView.IsEffectivelyVisible &&
                consumers.Contains(timingView)) timingView.InvalidateVisual();
        };
        _timelineMediaCache.ConsumersUpdated += _captionMediaConsumersUpdated;
        return tabs;
    }

    private void CloseAdvancedCaptionTools()
    {
        _captionWordTimer?.Stop();
        _captionWordTimer = null;
        if (_captionWaveformRefresh is not null)
            _timelineMediaCache.Updated -= _captionWaveformRefresh;
        _captionWaveformRefresh = null;
        if (_captionMediaConsumersUpdated is not null)
            _timelineMediaCache.ConsumersUpdated -= _captionMediaConsumersUpdated;
        _captionMediaConsumersUpdated = null;
        _captionTiming?.ReleaseMediaDemand();
        _captionTiming = null;
        _captionWordList = null;
        _captionQcList = null;
        _captionWordText = _captionWordStart = _captionWordEnd = null;
        _captionFontName = _captionFontSize = _captionFontColor = null;
        _captionOutlineColor = _captionOutlineWidth = _captionPanelColor = null;
        _captionSpeakerName = _captionHighlightColor = null;
        _captionAlignment = null;
        _captionFade = null;
        _captionActiveWord = null;
        _captionFindings = Array.Empty<CaptionAdvancedService.Finding>();
    }

    private void SyncAdvancedCaptionTools()
    {
        var clip = SelectedCaption();
        if (_captionAdvancedSync) return;
        _captionAdvancedSync = true;
        try
        {
            _captionTiming?.SetCaption(_project, clip, _timelineMediaCache);
            if (_captionWordList is not null)
            {
                var chosen = _captionWordList.SelectedIndex;
                _captionWordList.ItemsSource = clip?.CaptionWords
                    .Select((w, i) => $"{i + 1:000}   {w.Start:0.000}–{w.End:0.000}s   {w.Text}")
                    .ToArray() ?? Array.Empty<string>();
                _captionWordList.SelectedIndex = clip is not null &&
                    chosen >= 0 && chosen < clip.CaptionWords.Count ? chosen : -1;
            }
            if (clip?.Title is { } title)
            {
                if (_captionStyle is not null)
                    _captionStyle.SelectedIndex = Math.Clamp(clip.CaptionPreset, 0, 5);
                if (_captionFontName is not null) _captionFontName.Text = title.FontFamily;
                if (_captionFontSize is not null)
                    _captionFontSize.Text = title.FontSize.ToString("0.#", CultureInfo.InvariantCulture);
                if (_captionFontColor is not null) _captionFontColor.Text = title.Color;
                if (_captionOutlineColor is not null) _captionOutlineColor.Text = title.OutlineColor;
                if (_captionOutlineWidth is not null)
                    _captionOutlineWidth.Text = title.OutlineWidth.ToString("0.#", CultureInfo.InvariantCulture);
                if (_captionPanelColor is not null) _captionPanelColor.Text = title.PanelColor;
                if (_captionSpeakerName is not null) _captionSpeakerName.Text = clip.CaptionSpeaker;
                if (_captionAlignment is not null) _captionAlignment.SelectedIndex = (int)title.Alignment;
                if (_captionFade is not null)
                    _captionFade.IsChecked = clip.VideoTransition != VideoTransitionKind.None;
            }
        }
        finally { _captionAdvancedSync = false; }
        SyncSelectedWordFields();
        UpdateCaptionWordPreview();
    }

    private void UpdateCaptionWordPreview()
    {
        _captionTiming?.SetPlayhead(_project.PlayheadSeconds);
        var caption = SelectedCaption();
        if (_captionActiveWord is null || caption is null) return;
        var index = caption.CaptionWords.FindIndex(w =>
            _project.PlayheadSeconds >= caption.Start + w.Start &&
            _project.PlayheadSeconds < caption.Start + w.End);
        _captionActiveWord.Text = index >= 0
            ? "WORD HIGHLIGHT: " + caption.CaptionWords[index].Text
            : "WORD HIGHLIGHT: —";
    }

    private void SyncSelectedWordFields()
    {
        if (_captionAdvancedSync || _captionWordList is null) return;
        var caption = SelectedCaption();
        var index = _captionWordList.SelectedIndex;
        if (caption is null || index < 0 || index >= caption.CaptionWords.Count)
            return;
        var word = caption.CaptionWords[index];
        if (_captionWordText is not null) _captionWordText.Text = word.Text;
        if (_captionWordStart is not null)
            _captionWordStart.Text = word.Start.ToString("0.###", CultureInfo.InvariantCulture);
        if (_captionWordEnd is not null)
            _captionWordEnd.Text = word.End.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static double ParseCaptionNumber(string? value, double min, double max)
    {
        if (!double.TryParse(value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var number) ||
            !double.IsFinite(number) || number < min || number > max)
            throw new ArgumentException($"Enter a number between {min} and {max}.");
        return number;
    }

    private void EstimateCaptionWords()
    {
        var clip = SelectedCaption();
        if (clip?.Title is null || _project.LockedTracks[clip.TrackIndex]) return;
        try
        {
            var words = CaptionAdvancedService.EstimateWords(
                clip.Title.Text, clip.Duration, _project.FrameRate);
            var id = clip.Id;
            MutateCaptions(() =>
            {
                clip.CaptionWords.Clear();
                clip.CaptionWords.AddRange(words);
            });
            RefreshCaptionWorkspace(id);
            CaptionMessage($"Created {words.Count} estimated word boundaries. " +
                "Refine them against the audio waveform.");
        }
        catch (Exception ex) { CaptionMessage("Word timing failed: " + ex.Message); }
    }

    private void ApplyCaptionWord()
    {
        var clip = SelectedCaption();
        var index = _captionWordList?.SelectedIndex ?? -1;
        if (clip?.Title is null || index < 0 ||
            index >= clip.CaptionWords.Count ||
            _project.LockedTracks[clip.TrackIndex]) return;
        try
        {
            var word = (_captionWordText?.Text ?? "").Trim();
            if (word.Length is < 1 or > 100 || word.Any(char.IsWhiteSpace))
                throw new InvalidOperationException("Edit one word at a time (max 100 characters).");
            var start = ParseCaptionNumber(_captionWordStart?.Text, 0, clip.Duration);
            var end = ParseCaptionNumber(_captionWordEnd?.Text, 0, clip.Duration);
            start = Math.Round(start * _project.FrameRate) / _project.FrameRate;
            end = Math.Round(end * _project.FrameRate) / _project.FrameRate;
            var words = clip.CaptionWords.ToArray();
            words[index] = new CaptionWordTiming(word, start, end);
            if (!CaptionWordTiming.Valid(words, clip.Duration))
                throw new InvalidOperationException("Words may not overlap or extend beyond the caption.");
            var matches = Regex.Matches(clip.Title.Text, @"\S+");
            if (matches.Count != words.Length)
                throw new InvalidOperationException(
                    "The caption text changed. Rebuild word timings.");
            var tokenIndex = 0;
            var nextText = Regex.Replace(clip.Title.Text, @"\S+", _ =>
                tokenIndex++ == index ? word : matches[tokenIndex - 1].Value);
            if (nextText.Length > 800)
                throw new InvalidOperationException("Caption exceeds the text limit.");
            var id = clip.Id;
            MutateCaptions(() =>
            {
                clip.CaptionWords.Clear();
                clip.CaptionWords.AddRange(words);
                clip.Title = clip.Title with { Text = nextText };
            });
            RefreshCaptionWorkspace(id);
            if (_captionWordList is not null) _captionWordList.SelectedIndex = index;
            CaptionMessage("Word text and frame-snapped timing updated.");
        }
        catch (Exception ex) { CaptionMessage("Cannot edit word: " + ex.Message); }
    }

    private void SplitSelectedCaption()
    {
        var clip = SelectedCaption();
        if (clip is null) return;
        try
        {
            MutateCaptions(() =>
                CaptionAdvancedService.Split(_project, clip, _project.PlayheadSeconds));
            RefreshCaptionWorkspace(clip.Id);
            CaptionMessage("Caption split at the frame-snapped playhead.");
        }
        catch (Exception ex) { CaptionMessage("Cannot split caption: " + ex.Message); }
    }

    private void MergeNextCaption()
    {
        var clip = SelectedCaption();
        if (clip is null) return;
        var captions = CaptionService.Captions(_project.ActiveSequence);
        var index = Array.FindIndex(captions, c => c.Id == clip.Id);
        if (index < 0 || index + 1 >= captions.Length) return;
        try
        {
            var id = clip.Id;
            MutateCaptions(() => CaptionAdvancedService.Merge(
                _project, clip, captions[index + 1]));
            RefreshCaptionWorkspace(id);
            CaptionMessage("Merged two consecutive captions.");
        }
        catch (Exception ex) { CaptionMessage("Cannot merge captions: " + ex.Message); }
    }

    private void GenerateCaptionHighlightClips()
    {
        var clip = SelectedCaption();
        if (clip is null) return;
        try
        {
            var color = _captionHighlightColor?.Text?.Trim() ?? "#FFFFD45A";
            var count = 0;
            MutateCaptions(() => count =
                CaptionAdvancedService.GenerateWordHighlights(_project, clip, color));
            CaptionMessage($"Generated {count} time-aligned word-highlight clips. " +
                "They render identically in preview and export; undo to restore " +
                "the editable word-timing source.");
        }
        catch (Exception ex) { CaptionMessage("Cannot generate word highlights: " + ex.Message); }
    }

    private void ApplyCaptionPreset()
    {
        var clip = SelectedCaption();
        if (clip?.Title is null || _project.LockedTracks[clip.TrackIndex]) return;
        var style = (CaptionService.CaptionStyle)Math.Clamp(_captionStyle?.SelectedIndex ?? 0, 0, 5);
        var id = clip.Id;
        MutateCaptions(() =>
        {
            clip.Title = CaptionService.ApplyStyle(clip.Title, style);
            clip.CaptionPreset = (int)style;
        });
        RefreshCaptionWorkspace(id);
        CaptionMessage("Caption style applied; subtitle graphics updated.");
    }

    private void ApplyCaptionAppearance()
    {
        var clip = SelectedCaption();
        if (clip?.Title is null || _project.LockedTracks[clip.TrackIndex]) return;
        try
        {
            var font = (_captionFontName?.Text ?? "").Trim();
            var size = ParseCaptionNumber(_captionFontSize?.Text, 18, 240);
            var outline = ParseCaptionNumber(_captionOutlineWidth?.Text, 0, 24);
            var color = (_captionFontColor?.Text ?? "").Trim();
            var border = (_captionOutlineColor?.Text ?? "").Trim();
            var panel = (_captionPanelColor?.Text ?? "").Trim();
            var speaker = (_captionSpeakerName?.Text ?? "").Trim();
            if (speaker.Length > 64 || speaker.Contains('\n') ||
                font.Length is < 1 or > 128 ||
                !GraphicOverlayService.IsColor(color) ||
                !GraphicOverlayService.IsColor(border) ||
                !GraphicOverlayService.IsColor(panel))
                throw new ArgumentException("Enter a valid font, speaker and hex colours.");
            var alignment = (TitleTextAlignment)Math.Clamp(
                _captionAlignment?.SelectedIndex ?? 0, 0, 2);
            var graphic = clip.Title with
            {
                FontFamily = font, FontSize = size, Color = color,
                OutlineColor = border, OutlineWidth = outline,
                PanelColor = panel, Alignment = alignment
            };
            GraphicOverlayService.Validate(graphic);
            var fade = _captionFade?.IsChecked == true;
            var id = clip.Id;
            MutateCaptions(() =>
            {
                clip.Title = graphic;
                clip.CaptionSpeaker = speaker;
                clip.VideoTransition = fade
                    ? VideoTransitionKind.Dissolve : VideoTransitionKind.None;
                var fadeDuration = Math.Min(.16, clip.Duration / 4);
                clip.VideoFadeIn = fade ? fadeDuration : 0;
                clip.VideoFadeOut = fade ? fadeDuration : 0;
            });
            RefreshCaptionWorkspace(id);
            CaptionMessage("Appearance, speaker and fade animation updated.");
        }
        catch (Exception ex) { CaptionMessage("Invalid caption appearance: " + ex.Message); }
    }

    private void RunSubtitleQc()
    {
        _captionFindings = CaptionAdvancedService.Check(_project).ToArray();
        if (_captionQcList is not null)
            _captionQcList.ItemsSource = _captionFindings.Select(f =>
                (f.IsError ? "ERROR" : "CHECK") + " · " +
                CaptionTime(f.Time) + " · " + f.Message).ToArray();
        CaptionMessage(_captionFindings.Length == 0
            ? "Subtitle QC passed: no timing or readability warnings."
            : $"Subtitle QC found {_captionFindings.Length} issue(s). " +
              "Select a finding to jump to the caption.");
    }
}
