using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal static class AssistedMontageService
{
    internal sealed record Shot(MediaAsset Asset, MediaSourceFileStamp Stamp, long FirstFrame,
        long FrameCount, double Score, string Label);

    internal static Shot[] Plan(IEnumerable<IntelligentMediaSearch.Hit> hits, double fps,
        double shotSeconds, int limit, double targetSeconds)
    {
        if (!double.IsFinite(fps) || fps < 1 || fps > 240 ||
            !double.IsFinite(shotSeconds) || shotSeconds < .25 || shotSeconds > 30 ||
            !double.IsFinite(targetSeconds) || targetSeconds < .25 || targetSeconds > 1800 ||
            limit is < 1 or > 100) throw new ArgumentException("Invalid montage parameters.");
        long budget = (long)Math.Floor(targetSeconds * fps + 1e-7);
        long length = Math.Max(1, (long)Math.Round(shotSeconds * fps));
        var candidates = new List<Shot>();
        foreach (var h in hits)
        {
            var a = h.Asset;
            if (h.Kind != "visual" || h.Stamp is not { } stamp || h.Time is not double time ||
                !double.IsFinite(time) || time < 0 || time >= a.DurationSeconds ||
                !double.IsFinite(h.Score) || h.Score <= 0 || !a.HasVideo || a.IsStillImage ||
                !double.IsFinite(a.DurationSeconds) || a.DurationSeconds <= 0 || a.DurationSeconds > 86400)
                continue;
            long available = (long)Math.Floor(a.DurationSeconds * fps + 1e-7);
            long count = Math.Min(length, available);
            if (count < 1) continue;
            long first = Math.Clamp((long)Math.Round(time * fps - count / 2d), 0, available - count);
            candidates.Add(new(a, stamp, first, count, h.Score, h.Text));
        }
        var selected = new List<Shot>();
        var usage = new Dictionary<string, int>(StringComparer.Ordinal);
        // Reward relevance, but discount repeat use of a source. Overlap is
        // forbidden, and close neighbours receive a further diversity penalty.
        while (selected.Count < limit && budget > 0 && candidates.Count > 0)
        {
            var best = candidates.OrderByDescending(s => s.Score / (1 + .65 * usage.GetValueOrDefault(s.Asset.Id)) *
                (selected.Any(p => p.Asset.Id == s.Asset.Id &&
                    Math.Abs(p.FirstFrame - s.FirstFrame) < length * 2) ? .75 : 1))
                .ThenBy(s => s.Asset.Id, StringComparer.Ordinal).ThenBy(s => s.FirstFrame).First();
            candidates.Remove(best);
            if (selected.Any(s => s.Asset.Id == best.Asset.Id &&
                s.FirstFrame < best.FirstFrame + best.FrameCount &&
                best.FirstFrame < s.FirstFrame + s.FrameCount)) continue;
            var count = Math.Min(best.FrameCount, budget);
            selected.Add(best with { FrameCount = count });
            budget -= count;
            usage[best.Asset.Id] = usage.GetValueOrDefault(best.Asset.Id) + 1;
        }
        return selected.ToArray();
    }

    internal static EditorSequence Assemble(EditorProject project, SequenceSettings settings,
        IReadOnlyList<Shot> shots, bool includeAudio, string name)
    {
        if (!SequenceSettings.IsValid(settings) || shots.Count is < 1 or > 100 ||
            string.IsNullOrWhiteSpace(name) || name.Length > 128)
            throw new ArgumentException("Invalid montage.");
        double fps = settings.FrameRate.Value;
        var sequence = new EditorSequence { Name = name, Settings = settings };
        long position = 0;
        var media = project.Media.ToDictionary(a => a.Id, StringComparer.Ordinal);
        foreach (var shot in shots)
        {
            if (!media.TryGetValue(shot.Asset.Id, out var asset) ||
                asset.SourceGeneration != shot.Asset.SourceGeneration ||
                !ReferenceEquals(asset.SourceSettings, shot.Asset.SourceSettings) ||
                !string.Equals(asset.FilePath, shot.Asset.FilePath, StringComparison.OrdinalIgnoreCase) ||
                asset.IsMissing || !asset.HasVideo || asset.IsStillImage || !shot.Stamp.Matches(asset.FilePath) ||
                shot.FirstFrame < 0 || shot.FrameCount <= 0 || shot.FrameCount > 30 * fps + 1 ||
                !double.IsFinite(asset.DurationSeconds) ||
                shot.FirstFrame > Math.Floor(asset.DurationSeconds * fps + 1e-7) - shot.FrameCount ||
                position + shot.FrameCount > 1800 * fps + 1)
                throw new InvalidOperationException("A montage source or range changed. Search again.");
            var link = includeAudio && asset.HasAudio ? Guid.NewGuid().ToString("N") : "";
            sequence.Clips.Add(new TimelineClip
            {
                Name = asset.Name, MediaId = asset.Id, TrackIndex = 2,
                Start = position / fps, SourceIn = shot.FirstFrame / fps, Duration = shot.FrameCount / fps,
                Fit = EditorProject.DefaultCanvasFit(asset, settings), LinkGroupId = link,
                SuppressEmbeddedAudio = true
            });
            if (link.Length > 0)
                sequence.Clips.Add(new TimelineClip
                {
                    Name = asset.Name, MediaId = asset.Id, TrackIndex = 4, IsAudio = true,
                    Start = position / fps, SourceIn = shot.FirstFrame / fps, Duration = shot.FrameCount / fps,
                    LinkGroupId = link
                });
            position += shot.FrameCount;
        }
        return Publish(project, sequence);
    }

    internal static EditorSequence Publish(EditorProject project, EditorSequence sequence)
    {
        if (string.IsNullOrWhiteSpace(sequence.Name) || sequence.Name.Length > 128 ||
            !SequenceSettings.IsValid(sequence.Settings)) throw new ArgumentException("Invalid new sequence settings.");
        ProjectFileService.ValidateInterchangeCounts(project.Sequences.Count + 1, project.Media.Count,
            project.Sequences.Sum(s => (long)s.Clips.Count) + sequence.Clips.Count);
        // Admission on a detached model, so no collection observer sees a failed sequence.
        var prospective = new EditorProject { ProjectName = project.ProjectName, ColourSettings = project.ColourSettings };
        prospective.Sequences.Clear();
        foreach (var asset in project.Media) prospective.Media.Add(asset);
        foreach (var existing in project.Sequences) prospective.Sequences.Add(existing);
        prospective.MediaBins.AddRange(project.MediaBins);
        prospective.SmartCollections.AddRange(project.SmartCollections);
        prospective.Sequences.Add(sequence);
        prospective.SelectSequence(project.ActiveSequenceId);
        ProjectFileService.ValidateTranscriptTimelineSize(prospective);
        project.Sequences.Add(sequence);
        return sequence;
    }
}
