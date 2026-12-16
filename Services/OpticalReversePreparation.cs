using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Disk-backed software optical reverse. The chronological motion
/// interpolation pass runs once on the original timestamp lattice; only
/// bounded, losslessly encoded chunks are ever held by reverse. Temporary
/// files are private to the render and are never published as media/cache.</summary>
internal sealed class OpticalReversePreparation : IAsyncDisposable
{
    internal const long ReverseMemoryBytes=256L*1024*1024;
    internal const int InlineFrames=4;
    private const long MaximumSpoolBytes=64L*1024*1024*1024;
    private const long FreeSpaceReserve=256L*1024*1024;
    // Serialize staging writers, not consumers of completed intermediates.
    // Retained output bytes remain reserved until the owning render retires.
    private static readonly SemaphoreSlim SpoolWriter = new(1,1);
    private static readonly object SpoolGate = new();
    private static long _reservedBytes;
    private string? _folder;
    private long _budget;
    private bool _ownsWriter;
    internal static long ReservedSpoolBytes { get { lock(SpoolGate) return _reservedBytes; } }
    internal static long AvailableSpoolBudget(long reserved,long freeBytes) =>
        Math.Max(0,Math.Min(MaximumSpoolBytes-reserved,freeBytes-FreeSpaceReserve));
    internal RenderSequence Sequence {get;private set;}
    internal bool Changed=>_folder is not null;
    private OpticalReversePreparation(RenderSequence sequence)=>Sequence=sequence;
    private static string N(double value)=>value.ToString("0.###############",CultureInfo.InvariantCulture);
    internal static int ChunkFrames(int width,int height,int storageBytesPerPixel=8)
    {
        // Conservative allowance includes 16-bit four-channel storage,
        // decoder/filter ownership and frame bookkeeping.
        if(storageBytesPerPixel is < 4 or > 16)throw new ArgumentOutOfRangeException(nameof(storageBytesPerPixel));
        long bytes=checked((long)width*height*storageBytesPerPixel);
        if(bytes<=0 || bytes>ReverseMemoryBytes/2)
            throw new NotSupportedException("Optical reverse source raster exceeds the bounded chunk budget.");
        return (int)Math.Clamp(ReverseMemoryBytes/bytes-1,1,120);
    }
    internal static bool NeedsHighPrecision(RenderClip clip)=>!clip.IsAudio && !clip.IsStillImage &&
        clip.NestedSequence is null && clip.ColourInfo is {BitDepth:>8} && clip.TimeRemap.Enabled &&
        !clip.TimeRemap.Freeze && clip.TimeRemap.FrameInterpolation==TimeRemapInterpolation.OpticalFlow;
    internal static async Task<OpticalReversePreparation> PrepareAsync(RenderSequence sequence,
        CancellationToken token,bool preview=false)
    {
        var lease=new OpticalReversePreparation(sequence);
        try
        {
            lease.Sequence=await lease.PrepareSequenceAsync(sequence,preview,token,0).ConfigureAwait(false);
            lease.RetainCompletedBytes();
            return lease;
        }
        catch {await lease.DisposeAsync().ConfigureAwait(false);throw;}
        finally {lease.ReleaseWriter();}
    }
    private async Task<RenderSequence> PrepareSequenceAsync(RenderSequence sequence,bool preview,CancellationToken token,int depth)
    {
        if(depth>32)throw new InvalidOperationException("Nested optical reverse preparation exceeds depth limit.");
        bool changed=false;
        var clips=new List<RenderClip>(sequence.Clips.Count);
        foreach(var clip in sequence.Clips)
        {
            token.ThrowIfCancellationRequested();
            var next=clip;
            if(clip.NestedSequence is {} nested)
            {
                var prepared=await PrepareSequenceAsync(nested,preview,token,depth+1).ConfigureAwait(false);
                if(!ReferenceEquals(prepared,nested))next=next with {NestedSequence=prepared};
            }
            if(NeedsHighPrecision(next) || (TimeRemapFilterBuilder.NeedsOpticalReverse(next) &&
                SequenceTimecode.LastExclusive(next.Duration,sequence.FrameRate)>InlineFrames))
            {
                if(next.NestedSequence is not null)
                    throw new NotSupportedException("Long optical reverse of a nested sequence needs a bounded child intermediate.");
                next=await PrepareClipAsync(next,sequence.FrameRate,preview,token).ConfigureAwait(false);
            }
            changed|=!ReferenceEquals(next,clip);clips.Add(next);
        }
        return changed?sequence with {Clips=clips.ToArray()}:sequence;
    }
    private async Task<string> NewClipFolderAsync(CancellationToken token)
    {
        if(_folder is null)
        {
            await SpoolWriter.WaitAsync(token).ConfigureAwait(false);
            _ownsWriter=true;
            string root=Path.GetTempPath();
            lock(SpoolGate)
            {
                long available=AvailableSpoolBudget(_reservedBytes,
                    new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace);
                if(available<16*1024*1024)
                    throw new IOException("Insufficient shared disk budget for optical flow staging.");
                _budget=available;
                _reservedBytes+=_budget;
            }
            _folder=Path.Combine(root,"cv-optical-reverse-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_folder);
        }
        token.ThrowIfCancellationRequested();
        string folder=Path.Combine(_folder,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);return folder;
    }
    private long StagedBytes()
    {
        if(_folder is null)return 0;
        long bytes=0;
        foreach(string path in Directory.EnumerateFiles(_folder,"*",SearchOption.AllDirectories))
            bytes=checked(bytes+new FileInfo(path).Length);
        return bytes;
    }
    private void CheckDisk()
    {
        if(_folder is null)return;
        if(StagedBytes()>_budget || new DriveInfo(Path.GetPathRoot(_folder)!).AvailableFreeSpace<FreeSpaceReserve)
            throw new IOException("Optical flow staging exceeded its reserved disk budget.");
    }
    private void RetainCompletedBytes()
    {
        if(_folder is null)return;
        CheckDisk();
        long retained=StagedBytes();
        lock(SpoolGate)
        {
            _reservedBytes-=_budget-retained;
            _budget=retained;
        }
    }
    private void ReleaseWriter()
    {
        if(!_ownsWriter)return;
        _ownsWriter=false;
        SpoolWriter.Release();
    }
    private static ProcessStartInfo Tool(string tool,params string[] args)
    {
        var info=new ProcessStartInfo(FfmpegMediaService.FindTool(tool))
        {UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
        foreach(string arg in args)info.ArgumentList.Add(arg);
        return info;
    }
    private async Task<string> RunAsync(ProcessStartInfo info,string name,CancellationToken token)
    {
        await using var child=await ChildProcess.StartScheduledAsync(info,name,token,
            GlobalResourceManager.Priority.Normal,cpu:2,disk:2,executionLimit:TimeSpan.FromHours(24)).ConfigureAwait(false);
        var output=ChildProcess.ReadTailAsync(child.Process.StandardOutput,8192);
        var done=child.Process.WaitForExitAsync(child.ExecutionToken);
        while(!done.IsCompleted)
        {
            await Task.WhenAny(done,Task.Delay(250,child.ExecutionToken)).ConfigureAwait(false);
            child.ThrowIfStopped();CheckDisk();
        }
        await done.ConfigureAwait(false);child.ThrowIfStopped();CheckDisk();
        var report=await output.ConfigureAwait(false);
        if(child.Process.ExitCode!=0)throw new IOException(name+": "+await child.Errors.ConfigureAwait(false));
        return report;
    }
    private async Task<long> CountAsync(string path,CancellationToken token)
    {
        var count=await RunAsync(Tool("ffprobe","-v","error","-select_streams","v:0","-count_frames",
            "-show_entries","stream=nb_read_frames","-of","csv=p=0",path),"Check reverse chunk",token).ConfigureAwait(false);
        if(!long.TryParse(count.Trim(),NumberStyles.Integer,CultureInfo.InvariantCulture,out long frames) || frames<=0)
            throw new InvalidDataException("Cannot certify optical reverse chunk frame count.");
        return frames;
    }
    // Layout-only conversions: no chroma resampling or bit-depth reduction.
    // RGB/alpha and unsupported transfer/range conversions still fail closed.
    internal static string PlanarStorageFormat(string format)=>format switch
    {
        "nv12" or "nv21"=>"yuv420p",
        "nv16" or "yuyv422" or "uyvy422" or "yvyu422"=>"yuv422p",
        "p010le"=>"yuv420p10le","p016le"=>"yuv420p16le",
        "p210le"=>"yuv422p10le","p216le"=>"yuv422p16le",
        "p410le"=>"yuv444p10le","p416le"=>"yuv444p16le",
        "yuv420p" or "yuv422p" or "yuv444p" or "yuv420p10le" or "yuv422p10le" or "yuv444p10le" or
        "yuv420p12le" or "yuv422p12le" or "yuv444p12le" or "yuv420p16le" or "yuv422p16le" or "yuv444p16le"
            =>format,
        _=>throw new NotSupportedException("Bounded optical flow cannot preserve this source pixel format.")
    };
    private async Task<RenderClip> PrepareClipAsync(RenderClip clip,SequenceFrameRate rate,bool preview,CancellationToken token)
    {
        string source=preview && !NeedsHighPrecision(clip) && !string.IsNullOrEmpty(clip.PreviewVideoPath)?clip.PreviewVideoPath!:clip.SourcePath;
        using var sourceLock=File.Open(source,FileMode.Open,FileAccess.Read,FileShare.Read);
        var media=await FfmpegMediaService.ProbeAsync(source,token).ConfigureAwait(false);
        if(!media.HasVideo || media.Width<=0 || media.Height<=0)throw new InvalidDataException("Missing optical reverse source raster.");
        bool reverse=clip.TimeRemap.Reverse;
        // These are the planar formats shared by the interpolation filters
        // and FFV1. Fail closed instead of silently discarding precision/alpha.
        string pixels=PlanarStorageFormat(media.PixelFormat);
        int actualDepth=pixels.EndsWith("10le",StringComparison.Ordinal)?10:
            pixels.EndsWith("12le",StringComparison.Ordinal)?12:
            pixels.EndsWith("16le",StringComparison.Ordinal)?16:8;
        if(clip.ColourInfo is { } originalColour && originalColour.BitDepth>actualDepth)
            throw new NotSupportedException("Optical reverse source does not preserve the requested precision.");
        // Older saved snapshots may underestimate source bit depth. The
        // decoded layout is authoritative for staging; never send a high
        // precision source through the eight-bit minterpolate filter.
        if(actualDepth>8 && (clip.ColourInfo is null || clip.ColourInfo.BitDepth!=actualDepth))
            clip=clip with {ColourInfo=(clip.ColourInfo??media.ColourInfo) with {BitDepth=actualDepth}};
        bool precision=NeedsHighPrecision(clip);
        if(precision && media.RotationDegrees!=0)throw new NotSupportedException("Precision flow needs unrotated source planes.");
        int chunk=ChunkFrames(media.Width,media.Height,pixels.EndsWith("le",StringComparison.Ordinal)?8:4);
        string folder=await NewClipFolderAsync(token).ConfigureAwait(false);
        long count=SequenceTimecode.LastExclusive(clip.Duration,rate);
        var (seek,span)=TimeRemapFilterBuilder.InputSpan(clip,rate.Value);
        string tb=rate.Denominator+"/"+rate.Numerator;
        ProcessStartInfo forward;
        string? sampled=null;
        if(precision)
        {
            var range=clip.TimeRemap.SourceRange(clip.SourceIn,clip.Duration);
            double decodeSeek=Math.Max(0,Math.Floor(range.Minimum-1));
            double decodeSpan=Math.Min(media.DurationSeconds-decodeSeek,range.Maximum-decodeSeek+1);
            string raw=Path.Combine(folder,"source.yuv"),stamps=Path.Combine(folder,"source.pts");
            sampled=Path.Combine(folder,"sampled.yuv");
            var decode=Tool("ffmpeg","-v","error","-nostdin","-threads","2","-ss",N(decodeSeek),
                "-t",N(decodeSpan),"-i",source,"-map","0:v:0","-an","-c:v","rawvideo","-threads:v","1",
                "-pix_fmt",pixels,"-enc_time_base","1/1000000","-fps_mode","passthrough",
                "-f","tee","[f=rawvideo]source.yuv|[f=framehash:hash=adler32]source.pts");
            decode.WorkingDirectory=folder;
            await RunAsync(decode,"Decode precision optical flow source",token).ConfigureAwait(false);
            var raster=HighPrecisionOpticalFlow.Raster.From(media.Width,media.Height,pixels);
            using(var cpu=await GlobalResourceManager.Shared.AcquireAsync(GlobalResourceManager.Priority.Normal,
                2,2,token,"Precision optical flow reconstruction").ConfigureAwait(false))
            {
                await Task.Run(()=>HighPrecisionOpticalFlow.Reconstruct(raw,stamps,sampled,raster,clip,rate,decodeSeek,
                    reverse,decodeSeek+decodeSpan>=media.DurationSeconds-1e-6,CheckDisk,cpu.Token),cpu.Token).ConfigureAwait(false);
                cpu.Token.ThrowIfCancellationRequested();
            }
            File.Delete(raw);File.Delete(stamps);
            forward=Tool("ffmpeg","-v","error","-nostdin","-f","rawvideo","-pixel_format",pixels,
                "-video_size",media.Width+"x"+media.Height,"-framerate",rate.Ffmpeg,"-i",sampled,"-map","0:v:0","-an");
            var colour=clip.ColourInfo!;
            foreach(string arg in new[]{"-color_range",colour.FullRange?"pc":"tv","-color_primaries",VideoColourManagement.PrimariesTag(colour.Profile),
                "-colorspace",VideoColourManagement.MatrixTag(colour.Profile),"-color_trc",VideoColourManagement.TransferTag(colour.Profile)})
                forward.ArgumentList.Add(arg);
        }
        else
        {
            var script=Path.Combine(folder,"forward.filter");
            await File.WriteAllTextAsync(script,"format="+pixels+","+TimeRemapFilterBuilder.OpticalReverseChronological(clip,rate,seek).TrimEnd(','),token).ConfigureAwait(false);
            forward=Tool("ffmpeg","-v","error","-nostdin","-threads","2","-filter_threads","2",
                "-ss",N(seek),"-t",N(span),"-i",source,"-map","0:v:0","-an","-/filter:v",script);
        }
        foreach(string arg in new[]{"-frames:v",N(count),"-c:v","ffv1","-level","3","-g","1","-threads","2","-pix_fmt",pixels,
            "-enc_time_base",tb,"-fps_mode","passthrough","-f","segment","-segment_format","nut",
            "-segment_time",N(SequenceTimecode.SecondsAt(chunk,rate)),"-segment_time_delta",N(.5/rate.Value),
            "-reset_timestamps","1",Path.Combine(folder,"part-%08d.nut")})forward.ArgumentList.Add(arg);
        await RunAsync(forward,"Spool chronological optical flow",token).ConfigureAwait(false);
        if(sampled is not null)File.Delete(sampled);
        var files=Directory.GetFiles(folder,"part-*.nut").OrderBy(p=>p,StringComparer.Ordinal).ToArray();
        if(files.Length==0)throw new InvalidDataException("Optical reverse spool is empty.");
        long total=0;
        var manifest=new List<string>{"ffconcat version 1.0"};
        foreach(string file in reverse?files.Reverse():files)
        {
            long frames=await CountAsync(file,token).ConfigureAwait(false);
            if(frames>chunk+1 || frames>count-total)throw new InvalidDataException("Optical reverse chunk exceeds frame budget.");
            total+=frames;
            string reversed=Path.Combine(folder,"rev-"+Path.GetFileName(file));
            if(!reverse){manifest.Add("file '"+Path.GetFileName(file)+"'");manifest.Add("duration "+N(SequenceTimecode.SecondsAt(frames,rate)));continue;}
            await RunAsync(Tool("ffmpeg","-v","error","-nostdin","-threads","2","-i",file,"-an",
                "-vf","reverse,settb="+tb+",setpts=N","-c:v","ffv1","-level","3","-g","1","-threads","2",
                "-pix_fmt","+"+pixels,"-enc_time_base",tb,"-fps_mode","passthrough",reversed),
                "Reverse bounded optical chunk",token).ConfigureAwait(false);
            if(await CountAsync(reversed,token).ConfigureAwait(false)!=frames)
                throw new InvalidDataException("Reverse chunk lost frames.");
            File.Delete(file);
            manifest.Add("file '"+Path.GetFileName(reversed)+"'");
            manifest.Add("duration "+N(SequenceTimecode.SecondsAt(frames,rate)));
        }
        if(total!=count)throw new InvalidDataException("Optical reverse chronological spool lost frames.");
        string list=Path.Combine(folder,"join.ffconcat"),output=Path.Combine(folder,"reverse.nut");
        await File.WriteAllLinesAsync(list,manifest,token).ConfigureAwait(false);
        var join=Tool("ffmpeg","-v","error","-nostdin","-threads","2","-f","concat","-safe","1","-i",list);
        void Add(params string[] args){foreach(string arg in args)join.ArgumentList.Add(arg);}
        // Precompute only source audio mapping and retiming (the graph's
        // original order); preserve subsequent source/clip audio effects.
        bool audio=!preview && clip.HasAudio;
        if(audio)Add("-ss",N(seek),"-t",N(span),"-i",clip.SourcePath);
        Add("-map","0:v:0","-vf","settb="+tb+",setpts=N","-c:v","ffv1","-level","3","-g","1","-threads","2",
            "-pix_fmt","+"+pixels,"-enc_time_base",tb,"-fps_mode","passthrough","-frames:v",N(count));
        if(audio)Add("-map","1:a:0","-af",(SourceProcessingService.AudioMapping(clip.SourceAudioMapping)+
            TimeRemapFilterBuilder.Audio(clip,rate.Value)).TrimEnd(','),"-c:a","pcm_f32le","-t",N(SequenceTimecode.SecondsAt(count,rate)));
        else Add("-an");
        Add(output);
        await RunAsync(join,"Join reversed optical chunks",token).ConfigureAwait(false);
        if(await CountAsync(output,token).ConfigureAwait(false)!=count)
            throw new InvalidDataException("Optical reverse join lost frames.");
        foreach(string file in Directory.GetFiles(folder,"rev-*.nut").Concat(Directory.GetFiles(folder,"part-*.nut")))File.Delete(file);
        File.Delete(list);
        return clip with {SourcePath=output,PreviewVideoPath=null,SourceIn=0,Remap=null,
            StableVideoClock=false,SourceGeneration=Guid.NewGuid().ToString("N"),PreparedOpticalReverse=true,
            HasAudio=audio,SourceAudioMapping=SourceAudioMapping.Original};
    }
    public ValueTask DisposeAsync()
    {
        // A failed deletion must not advertise its occupied bytes as free
        // to another preparation. Keep the reservation and allow a retry.
        if(_folder is not null)
        {
            try {Directory.Delete(_folder,true);}
            catch(DirectoryNotFoundException) { }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {
                DiagnosticsLog.LogIgnored("Optical reverse temporary cleanup",ex);
                return ValueTask.CompletedTask;
            }
            _folder=null;
        }
        lock(SpoolGate)
        {
            _reservedBytes-=_budget;
            _budget=0;
        }
        return ValueTask.CompletedTask;
    }
}
