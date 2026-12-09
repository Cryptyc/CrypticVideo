using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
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
    private void SourceAnnotationsChanged(MediaAsset asset, SourceMediaSettings next) =>
        CommitSourceSettings(asset, next, "Source annotation edit");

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
            Title = "Source media — " + asset.Name, Width = 780, Height = 850,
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
        Action previewChanged = () => { };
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
        var kinds = Enum.GetValues<StackEffectKind>().Where(k => StackEffectRules.CanApplyToSource(k) &&
            (StackEffectRules.IsAudio(k) ? asset.HasAudio : asset.HasVideo)).ToArray();
        var kind = new ComboBox { ItemsSource = kinds, SelectedIndex = kinds.Length > 0 ? 0 : -1 };
        var amount = new TextBox { Watermark = "Effect amount" };
        var parameterFields = new[] { new TextBox(), new TextBox() };
        var parameterLabels = new[] { new TextBlock(), new TextBlock() };
        void SetParameters(StackEffectKind selected, StackEffect? instance = null)
        {
            for (var i = 0; i < parameterFields.Length; i++)
            {
                var slot = i + 1;
                var range = StackEffectRules.Parameter(selected, slot);
                parameterFields[i].IsVisible = parameterLabels[i].IsVisible = range.HasValue;
                if (range is not { } p) continue;
                parameterLabels[i].Text = p.Label;
                parameterFields[i].Watermark = $"{p.Min:0.###} to {p.Max:0.###} {p.Unit}";
                parameterFields[i].Text = (instance is null ? p.Default :
                    StackEffectRules.ParameterValue(instance, slot)).ToString("R", CultureInfo.InvariantCulture);
            }
        }
        var effectEnabled = new CheckBox { Content = "Enabled", IsChecked = true };
        var list = new ListBox { Height = 110 };
        void RefreshEffects(int index = -1)
        {
            list.ItemsSource = effects.Select(e => $"{StackEffectRules.Label(e.Kind)}  {e.Amount:0.###}" +
                (e.Enabled ? "" : " (bypassed)")).ToArray();
            list.SelectedIndex = index >= 0 && index < effects.Count ? index : -1;
            previewChanged();
        }
        kind.SelectionChanged += (_, _) =>
        {
            if (kind.SelectedItem is not StackEffectKind k) return;
            var range = StackEffectRules.Range(k);
            amount.Watermark = $"{range.Min:0.###} to {range.Max:0.###} {range.Unit}";
            amount.Text = range.Default.ToString("R", CultureInfo.InvariantCulture);
            SetParameters(k);
        };
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0 || list.SelectedIndex >= effects.Count) return;
            var e = effects[list.SelectedIndex];
            kind.SelectedItem = e.Kind;
            amount.Text = e.Amount.ToString("R", CultureInfo.InvariantCulture);
            effectEnabled.IsChecked = e.Enabled;
            SetParameters(e.Kind, e);
        };
        if (kind.SelectedItem is StackEffectKind initial)
        {
            var range = StackEffectRules.Range(initial);
            amount.Text = range.Default.ToString("R", CultureInfo.InvariantCulture);
            amount.Watermark = $"{range.Min:0.###} to {range.Max:0.###} {range.Unit}";
            SetParameters(initial);
        }
        else
        {
            foreach (var field in parameterFields) field.IsVisible = false;
            foreach (var label in parameterLabels) label.IsVisible = false;
        }
        RefreshEffects();
        content.Children.Add(list);
        content.Children.Add(kind);
        content.Children.Add(amount);
        for (var i = 0; i < parameterFields.Length; i++)
        {
            content.Children.Add(parameterLabels[i]);
            content.Children.Add(parameterFields[i]);
        }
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
                k, Read(amount), effectEnabled.IsChecked == true,
                Parameter1: StackEffectRules.Parameter(k, 1) is null ? null : Read(parameterFields[0]),
                Parameter2: StackEffectRules.Parameter(k, 2) is null ? null : Read(parameterFields[1]));
            if (!StackEffectRules.IsValid(e, StackEffectRules.IsAudio(k)) ||
                (!update && effects.Count >= StackEffectRules.MaxPerClip))
            { feedback.Text = "Invalid effect parameters or effect limit reached."; return; }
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
        SourceMediaSettings Draft() => asset.SourceSettings with
            {
                Correction = asset.HasVideo ? new SourceCorrection(Read(exposure), Read(temperature),
                    Read(tint), enabled.IsChecked == true) : null,
                AudioMapping = mapping.SelectedItem is SourceAudioMapping m ? m : SourceAudioMapping.Original,
                Effects = effects.ToArray()
            };
        ActionButton("Apply source settings", () =>
        {
            if (!Current()) { dialog.Close(); return; }
            // Preserve annotations edited from the independent source monitor.
            var next = Draft();
            if (!SourceMediaSettings.IsValid(next, asset.DurationSeconds, asset.HasVideo,
                    asset.HasAudio, asset.AudioChannelLayout))
            { feedback.Text = "Check correction ranges and audio mapping."; return; }
            var audioChanged = !SourceProcessingService.SameAudioProcessing(asset.SourceSettings, next);
            CommitSourceSettings(asset, next, "Source processing edit");
            SetStatus(audioChanged
                ? "Source settings applied. Sampled dialogue noise profiles and loudness matches were cleared; analyse again."
                : "Source settings applied to all timeline instances.");
            dialog.Close();
        });
        ActionButton("Reset all processing", () =>
        {
            exposure.Text = temperature.Text = tint.Text = "0";
            enabled.IsChecked = true;
            mapping.SelectedItem = SourceAudioMapping.Original;
            effects.Clear();
            RefreshEffects();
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
        // Keep comparison visible above the scrolling controls. The draft is
        // rendered in isolation; Apply is the only project mutation.
        var root = new DockPanel { LastChildFill = true };
        if (asset.HasVideo && !asset.IsMissing)
        {
            var preview = new StackPanel { Spacing = 4, Margin = new Thickness(16, 12, 16, 4) };
            var bitmap = new WriteableBitmap(new PixelSize(FfmpegMediaService.PreviewWidth,
                FfmpegMediaService.PreviewHeight), new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
            var image = new Image { Source = bitmap, Stretch = Stretch.Uniform, Height = 245, IsVisible = false };
            preview.Children.Add(new Border { Height = 245, Background = Brush.Parse("#080A0E"), Child = image });
            var position = new Slider { Minimum = 0,
                Maximum = Math.Max(.001, asset.DurationSeconds - 1 / project.FrameRate),
                Value = asset.IsStillImage ? 0 : Math.Min(asset.DurationSeconds * .5,
                    Math.Max(0, asset.DurationSeconds - 1 / project.FrameRate)), IsEnabled = !asset.IsStillImage };
            var compare = new CheckBox { Content = "Before (saved source processing)", IsChecked = false };
            var bypass = new CheckBox { Content = "Bypass all source effects", IsChecked = false };
            var previewStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
            preview.Children.Add(position);
            var switches = new WrapPanel { Children = { compare, bypass } };
            preview.Children.Add(switches);
            preview.Children.Add(previewStatus);
            Avalonia.Controls.DockPanel.SetDock(preview, Dock.Top);
            root.Children.Add(preview);
            CancellationTokenSource? pending = null;
            var gate = new SemaphoreSlim(1, 1);
            var closed = false;
            async Task RenderDraftAsync(RenderSequence snapshot, int frame, CancellationTokenSource request, string label)
            {
                var token = request.Token;
                try
                {
                    await Task.Delay(170, token);
                    await gate.WaitAsync(token);
                    byte[]? pixels;
                    try
                    {
                        pixels = await Task.Run(() => FfmpegTimelinePreviewPlayer.DecodeSourcePreviewAsync(
                            snapshot, frame, token), token);
                    }
                    finally { gate.Release(); }
                    token.ThrowIfCancellationRequested();
                    if (closed || !ReferenceEquals(pending, request) || !Current()) return;
                    if (pixels is null || pixels.Length != FfmpegMediaService.FrameByteCount)
                        throw new InvalidOperationException("Source frame unavailable.");
                    using (var locked = bitmap.Lock())
                    {
                        var stride = FfmpegMediaService.PreviewWidth * 4;
                        for (var y = 0; y < FfmpegMediaService.PreviewHeight; y++)
                            Marshal.Copy(pixels, y * stride, IntPtr.Add(locked.Address, y * locked.RowBytes), stride);
                    }
                    image.IsVisible = true;
                    previewStatus.Text = label + " — isolated source, current sequence colour space";
                }
                catch (OperationCanceledException)
                {
                    if (!closed && ReferenceEquals(pending, request))
                        previewStatus.Text = "Preview timed out; adjust the source position to retry.";
                }
                catch (Exception ex)
                {
                    if (!closed && ReferenceEquals(pending, request))
                        previewStatus.Text = "Preview unavailable: " + ex.Message;
                }
                finally
                {
                    if (ReferenceEquals(pending, request)) pending = null;
                    request.Dispose();
                }
            }
            previewChanged = () =>
            {
                pending?.Cancel();
                pending = null;
                image.IsVisible = false;
                if (closed || !Current()) return;
                var draft = bypass.IsChecked == true ? new SourceMediaSettings() :
                    compare.IsChecked == true ? settings : Draft();
                if (!SourceMediaSettings.IsValid(draft, asset.DurationSeconds, asset.HasVideo,
                    asset.HasAudio, asset.AudioChannelLayout))
                { previewStatus.Text = "Enter valid correction/effect values."; return; }
                try
                {
                    var snapshot = SourceProcessingService.PreviewSequence(asset, draft,
                        project.SequenceSettings, project.ColourSettings, position.Value);
                    var frame = SourceProcessingService.PreviewFrame(snapshot, position.Value);
                    var label = (bypass.IsChecked == true ? "Bypassed" : compare.IsChecked == true ? "Before" : "Draft") +
                        $" • {snapshot.Clips[0].SourceIn + frame / snapshot.FramesPerSecond:0.###}s";
                    var request = new CancellationTokenSource();
                    request.CancelAfter(TimeSpan.FromSeconds(30));
                    pending = request;
                    previewStatus.Text = "Rendering " + label + "…";
                    _ = RenderDraftAsync(snapshot, frame, request, label);
                }
                catch (Exception ex) { previewStatus.Text = ex.Message; }
            };
            exposure.TextChanged += (_, _) => previewChanged();
            temperature.TextChanged += (_, _) => previewChanged();
            tint.TextChanged += (_, _) => previewChanged();
            enabled.IsCheckedChanged += (_, _) => previewChanged();
            mapping.SelectionChanged += (_, _) => previewChanged();
            position.ValueChanged += (_, _) => previewChanged();
            compare.IsCheckedChanged += (_, _) => previewChanged();
            bypass.IsCheckedChanged += (_, _) => previewChanged();
            dialog.Closed += (_, _) =>
            {
                closed = true;
                pending?.Cancel();
                pending = null;
                image.Source = null;
                bitmap.Dispose();
            };
            previewChanged();
        }
        root.Children.Add(new ScrollViewer { Content = content });
        dialog.Content = root;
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
                return SourceReplacementPolicy.Problem(project, asset, replacement);
            }
            if (Problem() is { } problem) throw new InvalidOperationException(problem);
            var answer = await AskAsync("Replace source media",
                "Every instance of this asset will use the new file, keeping edits and source annotations. An unverified recording replacement clears the old transcript; source undo restores it. " +
                "The source file is not modified. Undo/redo source edits from the Edit menu. Timeline undo/redo stops at the first incompatible snapshot; unsafe clipboard entries are removed.",
                "Replace", "Cancel");
            if (answer != "Replace" || !ReferenceEquals(project, _project) || !project.Media.Contains(asset)) return;
            if (Problem() is { } changed) throw new InvalidOperationException(changed);
            var updated = MediaLibraryService.WithRelinkedFile(asset, replacement);
            CommitSourceReplacement(asset, updated, stamp);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Source replacement failed", ex);
            await ShowMessageAsync("Source replacement failed", ex.Message);
        }
    }
}
