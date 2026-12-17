using Avalonia.Controls;
using Avalonia.Layout;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Auto-reframe: follow a subject with the local motion tracker and write
/// smoothed Position X/Y keyframes so it stays centred in a Fill clip. Typical
/// use is landscape footage in a vertical or square sequence.
/// </summary>
public partial class MainWindow
{
    private const double ReframeSampleSeconds = .25;
    /// <summary>Half-width of the moving-average window; a virtual camera, not a jittery lock.</summary>
    private const double ReframeSmoothingSeconds = .6;
    private const int ReframeKeyLimit = 120;

    private Button? _autoReframeButton;
    private CancellationTokenSource? _reframeCancellation;

    private Control BuildAutoReframeButton()
    {
        var button = new Button
        {
            Content = "Auto-reframe on subject",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        ToolTip.SetTip(button,
            "Switches the clip to Fill and keyframes Position so the subject stays centred. " +
            "Follows the selected mask (place one over the subject first); without a mask " +
            "the frame centre at the playhead is tracked. Ctrl+Z undoes it.");
        button.Click += async (_, _) =>
        {
            if (_reframeCancellation is not null)
            {
                _reframeCancellation.Cancel();
                return;
            }
            await AutoReframeSelectedClipAsync();
        };
        _autoReframeButton = button;
        return button;
    }

    private async Task AutoReframeSelectedClipAsync(bool automaticSubject = false)
    {
        var clip = SelectedClip();
        if (clip is null || clip.IsAudio || clip.IsAdjustmentLayer || _reframeCancellation is not null) return;
        if (clip.TimeRemap.Enabled || clip.MulticamGroupId.Length > 0 || clip.SourceSequenceId is not null ||
            !double.IsFinite(clip.Duration) || clip.Duration <= 0 || clip.Duration > 14400)
        { SetStatus("Reframe requires an ordinary, forward-playing video clip of up to four hours."); return; }
        if (_project.LockedTracks[clip.TrackIndex])
        {
            SetStatus("Unlock the track before reframing its clip.");
            return;
        }
        var asset = _project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
        if (asset is null || asset.IsStillImage || !asset.HasVideo ||
            asset.Width <= 0 || asset.Height <= 0)
        {
            SetStatus("Auto-reframe needs a video clip.");
            return;
        }
        if (_maskTrackingCancellation is not null) return;

        // Pan room comes from the Fill overflow (and any zoom beyond it).
        var rotated = Math.Abs(asset.RotationDegrees) % 180 == 90;
        var sourceWidth = rotated ? asset.Height : asset.Width;
        var sourceHeight = rotated ? asset.Width : asset.Height;
        var (spaceWidth, spaceHeight) = _project.SequenceSettings.FitWithin(
            FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
        var fillScale = Math.Max(spaceWidth / (double)sourceWidth, spaceHeight / (double)sourceHeight);
        var maxZoom = Math.Max(clip.Zoom, clip.Keyframes
            .Where(k => k.Property == ClipKeyframeProperty.Zoom)
            .Select(k => k.Value).DefaultIfEmpty(clip.Zoom).Max());
        if (sourceWidth * fillScale * maxZoom - spaceWidth < 2 &&
            sourceHeight * fillScale * maxZoom - spaceHeight < 2)
        {
            SetStatus("Nothing to reframe: the clip already matches the sequence shape. " +
                "Raise Zoom to make room to pan.");
            return;
        }

        var originProject = _project;
        var originSequence = _project.ActiveSequenceId;
        var originSettings = _project.SequenceSettings;
        var stamp = IntelligentMediaSearch.TryStamp(asset);
        if (stamp is null) { SetStatus("Cannot verify source recording."); return; }
        var previousKeys = clip.Keyframes.ToArray();
        var previousEffects = clip.GetEffects();
        var previousFit = clip.Fit;
        var previousStart = clip.Start;
        var previousMasks = clip.Masks.ToArray();
        var previousX = clip.PositionX;
        var previousY = clip.PositionY;
        var trackIndex = clip.TrackIndex;
        PausePlayback();
        var clipId = clip.Id;
        var sourceIn = clip.SourceIn;
        var duration = clip.Duration;
        var subject = automaticSubject ? null : SelectedMask(clip);
        var from = ClipRelativeTime(clip);
        using var cancellation = new CancellationTokenSource();
        _reframeCancellation = cancellation;
        if (_autoReframeButton is not null) _autoReframeButton.Content = "Cancel reframe";
        try
        {
            Func<double, (double X, double Y)> subjectAt;
            string source;
            if (subject?.Track is { Count: > 1 })
            {
                var tracked = subject;
                subjectAt = time => SubjectCentre(tracked, time);
                source = $"the existing track of {subject.Name}";
            }
            else
            {
                var anchor = subject is null ? (X: .5, Y: .5) : SubjectCentre(subject, from);
                var label = subject?.Name ?? "the frame centre";
                if (automaticSubject)
                {
                    var model = SubjectModelPreferences.Load() ?? await PickSubjectModelAsync(cancellation.Token);
                    if (model is null) return;
                    var sampleTime = Math.Clamp(from, 0, Math.Max(0, duration - 1 / originSettings.FrameRate.Value));
                    SetStatus("Auto-reframe: detecting foreground subject using local ONNX model…");
                    var contour = await SubjectIsolationService.IsolateAsync(asset.FilePath,
                        sourceIn + sampleTime, model, cancellation.Token);
                    anchor = AutomaticReframePlanning.Anchor(contour);
                    from = sampleTime;
                    label = "the detected foreground subject";
                }
                SetStatus($"Auto-reframe: tracking {label} " +
                    "through the clip…");
                var points = await TrackWholeClipAsync(asset.FilePath, sourceIn, duration,
                    from, anchor, cancellation.Token);
                var probe = new ClipMask("reframe", Track: points);
                subjectAt = time => probe.CenterAt(time);
                source = label;
            }

            cancellation.Token.ThrowIfCancellationRequested();
            if (_closing || _loadingProject || !ReferenceEquals(originProject, _project) ||
                _project.ActiveSequenceId != originSequence || !Equals(_project.SequenceSettings, originSettings) ||
                !_project.Media.Contains(asset) || !stamp.Value.Matches(asset.FilePath) ||
                clip.MediaId != asset.Id || clip.Start != previousStart || !clip.Masks.SequenceEqual(previousMasks) || clip.TrackIndex != trackIndex || clip.TimeRemap.Enabled ||
                clip.MulticamGroupId.Length > 0 || clip.Fit != previousFit || clip.PositionX != previousX ||
                clip.PositionY != previousY || !clip.Keyframes.SequenceEqual(previousKeys) ||
                clip.GetEffects().Zoom != previousEffects.Zoom || clip.GetEffects().RotationDegrees != previousEffects.RotationDegrees ||
                !_project.Clips.Contains(clip) || clip.Id != clipId ||
                clip.SourceIn != sourceIn || clip.Duration != duration ||
                _project.LockedTracks[clip.TrackIndex])
            {
                SetStatus("Auto-reframe discarded: the clip changed during analysis.");
                return;
            }

            var prepared = clip.Copy(clip.Start, clip.Duration, clip.SourceIn);
            var keys = WriteReframeKeys(prepared, subjectAt, sourceWidth * fillScale,
                sourceHeight * fillScale, spaceWidth, spaceHeight, _project.FrameRate);
            BeginEdit();
            clip.Fit = CanvasFit.Fill;
            clip.PositionX = prepared.PositionX;
            clip.PositionY = prepared.PositionY;
            clip.Keyframes.Clear();
            clip.Keyframes.AddRange(prepared.Keyframes);
            CommitEdit();
            QueueEffectRefresh(clip);
            SetStatus($"Reframed {clip.Name} on {source} with {keys} position keys" +
                (Math.Abs(clip.RotationDegrees) > .01 ? " (clip rotation is not compensated)" : "") +
                ". Ctrl+Z to undo.");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Auto-reframe cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"Auto-reframe failed: {ex.Message}");
        }
        finally
        {
            _reframeCancellation = null;
            if (_autoReframeButton is not null) _autoReframeButton.Content = "Auto-reframe on subject";
        }
    }

    /// <summary>A polygon's vertex average is what the tracker follows.</summary>
    private static (double X, double Y) SubjectCentre(ClipMask mask, double time)
    {
        if (mask.Shape != ClipMaskShape.Polygon) return mask.CenterAt(time);
        var vertices = mask.VerticesAt(time);
        return vertices.Count == 0 ? mask.CenterAt(time)
            : (vertices.Average(v => v.X), vertices.Average(v => v.Y));
    }

    /// <summary>
    /// Track forward and backward from the playhead in successive passes so
    /// clips longer than one tracker pass are covered. A lost track ends that
    /// direction; the reframe then holds the last known position.
    /// </summary>
    private static async Task<MaskTrackPoint[]> TrackWholeClipAsync(string path,
        double sourceIn, double duration, double from, (double X, double Y) anchor,
        CancellationToken token)
    {
        var points = new List<MaskTrackPoint>();
        string? firstError = null;
        foreach (var backwards in new[] { false, true })
        {
            var time = from;
            var at = anchor;
            while (true)
            {
                MaskTrackPoint[] pass;
                try
                {
                    var mask = new ClipMask("reframe", CenterX: at.X, CenterY: at.Y);
                    pass = await MaskMotionTracker.TrackAsync(path, sourceIn, duration,
                        time, mask, backwards, token);
                }
                catch (InvalidOperationException ex)
                {
                    firstError ??= ex.Message;
                    break;
                }
                points.AddRange(pass);
                var edge = backwards ? pass.MinBy(p => p.Time)! : pass.MaxBy(p => p.Time)!;
                var expected = backwards
                    ? Math.Max(0, time - MaskMotionTracker.MaxPassSeconds)
                    : Math.Min(duration, time + MaskMotionTracker.MaxPassSeconds);
                var reachedEnd = backwards ? edge.Time <= .2 : edge.Time >= duration - .2;
                var lost = Math.Abs(edge.Time - expected) > .5;
                if (reachedEnd || lost || Math.Abs(edge.Time - time) < .25) break;
                time = edge.Time;
                at = (edge.X, edge.Y);
            }
        }
        var merged = MaskMotionTracker.Simplify(points, ClipMask.MaxTrackingPoints);
        if (merged.Length < 2)
            throw new InvalidOperationException(firstError ??
                "Tracking found no usable motion in this clip.");
        return merged;
    }

    /// <summary>
    /// Sample the subject, smooth it like a camera operator would, and convert
    /// it to Position keys that keep the subject centred without exposing the
    /// canvas edges. Axes without pan room are left untouched.
    /// </summary>
    private static int WriteReframeKeys(TimelineClip clip, Func<double, (double X, double Y)> subjectAt,
        double fillWidth, double fillHeight, double spaceWidth, double spaceHeight, double frameRate)
    {
        var duration = clip.Duration;
        var count = Math.Max(2, (int)Math.Ceiling(duration / ReframeSampleSeconds) + 1);
        var times = Enumerable.Range(0, count)
            .Select(i => Math.Min(duration, i * ReframeSampleSeconds)).Distinct().ToArray();
        var raw = times.Select(subjectAt).ToArray();
        var radius = (int)Math.Round(ReframeSmoothingSeconds / ReframeSampleSeconds);

        var samples = new List<MaskTrackPoint>();
        for (var i = 0; i < times.Length; i++)
        {
            var lo = Math.Max(0, i - radius);
            var hi = Math.Min(times.Length - 1, i + radius);
            var sx = 0.0;
            var sy = 0.0;
            for (var j = lo; j <= hi; j++) { sx += raw[j].X; sy += raw[j].Y; }
            sx /= hi - lo + 1;
            sy /= hi - lo + 1;
            var zoom = clip.EffectValue(ClipKeyframeProperty.Zoom, times[i]);
            var width = fillWidth * zoom;
            var height = fillHeight * zoom;
            var roomX = Math.Max(0, (width - spaceWidth) / 2);
            var roomY = Math.Max(0, (height - spaceHeight) / 2);
            // Normalised for Simplify's tolerance; converted back below.
            samples.Add(new MaskTrackPoint(times[i],
                Math.Clamp(-(sx - .5) * width, -roomX, roomX) / spaceWidth,
                Math.Clamp(-(sy - .5) * height, -roomY, roomY) / spaceHeight));
        }

        // Clear stale position animation even for a centred subject: retaining an
        // old pan would defeat the newly computed framing and could expose edges.
        var panX = true;
        var panY = true;
        clip.Keyframes.RemoveAll(k =>
            (panX && k.Property == ClipKeyframeProperty.PositionX) ||
            (panY && k.Property == ClipKeyframeProperty.PositionY));
        var keys = MaskMotionTracker.Simplify(samples, ReframeKeyLimit)
            .DistinctBy(p => (long)Math.Round(p.Time * frameRate)).ToArray();
        if (panX) clip.PositionX = keys[0].X * spaceWidth;
        if (panY) clip.PositionY = keys[0].Y * spaceHeight;
        foreach (var key in keys)
        {
            if (panX) clip.SetKeyframe(ClipKeyframeProperty.PositionX, key.Time,
                key.X * spaceWidth);
            if (panY) clip.SetKeyframe(ClipKeyframeProperty.PositionY, key.Time,
                key.Y * spaceHeight);
        }
        return (panX || panY) ? keys.Length : 0;
    }
}
