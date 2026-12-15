using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Runtime.CompilerServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>UI-thread-only index of the active clip collection. Immutable spatial
/// snapshots plus a small live edit overlay avoid rebuilding during pointer moves.
/// Collection order is retained for overlapping clips and snap tie breaking.</summary>
internal sealed class TimelineClipIndex
{
    private static readonly ConditionalWeakTable<ObservableCollection<TimelineClip>, TimelineClipIndex> Indexes = new();
    internal static TimelineClipIndex For(EditorProject project) =>
        Indexes.GetValue(project.Clips, clips => new TimelineClipIndex(clips));

    private readonly ObservableCollection<TimelineClip> _clips;
    private readonly Dictionary<TimelineClip, int> _order = new();
    private readonly Dictionary<int, Node?> _tracks = new();
    private readonly Dictionary<string, TimelineClip> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<(string, string), List<TimelineClip>> _links = new();
    private readonly HashSet<TimelineClip> _changed = new();
    private readonly Dictionary<int, Edge[]> _edges = new();
    private readonly Dictionary<int, Entry[]> _ends = new();
    private readonly Dictionary<int, HashSet<TimelineClip>> _members = new();
    private readonly Dictionary<TimelineClip, int> _snapshotTrack = new();
    private bool _compactPending;
    private bool _metadataDirty;
    private readonly HashSet<int> _structuralLanes = new();
    internal long TrackBuildCount { get; private set; }
    private bool _built;
    private int _liveEditDepth;
    // Keep index rebuilds deferred while a multi-clip gesture changes many clips.
    // The overlay remains authoritative until the gesture ends.
    internal long BuildCount { get; private set; }
    private const int MaxOverlay = 64;
    private readonly record struct Entry(TimelineClip Clip, double Start, double End);
    private readonly record struct Edge(double Time, TimelineClip Clip);

    private sealed class Node
    {
        internal readonly Entry Entry;
        internal readonly Node? Left, Right;
        internal readonly double MaxEnd;
        internal Node(Entry[] entries, int first, int last)
        {
            var middle = first + (last - first) / 2;
            Entry = entries[middle];
            Left = first < middle ? new Node(entries, first, middle - 1) : null;
            Right = middle < last ? new Node(entries, middle + 1, last) : null;
            MaxEnd = Math.Max(Entry.End, Math.Max(Left?.MaxEnd ?? double.NegativeInfinity,
                Right?.MaxEnd ?? double.NegativeInfinity));
        }
        internal void Query(double first, double last, HashSet<TimelineClip> changed,
            List<TimelineClip> result)
        {
            if (MaxEnd < first) return;
            Left?.Query(first, last, changed, result);
            if (Entry.Start > last) return;
            if (Entry.End >= first && !changed.Contains(Entry.Clip)) result.Add(Entry.Clip);
            Right?.Query(first, last, changed, result);
        }
    }

    private TimelineClipIndex(ObservableCollection<TimelineClip> clips)
    {
        _clips = clips;
        clips.CollectionChanged += CollectionChanged;
    }

