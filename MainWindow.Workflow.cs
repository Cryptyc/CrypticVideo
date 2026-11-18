using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Source/record editing and timeline workflow actions. All edits
/// are carried out through TimelineState transactions, not parallel history.</summary>
public partial class MainWindow
{
    private SourceRecordWindow? _sourceWindow;

    private void SourceRecord_Click(object? sender, RoutedEventArgs e)
    {
        if (_sourceWindow is not null)
        {
            _sourceWindow.Activate();
            return;
        }
        var selected = _mediaList?.SelectedItem as MediaAsset;
        _sourceWindow = new SourceRecordWindow(
            () => _project, PlaceFromSource, selected);
        _sourceWindow.Closed += (_, _) => _sourceWindow = null;
        _sourceWindow.Show(this);
        SetStatus("Source monitor: mark exactly three endpoints and insert or overwrite.");
    }

    private void PlaceFromSource(MediaAsset media, int track,
        TimelineWorkflowEditing.Placement placement,
        TimelineWorkflowEditing.PlacementMode mode)
    {
        CommitEdit();
        PausePlayback();
        BeginEdit();
        try
        {
            var inserted = TimelineWorkflowEditing.PlaceMedia(_project,
                media, track, placement, mode);
            Timeline.SelectClips(inserted.Select(c => c.Id), inserted[0].Id);
            CommitEdit();
            _stillCache.Clear();
            QueueStillPreview();
            SetStatus($"{mode}: {media.Name} at {placement.RecordIn:0.###}s, " +
                $"{placement.Duration:0.###}s source duration.");
        }
        catch
        {
            // The workflow engine validates before modifying the timeline.
            // If an unforeseen failure occurs, restore the transaction
            // rather than leaving a partial ripple edit.
            if (_pendingEdit is { } before)
            {
                _pendingEdit = null;
                _replayingEdit = true;
                try { before.Restore(_project); }
                finally { _replayingEdit = false; }
                Timeline.Refresh();
            }
            throw;
        }
    }

    private void PasteInsert_Click(object? sender, RoutedEventArgs e) =>
        PasteWorkflow(TimelineWorkflowEditing.PlacementMode.Insert);

    private void PasteOverwrite_Click(object? sender, RoutedEventArgs e) =>
        PasteWorkflow(TimelineWorkflowEditing.PlacementMode.Overwrite);

    private void PasteWorkflow(TimelineWorkflowEditing.PlacementMode mode)
    {
        if (_clipClipboard.Length == 0)
        {
            SetStatus("Copy clips before using paste insert or paste overwrite.");
            return;
        }
        CommitEdit();
        // Run all semantic validation before taking a history transaction.
        // Existing clipboard states retain all effects, masks and keyframes.
        var playhead = TimelineEditing.Quantize(_project, _project.PlayheadSeconds);
        BeginEdit();
        try
        {
            var clips = TimelineWorkflowEditing.Paste(
                _project, _clipClipboard, playhead, mode);
            Timeline.SelectClips(clips.Select(c => c.Id),
                clips.FirstOrDefault()?.Id);
            CommitEdit();
            PausePlayback();
            _stillCache.Clear();
            QueueStillPreview();
            SetStatus($"Pasted {clips.Count} clip(s) using {mode.ToString().ToLowerInvariant()}.");
        }
        catch (Exception ex)
        {
            if (_pendingEdit is { } before)
            {
                _pendingEdit = null;
                _replayingEdit = true;
                try { before.Restore(_project); }
                finally { _replayingEdit = false; }
            }
            Timeline.Refresh();
            SetStatus("Paste failed: " + ex.Message);
        }
    }

    private void NextGap_Click(object? sender, RoutedEventArgs e) =>
        JumpGap(EditNavigation.Next);

    private void PreviousGap_Click(object? sender, RoutedEventArgs e) =>
        JumpGap(EditNavigation.Previous);

