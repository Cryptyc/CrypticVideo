using System.Collections.ObjectModel;

namespace CrypticVideo.Models;

public sealed class MediaAsset
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; init; } = "";
    public string Name => Path.GetFileName(FilePath);
    public string Kind => Path.GetExtension(FilePath).ToUpperInvariant().TrimStart('.');
    public bool IsMissing => !File.Exists(FilePath);
    public double DurationSeconds { get; init; }
    public bool HasVideo { get; init; }
    public bool HasAudio { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FramesPerSecond { get; init; }
    public override string ToString() => $"{Name}  •  {DurationSeconds:0.00}s{(IsMissing ? "  •  MISSING" : "")}";
}

/// <summary>
/// Immutable snapshot: a decoder can use the exact values selected when
/// playback or seeking begins, even while the editor changes other clips.
/// X/Y coordinates are preview pixels measured from the centred image.
/// </summary>
public sealed record ClipEffects(
    double RotationDegrees = 0,
    double Zoom = 1,
    double PositionX = 0,
    double PositionY = 0,
    double VolumeDb = 0)
{
    public bool HasVideoTransform => Math.Abs(RotationDegrees) > 0.0001 ||
                                     Math.Abs(Zoom - 1) > 0.0001 ||
                                     Math.Abs(PositionX) > 0.0001 ||
                                     Math.Abs(PositionY) > 0.0001;
}

public sealed class TimelineClip
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public string MediaId { get; init; } = "";
    public int TrackIndex { get; set; }
    public double Start { get; set; }
    public double Duration { get; set; }
    public double SourceIn { get; set; }
    public bool IsAudio { get; init; }
    public string LinkGroupId { get; set; } = "";

    // Properties are non-destructive and belong to each timeline instance.
    // Splitting copies them into both resulting clip segments.
    public double RotationDegrees { get; set; }
    public double Zoom { get; set; } = 1;
    public double PositionX { get; set; }
    public double PositionY { get; set; }
    public double VolumeDb { get; set; }

    public ClipEffects GetEffects() => new(RotationDegrees, Zoom, PositionX, PositionY, VolumeDb);

    public void ResetEffects()
    {
        RotationDegrees = 0;
        Zoom = 1;
        PositionX = 0;
        PositionY = 0;
        VolumeDb = 0;
    }

    public TimelineClip Copy(double start, double duration, double sourceIn) => new()
    {
        Name = Name, MediaId = MediaId, TrackIndex = TrackIndex,
        Start = start, Duration = duration, SourceIn = sourceIn, IsAudio = IsAudio,
        LinkGroupId = LinkGroupId,
        RotationDegrees = RotationDegrees, Zoom = Zoom,
        PositionX = PositionX, PositionY = PositionY, VolumeDb = VolumeDb
    };
}

public sealed class EditorProject
{
    public ObservableCollection<MediaAsset> Media { get; } = new();
    public ObservableCollection<TimelineClip> Clips { get; } = new();
    public double PlayheadSeconds { get; set; }
    public double ZoomPixelsPerSecond { get; set; } = 24;
    public int FrameRate { get; } = 30;
    public string ProjectName { get; set; } = "Untitled Project";

    public void AddImportedMedia(MediaAsset asset)
    {
        if (Media.Any(m => string.Equals(m.FilePath, asset.FilePath, StringComparison.OrdinalIgnoreCase))) return;
        Media.Add(asset);
    }

    /// <summary>
    /// Insert a media asset into a specific video (0-2) or audio (3-4) track.
    /// A null start appends to that track; explicit starts preserve gaps and
    /// intentionally permit overlaps, which are edited in a later milestone.
    /// </summary>
    public TimelineClip AddToTimeline(MediaAsset asset, int track = 2, double? start = null)
    {
        if (track is < 0 or > 4)
            throw new ArgumentOutOfRangeException(nameof(track));
        var audioTrack = track >= 3;
        if (audioTrack ? !asset.HasAudio : !asset.HasVideo)
            throw new ArgumentException("The selected media has no compatible stream for this track.", nameof(asset));
        if (!double.IsFinite(asset.DurationSeconds) || asset.DurationSeconds <= 0)
            throw new ArgumentException("The selected media has no valid duration.", nameof(asset));

        var appendTime = Clips.Where(c => c.TrackIndex == track)
            .Select(c => c.Start + c.Duration).DefaultIfEmpty(0).Max();
        var placement = start ?? appendTime;
        if (!double.IsFinite(placement))
            throw new ArgumentOutOfRangeException(nameof(start));
        placement = Math.Round(Math.Max(0, placement) * FrameRate,
            MidpointRounding.AwayFromZero) / FrameRate;
        var clip = new TimelineClip
        {
            Name = asset.Name,
            MediaId = asset.Id,
            TrackIndex = track,
            Start = placement,
            Duration = asset.DurationSeconds,
            IsAudio = audioTrack
        };
        Clips.Add(clip);
        return clip;
    }

    /// <summary>
    /// Video with embedded audio creates a linked video/audio pair, aligned to
    /// the same sequence time. The audio clip is an editable timeline
    /// representation; the preview currently plays audio from its video source.
    /// Dropping onto an audio track instead creates audio only.
    /// </summary>
    public TimelineClip AddLinkedToTimeline(MediaAsset asset, int track = 2, double? start = null)
    {
        var primary = AddToTimeline(asset, track, start);
        if (track < 3 && asset.HasAudio)
        {
            var group = Guid.NewGuid().ToString("N");
            primary.LinkGroupId = group;
            var audioTrack = track == 2 ? 4 : 3;
            var audio = AddToTimeline(asset, audioTrack, primary.Start);
            audio.Duration = primary.Duration;
            audio.LinkGroupId = group;
        }
        return primary;
    }

    public bool SplitAt(string? selectedClipId, double time)
    {
        var clip = Clips.FirstOrDefault(c => c.Id == selectedClipId);
        if (clip is null || time <= clip.Start + 0.05 || time >= clip.Start + clip.Duration - 0.05) return false;
        var offset = time - clip.Start;
        var right = clip.Copy(time, clip.Duration - offset, clip.SourceIn + offset);
        clip.Duration = offset;
        Clips.Add(right);
        return true;
    }
}