    private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_built) _metadataDirty = true;
    }

    // A batch of observable collection mutations updates ordering and identity
    // once on demand. Existing lane snapshots survive inserts, moves and removals.
    private void ReconcileMetadata()
    {
        var remaining = _clips.ToHashSet();
        foreach (var clip in _order.Keys.Where(clip => !remaining.Contains(clip)).ToArray())
        {
            clip.TimelineIndexChanged -= ClipChanged;
            var lane = _snapshotTrack[clip];
            _members[lane].Remove(clip);
            _snapshotTrack.Remove(clip);
            _changed.Remove(clip);
            _structuralLanes.Add(lane);
        }
        _order.Clear();
        _byId.Clear();
        _links.Clear();
        for (var i = 0; i < _clips.Count; i++)
        {
            var clip = _clips[i];
            if (!_order.TryAdd(clip, i)) continue;
            if (!_snapshotTrack.ContainsKey(clip))
            {
                clip.TimelineIndexChanged += ClipChanged;
                AddMember(clip);
                _structuralLanes.Add(clip.TrackIndex);
            }
            AddIdentity(clip);
        }
        _metadataDirty = false;
    }

    private void AddIdentity(TimelineClip clip)
    {
        _byId.TryAdd(clip.Id, clip);
        if (string.IsNullOrEmpty(clip.LinkGroupId) || string.IsNullOrEmpty(clip.MediaId)) return;
        var key = (clip.LinkGroupId, clip.MediaId);
        if (!_links.TryGetValue(key, out var list)) _links[key] = list = new();
        list.Add(clip);
    }
    private void Reset()
    {
        foreach (var clip in _order.Keys) clip.TimelineIndexChanged -= ClipChanged;
        _order.Clear();
        _tracks.Clear();
        _byId.Clear();
        _links.Clear();
        _edges.Clear();
        _ends.Clear();
        _members.Clear();
        _snapshotTrack.Clear();
        _compactPending = false;
        _metadataDirty = false;
        _structuralLanes.Clear();
        _changed.Clear();
        _built = false;
    }

    private void ClipChanged(TimelineClip clip, bool linkChanged)
    {
        if (linkChanged) { _metadataDirty = true; return; }
        _changed.Add(clip);
    }

    private void Ensure()
    {
        if (_built)
        {
            if (_metadataDirty) ReconcileMetadata();
            if (_structuralLanes.Count > 0 ||
                (_liveEditDepth == 0 && (_compactPending || _changed.Count > MaxOverlay)))
                Compact();
            return;
        }
        Reset();
        for (var i = 0; i < _clips.Count; i++)
        {
            var clip = _clips[i];
            if (!_order.TryAdd(clip, i)) continue;
            clip.TimelineIndexChanged += ClipChanged;
            AddIdentity(clip);
            AddMember(clip);
        }
        foreach (var track in _members.Keys) BuildTrack(track);
        _built = true;
        BuildCount++;
    }

    private void AddMember(TimelineClip clip)
    {
        if (!_members.TryGetValue(clip.TrackIndex, out var members))
            _members[clip.TrackIndex] = members = new();
        members.Add(clip);
        _snapshotTrack[clip] = clip.TrackIndex;
    }

    private void BuildTrack(int track)
    {
        var sorted = _members[track]
            .Select(clip => new Entry(clip, clip.Start, clip.Start + clip.Duration))
            .Where(entry => double.IsFinite(entry.Start) && double.IsFinite(entry.End))
            .OrderBy(entry => entry.Start).ToArray();
        _tracks[track] = sorted.Length == 0 ? null : new Node(sorted, 0, sorted.Length - 1);
        var edges = new Edge[sorted.Length * 2];
        for (var i = 0; i < sorted.Length; i++)
        {
            var entry = sorted[i];
            edges[i * 2] = new Edge(entry.Start, entry.Clip);
            edges[i * 2 + 1] = new Edge(entry.End, entry.Clip);
        }
        Array.Sort(edges, (a, b) => a.Time.CompareTo(b.Time));
        _edges[track] = edges;
        _ends[track] = sorted.OrderBy(entry => entry.End).ToArray();
        TrackBuildCount++;
    }

    // Rebuild only lanes touched by a spatial edit, retaining every other
    // interval tree, snap edge array and collection-order lookup.
    private void Compact()
    {
        _compactPending = false;
        if (_changed.Count == 0 && _structuralLanes.Count == 0) return;
        var dirty = new HashSet<int>(_structuralLanes);
        _structuralLanes.Clear();
        foreach (var clip in _changed)
        {
            var oldTrack = _snapshotTrack[clip];
            dirty.Add(oldTrack);
            dirty.Add(clip.TrackIndex);
            if (oldTrack != clip.TrackIndex)
            {
                _members[oldTrack].Remove(clip);
                AddMember(clip);
            }
        }
        foreach (var track in dirty)
        {
            if (_members[track].Count == 0)
            {
                _members.Remove(track);
                _tracks.Remove(track);
                _edges.Remove(track);
                _ends.Remove(track);
            }
            else BuildTrack(track);
        }
        _changed.Clear();
        BuildCount++;
    }

    // Ignore stale snapshot ends during live moves and trims. Only the
    // suffix of changed entries and the small edit overlay are inspected.
    internal double EndTime()
    {
        Ensure();
        var end = 0d;
        foreach (var entries in _ends.Values)
            for (var i = entries.Length - 1; i >= 0; i--)
                if (!_changed.Contains(entries[i].Clip))
                {
                    end = Math.Max(end, entries[i].End);
                    break;
                }
        foreach (var clip in _changed)
        {
            var current = clip.Start + clip.Duration;
            if (double.IsFinite(current)) end = Math.Max(end, current);
        }
        return end;
    }

    /// <summary>Retain immutable lane snapshots throughout a live multi-clip
    /// drag, then compact the touched lanes once after the gesture.</summary>
    internal void BeginLiveEdits()
    {
        Ensure();
        _liveEditDepth++;
    }

    internal void CommitEdits()
    {
        if (_liveEditDepth > 0) _liveEditDepth--;
        if (_liveEditDepth == 0 && _changed.Count > 0) _compactPending = true;
    }

    internal List<TimelineClip> Visible(double first, double last, int? track = null)
    {
        Ensure();
        var result = new List<TimelineClip>();
        if (track is int lane)
        {
            if (_tracks.TryGetValue(lane, out var root)) root?.Query(first, last, _changed, result);
        }
        else
            foreach (var root in _tracks.Values) root?.Query(first, last, _changed, result);
        foreach (var clip in _changed)
            if ((track is null || clip.TrackIndex == track) &&
                clip.Start <= last && clip.Start + clip.Duration >= first) result.Add(clip);
        result.Sort((a, b) => _order[a].CompareTo(_order[b]));
        return result;
    }

    internal TimelineClip? Hit(int track, double time) => Visible(time, time, track).LastOrDefault();
    internal TimelineClip? ById(string id) { Ensure(); return _byId.GetValueOrDefault(id); }

    internal IEnumerable<TimelineClip> NearEdges(double proposed, double? otherEdge, double threshold)
    {
        Ensure();
        var hits = new HashSet<TimelineClip>();
        void Find(double position)
        {
            // Widen only the candidate query for floating-point boundary rounding;
            // SnapDetailed remains the authority for the exact threshold.
            var first = Math.BitDecrement(position - threshold);
            var last = Math.BitIncrement(position + threshold);
            foreach (var edges in _edges.Values)
            {
                var lo = 0; var hi = edges.Length;
                while (lo < hi)
                {
                    var middle = lo + (hi - lo) / 2;
                    if (edges[middle].Time < first) lo = middle + 1; else hi = middle;
                }
                for (var i = lo; i < edges.Length && edges[i].Time <= last; i++)
                    if (!_changed.Contains(edges[i].Clip)) hits.Add(edges[i].Clip);
            }
            foreach (var clip in _changed)
                if (Math.Abs(clip.Start - position) <= threshold ||
                    Math.Abs(clip.Start + clip.Duration - position) <= threshold) hits.Add(clip);
        }
        Find(proposed);
        if (otherEdge is double edge) Find(edge);
        return hits.OrderBy(clip => _order[clip]).ToArray();
    }

    internal IEnumerable<int> LinkedTracks(TimelineClip clip)
    {
        Ensure();
        return _links.TryGetValue((clip.LinkGroupId, clip.MediaId), out var members)
            ? members.Select(member => member.TrackIndex).Distinct().ToArray()
            : Array.Empty<int>();
    }

    internal long SyncOffset(TimelineClip clip, double frameRate)
    {
        Ensure();
        if (clip.TimeRemap.Enabled || !_links.TryGetValue((clip.LinkGroupId, clip.MediaId), out var members))
            return 0;
        TimelineClip? partner = null;
        foreach (var member in members)
        {
            if (ReferenceEquals(member, clip) || member.TimeRemap.Enabled) continue;
            if (partner is not null) return 0;
            partner = member;
        }
        if (partner is null || partner.IsAudio == clip.IsAudio) return 0;
        return (long)Math.Round(((clip.Start - clip.SourceIn) -
            (partner.Start - partner.SourceIn)) * frameRate, MidpointRounding.AwayFromZero);
    }
}
