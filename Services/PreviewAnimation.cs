using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Immutable state used by the streaming FFmpeg preview decoder. Clip-local
/// clocks allow keyframes to keep their timing when playback resumes mid-clip.
/// The source video and linked audio may have independent fades/automation.
/// </summary>
internal sealed record PreviewAnimation(
    ClipEffects VideoBase,
    ClipKeyframe[] VideoKeyframes,
    double LocalStart,
    double Duration,
    VideoTransitionKind VideoTransition,
    double VideoFadeIn,
    double VideoFadeOut,
    ClipEffects AudioBase,
    ClipKeyframe[] AudioKeyframes,
    AudioTransitionKind AudioTransition,
    double AudioFadeIn,
    double AudioFadeOut);
