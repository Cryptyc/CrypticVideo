using CrypticVideo.Models;

namespace CrypticVideo.Services;

// Presets use the ordinary clip keys; never replace an existing animated lane.
internal static class AnimationPresets
{
    internal static readonly string[] Names =
    {
        "Slow zoom in", "Slow zoom out", "Slide in from left", "Slide in from right",
        "Diagonal drift", "Gentle rotation", "Adjustment strength ramp"
    };

    internal static IReadOnlyList<ClipKeyframe> Create(TimelineClip clip, int preset, double fps)
    {
        if (!double.IsFinite(fps) || fps <= 0 || !double.IsFinite(clip.Duration)) return Array.Empty<ClipKeyframe>();
        var end = Math.Floor(clip.Duration * fps + 1e-6) / fps;
        if (end < 1 / fps || preset < 0 || preset >= Names.Length ||
            clip.IsAdjustmentLayer != (preset == 6) || clip.IsAudio) return Array.Empty<ClipKeyframe>();
        var keys = new List<ClipKeyframe>();
        void Add(ClipKeyframeProperty p, double a, double b)
        {
            keys.Add(new ClipKeyframe(p, 0, ClipKeyframeMath.ClampValue(p, a), KeyframeEasing.Bezier));
            keys.Add(new ClipKeyframe(p, end, ClipKeyframeMath.ClampValue(p, b)));
        }
        switch (preset)
        {
            case 0: Add(ClipKeyframeProperty.Zoom, clip.Zoom, clip.Zoom * 1.25); break;
            case 1: Add(ClipKeyframeProperty.Zoom, clip.Zoom * 1.25, clip.Zoom); break;
            case 2: Add(ClipKeyframeProperty.PositionX, clip.PositionX - 480, clip.PositionX); break;
            case 3: Add(ClipKeyframeProperty.PositionX, clip.PositionX + 480, clip.PositionX); break;
            case 4:
                Add(ClipKeyframeProperty.PositionX, clip.PositionX - 180, clip.PositionX + 180);
                Add(ClipKeyframeProperty.PositionY, clip.PositionY - 100, clip.PositionY + 100);
                break;
            case 5: Add(ClipKeyframeProperty.Rotation, clip.RotationDegrees - 12, clip.RotationDegrees); break;
            case 6: Add(ClipKeyframeProperty.AdjustmentStrength, 0, clip.AdjustmentStrength); break;
        }
        if (clip.Keyframes.Count + keys.Count > 2048 ||
            keys.Any(k => clip.Keyframes.Any(existing => existing.Property == k.Property)))
            return Array.Empty<ClipKeyframe>();
        return keys;
    }
}
