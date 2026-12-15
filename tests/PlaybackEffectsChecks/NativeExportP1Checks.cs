using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;

/// <summary>Strict physical native export qualification; no fallback can pass.</summary>
internal static class NativeExportP1Checks
{
    private sealed class InlineProgress : IProgress<RenderProgress>
    {
        public void Report(RenderProgress value) => Console.WriteLine($"{value.Fraction:P0} {value.Detail}");
    }
    private static string Number(double value) =>
        value.ToString("0.#########", CultureInfo.InvariantCulture);

    private static RenderClip Clip(string path, MediaAsset media, int track, double duration, bool audio = false,
        bool still = false) =>
        new("P1 fixture", path, track, 0, duration, 0, new ClipEffects(), false, audio, "",
            Array.Empty<ClipKeyframe>(), VideoTransitionKind.None, 0, 0,
            AudioTransitionKind.None, 0, 0, IsStillImage: still,
            ColourInfo: still ? null : media.ColourInfo,
            MaskSourceAspect: media.Width / (double)media.Height);

    private static async Task RenderNativeAsync(RenderSequence sequence, ExportSettings job)
    {
        var result = await TimelineRenderService.RenderAsync(sequence, job, new InlineProgress(), CancellationToken.None);
        var backend = Environment.GetEnvironmentVariable("CRYPTICVIDEO_NATIVE_EXPORT_EXPECT_BACKEND");
        var prefix = ExportProfiles.CodecName(job.Codec) + "_";
        if (!result.UsedNativeGpuCompositing || !result.UsedGpu || result.FellBack ||
            !File.Exists(job.Destination) ||
            !new[] { "nvenc", "qsv", "amf" }.Any(name => result.Encoder == prefix + name) ||
            (backend is not null && result.Encoder != prefix + backend))
            throw new InvalidOperationException("P1 acceptance requires actual native delivery: " + result.Encoder);
        Console.WriteLine($"Native {Path.GetFileName(job.Destination)}: {result.Encoder}");
    }