    private void JumpGap(EditNavigation direction)
    {
        var gaps = TimelineWorkflowEditing.Gaps(_project);
        var time = _project.PlayheadSeconds;
        var tolerance = .5 / _project.FrameRate;
        var candidate = direction == EditNavigation.Next
            ? gaps.FirstOrDefault(g => g.Start > time + tolerance)
            : gaps.LastOrDefault(g => g.Start < time - tolerance);
        if (candidate.Duration <= 0)
        {
            SetStatus("No more empty gaps in that direction."); return;
        }
        SeekTo(candidate.Start);
        SetStatus($"Gap: {candidate.Start:0.###}–{candidate.End:0.###}s " +
            $"({candidate.Duration:0.###}s). Use Remove gap to close it.");
    }

    private void RemoveGap_Click(object? sender, RoutedEventArgs e)
    {
        var tolerance = .5 / _project.FrameRate;
        var gap = TimelineWorkflowEditing.Gaps(_project).FirstOrDefault(g =>
            _project.PlayheadSeconds >= g.Start - tolerance &&
            _project.PlayheadSeconds < g.End - tolerance);
        if (gap.Duration <= 0)
        {
            SetStatus("Move the playhead into an empty gap before removing it.");
            return;
        }
        BeginEdit();
        if (!TimelineWorkflowEditing.RemoveGap(_project, gap))
        {
            CommitEdit();
            SetStatus("Unlock all tracks before removing a sequence-wide gap.");
            return;
        }
        CommitEdit();
        SeekTo(gap.Start);
        SetStatus($"Removed {gap.Duration:0.###}s of empty sequence time.");
    }

    private void RemoveAllGaps_Click(object? sender, RoutedEventArgs e)
    {
        if (_project.LockedTracks.Any(locked => locked))
        {
            SetStatus("Unlock all tracks before removing every gap."); return;
        }
        var gaps = TimelineWorkflowEditing.Gaps(_project);
        if (gaps.Count == 0)
        {
            SetStatus("There are no empty timeline gaps."); return;
        }
        BeginEdit();
        // Closing from right to left preserves the original gap coordinates,
        // and records the whole operation as a single undo step.
        foreach (var gap in gaps.Reverse())
            TimelineWorkflowEditing.RemoveGap(_project, gap);
        CommitEdit();
        SeekTo(Math.Min(_project.PlayheadSeconds, _project.ActiveSequence.DurationSeconds));
        SetStatus($"Closed {gaps.Count} empty interval(s) in one undoable edit.");
    }

    private void ZoomToFit_Click(object? sender, RoutedEventArgs e)
    {
        var duration = _project.ActiveSequence.DurationSeconds;
        if (duration <= 0)
        {
            SetStatus("There is no timeline content to fit."); return;
        }
        var width = Math.Max(320, TimelineScroll.Viewport.Width - 175);
        _project.ZoomPixelsPerSecond = TimelineZoom.Clamp(width / duration, TimelineContentSeconds());
        Timeline.Refresh();
        TimelineScroll.Offset = new Vector(0, TimelineScroll.Offset.Y);
        UpdateTimelineViewport();
        MarkDirty();
        SetStatus("Timeline zoomed to fit the active sequence.");
    }

    private void ZoomToSelection_Click(object? sender, RoutedEventArgs e)
    {
        var selection = _project.Clips
            .Where(c => Timeline.SelectedClipIds.Contains(c.Id)).ToArray();
        if (selection.Length == 0)
        {
            SetStatus("Select clips first to zoom to their combined time range.");
            return;
        }
        var from = selection.Min(c => c.Start);
        var to = selection.Max(c => c.Start + c.Duration);
        var width = Math.Max(320, TimelineScroll.Viewport.Width - 175);
        _project.ZoomPixelsPerSecond = TimelineZoom.Clamp(width /
            Math.Max(1 / _project.FrameRate, (to - from) * 1.1), TimelineContentSeconds());
        Timeline.Refresh();
        TimelineScroll.UpdateLayout();
        TimelineScroll.Offset = new Vector(Math.Max(0,
            from * _project.ZoomPixelsPerSecond - 32), TimelineScroll.Offset.Y);
        UpdateTimelineViewport();
        MarkDirty();
        SetStatus($"Zoomed to {selection.Length} selected clip(s).");
    }

