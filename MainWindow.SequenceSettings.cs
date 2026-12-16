using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Per-sequence canvas resolution and timebase. Settings are part of the
/// sequence's undo snapshot; changing the frame rate conforms clip edges,
/// markers and the playhead to the new frame grid in the same edit.
/// </summary>
public partial class MainWindow
{
    private sealed record SequenceSettingsResult(string Name, SequenceSettings Settings);

    /// <summary>Toolbar summary and viewer overlays for the active canvas.</summary>
    private void UpdateSequenceSettingsDisplay()
    {
        var settings = _project.SequenceSettings;
        if (_maskOverlay is not null)
        {
            _maskOverlay.CanvasAspect = settings.AspectRatio;
            _maskOverlay.InvalidateVisual();
        }
        if (_keyColorPicker is not null) _keyColorPicker.CanvasAspect = settings.AspectRatio;
        UpdateViewerTransformOverlay();
        if (SequenceSettingsLabel is null) return;
        SequenceSettingsLabel.Text = $"{settings.Width} × {settings.Height}   ·   " +
            settings.FrameRate.Label + (settings.UsesDropFrame ? " DF" : "");
    }

    private async void SequenceSettings_Click(object? sender, RoutedEventArgs e)
    {
        var sequence = _project.ActiveSequence;
        var result = await PromptSequenceSettingsAsync("Sequence settings",
            sequence.Name, sequence.Settings, sequence.Clips.Count > 0);
        if (result is null) return;
        var renamed = result.Name != sequence.Name;
        if (renamed)
        {
            sequence.Name = result.Name;
            RefreshSequencePicker();
            MarkDirty();
        }
        if (result.Settings == sequence.Settings)
        {
            if (renamed) SetStatus($"Renamed sequence to {result.Name}.");
            return;
        }
        ApplySequenceSettings(result.Settings);
    }

    private void ApplySequenceSettings(SequenceSettings settings)
    {
        if (!SequenceSettings.IsValid(settings)) return;
        // Do not commit a new frame lattice that makes an existing
        // authored composition impossible to schedule or reload.
        try
        {
            foreach (var clip in _project.ActiveSequence.Clips)
                if (clip.Title is { Composition: { } composition } title)
                    MotionCompositionService.PlanValidated(title with { Composition = null },
                        composition.Settings, composition.SourceDuration, settings.FrameRate.Value, composition.ExitDuration);
        }
        catch (InvalidDataException ex)
        {
            SetStatus("Sequence frame rate cannot be applied: " + ex.Message);
            return;
        }
        PausePlayback();
        var previous = _project.SequenceSettings;
        BeginEdit();
        if (previous.FrameRate != settings.FrameRate)
            ConformSequenceToFrameRate(_project.ActiveSequence, settings.FrameRate);
        _project.SequenceSettings = settings;
        CommitEdit();
        OnSequenceSettingsChanged();
        SetStatus($"Sequence {_project.ActiveSequence.Name}: {settings.Summary}." +
            (previous.FrameRate != settings.FrameRate
                ? " Clip edges and markers were snapped to the new frame grid (undoable)."
                : ""));
    }

    /// <summary>
    /// Snap timeline positions to the new frame grid. Snapping both edges
    /// with the same monotonic function keeps adjacent clips touching and
    /// never makes non-overlapping clips overlap. Source in-points stay in
    /// source time and are not changed.
    /// </summary>
    private static void ConformSequenceToFrameRate(EditorSequence sequence,
        SequenceFrameRate rate)
    {
        var frame = 1.0 / rate.Value;
        foreach (var clip in sequence.Clips)
        {
            var start = SequenceTimecode.SnapSeconds(clip.Start, rate);
            var end = SequenceTimecode.SnapSeconds(clip.Start + clip.Duration, rate);
            clip.Start = start;
            clip.Duration = Math.Max(frame, end - start);
        }
        for (var i = 0; i < sequence.Markers.Count; i++)
            sequence.Markers[i] = sequence.Markers[i] with
            {
                Time = SequenceTimecode.SnapSeconds(sequence.Markers[i].Time, rate)
            };
        sequence.PlayheadSeconds = SequenceTimecode.SnapSeconds(sequence.PlayheadSeconds, rate);
    }

