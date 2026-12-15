using System.Diagnostics;
using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

/// <summary>Opt-in hardware acceptance. No fallback is counted as native success.</summary>
internal static class NativeExportSmoke
{
    private sealed class InlineProgress(Action<RenderProgress> report) : IProgress<RenderProgress>
    {
        public void Report(RenderProgress value) => report(value);
    }

    private static async Task<float[]> ReadSurroundWindowAsync(string path)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin",
            "-i", path, "-ss", "0.5", "-t", "0.5", "-map", "0:a:0",
            "-vn", "-c:a", "pcm_f32le", "-f", "f32le", "pipe:1" })
            info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info,
            "Native export surround PCM proof", CancellationToken.None,
            GlobalResourceManager.Priority.Normal, executionLimit: TimeSpan.FromSeconds(45));
        // 0.5 s of 48 kHz six-channel float PCM, no channel conversion.
        const int sampleCount = 24000 * 6;
        var bytes = new byte[sampleCount * sizeof(float)];
        var pipe = child.Process.StandardOutput.BaseStream;
        await pipe.ReadExactlyAsync(bytes, child.ExecutionToken);
        if (await pipe.ReadAsync(new byte[1], child.ExecutionToken) != 0)
            throw new InvalidOperationException("Unexpected extra surround samples.");
        await child.Process.WaitForExitAsync(child.ExecutionToken);
        child.ThrowIfStopped();
        if (child.Process.ExitCode != 0)
            throw new InvalidOperationException("Surround decode failed: " + await child.Errors);
        var samples = new float[sampleCount];
        Buffer.BlockCopy(bytes, 0, samples, 0, bytes.Length);
        if (samples.Any(x => !float.IsFinite(x)))
            throw new InvalidOperationException("Nonfinite decoded audio sample.");
        return samples;
    }

    private static double[] ChannelEnergy(float[] samples)
    {
        var energy = new double[6];
        for (int i = 0; i < samples.Length; ++i)
            energy[i % 6] += (double)samples[i] * samples[i];
        return energy.Select(x => x / (samples.Length / 6)).ToArray();
    }

    internal static async Task RunAsync(string fixture, bool av1 = false, bool benchmark = false)
    {
        if (!OperatingSystem.IsWindows() || !NativeGpuDecoder.IsInstalled)
            throw new InvalidOperationException("Windows and the rebuilt native GPU DLL/runtime are required.");
        var previous = Environment.GetEnvironmentVariable(NativeGpuExportService.OptInVariable);
        var previousHdr = Environment.GetEnvironmentVariable(NativeGpuExportService.HdrOptInVariable);
        var directory = Path.Combine(Path.GetTempPath(), "cv-native-export-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Environment.SetEnvironmentVariable(NativeGpuExportService.OptInVariable, "1");
            Environment.SetEnvironmentVariable(NativeGpuExportService.HdrOptInVariable, "1");
            var source = Path.GetFullPath(fixture);
            var media = await FfmpegMediaService.ProbeAsync(source);
            var rate = SequenceFrameRate.Nearest(media.FramesPerSecond);
            if (!media.HasVideo || !media.HasAudio || rate is null ||
                Math.Abs(media.FramesPerSecond - rate.Value) > .001 || media.DurationSeconds < 3 ||
                media.Width is < 128 or > 3840 || media.Height is < 128 or > 2160 ||
                (media.Width & 1) != 0 || (media.Height & 1) != 0 ||
                media.ColourInfo is null)
                throw new ArgumentException("Supply at least three seconds of tagged, even-sized, constant-rate video with audio.");
            var colour = media.ColourInfo.Profile;
            var hdr = colour != VideoColourSpace.Rec709;
            if (av1 && hdr) throw new ArgumentException("AV1 acceptance currently requires SDR.");
            var count = (long)Math.Floor(Math.Min(media.DurationSeconds - .1,
                benchmark ? 30 : 3) * rate.Value);
            var duration = SequenceTimecode.SecondsAt(count, rate);
            var clip = new RenderClip("native smoke", source, 0, 0, duration, 0,
                new ClipEffects(), false, true, "", Array.Empty<ClipKeyframe>(),
                VideoTransitionKind.None, 0, 0, AudioTransitionKind.None, 0, 0,
                ColourInfo: media.ColourInfo);
            var sequence = new RenderSequence(new[] { clip }, duration,
                SequenceSettings.Default with { Width = media.Width, Height = media.Height, FrameRate = rate },
                AudioTracks: new[] { new AudioTrackSettings(Routing:
                    new TrackAudioRouting(MasterSpeaker: MixerSpeakerPosition.SurroundLeft)) },
                ColourSettings: new ColourManagementSettings(WorkingSpace: colour));
            var progress = new InlineProgress(value =>
                Console.WriteLine($"{value.Fraction:P0} {value.Detail}"));
            var settings = new ExportSettings(Path.Combine(directory, "native.mp4"),
                "auto", media.Width, media.Height,
                Math.Clamp(ExportProfiles.SuggestedBitrateKbps(sequence.Settings), 12000, 120000),
                Mode: ExportEncoderMode.Automatic, OutputColour: colour,
                Codec: hdr ? ExportVideoCodec.Hevc : ExportVideoCodec.H264);
            var expectedBackend = Environment.GetEnvironmentVariable("CRYPTICVIDEO_NATIVE_EXPORT_EXPECT_BACKEND");
            if (expectedBackend is not (null or "nvenc" or "qsv" or "amf"))
                throw new ArgumentException("Expected backend must be nvenc, qsv or amf.");

            void RequireNative(ExportResult result, ExportSettings job)
            {
                var prefix = ExportProfiles.CodecName(job.Codec) + "_";
                if (!result.UsedNativeGpuCompositing || !result.UsedGpu || result.FellBack ||
                    !File.Exists(job.Destination) || !new[] { "nvenc", "qsv", "amf" }
                        .Any(backend => result.Encoder == prefix + backend))
                    throw new InvalidOperationException($"{job.Codec}/{job.AudioLayout} did not complete native export.");
                if (expectedBackend is not null && result.Encoder != prefix + expectedBackend)
                    throw new InvalidOperationException($"Expected {expectedBackend}, got {result.Encoder}.");
                Console.WriteLine($"Native {job.Codec}/{job.AudioLayout}: {result.Encoder}");
            }

            if (benchmark)
            {
                // Same media, codec, bitrate, audio layout and timeline. Native
                // wall time includes its full independent validation; baseline
                // is the ordinary automatic exporter, not forced software.
                foreach (var native in new[] { false, true })
                {
                    Environment.SetEnvironmentVariable(NativeGpuExportService.OptInVariable, native ? "1" : "0");
                    var job = settings with { Destination = Path.Combine(directory, native ? "native.mp4" : "baseline.mp4"),
                        Codec = av1 ? ExportVideoCodec.Av1 : settings.Codec };
                    RendererProfiler.Start();
                    using var sampleStop = new CancellationTokenSource();
                    long? peakGpu = null;
                    double? peakActivity = null;
                    var samples = 0;
                    string coverage = "Not sampled";
                    var sampler = Task.Run(async () =>
                    {
                        while (!sampleStop.IsCancellationRequested)
                        {
                            var sample = WindowsGpuCounters.Read(RendererProfiler.TrackedProcessIds());
                            coverage = sample.Coverage;
                            if (sample.DedicatedBytes is long bytes)
                                peakGpu = Math.Max(peakGpu ?? 0, bytes);
                            if (sample.EngineActivity is double activity)
                                peakActivity = Math.Max(peakActivity ?? 0, activity);
                            if (sample.DedicatedBytes.HasValue || sample.EngineActivity.HasValue) samples++;
                            try { await Task.Delay(400, sampleStop.Token); }
                            catch (OperationCanceledException) { break; }
                        }
                    });
                    var timer = Stopwatch.StartNew();
                    try
                    {
                        var result = await TimelineRenderService.RenderAsync(sequence, job, progress, CancellationToken.None);
                        timer.Stop();
                        sampleStop.Cancel();
                        await sampler;
                        if (native) RequireNative(result, job);
                        else if (result.UsedNativeGpuCompositing || !File.Exists(job.Destination))
                            throw new InvalidOperationException("Baseline did not use the ordinary exporter.");
                        var profile = RendererProfiler.Capture(peakActivity, peakGpu, coverage);
                        Console.WriteLine("NATIVE_EXPORT_BENCHMARK " + JsonSerializer.Serialize(new
                        {
                            native, result.Encoder, result.FellBack, width = job.Width, height = job.Height,
                            rate = rate.Ffmpeg, frames = count, wallSeconds = timer.Elapsed.TotalSeconds,
                            framesPerSecond = count / timer.Elapsed.TotalSeconds,
                            bytes = new FileInfo(job.Destination).Length, gpuSamples = samples,
                            sampledPeakDedicatedBytes = peakGpu, sampledPeakEngineActivity = peakActivity,
                            profile
                        }));
                    }
                    finally
                    {
                        sampleStop.Cancel();
                        try { await sampler; }
                        finally { RendererProfiler.Stop(); }
                    }
                }
                return;
            }

            var codecs = hdr ? new[] { ExportVideoCodec.Hevc } :
                av1 ? new[] { ExportVideoCodec.Av1 } :
                new[] { ExportVideoCodec.H264, ExportVideoCodec.Hevc };
            foreach (var codec in codecs)
            foreach (var layout in new[] { AudioDeliveryLayout.Stereo, AudioDeliveryLayout.Surround51 })
            {
                var job = settings with { Codec = codec, AudioLayout = layout,
                    Destination = Path.Combine(directory, codec + "-" + layout + ".mp4") };
                var result = await TimelineRenderService.RenderAsync(sequence, job, progress, CancellationToken.None);
                RequireNative(result, job);
                if (layout == AudioDeliveryLayout.Surround51)
                {
                    // The fixture's programme is intentionally routed only to
                    // BL, not simply duplicated across six declared channels.
                    // Independently decode a middle window of the delivery.
                    var delivered = await ReadSurroundWindowAsync(job.Destination);
                    var energy = ChannelEnergy(delivered);
                    if (energy[4] < 1e-6 || energy.Where((_, channel) => channel != 4)
                        .Any(value => value > energy[4] * .001))
                        throw new InvalidOperationException("5.1 output failed rear-left channel identity.");
                    var reference = job with { Destination = Path.Combine(directory, "audio-reference-" + codec + ".mp4"),
                        Mode = ExportEncoderMode.SoftwareOnly };
                    var referenceResult = await TimelineRenderService.RenderAsync(sequence, reference, progress, CancellationToken.None);
                    if (referenceResult.UsedGpu || referenceResult.UsedNativeGpuCompositing)
                        throw new InvalidOperationException("Audio reference used an unexpected GPU backend.");
                    var expected = await ReadSurroundWindowAsync(reference.Destination);
                    var difference = delivered.Zip(expected, (a,b) => (double)(a-b)*(a-b)).Sum();
                    var signal = expected.Sum(x => (double)x*x);
                    if (delivered.Length != expected.Length || signal <= 0 || difference > signal * .001)
                        throw new InvalidOperationException("Native AAC programme differs from ordinary delivery.");
                }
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
            Environment.SetEnvironmentVariable(NativeGpuExportService.HdrOptInVariable, previousHdr);
            Directory.Delete(directory, recursive: true);
        }
    }
}
