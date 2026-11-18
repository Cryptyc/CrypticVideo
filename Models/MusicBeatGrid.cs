using CrypticVideo.Services;

namespace CrypticVideo.Models;

/// <summary>
/// One detected pulse at a time relative to the analysed music clip's start.
/// Downbeats are estimated in a four-beat meter, not guaranteed musical bars.
/// </summary>
public sealed record MusicBeat(double Offset, bool Downbeat, double Accent = 0);

/// <summary>Estimated tempo segment change; local to the analysed clip.</summary>
public sealed record MusicTempoChange(double Offset, double Bpm, double Confidence);

/// <summary>
/// Immutable sequence-owned analysis. A clip's timeline Start may move without
/// invalidating its grid; changes to its source trim or duration invalidate
/// the grid so stale beat placements cannot silently drive editing.
/// </summary>
public sealed record MusicBeatGrid(
    string SourceClipId, string MediaId, double SourceIn, double SourceDuration,
    IReadOnlyList<MusicBeat> Beats, IReadOnlyList<MusicTempoChange> TempoChanges)
{
    public const int MaxBeats = 8000;
    public const int MaxTempoChanges = 200;

    public static bool IsValid(MusicBeatGrid? grid)
    {
        if (grid is null || string.IsNullOrWhiteSpace(grid.SourceClipId) ||
            grid.SourceClipId.Length > 128 ||
            string.IsNullOrWhiteSpace(grid.MediaId) || grid.MediaId.Length > 128 ||
            !double.IsFinite(grid.SourceIn) || grid.SourceIn < 0 ||
            !double.IsFinite(grid.SourceDuration) ||
            grid.SourceDuration is <= 0 or > 24 * 3600 ||
            grid.Beats is null || grid.Beats.Count is < 2 or > MaxBeats ||
            grid.TempoChanges is null ||
            grid.TempoChanges.Count is < 1 or > MaxTempoChanges)
            return false;
        double prior = -1;
        foreach (var beat in grid.Beats)
        {
            if (beat is null || !double.IsFinite(beat.Offset) ||
                beat.Offset <= prior || beat.Offset < 0 ||
                beat.Offset >= grid.SourceDuration ||
                !double.IsFinite(beat.Accent) || beat.Accent is < 0 or > 1)
                return false;
            prior = beat.Offset;
        }
        prior = -1;
        foreach (var change in grid.TempoChanges)
        {
            if (change is null || !double.IsFinite(change.Offset) ||
                change.Offset <= prior || change.Offset < 0 ||
                change.Offset >= grid.SourceDuration ||
                !double.IsFinite(change.Bpm) || change.Bpm is < 40 or > 220 ||
                !double.IsFinite(change.Confidence) ||
                change.Confidence is < 0 or > 1)
                return false;
            prior = change.Offset;
        }
        return true;
    }
}

/// <summary>Maps saved local pulses into sequence time at edit/render time.</summary>
internal static class MusicBeatGridTools
{
    public static (MusicBeatGrid Grid, TimelineClip Clip)? Active(EditorProject project)
    {
        var grid = project.ActiveSequence.BeatGrid;
        if (!MusicBeatGrid.IsValid(grid)) return null;
        var clip = project.Clips.FirstOrDefault(c => c.Id == grid!.SourceClipId);
        if (clip is not { IsAudio: true } ||
            clip.MediaId != grid!.MediaId || clip.TimeRemap.Enabled ||
            Math.Abs(clip.SourceIn - grid.SourceIn) > .0001 ||
            Math.Abs(clip.Duration - grid.SourceDuration) > .0001 ||
            project.Media.FirstOrDefault(m => m.Id == clip.MediaId) is not
                { HasAudio: true, IsMissing: false })
            return null;
        return (grid, clip);
    }

    public static IEnumerable<(double Time, MusicBeat Beat)> Beats(EditorProject project)
    {
        var active = Active(project);
        if (active is not { } gridAndClip) yield break;
        foreach (var beat in gridAndClip.Grid.Beats)
        {
            var time = TimelineEditing.Quantize(project,
                gridAndClip.Clip.Start + beat.Offset);
            if (time >= 0 && time <= 24 * 3600)
                yield return (time, beat);
        }
    }

    public static IEnumerable<(double Time, MusicTempoChange Tempo)> Tempos(
        EditorProject project)
    {
        var active = Active(project);
        if (active is not { } gridAndClip) yield break;
        foreach (var tempo in gridAndClip.Grid.TempoChanges)
            yield return (TimelineEditing.Quantize(project,
                gridAndClip.Clip.Start + tempo.Offset), tempo);
    }
}
