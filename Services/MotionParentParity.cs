using System.Diagnostics;
using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Final output reference, not merely child alpha equivalence. Both sides use
// the production graph, same output profile, raster, timestamps and sources.
internal static class MotionParentParity
{
    internal static long[] Witnesses(RenderSequence sequence,int width,int height)
    {
        var frames=new SortedSet<long>(NativeGpuExportService.ParityFrames(sequence,width,height));
        void Visit(RenderSequence scene,long origin,long first,long last,int depth)
        {
            if(depth>32 || scene.FrameRate!=sequence.FrameRate)
                throw new NotSupportedException("Nested parent proof requires a matching frame lattice.");
            foreach(var clip in scene.Clips.Where(c=>c.NestedSequence is not null &&
                TimelineRenderService.ConsumesVideo(scene,c)))
            {
                if(clip.TimeRemap.Enabled || !NativeGpuExportService.IsFrameAligned(clip.Start,scene.FrameRate) ||
                   !NativeGpuExportService.IsFrameAligned(clip.SourceIn,scene.FrameRate) ||
                   !NativeGpuExportService.IsFrameAligned(clip.Duration,scene.FrameRate))
                    throw new NotSupportedException("Parent proof cannot map a retimed or subframe nested source.");
                var child=clip.NestedSequence!;
                if(child.FrameRate!=scene.FrameRate)throw new NotSupportedException("Mixed nested frame rates.");
                long start=origin+SequenceTimecode.FrameAt(clip.Start,scene.FrameRate);
                long end=start+SequenceTimecode.FrameAt(clip.Duration,scene.FrameRate);
                long childOrigin=start-SequenceTimecode.FrameAt(clip.SourceIn,scene.FrameRate);
                long a=Math.Max(start,first), b=Math.Min(end,last);
                if(a>=b)continue;
                // Evaluate the visible child window with preserved original
                // animation clocks, including fades and moving masks.
                var slice=TimelinePreviewGraph.Slice(child,
                    SequenceTimecode.SecondsAt(a-childOrigin,child.FrameRate),
                    SequenceTimecode.SecondsAt(b-a,child.FrameRate));
                foreach(var sample in NativeGpuExportService.ParityFrames(slice,width,height))
                    if(a+sample<b)frames.Add(a+sample);
                Visit(child,childOrigin,a,b,depth+1);
                if(frames.Count>NativeGpuExportService.MaximumParitySamples)
                    throw new NotSupportedException("Parent proof exceeds bounded sample budget.");
            }
        }
        Visit(sequence,0,0,NativeGpuExportService.FrameCount(sequence),0);
        return frames.ToArray();
    }

    internal static ProcessStartInfo ReferenceInput(RenderSequence scene,ExportSettings delivery,
        IReadOnlyList<long> frames,string script,string format)
    {
        var graph=TimelineRenderService.BuildFilterGraph(scene,delivery,includeAudio:false);
        var select="select='"+string.Join("+",frames.Select(n=>"eq(n\\,"+
            n.ToString(CultureInfo.InvariantCulture)+")"))+"',format="+format;
        File.WriteAllText(script,graph.TrimEnd().TrimEnd(';')+";[vout]"+select+"[motionproof]");
        var info=new ProcessStartInfo(FfmpegMediaService.FindTool("ffmpeg"))
        { UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true };
        foreach(var arg in new[]{"-hide_banner","-loglevel","error","-nostdin","-filter_complex_threads","2"})info.ArgumentList.Add(arg);
        TimelineRenderService.AppendExportInputs(info,scene);
        foreach(var arg in new[]{"-/filter_complex",script,"-map","[motionproof]","-an","-frames:v",
            frames.Count.ToString(CultureInfo.InvariantCulture),"-fps_mode","passthrough","-c:v","rawvideo",
            "-threads:v","1","-pix_fmt",format,"-f","rawvideo","pipe:1"})info.ArgumentList.Add(arg);
        return info;
    }

    internal static async Task ValidateAsync(RenderSequence original,RenderSequence candidate,
        ExportSettings delivery,string directory,CancellationToken token)
    {
        if(original.TransparentComposition || original.DurationSeconds>120 ||
            original.FrameRate!=candidate.FrameRate || original.DurationSeconds!=candidate.DurationSeconds ||
            original.Settings!=candidate.Settings)
            throw new NotSupportedException("Final parent proof requires a bounded opaque delivery sequence.");
        var frames=Witnesses(original,delivery.Width,delivery.Height);
        bool hdr=!delivery.SdrPreview && VideoColourManagement.Hdr(delivery.OutputColour);
        var format=hdr?"yuv420p10le":"bgra";
        int bytes=checked(delivery.Width*delivery.Height*(hdr?3:4));
        long required=checked((long)bytes*frames.Length);
        if(required>1024L*1024*1024 ||
            new DriveInfo(Path.GetPathRoot(Path.GetFullPath(directory))!).AvailableFreeSpace<required+256L*1024*1024)
            throw new NotSupportedException("Parent proof exceeds the scratch allowance.");
        var reference=Path.Combine(directory,"parent-original.ffgraph");
        var staged=Path.Combine(directory,"parent-staged.ffgraph");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            using var spool=new FileStream(Path.Combine(directory,"parent-proof.raw"),FileMode.CreateNew,
                FileAccess.ReadWrite,FileShare.None,1024*1024,FileOptions.DeleteOnClose|FileOptions.SequentialScan);
            await NativeGpuExportService.ReadSamplesAsync(ReferenceInput(original,delivery,frames,reference,format),
                "Original motion parent",frames.Length,bytes,(_,pixels)=>spool.Write(pixels),timeout.Token).ConfigureAwait(false);
            spool.Position=0;
            var expected=new byte[bytes];
            await NativeGpuExportService.ReadSamplesAsync(ReferenceInput(candidate,delivery,frames,staged,format),
                "Staged motion parent",frames.Length,bytes,(i,pixels)=>
                {
                    spool.ReadExactly(expected);
                    // Lossless source replacement must be identical at
                    // final output; no encoder error allowance is needed.
                    if(!expected.AsSpan().SequenceEqual(pixels))
                        throw new InvalidDataException($"Staged parent differs from production reference at frame {frames[i]}.");
                },timeout.Token).ConfigureAwait(false);
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested)
        { throw new TimeoutException("Final parent parity timed out."); }
        finally
        {
            foreach(var path in new[]{reference,staged})
                try { File.Delete(path); }
                catch(IOException ex) { DiagnosticsLog.LogIgnored("Motion parent proof cleanup",ex); }
                catch(UnauthorizedAccessException ex) { DiagnosticsLog.LogIgnored("Motion parent proof cleanup",ex); }
        }
    }
}
