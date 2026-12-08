using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrypticVideo.Services;

internal enum ExportQcSeverity { Info, Warning, Error }
internal sealed record ExportQcIssue(
    ExportQcSeverity Severity, string Category, string Message,
    double? StartSeconds = null, double? EndSeconds = null);

internal sealed record ExportQcOptions(
    double BlackMinimumSeconds = 0.30,
    double SilenceMinimumSeconds = 1.5,
    double SilenceThresholdDb = -50,
    double PeakWarningDb = -0.1,
    double StartSyncToleranceSeconds = 0.12,
    double DurationToleranceSeconds = 0.5,
    bool FullDecode = true)
{
    public void Validate()
    {
        if (!double.IsFinite(BlackMinimumSeconds) ||
            BlackMinimumSeconds is < .05 or > 60 ||
            !double.IsFinite(SilenceMinimumSeconds) ||
            SilenceMinimumSeconds is < .1 or > 120 ||
            !double.IsFinite(SilenceThresholdDb) ||
            SilenceThresholdDb is < -90 or > -10 ||
            !double.IsFinite(PeakWarningDb) ||
            PeakWarningDb is < -12 or > 0 ||
            !double.IsFinite(StartSyncToleranceSeconds) ||
            StartSyncToleranceSeconds is < 0 or > 5 ||
            !double.IsFinite(DurationToleranceSeconds) ||
            DurationToleranceSeconds is < .05 or > 30)
            throw new ArgumentException("QC thresholds must be within supported ranges.");
    }
}

internal sealed record ExportQcReport(
    string File, DateTimeOffset AnalysedUtc, long FileBytes,
    string Sha256, double DurationSeconds, double ExpectedDurationSeconds,
    bool VideoPresent, bool AudioPresent, bool DecodedSuccessfully,
    bool IsImageSequence, IReadOnlyList<ExportQcIssue> Issues)
{
    public bool Passed => !Issues.Any(i => i.Severity == ExportQcSeverity.Error);
    public int Warnings => Issues.Count(i => i.Severity == ExportQcSeverity.Warning);
    public string Summary => (Passed ? "PASS" : "FAILED") +
        $" • {Warnings} warning(s), " +
        $"{Issues.Count(i=>i.Severity==ExportQcSeverity.Error)} error(s)";
}

