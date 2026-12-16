using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Propagate volume-key deltas at the same sequence time. Plan every
/// companion before writing any; a locked/out-of-bounds/colliding target
/// rejects the whole operation. Non-volume lanes are never touched.</summary>
internal static class LinkedAnimationEditing
{
    internal static TimelineClip[] Targets(EditorProject project, TimelineClip clip) =>
        string.IsNullOrEmpty(clip.LinkGroupId) ? new[] { clip } :
            TimelineEditing.WithLinkedClips(project,new[] {clip.Id}).ToArray();

    internal static bool TryMirror(EditorProject project, TimelineClip clip, IReadOnlyList<ClipKeyframe> previous)
    {
        var old = previous.Where(k => k.Property == ClipKeyframeProperty.VolumeDb).ToArray();
        var current = clip.Keyframes.Where(k => k.Property == ClipKeyframeProperty.VolumeDb).ToArray();
        var removed = old.Except(current).ToArray();
        var added = current.Except(old).ToArray();
        if (project.LockedTracks[clip.TrackIndex] || !ClipKeyframeMath.ValidKeys(clip,clip.Keyframes)) return false;
        if (removed.Length == 0 && added.Length == 0) return true;
        var plans = new List<(TimelineClip Clip, List<ClipKeyframe> Keys)>();
        foreach (var target in Targets(project,clip).Where(c => c.Id != clip.Id))
        {
            if (project.LockedTracks[target.TrackIndex]) return false;
            var keys = target.Keyframes.ToList();
            double Map(double t) => t + clip.Start - target.Start;
            bool SameTime(ClipKeyframe key,double time) =>
                key.Property == ClipKeyframeProperty.VolumeDb && Math.Abs(key.Time-time) <= 1e-6;
            foreach (var key in removed)
            {
                var time = Map(key.Time);
                if (time < -1e-6 || time > target.Duration+1e-6) return false;
                // A linked lane may have no corresponding old key (legacy
                // independently edited clips). Never delete an adjacent key.
                keys.RemoveAll(k => SameTime(k,time));
            }
            foreach (var key in added)
            {
                var time = Map(key.Time);
                if (time < -1e-6 || time > target.Duration+1e-6) return false;
                time = Math.Clamp(time,0,target.Duration);
                if (keys.Any(k => k.Property==key.Property &&
                    ClipKeyframeMath.TimeSlot(k.Time)==ClipKeyframeMath.TimeSlot(time))) return false;
                keys.Add(key with {Time=time});
            }
            if (!ClipKeyframeMath.ValidKeys(target,keys)) return false;
            plans.Add((target,keys));
        }
        foreach (var plan in plans)
        {
            plan.Clip.Keyframes.Clear();
            plan.Clip.Keyframes.AddRange(plan.Keys.OrderBy(k=>k.Time));
        }
        return true;
    }

    // A volume-slider edit is an explicit value command, not a structural
    // key delta. Update existing matching keys on every companion even if
    // only the audio or video side was previously animated.
    internal static bool SetVolume(EditorProject project,TimelineClip source,double time,double value)
    {
        var targets=Targets(project,source);
        var anchor=source.Start+time;
        var plans=new List<(TimelineClip Clip,ClipKeyframe[] Keys)>();
        foreach(var clip in targets)
        {
            var local=anchor-clip.Start;
            if(project.LockedTracks[clip.TrackIndex] || local< -1e-6 || local>clip.Duration+1e-6)return false;
            local=Math.Clamp(local,0,clip.Duration);
            var keys=clip.Keyframes.ToList();
            var existing=keys.FirstOrDefault(k=>k.Property==ClipKeyframeProperty.VolumeDb &&
                ClipKeyframeMath.TimeSlot(k.Time)==ClipKeyframeMath.TimeSlot(local));
            if(existing is not null)keys.Remove(existing);
            keys.Add(existing is null?new ClipKeyframe(ClipKeyframeProperty.VolumeDb,local,value):existing with {Value=value});
            if(!ClipKeyframeMath.ValidKeys(clip,keys))return false;
            plans.Add((clip,keys.OrderBy(k=>k.Time).ToArray()));
        }
        foreach(var plan in plans){plan.Clip.Keyframes.Clear();plan.Clip.Keyframes.AddRange(plan.Keys);}
        return true;
    }
}
