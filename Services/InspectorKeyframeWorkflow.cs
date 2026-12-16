using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Shared frame-exact, transactional operations for the multi-lane dope sheet.
/// No partial moves are committed if a key collides or is outside the clip.
/// </summary>
internal static class InspectorKeyframeWorkflow
{
    internal static IReadOnlyList<ClipKeyframe> Translate(
        TimelineClip clip, IReadOnlyCollection<ClipKeyframe> selected,
        long deltaFrames, double framesPerSecond)
    {
        if (selected.Count == 0 || deltaFrames == 0) return Array.Empty<ClipKeyframe>();
        var fps = Math.Max(1, framesPerSecond);
        var originals = clip.Keyframes.Where(selected.Contains).ToArray();
        if (originals.Length == 0) return Array.Empty<ClipKeyframe>();
        long Frame(double time) => (long)Math.Round(time * fps, MidpointRounding.AwayFromZero);
        var endFrame = (long)Math.Floor(clip.Duration * fps + 1e-6);
        var min = originals.Min(k => Frame(k.Time));
        var max = originals.Max(k => Frame(k.Time));
        var moving = originals.ToHashSet();
        var remaining = clip.Keyframes.Where(k => !moving.Contains(k)).ToArray();
        var earliest = -min;
        var latest = endFrame - max;
        // Preserve ordering relative to unselected keys on EVERY animated
        // property. Large pointer jumps cannot leap over a neighbouring key.
        foreach (var point in originals)
        {
            var frame = Frame(point.Time);
            var before = remaining.Where(k => k.Property == point.Property &&
                    k.Time < point.Time)
                .Select(k => Frame(k.Time)).DefaultIfEmpty(-1).Max();
            var after = remaining.Where(k => k.Property == point.Property &&
                    k.Time > point.Time)
                .Select(k => Frame(k.Time)).DefaultIfEmpty(endFrame + 1).Min();
            earliest = Math.Max(earliest, before + 1 - frame);
            latest = Math.Min(latest, after - 1 - frame);
        }
        if (earliest > latest) return Array.Empty<ClipKeyframe>();
        var offset = Math.Clamp(deltaFrames, earliest, latest);
        if (offset == 0) return Array.Empty<ClipKeyframe>();
        var moved = originals.Select(k => k with
        {
            Time = k.Time + offset / fps
        }).ToArray();
        if (!ClipKeyframeMath.ValidKeys(clip,remaining.Concat(moved).ToArray()) ||
            moved.Any(point => remaining.Any(k =>
            k.Property == point.Property &&
            Math.Abs(k.Time - point.Time) < .5 / fps)))
            return Array.Empty<ClipKeyframe>();

        clip.Keyframes.RemoveAll(moving.Contains);
        clip.Keyframes.AddRange(moved);
        clip.Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
        return moved;
    }

    /// <summary>Change selected values across lanes by a percentage of each
    /// property's own range. This preserves their times and easing exactly,
    /// and commits the whole selection as a single undoable model mutation.</summary>
    internal static IReadOnlyList<ClipKeyframe> AdjustValues(
        TimelineClip clip, IReadOnlyCollection<ClipKeyframe> selected,
        double percentOfRange)
    {
        if (selected.Count == 0 || !double.IsFinite(percentOfRange) ||
            Math.Abs(percentOfRange) < 1e-9)
            return Array.Empty<ClipKeyframe>();
        var originals = clip.Keyframes.Where(selected.Contains).ToArray();
        if (originals.Length == 0) return Array.Empty<ClipKeyframe>();
        var modified = originals.Select(key =>
        {
            var (min, max) = ClipKeyframeMath.Range(key.Property);
            var next = ClipKeyframeMath.ClampValue(key.Property,
                key.Value + (max - min) * percentOfRange / 100);
            return key with { Value = next };
        }).ToArray();
        if (modified.SequenceEqual(originals))
            return Array.Empty<ClipKeyframe>();
        var set = originals.ToHashSet();
        clip.Keyframes.RemoveAll(set.Contains);
        clip.Keyframes.AddRange(modified);
        clip.Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
        return modified;
    }

