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
    private Edge[] _edges = Array.Empty<Edge>();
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

    private void CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => Reset();
    private void Reset()
    {
        foreach (var clip in _order.Keys) clip.TimelineIndexChanged -= ClipChanged;
        _order.Clear();
        _tracks.Clear();
        _byId.Clear();
        _links.Clear();
        _edges = Array.Empty<Edge>();
        _changed.Clear();
        _built = false;
    }

    private void ClipChanged(TimelineClip clip, bool linkChanged)
    {
        if (linkChanged) { Reset(); return; }
        _changed.Add(clip);
    }

    private void Ensure()
    {
        if (_built && (_liveEditDepth > 0 || _changed.Count <= MaxOverlay)) return;
        Reset();
        var edges = new List<Edge>(_clips.Count * 2);
        var groups = new Dictionary<int, List<Entry>>();
        for (var i = 0; i < _clips.Count; i++)
        {
            var clip = _clips[i];
            if (!_order.TryAdd(clip, i)) continue;
            clip.TimelineIndexChanged += ClipChanged;
            _byId.TryAdd(clip.Id, clip);
            if (!string.IsNullOrEmpty(clip.LinkGroupId) && !string.IsNullOrEmpty(clip.MediaId))
            {
                var key = (clip.LinkGroupId, clip.MediaId);
                if (!_links.TryGetValue(key, out var list)) _links[key] = list = new();
                list.Add(clip);
            }
            if (!groups.TryGetValue(clip.TrackIndex, out var entries))
                groups[clip.TrackIndex] = entries = new();
            var end = clip.Start + clip.Duration;
            if (!double.IsFinite(clip.Start) || !double.IsFinite(end)) continue;
            entries.Add(new Entry(clip, clip.Start, end));
            edges.Add(new Edge(clip.Start, clip));
            edges.Add(new Edge(end, clip));
        }
        foreach (var (track, entries) in groups)
        {
            var sorted = entries.OrderBy(entry => entry.Start).ToArray();
            _tracks[track] = sorted.Length == 0 ? null : new Node(sorted, 0, sorted.Length - 1);
        }
        _edges = edges.OrderBy(edge => edge.Time).ToArray();
        _built = true;
        BuildCount++;
    }

    /// <summary>Defer full index rebuilds through a live multi-clip drag.
    /// Changed clips are queried from the overlay in their current positions;
    /// the immutable snapshot is rebuilt once after the gesture completes.</summary>
    internal void BeginLiveEdits()
    {
        Ensure();
        _liveEditDepth++;
    }

    internal void CommitEdits()
    {
        if (_liveEditDepth > 0) _liveEditDepth--;
        if (_liveEditDepth == 0 && _changed.Count > 0) Reset();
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
            var lo = 0; var hi = _edges.Length;
            while (lo < hi)
            {
                var middle = lo + (hi - lo) / 2;
                if (_edges[middle].Time < first) lo = middle + 1; else hi = middle;
            }
            for (var i = lo; i < _edges.Length && _edges[i].Time <= last; i++)
                if (!_changed.Contains(_edges[i].Clip)) hits.Add(_edges[i].Clip);
            foreach (var clip in _changed)
                if (Math.Abs(clip.Start - position) <= threshold ||
                    Math.Abs(clip.Start + clip.Duration - position) <= threshold) hits.Add(clip);
        }
        Find(proposed);
        if (otherEdge is double edge) Find(edge);
        return hits.OrderBy(clip => _order[clip]).ToArray();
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
