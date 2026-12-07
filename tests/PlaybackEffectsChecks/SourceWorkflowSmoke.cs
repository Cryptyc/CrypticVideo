using System.Diagnostics;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

/// <summary>Explicit FFmpeg integration test. No fixtures, devices or plug-ins
/// required: generates known left/right signals and a neutral SDR picture.</summary>
internal static class SourceWorkflowSmoke
{
    internal static async Task RunAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cv-source-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = deadline.Token;
        void Expect(bool condition, string reason)
        { if (!condition) throw new InvalidOperationException(reason); }
        async Task<byte[]> PipeAsync(params string[] arguments)
        {
            var info = new ProcessStartInfo
            {
                FileName = FfmpegMediaService.FindTool("ffmpeg"), UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var a in arguments) info.ArgumentList.Add(a);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start FFmpeg.");
            return await ReadAsync(process);
        }
        async Task<byte[]> ReadAsync(Process process)
        {
            using var kill = token.Register(() => FfmpegMediaService.Kill(process));
            var errors = process.StandardError.ReadToEndAsync();
            using var data = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(data, token);
            await process.WaitForExitAsync(token);
            var stderr = await errors;
            if (process.ExitCode != 0) throw new InvalidOperationException(stderr);
            return data.ToArray();
        }
        async Task<byte[]> GraphAsync(RenderSequence sequence, string graph, bool video)
        {
            var script = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".txt");
            await File.WriteAllTextAsync(script, graph, token);
            try
            {
                using var process = FfmpegTimelinePreviewPlayer.StartProcess(sequence, script,
                    video, hardware: false, maxFrames: 1);
                return await ReadAsync(process);
            }
            finally { File.Delete(script); }
        }
        (double Left, double Right) Rms(byte[] pcm)
        {
            // Ignore codec startup and tail padding. Compare a central second.
            var first = 48000 * 4;
            var end = Math.Min(pcm.Length, first + 48000 * 4);
            Expect(end - first >= 24000 * 4, "Insufficient PCM samples");
            double l = 0, r = 0;
            for (var i = first; i + 3 < end; i += 4)
            {
                var a = BitConverter.ToInt16(pcm, i) / 32768d;
                var b = BitConverter.ToInt16(pcm, i + 2) / 32768d;
                l += a * a; r += b * b;
            }
            var count = (end - first) / 4;
            return (Math.Sqrt(l / count), Math.Sqrt(r / count));
        }
        double MeanRgbDifference(byte[] a, byte[] b)
        {
            Expect(a.Length == FfmpegMediaService.FrameByteCount && b.Length == a.Length,
                "Invalid BGRA frame length");
            double sum = 0;
            for (var i = 0; i < a.Length; i += 4)
                for (var c = 0; c < 3; c++) sum += Math.Abs(a[i + c] - b[i + c]);
            return sum / (a.Length / 4 * 3);
        }

        try
        {
            var lowRate = Path.Combine(folder, "24fps.mkv");
            await PipeAsync("-hide_banner", "-loglevel", "error", "-nostdin",
                "-f", "lavfi", "-i", "color=c=0x808080:s=960x540:r=24:d=2",
                "-c:v", "ffv1", "-pix_fmt", "yuv420p", "-colorspace", "bt709",
                "-color_primaries", "bt709", "-color_trc", "bt709", "-y", lowRate);
            var lowRateAsset = await FfmpegMediaService.ProbeAsync(lowRate, token);
            var fastCanvas = SequenceSettings.Default with { FrameRate = SequenceFrameRate.Fps60 };
            foreach (var time in new[] { 0d, .02, .137, .96, 1.72, 1.95 })
            {
                var window = SourceProcessingService.PreviewSequence(lowRateAsset,
                    new SourceMediaSettings(new SourceCorrection(.2)), fastCanvas, new(), time);
                var pixels = await FfmpegTimelinePreviewPlayer.DecodeSourcePreviewAsync(window,
                    SourceProcessingService.PreviewFrame(window, time), token);
                var center = (270 * 960 + 480) * 4;
                Expect(pixels.Length == FfmpegMediaService.FrameByteCount && pixels[center] > 40,
                    "Mixed-frame-rate preview produced a missing/black frame at " + time);
            }
            var source = Path.Combine(folder, "source.mkv");
            await PipeAsync("-hide_banner", "-loglevel", "error", "-nostdin",
                "-f", "lavfi", "-i", "color=c=0x505050:s=960x540:r=30:d=4",
                "-f", "lavfi", "-i", "aevalsrc=0.04*sin(2*PI*440*t)|0.01*sin(2*PI*880*t):s=48000:d=4:c=stereo",
                "-map", "0:v:0", "-map", "1:a:0", "-c:v", "ffv1", "-pix_fmt", "yuv420p",
                "-colorspace", "bt709", "-color_primaries", "bt709", "-color_trc", "bt709",
                "-c:a", "flac", "-t", "4", "-y", source);
            var asset = await FfmpegMediaService.ProbeAsync(source, token);
            Expect(asset.HasVideo && asset.HasAudio && asset.AudioChannelLayout == "stereo",
                "Fixture did not probe as stereo video");
            var project = new EditorProject();
            project.Media.Add(asset);
            var clip = project.AddToTimeline(asset, 2, 0);
            clip.Duration = 3;
            project.MasterAudio = new MasterAudioSettings(LimiterEnabled: false);
            var plain = TimelineRenderService.Capture(project);
            var baseline = Rms(await GraphAsync(plain, TimelinePreviewGraph.AudioFilter(plain), false));
            Expect(baseline.Left > baseline.Right * 3, "Fixture channels not distinguishable");
            foreach (var mapping in new[] { SourceAudioMapping.SwapStereo,
                SourceAudioMapping.LeftToBoth, SourceAudioMapping.RightToBoth })
            {
                asset.SourceSettings = new SourceMediaSettings(AudioMapping: mapping);
                var graph = TimelineRenderService.Capture(project);
                var rms = Rms(await GraphAsync(graph, TimelinePreviewGraph.AudioFilter(graph), false));
                double left = mapping == SourceAudioMapping.LeftToBoth ? baseline.Left : baseline.Right;
                double right = mapping == SourceAudioMapping.RightToBoth ? baseline.Right : baseline.Left;
                Expect(Math.Abs(rms.Left - left) < .001 && Math.Abs(rms.Right - right) < .001,
                    "Rendered channel mapping incorrect: " + mapping);
            }

            asset.SourceSettings = new SourceMediaSettings(AudioMapping: SourceAudioMapping.LeftToBoth);
            var measured = await DialogueAnalysisService.MeasureAsync(clip, asset, token);
            var colourBefore = await AutomaticColourMatcher.SampleAsync(clip, asset, token);
            asset.SourceSettings = asset.SourceSettings with
            {
                Correction = new SourceCorrection(.65),
                Effects = new[] { new StackEffect("gain", StackEffectKind.AudioGain, 6),
                    new StackEffect("blur", StackEffectKind.Blur, 2) }
            };
            var corrected = TimelineRenderService.Capture(project);
            var after = await DialogueAnalysisService.MeasureAsync(clip, asset, token);
            Expect(Math.Abs((after.Lufs - measured.Lufs) - 6) < 1.0,
                "Loudness analysis did not include source gain");
            var colourAfter = await AutomaticColourMatcher.SampleAsync(clip, asset, token);
            Expect(colourAfter.MedianLuma > colourBefore.MedianLuma + .03,
                "Colour matching did not sample inherited exposure");
            var pixels = await FfmpegTimelinePreviewPlayer.DecodeStillAsync(corrected, 1,
                PreviewDecodeMode.Software, token);
            var full = await GraphAsync(corrected,
                RenderingFidelityService.BuildFullReferenceGraph(corrected, new long[] { 30 }, true), true);
            Expect(pixels is not null && MeanRgbDifference(pixels, full) < 4,
                "Preview differs from production export filter graph");
            var audio = Rms(await GraphAsync(corrected, TimelinePreviewGraph.AudioFilter(corrected), false));
            Expect(Math.Abs(audio.Left - audio.Right) < .001 && audio.Left > baseline.Left * 1.8,
                "Source audio gain/mapping not audible in production graph");

            // Exercise a real encoded delivery as well as the uncompressed graph.
            var output = Path.Combine(folder, "delivery.mp4");
            await TimelineRenderService.RenderAsync(corrected, new ExportSettings(output, "libx264",
                960, 540, 3000), null, token);
            var exported = await FfmpegMediaService.DecodeStillAsync(output, 1, token,
                mode: PreviewDecodeMode.Software);
            Expect(exported is not null && MeanRgbDifference(pixels!, exported) < 10,
                "Encoded delivery video differs materially from preview");
            var decoded = Rms(await PipeAsync("-hide_banner", "-loglevel", "error", "-nostdin",
                "-i", output, "-map", "0:a:0", "-vn", "-ar", "48000", "-ac", "2",
                "-f", "s16le", "pipe:1"));
            Expect(Math.Abs(decoded.Left - audio.Left) < .01 && Math.Abs(decoded.Right - audio.Right) < .01,
                "Encoded delivery audio differs materially from preview");

            var child = project.ActiveSequence;
            var parent = project.CreateSequence("Nested source test");
            project.SelectSequence(parent.Id);
            project.AddSequenceToTimeline(child, 2, 0);
            var nested = TimelineRenderService.Capture(project);
            var nestedPixels = await FfmpegTimelinePreviewPlayer.DecodeStillAsync(nested, 1,
                PreviewDecodeMode.Software, token);
            Expect(nestedPixels is not null && MeanRgbDifference(pixels!, nestedPixels) < 4,
                "Nested source video FX not inherited");
            var nestedAudio = Rms(await GraphAsync(nested, TimelinePreviewGraph.AudioFilter(nested), false));
            Expect(Math.Abs(nestedAudio.Left - audio.Left) < .005 && Math.Abs(nestedAudio.Right - audio.Right) < .005,
                "Nested source audio mapping/gain not inherited");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