/// <summary>Inspects only the finished delivered asset. No output file is
/// modified, and black/silence/clipping/sync findings are advisory, not
/// proof of creative or perceptual defects.</summary>
internal static class ExportQualityControlService
{
    private static readonly JsonSerializerOptions JsonOptions =
        new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private static readonly Regex Black = new(
        @"black_start:(?<start>-?\d+(?:\.\d+)?)\s+black_end:(?<end>-?\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SilenceStart = new(
        @"silence_start:\s*(?<time>-?\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SilenceEnd = new(
        @"silence_end:\s*(?<time>-?\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Peak = new(
        @"Peak level dB:\s*(?<peak>-?(?:\d+(?:\.\d+)?|inf))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static string N(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
    private static double Number(JsonElement node, string key)
    {
        if (node.ValueKind != JsonValueKind.Object ||
            !node.TryGetProperty(key, out var element)) return 0;
        return double.TryParse(element.ToString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : 0;
    }
    private static string S(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object &&
        node.TryGetProperty(key, out var value) ? value.ToString() : "";

    internal static string ReportPath(string exportedFile, bool images = false) =>
        (images ? exportedFile : Path.GetFullPath(exportedFile)) + ".qc.json";

    public static async Task<ExportQcReport> AnalyseAsync(string exportedFile,
        ExportQcOptions options, double expectedDuration, int expectedWidth,
        int expectedHeight, double expectedFps, bool expectAudio,
        bool imageSequence, IProgress<string>? progress, CancellationToken token)
    {
        options.Validate();
        if (!double.IsFinite(expectedDuration) || expectedDuration <= 0 ||
            expectedDuration > 24*3600)
            throw new ArgumentException("Invalid expected sequence duration.");
        if (imageSequence)
            return await InspectImageSequenceAsync(exportedFile,expectedDuration,
                expectedWidth,expectedHeight,expectedFps,options,token);
        var path=Path.GetFullPath(exportedFile);
        if(!File.Exists(path)) throw new FileNotFoundException("Export is missing.",path);
        var sourceInfo=new FileInfo(path);
        var length=sourceInfo.Length;
        var modified=sourceInfo.LastWriteTimeUtc;
        if(length==0)throw new InvalidDataException("Export file is empty.");
        progress?.Report("Checking container, stream metadata and duration…");
        string probe;
        try
        {
            probe=await ReadProbeAsync(path,token);
            using var parsed=JsonDocument.Parse(probe);
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex) when (ex is IOException or InvalidDataException or
            JsonException or InvalidOperationException)
        {
            return new ExportQcReport(path,DateTimeOffset.UtcNow,length,"",0,
                expectedDuration,false,false,false,false,
                new[] { new ExportQcIssue(ExportQcSeverity.Error,"Container",
                    "Unreadable or invalid export container: "+ex.Message) });
        }
        using var document=JsonDocument.Parse(probe);
        var root=document.RootElement;
        var format=root.TryGetProperty("format",out var value)?value:default;
        var streams=root.TryGetProperty("streams",out var s) &&
            s.ValueKind==JsonValueKind.Array?s.EnumerateArray().ToArray():
            Array.Empty<JsonElement>();
        var video=streams.FirstOrDefault(x=>S(x,"codec_type")=="video");
        var audio=streams.FirstOrDefault(x=>S(x,"codec_type")=="audio");
        var videoPresent=video.ValueKind==JsonValueKind.Object;
        var audioPresent=audio.ValueKind==JsonValueKind.Object;
        var duration=Number(format,"duration");
        if(duration<=0)duration=Math.Max(Number(video,"duration"),Number(audio,"duration"));
        var issues=new List<ExportQcIssue>();
        if(!videoPresent)
            issues.Add(new(ExportQcSeverity.Error,"Stream","Export contains no video stream."));
        if(expectAudio && !audioPresent)
            issues.Add(new(ExportQcSeverity.Error,"Stream","Expected audio track is missing."));
        if(videoPresent && (Number(video,"width")!=expectedWidth ||
            Number(video,"height")!=expectedHeight))
            issues.Add(new(ExportQcSeverity.Error,"Dimensions",
                $"Video dimensions {S(video,"width")}×{S(video,"height")} " +
                $"don't match requested {expectedWidth}×{expectedHeight}."));
        if(duration<=0)
            issues.Add(new(ExportQcSeverity.Error,"Duration","Output duration isn't readable."));
        else if(Math.Abs(duration-expectedDuration)>options.DurationToleranceSeconds)
            issues.Add(new(ExportQcSeverity.Error,"Duration",
                $"Encoded duration {duration:0.###}s differs from sequence " +
                $"{expectedDuration:0.###}s by more than {options.DurationToleranceSeconds:0.###}s."));
        if(audioPresent && videoPresent)
        {
            var videoStart=Number(video,"start_time");
            var audioStart=Number(audio,"start_time");
            var startOffset=Math.Abs(videoStart-audioStart);
            if(startOffset>options.StartSyncToleranceSeconds)
                issues.Add(new(ExportQcSeverity.Warning,"A/V timing",
                    $"Stream timestamp starts differ by {startOffset:0.###}s " +
                    "(container-timing heuristic; not lip-sync analysis)."));
            var vd=Number(video,"duration");
            var ad=Number(audio,"duration");
            if(vd>0 && ad>0 && Math.Abs(vd-ad)>options.DurationToleranceSeconds)
                issues.Add(new(ExportQcSeverity.Warning,"A/V timing",
                    $"Stream durations differ by {Math.Abs(vd-ad):0.###}s. " +
                    "Verify the audio tail and final frames."));
        }
        var decoded=false;
        if(options.FullDecode && (videoPresent||audioPresent))
        {
            progress?.Report("Decoding the delivered file; detecting black frames, silence and audio peaks…");
            try
            {
                var lines=await ScanAsync(path,videoPresent,audioPresent,options,token);
                decoded=true;
                ReadFindings(lines,issues,options,duration);
            }
            catch(OperationCanceledException){throw;}
            catch(Exception ex) when (ex is InvalidOperationException or IOException)
            {
                issues.Add(new(ExportQcSeverity.Error,"Decode",
                    "Full decode validation failed: "+ex.Message));
            }
        }
        else if(!options.FullDecode)
            issues.Add(new(ExportQcSeverity.Info,"Decode",
                "Full frame/audio decode disabled; container metadata only."));
        progress?.Report("Calculating SHA-256 fingerprint…");
        var hash=await HashAsync(path,token);
        sourceInfo.Refresh();
        if(sourceInfo.Length!=length || sourceInfo.LastWriteTimeUtc!=modified)
            issues.Add(new(ExportQcSeverity.Error,"Integrity",
                "The exported file was modified during QC. Rerun validation."));
        return new ExportQcReport(path,DateTimeOffset.UtcNow,length,hash,duration,
            expectedDuration,videoPresent,audioPresent,decoded,false,issues);
    }

    private static void ReadFindings(IReadOnlyList<string> lines,
        List<ExportQcIssue> issues,ExportQcOptions options,double duration)
    {
        double? silenceStart=null;
        double? maximumPeak=null;
        foreach(var line in lines)
        {
            var black=Black.Match(line);
            if(black.Success && TrySeconds(black.Groups["start"].Value,out var start) &&
               TrySeconds(black.Groups["end"].Value,out var end) && end>start)
                issues.Add(new(ExportQcSeverity.Warning,"Black frames",
                    $"Black picture for {end-start:0.###}s; review whether intentional.",
                    start,end));
            var startMatch=SilenceStart.Match(line);
            if(startMatch.Success && TrySeconds(startMatch.Groups["time"].Value,out var from))
                silenceStart=Math.Max(0,from);
            var endMatch=SilenceEnd.Match(line);
            if(endMatch.Success && silenceStart.HasValue &&
               TrySeconds(endMatch.Groups["time"].Value,out var until))
            {
                if(until>silenceStart.Value)
                    issues.Add(new(ExportQcSeverity.Warning,"Silence",
                        $"Audio below {options.SilenceThresholdDb:0.#} dB for " +
                        $"{until-silenceStart.Value:0.###}s; review whether intentional.",
                        silenceStart.Value,until));
                silenceStart=null;
            }
            var peak=Peak.Match(line);
            if(peak.Success && TrySeconds(peak.Groups["peak"].Value,out var db))
                maximumPeak=Math.Max(maximumPeak ?? double.NegativeInfinity,db);
        }
        if(silenceStart.HasValue && duration-silenceStart.Value>=options.SilenceMinimumSeconds)
            issues.Add(new(ExportQcSeverity.Warning,"Silence",
                "Silence continues through the end of the delivered asset.",
                silenceStart,duration));
        if(maximumPeak.HasValue && maximumPeak.Value>=options.PeakWarningDb)
            issues.Add(new(ExportQcSeverity.Warning,"Audio peaks",
                $"Peak {maximumPeak.Value:0.###} dBFS near full scale. " +
                "Possible clipping; sample peaks alone cannot prove distortion."));
    }

    private static bool TrySeconds(string text,out double seconds) =>
        double.TryParse(text,NumberStyles.Float,CultureInfo.InvariantCulture,
            out seconds) && double.IsFinite(seconds);

    private static async Task<IReadOnlyList<string>> ScanAsync(string path,
        bool video,bool audio,ExportQcOptions options,CancellationToken token,
        bool imageSequence=false,double imageFps=30)
    {
        var args=new List<string>{"-hide_banner","-nostdin","-loglevel","info",
            "-xerror","-err_detect","explode"};
        if(imageSequence)
            args.AddRange(new[]{"-framerate",imageFps.ToString("0.##########",
                CultureInfo.InvariantCulture),"-start_number","1"});
        args.AddRange(new[]{"-i",path});
        if(video)
        {
            args.AddRange(new[]{"-map","0:v:0",
                "-vf",$"blackdetect=d={N(options.BlackMinimumSeconds)}:pix_th=0.10:pic_th=0.98"});
        }
        if(audio)
        {
            args.AddRange(new[]{"-map","0:a:0",
                "-af",$"silencedetect=noise={N(options.SilenceThresholdDb)}dB:d={N(options.SilenceMinimumSeconds)},astats=metadata=0:reset=0"});
        }
        args.AddRange(new[]{"-f","null","-"});
        var info=new ProcessStartInfo
        {
            FileName=FfmpegMediaService.FindTool("ffmpeg"),
            CreateNoWindow=true,UseShellExecute=false,
            RedirectStandardError=true,RedirectStandardOutput=false
        };
        foreach(var a in args) info.ArgumentList.Add(a);
        // Standard error carries the detector output; it is read line by line below.
        await using var child=await ChildProcess.StartScheduledAsync(info,"FFmpeg verification",token,
            GlobalResourceManager.Priority.Normal, cpu: 2, drainErrors:false);
        token = child.ExecutionToken;
        var process=child.Process;
        var lines=new List<string>();
        var tail=new Queue<string>();
        while(await process.StandardError.ReadLineAsync(token) is { } line)
        {
            if(tail.Count==12)tail.Dequeue();
            tail.Enqueue(line.Length>600?line[..600]:line);
            if(lines.Count<10000 &&
               (line.Contains("black_start:",StringComparison.Ordinal) ||
                line.Contains("silence_start:",StringComparison.Ordinal) ||
                line.Contains("silence_end:",StringComparison.Ordinal) ||
                line.Contains("Peak level dB:",StringComparison.Ordinal)))
                lines.Add(line);
        }
        await process.WaitForExitAsync(token);
        token.ThrowIfCancellationRequested();
        if(process.ExitCode!=0)
            throw new InvalidOperationException("FFmpeg reported decode errors: "+
                string.Join(" | ",tail)[..Math.Min(900,string.Join(" | ",tail).Length)]);
        return lines;
    }

    private static async Task<string> ReadProbeAsync(string path,CancellationToken token)
    {
        var psi=new ProcessStartInfo
        {
            FileName=FfmpegMediaService.FindTool("ffprobe"),
            CreateNoWindow=true,UseShellExecute=false,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
        foreach(var a in new[]{"-v","error","-show_entries",
            "format=duration,size,format_name:stream=index,codec_type,codec_name,width,height,start_time,duration",
            "-show_format","-show_streams","-of","json",path})
            psi.ArgumentList.Add(a);
        await using var child=await ChildProcess.StartScheduledAsync(psi,"ffprobe verification",token,
            GlobalResourceManager.Priority.Normal);
        token = child.ExecutionToken;
        var process=child.Process;
        var stdout=process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var result=await stdout;
        var problems=await child.Errors.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if(process.ExitCode!=0 || result.Length>2_000_000)
            throw new InvalidDataException("ffprobe could not read delivery container: "+
                problems[..Math.Min(problems.Length,400)]);
        return result;
    }

    private static async Task<string> HashAsync(string path,CancellationToken token)
    {
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,
            FileShare.Read,128*1024,FileOptions.SequentialScan|FileOptions.Asynchronous);
        using var sha=SHA256.Create();
        var bytes=await sha.ComputeHashAsync(stream,token);
        return Convert.ToHexString(bytes);
    }

    private static async Task<ExportQcReport> InspectImageSequenceAsync(
        string destination,double duration,int width,int height,double fps,
        ExportQcOptions options,CancellationToken token)
    {
        var dir=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!,
            Path.GetFileNameWithoutExtension(destination)+"_frames");
        if(!Directory.Exists(dir))
            throw new DirectoryNotFoundException("Image-sequence folder missing: "+dir);
        var files=Directory.EnumerateFiles(dir,"frame_*.png").OrderBy(x=>x,
            StringComparer.OrdinalIgnoreCase).ToArray();
        var issues=new List<ExportQcIssue>();
        if(files.Length==0)issues.Add(new(ExportQcSeverity.Error,"Sequence",
            "No image frames in delivery folder."));
        var expected=Math.Max(1,(int)Math.Ceiling(duration*fps));
        if(files.Length!=expected)
            issues.Add(new(ExportQcSeverity.Error,"Frame count",
                $"Found {files.Length} PNGs; expected {expected} frames."));
        long bytes=0;
        for(var i=0;i<files.Length;i++)
        {
            token.ThrowIfCancellationRequested();
            var file=new FileInfo(files[i]);
            bytes+=file.Length;
            if(file.Length<24)
                issues.Add(new(ExportQcSeverity.Error,"Frame integrity",
                    "Empty or invalid PNG: "+file.Name));
            var name=Path.GetFileNameWithoutExtension(file.Name);
            if(!int.TryParse(name.AsSpan("frame_".Length),out var frame) ||
               frame!=i+1)
                issues.Add(new(ExportQcSeverity.Error,"Frame gap",
                    $"Missing or out-of-order image frame at index {i+1}."));
            if(issues.Count>100)break;
        }
        if(files.Length>0)
        {
            var probe=await ReadProbeAsync(files[0],token);
            using var json=JsonDocument.Parse(probe);
            var streams=json.RootElement.GetProperty("streams").EnumerateArray().ToArray();
            var video=streams.FirstOrDefault(s=>S(s,"codec_type")=="video");
            if(Number(video,"width")!=width || Number(video,"height")!=height)
                issues.Add(new(ExportQcSeverity.Error,"Dimensions",
                    "PNG dimensions don't match requested output resolution."));
        }
        var decoded=false;
        if(files.Length>0 && options.FullDecode && fps>0)
        {
            try
            {
                var findings=await ScanAsync(Path.Combine(dir,"frame_%06d.png"),
                    true,false,options,token,imageSequence:true,imageFps:fps);
                ReadFindings(findings,issues,options,duration);
                decoded=true;
            }
            catch(OperationCanceledException){throw;}
            catch(Exception ex) when (ex is IOException or InvalidOperationException)
            {
                issues.Add(new(ExportQcSeverity.Error,"Decode",
                    "A PNG frame failed decoding: "+ex.Message));
            }
        }
        issues.Add(new(ExportQcSeverity.Info,"Scope",
            "Image sequence has no embedded audio; silence/clipping/A/V sync checks are not applicable."));
        return new ExportQcReport(dir,DateTimeOffset.UtcNow,bytes,"",
            fps>0?files.Length/(double)fps:0,duration,files.Length>0,false,
            decoded,true,issues);
    }

    public static async Task<string> SaveReportAsync(ExportQcReport report,
        CancellationToken token)
    {
        var path=ReportPath(report.File,report.IsImageSequence);
        var temp=path+".tmp-"+Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temp,
                JsonSerializer.Serialize(report,JsonOptions),token);
            token.ThrowIfCancellationRequested();
            File.Move(temp,path,overwrite:true);
            return path;
        }
        finally
        {
            try { if(File.Exists(temp))File.Delete(temp); }
            catch(IOException){}catch(UnauthorizedAccessException){}
        }
    }
}
