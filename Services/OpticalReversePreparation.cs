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
    private string? _folder;
    private long _budget;
    internal RenderSequence Sequence {get;private set;}
    internal bool Changed=>_folder is not null;
    private OpticalReversePreparation(RenderSequence sequence)=>Sequence=sequence;
    private static string N(double value)=>value.ToString("0.###############",CultureInfo.InvariantCulture);
    internal static int ChunkFrames(int width,int height)
    {
        // Conservative allowance includes 16-bit four-channel storage,
        // decoder/filter ownership and frame bookkeeping.
        long bytes=checked((long)width*height*16);
        if(bytes<=0 || bytes>ReverseMemoryBytes/2)
            throw new NotSupportedException("Optical reverse source raster exceeds the bounded chunk budget.");
        return (int)Math.Clamp(ReverseMemoryBytes/bytes-1,1,120);
    }
    internal static async Task<OpticalReversePreparation> PrepareAsync(RenderSequence sequence,
        CancellationToken token,bool preview=false)
    {
        var lease=new OpticalReversePreparation(sequence);
        try
        {
            lease.Sequence=await lease.PrepareSequenceAsync(sequence,preview,token,0).ConfigureAwait(false);
            return lease;
        }
        catch {await lease.DisposeAsync().ConfigureAwait(false);throw;}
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
                next=next with {NestedSequence=await PrepareSequenceAsync(nested,preview,token,depth+1).ConfigureAwait(false)};
            if(TimeRemapFilterBuilder.NeedsOpticalReverse(next) &&
                SequenceTimecode.LastExclusive(next.Duration,sequence.FrameRate)>InlineFrames)
            {
                if(next.NestedSequence is not null)
                    throw new NotSupportedException("Long optical reverse of a nested sequence needs a bounded child intermediate.");
                next=await PrepareClipAsync(next,sequence.FrameRate,preview,token).ConfigureAwait(false);
            }
            changed|=!ReferenceEquals(next,clip);clips.Add(next);
        }
        return changed?sequence with {Clips=clips.ToArray()}:sequence;
    }
    private string NewClipFolder()
    {
        if(_folder is null)
        {
            _folder=Path.Combine(Path.GetTempPath(),"cv-optical-reverse-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_folder);
            _budget=Math.Min(MaximumSpoolBytes,new DriveInfo(Path.GetPathRoot(_folder)!).AvailableFreeSpace-FreeSpaceReserve);
            if(_budget<16*1024*1024)throw new IOException("Insufficient disk space for bounded optical reverse.");
        }
        string folder=Path.Combine(_folder,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);return folder;
    }
    private void CheckDisk()
    {
        if(_folder is null)return;
        long bytes=0;
        foreach(string path in Directory.EnumerateFiles(_folder,"*",SearchOption.AllDirectories))
            bytes=checked(bytes+new FileInfo(path).Length);
        if(bytes>_budget || new DriveInfo(Path.GetPathRoot(_folder)!).AvailableFreeSpace<FreeSpaceReserve)
            throw new IOException("Optical reverse staging exceeded its disk budget.");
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
    private async Task<RenderClip> PrepareClipAsync(RenderClip clip,SequenceFrameRate rate,bool preview,CancellationToken token)
    {
        string source=preview && !string.IsNullOrEmpty(clip.PreviewVideoPath)?clip.PreviewVideoPath!:clip.SourcePath;
        using var sourceLock=File.Open(source,FileMode.Open,FileAccess.Read,FileShare.Read);
        var media=await FfmpegMediaService.ProbeAsync(source,token).ConfigureAwait(false);
        if(!media.HasVideo || media.Width<=0 || media.Height<=0)throw new InvalidDataException("Missing optical reverse source raster.");
        int chunk=ChunkFrames(media.Width,media.Height);
        // These are the planar formats shared by the interpolation filters
        // and FFV1. Fail closed instead of silently discarding precision/alpha.
        string pixels=media.PixelFormat switch
        {
            "nv12"=>"yuv420p","p010le"=>"yuv420p10le",
            "yuv420p" or "yuv422p" or "yuv444p" or "yuv420p10le" or "yuv422p10le" or "yuv444p10le" or
            "yuv420p12le" or "yuv422p12le" or "yuv444p12le" or "yuv420p16le" or "yuv422p16le" or "yuv444p16le"
                =>media.PixelFormat,
            _=>throw new NotSupportedException("Bounded optical reverse cannot preserve this source pixel format.")
        };
        if(clip.ColourInfo is { BitDepth:>8 } && !pixels.EndsWith("le",StringComparison.Ordinal))
            throw new NotSupportedException("Optical reverse proxy does not preserve source precision.");
        string folder=NewClipFolder();
        long count=SequenceTimecode.LastExclusive(clip.Duration,rate);
        var (seek,span)=TimeRemapFilterBuilder.InputSpan(clip,rate.Value);
        string tb=rate.Denominator+"/"+rate.Numerator;
        var forward=Tool("ffmpeg","-v","error","-nostdin","-threads","2","-filter_threads","2",
            "-ss",N(seek),"-t",N(span),"-i",source,"-map","0:v:0","-an",
            "-vf",TimeRemapFilterBuilder.OpticalReverseChronological(clip,rate,seek).TrimEnd(','),
            "-frames:v",N(count),"-c:v","ffv1","-level","3","-g","1","-threads","2","-pix_fmt",pixels,
            "-enc_time_base",tb,"-fps_mode","passthrough","-f","segment","-segment_format","nut",
            "-segment_time",N(SequenceTimecode.SecondsAt(chunk,rate)),"-segment_time_delta",N(.5/rate.Value),
            "-reset_timestamps","1",Path.Combine(folder,"part-%08d.nut"));
        await RunAsync(forward,"Spool chronological optical reverse",token).ConfigureAwait(false);
        var files=Directory.GetFiles(folder,"part-*.nut").OrderBy(p=>p,StringComparer.Ordinal).ToArray();
        if(files.Length==0)throw new InvalidDataException("Optical reverse spool is empty.");
        long total=0;
        var manifest=new List<string>{"ffconcat version 1.0"};
        foreach(string file in files.Reverse())
        {
            long frames=await CountAsync(file,token).ConfigureAwait(false);
            if(frames>chunk+1 || frames>count-total)throw new InvalidDataException("Optical reverse chunk exceeds frame budget.");
            total+=frames;
            string reversed=Path.Combine(folder,"rev-"+Path.GetFileName(file));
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
        // Reverse retiming mutes original audio. Preserve a silent stream
        // if the original graph expected one, including linked-audio logic.
        if(clip.HasAudio)Add("-f","lavfi","-i","anullsrc=r=48000:cl=stereo");
        Add("-map","0:v:0","-vf","settb="+tb+",setpts=N","-c:v","ffv1","-level","3","-g","1","-threads","2",
            "-pix_fmt","+"+pixels,"-enc_time_base",tb,"-fps_mode","passthrough","-frames:v",N(count));
        if(clip.HasAudio)Add("-map","1:a:0","-c:a","pcm_s16le","-t",N(SequenceTimecode.SecondsAt(count,rate)));
        else Add("-an");
        Add(output);
        await RunAsync(join,"Join reversed optical chunks",token).ConfigureAwait(false);
        if(await CountAsync(output,token).ConfigureAwait(false)!=count)
            throw new InvalidDataException("Optical reverse join lost frames.");
        foreach(string file in Directory.GetFiles(folder,"rev-*.nut"))File.Delete(file);
        File.Delete(list);
        return clip with {SourcePath=output,PreviewVideoPath=null,SourceIn=0,Remap=null,
            StableVideoClock=false,SourceGeneration=Guid.NewGuid().ToString("N"),PreparedOpticalReverse=true};
    }
    public ValueTask DisposeAsync()
    {
        if(_folder is not null)
        {
            try {Directory.Delete(_folder,true);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {DiagnosticsLog.LogIgnored("Optical reverse temporary cleanup",ex);}
            _folder=null;
        }
        return ValueTask.CompletedTask;
    }
}
