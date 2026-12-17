using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Source-local ranges for transcript, silence and scene-assisted
/// editing. Analyses never change project data; the user chooses which
/// ranges to keep before creating an independent rough-cut sequence.</summary>
internal sealed record SmartEditRange(double Start, double End, string Label)
{
    public double Duration => End - Start;
}

internal static class SmartEditingService
{
    private static readonly Regex SilenceStart = new(
        @"silence_start:\s*(?<t>-?\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SilenceEnd = new(
        @"silence_end:\s*(?<t>-?\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SceneStamp = new(
        @"pts_time:(?<t>\d+(?:\.\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static double Q(double value, double fps) =>
        Math.Round(value * fps, MidpointRounding.AwayFromZero) / fps;
    private static string N(double value) =>
        value.ToString("0.######", CultureInfo.InvariantCulture);

    internal static IReadOnlyList<SmartEditRange> Transcript(
        IReadOnlyList<CaptionCue> cues, double clipDuration)
    {
        if (!double.IsFinite(clipDuration) || clipDuration <= 0)
            throw new ArgumentException("Invalid clip duration.");
        return cues.Where(c => c.End > c.Start && c.Start < clipDuration)
            .Select(c => new SmartEditRange(Math.Max(0,c.Start),
                Math.Min(clipDuration,c.End),
                c.Text.Replace('\r',' ').Replace('\n',' ')))
            .Where(r => r.Duration > 0)
            .OrderBy(r=>r.Start).Take(5000).ToArray();
    }

    internal sealed record FrameRange(long First, long End, string Label)
    {
        internal long Count => End - First;
    }

    internal static FrameRange[] PlanFrames(IEnumerable<SmartEditRange> selected,
        double duration, double fps, double handles = 0, double joinGap = 0)
    {
        if (!double.IsFinite(fps) || fps < 1 || fps > 240 || !double.IsFinite(duration) ||
            duration <= 0 || duration > 14400 || !double.IsFinite(handles) || handles < 0 ||
            !double.IsFinite(joinGap) || joinGap < 0)
            throw new ArgumentException("Invalid range parameters.");
        const double tolerance = 1e-7;
        long last = (long)Math.Floor(duration * fps + tolerance);
        long gap = (long)Math.Floor(Math.Min(duration, joinGap) * fps + tolerance);
        var ranges = selected.Where(c => double.IsFinite(c.Start) && double.IsFinite(c.End) && c.End > c.Start)
            .Select(c => new FrameRange(
                Math.Clamp((long)Math.Floor(Math.Clamp(c.Start - handles, 0, duration) * fps + tolerance), 0, last),
                Math.Clamp((long)Math.Ceiling(Math.Clamp(c.End + handles, 0, duration) * fps - tolerance), 0, last),
                c.Label))
            .Where(r => r.Count > 0).OrderBy(r => r.First).ToArray();
        var output = new List<FrameRange>();
        foreach (var range in ranges)
        {
            if (output.Count > 0 && range.First <= output[^1].End + gap)
                output[^1] = output[^1] with { End = Math.Max(output[^1].End, range.End) };
            else output.Add(range);
        }
        return output.ToArray();
    }

    internal static IReadOnlyList<SmartEditRange> Merge(IEnumerable<SmartEditRange> selected,
        double duration, double fps, double handles = 0, double joinGap = 0) =>
        PlanFrames(selected, duration, fps, handles, joinGap)
            .Select(r => new SmartEditRange(r.First / fps, r.End / fps, r.Label)).ToArray();

    private static void CheckSource(MediaAsset media, TimelineClip clip, bool audio)
    {
        if (clip.Title is not null || clip.SourceSequenceId is not null ||
            clip.TimeRemap.Enabled || !double.IsFinite(clip.Duration) ||
            clip.Duration <= 0 || clip.Duration > 4*3600 ||
            media.IsStillImage || media.IsMissing ||
            (audio ? !media.HasAudio : !media.HasVideo))
            throw new InvalidOperationException(
                "Select an accessible, ordinary source clip (up to four hours). " +
                "Nested, still-image and speed-remapped clips aren't supported.");
    }

    internal static async Task<IReadOnlyList<SmartEditRange>> DetectSilenceAsync(
        TimelineClip clip, MediaAsset media, double noiseDb,
        double minimumSilence, double padding, double fps,
        CancellationToken token)
    {
        CheckSource(media, clip, true);
        if (noiseDb is < -75 or > -15 || minimumSilence is < .1 or > 5 ||
            padding is < 0 or > 1)
            throw new ArgumentException("Invalid silence detection parameters.");
        var stderr = await RunAnalysisAsync(media.FilePath, clip,
            new[] { "-map", "0:a:0", "-vn", "-af",
                $"asetpts=PTS-STARTPTS,silencedetect=noise={N(noiseDb)}dB:d={N(minimumSilence)}",
                "-f", "null", "-" }, token);
        var silence = new List<(double Start,double End)>();
        double? from = null;
        foreach (var line in stderr.Split('\n'))
        {
            var start = SilenceStart.Match(line);
            if (start.Success && double.TryParse(start.Groups["t"].Value,
                    NumberStyles.Float,CultureInfo.InvariantCulture,out var a))
                from = Math.Clamp(a,0,clip.Duration);
            var end = SilenceEnd.Match(line);
            if (end.Success && from.HasValue &&
                double.TryParse(end.Groups["t"].Value,NumberStyles.Float,
                    CultureInfo.InvariantCulture,out var b))
            {
                if (b > from.Value) silence.Add((from.Value,Math.Min(b,clip.Duration)));
                from = null;
            }
        }
        if (from.HasValue && from.Value < clip.Duration)
            silence.Add((from.Value,clip.Duration));
        var voiced = new List<SmartEditRange>();
        var cursor = 0d;
        foreach (var (start,end) in silence.OrderBy(x=>x.Start))
        {
            if (start > cursor + 1d/fps)
                voiced.Add(new SmartEditRange(cursor,start,"Speech / sound"));
            cursor = Math.Max(cursor,end);
        }
        if (cursor < clip.Duration - 1d/fps)
            voiced.Add(new SmartEditRange(cursor,clip.Duration,"Speech / sound"));
        return Merge(voiced,clip.Duration,fps,padding,joinGap:.05);
    }

    internal static async Task<IReadOnlyList<SmartEditRange>> DetectScenesAsync(
        TimelineClip clip, MediaAsset media, double threshold, double fps,
        CancellationToken token)
    {
        CheckSource(media, clip, false);
        if (!double.IsFinite(threshold) || threshold is < .1 or > .9)
            throw new ArgumentException("Scene threshold must be 0.10–0.90.");
        var output = await RunAnalysisAsync(media.FilePath, clip,
            new[] { "-map", "0:v:0", "-an", "-vf",
                $"setpts=PTS-STARTPTS,select='gt(scene,{N(threshold)})',showinfo",
                "-f", "null", "-" }, token);
        var cuts = new SortedSet<double> { 0,clip.Duration };
        foreach (var line in output.Split('\n'))
        {
            if (!line.Contains("showinfo",StringComparison.OrdinalIgnoreCase)) continue;
            var hit=SceneStamp.Match(line);
            if (hit.Success && double.TryParse(hit.Groups["t"].Value,
                    NumberStyles.Float,CultureInfo.InvariantCulture,out var value))
            {
                // Some FFmpeg versions report source timestamps even after
                // -ss; only accept values within the analyzed duration.
                if (value > 1d/fps && value < clip.Duration - 1d/fps)
                    cuts.Add(Q(value,fps));
            }
        }
        var boundaries=cuts.ToArray();
        var scenes=new List<SmartEditRange>();
        for(var i=0;i<boundaries.Length-1;i++)
        {
            var from=boundaries[i];
            var end=boundaries[i+1];
            if(end-from >= 1d/fps)
                scenes.Add(new SmartEditRange(from,end,$"Scene {scenes.Count+1:00}"));
            if(scenes.Count>1000) throw new InvalidOperationException("Too many scenes. Select a shorter clip.");
        }
        return scenes;
    }

    private static async Task<string> RunAnalysisAsync(string path,TimelineClip clip,
        IEnumerable<string> filters,CancellationToken token)
    {
        var info=new ProcessStartInfo
        {
            FileName=FfmpegMediaService.FindTool("ffmpeg"),
            CreateNoWindow=true,UseShellExecute=false,
            RedirectStandardError=true,RedirectStandardOutput=false
        };
        foreach(var arg in new[]{"-hide_banner","-loglevel","info","-nostdin",
            "-ss",N(clip.SourceIn),"-t",N(clip.Duration),"-i",path})
            info.ArgumentList.Add(arg);
        foreach(var arg in filters)info.ArgumentList.Add(arg);
        // Standard error carries the analysis output; it is read line by line below.
        await using var child=await ChildProcess.StartScheduledAsync(info,"FFmpeg analysis",token,
            GlobalResourceManager.Priority.Normal, cpu: 2, drainErrors:false);
        token = child.ExecutionToken;
        var process=child.Process;
        // Stream diagnostics; never buffer unbounded logs when a long
        // recording has thousands of scene cuts.
        var sb=new StringBuilder();
        while(await process.StandardError.ReadLineAsync(token) is { } line)
        {
            if ((line.Contains("silence_",StringComparison.Ordinal) ||
                 line.Contains("showinfo",StringComparison.OrdinalIgnoreCase) &&
                 line.Contains("pts_time:",StringComparison.Ordinal)))
            {
                if (sb.Length + line.Length > 2_000_000)
                    throw new InvalidOperationException("Analysis exceeds the diagnostic limit. Select a shorter clip.");
                sb.AppendLine(line);
            }
        }
        await process.WaitForExitAsync(token);
        token.ThrowIfCancellationRequested();
        if(process.ExitCode!=0)
            throw new InvalidOperationException(
                "FFmpeg analysis failed. Check that the selected source can be decoded.");
        return sb.ToString();
    }

    /// <summary>Create an independent rough-cut sequence from selected
    /// ranges. CopyTrimmed re-bases source-time curves, effects and keyframes.
    /// Original sequence/clips are untouched, including linked A/V pairs.</summary>
    internal static EditorSequence Assemble(EditorProject project, string originalSequenceId,
        string primaryClipId,IReadOnlyList<SmartEditRange> ranges,string name)
    {
        var source=project.Sequences.FirstOrDefault(s=>s.Id==originalSequenceId) ??
            throw new InvalidOperationException("Source sequence changed.");
        var selected=source.Clips.FirstOrDefault(c=>c.Id==primaryClipId) ??
            throw new InvalidOperationException("Source clip no longer exists.");
        var fps=source.Settings.FrameRate.Value;
        return AssembleFrames(project, originalSequenceId, primaryClipId,
            PlanFrames(ranges, selected.Duration, fps), name);
    }

    internal static EditorSequence AssembleFrames(EditorProject project, string originalSequenceId,
        string primaryClipId, IReadOnlyList<FrameRange> merged, string name)
    {
        var source = project.Sequences.Single(s => s.Id == originalSequenceId);
        var selected = source.Clips.Single(c => c.Id == primaryClipId);
        var fps = source.Settings.FrameRate.Value;
        var peers = AssistedSourceGuard.Validate(project, source, selected);
        long last = (long)Math.Floor(selected.Duration * fps + 1e-7);
        if (merged.Count is < 1 or > 500 || merged.Any(r => r.First < 0 || r.End > last || r.Count <= 0) ||
            merged.Zip(merged.Skip(1)).Any(p => p.First.End > p.Second.First))
            throw new ArgumentException("Invalid final frame ranges.");
        // Construct each clip before modifying project state, so a failed
        // source trim cannot leave a half-created sequence behind.
        var prepared=new List<TimelineClip>();
        long position=0;
        foreach(var range in merged)
        {
            var link=!string.IsNullOrEmpty(selected.LinkGroupId)
                ? Guid.NewGuid().ToString("N"):"";
            foreach(var peer in peers)
            {
                double from = range.First / fps, to = range.End / fps, length = range.Count / fps;
                var clone=peer.CopyTrimmed(position / fps,length,from);
                clone.KeepKeyframesInRange(from,to);
                clone.ClampTransitionsToDuration(length);
                // Preserve a fade only when the source boundary is retained.
                if(range.First>0)
                {
                    clone.VideoFadeIn=0;
                    clone.AudioFadeIn=0;
                }
                if(to<peer.Duration-1e-7)
                {
                    clone.VideoFadeOut=0;
                    clone.AudioFadeOut=0;
                }
                clone.LinkGroupId=link;
                prepared.Add(clone);
            }
            position+=range.Count;
        }
        var result=new EditorSequence { Name=name, Settings=source.Settings };
        // New sequences have default lanes; copy source lane names/settings
        // so overlay/audio track indices remain valid.
        result.Tracks=source.Tracks.ToList();
        result.LockedTracks=new bool[result.Tracks.Count];
        result.AudioTracks=source.AudioTracks.ToArray();
        result.MasterAudio=source.MasterAudio;
        result.ZoomPixelsPerSecond=source.ZoomPixelsPerSecond;
        foreach(var clip in prepared)result.Clips.Add(clip);
        result.Markers.Add(new TimelineMarker(Guid.NewGuid().ToString("N"),0,
            "AI-assisted rough cut • review cuts before export"));
        return AssistedMontageService.Publish(project,result);
    }
}
