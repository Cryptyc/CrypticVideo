using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Independent, video-only, straight-alpha clip intermediates.
/// Original edit and audio are untouched. Source handles are real media
/// frames, not cloned timeline context. Output is never published partially.</summary>
internal static class ClipIntermediateRender
{
    internal sealed record Window(RenderSequence Sequence, int LeadingFrames,
        int ClipFrames, int TrailingFrames)
    {
        internal int TotalFrames => checked(LeadingFrames + ClipFrames + TrailingFrames);
    }

    // The container duration may be set by a longer audio stream. Handles
    // must be bounded by the video stream itself; reject unknown duration
    // rather than manufacture transparent tail frames.
    internal static async Task<double> ProbeVideoDurationAsync(string path, CancellationToken token)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffprobe"), UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-v", "error", "-select_streams", "v:0",
            "-show_entries", "stream=duration", "-of", "default=nw=1:nk=1", path })
            info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info, "Clip video duration",
            token, GlobalResourceManager.Priority.Normal, executionLimit: TimeSpan.FromSeconds(30));
        var stdout = ChildProcess.ReadTailAsync(child.Process.StandardOutput, 4096);
        await child.Process.WaitForExitAsync(child.ExecutionToken);
        var result = await stdout;
        child.ThrowIfStopped();
        if (child.Process.ExitCode != 0 ||
            !double.TryParse(result.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var duration) ||
            !double.IsFinite(duration) || duration <= 0)
            throw new NotSupportedException("The actual video-stream duration is unavailable; source handles cannot be verified.");
        return duration;
    }

    internal static Window Plan(RenderSequence source, string clipId, double sourceDuration,
        int handles)
    {
        var clip = source.Clips.SingleOrDefault(c => c.ClipId == clipId && !c.IsAudio)
            ?? throw new ArgumentException("Select one visible video clip.");
        var rate = source.FrameRate;
        if (clip.IsAdjustmentLayer || clip.NestedSequence is not null ||
            clip.CaptionText is not null || clip.BlendMode != ClipBlendMode.Normal ||
            Math.Abs(source.Settings.AspectRatio - 16d / 9d) > .001 ||
            handles is < 0 or > 600 || !rate.IsValid ||
            !NativeGpuExportService.IsFrameAligned(clip.Duration, rate) ||
            clip.Duration <= 0 || clip.Duration * rate.Value > NativeExportWorker.MaximumClipFrames)
            throw new NotSupportedException("Independent alpha rendering requires a frame-aligned media clip on a 16:9 canvas.");
        if (source.Tracks is { } tracks && clip.TrackIndex >= 0 &&
            clip.TrackIndex < tracks.Count && !tracks[clip.TrackIndex].Visible)
            throw new NotSupportedException("The selected track is hidden.");
        if (clip.TimeRemap.Enabled || TemporalVideoHistory.HasClockEffects(source with { Clips = new[] { clip } }))
            throw new NotSupportedException("Time-remapped and clock-dependent clip intermediates are not yet supported.");
        if (handles != 0 && (ClipIntermediatePreview.StaticIdentity(clip) is null ||
            !double.IsFinite(sourceDuration) || sourceDuration <= 0 ||
            !NativeGpuExportService.IsFrameAligned(clip.SourceIn, rate)))
            throw new NotSupportedException("Source handles require reusable source-local static effects and frame-aligned video.");
        if (handles != 0 && (clip.SourceIn < 0 || clip.SourceIn + clip.Duration > sourceDuration + 1e-6))
            throw new NotSupportedException("The requested clip body extends beyond the actual video stream.");
        var body = (int)Math.Round(clip.Duration * rate.Value);
        var leading = handles == 0 ? 0 : Math.Min(handles,
            (int)Math.Clamp(Math.Floor(clip.SourceIn * rate.Value + 1e-6), 0, handles));
        var trailing = handles == 0 ? 0 : Math.Min(handles, (int)Math.Clamp(
            Math.Floor((sourceDuration - clip.SourceIn - clip.Duration) * rate.Value + 1e-6), 0, handles));
        if (checked(body + leading + trailing) > NativeExportWorker.MaximumClipFrames)
            throw new ArgumentException("Clip plus handles exceeds the 18,000-frame intermediate limit.");
        var duration = SequenceTimecode.SecondsAt(body + leading + trailing, rate);
        var isolated = clip with
        {
            Start = 0, Duration = duration,
            SourceIn = clip.IsStillImage ? 0 : Math.Max(0, clip.SourceIn - SequenceTimecode.SecondsAt(leading, rate)),
            PreviewVideoPath = null, PreviewIntermediate=null, HasAudio = false, LinkGroupId = "",
            // Track opacity is a timeline-level property, not a clip
            // intermediate. The isolated neutral track must not bake it.
            TrackIndex = 0,
            MaskTimelineDuration = handles == 0 ? clip.FullMaskDuration : duration
        };
        return new(source with { Clips = new[] { isolated }, DurationSeconds = duration,
            Tracks = null, AudioTracks = null, MasterAudio = null, VideoHistoryOrigin = null,
            VideoHistoryOffset = 0, VideoPrerollFrames = 0 }, leading, body, trailing);
    }

    internal static string Graph(Window window, int width)
    {
        if (width is not (960 or 1920 or 3840)) throw new ArgumentOutOfRangeException(nameof(width));
        var working=window.Sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709;
        var settings = new ExportSettings("clip.mkv", "ffv1", width, width * 9 / 16, 10000,
            OutputColour: working, SdrPreview: working==VideoColourSpace.Rec709);
        return TimelineRenderService.BuildPlainFilterGraph(window.Sequence, settings,
            includeAudio: false, transparent: true);
    }

    internal static async Task<bool> RenderAsync(Window window, int width, string destination,
        CancellationToken token, bool requireNative = false)
    {
        destination = Path.GetFullPath(destination);
        var clip = window.Sequence.Clips.Single();
        var working=window.Sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709;
        var hdr=VideoColourManagement.Hdr(working);
        if (!string.Equals(Path.GetExtension(destination), ".mkv", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(destination, Path.GetFullPath(clip.SourcePath), StringComparison.OrdinalIgnoreCase) ||
            File.Exists(destination))
            throw new ArgumentException("Choose a new MKV file; originals and existing files are never overwritten.");
        using var admission = await GpuWorkloadAdmission.Shared.AcquireAsync(
            GpuWorkloadAdmission.Work.ExplicitRender, token).ConfigureAwait(false);
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token, admission.Preemption);
        token = attempt.Token;
        var directory = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, ".cv-clip-" + Guid.NewGuid().ToString("N") + ".partial.mkv");
        var script = Path.Combine(Path.GetTempPath(), "cv-clip-" + Guid.NewGuid().ToString("N") + ".txt");
        using var sourceLease = new NativeGpuExportService.SourceReadLease(window.Sequence, token);
        using var effectsLease = new IntermediateDependencies(IntermediateDependencies.EffectPaths(window.Sequence), token);
        var stamp = BackgroundPreviewCache.InputStamp.Read(clip.SourcePath);
        try
        {
            var maximum = Math.Min(16384L * 1024 * 1024,
                new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace - 128L * 1024 * 1024);
            if (maximum < 1024 * 1024) throw new IOException("Insufficient disk space for clip intermediate.");
            var graph = Graph(window, width);
            await File.WriteAllTextAsync(script, graph, token).ConfigureAwait(false);
            var info = new ProcessStartInfo
            {
                FileName = FfmpegMediaService.FindTool("ffmpeg"), UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
            };
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
                "-filter_complex_threads", "2" }) info.ArgumentList.Add(arg);
            TimelineRenderService.AppendExportInputs(info, window.Sequence, prepareVideoClock: false);
            var segment = new BackgroundPreviewCache.Segment(0, window.TotalFrames,
                window.Sequence.FrameRate, "", temp, window.Sequence, graph, true, width, width * 9 / 16);
            // The same GPU worker and software comparison used by manual tiles,
            // but with a transparent canvas and a separate destination.
            var native = hdr ?
                await NativeGpuPrerender.TryRenderHdrAlphaAsync(segment,info,script,temp,maximum,token,requireNative).ConfigureAwait(false) :
                await NativeGpuPrerender.TryRenderAsync(segment, info, script, temp,
                    maximum, token, requireNative, transparent: true).ConfigureAwait(false);
            if (!native)
            {
                string N(long value) => value.ToString(CultureInfo.InvariantCulture);
                if(hdr)foreach(var arg in new[]{"-color_range","tv","-colorspace","bt2020nc",
                    "-color_primaries","bt2020","-color_trc",VideoColourManagement.TransferTag(working)})
                    info.ArgumentList.Add(arg);
                foreach (var arg in new[] { "-/filter_complex", script, "-map", "[vout]",
                    "-an", "-c:v", "ffv1", "-level", "3", "-pix_fmt", hdr?"yuva444p10le":"bgra",
                    "-threads", "2", "-frames:v", N(window.TotalFrames),
                    "-fs", N(maximum), "-progress", "pipe:1", "-nostats",
                    "-f", "matroska", "-y", temp }) info.ArgumentList.Add(arg);
                await using var child = await ChildProcess.StartScheduledAsync(info,
                    "Independent transparent clip intermediate", token,
                    GlobalResourceManager.Priority.Normal, cpu: 2, disk: 2).ConfigureAwait(false);
                var progress = ChildProcess.ReadTailAsync(child.Process.StandardOutput, 8192);
                await child.Process.WaitForExitAsync(child.ExecutionToken).ConfigureAwait(false);
                var errors = await child.Errors.ConfigureAwait(false);
                var report = await progress.ConfigureAwait(false);
                child.ThrowIfStopped();
                var last = report.Split('\n').Select(line => line.Trim())
                    .LastOrDefault(line => line.StartsWith("frame=", StringComparison.Ordinal));
                if (child.Process.ExitCode != 0 || last is null ||
                    !int.TryParse(last.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out var frames) ||
                    frames != window.TotalFrames || !report.Contains("progress=end", StringComparison.Ordinal))
                    throw new IOException("Incomplete clip intermediate: " + errors);
            }
            token.ThrowIfCancellationRequested();
            if (stamp != BackgroundPreviewCache.InputStamp.Read(clip.SourcePath) ||
                !File.Exists(temp) || new FileInfo(temp).Length <= 1024 ||
                new FileInfo(temp).Length > maximum)
                throw new IOException("Clip source changed or intermediate is incomplete.");
            if(hdr)await NativeGpuPrerender.ValidateHdrAlphaFormatAsync(segment,temp,token).ConfigureAwait(false);
            File.Move(temp, destination, overwrite: false);
            return native;
        }
        finally
        {
            Delete(temp);
            Delete(script);
        }
    }

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
