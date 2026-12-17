using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record MediaIngestReport(
    string Name, string Container, string VideoCodec, string PixelFormat,
    double AverageFps, double NominalFps, bool VariableFrameRate,
    int FrameSamples, int Width, int Height, int RotationDegrees,
    string AudioCodec, int AudioSampleRate, string AudioChannels,
    string Timecode, string ColourPrimaries, string ColourTransfer,
    double DurationSeconds, int VideoStreams, int AudioStreams,
    IReadOnlyList<string> Issues)
{
    public string Describe() =>
        $"{Name}\nContainer: {Container}\nVideo: {VideoCodec} " +
        $"{Width}×{Height} ({PixelFormat})\n" +
        $"Frame rates: avg {AverageFps:0.###}, nominal {NominalFps:0.###} fps" +
        $" • {(VariableFrameRate ? "VFR indicators detected" : "No VFR indicators in sample")}" +
        $" ({FrameSamples} frames sampled)\n" +
        $"Audio: {AudioCodec} • {AudioSampleRate} Hz • {AudioChannels}\n" +
        $"Streams: {VideoStreams} video, {AudioStreams} audio\n" +
        $"Rotation: {RotationDegrees}° • Timecode: {(Timecode.Length > 0 ? Timecode : "not present")}\n" +
        $"Colour: {ColourPrimaries} / {ColourTransfer}\nDuration: {DurationSeconds:0.###}s\n\n" +
        (Issues.Count == 0 ? "No ingest warnings." :
            "Compatibility warnings:\n• " + string.Join("\n• ", Issues));
}

internal sealed record MediaConformOptions(double FrameRate, bool ConformVideo,
    bool ConformAudio);

internal sealed record MediaConformProgress(double Fraction, string Description);

/// <summary>Local ffprobe-based source inspection and optional lossless
/// conversion for editing. Originals are never rewritten or deleted.</summary>
internal static class MediaIngestService
{
    private static readonly JsonSerializerOptions ManifestJson =
        new() { WriteIndented = true };

    private static string N(double value) =>
        value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Prop(JsonElement obj, string key)
    {
        if (obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty(key, out var value)) return "";
        return value.ToString();
    }

    private static double Number(JsonElement obj, string key) =>
        double.TryParse(Prop(obj,key),NumberStyles.Float,
            CultureInfo.InvariantCulture,out var parsed) &&
            double.IsFinite(parsed) ? parsed : 0;

    private static double Rate(string rate)
    {
        var parts=rate.Split('/');
        if(parts.Length==2 &&
           double.TryParse(parts[0],NumberStyles.Float,CultureInfo.InvariantCulture,out var top) &&
           double.TryParse(parts[1],NumberStyles.Float,CultureInfo.InvariantCulture,out var bottom) &&
           bottom>0)return top/bottom;
        return double.TryParse(rate,NumberStyles.Float,CultureInfo.InvariantCulture,out var parsed)
            && double.IsFinite(parsed)?parsed:0;
    }

    private static string Tag(JsonElement element,string key)
    {
        if (element.ValueKind!=JsonValueKind.Object ||
            !element.TryGetProperty("tags",out var tags) ||
            tags.ValueKind!=JsonValueKind.Object) return "";
        foreach(var item in tags.EnumerateObject())
            if(item.Name.Equals(key,StringComparison.OrdinalIgnoreCase))
                return item.Value.ToString();
        return "";
    }

