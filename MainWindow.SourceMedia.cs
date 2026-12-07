using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private void SourceAnnotationsChanged()
    {
        MarkDocumentDirty();
        RefreshMediaBin();
    }

    private async Task OpenSourceWorkflowAsync()
    {
        var selected = SelectedMediaAssets();
        if (selected.Count != 1) { SetStatus("Select exactly one source asset."); return; }
        var project = _project;
        var asset = selected[0];
        bool Current() => ReferenceEquals(project, _project) && project.Media.Contains(asset);
        var settings = asset.SourceSettings;
        var correction = settings.Correction ?? new SourceCorrection();
        var dialog = new Window
        {
            Title = "Source media — " + asset.Name, Width = 610, Height = 640,
            MinWidth = 420, MinHeight = 350, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#192335")
        };
        var content = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        content.Children.Add(new TextBlock { Text = asset.FilePath, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock
        {
            Text = "Source corrections are inherited by every timeline instance, including nested sequences. " +
                "Clip-local effects remain editable and are applied afterwards. Corrections use the software colour pipeline.",
            TextWrapping = TextWrapping.Wrap
        });
        var enabled = new CheckBox { Content = "Enable source correction", IsChecked = correction.Enabled, IsEnabled = asset.HasVideo };
        content.Children.Add(enabled);
        TextBox NumberField(string label, double value)
        {
            content.Children.Add(new TextBlock { Text = label });
            var box = new TextBox { Text = value.ToString("R", CultureInfo.InvariantCulture), IsEnabled = asset.HasVideo };
            content.Children.Add(box);
            return box;
        }
        var exposure = NumberField("Exposure (−2 to +2 stops)", correction.Exposure);
        var temperature = NumberField("Temperature (−1 to +1)", correction.Temperature);
        var tint = NumberField("Tint (−1 to +1)", correction.Tint);
        var mappings = Enum.GetValues<SourceAudioMapping>().Where(m =>
            SourceMediaSettings.SupportsMapping(asset.HasAudio, asset.AudioChannelLayout, m)).ToArray();
        var mapping = new ComboBox { ItemsSource = mappings, SelectedItem = settings.AudioMapping,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        content.Children.Add(new TextBlock { Text = "Audio channel mapping (first stereo stream)" });
        content.Children.Add(mapping);
        content.Children.Add(new TextBlock { Text = mappings.Length == 1
            ? "Original layout retained. Remapping requires a confirmed stereo layout."
            : "Swap stereo channels or duplicate the left/right channel to both output channels.",
            TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = "Camera metadata", FontWeight = FontWeight.Bold });
        content.Children.Add(new TextBlock { Text = asset.Camera.ToString().Length == 0
            ? "No recognised camera tags reported." : asset.Camera.ToString(), TextWrapping = TextWrapping.Wrap });
        var feedback = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#FFBB99") };
        content.Children.Add(new TextBlock { Text = "Source effect stack (static, ordered)", FontWeight = FontWeight.Bold });
        var effects = settings.EffectList.ToList();
        var kinds = Enum.GetValues<StackEffectKind>().Where(k => k != StackEffectKind.ColourLook &&
            (StackEffectRules.IsAudio(k) ? asset.HasAudio : asset.HasVideo)).ToArray();
        var kind = new ComboBox { ItemsSource = kinds, SelectedIndex = kinds.Length > 0 ? 0 : -1 };
        var amount = new TextBox { Watermark = "Effect amount" };
        var effectEnabled = new CheckBox { Content = "Enabled", IsChecked = true };
        var list = new ListBox { Height = 110 };
        void RefreshEffects(int index = -1)
        {
            list.ItemsSource = effects.Select(e => $"{StackEffectRules.Label(e.Kind)}  {e.Amount:0.###}" +
                (e.Enabled ? "" : " (bypassed)")).ToArray();
            list.SelectedIndex = index >= 0 && index < effects.Count ? index : -1;
        }
        kind.SelectionChanged += (_, _) =>
        {
            if (kind.SelectedItem is not StackEffectKind k) return;
            var range = StackEffectRules.Range(k);
            amount.Watermark = $"{range.Min:0.###} to {range.Max:0.###} {range.Unit}";
            amount.Text = range.Default.ToString("R", CultureInfo.InvariantCulture);
        };
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= effects.Count) return;
            var e = effects[list.SelectedIndex];
            kind.SelectedItem = e.Kind;
            amount.Text = e.Amount.ToString("R", CultureInfo.InvariantCulture);
            effectEnabled.IsChecked = e.Enabled;
        };
        if (kind.SelectedItem is StackEffectKind initial)
        {
            var range = StackEffectRules.Range(initial);
            amount.Text = range.Default.ToString("R", CultureInfo.InvariantCulture);
            amount.Watermark = $"{range.Min:0.###} to {range.Max:0.###} {range.Unit}";
        }
        RefreshEffects();
        content.Children.Add(list);
        content.Children.Add(kind);
        content.Children.Add(amount);
        content.Children.Add(effectEnabled);
        var fxActions = new WrapPanel { Orientation = Orientation.Horizontal };
        void FxButton(string label, Action action)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 4) };
            button.Click += (_, _) => action();
            fxActions.Children.Add(button);
        }
        void WriteEffect(bool update)
        {
            var index = list.SelectedIndex;
            if (kind.SelectedItem is not StackEffectKind k ||
                (update && (index < 0 || index >= effects.Count))) return;
            var e = new StackEffect(update ? effects[index].Id : Guid.NewGuid().ToString("N"),
                k, Read(amount), effectEnabled.IsChecked == true);
            if (!StackEffectRules.IsValid(e, StackEffectRules.IsAudio(k)) ||
                (!update && effects.Count >= StackEffectRules.MaxPerClip))
            { feedback.Text = "Invalid amount or effect limit reached."; return; }
            if (update) effects[index] = e;
            else { effects.Add(e); index = effects.Count - 1; }
            RefreshEffects(index);
            feedback.Text = "";
        }
        FxButton("Add", () => WriteEffect(false));
        FxButton("Update selected", () => WriteEffect(true));
        FxButton("Remove", () =>
        {
            var i = list.SelectedIndex;
            if (i < 0 || i >= effects.Count) return;
            effects.RemoveAt(i); RefreshEffects(Math.Min(i, effects.Count - 1));
        });
        void MoveEffect(int delta)
        {
            var i = list.SelectedIndex;
            var j = i + delta;
            if (i < 0 || i >= effects.Count || j < 0 || j >= effects.Count) return;
            (effects[i], effects[j]) = (effects[j], effects[i]); RefreshEffects(j);
        }
        FxButton("Up", () => MoveEffect(-1));
        FxButton("Down", () => MoveEffect(1));
        content.Children.Add(fxActions);
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        void ActionButton(string label, Action action)
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 6, 5) };
            button.Click += (_, _) => action();
            actions.Children.Add(button);
        }
        static double Read(TextBox box) => double.TryParse(box.Text, NumberStyles.Float,
            CultureInfo.InvariantCulture, out var n) ? n : double.NaN;
        ActionButton("Apply source settings", () =>
        {
            if (!Current()) { dialog.Close(); return; }
            // Preserve any annotations added from the source monitor while this dialog was open.
            var next = asset.SourceSettings with
            {
                Correction = asset.HasVideo ? new SourceCorrection(Read(exposure), Read(temperature),
                    Read(tint), enabled.IsChecked == true) : null,
                AudioMapping = mapping.SelectedItem is SourceAudioMapping m ? m : SourceAudioMapping.Original,
                Effects = effects.ToArray()
            };
            if (!SourceMediaSettings.IsValid(next, asset.DurationSeconds, asset.HasVideo,
                    asset.HasAudio, asset.AudioChannelLayout))
            { feedback.Text = "Check correction ranges and audio mapping."; return; }
            PausePlayback();
            var audioChanged = !SourceProcessingService.SameAudioProcessing(asset.SourceSettings, next);
            if (audioChanged)
            {
                _dialogueAnalysisCancellation?.Cancel();
                CommitEdit();
                foreach (var clip in project.Sequences.SelectMany(s => s.Clips).Where(c => c.MediaId == asset.Id))
                    if (SourceProcessingService.HasSampledAnalysis(clip.DialogueCleanup))
                        clip.DialogueCleanup = SourceProcessingService.ClearSampledAnalysis(clip.DialogueCleanup);
            }
            asset.SourceSettings = next;
            _stillCache.Clear();
            MarkDirty();
            QueueStillPreview();
            SetStatus(audioChanged
                ? "Source settings applied. Sampled dialogue noise profiles and loudness matches were cleared; analyse again."
                : "Source settings applied to all timeline instances.");
            dialog.Close();
        });
        ActionButton("Reset correction fields", () =>
        {
            exposure.Text = temperature.Text = tint.Text = "0";
            enabled.IsChecked = true;
            mapping.SelectedItem = SourceAudioMapping.Original;
        });
        ActionButton("Markers / subclips", () =>
        {
            if (!Current()) { dialog.Close(); return; }
            dialog.Close("monitor");
        });
        ActionButton("Find clip usage", () => { if (Current()) dialog.Close("usage"); });
        ActionButton("Replace source…", () => { if (Current()) dialog.Close("replace"); });
        ActionButton("Cancel", () => dialog.Close());
        content.Children.Add(actions);
        content.Children.Add(feedback);
        dialog.Content = new ScrollViewer { Content = content };
        var result = await dialog.ShowDialog<string?>(this);
        if (!Current()) return;
        if (result == "monitor")
        {
            SourceRecord_Click(null, new Avalonia.Interactivity.RoutedEventArgs());
            _sourceWindow?.Refresh(asset);
        }
        if (result == "usage") await ShowSourceUsageAsync(asset);
        if (result == "replace") await ReplaceSourceAssetAsync(asset);
    }

    private async Task ShowSourceUsageAsync(MediaAsset asset)
    {
        var project = _project;
        var uses = project.Sequences.SelectMany(sequence => sequence.Clips
            .Where(c => c.MediaId == asset.Id)
            .Select(c => (Sequence: sequence, Clip: c)))
            .OrderBy(x => x.Sequence.Name).ThenBy(x => x.Clip.Start).ToArray();
        var angles = project.Sequences.SelectMany(sequence => sequence.MulticamGroups
            .Where(g => g.AudioMediaId == asset.Id || g.Angles.Any(a => a.MediaId == asset.Id))
            .Select(g => sequence.Name + " • " + g.Name)).ToArray();
        var dialog = new Window
        {
            Title = "Usage — " + asset.Name, Width = 650, Height = 430,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#192335")
        };
        var list = new ListBox
        {
            Height = 230,
            ItemsSource = uses.Select(x => $"{x.Sequence.Name} • {x.Sequence.Tracks[x.Clip.TrackIndex].Name} • " +
                $"{x.Clip.Start:0.###}s • {x.Clip.Name}").ToArray(),
            SelectedIndex = uses.Length == 0 ? -1 : 0
        };
        var jump = new Button { Content = "Go to selected clip", IsEnabled = uses.Length > 0 };
        jump.Click += (_, _) => dialog.Close(list.SelectedIndex);
        var cancel = new Button { Content = "Close" };
        cancel.Click += (_, _) => dialog.Close(-1);
        dialog.Content = new StackPanel
        {
            Spacing = 8, Margin = new Thickness(16),
            Children =
            {
                new TextBlock { Text = $"{uses.Length} timeline instances across all sequences." },
                list,
                new TextBlock { Text = angles.Length == 0 ? "No multicam definitions." :
                    "Multicam references: " + string.Join("; ", angles), TextWrapping = TextWrapping.Wrap },
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { jump, cancel } }
            }
        };
        var index = await dialog.ShowDialog<int?>(this);
        if (!index.HasValue || index.Value < 0 || index.Value >= uses.Length ||
            !ReferenceEquals(project, _project)) return;
        var target = uses[index.Value];
        if (!project.Sequences.Contains(target.Sequence) || !target.Sequence.Clips.Contains(target.Clip)) return;
        SwitchToSequence(target.Sequence.Id);
        Timeline.SelectClips(new[] { target.Clip.Id }, target.Clip.Id);
        SeekTo(target.Clip.Start);
        UpdateInspector();
        SetStatus("Located " + target.Clip.Name + " in " + target.Sequence.Name + ".");
    }

    private async Task ReplaceSourceAssetAsync(MediaAsset asset)
    {
        var project = _project;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Replace every instance of " + asset.Name, AllowMultiple = false
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var stamp = MediaSourceFileStamp.Capture(path);
            var replacement = await FfmpegMediaService.ProbeAsync(path);
            if (!ReferenceEquals(project, _project) || !project.Media.Contains(asset)) return;
            if (string.Equals(Path.GetFullPath(asset.FilePath), Path.GetFullPath(replacement.FilePath),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Choose a different source file.");
            string? Problem()
            {
                if (!stamp.Matches(replacement.FilePath)) return "Replacement changed since inspection; choose it again.";
                // Conservative: require the entire original source span, not just
                // the active sequence, so prior trims and undo snapshots remain valid.
                if (!MediaLibraryService.IsSuitableReplacement(asset, replacement, asset.DurationSeconds) ||
                    replacement.DurationSeconds < asset.DurationSeconds ||
                    replacement.RotationDegrees != asset.RotationDegrees)
                    return "Replacement must retain compatible streams, dimensions, frame rate, rotation and the full original duration.";
                if (project.Media.Any(m => m.Id != asset.Id &&
                    string.Equals(m.FilePath, replacement.FilePath, StringComparison.OrdinalIgnoreCase)))
                    return "That file already belongs to another media ID.";
                if (project.Sequences.Any(s => s.MulticamGroups.Any(g =>
                    g.AudioMediaId == asset.Id || g.Angles.Any(a => a.MediaId == asset.Id))))
                    return "Multicam replacements require explicit angle re-conform.";
                if (project.Sequences.Any(s => s.Clips.Any(c => c.MediaId == asset.Id &&
                    (c.Stabilization.Enabled || c.Masks.Count > 0 ||
                     c.DialogueCleanup.NoiseBands is not null || Math.Abs(c.DialogueCleanup.LoudnessMatchGainDb) > 1e-6))))
                    return "Remove source-dependent stabilization, masks and sampled dialogue analysis before replacement.";
                if (project.Sequences.Any(s => s.Clips.Any(c => c.MediaId == asset.Id &&
                    (c.TrackIndex < 0 || c.TrackIndex >= s.Tracks.Count || c.TrackIndex >= s.LockedTracks.Length || s.LockedTracks[c.TrackIndex]))))
                    return "Unlock all affected tracks before replacement.";
                return null;
            }
            if (Problem() is { } problem) throw new InvalidOperationException(problem);
            var answer = await AskAsync("Replace source media",
                "Every instance of this asset will use the new file, keeping edits and source annotations. " +
                "The source file is not modified. This project-level operation is not timeline-undoable and clears timeline undo/redo histories.",
                "Replace", "Cancel");
            if (answer != "Replace" || !ReferenceEquals(project, _project) || !project.Media.Contains(asset)) return;
            if (Problem() is { } changed) throw new InvalidOperationException(changed);
            PausePlayback();
            CommitEdit();
            _maskTrackingCancellation?.Cancel();
            _stabilizationCancellation?.Cancel();
            _dialogueAnalysisCancellation?.Cancel();
            var index = project.Media.IndexOf(asset);
            var updated = MediaLibraryService.WithRelinkedFile(asset, replacement);
            project.Media[index] = updated;
            // History snapshots may contain source-dependent analysis. Do not
            // allow an undo into tracking data for a different physical file.
            _editHistory.Clear();
            _sequenceHistories.Clear();
            _clipClipboard = Array.Empty<TimelineClipState>();
            _timelineMediaCache.Clear();
            _stillCache.Clear();
            _sourceWindow?.Refresh(updated);
            if (_mediaList is not null) _mediaList.SelectedItem = updated;
            MarkDirty();
            QueueStillPreview();
            SetStatus("Replaced source for all instances: " + updated.Name);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Source replacement failed", ex);
            await ShowMessageAsync("Source replacement failed", ex.Message);
        }
    }
}
