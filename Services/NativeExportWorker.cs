using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace CrypticVideo.Services;

/// <summary>One in-flight frame, timestamp/uniforms only. Isolates all native
/// driver calls (including open, finish and disposal) from the editor.
/// A watchdog deadline covers every handshake, frame and shutdown.</summary>
internal static class NativeExportWorker
{
    internal const string Argument = "--native-export-worker";
    private const int Magic = 0x43564544; // CVED: dedicated export source raster sizes
    private const int HdrAlphaMagic = 0x43564841; // CVHA: bounded RGBA16 capture and lossless FFV1
    private const int HdrMagic = 0x43564844; // CVHD: raster sizes plus explicit source colour contract
    private const int PrerenderMagic = 0x43565052; // CVPR: lossless SDR composite
    private const int PlaybackMagic = 0x43565043; // CVPC: bounded opaque H264 cache with encoder identity
    private const int AlphaMagic = 0x43564150; // CVAP: transparent clip intermediate
    internal const int MaximumClipFrames = 18000;
    private const byte Ack = 0xAC;
    private static readonly TimeSpan OperationLimit = TimeSpan.FromSeconds(45);

    internal static byte EncoderForVendor(uint vendor) => vendor switch
    {
        0x10de => 1, // NVIDIA
        0x8086 => 2, // Intel
        0x1002 => 3, // AMD
        _ => throw new NotSupportedException("No native encoder for compositor adapter.")
    };

    internal static string EncoderName(byte backend, bool hevc) =>
        EncoderName(backend, hevc ? ExportVideoCodec.Hevc : ExportVideoCodec.H264);

    internal static string EncoderName(byte backend, ExportVideoCodec codec) =>
        ExportProfiles.CodecName(codec) + "_" + (backend switch
        {
            1 => "nvenc",
            2 => "qsv",
            3 => "amf",
            _ => throw new InvalidDataException("Invalid native encoder identity.")
        });

    internal static bool IsMode(string[] args) =>
        args.Length == 1 && args[0] == Argument;

