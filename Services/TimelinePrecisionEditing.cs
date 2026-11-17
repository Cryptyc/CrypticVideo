using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Atomic frame-accurate operations shared by the precision dialog.
/// Linked members move as a unit and no locked or incompatible destination
/// track is written. The caller owns the normal timeline undo transaction.</summary>
internal static class TimelinePrecisionEditing
{
    public static bool SetStartFrame(EditorProject project, TimelineClip clip,
        int destinationFrame)
    {
        if (destinationFrame < 0) return false;
        var fps = project.FrameRate;
        if (fps <= 0) return false;
        var current = (int)Math.Round(clip.Start * fps,
            MidpointRounding.AwayFromZero);
        var delta = (long)destinationFrame - current;
        if (delta == 0 || delta < int.MinValue || delta > int.MaxValue)
            return false;
        // Nudge expands linked groups and checks all source track locks.
        return KeyboardWorkflowEditing.Nudge(project,
            new[] { clip.Id }, (int)delta);
    }

    public static bool MoveToTrack(EditorProject project, TimelineClip primary,
        int destinationTrack)
    {
        if (!project.TrackExists(destinationTrack) ||
            project.IsVideoTrack(primary.TrackIndex) !=
            project.IsVideoTrack(destinationTrack)) return false;
        var affected=TimelineEditing.WithLinkedClips(project,
            new[] { primary.Id }).ToArray();
        if(affected.Length==0 ||
           affected.Any(c=>project.LockedTracks[c.TrackIndex])) return false;
        var offset=destinationTrack-primary.TrackIndex;
        if(offset==0)return false;
        var target=new Dictionary<string,int>();
        foreach(var clip in affected)
        {
            var proposed=clip.TrackIndex+offset;
            if(project.IsVideoTrack(clip.TrackIndex) !=
               project.IsVideoTrack(primary.TrackIndex))
            {
                // A linked A/V pair must retain separate video/audio lanes.
                proposed=primary.IsAudio
                    ? project.LinkedVideoTrackForAudio(destinationTrack)
                    : project.LinkedAudioTrackForVideo(destinationTrack);
            }
            if(!project.TrackExists(proposed) ||
               project.IsVideoTrack(proposed)!=project.IsVideoTrack(clip.TrackIndex) ||
               project.LockedTracks[proposed])
                return false;
            target[clip.Id]=proposed;
        }
        // Never overwrite a clip occupying the destination. Multiple
        // overlapping selected clips retain their relative geometry.
        var ids=affected.Select(c=>c.Id).ToHashSet(StringComparer.Ordinal);
        foreach(var clip in affected)
        {
            if(project.Clips.Any(other=>!ids.Contains(other.Id) &&
               other.TrackIndex==target[clip.Id] &&
               clip.Start<other.Start+other.Duration-1e-7 &&
               clip.Start+clip.Duration>other.Start+1e-7))
                return false;
        }
        foreach(var clip in affected)clip.TrackIndex=target[clip.Id];
        return true;
    }

    public static bool ApplyAdvancedFrames(EditorProject project,
        TimelineClip clip, TimelineTool tool, bool leftEdge, int frames,
        out int appliedFrames)
    {
        appliedFrames=0;
        if(frames==0 || tool==TimelineTool.Select)return false;
        var plan=AdvancedTimelineEdit.Create(project,clip,tool,leftEdge);
        if(plan is null)return false;
        var seconds=plan.Apply(frames/(double)project.FrameRate);
        appliedFrames=(int)Math.Round(seconds*project.FrameRate,
            MidpointRounding.AwayFromZero);
        if(appliedFrames==0)return false;
        plan.Complete();
        return true;
    }
}
