using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Multi-clip attribute workflows share timeline selection, preview
/// invalidation and the normal single-step undo history.</summary>
public partial class MainWindow
{
    private ClipAttributeSnapshot? _attributeClipboard;

    private TimelineClip[] AttributeTargets() =>
        Timeline.SelectedClipIds.Distinct(StringComparer.Ordinal)
            .Select(id => _project.Clips.FirstOrDefault(clip => clip.Id == id))
            .OfType<TimelineClip>().ToArray();

    private void CopyAttributes_Click(object? sender, RoutedEventArgs e)
    {
        var source = SelectedClip();
        if (source is null)
        {
            SetStatus("Select the source clip before copying its attributes.");
            return;
        }
        _attributeClipboard = ClipAttributeSnapshot.Capture(source, _project.Media.FirstOrDefault(m => m.Id == source.MediaId));
        SetStatus($"Copied effects and attributes from {source.Name}. " +
            "Select destination clips and use Paste Attributes (Ctrl+Shift+V).");
    }

    private static readonly (ClipAttributeKinds Kind, string Label)[] AttributeChoices =
    {
        (ClipAttributeKinds.Transform, "Transform & motion keyframes (rotation, zoom, position, fit)"),
        (ClipAttributeKinds.Colour, "Base colour grade & style"),
        (ClipAttributeKinds.VideoFilters, "Ordered video filters & amount animation"),
        (ClipAttributeKinds.Composite, "Opacity, blend mode & adjustment strength"),
        (ClipAttributeKinds.Masks, "Masks, tracking & roto keys"),
        (ClipAttributeKinds.Keying, "Chroma / luma key settings"),
        (ClipAttributeKinds.Audio, "Audio level, dialogue cleanup & volume keyframes"),
        (ClipAttributeKinds.AudioFilters, "Audio filters & amount animation"),
        (ClipAttributeKinds.Transitions, "Transition style, duration & easing")
    };

    private void PasteAttributes_Click(object? sender, RoutedEventArgs e)
    {
        if (_attributeClipboard is not { } clipboard)
        {
            SetStatus("Copy Attributes from a source clip first (Ctrl+Shift+C).");
            return;
        }
        var targets = AttributeTargets();
        if (targets.Length == 0)
        {
            SetStatus("Select one or more destination clips first.");
            return;
        }
        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var ids = targets.Select(c => c.Id).ToArray();
        var supported = targets.Aggregate(ClipAttributeKinds.None,
            (current, target) => current |
                ClipAttributeEditing.Compatible(clipboard, target));

        var window = AttributeDialog("Paste Attributes", 590, 625);
        var body = DialogBody("PASTE CLIP ATTRIBUTES",
            $"Source: {clipboard.SourceName}  •  Destination selection: {ids.Length} clip(s)",
            "Select which groups to replace. Motion and effect keyframes scale to each " +
            "destination's duration. Source media, trims, timing, links and titles are preserved.");
        var options = new List<(ClipAttributeKinds Kind, CheckBox Control)>();
        foreach (var (kind, label) in AttributeChoices)
        {
            if (!ClipAttributeEditing.Available(clipboard.Values).HasFlag(kind))
                continue;
            var enabled = supported.HasFlag(kind);
            var check = new CheckBox
            {
                Content = label,
                IsChecked = enabled,
                IsEnabled = enabled,
                Foreground = enabled ? EditorTheme.Text : EditorTheme.Muted,
                Margin = new Thickness(2, 3)
            };
            options.Add((kind, check));
            body.Children.Add(check);
        }
        body.Children.Add(DialogHint("Unavailable groups are greyed out. Locked tracks and " +
            "incompatible destinations are skipped. Paste is one undo step."));
        var feedback = DialogFeedback();
        body.Children.Add(feedback);
        var footer = DialogActions();
        var cancel = DialogButton("Cancel", () => window.Close());
        var apply = DialogButton("Paste to selected clips", () =>
        {
            if (!ReferenceEquals(_project, project) ||
                project.ActiveSequenceId != sequenceId)
            {
                feedback.Text = "The active project or sequence changed. Reopen Paste Attributes.";
                return;
            }
            var groups = options.Where(option => option.Control.IsChecked == true)
                .Aggregate(ClipAttributeKinds.None,
                    (current, option) => current | option.Kind);
            if (groups == ClipAttributeKinds.None)
            {
                feedback.Text = "Choose at least one attribute group."; return;
            }

            var changed = 0;
            var locked = 0;
            var incompatible = 0;
            var invalid = 0;
            BeginEdit();
            try
            {
                foreach (var id in ids)
                {
                    var target = project.Clips.FirstOrDefault(c => c.Id == id);
                    if (target is null) { incompatible++; continue; }
                    if (project.LockedTracks[target.TrackIndex]) { locked++; continue; }
                    var perTargetGroups = groups;
                    // Keying is supported only for moving video footage,
                    // never a still image or missing/offline video asset.
                    if (perTargetGroups.HasFlag(ClipAttributeKinds.Keying) &&
                        project.Media.FirstOrDefault(m => m.Id == target.MediaId)
                            is not { HasVideo: true, IsStillImage: false })
                        perTargetGroups &= ~ClipAttributeKinds.Keying;
                    if ((ClipAttributeEditing.Compatible(clipboard, target) &
                        perTargetGroups) == ClipAttributeKinds.None)
                    { incompatible++; continue; }
                    try
                    {
                        var safeClipboard = clipboard.ForTarget(project.Media.FirstOrDefault(m => m.Id == target.MediaId));
                        if (ClipAttributeEditing.Paste(safeClipboard, target, perTargetGroups))
                            changed++;
                    }
                    catch (InvalidOperationException)
                    {
                        invalid++; // Mask/automation validation is before clip mutation.
                    }
                }
                CommitEdit();
            }
            catch (Exception ex)
            {
                RollBackAttributeEdit();
                feedback.Text = "Paste cancelled: " + ex.Message;
                return;
            }
            var result = $"Pasted attributes onto {changed} clip(s). " +
                $"Skipped: {locked} locked, {incompatible} incompatible, " +
                $"{invalid} invalid settings. Sampled analysis and tracking are retained only for the matching source generation.";
            if (changed > 0) RefreshAfterBatchAttributes();
            SetStatus(result);
            feedback.Text = result;
            if (changed > 0) window.Close();
        });
        footer.Children.Add(cancel);
        footer.Children.Add(apply);
        body.Children.Add(footer);
        window.Content = new ScrollViewer { Content = body };
        _ = window.ShowDialog(this);
    }

