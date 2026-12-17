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
        if (clip.TimeRemap.Enabled || clip.Stabilization.Enabled || clip.MulticamGroupId.Length > 0 || clip.SourceSequenceId is not null ||
            !double.IsFinite(clip.Duration) || clip.Duration <= 0 || clip.Duration > 14400)
        { SetStatus("Reframe requires an ordinary, forward-playing video clip of up to four hours."); return; }
        if (AutomaticReframePlanning.IncompatibleTransform(clip) is { } incompatibility)
        { SetStatus(incompatibility); return; }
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
        var fitted = MaskGeometry.FittedRasterSize(CanvasFit.Fill, sourceWidth, sourceHeight, spaceWidth, spaceHeight);
        var renderEnvelopes = AutomaticReframePlanning.RenderEnvelopes(_project.SequenceSettings, sourceWidth, sourceHeight);
        var maxZoom = Math.Max(clip.Zoom, clip.Keyframes
            .Where(k => k.Property == ClipKeyframeProperty.Zoom)
            .Select(k => k.Value).DefaultIfEmpty(clip.Zoom).Max());
        if (fitted.Width * maxZoom - spaceWidth < 2 &&
            fitted.Height * maxZoom - spaceHeight < 2)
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
        var request = new MaskGeometry.AnalysisRequest(_project, clip, asset);
        var originalPath = asset.FilePath;
        var generation = asset.SourceGeneration;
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
        var rate = originSettings.FrameRate;
        var lastFrame = Math.Max(0, (long)Math.Ceiling(duration * rate.Value - 1e-7) - 1);
        var from = Math.Clamp(Math.Round(ClipRelativeTime(clip) * rate.Value), 0, lastFrame) / rate.Value;
        using var cancellation = new CancellationTokenSource();
        _reframeCancellation = cancellation;
        if (_autoReframeButton is not null) _autoReframeButton.Content = "Cancel reframe";
        try
        {
            Func<double, (double X, double Y)> subjectAt;
            string source;
            double coverage;
            double confidence;
            int reacquired = 0;
            if (subject?.Track is { Count: > 1 })
            {
                var tracked = subject;
                subjectAt = time => SubjectCentre(tracked, time);
                source = $"the existing track of {subject.Name}";
                coverage = Math.Clamp((subject.Track.Max(p => p.Time) - subject.Track.Min(p => p.Time)) / duration, 0, 1);
                confidence = double.NaN;
            }
            else
            {
                var anchor = subject is null ? (X: .5, Y: .5) : SubjectCentre(subject, from);
                var label = subject?.Name ?? "the frame centre";
                SubjectModelSettings? model = null;
                if (automaticSubject)
                {
                    model = SubjectModelPreferences.Load() ?? await PickSubjectModelAsync(cancellation.Token);
                    if (model is null) return;
                    var sampleTime = Math.Clamp(from, 0, Math.Max(0, duration - 1 / originSettings.FrameRate.Value));
                    SetStatus("Auto-reframe: detecting foreground subject using local ONNX model…");
                    var contour = await SubjectIsolationService.IsolateAsync(originalPath,
                        sourceIn + sampleTime, model, cancellation.Token);
                    anchor = AutomaticReframePlanning.Anchor(contour);
                    from = sampleTime;
                    label = "the detected foreground subject";
                }
                SetStatus($"Auto-reframe: tracking {label} " +
                    "through the clip…");
                var result = await TrackWholeClipAsync(originalPath, sourceIn, duration,
                    from, anchor, rate, model, cancellation.Token);
                coverage = result.Coverage;
                confidence = result.Confidence;
                reacquired = result.Reacquired;
                var probe = new ClipMask("reframe", Track: result.Points);
                subjectAt = time => probe.CenterAt(time);
                source = label;
            }

            cancellation.Token.ThrowIfCancellationRequested();
            // No silent partial application. Existing tracks and reacquired tracks
            // have the same explicit review requirement when coverage is incomplete.
            if (coverage < .98 || reacquired > 0 || (double.IsFinite(confidence) && confidence < .65))
            {
                var proceed = await ConfirmPartialReframeAsync(coverage, confidence, reacquired, cancellation.Token);
                if (!proceed) { SetStatus("Reframe not applied; review tracking or split the clip."); return; }
            }
            cancellation.Token.ThrowIfCancellationRequested();
            if (_closing || _loadingProject || !ReferenceEquals(originProject, _project) ||
                _project.ActiveSequenceId != originSequence || !Equals(_project.SequenceSettings, originSettings) ||
                !request.Current(_project) || asset.FilePath != originalPath || asset.SourceGeneration != generation ||
                !stamp.Value.Matches(originalPath) ||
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

            if (AutomaticReframePlanning.IncompatibleTransform(clip) is { } changedTransform)
            { SetStatus(changedTransform); return; }
            var prepared = clip.Copy(clip.Start, clip.Duration, clip.SourceIn);
            var keys = WriteReframeKeys(prepared, subjectAt, fitted.Width,
                fitted.Height, spaceWidth, spaceHeight, renderEnvelopes, cancellation.Token);
            BeginEdit();
            clip.Fit = CanvasFit.Fill;
            clip.PositionX = prepared.PositionX;
            clip.PositionY = prepared.PositionY;
            clip.Keyframes.Clear();
            clip.Keyframes.AddRange(prepared.Keyframes);
            CommitEdit();
            QueueEffectRefresh(clip);
            SetStatus($"Reframed {clip.Name} on {source} with {keys} position keys; {coverage:P0} tracked coverage" +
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

    private async Task<bool> ConfirmPartialReframeAsync(double coverage, double confidence, int reacquired,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var dialog = new Window { Title = "Review partial subject tracking", Width = 480, Height = 230,
            WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var accept = new Button { Content = "Apply approximate reframe" };
        var reject = new Button { Content = "Cancel" };
        accept.Click += (_, _) => dialog.Close(true);
        reject.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Avalonia.Thickness(16), Spacing = 12,
            Children = { new TextBlock { Text = $"Tracked coverage: {coverage:P0}. " +
                (double.IsFinite(confidence) ? $"Mean measured confidence: {confidence:P0}. " : "") +
                $"Reacquisitions: {reacquired}. Untracked regions use interpolated or held positions; " +
                "a reacquired foreground may be a different subject.", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                accept, reject } };
        using var registration = token.Register(() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        { if (dialog.IsVisible) dialog.Close(false); }));
        return await dialog.ShowDialog<bool>(this);
    }

    private sealed record ReframeTrack(MaskTrackPoint[] Points, double Coverage, double Confidence, int Reacquired);

    private static async Task<ReframeTrack> TrackWholeClipAsync(string path,
        double sourceIn, double duration, double from, (double X, double Y) anchor,
        SequenceFrameRate rate, SubjectModelSettings? model, CancellationToken token)
    {
        var points = new List<MaskTrackPoint>();
        var measured = new List<(double Start, double End)>();
        var confidence = new List<double>();
        int reacquired = 0;
        var last = Math.Max(0, (long)Math.Ceiling(duration * rate.Value - 1e-7) - 1);
        double lastTime = last / rate.Value;
        foreach (var backwards in new[] { false, true })
        {
            double time = from;
            var at = anchor;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var mask = new ClipMask("reframe", CenterX: at.X, CenterY: at.Y);
                var window = MaskMotionTracker.Window(duration, time, backwards, rate, mask.TrackingSampling);
                if (window.Count < 2) break;
                var expected = window.TimeAt(backwards ? 0 : window.Count - 1);
                double edgeTime = time;
                bool lost = true;
                try
                {
                    var pass = await MaskMotionTracker.TrackAsync(path, sourceIn, duration,
                        time, mask, backwards, token, rate);
                    var reliable = pass.Keys.Where(k => pass.Report.At(k.Time) is { } s &&
                        s.State != MaskMotionTracker.TrackingState.Lost &&
                        s.State != MaskMotionTracker.TrackingState.Offscreen && s.Confidence >= .5)
                        .OrderBy(k => k.Time).ToArray();
                    // Only take the contiguous reliable prefix in the tracking direction.
                    var ordered = backwards ? reliable.Reverse() : reliable.AsEnumerable();
                    var contiguous = new List<MaskTrackPoint>();
                    foreach (var key in ordered)
                    {
                        if (Math.Abs(key.Time - (contiguous.Count == 0 ? time : contiguous[^1].Time)) >
                            pass.Report.SampleSpacing * 1.1 + 1e-6) break;
                        contiguous.Add(key);
                    }
                    if (contiguous.Count > 0)
                    {
                        points.AddRange(contiguous);
                        var edge = contiguous[^1];
                        edgeTime = edge.Time;
                        at = (edge.X, edge.Y);
                        measured.Add((Math.Min(time, edgeTime), Math.Max(time, edgeTime) + 1 / rate.Value));
                        confidence.AddRange(contiguous.Skip(1).Select(k => pass.Report.At(k.Time)!.Confidence));
                        lost = Math.Abs(edgeTime - expected) > .5 / rate.Value;
                    }
                }
                catch (InvalidOperationException) { token.ThrowIfCancellationRequested(); }
                if (!lost && Math.Abs(edgeTime - time) >= .5 / rate.Value)
                { time = edgeTime; continue; }
                // Try a fresh local foreground anchor beyond a lost interval.
                if (model is null || reacquired >= 24) break;
                bool found = false;
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    double next = Math.Round((edgeTime + (backwards ? -1 : 1) * attempt * .5) * rate.Value) / rate.Value;
                    if (next < 0 || next > lastTime || Math.Abs(next - time) < .5 / rate.Value) continue;
                    try
                    {
                        var contour = await SubjectIsolationService.IsolateAsync(path, sourceIn + next, model, token);
                        at = AutomaticReframePlanning.Anchor(contour);
                        time = next; reacquired++; found = true; break;
                    }
                    catch (InvalidOperationException) { token.ThrowIfCancellationRequested(); }
                }
                if (!found) break;
            }
        }
        var merged = MaskMotionTracker.Simplify(points, ClipMask.MaxTrackingPoints);
        if (merged.Length < 2) throw new InvalidOperationException("Tracking found no usable motion in this clip.");
        var coverage = AutomaticReframePlanning.Coverage(measured, duration);
        return new(merged, coverage, confidence.Count == 0 ? 0 : confidence.Average(), reacquired);
    }

    /// <summary>
    /// Sample the subject, smooth it like a camera operator would, and convert
    /// it to linear Position keys certified against the animated zoom envelope.
    /// Incompatible geometric transformations are rejected before analysis.
    /// </summary>
    private static int WriteReframeKeys(TimelineClip clip, Func<double, (double X, double Y)> subjectAt,
        double fillWidth, double fillHeight, double spaceWidth, double spaceHeight,
        IReadOnlyList<AutomaticReframePlanning.RasterEnvelope> renderEnvelopes, CancellationToken token)
    {
        var duration = clip.Duration;
        var count = Math.Max(2, (int)Math.Ceiling(duration / ReframeSampleSeconds) + 1);
        var times = Enumerable.Range(0, count)
            .Select(i => Math.Min(duration, i * ReframeSampleSeconds)).Distinct().ToArray();
        var raw = times.Select(time => { token.ThrowIfCancellationRequested(); return subjectAt(time); }).ToArray();
        var zoomKeys = clip.Keyframes.Where(k => k.Property == ClipKeyframeProperty.Zoom).OrderBy(k => k.Time).ToArray();
        var radius = (int)Math.Round(ReframeSmoothingSeconds / ReframeSampleSeconds);

        var samples = new List<MaskTrackPoint>();
        for (var i = 0; i < times.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var lo = Math.Max(0, i - radius);
            var hi = Math.Min(times.Length - 1, i + radius);
            var sx = 0.0;
            var sy = 0.0;
            for (var j = lo; j <= hi; j++) { sx += raw[j].X; sy += raw[j].Y; }
            sx /= hi - lo + 1;
            sy /= hi - lo + 1;
            var zoom = ClipKeyframeMath.EvaluateSorted(clip.Zoom, zoomKeys, times[i]);
            var width = fillWidth * zoom;
            var height = fillHeight * zoom;
            var roomX = Math.Max(0, (width - spaceWidth) / 2);
            var roomY = Math.Max(0, (height - spaceHeight) / 2);
            // Normalised for Simplify's tolerance; converted back below.
            samples.Add(new MaskTrackPoint(times[i],
                Math.Clamp(-(sx - .5) * width, -roomX, roomX) / spaceWidth,
                Math.Clamp(-(sy - .5) * height, -roomY, roomY) / spaceHeight));
        }

        // Preserve every non-position channel and its easing. Construct the
        // entire new linear position plan before mutating the prepared clip.
        var retained = clip.Keyframes.Where(k =>
            k.Property != ClipKeyframeProperty.PositionX &&
            k.Property != ClipKeyframeProperty.PositionY).ToList();
        var keys = AutomaticReframePlanning.SafePanKeys(samples, duration, clip.Zoom, zoomKeys,
            fillWidth, fillHeight, spaceWidth, spaceHeight, ReframeKeyLimit,
            (2048 - retained.Count) / 2, token, renderEnvelopes);
        foreach (var key in keys)
        {
            retained.Add(new ClipKeyframe(ClipKeyframeProperty.PositionX, key.Time, key.X, KeyframeEasing.Linear));
            retained.Add(new ClipKeyframe(ClipKeyframeProperty.PositionY, key.Time, key.Y, KeyframeEasing.Linear));
        }
        if (!ClipKeyframeMath.ValidKeys(clip, retained))
            throw new InvalidOperationException("Reframe keyframe validation failed; no changes applied.");
        token.ThrowIfCancellationRequested();
        clip.PositionX = keys[0].X;
        clip.PositionY = keys[0].Y;
        ClipKeyframeMath.ApplyKeyPlan(clip, retained.OrderBy(k => k.Time).ToArray());
        return keys.Length;
    }
}
