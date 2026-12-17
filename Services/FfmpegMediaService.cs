using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Runs local FFmpeg tools without a shell, keeping media paths safe.</summary>
internal static class FfmpegMediaService
{
    public const int PreviewWidth = 960;
    public const int PreviewHeight = 540;
    public const int PreviewFps = 30;
    public const int FrameByteCount = PreviewWidth * PreviewHeight * 4;
    // A failed GPU attempt is remembered per source, so unsupported codecs or
    // drivers don't trigger repeated startup failures on every trim/seek.
    private static readonly ConcurrentDictionary<string, byte> UnavailableGpuSources =
        new(StringComparer.OrdinalIgnoreCase);

    public static bool CanUseD3D11(string path) =>
        GpuWorkloadAdmission.Shared.NativeGpuAllowed &&
        OperatingSystem.IsWindows() && !UnavailableGpuSources.ContainsKey(path);

    public static void RememberGpuFailure(string path) => UnavailableGpuSources[path] = 1;

    public static void RetryGpuDevices() => UnavailableGpuSources.Clear();

    public static string FindTool(string tool)
    {
        var executable = tool.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? tool : tool + ".exe";
        var directories = new List<string>();
        var configured = Environment.GetEnvironmentVariable("CRYPTICVIDEO_FFMPEG_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) directories.Add(configured);
        directories.Add(AppContext.BaseDirectory);
        directories.Add(Path.Combine(AppContext.BaseDirectory, "ffmpeg"));
        directories.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        foreach (var directory in directories)
        {
            try
            {
                var candidate = Path.Combine(directory.Trim().Trim('"'), executable);
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }

        throw new FileNotFoundException(
            $"Cannot find {executable}. Install FFmpeg and add its bin directory to PATH, " +
            "or set CRYPTICVIDEO_FFMPEG_DIR to the directory containing ffmpeg.exe and ffprobe.exe.");
    }

    /// <summary>
    /// How long reading a file's streams may take. ffprobe reads only the
    /// headers, normally well under a second; it can hang on a network share
    /// that has gone away or a drive that stopped responding. Import holds
    /// the import lock while probing, and opening a project waits for that
    /// lock, so a probe that never returned blocked both until a restart.
    /// </summary>
    internal static TimeSpan ProbeTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public static async Task<MediaAsset> ProbeAsync(string path, CancellationToken cancellationToken = default)
    {
        var info = NewProcess(FindTool("ffprobe"));
        foreach (var argument in new[] { "-v", "error", "-show_format", "-show_streams", "-of", "json", path })
            info.ArgumentList.Add(argument);

        // Cancelling an import, or running out of time, stops ffprobe
        // instead of leaving it running.
        await using var child = await ChildProcess.StartScheduledAsync(info, "Read source metadata",
            cancellationToken, GlobalResourceManager.Priority.Visible, executionLimit: ProbeTimeout);
        var token = child.ExecutionToken;
        var process = child.Process;
        string json, error;
        Task<string>? stdout = null;
        try
        {
            stdout = process.StandardOutput.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            json = await stdout;
            error = await child.Errors.WaitAsync(token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !child.JobCancelled)
        {
            throw new InvalidOperationException(
                $"Reading {Path.GetFileName(path)} took longer than {ProbeTimeout.TotalSeconds:0} seconds, so it was stopped. " +
                "If the file is on a network or removable drive, check that the drive is connected and try again.",
                new TimeoutException());
        }
        finally
        {
            // Portable-proxy probing is part of the admission lease.
            // Join before deletion of the staging file or encoder retry.
            await ChildProcess.StopAndWaitAsync(process);
            try
            {
                await child.Errors.WaitAsync(TimeSpan.FromSeconds(5));
                if (stdout is not null) await stdout.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or TimeoutException) { }
        }
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"ffprobe failed for {Path.GetFileName(path)}: {error.Trim()}");

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var duration = 0.0;
        if (root.TryGetProperty("format", out var format))
            duration = GetNumber(format, "duration");

        bool video = false, audio = false;
        int width = 0, height = 0;
        double fps = 0, nominalFps = 0, videoTimebase = 0;
        string videoCodec = "", audioCodec = "", pixelFormat = "";
        string audioLayout = "", timecode = "";
        int audioRate = 0, rotation = 0, audioStreamCount = 0;
        int? audioChannelCount = null;
        var colour = new MediaColourInfo();
        var camera = new CameraMetadata();
        static string Tag(JsonElement owner, params string[] names)
        {
            if (owner.ValueKind != JsonValueKind.Object ||
                !owner.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
                return "";
            foreach (var name in names)
                foreach (var tag in tags.EnumerateObject())
                    if (tag.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                        tag.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = (tag.Value.GetString() ?? "").Trim();
                        if (value.Length > 0) return value[..Math.Min(value.Length, 256)];
                    }
            return "";
        }
        static CameraMetadata ReadCamera(JsonElement owner, CameraMetadata fallback)
        {
            static string Prefer(string value, string old) => value.Length > 0 ? value : old;
            return new CameraMetadata(
                Prefer(Tag(owner, "com.apple.quicktime.make", "make", "manufacturer"), fallback.Make),
                Prefer(Tag(owner, "com.apple.quicktime.model", "model", "camera_model"), fallback.Model),
                Prefer(Tag(owner, "com.apple.quicktime.creationdate", "creation_time", "date"), fallback.Created),
                Prefer(Tag(owner, "reel_name", "reel", "tape_name"), fallback.Reel),
                Prefer(Tag(owner, "scene"), fallback.Scene),
                Prefer(Tag(owner, "take"), fallback.Take));
        }
        camera = ReadCamera(format, camera);
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var stream in streams.EnumerateArray())
            {
                var type = GetString(stream, "codec_type");
                if (type == "audio")
                {
                    audio = true;
                    audioStreamCount++;
                    if (audioStreamCount == 1)
                    {
                        audioCodec = GetString(stream, "codec_name");
                        audioRate = (int)GetNumber(stream, "sample_rate");
                        audioLayout = GetString(stream, "channel_layout");
                        var channels = GetNumber(stream, "channels");
                        if (channels is > 0 and <= int.MaxValue && channels == Math.Truncate(channels))
                            audioChannelCount = (int)channels;
                    }
                }
                if (type != "video" || video) continue;
                video = true;
                camera = ReadCamera(stream, camera);
                width = (int)GetNumber(stream, "width");
                height = (int)GetNumber(stream, "height");
                var fraction = GetString(stream, "avg_frame_rate");
                fps = ParseRate(fraction);
                nominalFps = ParseRate(GetString(stream, "r_frame_rate"));
                videoTimebase = ParseRate(GetString(stream, "time_base"));
                videoCodec = GetString(stream, "codec_name");
                pixelFormat = GetString(stream, "pix_fmt");
                if (stream.TryGetProperty("tags", out var tags) &&
                    tags.ValueKind == JsonValueKind.Object)
                {
                    if (tags.TryGetProperty("timecode", out var tagTimecode))
                        timecode = tagTimecode.ToString();
                    if (tags.TryGetProperty("rotate", out var tagRotation) &&
                        int.TryParse(tagRotation.ToString(), out var degrees))
                        rotation = degrees;
                }
                if (stream.TryGetProperty("side_data_list", out var rotations) &&
                    rotations.ValueKind == JsonValueKind.Array)
                    foreach (var side in rotations.EnumerateArray())
                    {
                        if (!side.TryGetProperty("rotation", out var value)) continue;
                        if (double.TryParse(value.ToString(), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var degrees))
                            rotation = (int)Math.Round(degrees);
                    }
                var transfer = GetString(stream, "color_transfer");
                var primaries = GetString(stream, "color_primaries");
                var sourceProfile = transfer switch
                {
                    "smpte2084" or "smpte-st-2084" =>
                        SourceColourOverride.Rec2020Pq,
                    "arib-std-b67" => SourceColourOverride.Rec2020Hlg,
                    "bt709" or "iec61966-2-1" =>
                        SourceColourOverride.Rec709,
                    _ => SourceColourOverride.Auto
                };
                // Do not silently mislabel P3/Rec.709-primaries HDR as
                // Rec.2020 HDR. Show it as unclassified until overridden.
                if ((sourceProfile == SourceColourOverride.Rec2020Pq ||
                     sourceProfile == SourceColourOverride.Rec2020Hlg) &&
                    primaries != "bt2020")
                    sourceProfile = SourceColourOverride.Auto;
                var pixel = GetString(stream, "pix_fmt");
                var depth = (int)GetNumber(stream, "bits_per_raw_sample");
                if (depth is <= 0 or > 32)
                {
                    // ffprobe often leaves bits_per_raw_sample empty for
                    // HEVC Main10; pixel format is the reliable fallback.
                    depth = pixel.Contains("p16", StringComparison.OrdinalIgnoreCase)
                        || pixel.Contains("16le", StringComparison.OrdinalIgnoreCase)
                        || pixel.Contains("16be", StringComparison.OrdinalIgnoreCase)
                        ? 16 : pixel.Contains("p12", StringComparison.OrdinalIgnoreCase)
                        ? 12 : pixel.Contains("p10", StringComparison.OrdinalIgnoreCase)
                        || pixel.StartsWith("p010", StringComparison.OrdinalIgnoreCase)
                        || pixel.EndsWith("10le", StringComparison.OrdinalIgnoreCase)
                        || pixel.EndsWith("10be", StringComparison.OrdinalIgnoreCase)
                        ? 10 : 8;
                }
                var maxCll = 0;
                var maxFall = 0;
                if (stream.TryGetProperty("side_data_list", out var data) &&
                    data.ValueKind == JsonValueKind.Array)
                    foreach (var side in data.EnumerateArray())
                    {
                        if (GetString(side, "side_data_type") !=
                            "Content light level metadata") continue;
                        maxCll = (int)GetNumber(side, "max_content");
                        maxFall = (int)GetNumber(side, "max_average");
                    }
                colour = new MediaColourInfo(sourceProfile,
                    BitDepth: depth,
                    FullRange: GetString(stream, "color_range") == "pc",
                    Rgb: pixel.StartsWith("rgb", StringComparison.OrdinalIgnoreCase) ||
                         pixel.StartsWith("bgr", StringComparison.OrdinalIgnoreCase) ||
                         pixel.StartsWith("gbr", StringComparison.OrdinalIgnoreCase),
                    MaxCll: Math.Clamp(maxCll, 0, 10000),
                    MaxFall: Math.Clamp(maxFall, 0, 10000));
                duration = Math.Max(duration, GetNumber(stream, "duration"));
            }
        }

        if (!audio && !video)
            throw new InvalidOperationException("No supported video or audio streams were found.");
        if (GraphicOverlayService.IsImageFile(path) && video)
        {
            // Stills have no intrinsic timeline duration. Allow long trims
            // but default newly inserted still clips to five seconds.
            // FFmpeg input looping supplies repeated frames for any trim.
            duration = 24 * 3600;
            fps = 30;
        }
        if (!(duration > 0) || !double.IsFinite(duration))
            throw new InvalidOperationException("Media has no usable finite duration (live streams are not supported).");

        // Release the header probe's resource lease before requesting any
        // subsequent helper slots. Sampling is bounded and best-effort.
        await child.DisposeAsync();
        bool? variableCadence = null;
        if (video && !GraphicOverlayService.IsImageFile(path) &&
            double.IsFinite(fps) && fps > 0 && videoTimebase > 0)
        {
            if (nominalFps > 0 && Math.Abs(nominalFps - fps) > .001)
                variableCadence = true;
            else
                variableCadence = await ProbeVariableCadenceAsync(path, fps, videoTimebase,
                    duration, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new MediaAsset
        {
            FilePath = path,
            DurationSeconds = duration,
            HasVideo = video,
            HasAudio = audio,
            AudioStreamCount = audioStreamCount,
            AudioChannelCount = audio ? audioChannelCount : 0,
            Width = width,
            Height = height,
            FramesPerSecond = fps,
            NominalFramesPerSecond = nominalFps,
            VariableFrameCadence = variableCadence,
            VideoCodec = videoCodec, AudioCodec = audioCodec,
            PixelFormat = pixelFormat, AudioSampleRate = audioRate,
            AudioChannelLayout = audioLayout, RotationDegrees = rotation,
            SourceTimecode = timecode, Camera = camera,
            ColourInfo = colour
        };
    }

    // Only classify the sampled windows, not the entire recording.
    // Quantised container timestamps may alternate between adjacent ticks
    // for a perfectly uniform rational cadence.
    internal static bool? VariableCadence(IReadOnlyList<double> timestamps,
        IReadOnlyList<double> durations, double fps, double timebase)
    {
        if (!double.IsFinite(fps) || fps <= 0 || !double.IsFinite(timebase) || timebase <= 0)
            return null;
        var step = 1 / fps;
        var tolerance = Math.Max(1.5 * timebase, step * .01);
        var valid = durations.Where(d => double.IsFinite(d) && d > 0).ToArray();
        if (valid.Any(d => Math.Abs(d - step) > tolerance)) return true;
        // Sort presentation timestamps to handle B-frame packet reordering.
        // Exclude both edges: an interval can begin/end inside a GOP.
        var pts = timestamps.Where(double.IsFinite).OrderBy(t => t).ToArray();
        if (pts.Length < 10) return valid.Length >= 8 ? false : null;
        for (int i = 3; i < pts.Length - 2; i++)
            if (Math.Abs(pts[i] - pts[i-1] - step) > tolerance) return true;
        return false;
    }

    private static async Task<bool?> ProbeVariableCadenceAsync(string path, double fps,
        double timebase, double duration, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        bool? evidence = null;
        try
        {
            var starts = duration > 12 ? new[] { 0d, duration / 2 } : new[] { 0d };
            foreach (var start in starts)
            {
                var info = NewProcess(FindTool("ffprobe"));
                foreach (var argument in new[] { "-v", "error", "-select_streams", "v:0",
                    "-read_intervals", start.ToString("0.######", CultureInfo.InvariantCulture) + "%+#128",
                    "-show_packets", "-show_entries", "packet=pts_time,duration_time", "-of", "json", path })
                    info.ArgumentList.Add(argument);
                await using var sample = await ChildProcess.StartScheduledAsync(info, "Sample source frame cadence",
                    deadline.Token, GlobalResourceManager.Priority.Visible, executionLimit: TimeSpan.FromSeconds(5));
                var json = await sample.Process.StandardOutput.ReadToEndAsync(sample.ExecutionToken);
                await sample.WaitForSuccessAsync("Frame cadence probe failed", sample.ExecutionToken);
                using var document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("packets", out var packets)) continue;
                var stamps = new List<double>(); var durations = new List<double>();
                foreach (var packet in packets.EnumerateArray())
                {
                    if (double.TryParse(GetString(packet,"pts_time"), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var pts)) stamps.Add(pts);
                    if (double.TryParse(GetString(packet,"duration_time"), NumberStyles.Float,
                            CultureInfo.InvariantCulture, out var span)) durations.Add(span);
                }
                var detected = VariableCadence(stamps, durations, fps, timebase);
                if (detected == true) return true;
                if (detected == false) evidence = false;
            }
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException) { }
        cancellation.ThrowIfCancellationRequested();
        return evidence;
    }

    private static double GetNumber(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value)) return 0;
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetDouble(out var result) ? result : 0;
        return double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            ? number : 0;
    }

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.ToString() : "";