    internal static IReadOnlyList<ClipKeyframe> SetEasing(
        TimelineClip clip, IReadOnlyCollection<ClipKeyframe> selected, KeyframeEasing easing)
    {
        if (!Enum.IsDefined(easing)) return Array.Empty<ClipKeyframe>();
        var originals = clip.Keyframes.Where(selected.Contains).ToArray();
        if (originals.Length == 0 || originals.All(k => k.Easing == easing))
            return Array.Empty<ClipKeyframe>();
        var replacements = originals.Select(k => k with { Easing = easing }).ToArray();
        clip.Keyframes.RemoveAll(originals.ToHashSet().Contains);
        clip.Keyframes.AddRange(replacements);
        clip.Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
        return replacements;
    }

    internal static int Remove(TimelineClip clip, IReadOnlyCollection<ClipKeyframe> selected)
    {
        var count = clip.Keyframes.RemoveAll(selected.Contains);
        return count;
    }

    internal static bool Compatible(ClipKeyframeProperty source, ClipKeyframeProperty target) =>
        source == target ||
        ((source == ClipKeyframeProperty.PositionX ||
          source == ClipKeyframeProperty.PositionY) &&
         (target == ClipKeyframeProperty.PositionX ||
          target == ClipKeyframeProperty.PositionY));
}

/// <summary>
/// In-memory curve clipboard survives selection changes, but never writes
/// project state until Paste is explicitly invoked. Copying X ↔ Y is safe
/// because both coordinates have matching semantics and ranges encompass
/// one another once the destination values are clamped.
/// </summary>
internal sealed record InspectorCurveClipboard(
    ClipKeyframeProperty Source, IReadOnlyList<ClipKeyframe> Points)
{
    internal static InspectorCurveClipboard? Copy(TimelineClip clip,
        ClipKeyframeProperty property)
    {
        var points = clip.Keyframes.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        return points.Length == 0 ? null :
            new InspectorCurveClipboard(property, Array.AsReadOnly(points));
    }

    // Align the first key to the requested absolute anchor (the caller
    // snaps the primary clip once). Preserve authored relative subframe
    // intervals and the original cubic timing rather than quantizing each
    // control's segment length independently.
    internal ClipKeyframe[]? PlanPaste(TimelineClip clip,ClipKeyframeProperty target,double at,double fps)
    {
        if(Points.Count==0 || !InspectorKeyframeWorkflow.Compatible(Source,target) ||
            !double.IsFinite(at)||!double.IsFinite(fps)||fps<1 || at< -1e-6 ||
            clip.IsAdjustmentLayer!=(target==ClipKeyframeProperty.AdjustmentStrength))return null;
        var first=Points[0].Time;
        var copied=Points.Select(p=>p with
        {
            Property=target,Time=Math.Max(0,at+p.Time-first),
            Value=ClipKeyframeMath.ClampValue(target,p.Value)
        }).ToArray();
        if(copied.Any(k=>k.Time>clip.Duration+1e-6))return null;
        var result=clip.Keyframes.Where(k=>k.Property!=target).Concat(copied)
            .OrderBy(k=>k.Time).ToArray();
        return ClipKeyframeMath.ValidKeys(clip,result)?result:null;
    }
    internal bool CanPaste(TimelineClip clip,ClipKeyframeProperty target,double at,double fps) =>
        PlanPaste(clip,target,at,fps) is not null;

    internal bool Paste(TimelineClip clip,ClipKeyframeProperty target,double at,double fps)
    {
        var keys=PlanPaste(clip,target,at,fps);
        if(keys is null)return false;
        clip.Keyframes.Clear();clip.Keyframes.AddRange(keys);
        return true;
    }
}