    /// <summary>Refresh everything that depends on the active canvas or timebase.</summary>
    private void OnSequenceSettingsChanged()
    {
        PausePlayback();
        _seekCancellation?.Cancel();
        _stillCache.Clear();
        _lastScopeFrame = -1;
        _videoScopes?.Reset();
        UpdateSequenceSettingsDisplay();
        Timeline.Refresh();
        UpdateTimecode();
        UpdateInspector();
        // The transaction already published the content/render revision.
        QueueStillPreview();
    }

    private (int Width, int Height, double Fps)? SuggestedSourceFormat()
    {
        var media = SelectedMediaAssets().FirstOrDefault(asset =>
                asset.HasVideo && !asset.IsStillImage && asset.Width > 0) ??
            _project.Clips.Where(clip => !clip.IsAudio && clip.MediaId is { Length: > 0 })
                .OrderBy(clip => clip.Start)
                .Select(clip => _project.Media.FirstOrDefault(asset => asset.Id == clip.MediaId))
                .FirstOrDefault(asset => asset is { HasVideo: true, IsStillImage: false, Width: > 0 });
        if (media is null) return null;
        var rotated = Math.Abs(media.RotationDegrees) % 180 == 90;
        var fps = media.NominalFramesPerSecond > 0 ? media.NominalFramesPerSecond : media.FramesPerSecond;
        return (rotated ? media.Height : media.Width, rotated ? media.Width : media.Height, fps);
    }

