using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Separate transactional professional delivery path. It uses the SAME
/// compositor as MP4 but switches FFmpeg encoders, muxers and pixel formats
/// appropriate for intermediate masters and image sequences.
/// </summary>
internal static class ProfessionalRenderService
{
    internal static string Extension(ProfessionalExportFormat format) =>
        format switch
        {
            ProfessionalExportFormat.Mp4 => ".mp4",
            ProfessionalExportFormat.MovProRes or
                ProfessionalExportFormat.MovDnxHr => ".mov",
            ProfessionalExportFormat.PngSequence => ".png",
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };

    internal static string Label(ProfessionalExportFormat format) =>
        format switch
        {
            ProfessionalExportFormat.Mp4 => "MP4 • H.264 / HEVC",
            ProfessionalExportFormat.MovProRes => "MOV • Apple ProRes",
            ProfessionalExportFormat.MovDnxHr => "MOV • Avid DNxHR",
            ProfessionalExportFormat.PngSequence => "PNG image sequence",
            _ => "Unknown"
        };

    private static string Encoder(ExportSettings settings) =>
        settings.Format switch
        {
            ProfessionalExportFormat.MovProRes => "prores_ks",
            ProfessionalExportFormat.MovDnxHr => "dnxhd",
            ProfessionalExportFormat.PngSequence => "png",
            _ => settings.TwoPass ? "libx264" : settings.Codec switch
            {
                ExportVideoCodec.Hevc => "libx265",
                _ => "libx264"
            }
        };

    private static string VideoFormat(ExportSettings settings) =>
        settings.Format switch
        {
            ProfessionalExportFormat.MovProRes when
                settings.MasterProfile == ProfessionalMasterProfile.TenBit =>
                "yuva444p10le",
            ProfessionalExportFormat.MovProRes => "yuv422p10le",
            ProfessionalExportFormat.MovDnxHr when
                settings.MasterProfile == ProfessionalMasterProfile.TenBit =>
                "yuv422p10le",
            ProfessionalExportFormat.MovDnxHr => "yuv422p",
            ProfessionalExportFormat.PngSequence => "rgb24",
            _ when settings.OutputColour != VideoColourSpace.Rec709 => "yuv420p10le",
            _ => "yuv420p"
        };

    private static string DnxProfile(ProfessionalMasterProfile profile) =>
        profile switch
        {
            ProfessionalMasterProfile.TenBit => "dnxhr_hqx",
            ProfessionalMasterProfile.HighQuality => "dnxhr_hq",
            _ => "dnxhr_sq"
        };

