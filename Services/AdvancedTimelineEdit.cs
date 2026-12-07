using CrypticVideo.Models;

namespace CrypticVideo.Services;

public enum TimelineTool { Select, Ripple, Roll, Slip, Slide }

/// <summary>
/// Transactional edit plan for advanced timeline gestures. Baselines are
/// captured once on mouse-down: repeated drag samples are never accumulated,
/// so returning the pointer to its origin restores the original geometry.
/// An edit that would partially modify a linked group or a locked track is
/// rejected before the first mutation.
/// </summary>
internal sealed class AdvancedTimelineEdit
{
    private const double Epsilon = 1e-6;
    private sealed record Baseline(TimelineClip Clip, double Start,
        double Duration, double SourceIn);
    private sealed record Pair(Baseline Left, Baseline Right);

    private readonly EditorProject _project;
    private readonly TimelineTool _tool;
    private readonly bool _leftEdge;
    private readonly List<Baseline> _targets;
    private readonly List<Baseline> _followers;
    private readonly List<Pair> _pairs;
    private readonly Dictionary<string, Baseline> _all;
    private readonly TimelineMarker[] _originalMarkers;
    private readonly double _minimum;
    private readonly double _maximum;
    private double _applied;

    private AdvancedTimelineEdit(EditorProject project, TimelineTool tool,
        bool leftEdge, List<Baseline> targets, List<Baseline> followers,
        List<Pair> pairs, Dictionary<string, Baseline> all,
        double min, double max)
    {
        _project = project;
        _tool = tool;
        _leftEdge = leftEdge;
        _targets = targets;
        _followers = followers;
        _pairs = pairs;
        _all = all;
        _minimum = Math.Ceiling(min * project.FrameRate - Epsilon) / project.FrameRate;
        _maximum = Math.Floor(max * project.FrameRate + Epsilon) / project.FrameRate;
        _originalMarkers = project.Markers.ToArray();
    }

    public bool HasChanges => Math.Abs(_applied) > Epsilon;
    public IEnumerable<string> AffectedClipIds => _all.Keys;

