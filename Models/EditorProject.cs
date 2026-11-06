using System.Collections.ObjectModel;

namespace CrypticVideo.Models;

public sealed class MediaAsset
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; init; } = "";
    public string Name => Path.GetFileName(FilePath);
    public string Kind => Path.GetExtension(FilePath).ToUpperInvariant().TrimStart('.');
    public double DurationSeconds { get; init; }
    public bool HasVideo { get; init; }
    public bool HasAudio { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FramesPerSecond { get; init; }
    public override string ToString() => $"{Name}  •  {DurationSeconds:0.00}s";
}

public sealed class TimelineClip
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Name { get; init; } = "";
    public string MediaId { get; init; } = "";
    public int TrackIndex { get; set; }
    public double Start { get; set; }
    public double Duration { get; set; }
    public double SourceIn { get; set; }
    public bool IsAudio { get; init; }
    public TimelineClip Copy(double start, double duration, double sourceIn) => new()
    {
        Name = Name, MediaId = MediaId, TrackIndex = TrackIndex,
        Start = start, Duration = duration, SourceIn = sourceIn, IsAudio = IsAudio
    };
}

public sealed class EditorProject
{
    public ObservableCollection<MediaAsset> Media { get; } = new();
    public ObservableCollection<TimelineClip> Clips { get; } = new();
    public double PlayheadSeconds { get; set; }
    public double ZoomPixelsPerSecond { get; set; } = 24;
    public int FrameRate { get; } = 30;
    public string ProjectName { get; } = "Untitled Project";

    public void AddImportedMedia(MediaAsset asset)
    {
        if (Media.Any(m => string.Equals(m.FilePath, asset.FilePath, StringComparison.OrdinalIgnoreCase))) return;
        Media.Add(asset);
    }

    public TimelineClip AddToTimeline(MediaAsset asset, int track = 0)
    {
        if (asset.HasAudio && !asset.HasVideo) track = Math.Max(3, track);
        var end = Clips.Where(c => c.TrackIndex == track).Select(c => c.Start + c.Duration)
            .DefaultIfEmpty(0).Max();
        var clip = new TimelineClip
        {
            Name = asset.Name,
            MediaId = asset.Id,
            TrackIndex = track,
            Start = end,
            Duration = asset.DurationSeconds,
            IsAudio = !asset.HasVideo
        };
        Clips.Add(clip);
        return clip;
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
