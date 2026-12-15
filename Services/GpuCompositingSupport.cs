using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// CUDA compositing is deliberately independent of GPU decode/encode. It blends
/// already transformed RGBA layers on the GPU, keeping existing FFmpeg effects,
/// keyframes, fades and masks on their well-tested software path.
///
/// Some FFmpeg distributions lack overlay_cuda, while other machines lack a
/// compatible NVIDIA device. An actual failed decode/render is the capability
/// probe; cache the failure per process instead of restarting a known-bad GPU
/// pipeline for every short preview window. Auto can reset the cache.
/// </summary>
internal static class GpuCompositingSupport
{
    private static int _unavailable;

    public static bool CanTry(RenderSequence sequence) =>
        GpuWorkloadAdmission.Shared.NativeGpuAllowed &&
        OperatingSystem.IsWindows() &&
        (sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) ==
            VideoColourSpace.Rec709 &&
        Volatile.Read(ref _unavailable) == 0 &&
        // A single video layer does not need a compositor at all.
        sequence.Clips.Count(c => !c.IsAudio) >= 2 &&
        // Nested groups may have their own independent composite output.
        // Keep them on the proven software path until hardware frame mapping
        // across nested filter graphs has been separately validated.
        !ContainsNested(sequence) &&
        !sequence.Clips.Any(clip => clip.IsAdjustmentLayer ||
            clip.BlendMode != ClipBlendMode.Normal ||
            ProfessionalTransitionLibrary.IsProfessional(clip.VideoTransition));

    private static bool ContainsNested(RenderSequence sequence) =>
        sequence.Clips.Any(c => c.NestedSequence is not null);

    public static void MarkUnavailable() => Interlocked.Exchange(ref _unavailable, 1);

    public static void Retry() => Interlocked.Exchange(ref _unavailable, 0);
}