    public static IReadOnlyList<string> QuickWarnings(MediaAsset asset)
    {
        var issues=new List<string>();
        if(asset.IsStillImage)return issues;
        if(asset.HasVideo && asset.FramesPerSecond<=0)
            issues.Add("Video frame rate is unknown; frame-accurate seeking may be unreliable.");
        if(asset.HasVideo && asset.FramesPerSecond>60.01)
            issues.Add("High-frame-rate media may benefit from conforming or proxies.");
        if(asset.ColourInfo.Profile is VideoColourSpace.Rec2020Pq or
            VideoColourSpace.Rec2020Hlg)
            issues.Add("HDR footage: preserve source bit depth and colour metadata.");
        if(asset.ColourInfo.BitDepth>8)
            issues.Add("High-bit-depth footage needs a colour-preserving workflow.");
        if (asset.HasVideo && asset.VariableFrameCadence == true)
            issues.Add("Irregular or inconsistent source cadence detected; use phase-preserving software rendering or conform media.");
        else if (asset.HasVideo && asset.NominalFramesPerSecond > 0 &&
            asset.FramesPerSecond > 0 &&
            Math.Abs(asset.NominalFramesPerSecond-asset.FramesPerSecond) /
                asset.NominalFramesPerSecond > .012)
            issues.Add("Nominal and average frame rate differ; inspect for VFR timestamps.");
        if (asset.HasAudio && asset.AudioSampleRate is > 0 and not 48000)
            issues.Add("Non-48 kHz audio: resampling may improve sync compatibility.");
        if (asset.HasVideo && asset.RotationDegrees % 360 != 0)
            issues.Add("Rotation metadata present; verify the orientation on export.");
        if (asset.HasVideo && asset.VideoCodec is "av1" or "vp9")
            issues.Add("Advanced video codec may require a playback proxy.");
        return issues;
    }

    public static async Task<MediaIngestReport> InspectAsync(
        string path,CancellationToken token=default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Media is offline.",path);
        var args=new[]
        {
            "-v","error",
            "-read_intervals","%+8","-show_streams","-show_format",
            "-show_frames","-show_entries",
            "stream=index,codec_type,codec_name,pix_fmt,width,height,avg_frame_rate,r_frame_rate,sample_rate,channel_layout,color_primaries,color_transfer:stream_tags=rotate,timecode:stream_side_data=rotation:format=format_name,duration:format_tags=timecode:frame=media_type,best_effort_timestamp_time",
            "-of","json",path
        };
        // Inspect stream metadata together with a bounded 8-second
        // timestamp sample; only video frames feed the VFR heuristic.
        var text=await RunProbeAsync(args,token);
        using var json=JsonDocument.Parse(text);
        var root=json.RootElement;
        var format=root.TryGetProperty("format",out var f)?f:default;
        var streams=root.TryGetProperty("streams",out var ss) &&
            ss.ValueKind==JsonValueKind.Array?ss.EnumerateArray().ToArray():Array.Empty<JsonElement>();
        var video=streams.FirstOrDefault(x=>Prop(x,"codec_type")=="video");
        var audio=streams.FirstOrDefault(x=>Prop(x,"codec_type")=="audio");
        var avg=Rate(Prop(video,"avg_frame_rate"));
        var nominal=Rate(Prop(video,"r_frame_rate"));
        var rotation=0;
        if(video.ValueKind==JsonValueKind.Object)
        {
            if(video.TryGetProperty("side_data_list",out var data) &&
                data.ValueKind==JsonValueKind.Array)
                foreach(var side in data.EnumerateArray())
                {
                    var value=Number(side,"rotation");
                    if(value!=0)rotation=(int)Math.Round(value);
                }
            if(rotation==0 && int.TryParse(Tag(video,"rotate"),out var tagRotation))
                rotation=tagRotation;
        }
        var frameTimes=new List<double>();
        if(root.TryGetProperty("frames",out var frames) &&
            frames.ValueKind==JsonValueKind.Array)
            foreach(var frame in frames.EnumerateArray())
            {
                if(Prop(frame,"media_type") is not ("" or "video"))continue;
                var t=Number(frame,"best_effort_timestamp_time");
                if(t>=0 && double.IsFinite(t))frameTimes.Add(t);
                if(frameTimes.Count>=1000)break;
            }
        frameTimes.Sort();
        var deltas=frameTimes.Zip(frameTimes.Skip(1),(a,b)=>b-a)
            .Where(d=>d>.0001 && d<1).OrderBy(d=>d).ToArray();
        var vfr=false;
        if(deltas.Length>=12)
        {
            var mid=deltas[deltas.Length/2];
            vfr=deltas.Count(d=>Math.Abs(d-mid)>Math.Max(.002,mid*.13)) >
                Math.Max(2,deltas.Length*.07);
        }
        if(avg>0 && nominal>0 && Math.Abs(avg-nominal)/nominal>.012)
            vfr=true;

        var issues=new List<string>();
        if(vfr)issues.Add("Possible variable-frame-rate media. A constant-frame-rate copy may improve seeking and sync.");
        if(Prop(video,"codec_name") is "hevc" && Prop(video,"pix_fmt").Contains("10"))
            issues.Add("10-bit HEVC needs a high-bit-depth colour-preserving pipeline.");
        if(Prop(video,"codec_name") is "av1" or "vp9")
            issues.Add("Advanced codec: software decoding may be slower; consider a proxy.");
        var videoStreams=streams.Count(x=>Prop(x,"codec_type")=="video");
        var audioStreams=streams.Count(x=>Prop(x,"codec_type")=="audio");
        if(videoStreams>1 || audioStreams>1)
            issues.Add("Multiple picture/sound streams: keep original, as this conform recipe handles one of each.");
        if(audio.ValueKind==JsonValueKind.Object &&
           (int)Number(audio,"sample_rate") is >0 and not 48000)
            issues.Add("Audio isn't 48 kHz; conforming can resample with timestamp correction.");
        if(Math.Abs(rotation)%360!=0)
            issues.Add("Source has rotation metadata. Verify displayed orientation after conforming.");
        var transfer=Prop(video,"color_transfer");
        if(transfer is "smpte2084" or "arib-std-b67")
            issues.Add("HDR footage: automatic SDR conversion is intentionally disabled.");
        if(avg>60.01)issues.Add("High-frame-rate source may require additional decoding resources.");
        if(video.ValueKind==JsonValueKind.Object && avg<=0)
            issues.Add("Unknown video frame rate.");
        return new MediaIngestReport(Path.GetFileName(path),
            Prop(format,"format_name"),Prop(video,"codec_name"),
            Prop(video,"pix_fmt"),avg,nominal,vfr,frameTimes.Count,
            (int)Number(video,"width"),(int)Number(video,"height"),rotation,
            Prop(audio,"codec_name"),(int)Number(audio,"sample_rate"),
            Prop(audio,"channel_layout"),Tag(video,"timecode") is { Length:>0 } tc
                ?tc:Tag(format,"timecode"),
            Prop(video,"color_primaries"),transfer,Number(format,"duration"),
            videoStreams,audioStreams,issues);
    }