    public static AdvancedTimelineEdit? Create(EditorProject project,
        TimelineClip active, TimelineTool tool, bool leftEdge)
    {
        if (tool == TimelineTool.Select) return null;
        var frame = TimelineEditing.Frame(project);
        var epsilon = frame * .25;
        var group = TimelineEditing.WithLinkedClips(project, new[] { active.Id });
        if (group.Count == 0 || group.Any(c => project.LockedTracks[c.TrackIndex]))
            return null;
        // Linked pairs have identical edit boundaries. Editing either half
        // must preserve both halves of the pair.
        if (group.Any(c => Math.Abs(c.Start - active.Start) > epsilon ||
            Math.Abs(c.Duration - active.Duration) > epsilon))
            return null;
        var all = new Dictionary<string, Baseline>(StringComparer.Ordinal);
        Baseline Add(TimelineClip c)
        {
            if (!all.TryGetValue(c.Id, out var baseline))
                all[c.Id] = baseline = new Baseline(c, c.Start, c.Duration, c.SourceIn);
            return baseline;
        }
        var targets = group.Select(Add).ToList();
        var followers = new List<Baseline>();
        var pairs = new List<Pair>();
        double min = double.NegativeInfinity;
        double max = double.PositiveInfinity;
        void Lower(double v) => min = Math.Max(min, v);
        void Upper(double v) => max = Math.Min(max, v);

        double ExtendRight(Baseline c)
        {
            if (!string.IsNullOrEmpty(c.Clip.SourceSequenceId))
            {
                var source = project.Sequences.FirstOrDefault(s =>
                    s.Id == c.Clip.SourceSequenceId);
                return source is null ? 0 :
                    Math.Max(0, source.DurationSeconds - c.SourceIn - c.Duration);
            }
            var asset = project.Media.FirstOrDefault(m => m.Id == c.Clip.MediaId);
            return asset is null || asset.IsStillImage
                ? 24 * 3600
                : Math.Max(0, asset.DurationSeconds - c.SourceIn - c.Duration);
        }

        TimelineClip? Adjacent(TimelineClip c, bool before)
        {
            var edge = before ? c.Start : c.Start + c.Duration;
            var matches = project.Clips.Where(other => other.Id != c.Id &&
                other.TrackIndex == c.TrackIndex &&
                Math.Abs((before ? other.Start + other.Duration : other.Start) -
                    edge) <= epsilon).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        if (tool == TimelineTool.Slip)
        {
            foreach (var target in targets)
            {
                var asset = project.Media.FirstOrDefault(m =>
                    m.Id == target.Clip.MediaId);
                if (asset is null || asset.IsStillImage ||
                    target.Clip.Title is not null) return null;
                Lower(-target.SourceIn);
                Upper(ExtendRight(target));
            }
        }
        else if (tool == TimelineTool.Ripple)
        {
            var end = active.Start + active.Duration;
            foreach (var clip in project.Clips.Where(c => !all.ContainsKey(c.Id) &&
                c.Start >= end - epsilon &&
                (group.Any(g => g.TrackIndex == c.TrackIndex) || project.Tracks[c.TrackIndex].SyncLocked)))
                followers.Add(Add(clip));
            foreach (var target in targets)
            {
                if (leftEdge)
                {
                    Lower(-target.SourceIn);
                    Upper(target.Duration - frame);
                }
                else
                {
                    Lower(frame - target.Duration);
                    Upper(ExtendRight(target));
                }
            }
            foreach (var follower in followers)
            {
                if (leftEdge) Upper(follower.Start);
                else Lower(-follower.Start);
            }
        }
        else
        {
            foreach (var target in targets)
            {
                if (tool == TimelineTool.Roll)
                {
                    var other = Adjacent(target.Clip, before: leftEdge);
                    if (other is null) return null;
                    var neighbor = Add(other);
                    var pair = leftEdge ? new Pair(neighbor, target) :
                        new Pair(target, neighbor);
                    pairs.Add(pair);
                    Lower(frame - pair.Left.Duration);
                    Lower(-pair.Right.SourceIn);
                    Upper(ExtendRight(pair.Left));
                    Upper(pair.Right.Duration - frame);
                }
                else if (tool == TimelineTool.Slide)
                {
                    var previous = Adjacent(target.Clip, before: true);
                    var next = Adjacent(target.Clip, before: false);
                    if (previous is null || next is null) return null;
                    var prev = Add(previous);
                    var right = Add(next);
                    pairs.Add(new Pair(prev, right));
                    Lower(frame - prev.Duration);
                    Lower(-right.SourceIn);
                    Lower(-target.Start);
                    Upper(ExtendRight(prev));
                    Upper(right.Duration - frame);
                }
            }
        }

        // Reject changes that would silently detach linked partners or touch
        // a locked track, including downstream ripple followers and neighbors.
        if (all.Values.Any(b => project.LockedTracks[b.Clip.TrackIndex]))
            return null;
        if (TimelineEditing.WithLinkedClips(project, all.Keys).Any(c => !all.ContainsKey(c.Id)))
            return null;
        // A linked group must receive the same geometry/source operation,
        // not merely appear in the affected set.
        var roles = new Dictionary<string, (int Start, int Duration, int Source)>(StringComparer.Ordinal);
        bool Role(Baseline b, int start, int duration, int source)
        {
            if (roles.ContainsKey(b.Clip.Id)) return false;
            roles[b.Clip.Id] = (start, duration, source);
            return true;
        }
        foreach (var target in targets)
        {
            if (tool == TimelineTool.Roll) continue;
            var roleOk = tool switch
            {
                TimelineTool.Ripple => leftEdge ? Role(target, 0, -1, 1) : Role(target, 0, 1, 0),
                TimelineTool.Slip => Role(target, 0, 0, 1),
                TimelineTool.Slide => Role(target, 1, 0, 0),
                _ => false
            };
            if (!roleOk) return null;
        }
        foreach (var follower in followers)
            if (!Role(follower, leftEdge ? -1 : 1, 0, 0)) return null;
        foreach (var pair in pairs)
            if (!Role(pair.Left, 0, 1, 0) || !Role(pair.Right, 1, -1, 1)) return null;
        // Moving a clip without changing its source anchor or length is safe
        // even when its time-remap curve is active.
        if (all.Values.Any(b => b.Clip.TimeRemap.Enabled &&
            (roles[b.Clip.Id].Duration != 0 || roles[b.Clip.Id].Source != 0)))
            return null;
        foreach (var linked in all.Values.Where(b => !string.IsNullOrEmpty(b.Clip.LinkGroupId))
            .GroupBy(b => b.Clip.LinkGroupId, StringComparer.Ordinal))
            if (linked.Select(b => roles[b.Clip.Id]).Distinct().Count() != 1) return null;

        // Restrict ripple deltas so moving/extended clips cannot overlap
        // stationary clips across the ripple boundary. Existing overlap is
        // allowed, but its ordered edge penetration must not increase.
        if (tool == TimelineTool.Ripple)
        {
            var lanes = all.Values.Select(b => b.Clip.TrackIndex).ToHashSet();
            foreach (var lane in project.Clips.Where(c => lanes.Contains(c.TrackIndex))
                .GroupBy(c => c.TrackIndex))
            {
                // A ripple edge's motion coefficient is -1, 0 or +1.
                // For each coefficient only the latest prior end supplies the
                // tightest constraint, so no quadratic pair scan is required.
                var priorEnd = new[] { double.NegativeInfinity,
                    double.NegativeInfinity, double.NegativeInfinity };
                foreach (var b in lane.OrderBy(c => c.Start).ThenBy(c => c.Id, StringComparer.Ordinal))
                {
                    var br = roles.GetValueOrDefault(b.Id);
                    for (var motion = -1; motion <= 1; motion++)
                    {
                        var coefficient = motion - br.Start;
                        var end = priorEnd[motion + 1];
                        if (coefficient == 0 || double.IsNegativeInfinity(end)) continue;
                        var gap = Math.Max(0, b.Start - end);
                        if (coefficient > 0) Upper(gap / coefficient);
                        else Lower(gap / coefficient);
                    }
                    var index = br.Start + br.Duration + 1;
                    priorEnd[index] = Math.Max(priorEnd[index], b.Start + b.Duration);
                }
            }
        }
        if (min > max || min > 0 || max < 0)
            return null;
        var plan = new AdvancedTimelineEdit(project, tool, leftEdge, targets,
            followers, pairs, all, min, max);
        return plan._minimum <= plan._maximum ? plan : null;
    }

    public double Apply(double seconds)
    {
        var delta = Math.Clamp(
            Math.Round(seconds * _project.FrameRate, MidpointRounding.AwayFromZero) /
                _project.FrameRate, _minimum, _maximum);
        foreach (var baseLine in _all.Values)
        {
            baseLine.Clip.Start = baseLine.Start;
            baseLine.Clip.Duration = baseLine.Duration;
            baseLine.Clip.SourceIn = baseLine.SourceIn;
        }
        if (_tool == TimelineTool.Slip)
        {
            foreach (var c in _targets) c.Clip.SourceIn = c.SourceIn + delta;
        }
        else if (_tool == TimelineTool.Ripple)
        {
            foreach (var c in _targets)
            {
                if (_leftEdge)
                {
                    c.Clip.SourceIn = c.SourceIn + delta;
                    c.Clip.Duration = c.Duration - delta;
                }
                else c.Clip.Duration = c.Duration + delta;
            }
            var shift = _leftEdge ? -delta : delta;
            foreach (var c in _followers) c.Clip.Start = c.Start + shift;
            _project.Markers.Clear();
            _project.Markers.AddRange(_originalMarkers.Select(marker =>
                marker.Time >= _targets[0].Start + _targets[0].Duration - Epsilon
                    ? marker with { Time = marker.Time + shift } : marker));
        }
        else if (_tool == TimelineTool.Roll)
        {
            foreach (var (left, right) in _pairs)
            {
                left.Clip.Duration = left.Duration + delta;
                right.Clip.Start = right.Start + delta;
                right.Clip.Duration = right.Duration - delta;
                right.Clip.SourceIn = right.SourceIn + delta;
            }
        }
        else if (_tool == TimelineTool.Slide)
        {
            foreach (var c in _targets) c.Clip.Start = c.Start + delta;
            foreach (var (previous, next) in _pairs)
            {
                previous.Clip.Duration = previous.Duration + delta;
                next.Clip.Start = next.Start + delta;
                next.Clip.Duration = next.Duration - delta;
                next.Clip.SourceIn = next.SourceIn + delta;
            }
        }
        _applied = delta;
        return delta;
    }

    public void Complete()
    {
        if (!HasChanges || _tool == TimelineTool.Slip) return;
        foreach (var c in _all.Values)
        {
            if (Math.Abs(c.Clip.Duration - c.Duration) < Epsilon &&
                Math.Abs(c.Clip.SourceIn - c.SourceIn) < Epsilon) continue;
            var offset = c.Clip.SourceIn - c.SourceIn;
            // Rebase only once after release so drag-preview doesn't destroy
            // the original curve/keyframe data during subsequent pointer moves.
            c.Clip.KeepKeyframesInRange(offset, offset + c.Clip.Duration);
            c.Clip.KeepCaptionWordsInRange(offset, offset + c.Clip.Duration);
            c.Clip.ClampTransitionsToDuration(c.Clip.Duration);
        }
    }
}
