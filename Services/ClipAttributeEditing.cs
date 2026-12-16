using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Independent clip-property clipboard. Timeline geometry, links,
/// source media and title content are deliberately never transferred.</summary>
[Flags]
internal enum ClipAttributeKinds
{
    None = 0,
    Transform = 1,
    Colour = 2,
    VideoFilters = 4,
    Composite = 8,
    Masks = 16,
    Keying = 32,
    Audio = 64,
    AudioFilters = 128,
    Transitions = 256
}

internal sealed record ClipAttributeSnapshot(string SourceName, TimelineClip Values, string? SourceGeneration = null)
{
    public static ClipAttributeSnapshot Capture(TimelineClip source, MediaAsset? asset = null)
    {
        var copy = source.Copy(source.Start, source.Duration, source.SourceIn);
        // Record instances are immutable, but their automation collections
        // can be mutable. Snapshot those too, not just the outer list.
        copy.EffectStack.Clear();
        copy.EffectStack.AddRange(source.EffectStack.Select(StackEffectAutomation.Detach));
        return new ClipAttributeSnapshot(source.Name, copy, asset?.SourceGeneration);
    }

    public ClipAttributeSnapshot WithoutSourceAnalysis()
    {
        var copy = Values.Copy(Values.Start, Values.Duration, Values.SourceIn);
        copy.DialogueCleanup = SourceProcessingService.ClearSampledAnalysis(copy.DialogueCleanup);
        copy.Masks.RemoveAll(m=>m.DenseMatte is not null);
        for (var i = 0; i < copy.Masks.Count; i++)
        {
            var mask=copy.Masks[i];
            var manual=mask.PolygonKeys?.Where(k=>!k.Generated).ToList();
            // Preserve authored poses and a stable starting pose. Do not
            // copy source-analysis keys to unrelated media.
            if(manual is {Count:>0} && manual[0].Time>.0005)
                manual.Insert(0,new MaskPolygonKey(0,mask.PolygonVertices!.ToArray(),Generated:true));
            var retained=mask with {Track=null,PolygonKeys=manual is {Count:>0}?manual.ToArray():null};
            // A manual correction to a baked pin can be incompatible with
            // its source-independent baseline. Refuse rather than drop keys.
            if(!ClipMask.IsValid(retained,copy.Duration))
                throw new InvalidOperationException("Manual mask animation cannot be detached from its source safely.");
            copy.Masks[i]=retained;
        }
        return this with { Values = copy, SourceGeneration = null };
    }

    public ClipAttributeSnapshot ForTarget(MediaAsset? asset)
    {
        if (asset is null || asset.Id != Values.MediaId || SourceGeneration is null ||
            SourceGeneration != asset.SourceGeneration) return WithoutSourceAnalysis();
        var copy = Values.Copy(Values.Start, Values.Duration, Values.SourceIn);
        copy.DialogueCleanup = SourceProcessingService.EffectiveCleanup(copy.DialogueCleanup, asset);
        return this with { Values = copy };
    }
}

internal enum BatchEffectAction { Add, ReplaceKind, SetAmount, Enable, Disable, Remove }

/// <summary>
/// Model-only batch editing. Never modifies the clipboard or a source clip.
/// The caller owns one timeline history transaction for all destinations.
/// </summary>
internal static class ClipAttributeEditing
{
    public static ClipAttributeKinds Available(TimelineClip clip)
    {
        if (clip.IsAudio)
            return ClipAttributeKinds.Audio | ClipAttributeKinds.AudioFilters |
                ClipAttributeKinds.Transitions;

        var common = ClipAttributeKinds.Composite | ClipAttributeKinds.Masks |
            ClipAttributeKinds.Transitions;
        if (!clip.IsAdjustmentLayer)
            common |= ClipAttributeKinds.Transform;
        if (clip.Title is null)
        {
            common |= ClipAttributeKinds.Colour | ClipAttributeKinds.VideoFilters;
            if (!clip.IsAdjustmentLayer)
                common |= ClipAttributeKinds.Audio; // Embedded soundtrack properties.
        }
        if (clip.Title is null && !clip.IsAdjustmentLayer &&
            clip.SourceSequenceId is null &&
            !string.IsNullOrWhiteSpace(clip.MediaId))
            common |= ClipAttributeKinds.Keying;
        return common;
    }

    public static ClipAttributeKinds Compatible(
        ClipAttributeSnapshot snapshot, TimelineClip target)
    {
        var source = snapshot.Values;
        var common = Available(source) & Available(target);
        if (source.IsAudio != target.IsAudio)
            common &= ClipAttributeKinds.Audio;
        // Adjustment layers permit only a restricted transition subset.
        if (target.IsAdjustmentLayer &&
            !ProfessionalTransitionLibrary.AllowedOnAdjustmentLayer(source.VideoTransition))
            common &= ~ClipAttributeKinds.Transitions;
        return common;
    }