    private void BatchEffects_Click(object? sender, RoutedEventArgs e)
    {
        var targets = AttributeTargets();
        if (targets.Length == 0)
        {
            SetStatus("Select one or more timeline clips to batch edit effects.");
            return;
        }
        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var ids = targets.Select(c => c.Id).ToArray();
        var available = Enum.GetValues<StackEffectKind>()
            .Where(kind => targets.Any(c => ClipAttributeEditing.CanBatch(c, kind)))
            .ToArray();
        if (available.Length == 0)
        {
            SetStatus("Select audio or video clips that support stacked effects.");
            return;
        }

        var window = AttributeDialog("Batch Effect Editing", 550, 500);
        var body = DialogBody("BATCH EFFECT EDITING",
            $"{ids.Length} clip(s) selected",
            "Apply the same filter operation to every compatible unlocked clip. " +
            "An operation affects all instances of the chosen filter kind.");
        body.Children.Add(DialogHint("FILTER KIND"));
        var kinds = new ComboBox
        {
            ItemsSource = available.Select(StackEffectRules.Label).ToArray(),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(kinds);
        body.Children.Add(DialogHint("BATCH OPERATION"));
        var operations = new[]
        {
            "Add another filter instance",
            "Replace all instances with one filter",
            "Set amount (remove amount keyframes)",
            "Enable all matching instances",
            "Disable all matching instances",
            "Remove all matching instances"
        };
        var operation = new ComboBox
        {
            ItemsSource = operations, SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(operation);
        body.Children.Add(DialogHint("FILTER AMOUNT"));
        var amount = new TextBox { Width = 140 };
        var valueHelp = DialogHint("");
        var valueLine = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 12,
            Children = { amount, valueHelp }
        };
        body.Children.Add(valueLine);
        void RefreshValue()
        {
            var selected = available[Math.Max(0, kinds.SelectedIndex)];
            var range = StackEffectRules.Range(selected);
            amount.Text = range.Default.ToString("0.###", CultureInfo.InvariantCulture);
            valueHelp.Text = $"Range {range.Min:0.###} to {range.Max:0.###} {range.Unit}";
            valueLine.IsVisible = operation.SelectedIndex <= 2;
        }
        kinds.SelectionChanged += (_, _) => RefreshValue();
        operation.SelectionChanged += (_, _) => valueLine.IsVisible =
            operation.SelectedIndex <= 2;
        RefreshValue();
        body.Children.Add(DialogHint("Effects are copied as independent instances. " +
            "Existing animation is preserved except when setting a fixed amount."));
        var feedback = DialogFeedback();
        body.Children.Add(feedback);

        var footer = DialogActions();
        footer.Children.Add(DialogButton("Cancel", () => window.Close()));
        footer.Children.Add(DialogButton("Apply to selection", () =>
        {
            if (!ReferenceEquals(_project, project) ||
                project.ActiveSequenceId != sequenceId)
            {
                feedback.Text = "The active sequence changed. Reopen Batch Effects.";
                return;
            }
            if (kinds.SelectedIndex < 0 || operation.SelectedIndex < 0) return;
            var kind = available[kinds.SelectedIndex];
            var action = (BatchEffectAction)operation.SelectedIndex;
            var range = StackEffectRules.Range(kind);
            var value = range.Default;
            if (action is BatchEffectAction.Add or BatchEffectAction.ReplaceKind or
                BatchEffectAction.SetAmount)
            {
                if (!double.TryParse(amount.Text, NumberStyles.Float,
                    CultureInfo.CurrentCulture, out value) &&
                    !double.TryParse(amount.Text, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out value) ||
                    !double.IsFinite(value) || value < range.Min || value > range.Max)
                {
                    feedback.Text = $"Enter a value between {range.Min:0.###} and " +
                        $"{range.Max:0.###} {range.Unit}.";
                    return;
                }
            }

            var changed = 0;
            var locked = 0;
            var incompatible = 0;
            var unchanged = 0;
            BeginEdit();
            try
            {
                foreach (var id in ids)
                {
                    var clip = project.Clips.FirstOrDefault(c => c.Id == id);
                    if (clip is null) { incompatible++; continue; }
                    if (project.LockedTracks[clip.TrackIndex]) { locked++; continue; }
                    if (!ClipAttributeEditing.CanBatch(clip, kind))
                    {
                        incompatible++; continue;
                    }
                    if (ClipAttributeEditing.ApplyBatch(clip, kind, action, value))
                        changed++;
                    else unchanged++;
                }
                CommitEdit();
            }
            catch (Exception ex)
            {
                RollBackAttributeEdit();
                feedback.Text = "Batch edit cancelled: " + ex.Message;
                return;
            }
            var message = $"{operations[(int)action]}: updated {changed} clip(s). " +
                $"Skipped: {locked} locked, {incompatible} incompatible, " +
                $"{unchanged} unchanged or at filter limit.";
            if (changed > 0) RefreshAfterBatchAttributes();
            feedback.Text = message;
            SetStatus(message);
            if (changed > 0) window.Close();
        }));
        body.Children.Add(footer);
        window.Content = new ScrollViewer { Content = body };
        _ = window.ShowDialog(this);
    }

    private void RollBackAttributeEdit()
    {
        if (_pendingEdit is { } previous)
        {
            _pendingEdit = null;
            _effectHistoryTimer.Stop();
            RestoreTimelineState(previous, restoreSelection: true);
        }
        RefreshClipViews();
    }

    private void RefreshAfterBatchAttributes()
    {
        PausePlayback();
        _seekCancellation?.Cancel();
        _seekBurstActive = false;
        _stillCache.Clear();
        _viewerDisplayedFrameValid = false;
        UpdateViewerTransformOverlay();
        UpdateMaskOverlay();
        QueueStillPreview();
    }

    private static Window AttributeDialog(string name, double width, double height) =>
        new()
        {
            Title = name + " — CrypticVideo",
            Width = width, Height = height,
            MinWidth = 460, MinHeight = 350,
            Background = EditorTheme.Canvas,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };

    private static StackPanel DialogBody(string heading, string selection, string details) =>
        new()
        {
            Margin = new Thickness(20), Spacing = 11,
            Children =
            {
                new TextBlock
                {
                    Text = heading, FontSize = 18, FontWeight = FontWeight.Bold,
                    Foreground = EditorTheme.Text
                },
                new TextBlock
                {
                    Text = selection, FontWeight = FontWeight.SemiBold,
                    Foreground = EditorTheme.Positive,
                    TextWrapping = TextWrapping.Wrap
                },
                new TextBlock
                {
                    Text = details, Foreground = EditorTheme.Secondary,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };

    private static TextBlock DialogHint(string text) => new()
    {
        Text = text, FontSize = 12,
        Foreground = EditorTheme.Secondary,
        TextWrapping = TextWrapping.Wrap
    };

    private static TextBlock DialogFeedback() => new()
    {
        Foreground = EditorTheme.Positive,
        TextWrapping = TextWrapping.Wrap, MinHeight = 25
    };

    private static StackPanel DialogActions() => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 10,
        HorizontalAlignment = HorizontalAlignment.Right
    };

    private static Button DialogButton(string text, Action callback)
    {
        var button = new Button { Content = text, Padding = new Thickness(12, 7) };
        button.Click += (_, _) => callback();
        return button;
    }
}
