using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static class AssistedSourceGuard
{
    private sealed record Entry(TimelineClip Clip, string MediaId, string Link, int Track,
        double Start, double Duration, double In, bool SuppressedAudio, MediaAsset Asset, string Path, string Generation,
        SourceMediaSettings Settings, MediaSourceFileStamp Stamp);

    internal static TimelineClip[] Validate(EditorProject project, EditorSequence sequence, TimelineClip selected)
    {
        var peers = sequence.Clips.Where(c => c.Id == selected.Id ||
            selected.LinkGroupId.Length > 0 && c.LinkGroupId == selected.LinkGroupId).ToArray();
        if (peers.Length == 0 || peers.Length > 128) throw new InvalidOperationException("Invalid linked group.");
        double fps = sequence.Settings.FrameRate.Value;
        const double epsilon = 1e-7;
        foreach (var clip in peers)
        {
            var asset = project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
            if (asset is null || asset.IsMissing || asset.IsStillImage ||
                (clip.IsAudio ? !asset.HasAudio : !asset.HasVideo) ||
                clip.Title is not null || clip.IsAdjustmentLayer || clip.SourceSequenceId is not null ||
                clip.TimeRemap.Enabled || clip.MulticamGroupId.Length > 0 ||
                !double.IsFinite(clip.Start) || !double.IsFinite(clip.SourceIn) || !double.IsFinite(clip.Duration) ||
                !double.IsFinite(asset.DurationSeconds) || clip.SourceIn < 0 || clip.Duration <= 0 ||
                Math.Abs(clip.Start - selected.Start) > epsilon ||
                Math.Abs(clip.Duration - selected.Duration) > epsilon ||
                Math.Abs(clip.Start * fps - Math.Round(clip.Start * fps)) > 1e-5 ||
                clip.SourceIn + Math.Floor(clip.Duration * fps + epsilon) / fps > asset.DurationSeconds + epsilon ||
                clip.TrackIndex < 0 || clip.TrackIndex >= sequence.Tracks.Count ||
                (sequence.Tracks[clip.TrackIndex].Kind == TimelineTrackKind.Audio) != clip.IsAudio)
                throw new InvalidOperationException("Linked sources must be online, compatible, timeline-aligned and within source bounds.");
        }
        return peers;
    }

    internal sealed class Snapshot
    {
        private readonly EditorProject project;
        private readonly EditorSequence sequence;
        private readonly TimelineClip primary;
        private readonly Entry[] entries;
        private readonly SequenceSettings settings;

        internal Snapshot(EditorProject project, EditorSequence sequence, TimelineClip primary)
        {
            this.project = project; this.sequence = sequence; this.primary = primary;
            settings = sequence.Settings;
            entries = Validate(project, sequence, primary).Select(c =>
            {
                var asset = project.Media.Single(a => a.Id == c.MediaId);
                var stamp = IntelligentMediaSearch.TryStamp(asset) ??
                    throw new InvalidOperationException("Cannot verify a linked recording.");
                return new Entry(c, c.MediaId, c.LinkGroupId, c.TrackIndex, c.Start, c.Duration, c.SourceIn,
                    c.SuppressEmbeddedAudio, asset, asset.FilePath, asset.SourceGeneration, asset.SourceSettings, stamp);
            }).ToArray();
        }

        internal void RequireOriginalAudio()
        {
            var selected = entries.Single(e => ReferenceEquals(e.Clip, primary));
            if (!selected.Asset.HasAudio || selected.Settings.AudioMapping != SourceAudioMapping.Original ||
                (!primary.IsAudio && selected.SuppressedAudio) ||
                entries.Any(e => (e.Clip.IsAudio || (!e.SuppressedAudio && e.Asset.HasAudio)) &&
                    (e.MediaId != selected.MediaId || e.Settings.AudioMapping != SourceAudioMapping.Original ||
                     Math.Abs(e.In - selected.In) > 1e-7)))
                throw new InvalidOperationException("Speech analysis requires original audio on the selected source. Unlink or remove incompatible audible recordings before speech analysis.");
        }

        internal bool Current(EditorProject current)
        {
            if (!ReferenceEquals(current, project) || current.ActiveSequenceId != sequence.Id ||
                !current.Sequences.Contains(sequence) || !Equals(sequence.Settings, settings)) return false;
            try
            {
                var peers = Validate(project, sequence, primary);
                return peers.Length == entries.Length && entries.All(e => peers.Contains(e.Clip) &&
                    e.Clip.MediaId == e.MediaId && e.Clip.LinkGroupId == e.Link && e.Clip.TrackIndex == e.Track &&
                    e.Clip.Start == e.Start && e.Clip.Duration == e.Duration && e.Clip.SourceIn == e.In &&
                    e.Clip.SuppressEmbeddedAudio == e.SuppressedAudio &&
                    current.Media.Contains(e.Asset) && e.Asset.FilePath == e.Path &&
                    e.Asset.SourceGeneration == e.Generation && ReferenceEquals(e.Asset.SourceSettings, e.Settings) &&
                    e.Stamp.Matches(e.Path));
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            { return false; }
        }
    }
}