    internal static async Task RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows() || !NativeGpuDecoder.IsInstalled)
            throw new InvalidOperationException("Windows native DLL and physical GPU required.");
        if (args.Length < 2) throw new ArgumentException("Expected geometry, hdr or sync and fixture paths.");
        var previous = Environment.GetEnvironmentVariable(NativeGpuExportService.OptInVariable);
        var previousHdr = Environment.GetEnvironmentVariable(NativeGpuExportService.HdrOptInVariable);
        var directory = Path.Combine(Path.GetTempPath(), "cv-native-p1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Environment.SetEnvironmentVariable(NativeGpuExportService.OptInVariable, "1");
            Environment.SetEnvironmentVariable(NativeGpuExportService.HdrOptInVariable, "1");
            switch (args[0])
            {
                case "geometry" when args.Length == 4:
                    await GeometryAsync(directory, Path.GetFullPath(args[1]), Path.GetFullPath(args[2]),
                        Path.GetFullPath(args[3])); break;
                case "hdr" when args.Length == 2:
                    await HdrAsync(directory, Path.GetFullPath(args[1])); break;
                case "sync" when args.Length == 2:
                    await SyncAsync(directory, Path.GetFullPath(args[1])); break;
                default: throw new ArgumentException("Invalid P1 acceptance arguments.");
            }
            if (Directory.EnumerateFiles(directory, ".crypticvideo-*").Any())
                throw new InvalidOperationException("P1 export leaked staging files.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(NativeGpuExportService.OptInVariable, previous);
            Environment.SetEnvironmentVariable(NativeGpuExportService.HdrOptInVariable, previousHdr);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task GeometryAsync(string directory, string landscape, string portrait, string png)
    {
        var background = await FfmpegMediaService.ProbeAsync(landscape);
        var foreground = await FfmpegMediaService.ProbeAsync(portrait);
        var still = await FfmpegMediaService.ProbeAsync(png);
        if (background.Width != 1920 || background.Height != 1080 ||
            foreground.Width != 1080 || foreground.Height != 1920 ||
            Math.Abs(background.FramesPerSecond - 30) > .001 ||
            Math.Abs(foreground.FramesPerSecond - 30) > .001 ||
            still.Width != 512 || still.Height != 512)
            throw new ArgumentException("Unexpected geometry fixtures.");
        var rate = SequenceFrameRate.Fps30;
        const double duration = 3;
        var back = Clip(landscape, background, 1, duration);
        var front = Clip(portrait, foreground, 0, duration);
        var seq = new RenderSequence(new[] { front, back }, duration,
            SequenceSettings.Default with { FrameRate = rate }, ColourSettings: new ColourManagementSettings());
        var settings = new ExportSettings("", "auto", 1920, 1080, 24000, Mode: ExportEncoderMode.Automatic);
        foreach (var fit in new[] { CanvasFit.Fit, CanvasFit.Fill, CanvasFit.Stretch })
        {
            var top = front with { Fit = fit };
            await RenderNativeAsync(seq with { Clips = new[] { top, back } },
                settings with { Destination = Path.Combine(directory, fit + ".mp4") });
        }
        // Filling must retain the off-canvas source, not crop it permanently
        // in the decoder; pan and zoom reveal different parts of that raster.
        var moved = front with { Fit = CanvasFit.Fill,
            Effects = new ClipEffects(Zoom: 1.1, PositionY: 60, Opacity: .75) };
        await RenderNativeAsync(seq with { Clips = new[] { moved, back } },
            settings with { Destination = Path.Combine(directory, "fill-pan-zoom.mp4") });
        var graded = front with { Effects = new ClipEffects(RotationDegrees: 15, Zoom: .9,
            EffectStack: new[] { StackEffectRules.Create(StackEffectKind.Grayscale),
                StackEffectRules.Create(StackEffectKind.Blur) }) };
        await RenderNativeAsync(seq with { Clips = new[] { graded, back } },
            settings with { Destination = Path.Combine(directory, "mixed-ordered-rotation.mp4") });
        var masked = front with { Effects = new ClipEffects(
            Grade: new ColorGrade(Exposure: .1),
            Masks: new[] { new ClipMask("visible", Width: .7, Height: .8),
                new ClipMask("effect", Application: MaskApplication.Effects, Width: .5, Height: .6) }) };
        await RenderNativeAsync(seq with { Clips = new[] { masked, back } },
            settings with { Destination = Path.Combine(directory, "mixed-grade-masks.mp4") });
        var tracked = new ClipMask("dense-track", Width: .65, Height: .7,
            Track: Enumerable.Range(0,90).Select(i=>new MaskTrackPoint(i/30d,
                .25+.5*i/89d+(i==41?.04:0),.5)).ToArray());
        await RenderNativeAsync(seq with { Clips = new[] {
            front with { Effects = new ClipEffects(Masks: new[]{tracked}) }, back } },
            settings with { Destination = Path.Combine(directory, "mixed-dense-mask.mp4") });
        var matchedRotation = back with { TrackIndex=0,
            Effects=new ClipEffects(RotationDegrees:15,Zoom:.85) };
        await RenderNativeAsync(seq with { Clips=new[]{matchedRotation,front with { TrackIndex=1 }} },
            settings with { Destination=Path.Combine(directory,"matched-rotation.mp4") });
        var slide = front with { VideoTransition = VideoTransitionKind.SlideLeft, VideoFadeIn = 1 };
        await RenderNativeAsync(seq with { Clips = new[] { slide, back } },
            settings with { Destination = Path.Combine(directory, "mixed-slide.mp4") });
        var image = Clip(png, still, 0, duration, still: true);
        await RenderNativeAsync(seq with { Clips = new[] { image, back } },
            settings with { Destination = Path.Combine(directory, "mixed-png.mp4") });
        await RenderNativeAsync(seq, settings with { Width = 1080, Height = 1920,
            Destination = Path.Combine(directory, "letterboxed-portrait.mp4") });
    }

    private static async Task<byte[]> ReadRawAsync(string path, int bytes, TimeSpan timeout, params string[] arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-i", path }
            .Concat(arguments).Append("pipe:1"))
            info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info,
            "Native P1 independent decode", CancellationToken.None,
            GlobalResourceManager.Priority.Normal, executionLimit: timeout);
        var buffer = new byte[bytes];
        var pipe = child.Process.StandardOutput.BaseStream;
        await pipe.ReadExactlyAsync(buffer, child.ExecutionToken);
        if (await pipe.ReadAsync(new byte[1], child.ExecutionToken) != 0)
            throw new InvalidOperationException("P1 proof produced unexpected extra bytes.");
        await child.Process.WaitForExitAsync(child.ExecutionToken);
        child.ThrowIfStopped();
        if (child.Process.ExitCode != 0)
            throw new InvalidOperationException("P1 independent decode failed: " + await child.Errors);
        return buffer;
    }

    private static async Task HdrAsync(string directory, string source)
    {
        var media = await FfmpegMediaService.ProbeAsync(source);
        if (media.ColourInfo is not { BitDepth: 10 } info || info.Profile == VideoColourSpace.Rec709 ||
            media.Width != 640 || media.Height != 360 || Math.Abs(media.FramesPerSecond - 30) > .001)
            throw new ArgumentException("Expected calibrated 640x360 10-bit HDR signal patches.");
        const int w = 640, h = 360;
        var sequence = new RenderSequence(new[] { Clip(source, media, 0, 3) }, 3,
            SequenceSettings.Default with { Width = w, Height = h, FrameRate = SequenceFrameRate.Fps30 },
            ColourSettings: new ColourManagementSettings(WorkingSpace: info.Profile));
        var job = new ExportSettings(Path.Combine(directory, "hdr-patches.mp4"), "auto", w, h, 18000,
            Codec: ExportVideoCodec.Hevc, Mode: ExportEncoderMode.Automatic, OutputColour: info.Profile);
        await RenderNativeAsync(sequence, job);

        async Task<byte[]> Decode(string path, int frame = 0) => await ReadRawAsync(path, w*h*3, TimeSpan.FromMinutes(2),
            "-map", "0:v:0", "-vf", $"select=eq(n\\,{frame})", "-fps_mode", "passthrough",
            "-frames:v", "1", "-an", "-c:v", "rawvideo",
            "-threads:v", "1", "-pix_fmt", "yuv420p10le", "-f", "rawvideo");
        var original = await Decode(source);
        var delivered = await Decode(job.Destination);
        var codes = info.Profile == VideoColourSpace.Rec2020Pq
            ? new[] { 0d,.1,1,10,100,203,400,1000 }.Select(n =>
                (int)Math.Round(64 + 876 * HdrScopeMath.NitsToPq(n))).ToArray()
            : new[] { 64,152,239,327,502,633,765,940 };
        static double Patch(byte[] frame, int offset, int stride, int x, int y)
        {
            long sum = 0;
            for (int j = y-4; j < y+4; j++)
            for (int i = x-4; i < x+4; i++)
            {
                int at = offset + 2*(j*stride+i);
                sum += frame[at] | frame[at+1]<<8;
            }
            return sum/64d;
        }
        void CheckPatch(int offset, int stride, int x, int y, int expected)
        {
            var a = Patch(original, offset, stride, x, y);
            var b = Patch(delivered, offset, stride, x, y);
            if (Math.Abs(a-expected) > 2 || Math.Abs(b-expected) > 16)
                throw new InvalidOperationException($"HDR patch expected {expected}, source {a:F2}, delivered {b:F2}.");
            Console.WriteLine($"HDR patch: expected {expected}, delivered {b:F2}");
        }
        for (int i=0; i<8; i++) CheckPatch(0,w,(2*i+1)*w/16,h/4,codes[i]);
        for (int i=0; i<2; i++)
        {
            CheckPatch(0,w,(2*i+1)*w/4,3*h/4,512);
            CheckPatch(w*h*2,w/2,(2*i+1)*w/8,3*h/8,i==0?448:576);
            CheckPatch(w*h*2+w*h/2,w/2,(2*i+1)*w/8,3*h/8,i==0?576:448);
        }

        // Distinct patch values on overlapping layers. Shift the top by
        // half the canvas, so its bright neutral patches overlay darker
        // ones; validate independent expected signal codes (not just the
        // software reference), including opacity and a timed dissolve.
        var back = sequence.Clips[0] with { TrackIndex = 1 };
        var front = sequence.Clips[0] with { TrackIndex = 0,
            Effects = new ClipEffects(PositionX: -480, Opacity: .5),
            VideoTransition = VideoTransitionKind.Dissolve, VideoFadeIn = 1 };
        var layered = job with { Destination = Path.Combine(directory, "hdr-blend.mp4") };
        await RenderNativeAsync(sequence with { Clips = new[] { front, back } }, layered);
        foreach (var (frame, weight) in new[] { (0,0d), (15,.25), (30,.5), (60,.5) })
        {
            var pixels = await Decode(layered.Destination, frame);
            for (int i=0; i<4; i++)
            {
                double expected = codes[i]*(1-weight) + codes[i+4]*weight;
                double actual = Patch(pixels,0,w,(2*i+1)*w/16,h/4);
                if (Math.Abs(actual-expected)>16)
                    throw new InvalidOperationException($"HDR signal blend frame {frame}: expected {expected:F2}, delivered {actual:F2}.");
            }
            // Bottom-half chroma patches have opposite values. The same
            // source-over weight must apply to both chroma planes.
            foreach (var (offset, low, high) in new[] { (w*h*2,448,576), (w*h*2+w*h/2,576,448) })
            {
                var expected = low*(1-weight)+high*weight;
                var actual = Patch(pixels,offset,w/2,w/8,3*h/8);
                if (Math.Abs(actual-expected)>16)
                    throw new InvalidOperationException($"HDR chroma blend frame {frame}: expected {expected:F2}, delivered {actual:F2}.");
            }
        }
    }

    private static async Task SyncAsync(string directory, string source)
    {
        var media = await FfmpegMediaService.ProbeAsync(source);
        var rate = SequenceFrameRate.Fps29_97;
        if (media.Width != 320 || media.Height != 180 || !media.HasAudio ||
            Math.Abs(media.FramesPerSecond-rate.Value) > .001 || media.DurationSeconds < 59)
            throw new ArgumentException("Expected at least 60 seconds of the generated NTSC flash/tone fixture.");
        long count = (long)Math.Floor((media.DurationSeconds-.15)*rate.Value);
        var duration = SequenceTimecode.SecondsAt(count, rate);
        var sequence = new RenderSequence(new[] { Clip(source, media, 0, duration, audio:true) }, duration,
            SequenceSettings.Default with { Width=320, Height=180, FrameRate=rate },
            ColourSettings:new ColourManagementSettings());
        var job = new ExportSettings(Path.Combine(directory,"long-sync.mp4"),"auto",320,180,4000,
            Mode:ExportEncoderMode.Automatic);
        await RenderNativeAsync(sequence, job);
        long last = ((count-6)/300)*300;
        long[] markers = [300, (last/600)*300, last];
        if (markers.Distinct().Count()!=3) throw new InvalidOperationException("Sync fixture is too short.");
        // Independent full-stream video sample selection checks frame identity
        // rather than relying on seeking or container start/duration alone.
        var expression = string.Join("+", markers.Select(n => $"between(n\\,{n-1}\\,{n+3})"));
        async Task VerifyFlashes(string path)
        {
            var video = await ReadRawAsync(path, markers.Length*5*16*16, TimeSpan.FromMinutes(30),
                "-map","0:v:0","-an","-vf",$"select='{expression}',scale=16:16,format=gray",
                "-fps_mode","passthrough","-frames:v",(markers.Length*5).ToString(CultureInfo.InvariantCulture),
                "-c:v","rawvideo","-threads:v","1","-pix_fmt","gray","-f","rawvideo");
            for(int i=0;i<markers.Length;i++)
            for(int j=0;j<5;j++)
            {
                var mean=video.Skip((i*5+j)*256).Take(256).Average(x=>(double)x);
                bool bright=j is >=1 and <=3;
                if (bright ? mean<200 : mean>50)
                    throw new InvalidOperationException($"Flash frame identity failed at {markers[i]+j-1}.");
            }
        }
        async Task<double> Pulse(string path,long marker)
        {
            const int samples=14400, bin=240;
            var start=SequenceTimecode.SecondsAt(marker,rate)-.1;
            var bytes=await ReadRawAsync(path,samples*sizeof(float),TimeSpan.FromMinutes(5),
                "-ss",Number(start),"-t","0.3","-map","0:a:0","-vn","-ac","1",
                "-ar","48000","-c:a","pcm_f32le","-f","f32le");
            var audio=new float[samples]; Buffer.BlockCopy(bytes,0,audio,0,bytes.Length);
            if(audio.Any(x=>!float.IsFinite(x)))throw new InvalidOperationException("Nonfinite sync samples.");
            for(int i=0;i<samples/bin-1;i++)
            {
                double a=0,b=0;
                for(int j=0;j<bin;j++){a+=audio[i*bin+j]*audio[i*bin+j];b+=audio[(i+1)*bin+j]*audio[(i+1)*bin+j];}
                if(a/bin>.0004 && b/bin>.0004)return i*.005-.1;
            }
            throw new InvalidOperationException($"Missing audio pulse at frame {marker}.");
        }
        await VerifyFlashes(source);
        await VerifyFlashes(job.Destination);
        var offsets=new List<double>();
        foreach(var marker in markers)
        {
            var reference=await Pulse(source,marker);
            var actual=await Pulse(job.Destination,marker);
            if(Math.Abs(reference)>.025 || Math.Abs(actual)>.035 || Math.Abs(actual-reference)>.025)
                throw new InvalidOperationException($"A/V pulse mismatch at frame {marker}: {actual*1000:F1} ms.");
            offsets.Add(actual-reference);
            Console.WriteLine($"A/V marker {marker}: source {reference*1000:F1} ms, delivered {actual*1000:F1} ms.");
        }
        if(offsets.Max()-offsets.Min()>1/rate.Value)
            throw new InvalidOperationException("Long-run A/V drift exceeded one NTSC frame.");
    }
}