    private static double ParseRate(string value)
    {
        var parts = value.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator) &&
            denominator > 0)
            return numerator / denominator;
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ? rate : 0;
    }

    private static ProcessStartInfo NewProcess(string executable) => new()
    {
        FileName = executable,
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = false
    };

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Process,string> PreviewFilterFiles = new();

    private static void DeletePreviewFilter(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void CleanupPreviewFilter(Process process)
    {
        if (PreviewFilterFiles.TryGetValue(process,out var path))
        {
            DeletePreviewFilter(path);
            PreviewFilterFiles.Remove(process);
        }
    }

    public static Process StartVideo(string path, double seekSeconds, double durationSeconds,
        bool singleFrame, ClipEffects? effects = null,
        VideoDecodeBackend backend = VideoDecodeBackend.Software,
        PreviewAnimation? animation = null, bool exactSource = false,
        int? verifiedSourceFrames = null, SourceMediaSettings? sourceSettings = null)
    {
        if (backend == VideoDecodeBackend.Direct3D11)
            GpuWorkloadAdmission.Shared.RequireNativeGpu();
        if (backend == VideoDecodeBackend.Direct3D11 && !OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("D3D11 video decoding requires Windows.");

        var info = NewProcess(FindTool("ffmpeg"));
        string? filterGraph = null;
        foreach (var arg in new[] { "-hide_banner", "-loglevel",
            verifiedSourceFrames.HasValue ? "info" : "error", "-nostdin" })
            info.ArgumentList.Add(arg);
        if (verifiedSourceFrames.HasValue)
        {
            info.ArgumentList.Add("-copyts");
            info.ArgumentList.Add("-start_at_zero");
        }

        if (backend == VideoDecodeBackend.Direct3D11)
        {
            // Keep the decoder's output in D3D11 GPU surfaces. This prevents
            // FFmpeg silently falling back to software decoding while claiming
            // that GPU acceleration was selected. hwdownload below explicitly
            // transfers to CPU memory for the Avalonia BGRA bitmap.
            foreach (var arg in new[] {
                "-hwaccel", "d3d11va", "-hwaccel_output_format", "d3d11"
            })
                info.ArgumentList.Add(arg);
        }

        foreach (var arg in new[] { "-ss", Format(seekSeconds), "-i", path, "-an", "-sn", "-dn" })
            info.ArgumentList.Add(arg);

        if (verifiedSourceFrames.HasValue)
        {
            info.ArgumentList.Add("-map");
            info.ArgumentList.Add("0:v:0");
        }

        // D3D11 hardware frames need a transfer before software filters can
        // apply clip transforms, letterboxing and BGRA conversion. NV12 and
        // P010 cover ordinary 8-bit and 10-bit Windows hardware-decoded video.
        var download = backend == VideoDecodeBackend.Direct3D11 ?
            "hwdownload,format=nv12|p010le," : "";
        var fitted = $"{download}{(exactSource || verifiedSourceFrames.HasValue ? "" : $"fps={PreviewFps},")}scale={PreviewWidth}:{PreviewHeight}:force_original_aspect_ratio=decrease";
        var normalise = fitted + $",pad={PreviewWidth}:{PreviewHeight}:(ow-iw)/2:(oh-ih)/2";
        if (verifiedSourceFrames.HasValue) normalise += ",showinfo";
        var animatedVideo = animation is not null && animation.VideoKeyframes.Any(
            k => k.Property != ClipKeyframeProperty.VolumeDb);
        var sourceFilters = SourceProcessingService.Video(sourceSettings?.Correction, sourceSettings?.Effects);
        if (sourceFilters.Length > 0 || (effects is not null && effects.HasVideoTransform) || animatedVideo ||
            animation?.VideoTransition is not (null or VideoTransitionKind.None))
        {
            // Streaming preview transforms use the source clip's local clock.
            // Seeking midway through a clip offsets the animation clock.
            var current = effects ?? new ClipEffects();
            var source = animation?.VideoBase ?? current;
            var frames = animation?.VideoKeyframes ?? Array.Empty<ClipKeyframe>();
            var clock = $"(t+{Signed(animation?.LocalStart ?? 0)})";
            var angle = ClipEffectFilterBuilder.Curve(source, frames,
                ClipKeyframeProperty.Rotation, clock);
            var zoom = ClipEffectFilterBuilder.Curve(source, frames,
                ClipKeyframeProperty.Zoom, clock);
            var x = ClipEffectFilterBuilder.Curve(source, frames,
                ClipKeyframeProperty.PositionX, clock);
            var y = ClipEffectFilterBuilder.Curve(source, frames,
                ClipKeyframeProperty.PositionY, clock);
            var preset = ClipEffectFilterBuilder.Preset(current.EffectPreset);
            var rasterTiming=new MaskRasterTiming(PreviewWidth,PreviewHeight,SequenceFrameRate.Fps30,
                singleFrame?1d/PreviewFps:Math.Max(1d/PreviewFps,durationSeconds));
            var maskFilter = ClipMaskFilterBuilder.VideoRaster(current.Masks?.Where(mask =>
                mask.Application == MaskApplication.Clip), animation?.LocalStart ?? 0,8,"maskrasterdirect_",timing:rasterTiming);
            var cornerPin = CornerPinFilter.Video(current.Masks,animation?.LocalStart ?? 0);
            var effectsMasks = current.Masks?.Where(mask => mask.Enabled &&
                mask.Application == MaskApplication.Effects).ToArray() ?? Array.Empty<ClipMask>();
            var effectMaskFilter = ClipMaskFilterBuilder.CoverageRaster(effectsMasks,
                animation?.LocalStart ?? 0,8,"maskrasterdirectfx_",timing:rasterTiming);
            var stackFilters = StackEffectFilterBuilder.Video(current.EffectStack,
                timeOffset: animation?.LocalStart ?? 0);
            var colourFilters = ClipEffectFilterBuilder.ColourGrade(current.Grade);
            var rotationAnimated = ClipEffectFilterBuilder.Animated(frames, ClipKeyframeProperty.Rotation);
            var zoomAnimated = ClipEffectFilterBuilder.Animated(frames, ClipKeyframeProperty.Zoom);
            var rotation = Math.Abs(current.RotationDegrees) > .0001 || rotationAnimated
                ? rotationAnimated
                    ? $",rotate=a=({angle})*PI/180:ow=ceil(hypot(iw\\,ih)/2)*2:oh=ow:c=none"
                    : $",rotate=a=({angle})*PI/180:ow=rotw(({angle})*PI/180):oh=roth(({angle})*PI/180):c=none"
                : "";
            var scaling = Math.Abs(current.Zoom - 1) > .0001 || zoomAnimated
                ? $",scale=w=trunc(iw*({zoom})):h=trunc(ih*({zoom}))" +
                  (zoomAnimated ? ":eval=frame" : "")
                : "";
            // At clip start a dissolve has zero *evaluated* opacity; using
            // that as a fixed alpha would hide every subsequent frame.
            // Fade filters animate the base opacity from/to transparency.
            var effectiveOpacity = animation is { LocalStart: < .0001 }
                ? animation.VideoBase.Opacity : current.Opacity;
            var opacity = effectiveOpacity < .99999
                ? $",colorchannelmixer=aa={Signed(Math.Clamp(effectiveOpacity, 0, 1))}"
                : "";

            var fades = "";
            if (animation is { VideoTransition: not VideoTransitionKind.None } &&
                animation.LocalStart < .0001)
            {
                var alpha = animation.VideoTransition == VideoTransitionKind.Dissolve ? ":alpha=1" : "";
                var incoming = Math.Clamp(animation.VideoFadeIn, 0, animation.Duration);
                var outgoing = Math.Clamp(animation.VideoFadeOut, 0, animation.Duration - incoming);
                if (incoming > 0)
                    fades += $",fade=t=in:st=0:d={Signed(incoming)}{alpha}";
                if (outgoing > 0)
                    fades += $",fade=t=out:st={Signed(animation.Duration - outgoing)}:d={Signed(outgoing)}{alpha}";
            }
            var maskInput = effectsMasks.Length > 0
                ? ",split=3[directoriginal][directcoverage][directfiltered];[directfiltered]null" : "";
            var maskMerge = effectsMasks.Length > 0
                ? ",format=gbrap[directmasked];[directcoverage]null" + effectMaskFilter +
                    "[directweight];[directoriginal]format=gbrap[directbase];" +
                    "[directbase][directmasked][directweight]maskedmerge=planes=7[directmerged];[directmerged]null"
                : "";
            // Mask coordinates match the fitted raster used by timeline
            // rendering. Composite on the black preview canvas only afterwards.
            var maskRaster = current.Masks?.Any(m=>m.Enabled) == true;
            var pinRaster = current.Masks?.Any(m=>m.Enabled && m.Application==MaskApplication.CornerPin) == true;
            var input = pinRaster
                ? $"{download}{(exactSource || verifiedSourceFrames.HasValue ? "" : $"fps={PreviewFps},")}scale={PreviewWidth}:{PreviewHeight}"
                : maskRaster ? fitted : normalise;
            if (maskRaster && verifiedSourceFrames.HasValue) input += ",showinfo";
            var graph =
                $"[0:v]{input},setsar=1,format=rgba{sourceFilters}{maskInput}{preset}{colourFilters}{stackFilters}{maskMerge}{maskFilter}{cornerPin}{rotation}{scaling}{opacity}{fades}[fg];" +
                $"color=c=black:s={PreviewWidth}x{PreviewHeight}:r={PreviewFps}[bg];" +
                $"[bg][fg]overlay=x=(W-w)/2+({x}):y=(H-h)/2+({y}):eval=frame:shortest=1,format=bgra[v]";
            filterGraph = graph;
            // A filter file is added before the output arguments below.
            info.ArgumentList.Add("-/filter_complex");
            info.ArgumentList.Add(""); // placeholder replaced immediately before launch
            info.ArgumentList.Add("-map");
            info.ArgumentList.Add("[v]");
        }
        else
        {
            info.ArgumentList.Add("-vf");
            info.ArgumentList.Add(normalise);
        }
        if (verifiedSourceFrames.HasValue || exactSource && !singleFrame)
        {
            info.ArgumentList.Add("-fps_mode");
            info.ArgumentList.Add("passthrough");
        }
        info.ArgumentList.Add("-pix_fmt");
        info.ArgumentList.Add("bgra");
        info.ArgumentList.Add("-f");
        info.ArgumentList.Add("rawvideo");
        if (verifiedSourceFrames.HasValue || singleFrame)
        {
            info.ArgumentList.Add("-frames:v");
            info.ArgumentList.Add((verifiedSourceFrames ?? 1).ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            info.ArgumentList.Add("-t");
            info.ArgumentList.Add(Format(durationSeconds));
        }
        info.ArgumentList.Add("pipe:1");
        if (filterGraph is null)
            return ChildProcess.StartTracked(info, "FFmpeg video decoder");
        var filterPath = Path.Combine(Path.GetTempPath(), "CrypticVideo-mask-" + Guid.NewGuid().ToString("N") + ".ffgraph");
        Process? decoder = null;
        try
        {
            File.WriteAllText(filterPath, filterGraph, new System.Text.UTF8Encoding(false));
            var argumentIndex = info.ArgumentList.IndexOf("-/filter_complex");
            info.ArgumentList[argumentIndex + 1] = filterPath;
            decoder = ChildProcess.StartTracked(info, "FFmpeg video decoder");
            PreviewFilterFiles.Add(decoder,filterPath);
            decoder.Exited += (sender, _) =>
            {
                if(sender is Process exited) CleanupPreviewFilter(exited);
            };
            decoder.EnableRaisingEvents = true;
            if (decoder.HasExited) CleanupPreviewFilter(decoder);
            return decoder;
        }
        catch
        {
            ChildProcess.Kill(decoder);
            decoder?.Dispose();
            DeletePreviewFilter(filterPath);
            throw;
        }
    }

    public static Process StartAudio(string path, double seekSeconds, double durationSeconds,
        double volumeDb = 0, PreviewAnimation? animation = null)
    {
        var info = NewProcess(FindTool("ffmpeg"));
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-ss", Format(seekSeconds),
            "-i", path, "-vn", "-sn", "-dn" })
            info.ArgumentList.Add(arg);
        if (animation is not null)
        {
            var clock = $"(t+{Signed(animation.LocalStart)})";
            var gain = ClipEffectFilterBuilder.Curve(animation.AudioBase,
                animation.AudioKeyframes, ClipKeyframeProperty.VolumeDb, clock);
            var filter = $"asetpts=PTS-STARTPTS,volume=pow(10\\,({gain})/20):eval=frame";
            if (animation.AudioTransition != AudioTransitionKind.None &&
                animation.LocalStart < .0001)
            {
                var incoming = Math.Clamp(animation.AudioFadeIn, 0, animation.Duration);
                var outgoing = Math.Clamp(animation.AudioFadeOut, 0, animation.Duration - incoming);
                if (incoming > 0)
                    filter += $",afade=t=in:st=0:d={Signed(incoming)}";
                if (outgoing > 0)
                    filter += $",afade=t=out:st={Signed(animation.Duration - outgoing)}:d={Signed(outgoing)}";
            }
            // Dense curves can exceed the Windows command-line limit.
            // Reuse the preview filter-file lifetime for audio as well.
            info.ArgumentList.Add("-/af");
            info.ArgumentList.Add(filter);
        }
        else if (Math.Abs(volumeDb) > 0.0001)
        {
            info.ArgumentList.Add("-af");
            info.ArgumentList.Add($"volume={Signed(Math.Clamp(volumeDb, -60, 12))}dB");
        }
        foreach (var arg in new[] { "-ar", "48000", "-ac", "2",
            "-acodec", "pcm_s16le", "-t", Format(durationSeconds), "-f", "s16le", "pipe:1" })
            info.ArgumentList.Add(arg);
        var filterIndex=info.ArgumentList.IndexOf("-/af");
        if(filterIndex<0)return ChildProcess.StartTracked(info,"FFmpeg audio decoder");
        var filterPath=Path.Combine(Path.GetTempPath(),"CrypticVideo-audio-"+Guid.NewGuid().ToString("N")+".ffgraph");
        Process? decoder=null;
        try
        {
            File.WriteAllText(filterPath,info.ArgumentList[filterIndex+1],new System.Text.UTF8Encoding(false));
            info.ArgumentList[filterIndex+1]=filterPath;
            decoder=ChildProcess.StartTracked(info,"FFmpeg audio decoder");
            PreviewFilterFiles.Add(decoder,filterPath);
            decoder.Exited+=(sender,_)=>{if(sender is Process exited)CleanupPreviewFilter(exited);};
            decoder.EnableRaisingEvents=true;
            if(decoder.HasExited)CleanupPreviewFilter(decoder);
            return decoder;
        }
        catch
        {
            ChildProcess.Kill(decoder);decoder?.Dispose();DeletePreviewFilter(filterPath);throw;
        }
    }

    public static async Task<byte[]?> DecodeStillAsync(string path, double seconds,
        CancellationToken token, ClipEffects? effects = null,
        PreviewDecodeMode mode = PreviewDecodeMode.Auto, bool exactSource = false,
        SourceMediaSettings? sourceSettings = null)
    {
        if (mode == PreviewDecodeMode.Auto && CanUseD3D11(path))
        {
            try
            {
                var pixels = await DecodeStillAttemptAsync(path, seconds, token,
                    effects, VideoDecodeBackend.Direct3D11, exactSource, sourceSettings);
                if (pixels is not null) return pixels;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                RememberGpuFailure(path);
                // A GPU/driver/filter failure must not break frame stepping.
            }
        }
        return await DecodeStillAttemptAsync(path, seconds, token,
            effects, VideoDecodeBackend.Software, exactSource, sourceSettings);
    }

    private static async Task<byte[]?> DecodeStillAttemptAsync(
        string path, double seconds, CancellationToken token,
        ClipEffects? effects, VideoDecodeBackend backend, bool exactSource,
        SourceMediaSettings? sourceSettings)
    {
        using var process = StartVideo(path, seconds, 0, singleFrame: true,
            effects: effects, backend: backend, exactSource: exactSource, sourceSettings: sourceSettings);
        var stderr = ChildProcess.ReadTailAsync(process.StandardError, ChildProcess.ErrorTailChars);
        byte[]? pixels = new byte[FrameByteCount];
        try
        {
            try { await process.StandardOutput.BaseStream.ReadExactlyAsync(pixels, token); }
            catch (EndOfStreamException) { pixels = null; }
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0)
                throw new InvalidOperationException(
                    $"FFmpeg {backend} still-frame decode failed: {(await stderr).Trim()}");
            return pixels;
        }
        finally
        {
            Kill(process);
            try { await stderr; }
            catch (IOException) { /* A canceled decoder may close its error pipe. */ }
        }
    }

    private static readonly SourceTimestampIndex SourceTimestamps = new();

    private static string? SourceTimestampKey(MediaAsset media)
    {
        var file = new FileInfo(media.FilePath);
        return file.Exists ? FormattableString.Invariant(
            $"{file.FullName.Length}:{file.FullName}:{file.Length}:{file.LastWriteTimeUtc.Ticks}:{media.SourceGeneration}") : null;
    }

    internal static async Task<double?> ProbeAdjacentVideoFrameTimeAsync(MediaAsset media,
        double desired, int direction, CancellationToken cancellation)
    {
        if (media.IsStillImage || direction == 0) return null;
        var key = SourceTimestampKey(media);
        if (key is null) return null;
        var floor = await ProbeVideoFrameTimeAsync(media, desired, cancellation).ConfigureAwait(false);
        if (floor is not double current || key != SourceTimestampKey(media)) return null;
        if (SourceTimestamps.TryAdjacent(key, current, direction, out var adjacent))
            return adjacent;
        // At a partial window boundary, refresh around the verified current
        // sample. Never substitute nominal frame-rate arithmetic for unknown PTS.
        var result = await ProbeVideoFrameTimeAsync(media, current, cancellation,
            refresh: true, adjacentDirection: Math.Sign(direction)).ConfigureAwait(false);
        return key == SourceTimestampKey(media) ? result : null;
    }

    // Probe real video samples, including files whose audio outlasts video.
    internal static async Task<double?> ProbeVideoFrameTimeAsync(MediaAsset media,
        double desired, CancellationToken cancellation, bool refresh = false, int adjacentDirection = 0)
    {
        if (media.IsStillImage) return 0;
        cancellation.ThrowIfCancellationRequested();
        var key = SourceTimestampKey(media);
        var gridRequest = TrimSourceFrameCache.CanStream(media, desired, out _);
        if (!refresh && adjacentDirection == 0 && !gridRequest && key is not null && SourceTimestamps.TryFloor(key, desired + 1e-6, out var cached))
        {
            RendererProfiler.CacheHit();
            return cached;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        async Task<JsonDocument> Probe(params string[] arguments)
        {
            var info = NewProcess(FindTool("ffprobe"));
            foreach (var arg in new[] { "-v", "error", "-select_streams", "v:0", "-of", "json" })
                info.ArgumentList.Add(arg);
            foreach (var arg in arguments) info.ArgumentList.Add(arg);
            info.ArgumentList.Add(media.FilePath);
            using var child = ChildProcess.Start(info, "Video frame timestamp probe", token);
            var read = child.Process.StandardOutput.ReadToEndAsync(token);
            await child.WaitForSuccessAsync("Video frame timestamp probe failed", token);
            return JsonDocument.Parse(await read);
        }
        string N(double t) => t.ToString("0.######", CultureInfo.InvariantCulture);
        try
        {
            using var header = await Probe("-show_entries", "format=start_time:stream=start_time,duration");
            var root = header.RootElement;
            var origin = root.TryGetProperty("format", out var format) ? GetNumber(format, "start_time") : 0;
            var target = Math.Max(0, desired);
            if (root.TryGetProperty("streams", out var streams) && streams.GetArrayLength() > 0)
            {
                var stream = streams[0];
                var duration = GetNumber(stream, "duration");
                var start = GetNumber(stream, "start_time");
                if (duration > 0) target = Math.Min(target, Math.Max(0, start - origin + duration));
            }
            // Expand the requested side; a floor match cannot end an adjacent search.
            foreach (var radius in adjacentDirection == 0
                ? new[] { 2d, 30d, 120d } : new[] { 2d, 8d, 30d, 120d, 600d })
            {
                var back = adjacentDirection > 0 ? 2d : radius;
                var begin = Math.Max(origin, origin + target - back);
                var end = origin + target + (adjacentDirection > 0 ? radius : 2d);
                using var frames = await Probe("-read_intervals", N(begin) + "%" + N(end),
                    "-show_frames", "-show_entries", "frame=best_effort_timestamp_time");
                if (!frames.RootElement.TryGetProperty("frames", out var samples)) continue;
                var times = samples.EnumerateArray().Select(frame =>
                    double.TryParse(GetString(frame, "best_effort_timestamp_time"),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)
                        ? pts - origin : double.NaN)
                    .Where(t => double.IsFinite(t) && t >= -1e-6).OrderBy(t => t).ToArray();
                // A bounded probe may begin at an earlier keyframe, but only
                // intervals between actual decoded samples are reusable.
                token.ThrowIfCancellationRequested();
                if (key is not null && SourceTimestampKey(media) != key) return null;
                if (key is not null)
                {
                    var pivot = Array.BinarySearch(times, target);
                    if (pivot < 0) pivot = ~pivot;
                    SourceTimestamps.Add(key, times.Skip(Math.Max(0, pivot - 4096)).Take(8192));
                }
                if (adjacentDirection != 0)
                {
                    var current = Array.FindIndex(times, t => Math.Abs(t - desired) <= 1e-6);
                    if (current >= 0)
                    {
                        var next = current + adjacentDirection;
                        while (next >= 0 && next < times.Length &&
                            Math.Abs(times[next] - times[current]) <= 1e-9) next += adjacentDirection;
                        if (next >= 0 && next < times.Length) return Math.Max(0, times[next]);
                    }
                    continue;
                }
                if (TrimSourceFrameCache.CanStream(media, desired, out var grid))
                {
                    var aligned = times.Where(t => TrimSourceFrameCache.MatchesGrid(t, grid, media.FramesPerSecond))
                        .OrderBy(t => Math.Abs(t - desired)).DefaultIfEmpty(double.NaN).First();
                    if (double.IsFinite(aligned)) return Math.Max(0, aligned);
                }
                var preceding = times.Where(t => t <= target + 1e-6).DefaultIfEmpty(double.NaN).Max();
                if (double.IsFinite(preceding)) return Math.Max(0, preceding);
                if (target < .01 && times.Length > 0) return Math.Max(0, times[0]);
            }
            return null;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new TimeoutException("Video frame timestamp probe timed out.");
        }
    }

    public static void Kill(Process? process)
    {
        ChildProcess.Kill(process);
        if(process is not null) CleanupPreviewFilter(process);
    }

    private static string Signed(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
    private static string Format(double value) => Math.Max(0, value).ToString("0.######", CultureInfo.InvariantCulture);
}