    public static async Task<string> ConformAsync(MediaAsset original,
        string targetDirectory,MediaConformOptions options,
        IProgress<MediaConformProgress>? progress,CancellationToken token)
    {
        if (!options.ConformVideo && !options.ConformAudio)
            throw new ArgumentException("Choose video and/or audio conforming.");
        if (options.FrameRate is not (24 or 25 or 30 or 60))
            throw new ArgumentException("Choose 24, 25, 30 or 60 fps.");
        var source=string.IsNullOrWhiteSpace(original.OriginalFilePath)
            ? original.FilePath:original.OriginalFilePath;
        if(original.InterchangeOffline || !File.Exists(source)||new FileInfo(source).Length==0)
            throw new IOException("Original source is missing or empty.");
        if(original.IsStillImage)
            throw new InvalidOperationException("Still images don't need frame-rate conforming.");
        // Re-inspect the actual camera original rather than trusting
        // metadata from old saved projects, which may lack HDR/rotation tags.
        if(original.HasVideo)
        {
            var inspected=await InspectAsync(source,token);
            if(inspected.VideoStreams>1 || inspected.AudioStreams>1)
                throw new InvalidOperationException(
                    "Multiple source streams must be preserved; this recipe supports one video and one audio stream.");
            if(inspected.ColourTransfer is "smpte2084" or "arib-std-b67" ||
                inspected.RotationDegrees%360!=0 ||
                inspected.PixelFormat.Contains("p10",StringComparison.OrdinalIgnoreCase) ||
                inspected.PixelFormat.Contains("p12",StringComparison.OrdinalIgnoreCase) ||
                inspected.PixelFormat.Contains("p16",StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "Source uses HDR, high-bit-depth or rotation metadata. Preserve the original and use proxy editing.");
        }
        if(original.ColourInfo.Profile is VideoColourSpace.Rec2020Pq or
           VideoColourSpace.Rec2020Hlg ||
           original.ColourInfo.Detected is SourceColourOverride.Rec2020Pq or
               SourceColourOverride.Rec2020Hlg ||
           original.ColourInfo.BitDepth>8)
            throw new InvalidOperationException(
                "HDR/high-bit-depth footage is preserved; use original or proxy editing.");
        if(original.RotationDegrees%360!=0)
            throw new InvalidOperationException(
                "Rotation-tagged sources are kept original to avoid changing orientation in existing edits.");
        if(original.HasVideo && !options.ConformVideo)
            throw new InvalidOperationException(
                "Video sources require video conforming to retain their picture.");
        if(original.HasAudio && !options.ConformAudio)
            throw new InvalidOperationException(
                "Audio-bearing sources require audio conforming to retain sound.");
        var folder=Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(folder);
        var id=original.Id.Length>8?original.Id[..8]:original.Id;
        var baseName=string.Concat(Path.GetFileNameWithoutExtension(source)
            .Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'_':c));
        var target=Path.Combine(folder,baseName+"_conformed_"+id+".mkv");
        if(File.Exists(target))
            throw new IOException("Conformed destination already exists. Choose a different folder.");
        var staging=Path.Combine(folder,"."+Guid.NewGuid().ToString("N")+".partial.mkv");
        try
        {
            var args=new List<string>{"-hide_banner","-nostdin","-loglevel","error",
                "-stats_period","0.5","-i",source};
            if(original.HasVideo)
                args.AddRange(new[]{
                    "-map","0:v:0",
                    "-vf","fps="+N(options.FrameRate)+":start_time=0:round=near",
                    "-c:v","ffv1","-level","3"
                });
            else args.Add("-vn");
            if(original.HasAudio)
                args.AddRange(new[]{
                    "-map","0:a:0",
                    "-af","aresample=async=1:first_pts=0,aformat=sample_rates=48000:channel_layouts=stereo",
                    "-c:a","flac"
                });
            else args.Add("-an");
            args.AddRange(new[]{"-map_metadata","0","-sn","-dn",
                "-progress","pipe:1","-y",staging});
            var psi=new ProcessStartInfo
            {
                FileName=FfmpegMediaService.FindTool("ffmpeg"),
                UseShellExecute=false,CreateNoWindow=true,
                RedirectStandardOutput=true,RedirectStandardError=true
            };
            foreach(var arg in args)psi.ArgumentList.Add(arg);
            {
                await using var child=await ChildProcess.StartScheduledAsync(psi,"FFmpeg for conforming",token,
                    GlobalResourceManager.Priority.Normal, cpu: 2, disk: 2);
                var execution = child.ExecutionToken;
                var process=child.Process;
                while(await process.StandardOutput.ReadLineAsync(execution) is { } line)
                {
                    if(!line.StartsWith("out_time_us=",StringComparison.Ordinal))continue;
                    if(!long.TryParse(line.AsSpan(12),NumberStyles.Integer,
                        CultureInfo.InvariantCulture,out var micros))continue;
                    progress?.Report(new MediaConformProgress(
                        Math.Clamp(micros/1_000_000d/Math.Max(1,original.DurationSeconds),0,.99),
                        "Conforming "+original.Name));
                }
                await process.WaitForExitAsync(execution);
                var error=await child.Errors.WaitAsync(execution);
                execution.ThrowIfCancellationRequested();
                if(process.ExitCode!=0)
                    throw new InvalidDataException("FFmpeg conform failed: "+
                        error[^Math.Min(1000,error.Length)..]);
            } // Release the encode lease before probing the completed file.
            var probed=await FfmpegMediaService.ProbeAsync(staging,token);
            if(probed.HasVideo!=original.HasVideo ||
               probed.HasAudio!=original.HasAudio ||
               Math.Abs(probed.DurationSeconds-original.DurationSeconds)>.3 ||
               probed.Width!=original.Width || probed.Height!=original.Height)
                throw new InvalidDataException(
                    "Conformed output differs in streams, dimensions or duration. Original retained.");
            if(new FileInfo(staging).Length<1024)
                throw new InvalidDataException("Conform produced an incomplete media file.");
            token.ThrowIfCancellationRequested();
            File.Move(staging,target);
            progress?.Report(new MediaConformProgress(1,"Conformed "+original.Name));
            // Metadata is supplemental. A failed manifest write must never
            // invalidate an otherwise complete conformed master.
            try
            {
                var metadata=new
                {
                    schemaVersion=1,source=Path.GetFullPath(source),
                    sourceBytes=new FileInfo(source).Length,
                    sourceWriteTicks=File.GetLastWriteTimeUtc(source).Ticks,
                    producedUtc=DateTimeOffset.UtcNow,
                    frameRate=options.FrameRate,video=options.ConformVideo,
                    audio=options.ConformAudio,
                    output=Path.GetFileName(target)
                };
                await File.WriteAllTextAsync(target+".json",
                    JsonSerializer.Serialize(metadata,ManifestJson),token);
            }
            catch(OperationCanceledException) { /* finished media remains valid */ }
            catch(IOException) { /* nonessential metadata */ }
            catch(UnauthorizedAccessException) { /* nonessential metadata */ }
            return target;
        }
        finally
        {
            if(File.Exists(staging))
                try{File.Delete(staging);}
                catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }

    /// <summary>Only swap the active path after re-probing both ends.
    /// Existing clips keep their media ID and source timing.</summary>
    public static MediaAsset WithActivePath(MediaAsset previous,MediaAsset probed,
        string originalPath,string conformedPath)
    {
        return new MediaAsset
        {
            Id=previous.Id,FilePath=probed.FilePath,
            OriginalFilePath=originalPath,ConformedFilePath=conformedPath,
            DurationSeconds=probed.DurationSeconds,HasVideo=probed.HasVideo,
            HasAudio=probed.HasAudio,Width=probed.Width,Height=probed.Height,
            FramesPerSecond=probed.FramesPerSecond,
            NominalFramesPerSecond=probed.NominalFramesPerSecond,
            VariableFrameCadence=probed.VariableFrameCadence,
            VideoCodec=probed.VideoCodec, AudioCodec=probed.AudioCodec,
            PixelFormat=probed.PixelFormat,
            AudioSampleRate=probed.AudioSampleRate,
            AudioChannelLayout=probed.AudioChannelLayout,
            AudioStreamCount=probed.AudioStreamCount,
            AudioChannelCount=probed.AudioChannelCount,
            RotationDegrees=probed.RotationDegrees,
            SourceTimecode=probed.SourceTimecode.Length > 0
                ? probed.SourceTimecode : previous.SourceTimecode,
            ColourInfo=probed.ColourInfo with
                { Override=previous.ColourInfo.Override },
            BinId=previous.BinId,Tags=previous.Tags,Rating=previous.Rating,
            Notes=previous.Notes,
            SourceSettings=previous.SourceSettings, Camera=previous.Camera,
            // Transcoding/resampling can change the measured signal even when
            // time ranges agree. Never reuse analysis by stable ID alone.
            SourceGeneration=Guid.NewGuid().ToString("N")
        };
    }

    public static bool Compatible(EditorProject project,MediaAsset old,
        MediaAsset candidate,out string problem)
    {
        problem="";
        if(old.HasVideo!=candidate.HasVideo || old.HasAudio!=candidate.HasAudio ||
           old.Width!=candidate.Width || old.Height!=candidate.Height ||
           !MediaLibraryService.PreservesAudioTopology(old,candidate))
        {
            problem="Streams or dimensions aren't compatible with existing clips.";
            return false;
        }
        var usedEnd=MediaLibraryService.RequiredSourceEnd(project,old);
        if(!SourceMediaSettings.IsValid(old.SourceSettings,candidate.DurationSeconds,
                candidate.HasVideo,candidate.HasAudio,candidate.AudioChannelLayout) ||
           candidate.DurationSeconds+.025<usedEnd ||
           Math.Abs(candidate.DurationSeconds-old.DurationSeconds)>.3)
        {
            problem="Source duration/time ranges differ too much for a safe switch.";
            return false;
        }
        return true;
    }

    private static async Task<string> RunProbeAsync(IEnumerable<string> args,
        CancellationToken token)
    {
        var psi=new ProcessStartInfo
        {
            FileName=FfmpegMediaService.FindTool("ffprobe"),
            UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(var arg in args)psi.ArgumentList.Add(arg);
        await using var child=await ChildProcess.StartScheduledAsync(psi,"ffprobe",token,
            GlobalResourceManager.Priority.Visible);
        token = child.ExecutionToken;
        var process=child.Process;
        var stdout=process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var value=await stdout;
        var errors=await child.Errors;
        token.ThrowIfCancellationRequested();
        if(process.ExitCode!=0)
            throw new IOException("ffprobe inspection failed: "+
                errors[^Math.Min(errors.Length,600)..]);
        return value;
    }
}