    internal static ProcessStartInfo CreateStartInfo()
    {
        var host = Environment.ProcessPath ??
            throw new NotSupportedException("Cannot locate native export worker host.");
        var info = new ProcessStartInfo
        {
            FileName = host, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false)
        };
        // Both the editor and the opt-in test executable dispatch this mode.
        // Framework-dependent 'dotnet app.dll' launches need the entry DLL.
        if (Path.GetFileNameWithoutExtension(host).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Assembly.GetEntryAssembly()?.Location ??
                throw new NotSupportedException("Cannot locate worker entry assembly."));
        info.ArgumentList.Add(Argument);
        return info;
    }

    internal static byte[] Header(IReadOnlyList<string> paths, int width, int height,
        string output, bool hevc, int numerator, int denominator, int bitrate, long count,
        int hdrProfile=0,int cll=0,int fall=0, long? prerenderMaximumBytes=null, bool transparent=false, bool gpuPlayback=false, bool av1=false,
        IReadOnlyList<GpuDeliveryGeometry?>? geometry=null, int[]? hdrSourceProfiles=null,
        int hdrPeakNits=1000,int sdrWhiteNits=203)
    {
        bool hdrAlpha=hdrSourceProfiles is not null && transparent;
        if (hdrSourceProfiles is not null &&
            (hdrProfile is not (1 or 2) || !hevc ||
             (hdrAlpha ? !prerenderMaximumBytes.HasValue || paths.Count!=1 || gpuPlayback : prerenderMaximumBytes.HasValue) ||
             geometry is null || hdrSourceProfiles.Length!=paths.Count ||
             hdrSourceProfiles.Any(p=>p is < 0 or > 2) ||
             hdrPeakNits is < 400 or > 10000 || sdrWhiteNits is < 80 or > 300))
            throw new ArgumentException("Invalid HDR worker source colour contract.");
        if (geometry is not null && ((prerenderMaximumBytes.HasValue && !hdrAlpha) || geometry.Count != paths.Count))
            throw new ArgumentException("Source raster sizes require delivery mode and one entry per stage.");
        if (av1 && (hevc || prerenderMaximumBytes.HasValue || hdrProfile != 0))
            throw new ArgumentException("AV1 requires SDR delivery mode.");
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            if (transparent && !prerenderMaximumBytes.HasValue) throw new ArgumentException("Alpha requires bounded lossless output.");
            if (gpuPlayback && (transparent || !prerenderMaximumBytes.HasValue)) throw new ArgumentException("GPU playback requires a bounded opaque output.");
            writer.Write(hdrAlpha ? HdrAlphaMagic : hdrSourceProfiles is not null ? HdrMagic : gpuPlayback ? PlaybackMagic : transparent ? AlphaMagic : prerenderMaximumBytes.HasValue ? PrerenderMagic : Magic);
            writer.Write(paths.Count);
            writer.Write(width); writer.Write(height);
            writer.Write(output); writer.Write((byte)(av1 ? 2 : hevc ? 1 : 0));
            writer.Write(numerator); writer.Write(denominator);
            writer.Write(bitrate); writer.Write(count);
            writer.Write(hdrProfile); writer.Write(cll); writer.Write(fall);
            foreach (var path in paths) writer.Write(path);
            if (prerenderMaximumBytes is { } maximum) writer.Write(maximum);
            if (!prerenderMaximumBytes.HasValue || hdrAlpha) for (int i = 0; i < paths.Count; ++i)
            {
                writer.Write(geometry?[i]?.RasterWidth ?? 0);
                writer.Write(geometry?[i]?.RasterHeight ?? 0);
            }
            if (hdrSourceProfiles is not null)
            {
                writer.Write(hdrPeakNits);
                writer.Write(sdrWhiteNits);
                foreach(var profile in hdrSourceProfiles) writer.Write(profile);
            }
        }
        return stream.ToArray();
    }

    internal static byte[] Frame(double[] times, GpuLayerConstants[] layers)
    {
        if (times.Length != layers.Length ||
            times.Length is < 1 or > GpuCompositePlan.MaximumStages)
            throw new ArgumentException("Invalid worker stage count.");
        var timeBytes = MemoryMarshal.AsBytes(times.AsSpan());
        var layerBytes = MemoryMarshal.AsBytes(layers.AsSpan());
        var dense=GpuDenseMaskFrame.Get(layers,times)?.Pack()??Array.Empty<ushort>();
        var alpha=MemoryMarshal.AsBytes(dense.AsSpan());
        var result = new byte[checked(timeBytes.Length + layerBytes.Length + sizeof(int) + alpha.Length)];
        timeBytes.CopyTo(result.AsSpan());
        layerBytes.CopyTo(result.AsSpan(timeBytes.Length));
        int offset=timeBytes.Length+layerBytes.Length;
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(offset),dense.Length);
        alpha.CopyTo(result.AsSpan(offset+sizeof(int)));
        return result;
    }

    internal static void ReadFrame(Stream input,double[] times,GpuLayerConstants[] layers)
    {
        input.ReadExactly(MemoryMarshal.AsBytes(times.AsSpan()));
        input.ReadExactly(MemoryMarshal.AsBytes(layers.AsSpan()));
        Span<byte> header=stackalloc byte[sizeof(int)];input.ReadExactly(header);
        int count=System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header);
        if(count<0 || count%DenseSubjectCodec.Pixels!=0 || count/DenseSubjectCodec.Pixels>GpuDenseMaskFrame.MaximumPlanes)
            throw new InvalidDataException("Invalid native worker alpha count.");
        var alpha=new ushort[count];
        input.ReadExactly(MemoryMarshal.AsBytes(alpha.AsSpan()));
        GpuDenseMaskFrame.AttachPacked(layers,alpha);
        _=GpuDenseMaskFrame.Get(layers,times);
    }

    internal static async Task<string> EncodeAsync(GpuCompositePlan plan, RenderSequence sequence,
        ExportSettings settings, string path, long count,
        IProgress<RenderProgress>? progress, CancellationToken token,
        long? prerenderMaximumBytes = null, bool transparent = false, bool gpuPlayback = false,
        long? maximumOutputBytes = null,long firstFrame=0,FlowParityWitnesses? witnesses=null)
    {
        if(firstFrame<0 || count<=0 || firstFrame>NativeGpuExportService.FrameCount(sequence)-count)
            throw new ArgumentOutOfRangeException(nameof(firstFrame));
        // The worker is a separate process and does not inherit the editor's
        // admission latch. Check before launching it here in the parent.
        GpuWorkloadAdmission.Shared.RequireNativeGpu();
        using var measure = RendererProfiler.Measure(prerenderMaximumBytes.HasValue ?
            "Native D3D11/PNG lossless pre-render wall" : "Native D3D11 hardware export wall");
        await using var child = await ChildProcess.StartScheduledAsync(CreateStartInfo(),
            prerenderMaximumBytes.HasValue ? "Isolated native GPU pre-render" : "Isolated native GPU export",
            token, GlobalResourceManager.Priority.Normal,
            cpu: 2, disk: 2).ConfigureAwait(false);
        var process = child.Process;
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        try
        {
            bool encoderHandshake = !prerenderMaximumBytes.HasValue || gpuPlayback;
            var backend = await ExchangeAsync(Header(plan.SourcePaths, settings.Width, settings.Height, path,
                settings.Codec == ExportVideoCodec.Hevc, sequence.FrameRate.Numerator,
                sequence.FrameRate.Denominator, settings.VideoBitrateKbps, count,
                (int)plan.NativeHdrProfile, sequence.ColourSettings?.ExportMaxCll ?? 0,
                sequence.ColourSettings?.ExportMaxFall ?? 0, prerenderMaximumBytes, transparent, gpuPlayback,
                av1: settings.Codec == ExportVideoCodec.Av1,
                geometry: prerenderMaximumBytes.HasValue && (int)plan.NativeHdrProfile==0 ? null :
                    plan.Layers.Select(l => l.DeliveryGeometry).ToArray(),
                hdrSourceProfiles: (int)plan.NativeHdrProfile!=0 ? plan.HdrSourceProfiles() : null,
                hdrPeakNits: sequence.ColourSettings?.HdrPeakNits ?? 1000,
                sdrWhiteNits: sequence.ColourSettings?.SdrWhiteNits ?? 203),
                input, output, process, child.ExecutionToken, encoderHandshake).ConfigureAwait(false);
            var encoderName = encoderHandshake ? EncoderName(backend, settings.Codec) :
                (int)plan.NativeHdrProfile!=0 ? "ffv1" : "png";
            var report = Stopwatch.StartNew();
            var witnessPacket=new byte[FlowParityWitnesses.WireBytes];
            for (long index = 0; index < count; index++)
            {
                child.ThrowIfStopped();
                var (times, layers) = plan.EvaluateExport(index+firstFrame, sequence.FrameRate);
                await ExchangeAsync(Frame(times, layers), input, output, process,
                    child.ExecutionToken, frameWitness:witnessPacket).ConfigureAwait(false);
                witnesses?.Observe(index,witnessPacket);
                if (maximumOutputBytes is { } maximum && File.Exists(path) && new FileInfo(path).Length > maximum)
                    throw new IOException("Native encoder exceeded its output allowance.");
                if (report.ElapsedMilliseconds >= 250 || index + 1 == count)
                {
                    progress?.Report(new RenderProgress(.85 * (index + 1d) / count,
                        $"Native GPU video: frame {index + 1:N0} / {count:N0}"));
                    report.Restart();
                }
            }
            // EOF is explicit commit permission. A truncated input or parent
            // death during the frame loop never finalizes a delivery.
            child.ThrowIfStopped();
            process.StandardInput.Close();
            using var finish = CancellationTokenSource.CreateLinkedTokenSource(child.ExecutionToken);
            finish.CancelAfter(OperationLimit);
            using var killOnFinishTimeout = finish.Token.Register(() => ChildProcess.Kill(process));
            try
            {
                await ReadAckAsync(output, finish.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(finish.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when ((ex is IOException or OperationCanceledException) &&
                finish.IsCancellationRequested && !child.ExecutionToken.IsCancellationRequested)
            {
                throw new TimeoutException("Native GPU worker did not finish and exit.");
            }
            var errors = await child.Errors.ConfigureAwait(false);
            child.ThrowIfStopped();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(ChildProcess.Failure(
                    $"Native GPU worker exited with {process.ExitCode}", errors));
            if (maximumOutputBytes is { } maximumFinal && new FileInfo(path).Length > maximumFinal)
                throw new IOException("Native encoder exceeded its final output allowance.");
            return encoderName;
        }
        catch (IOException ex)
        {
            // Preserve cancellation rather than falling back after the
            // scheduler or user has stopped the worker.
            child.ThrowIfStopped();
            ChildProcess.Kill(process);
            var errors = await child.Errors.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            throw new InvalidOperationException(ChildProcess.Failure(
                "Native GPU worker pipe failed: " + ex.Message, errors), ex);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !child.JobCancelled)
        {
            throw new TimeoutException("Native GPU worker exceeded its execution budget.");
        }
        // ChildProcess disposal kills and joins the child before the export
        // coordinator deletes its temporary files or starts any fallback.
    }

    private static async Task<byte> ExchangeAsync(byte[] request, Stream input,
        Stream output, Process process, CancellationToken token, bool encoderHandshake = false,byte[]? frameWitness=null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(OperationLimit);
        // Redirected anonymous pipes can perform synchronous OS reads even
        // through ReadAsync. Kill the worker on deadline to unblock them.
        using var killOnTimeout = deadline.Token.Register(() => ChildProcess.Kill(process));
        try
        {
            await input.WriteAsync(request, deadline.Token).ConfigureAwait(false);
            await input.FlushAsync(deadline.Token).ConfigureAwait(false);
            byte ack=await ReadAckAsync(output, deadline.Token, encoderHandshake).ConfigureAwait(false);
            if(frameWitness is not null)await output.ReadExactlyAsync(frameWitness,deadline.Token).ConfigureAwait(false);
            return ack;
        }
        catch (Exception ex) when ((ex is IOException or OperationCanceledException) &&
            deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("Native GPU worker stalled on a frame or initialisation.");
        }
    }

    private static void WriteFrameAck(Stream output,NativeGpuCompositor renderer)
    {
        var packet=new byte[FlowParityWitnesses.WireBytes];
        renderer.ReadFlowWitnesses(packet);
        output.WriteByte(Ack);output.Write(packet);output.Flush();
    }

    private static async Task<byte> ReadAckAsync(Stream output, CancellationToken token,
        bool encoderHandshake = false)
    {
        var buffer = new byte[1];
        await output.ReadExactlyAsync(buffer, token).ConfigureAwait(false);
        if (encoderHandshake ? buffer[0] is < 1 or > 3 : buffer[0] != Ack)
            throw new IOException("Invalid native worker acknowledgement.");
        return buffer[0];
    }

    // Worker is a headless entry point, before Avalonia/normal application
    // startup. Synchronous I/O keeps the D3D11 immediate context on one thread.
    internal static int Run()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            using var reader = new BinaryReader(input);
            var magic = reader.ReadInt32();
            if (magic != Magic && magic != HdrMagic && magic != HdrAlphaMagic && magic != PrerenderMagic && magic != AlphaMagic && magic != PlaybackMagic)
                throw new InvalidDataException("Invalid native worker protocol.");
            var hdrAlpha=magic==HdrAlphaMagic;
            var transparent = magic == AlphaMagic;
            var gpuPlayback = magic == PlaybackMagic;
            var prerender = magic == PrerenderMagic || transparent;
            var stages = reader.ReadInt32();
            var width = reader.ReadInt32();
            var height = reader.ReadInt32();
            if (stages is < 1 or > GpuCompositePlan.MaximumStages)
                throw new InvalidDataException("Invalid native worker stage count.");
            var path = reader.ReadString();
            var codec = (ExportVideoCodec)reader.ReadByte();
            var numerator = reader.ReadInt32();
            var denominator = reader.ReadInt32();
            var bitrate = reader.ReadInt32();
            var count = reader.ReadInt64();
            var hdrProfile = reader.ReadInt32();
            var cll = reader.ReadInt32(); var fall = reader.ReadInt32();
            if (count is < 1 or > int.MaxValue ||
                !new Models.SequenceFrameRate(numerator, denominator).IsValid ||
                bitrate is < 500 or > 120000 || hdrProfile is < 0 or > 2 ||
                !Enum.IsDefined(codec) || (hdrProfile != 0 && codec != ExportVideoCodec.Hevc) || cll is < 0 or > 10000 || fall < 0 || fall > cll)
                throw new InvalidDataException("Invalid native worker export settings.");
            var paths = new string[stages];
            for (var i = 0; i < stages; i++) paths[i] = reader.ReadString();
            if (prerender)
            {
                var maximum = reader.ReadInt64();
                if (codec != ExportVideoCodec.H264 || hdrProfile != 0 || count > (transparent ? MaximumClipFrames : BackgroundPreviewCache.SegmentFrames) ||
                    (transparent && stages > GpuCompositePlan.MaximumStages) ||
                    width is not (960 or 1920 or 3840) || height != width * 9 / 16 ||
                    maximum < 1024 * 1024 || maximum > 16384L * 1024 * 1024)
                    throw new InvalidDataException("Invalid native pre-render settings.");
                RunPrerender(input, output, paths, width, height, path,
                    numerator, denominator, count, maximum, transparent);
                return 0;
            }
            long hdrAlphaMaximum=0;
            if(hdrAlpha)
            {
                hdrAlphaMaximum=reader.ReadInt64();
                if(hdrProfile is not (1 or 2) || stages!=1 || count>MaximumClipFrames ||
                    width is not (960 or 1920 or 3840) || height!=width*9/16 ||
                    hdrAlphaMaximum<1024*1024 || hdrAlphaMaximum>16384L*1024*1024)
                    throw new InvalidDataException("Invalid HDR alpha intermediate settings.");
            }
            long playbackMaximum = 0;
            if (gpuPlayback)
            {
                playbackMaximum = reader.ReadInt64();
                if (codec != ExportVideoCodec.H264 || hdrProfile != 0 || width != 960 || height != 540 ||
                    count > BackgroundPreviewCache.SegmentFrames ||
                    playbackMaximum < 1024 * 1024 || playbackMaximum > 16384L * 1024 * 1024)
                    throw new InvalidDataException("Invalid GPU playback intermediate settings.");
            }
            void CheckPlaybackSize()
            {
                if (gpuPlayback && new FileInfo(path).Length > playbackMaximum)
                    throw new IOException("Native playback intermediate exceeded disk allowance.");
            }
            var rasters = new (int Width, int Height)[stages];
            if (!gpuPlayback)
            {
                long total = 0;
                for (int i = 0; i < stages; ++i)
                {
                    int rw = reader.ReadInt32(), rh = reader.ReadInt32();
                    if ((rw != 0 || rh != 0) && (rw is < 2 or > 8192 || rh is < 2 or > 8192 ||
                        (long)rw * rh > 33_554_432 || string.IsNullOrEmpty(paths[i])))
                        throw new InvalidDataException("Invalid native delivery source raster.");
                    total += (long)rw * rh;
                    if (total > 67_108_864) throw new InvalidDataException("Native delivery raster budget exceeded.");
                    rasters[i] = (rw, rh);
                }
            }
            int[]? hdrSourceProfiles=null;
            int peak=1000,white=203;
            if(magic==HdrMagic || hdrAlpha)
            {
                peak=reader.ReadInt32(); white=reader.ReadInt32();
                if(hdrProfile is not (1 or 2) || peak is < 400 or > 10000 || white is < 80 or > 300 ||
                    rasters.Select((r,i)=>(r,i)).Any(x=>(x.r.Width==0 || x.r.Height==0) &&
                        !string.IsNullOrEmpty(paths[x.i]) && !paths[x.i].StartsWith(NativeMotionResidentPlan.ChildPrefix, StringComparison.Ordinal)))
                    throw new InvalidDataException("Invalid HDR delivery colour contract.");
                hdrSourceProfiles=new int[stages];
                for(int i=0;i<stages;i++)
                {
                    hdrSourceProfiles[i]=reader.ReadInt32();
                    if(hdrSourceProfiles[i] is < 0 or > 2)
                        throw new InvalidDataException("Invalid HDR source profile.");
                }
            }
            if(hdrAlpha)
            {
                RunHdrAlpha(input,output,paths,width,height,path,numerator,denominator,count,
                    hdrAlphaMaximum,hdrProfile,rasters.SelectMany(r=>new[]{r.Width,r.Height}).ToArray(),
                    hdrSourceProfiles!,peak,white);
                return 0;
            }
            var renderer = NativeGpuCompositor.OpenPaths(paths, width, height,hdrProfile,
                deliveryRasters: gpuPlayback ? null : rasters.SelectMany(r => new[] { r.Width, r.Height }).ToArray(),
                hdrSourceProfiles:hdrSourceProfiles,hdrPeakNits:peak,sdrWhiteNits:white);
            try
            {
                var adapter = renderer.ReadAdapterIdentity() ??
                    throw new NotSupportedException("Native compositor adapter identity unavailable.");
                var backend = EncoderForVendor(adapter.VendorId);
                renderer.BeginExport(path, codec, numerator, denominator, bitrate,hdrProfile,cll,fall);
                output.WriteByte(backend); output.Flush();
                var times = new double[stages];
                var layers = new GpuLayerConstants[stages];
                for (long index = 0; index < count; index++)
                {
                    ReadFrame(input,times,layers);
                    var wait = Stopwatch.StartNew();
                    while (renderer.Render(times, layers, 0, out _) ==
                        NativeGpuCompositor.FrameStatus.Busy)
                    {
                        if (wait.Elapsed > TimeSpan.FromSeconds(5))
                            throw new TimeoutException("Native export frame did not become ready.");
                        Thread.Sleep(10);
                    }
                    renderer.EncodeExportFrame(0, index);
                    CheckPlaybackSize();
                    WriteFrameAck(output,renderer);
                }
                if (input.ReadByte() != -1)
                    throw new InvalidDataException("Unexpected data after native export frame count.");
                renderer.FinishExport(count);
                CheckPlaybackSize();
            }
            finally { renderer.DisposeUnpooled(); }
            // Acknowledge only after releasing the encoder and decoder resources.
            output.WriteByte(Ack);
            output.Flush();
            return 0;
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine(ex); } catch (IOException) { }
            return 1;
        }
    }

    // The worker is already assigned to the editor's kill-on-close job.
    // FFmpeg inherits that job and the parent's single scheduler reservation;
    // do not acquire a second managed lease while holding the first.
    // Isolated offline worker. Reuse one bounded CPU buffer; live preview
    // and hardware delivery never use this readback path.
    private static void RunHdrAlpha(Stream input,Stream output,string[] paths,int width,int height,
        string destination,int numerator,int denominator,long count,long maximum,int hdrProfile,
        int[] rasters,int[] profiles,int peak,int white)
    {
        var transfer=hdrProfile==1?"smpte2084":"arib-std-b67";
        var info=new ProcessStartInfo
        {
            FileName=FfmpegMediaService.FindTool("ffmpeg"),UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        string N(long n)=>n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach(var arg in new[]{"-hide_banner","-loglevel","error","-nostdin","-f","rawvideo",
            "-pixel_format","rgba64le","-video_size",$"{width}x{height}","-framerate",
            new Models.SequenceFrameRate(numerator,denominator).Ffmpeg,"-i","pipe:0","-an",
            "-vf","scale=in_range=pc:out_range=tv:out_color_matrix=bt2020,format=yuva444p10le",
            "-c:v","ffv1","-level","3","-pix_fmt","yuva444p10le","-threads","2",
            "-color_range","tv","-colorspace","bt2020nc","-color_primaries","bt2020","-color_trc",transfer,
            "-frames:v",N(count),"-fs",N(maximum),"-progress","pipe:1","-nostats","-f","matroska","-y",destination})
            info.ArgumentList.Add(arg);
        using var encoder=Process.Start(info) ?? throw new InvalidOperationException("Cannot start HDR alpha encoder.");
        var errors=ChildProcess.ReadTailAsync(encoder.StandardError,8192);
        var progress=ChildProcess.ReadTailAsync(encoder.StandardOutput,8192);
        try
        {
            using var renderer=NativeGpuCompositor.OpenPaths(paths,width,height,hdrProfile,transparent:true,
                deliveryRasters:rasters,hdrSourceProfiles:profiles,hdrPeakNits:peak,sdrWhiteNits:white);
            var rgba=new byte[checked(width*height*8)];
            var times=new double[paths.Length];
            var layers=new GpuLayerConstants[paths.Length];
            void Ready(){output.WriteByte(Ack);output.Flush();}
            Ready();
            for(long frame=0;frame<count;frame++)
            {
                ReadFrame(input,times,layers);
                var wait=Stopwatch.StartNew();
                while(renderer.Render(times,layers,0,out _)==NativeGpuCompositor.FrameStatus.Busy)
                {
                    if(wait.Elapsed>TimeSpan.FromSeconds(5))throw new TimeoutException("HDR alpha frame did not become ready.");
                    Thread.Sleep(10);
                }
                renderer.CaptureHdrAlphaFrame(0,rgba);
                encoder.StandardInput.BaseStream.Write(rgba);
                if(File.Exists(destination) && new FileInfo(destination).Length>maximum)
                    throw new IOException("HDR alpha intermediate exceeded disk allowance.");
                WriteFrameAck(output,renderer);
            }
            if(input.ReadByte()!=-1)throw new InvalidDataException("Unexpected HDR alpha frame data.");
            encoder.StandardInput.Close();
            encoder.WaitForExit();
            var report=progress.GetAwaiter().GetResult();
            var error=errors.GetAwaiter().GetResult();
            var last=report.Split('\n').Select(l=>l.Trim()).LastOrDefault(l=>l.StartsWith("frame=",StringComparison.Ordinal));
            if(encoder.ExitCode!=0 || last is null ||
                !long.TryParse(last.AsSpan(6),System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,out var written) ||
                written!=count || !report.Contains("progress=end",StringComparison.Ordinal) ||
                !File.Exists(destination) || new FileInfo(destination).Length<=1024 ||
                new FileInfo(destination).Length>maximum)
                throw new IOException("Incomplete HDR alpha intermediate: "+error);
            Ready();
        }
        finally
        {
            ChildProcess.Kill(encoder);
            encoder.WaitForExit();
        }
    }

    private static void RunPrerender(Stream input, Stream output,
        string[] paths, int width, int height, string destination,
        int numerator, int denominator, long count, long maximum, bool transparent)
    {
        var info = new ProcessStartInfo
        {
            FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        string Number(long n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error",
            "-nostdin", "-f", "image2pipe", "-framerate",
            new Models.SequenceFrameRate(numerator, denominator).Ffmpeg,
            "-c:v", "png", "-i", "pipe:0", "-an", "-c:v", "copy",
            "-frames:v", Number(count),
            "-fs", Number(maximum), "-progress", "pipe:1", "-nostats",
            "-f", "matroska", "-y", destination })
            info.ArgumentList.Add(arg);
        using var encoder = Process.Start(info) ??
            throw new InvalidOperationException("Could not start lossless pre-render encoder.");
        var errors = ChildProcess.ReadTailAsync(encoder.StandardError, 8192);
        var progress = ChildProcess.ReadTailAsync(encoder.StandardOutput, 8192);
        try
        {
            var renderer = NativeGpuCompositor.OpenPaths(paths, width, height, transparent: transparent);
            try
            {
                renderer.BeginPngEncoding();
                var packet = new byte[NativeGpuCompositor.MaximumPngPacket(width, height)];
                long encodedBytes = 0;
                void Ready() { output.WriteByte(Ack); output.Flush(); }
                Ready();
                var times = new double[paths.Length];
                var layers = new GpuLayerConstants[paths.Length];
                var pixels = encoder.StandardInput.BaseStream;
                for (long frame = 0; frame < count; frame++)
                {
                    ReadFrame(input,times,layers);
                    var wait = Stopwatch.StartNew();
                    while (renderer.Render(times, layers, 0, out _) ==
                        NativeGpuCompositor.FrameStatus.Busy)
                    {
                        if (wait.Elapsed > TimeSpan.FromSeconds(5))
                            throw new TimeoutException("Native pre-render frame did not become ready.");
                        Thread.Sleep(10);
                    }
                    int bytes = renderer.EncodePngPacket(0, packet);
                    if (bytes <= 0 || bytes > packet.Length ||
                        checked(encodedBytes + bytes) > maximum)
                        throw new IOException("GPU lossless packet exceeds intermediate disk allowance.");
                    encodedBytes += bytes;
                    pixels.Write(packet, 0, bytes);
                    WriteFrameAck(output,renderer);
                }
                if (input.ReadByte() != -1)
                    throw new InvalidDataException("Unexpected data after pre-render frame count.");
                encoder.StandardInput.Close();
                encoder.WaitForExit();
                var report = progress.GetAwaiter().GetResult();
                var error = errors.GetAwaiter().GetResult();
                var last = report.Split('\n').Select(line => line.Trim())
                    .LastOrDefault(line => line.StartsWith("frame=", StringComparison.Ordinal));
                if (encoder.ExitCode != 0 || last is null ||
                    !long.TryParse(last.AsSpan(6), System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out var written) ||
                    written != count || !report.Contains("progress=end", StringComparison.Ordinal) ||
                    !File.Exists(destination) || new FileInfo(destination).Length <= 1024 ||
                    new FileInfo(destination).Length > maximum)
                    throw new IOException("Incomplete native pre-render: " + error);
            }
            finally { renderer.DisposeUnpooled(); }
            output.WriteByte(Ack);
            output.Flush();
        }
        finally
        {
            ChildProcess.Kill(encoder);
            encoder.WaitForExit();
        }
    }

}