    /// <summary>Applies selected compatible groups; returns false when none are
    /// applicable. Masks are validated before anything in the clip changes.</summary>
    public static bool Paste(ClipAttributeSnapshot snapshot, TimelineClip target,
        ClipAttributeKinds groups)
    {
        var source = snapshot.Values;
        groups &= Compatible(snapshot, target);
        if (groups == ClipAttributeKinds.None) return false;
        var ratio = source.Duration > 0 ? target.Duration / source.Duration : 1;
        var video = !target.IsAudio;

        // Build a validated, complete replacement BEFORE changing any
        // properties. Very short destinations may put multiple source keys
        // into the same microsecond project-validation slot.
        var selectedKeys = new HashSet<ClipKeyframeProperty>();
        if (groups.HasFlag(ClipAttributeKinds.Transform))
        {
            selectedKeys.UnionWith(new[]
            {
                ClipKeyframeProperty.Rotation, ClipKeyframeProperty.Zoom,
                ClipKeyframeProperty.PositionX, ClipKeyframeProperty.PositionY
            });
        }
        if (groups.HasFlag(ClipAttributeKinds.Audio))
            selectedKeys.Add(ClipKeyframeProperty.VolumeDb);
        if (groups.HasFlag(ClipAttributeKinds.Composite) &&
            source.IsAdjustmentLayer && target.IsAdjustmentLayer)
            selectedKeys.Add(ClipKeyframeProperty.AdjustmentStrength);

        ClipKeyframe[]? keys = null;
        if (selectedKeys.Count > 0)
        {
            var preserved = target.Keyframes.Where(k =>
                !selectedKeys.Contains(k.Property));
            var copied = source.Keyframes.Where(k =>
                    selectedKeys.Contains(k.Property))
                .Select(k => k with { Time =
                    Math.Clamp(k.Time * ratio, 0, target.Duration) })
                .GroupBy(k => (k.Property, Slot: ClipKeyframeMath.TimeSlot(k.Time)))
                .Select(g => g.Last());
            keys = preserved.Concat(copied).OrderBy(k => k.Time).ToArray();
            if (keys.Length > 2048)
                throw new InvalidOperationException(
                    "The destination would exceed the project keyframe limit.");
        }

        ClipMask[]? masks = null;
        if (groups.HasFlag(ClipAttributeKinds.Masks))
        {
            if(source.Masks.Any(m=>m.DenseMatte is not null) &&
                (source.MediaId!=target.MediaId || source.SourceIn!=target.SourceIn ||
                 source.Duration!=target.Duration || target.IsAdjustmentLayer || target.TimeRemap.Enabled ||
                 target.Stabilization.Enabled))
                throw new InvalidOperationException("Dense AI matte can only be pasted onto the identical source range.");
            masks = source.Masks.Select(mask => mask.DeepCopy() with
            {
                Id = Guid.NewGuid().ToString("N"),
                Track = mask.Track?.Select(point =>
                    point with { Time = Math.Clamp(point.Time * ratio, 0, target.Duration) })
                    .ToArray(),
                PolygonKeys = mask.PolygonKeys?.Select(key => key with
                {
                    Time = Math.Clamp(key.Time * ratio, 0, target.Duration),
                    Vertices = key.Vertices.ToArray()
                }).ToArray()
            }).ToArray();
            if (masks.Any(mask => !ClipMask.IsValid(mask, target.Duration)) ||
                masks.Count(mask=>mask.Application==MaskApplication.CornerPin)>1 ||
                (target.IsAdjustmentLayer && masks.Any(mask=>mask.Application==MaskApplication.CornerPin)))
                throw new InvalidOperationException(
                    "Mask tracking or rotoscope keys are incompatible with the destination duration.");
        }

        StackEffect[]? effects = null;
        if (groups.HasFlag(ClipAttributeKinds.VideoFilters) ||
            groups.HasFlag(ClipAttributeKinds.AudioFilters))
        {
            effects = source.EffectStack
                .Where(effect => StackEffectRules.IsAudio(effect.Kind) == !video)
                .Select(effect => effect with
                {
                    Id = Guid.NewGuid().ToString("N"),
                    AmountKeys = effect.AmountKeys?.Select(key => key with
                    {
                        Time = Math.Clamp(key.Time * ratio, 0, target.Duration)
                    }).ToArray(),
                    Parameter1Keys=effect.Parameter1Keys?.Select(key=>key with { Time=Math.Clamp(key.Time*ratio,0,target.Duration) }).ToArray(),
                    Parameter2Keys=effect.Parameter2Keys?.Select(key=>key with { Time=Math.Clamp(key.Time*ratio,0,target.Duration) }).ToArray()
                }).ToArray();
            if (effects.Length + target.EffectStack.Count(effect =>
                    StackEffectRules.IsAudio(effect.Kind) == video) >
                    StackEffectRules.MaxPerClip ||
                effects.Any(effect => !StackEffectRules.IsValid(effect, !video)))
                throw new InvalidOperationException(
                    "The copied effect automation cannot fit the destination clip.");
        }

        if (groups.HasFlag(ClipAttributeKinds.Transform))
        {
            target.RotationDegrees = source.RotationDegrees;
            target.Zoom = source.Zoom;
            target.PositionX = source.PositionX;
            target.PositionY = source.PositionY;
            target.Fit = source.Fit;
        }
        if (groups.HasFlag(ClipAttributeKinds.Colour))
        {
            target.EffectPreset = source.EffectPreset;
            target.Grade = source.Grade;
        }
        if (groups.HasFlag(ClipAttributeKinds.Composite))
        {
            target.Opacity = source.Opacity;
            target.BlendMode = target.IsAdjustmentLayer
                ? ClipBlendMode.Normal : source.BlendMode;
            if (source.IsAdjustmentLayer && target.IsAdjustmentLayer)
                target.AdjustmentStrength = source.AdjustmentStrength;
        }
        if (groups.HasFlag(ClipAttributeKinds.Audio))
        {
            target.VolumeDb = source.VolumeDb;
            target.DialogueCleanup = source.DialogueCleanup.DeepCopy();
        }
        if (effects is not null)
        {
            target.EffectStack.RemoveAll(effect =>
                StackEffectRules.IsAudio(effect.Kind) == !video);
            target.EffectStack.AddRange(effects);
        }
        if (masks is not null)
        {
            target.Masks.Clear();
            target.Masks.AddRange(masks);
        }
        if (groups.HasFlag(ClipAttributeKinds.Keying))
            target.VideoKey = source.VideoKey;

        if (groups.HasFlag(ClipAttributeKinds.Transitions))
        {
            if (video)
            {
                target.VideoTransition = source.VideoTransition;
                target.VideoTransitionEasing = source.VideoTransitionEasing;
                target.VideoTransitionSoftness = source.VideoTransitionSoftness;
                target.VideoFadeIn = source.VideoFadeIn * ratio;
                target.VideoFadeOut = source.VideoFadeOut * ratio;
            }
            else
            {
                target.AudioTransition = source.AudioTransition;
                target.AudioFadeIn = source.AudioFadeIn * ratio;
                target.AudioFadeOut = source.AudioFadeOut * ratio;
            }
            target.ClampTransitionsToDuration(target.Duration);
        }
        if (keys is not null)
        {
            target.Keyframes.Clear();
            target.Keyframes.AddRange(keys);
        }
        return true;
    }