    private static async Task RequireEncoderAsync(string encoder, CancellationToken token)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.ArgumentList.Add("-hide_banner");
        info.ArgumentList.Add("-encoders");
        using var process = Process.Start(info) ??
            throw new InvalidOperationException("Could not start FFmpeg encoder discovery.");
        using var registration = token.Register(() => FfmpegMediaService.Kill(process));
        var standard = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var listing = await standard;
        var detail = await error;
        if (process.ExitCode != 0)
            throw new InvalidOperationException("Cannot query FFmpeg encoders: " + detail);
        if (!listing.Split('\n').Any(line =>
            line.TrimStart().StartsWith("V", StringComparison.Ordinal) &&
            line.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Skip(1).FirstOrDefault() == encoder))
            throw new InvalidOperationException(
                $"FFmpeg does not contain the {encoder} encoder. Use a build with it enabled.");
    }

    internal static async Task<ExportResult> RenderAsync(RenderSequence sequence,
        ExportSettings settings, IProgress<RenderProgress>? progress,
        CancellationToken token, bool background)
    {
        TimelineRenderService.ValidateSettings(sequence, settings);
        var encoder = Encoder(settings);
        await RequireEncoderAsync(encoder, token);
        var target = Path.GetFullPath(settings.Destination);
        var outputFolder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(outputFolder);
        var isSequence = settings.Format == ProfessionalExportFormat.PngSequence;
        // Image delivery uses a new directory, never individual files scattered
        // into the media folder or an existing directory whose files we might
        // accidentally overwrite.
        var frameFolder = Path.Combine(outputFolder,
            Path.GetFileNameWithoutExtension(target) + "_frames");
        if (isSequence && (Directory.Exists(frameFolder) || File.Exists(frameFolder)))
            throw new IOException($"Image sequence folder already exists: {frameFolder}");
        var temporary = isSequence
            ? Path.Combine(outputFolder, $".crypticvideo-frames-{Guid.NewGuid():N}")
            : Path.Combine(outputFolder, $".crypticvideo-master-{Guid.NewGuid():N}" +
                Extension(settings.Format));
        var script = Path.Combine(Path.GetTempPath(),
            $"crypticvideo-master-{Guid.NewGuid():N}.txt");
        var passes = Path.Combine(Path.GetTempPath(),
            $"crypticvideo-pass-{Guid.NewGuid():N}");
        var subtitleCopy = Path.Combine(Path.GetTempPath(),
            $"crypticvideo-subtitles-{Guid.NewGuid():N}.srt");
        var subtitleSource = settings.SubtitleFile;
        var hasAudio = !isSequence && TimelineRenderService.HasAudio(sequence);
        try
        {
            if (isSequence) Directory.CreateDirectory(temporary);
            if (settings.SubtitleSrtText is not null)
            {
                await File.WriteAllTextAsync(subtitleCopy,
                    settings.SubtitleSrtText, token);
                subtitleSource = subtitleCopy;
            }
            var output = isSequence ? Path.Combine(temporary, "frame_%06d.png") : temporary;
            var totalPasses = settings.TwoPass ? 2 : 1;
            for (var pass = 1; pass <= totalPasses; pass++)
            {
                token.ThrowIfCancellationRequested();
                var firstPass = settings.TwoPass && pass == 1;
                var graph = TimelineRenderService.BuildFilterGraph(
                    sequence, settings, includeAudio: hasAudio && !firstPass);
                if (settings.Format != ProfessionalExportFormat.Mp4)
                {
                    // Convert directly from the composited working image to
                    // the delivery pixel format. Never downsample to 4:2:0
                    // and then expand to 4:2:2/4:4:4 or RGB, which would
                    // irreversibly discard chroma before master encoding.
                    const string sdrOutput = "format=yuv420p[vout]";
                    if (!graph.Contains(sdrOutput, StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            "Unexpected professional SDR compositor output.");
                    graph = graph.Replace(sdrOutput,
                        $"format={VideoFormat(settings)}[vout]",
                        StringComparison.Ordinal);
                }
                await File.WriteAllTextAsync(script, graph, token);
                var info = BuildProcess(sequence, settings, encoder, script,
                    output, passes, pass, firstPass, hasAudio && !firstPass,
                    subtitleSource);
                progress?.Report(new RenderProgress((pass - 1d) / totalPasses,
                    firstPass ? "Analysing video (pass 1 of 2)…" :
                    $"Encoding {Label(settings.Format)}" +
                    (settings.TwoPass ? " (pass 2 of 2)…" : "…")));
                using var process = Process.Start(info) ??
                    throw new InvalidOperationException("Cannot launch FFmpeg renderer.");
                if (background)
                {
                    try { process.PriorityClass = ProcessPriorityClass.BelowNormal; }
                    catch (Exception ex) when (ex is InvalidOperationException or
                        System.ComponentModel.Win32Exception or PlatformNotSupportedException) { }
                }
                using var registration = token.Register(() => FfmpegMediaService.Kill(process));
                var errors = DrainErrorsAsync(process.StandardError);
                var updates = ReadProgressAsync(process.StandardOutput,
                    sequence.DurationSeconds, progress, pass, totalPasses);
                try
                {
                    await process.WaitForExitAsync(token);
                    await Task.WhenAll(errors, updates);
                    token.ThrowIfCancellationRequested();
                    if (process.ExitCode != 0)
                        throw new InvalidOperationException(
                            $"FFmpeg {encoder} failed with exit code {process.ExitCode}: " +
                            await errors);
                }
                finally
                {
                    FfmpegMediaService.Kill(process);
                    try { await Task.WhenAll(errors, updates); }
                    catch (Exception ex) when (ex is IOException or
                        ObjectDisposedException or OperationCanceledException) { }
                }
            }
            if (isSequence)
            {
                if (!Directory.EnumerateFiles(temporary, "frame_*.png").Any())
                    throw new InvalidOperationException("FFmpeg produced no PNG frames.");
                // The destination folder is required to be new; a failed
                // render never alters a previously delivered image sequence.
                Directory.Move(temporary, frameFolder);
            }
            else
            {
                var file = new FileInfo(temporary);
                if (!file.Exists || file.Length == 0)
                    throw new InvalidOperationException("FFmpeg produced an empty output file.");
                File.Move(temporary, target, overwrite: true);
            }
            progress?.Report(new RenderProgress(1, "Professional export complete."));
            return new ExportResult(encoder, false, false, false);
        }
        finally
        {
            TryDelete(script);
            TryDelete(subtitleCopy);
            TryDelete(temporary);
            if (Directory.Exists(temporary))
            {
                try { Directory.Delete(temporary, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            foreach (var log in Directory.GetFiles(Path.GetTempPath(),
                Path.GetFileName(passes) + "*"))
                TryDelete(log);
        }
    }

    private static ProcessStartInfo BuildProcess(RenderSequence sequence,
        ExportSettings settings, string encoder, string filterScript,
        string output, string passFile, int pass, bool firstPass, bool includeAudio,
        string? subtitleSource)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        void Add(params string[] arguments)
        {
            foreach (var arg in arguments) info.ArgumentList.Add(arg);
        }
        Add("-hide_banner", "-loglevel", "error", "-nostdin",
            "-stats_period", "0.4", "-progress", "pipe:1");

        foreach (var clip in TimelineNestedGraph.LeafInputs(sequence))
        {
            if (clip.IsStillImage)
                Add("-loop", "1", "-framerate",
                    sequence.FramesPerSecond.ToString(CultureInfo.InvariantCulture),
                    "-t", Number(clip.Duration), "-i", clip.SourcePath);
            else
            {
                var (seek, span) = TimeRemapFilterBuilder.InputSpan(
                    clip, sequence.FramesPerSecond);
                Add("-ss", Number(seek), "-t", Number(span), "-i", clip.SourcePath);
            }
        }

        var hasSubtitle = !firstPass && subtitleSource is not null &&
            settings.Format != ProfessionalExportFormat.PngSequence;
        var subtitleInputIndex = TimelineNestedGraph.LeafInputs(sequence).Count;
        if (hasSubtitle) Add("-i", subtitleSource!);
        Add("-/filter_complex", filterScript, "-map", "[vout]");
        if (includeAudio) Add("-map", "[aout]");
        else Add("-an");
        if (hasSubtitle)
            Add("-map", $"{subtitleInputIndex}:s:0", "-c:s", "mov_text",
                "-metadata:s:s:0", "language=und");

        Add("-c:v", encoder, "-pix_fmt", VideoFormat(settings),
            "-r", sequence.FramesPerSecond.ToString(CultureInfo.InvariantCulture),
            "-t", Number(sequence.DurationSeconds));
        if (settings.Format == ProfessionalExportFormat.MovProRes)
        {
            var profiles = settings.MasterProfile switch
            {
                ProfessionalMasterProfile.Standard => "2",
                ProfessionalMasterProfile.HighQuality => "3",
                _ => "4"
            };
            // Preserve FFmpeg's own vendor identity; do not falsely tag
            // third-party encodes as originating from Apple's encoder.
            Add("-profile:v", profiles);
        }
        else if (settings.Format == ProfessionalExportFormat.MovDnxHr)
        {
            Add("-profile:v", DnxProfile(settings.MasterProfile));
        }
        else if (settings.Format == ProfessionalExportFormat.PngSequence)
        {
            Add("-start_number", "1", "-frames:v",
                Math.Max(1, (int)Math.Ceiling(sequence.DurationSeconds *
                    sequence.FramesPerSecond)).ToString(CultureInfo.InvariantCulture));
        }
        else
        {
            Add("-b:v", settings.VideoBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k",
                "-g", (sequence.FramesPerSecond * 2).ToString(CultureInfo.InvariantCulture));
            if (settings.TwoPass)
                Add("-pass", pass.ToString(CultureInfo.InvariantCulture),
                    "-passlogfile", passFile);
            if (settings.Codec == ExportVideoCodec.Hevc)
            {
                Add("-tag:v", "hvc1");
                if (settings.OutputColour == VideoColourSpace.Rec2020Pq)
                {
                    var colour = sequence.ColourSettings ??
                        new ColourManagementSettings();
                    Add("-x265-params", "hdr10=1:max-cll=" +
                        colour.ExportMaxCll + "," + colour.ExportMaxFall);
                }
            }
        }

        if (includeAudio)
        {
            if (settings.Format == ProfessionalExportFormat.Mp4)
                Add("-c:a", "aac", "-b:a",
                    settings.AudioBitrateKbps.ToString(CultureInfo.InvariantCulture) + "k");
            else Add("-c:a", "pcm_s24le");
            Add("-ar", "48000", "-ac", "2");
        }
        var profile = settings.OutputColour;
        Add("-color_primaries", VideoColourManagement.PrimariesTag(profile),
            "-color_trc", VideoColourManagement.TransferTag(profile),
            "-colorspace", VideoColourManagement.MatrixTag(profile),
            "-color_range", settings.Format == ProfessionalExportFormat.PngSequence ?
                "pc" : "tv");

        if (firstPass)
            Add("-f", "null", "-");
        else if (settings.Format == ProfessionalExportFormat.PngSequence)
            Add("-f", "image2", "-y", output);
        else
        {
            if (settings.Format == ProfessionalExportFormat.Mp4)
                Add("-movflags", "+faststart");
            Add("-y", output);
        }
        return info;
    }

    private static async Task<string> DrainErrorsAsync(StreamReader reader)
    {
        var lines = new Queue<string>();
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            if (lines.Count >= 32) lines.Dequeue();
            lines.Enqueue(line);
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static async Task ReadProgressAsync(StreamReader reader,
        double duration, IProgress<RenderProgress>? progress, int pass, int passes)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            if (!line.StartsWith("out_time=", StringComparison.Ordinal)) continue;
            if (!TimeSpan.TryParse(line[9..], CultureInfo.InvariantCulture, out var clock))
                continue;
            var fraction = Math.Clamp(
                ((pass - 1) + clock.TotalSeconds / duration) / passes, 0, .999);
            progress?.Report(new RenderProgress(fraction,
                $"Pass {pass}/{passes}: {clock:hh\\:mm\\:ss} / " +
                $"{TimeSpan.FromSeconds(duration):hh\\:mm\\:ss}"));
        }
    }

    private static string Number(double n) =>
        n.ToString("0.######", CultureInfo.InvariantCulture);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
