using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// One authoritative write path for viewer handles and inspector transform
/// fields. If a property has any keyframes, edit its value at the current
/// playhead rather than silently overwriting its static fallback; otherwise
/// edit the clip's persistent non-animated value.
/// </summary>
internal static class ClipTransformEditing
{
    public static void Set(TimelineClip clip, ClipKeyframeProperty property,
        double clipTime, double requested)
    {
        if (property is not (ClipKeyframeProperty.Rotation or
            ClipKeyframeProperty.Zoom or ClipKeyframeProperty.PositionX or
            ClipKeyframeProperty.PositionY))
            throw new ArgumentOutOfRangeException(nameof(property));
        var value = ClipKeyframeMath.ClampValue(property, requested);
        if (clip.Keyframes.Any(key => key.Property == property))
        {
            clip.SetKeyframe(property, clipTime, value);
            return;
        }
        switch (property)
        {
            case ClipKeyframeProperty.Rotation:
                clip.RotationDegrees = value;
                break;
            case ClipKeyframeProperty.Zoom:
                clip.Zoom = value;
                break;
            case ClipKeyframeProperty.PositionX:
                clip.PositionX = value;
                break;
            case ClipKeyframeProperty.PositionY:
                clip.PositionY = value;
                break;
        }
    }
}
