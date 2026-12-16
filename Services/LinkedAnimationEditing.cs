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
            double Map(double t) => t + (clip.Start - target.Start);
            long Slot(ClipKeyframe k)=>ClipKeyframeMath.TimeSlot(Math.Clamp(Map(k.Time),0,target.Duration));
            bool Overlaps(ClipKeyframe k)=>Map(k.Time)>=-1e-6&&Map(k.Time)<=target.Duration+1e-6;
            // Distinct primary slots can alias when shifted by a fractional
            // microsecond. Never delete or replace an ambiguous companion.
            var touched=removed.Concat(added).Where(Overlaps).Select(Slot).ToHashSet();
            if(old.Where(Overlaps).GroupBy(Slot).Any(g=>g.Count()>1&&touched.Contains(g.Key)) ||
                current.Where(Overlaps).GroupBy(Slot).Any(g=>g.Count()>1&&touched.Contains(g.Key)))return false;
            bool SameTime(ClipKeyframe key,double time) =>
                ClipKeyframeMath.SameKey(key,ClipKeyframeProperty.VolumeDb,Math.Clamp(time,0,target.Duration));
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

    // A value edit or evaluated insertion is a semantic operation, not
    // a record delta. Build each clip's plan using its own trimmed curve.
    internal static bool EditKey(EditorProject project,TimelineClip source,
        ClipKeyframeProperty property,double time,double? value=null)
    {
        if(!double.IsFinite(time)||time<0||time>source.Duration)return false;
        var targets=property==ClipKeyframeProperty.VolumeDb?Targets(project,source):new[]{source};
        var plans=new List<(TimelineClip Clip,ClipKeyframe[] Keys)>();
        foreach(var clip in targets)
        {
            var local=ReferenceEquals(clip,source)?time:source.Start+time-clip.Start;
            if(project.LockedTracks[clip.TrackIndex] || local< -1e-6 || local>clip.Duration+1e-6)return false;
            var plan=ClipKeyframeMath.PlanKeyEdit(clip,property,Math.Clamp(local,0,clip.Duration),value);
            if(plan is null)return false;
            plans.Add((clip,plan));
        }
        foreach(var plan in plans)ClipKeyframeMath.ApplyKeyPlan(plan.Clip,plan.Keys);
        return true;
    }

    internal static bool SetVolume(EditorProject project,TimelineClip source,double time,double value) =>
        EditKey(project,source,ClipKeyframeProperty.VolumeDb,time,value);
}
