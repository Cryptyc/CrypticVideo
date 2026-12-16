using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Shared, atomic transform value edits for the inspector and viewer.
/// A keyed property subdivides its existing curve before changing the value.
/// Multi-axis edits publish nothing unless every axis can fit.</summary>
internal static class ClipTransformEditing
{
    public static bool Set(TimelineClip clip,ClipKeyframeProperty property,double clipTime,double requested) =>
        SetMany(clip,clipTime,(property,requested));

    public static bool SetMany(TimelineClip clip,double clipTime,
        params (ClipKeyframeProperty Property,double Value)[] edits)
    {
        if(!double.IsFinite(clipTime)||clip.IsAudio||clip.IsAdjustmentLayer)return false;
        var keys=clip.Keyframes.ToArray();
        var statics=new List<(ClipKeyframeProperty Property,double Value)>();
        foreach(var (property,requested) in edits)
        {
            if(property is not (ClipKeyframeProperty.Rotation or ClipKeyframeProperty.Zoom or
                ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY))
                throw new ArgumentOutOfRangeException(nameof(edits));
            if(!double.IsFinite(requested))return false;
            var value=ClipKeyframeMath.ClampValue(property,requested);
            if(keys.Any(key=>key.Property==property))
            {
                var plan=ClipKeyframeMath.PlanKeyEdit(clip,property,Math.Clamp(clipTime,0,clip.Duration),
                    value,original:keys);
                if(plan is null)return false;
                keys=plan;
            }
            else statics.Add((property,value));
        }
        ClipKeyframeMath.ApplyKeyPlan(clip,keys);
        foreach(var (property,value) in statics)
        {
            switch(property)
            {
                case ClipKeyframeProperty.Rotation:clip.RotationDegrees=value;break;
                case ClipKeyframeProperty.Zoom:clip.Zoom=value;break;
                case ClipKeyframeProperty.PositionX:clip.PositionX=value;break;
                case ClipKeyframeProperty.PositionY:clip.PositionY=value;break;
            }
        }
        return true;
    }
}