    private static bool ParseEditTime(string? input, out double time)
    {
        time = 0;
        if (string.IsNullOrWhiteSpace(input)) return false;
        if (input.Contains(':') &&
            TimeSpan.TryParse(input.Trim().Replace(',', '.'),
                CultureInfo.InvariantCulture, out var span))
        {
            time = span.TotalSeconds;
            return double.IsFinite(time) && time >= 0;
        }
        return double.TryParse(input, NumberStyles.Float,
            CultureInfo.InvariantCulture, out time) &&
            double.IsFinite(time) && time >= 0;
    }

    private async void PreciseTrim_Click(object? sender, RoutedEventArgs e)
    {
        var target = _project.Clips.FirstOrDefault(c =>
            c.Id == Timeline.SelectedClipId);
        if (target is null)
        {
            SetStatus("Select a clip for precise trimming."); return;
        }
        var sequence = _project.ActiveSequenceId;
        var dialog = new Window
        {
            Title = "Precise clip trim — CrypticVideo",
            Width = 495, Height = 285, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#171B24")
        };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 11 };
        panel.Children.Add(new TextBlock
        {
            Text = $"TRIM: {target.Name}",
            Foreground = Brush.Parse("#E3EFFF"), FontWeight = FontWeight.SemiBold
        });
        panel.Children.Add(new TextBlock
        {
            Text = "Set the new timeline In and Out; linked audio/video stays aligned. " +
                "Clip animations and source offsets are rebased. " +
                "Times may be seconds or hh:mm:ss.fff.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#B5C8DB")
        });
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        var start = new TextBox
        {
            Text = TimeSpan.FromSeconds(target.Start)
                .ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture)
        };
        var end = new TextBox
        {
            Text = TimeSpan.FromSeconds(target.Start + target.Duration)
                .ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture)
        };
        void Field(string name, TextBox box, int col)
        {
            var group = new StackPanel { Spacing = 5 };
            group.Children.Add(new TextBlock
            {
                Text = name, Foreground = Brush.Parse("#D5E0ED")
            });
            group.Children.Add(box);
            Grid.SetColumn(group, col); row.Children.Add(group);
        }
        Field("New In", start, 0); Field("New Out", end, 1);
        panel.Children.Add(row);
        var feedback = new TextBlock { Foreground = Brush.Parse("#F2B4A5") };
        panel.Children.Add(feedback);
        var apply = new Button { Content = "Apply precise trim", HorizontalAlignment =
            HorizontalAlignment.Right };
        apply.Click += (_, _) =>
        {
            if (_project.ActiveSequenceId != sequence ||
                !_project.Clips.Any(c => c.Id == target.Id))
            {
                feedback.Text = "The edited sequence or selection changed."; return;
            }
            if (!ParseEditTime(start.Text, out var from) ||
                !ParseEditTime(end.Text, out var to))
            {
                feedback.Text = "Use seconds or hh:mm:ss.fff timestamps."; return;
            }
            try
            {
                BeginEdit();
                TimelineWorkflowEditing.Trim(_project, target.Id, from, to);
                CommitEdit();
                PausePlayback(); QueueStillPreview();
                Timeline.Refresh();
                dialog.Close();
                SetStatus("Applied frame-aligned precise trim.");
            }
            catch (Exception ex)
            {
                CommitEdit();
                feedback.Text = ex.Message;
            }
        };
        panel.Children.Add(apply);
        dialog.Content = panel;
        await dialog.ShowDialog(this);
    }
}
