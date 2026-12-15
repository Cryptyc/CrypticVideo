using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

/// <summary>Opt-in hardware acceptance check. It must not pass on FFmpeg fallback.</summary>
internal static class NativeExportSmoke
{
    private sealed class InlineProgress(Action<RenderProgress> report) : IProgress<RenderProgress>
    {
        public void Report(RenderProgress value) => report(value);
    }

    internal static async Task RunAsync(string fixture)
    {
        if (!OperatingSystem.IsWindows() || !NativeGpuDecoder.IsInstalled)
            throw new InvalidOperationException("Windows and the rebuilt native GPU DLL/runtime are required.");
        var previous = Environment.GetEnvironmentVariable(NativeGpuExportService.OptInVariable);
        var directory = Path.Combine(Path.GetTempPath(), "cv-native-export-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Environment.SetEnvironmentVariable(NativeGpuExportService.OptInVariable, "1");
            var source = Path.GetFullPath(fixture);
            var media = await FfmpegMediaService.ProbeAsync(source);
            if (!media.HasVideo || !media.HasAudio || media.Width != 1920 || media.Height != 1080 ||
                Math.Abs(media.FramesPerSecond - 30) > .001 || media.DurationSeconds < 3)
                throw new ArgumentException("Supply at least three seconds of moving 1080p30 SDR video with audio.");
            var rate = SequenceFrameRate.Fps30;
            var duration = SequenceTimecode.SecondsAt(90, rate);
            var clip = new RenderClip("native smoke", source, 0, 0, duration, 0,
                new ClipEffects(), false, true, "", Array.Empty<ClipKeyframe>(),
                VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
                ColourInfo: media.ColourInfo);
            var sequence = new RenderSequence(new[] { clip }, duration,
                SequenceSettings.Default with { Width = 1920, Height = 1080, FrameRate = rate },
                ColourSettings: new ColourManagementSettings());
            var progress = new InlineProgress(value =>
                Console.WriteLine($"{value.Fraction:P0} {value.Detail}"));
            var settings = new ExportSettings(Path.Combine(directory, "h264.mp4"),
                "auto", 1920, 1080, 12000, Mode: ExportEncoderMode.Automatic);
            foreach (var codec in new[] { ExportVideoCodec.H264, ExportVideoCodec.Hevc })
            {
                var output = Path.Combine(directory, codec + ".mp4");
                var result = await TimelineRenderService.RenderAsync(sequence,
                    settings with { Codec = codec, Destination = output },
                    progress, CancellationToken.None);
                if (!result.UsedNativeGpuCompositing || !result.UsedGpu || result.FellBack ||
                    !File.Exists(output) ||
                    !new[] { codec == ExportVideoCodec.Hevc ? "hevc_nvenc" : "h264_nvenc",
                        codec == ExportVideoCodec.Hevc ? "hevc_qsv" : "h264_qsv",
                        codec == ExportVideoCodec.Hevc ? "hevc_amf" : "h264_amf" }.Contains(result.Encoder))
                    throw new InvalidOperationException($"{codec} did not complete the native GPU path.");
                Console.WriteLine($"Native {codec}: {result.Encoder}");
            }

            var software = await TimelineRenderService.RenderAsync(sequence,
                settings with { Destination = Path.Combine(directory, "software.mp4"),
                    Mode = ExportEncoderMode.SoftwareOnly }, progress, CancellationToken.None);
            if (software.UsedNativeGpuCompositing || software.UsedGpu)
                throw new InvalidOperationException("Software-only export entered native GPU path.");

            var sentinel = Path.Combine(directory, "existing.mp4");
            await File.WriteAllTextAsync(sentinel, "previous completed output");
            using var cancel = new CancellationTokenSource();
            var sawNative = false;
            var cancelProgress = new InlineProgress(value =>
            {
                if (value.Detail.StartsWith("Native GPU video:", StringComparison.Ordinal))
                {
                    sawNative = true;
                    cancel.Cancel();
                }
            });
            try
            {
                await TimelineRenderService.RenderAsync(sequence,
                    settings with { Destination = sentinel }, cancelProgress, cancel.Token);
                throw new InvalidOperationException("Cancellation was ignored.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested && sawNative) { }
            if (await File.ReadAllTextAsync(sentinel) != "previous completed output")
                throw new InvalidOperationException("Canceled native export replaced existing output.");
            if (Directory.EnumerateFiles(directory, ".crypticvideo-*").Any())
                throw new InvalidOperationException("Native export leaked temporary output files.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(NativeGpuExportService.OptInVariable, previous);
            Directory.Delete(directory, recursive: true);
        }
    }
}
