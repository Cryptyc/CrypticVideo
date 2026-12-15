using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed class IntermediateDependencies : IDisposable
{
    private readonly List<FileStream> _leases = new();
    internal static IEnumerable<string> EffectPaths(RenderClip clip)
    {
        if (clip.NestedSequence is { } child)
            foreach (var path in child.Clips.SelectMany(EffectPaths)) yield return path;
        foreach (var grade in new[] { clip.Effects.Grade, clip.SourceCorrection?.ToGrade() }
            .Concat((clip.Effects.EffectStack ?? Array.Empty<StackEffect>()).Select(e => e.Grade))
            .Concat((clip.SoftwareEffectStack ?? Array.Empty<StackEffect>()).Select(e => e.Grade))
            .Concat((clip.SourceEffects ?? Array.Empty<StackEffect>()).Select(e => e.Grade)))
            if (grade is { Enabled: true } && !string.IsNullOrWhiteSpace(grade.CubeLutPath))
                yield return Path.GetFullPath(grade.CubeLutPath);
    }

    internal static IEnumerable<string> EffectPaths(RenderSequence sequence) =>
        sequence.Clips.SelectMany(EffectPaths).Distinct(StringComparer.OrdinalIgnoreCase);

    internal IntermediateDependencies(IEnumerable<string> paths, CancellationToken token)
    {
        try
        {
            foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                _leases.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1));
            }
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var lease in _leases) lease.Dispose();
        _leases.Clear();
    }
}