    public static bool CanBatch(TimelineClip clip, StackEffectKind kind) =>
        clip.IsAudio == StackEffectRules.IsAudio(kind) &&
        (clip.IsAudio || clip.Title is null || kind == StackEffectKind.DropShadow) &&
        (!clip.IsAdjustmentLayer || kind != StackEffectKind.DropShadow);

    /// <summary>Changes every matching instance for Set/Toggle/Remove.
    /// ReplaceKind removes all instances of that kind and creates one new
    /// independent instance; SetAmount deliberately clears amount animation.</summary>
    public static bool ApplyBatch(TimelineClip clip, StackEffectKind kind,
        BatchEffectAction action, double amount)
    {
        if (!CanBatch(clip, kind) || !double.IsFinite(amount)) return false;
        var range = StackEffectRules.Range(kind);
        if (amount < range.Min || amount > range.Max)
            throw new ArgumentOutOfRangeException(nameof(amount));

        var matches = clip.EffectStack.Where(e => e.Kind == kind).ToArray();
        switch (action)
        {
            case BatchEffectAction.Add:
                if (clip.EffectStack.Count >= StackEffectRules.MaxPerClip) return false;
                clip.EffectStack.Add(StackEffectRules.Create(kind) with { Amount = amount });
                return true;
            case BatchEffectAction.ReplaceKind:
                if (matches.Length == 0 && clip.EffectStack.Count >= StackEffectRules.MaxPerClip)
                    return false;
                clip.EffectStack.RemoveAll(e => e.Kind == kind);
                clip.EffectStack.Add(StackEffectRules.Create(kind) with { Amount = amount });
                return true;
            case BatchEffectAction.SetAmount:
                var changedAmount = false;
                for (var i = 0; i < clip.EffectStack.Count; i++)
                {
                    var effect = clip.EffectStack[i];
                    if (effect.Kind != kind) continue;
                    var next = effect with
                    {
                        Amount = amount,
                        AmountKeys = Array.Empty<StackAmountKeyframe>(), AmountEndpoints=null
                    };
                    if (next == effect || (effect.Amount == amount &&
                        (effect.AmountKeys?.Count ?? 0) == 0)) continue;
                    clip.EffectStack[i] = next;
                    changedAmount = true;
                }
                return changedAmount;
            case BatchEffectAction.Enable:
            case BatchEffectAction.Disable:
                var enable = action == BatchEffectAction.Enable;
                var changedEnabled = false;
                for (var i = 0; i < clip.EffectStack.Count; i++)
                {
                    var effect = clip.EffectStack[i];
                    if (effect.Kind != kind || effect.Enabled == enable) continue;
                    clip.EffectStack[i] = effect with { Enabled = enable };
                    changedEnabled = true;
                }
                return changedEnabled;
            case BatchEffectAction.Remove:
                return clip.EffectStack.RemoveAll(effect => effect.Kind == kind) > 0;
            default:
                return false;
        }
    }
}