    private async Task<SequenceSettingsResult?> PromptSequenceSettingsAsync(string title,
        string name, SequenceSettings initial, bool hasClips)
    {
        var dialog = new Window
        {
            Title = title, Width = 500, SizeToContent = SizeToContent.Height,
            MinWidth = 420, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var muted = Brush.Parse("#B3C4D9");
        var nameBox = new TextBox { Text = name, MaxLength = 128 };

        const string customLabel = "Custom…";
        var presetLabels = SequenceSettings.ResolutionPresets.Select(p => p.Label)
            .Append(customLabel).ToArray();
        var resolution = new ComboBox
        {
            ItemsSource = presetLabels, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var width = new NumericUpDown
        {
            Minimum = SequenceSettings.MinDimension, Maximum = SequenceSettings.MaxDimension,
            Increment = 2, FormatString = "0", Value = initial.Width, MinWidth = 130
        };
        var height = new NumericUpDown
        {
            Minimum = SequenceSettings.MinDimension, Maximum = SequenceSettings.MaxDimension,
            Increment = 2, FormatString = "0", Value = initial.Height, MinWidth = 130
        };
        var aspect = new TextBlock { Foreground = muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var rate = new ComboBox
        {
            ItemsSource = SequenceFrameRate.Standard,
            SelectedItem = initial.FrameRate,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var dropFrame = new CheckBox
        {
            Content = "Drop-frame timecode (HH:MM:SS;FF)",
            IsChecked = initial.DropFrame
        };
        var message = new TextBlock
        {
            Foreground = muted, FontSize = 11, TextWrapping = TextWrapping.Wrap
        };
        var match = new Button
        {
            Content = "Match source media",
            IsVisible = SuggestedSourceFormat() is not null
        };
        ToolTip.SetTip(match, "Use the resolution and frame rate of the selected Media Bin " +
            "video, or the first video clip in this sequence.");

        var updating = false;
        void SelectPresetFor(int w, int h)
        {
            var index = SequenceSettings.ResolutionPresets.ToList()
                .FindIndex(p => p.Width == w && p.Height == h);
            resolution.SelectedIndex = index >= 0 ? index : presetLabels.Length - 1;
        }
        void Refresh()
        {
            var w = (int)(width.Value ?? 0);
            var h = (int)(height.Value ?? 0);
            var custom = resolution.SelectedIndex == presetLabels.Length - 1;
            width.IsEnabled = height.IsEnabled = custom;
            aspect.Text = w > 0 && h > 0 ? AspectLabel(w, h) : "";
            var selectedRate = rate.SelectedItem as SequenceFrameRate;
            dropFrame.IsEnabled = selectedRate?.SupportsDropFrame == true;
            if (!dropFrame.IsEnabled) dropFrame.IsChecked = false;
            var notes = new List<string>();
            if (hasClips && selectedRate is not null && selectedRate != initial.FrameRate)
                notes.Add($"Changing {initial.FrameRate.Label} → {selectedRate.Label} snaps " +
                    "clip edges and markers to the new frame grid. You can undo this.");
            if (hasClips && (w != initial.Width || h != initial.Height) &&
                Math.Abs(w / (double)Math.Max(1, h) - initial.AspectRatio) > .001)
                notes.Add("Changing the aspect ratio reframes the canvas; clips stay centred and " +
                    "fit inside it, so check positions and titles afterwards.");
            message.Text = string.Join("\n", notes);
        }
        resolution.SelectionChanged += (_, _) =>
        {
            if (updating) return;
            var index = resolution.SelectedIndex;
            if (index >= 0 && index < SequenceSettings.ResolutionPresets.Count)
            {
                updating = true;
                width.Value = SequenceSettings.ResolutionPresets[index].Width;
                height.Value = SequenceSettings.ResolutionPresets[index].Height;
                updating = false;
            }
            Refresh();
        };
        width.ValueChanged += (_, _) => { if (!updating) Refresh(); };
        height.ValueChanged += (_, _) => { if (!updating) Refresh(); };
        rate.SelectionChanged += (_, _) => Refresh();
        match.Click += (_, _) =>
        {
            if (SuggestedSourceFormat() is not { } source) return;
            updating = true;
            var w = Math.Clamp(source.Width - source.Width % 2,
                SequenceSettings.MinDimension, SequenceSettings.MaxDimension);
            var h = Math.Clamp(source.Height - source.Height % 2,
                SequenceSettings.MinDimension, SequenceSettings.MaxDimension);
            width.Value = w;
            height.Value = h;
            SelectPresetFor(w, h);
            updating = false;
            if (SequenceFrameRate.Nearest(source.Fps) is { } nearest)
                rate.SelectedItem = nearest;
            Refresh();
        };

        updating = true;
        SelectPresetFor(initial.Width, initial.Height);
        updating = false;
        Refresh();

        var ok = new Button { Content = "OK", MinWidth = 90 };
        var cancel = new Button { Content = "Cancel", MinWidth = 90 };
        ok.Click += (_, _) =>
        {
            var proposedName = nameBox.Text?.Trim() ?? "";
            if (proposedName.Length is < 1 or > 128)
            {
                message.Text = "Sequence name must contain 1–128 characters.";
                return;
            }
            var w = (int)(width.Value ?? 0);
            var h = (int)(height.Value ?? 0);
            var settings = new SequenceSettings
            {
                Width = w, Height = h,
                FrameRate = rate.SelectedItem as SequenceFrameRate ?? initial.FrameRate,
                DropFrame = dropFrame.IsChecked == true
            };
            if (!SequenceSettings.IsValid(settings))
            {
                message.Text = $"Width and height must be even numbers between " +
                    $"{SequenceSettings.MinDimension} and {SequenceSettings.MaxDimension}.";
                return;
            }
            dialog.Close(new SequenceSettingsResult(proposedName, settings));
        };
        cancel.Click += (_, _) => dialog.Close(null);

        TextBlock Label(string text) => new()
        {
            Text = text, FontSize = 11, Foreground = muted, Margin = new Thickness(0, 4, 0, 0)
        };
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 6,
            Children =
            {
                Label("Name"), nameBox,
                Label("Resolution"), resolution,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { width, new TextBlock { Text = "×", VerticalAlignment = VerticalAlignment.Center }, height, aspect }
                },
                Label("Frame rate"), rate, dropFrame,
                match, message,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 9, Margin = new Thickness(0, 10, 0, 0),
                    Children = { cancel, ok }
                }
            }
        };
        return await dialog.ShowDialog<SequenceSettingsResult?>(this);
    }

    private static string AspectLabel(int width, int height)
    {
        static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);
        var divisor = Gcd(width, height);
        var (w, h) = (width / divisor, height / divisor);
        return w <= 64 && h <= 64
            ? $"{w}:{h}"
            : (width / (double)height).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ":1";
    }
}
