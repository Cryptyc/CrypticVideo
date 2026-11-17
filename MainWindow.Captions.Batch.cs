using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private CheckBox? _captionBatchAll;
    private TextBox? _captionBatchOffset, _captionBatchFind,
        _captionBatchReplace;
    private ComboBox? _captionBatchPreset;

    private StackPanel BuildSubtitleBatchPanel()
    {
        var root = new StackPanel { Margin = new Thickness(8), Spacing = 10 };
        root.Children.Add(new TextBlock
        {
            Text = "Batch operations are a single undoable transaction. Choose " +
                "captions on the main timeline with Ctrl+click, or include " +
                "all subtitles in the active sequence.",
            Foreground = Brush.Parse("#C1D5EA"), TextWrapping = TextWrapping.Wrap
        });
        _captionBatchAll = new CheckBox
        {
            Content = "Apply to all subtitles (otherwise timeline selection / focused caption)",
            IsChecked = false
        };
        root.Children.Add(_captionBatchAll);
        var shift = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9
        };
        _captionBatchOffset = new TextBox { Text = "0.20", Width = 90 };
        shift.Children.Add(new TextBlock
        {
            Text = "Offset (+/- seconds)", VerticalAlignment = VerticalAlignment.Center
        });
        shift.Children.Add(_captionBatchOffset);
        var shiftButton = new Button { Content = "Shift caption timing" };
        shiftButton.Click += (_, _) => ShiftBatchCaptions();
        shift.Children.Add(shiftButton);
        root.Children.Add(shift);

        var replace = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        _captionBatchFind = new TextBox { Width = 135, Watermark = "Find" };
        _captionBatchReplace = new TextBox { Width = 135, Watermark = "Replace with" };
        replace.Children.Add(_captionBatchFind);
        replace.Children.Add(_captionBatchReplace);
        var replaceButton = new Button { Content = "Replace text" };
        replaceButton.Click += (_, _) => ReplaceBatchCaptions();
        replace.Children.Add(replaceButton);
        root.Children.Add(replace);

        var style = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        _captionBatchPreset = new ComboBox
        {
            ItemsSource = new[]
            {
                "Classic", "High contrast", "Neon", "Documentary",
                "Social", "Broadcast"
            },
            SelectedIndex = 0, Width = 160
        };
        style.Children.Add(_captionBatchPreset);
        var apply = new Button { Content = "Apply style to batch" };
        apply.Click += (_, _) => ApplyBatchCaptionPreset();
        style.Children.Add(apply);
        root.Children.Add(style);

        var reflow = new Button
        {
            Content = "Reflow text into up to two lines (42 characters)"
        };
        reflow.Click += (_, _) => ReflowBatchCaptions();
        root.Children.Add(reflow);
        var merge = new Button
        {
            Content = "Merge two selected adjacent captions"
        };
        merge.Click += (_, _) => MergeBatchCaptions();
        root.Children.Add(merge);
        root.Children.Add(new TextBlock
        {
            Text = "Reflow preserves the spoken words and their timings when " +
                "possible. Replacing words invalidates their old alignment, so " +
                "estimated word boundaries must be rebuilt. Karaoke-highlighted " +
                "segments should be edited before generation or undone first.",
            Foreground = Brush.Parse("#B3C7DC"), TextWrapping = TextWrapping.Wrap,
            FontSize = 11
        });
        return root;
    }

    private TimelineClip[] BatchCaptionTargets()
    {
        var clips = CaptionService.Captions(_project.ActiveSequence);
        var selected = _captionBatchAll?.IsChecked == true
            ? clips : clips.Where(c => Timeline.SelectedClipIds.Contains(c.Id))
                .ToArray();
        if (selected.Length == 0 && _captionBatchAll?.IsChecked != true &&
            SelectedCaption() is { } focused)
            selected = new[] { focused };
        if (selected.Length == 0)
            throw new InvalidOperationException("Select captions or enable 'all subtitles'.");
        if (selected.Any(c => _project.LockedTracks[c.TrackIndex]))
            throw new InvalidOperationException(
                "Unlock the affected caption track before editing.");
        if (selected.Any(c => c.CaptionGroupId.Length > 0))
            throw new InvalidOperationException(
                "Undo generated word highlights before performing batch edits.");
        return selected;
    }

    private void ShiftBatchCaptions()
    {
        try
        {
            var clips = BatchCaptionTargets();
            if (!double.TryParse(_captionBatchOffset?.Text,
                NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                !double.IsFinite(value) || Math.Abs(value) > 3600)
                throw new InvalidOperationException("Enter an offset of at most 3600 seconds.");
            value = Math.Round(value * _project.FrameRate) / _project.FrameRate;
            if (clips.Any(c => c.Start + value < 0 ||
                c.Start + c.Duration + value > 24 * 3600))
                throw new InvalidOperationException("The shifted cues would exceed project bounds.");
            MutateCaptions(() =>
            {
                foreach (var clip in clips) clip.Start += value;
            });
            CaptionMessage($"Shifted {clips.Length} captions by {value:+0.###;-0.###;0}s.");
        }
        catch (Exception ex) { CaptionMessage("Batch shift failed: " + ex.Message); }
    }

    private void ReplaceBatchCaptions()
    {
        try
        {
            var clips = BatchCaptionTargets();
            var search = _captionBatchFind?.Text ?? "";
            var replacement = _captionBatchReplace?.Text ?? "";
            if (search.Length == 0 || search.Length > 120 ||
                replacement.Length > 120)
                throw new ArgumentException("Enter a 1–120 character search phrase.");
            var updates = clips.Select(c => (Clip: c,
                Text: c.Title!.Text.Replace(search, replacement,
                    StringComparison.OrdinalIgnoreCase))).ToArray();
            if (updates.Any(u => u.Text.Length is < 1 or > 800))
                throw new InvalidOperationException(
                    "At least one replacement would produce invalid caption text.");
            MutateCaptions(() =>
            {
                foreach (var (clip, text) in updates)
                {
                    if (clip.Title!.Text == text) continue;
                    clip.Title = clip.Title with
                    {
                        Text = text, HighlightWordIndex = -1
                    };
                    clip.CaptionWords.Clear();
                }
            });
            CaptionMessage($"Applied text replacement to {clips.Length} selected captions.");
        }
        catch (Exception ex) { CaptionMessage("Batch replace failed: " + ex.Message); }
    }

    private void ApplyBatchCaptionPreset()
    {
        try
        {
            var clips = BatchCaptionTargets();
            var style = (CaptionService.CaptionStyle)Math.Clamp(
                _captionBatchPreset?.SelectedIndex ?? 0, 0, 5);
            MutateCaptions(() =>
            {
                foreach (var clip in clips)
                {
                    clip.Title = CaptionService.ApplyStyle(clip.Title!, style);
                    clip.CaptionPreset = (int)style;
                }
            });
            CaptionMessage($"Applied {style} to {clips.Length} captions.");
        }
        catch (Exception ex) { CaptionMessage("Batch style failed: " + ex.Message); }
    }

    private static string Reflow(string source)
    {
        var words = Regex.Split(source.Trim(), @"\s+");
        if (words.Length == 0) return source;
        var length = source.Length;
        var line = new List<string>();
        var first = new List<string>();
        foreach (var word in words)
        {
            if (line.Sum(w => w.Length) + Math.Max(0, line.Count) +
                word.Length > 42 && line.Count > 0)
            {
                first.Add(string.Join(" ", line));
                line.Clear();
            }
            line.Add(word);
        }
        if (line.Count > 0) first.Add(string.Join(" ", line));
        if (first.Count > 2)
            throw new InvalidOperationException(
                $"Some captions are too long to fit in two 42-character lines ({length} characters).");
        return string.Join("\n", first);
    }

    private void ReflowBatchCaptions()
    {
        try
        {
            var clips = BatchCaptionTargets();
            var updates = clips.Select(c => (Clip: c,
                Text: Reflow(c.Title!.Text))).ToArray();
            MutateCaptions(() =>
            {
                foreach (var (clip, text) in updates)
                    clip.Title = clip.Title! with { Text = text };
            });
            CaptionMessage($"Reflowed {clips.Length} captions.");
        }
        catch (Exception ex) { CaptionMessage("Batch line reflow failed: " + ex.Message); }
    }

    private void MergeBatchCaptions()
    {
        try
        {
            var clips = BatchCaptionTargets();
            if (clips.Length != 2)
                throw new InvalidOperationException(
                    "Select exactly two adjacent captions in the main timeline.");
            var first = clips[0];
            var second = clips[1];
            if (second.Start - first.Start - first.Duration > 2 ||
                second.Start < first.Start + first.Duration - 1d / _project.FrameRate)
                throw new InvalidOperationException(
                    "Merge requires two non-overlapping captions within 2 seconds.");
            MutateCaptions(() => CaptionAdvancedService.Merge(_project, first, second));
            RefreshCaptionWorkspace(first.Id);
            CaptionMessage("Two captions merged with one undo step.");
        }
        catch (Exception ex) { CaptionMessage("Batch merge failed: " + ex.Message); }
    }
}
