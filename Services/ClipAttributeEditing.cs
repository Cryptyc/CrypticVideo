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

internal sealed record ClipAttributeSnapshot(string SourceName, TimelineClip Values)
{
    public static ClipAttributeSnapshot Capture(TimelineClip source)
    {
        var copy = source.Copy(source.Start, source.Duration, source.SourceIn);
        // Record instances are immutable, but their automation collections
        // can be mutable. Snapshot those too, not just the outer list.
        copy.EffectStack.Clear();
        copy.EffectStack.AddRange(source.EffectStack.Select(effect =>
            effect with { AmountKeys = effect.AmountKeys?.ToArray() }));
        return new ClipAttributeSnapshot(source.Name, copy);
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
        ClipAttributeSnapshot snapshot, TimelineClip target) =>
        snapshot.Values.IsAudio == target.IsAudio
            ? Available(snapshot.Values) & Available(target)
            : Available(snapshot.Values) & Available(target) & ClipAttributeKinds.Audio;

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

        ClipMask[]? masks = null;
        if (groups.HasFlag(ClipAttributeKinds.Masks))
        {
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
            if (masks.Any(mask => !ClipMask.IsValid(mask, target.Duration)))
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
                    }).ToArray()
                }).ToArray();
            if (effects.Length > StackEffectRules.MaxPerClip ||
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
            ReplaceKeys(source, target, ratio, property =>
                property is ClipKeyframeProperty.Rotation or
                    ClipKeyframeProperty.Zoom or ClipKeyframeProperty.PositionX or
                    ClipKeyframeProperty.PositionY);
        }
        if (groups.HasFlag(ClipAttributeKinds.Colour))
        {
            target.EffectPreset = source.EffectPreset;
            target.Grade = source.Grade;
        }
        if (groups.HasFlag(ClipAttributeKinds.Composite))
        {
            target.Opacity = source.Opacity;
            target.BlendMode = source.BlendMode;
            if (source.IsAdjustmentLayer && target.IsAdjustmentLayer)
            {
                target.AdjustmentStrength = source.AdjustmentStrength;
                ReplaceKeys(source, target, ratio,
                    property => property == ClipKeyframeProperty.AdjustmentStrength);
            }
        }
        if (groups.HasFlag(ClipAttributeKinds.Audio))
        {
            target.VolumeDb = source.VolumeDb;
            target.DialogueCleanup = source.DialogueCleanup.DeepCopy();
            ReplaceKeys(source, target, ratio,
                property => property == ClipKeyframeProperty.VolumeDb);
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
        return true;
    }

    private static void ReplaceKeys(TimelineClip from, TimelineClip to,
        double ratio, Func<ClipKeyframeProperty, bool> selected)
    {
        to.Keyframes.RemoveAll(key => selected(key.Property));
        to.Keyframes.AddRange(from.Keyframes.Where(key => selected(key.Property))
            .Select(key => key with
            {
                Time = Math.Clamp(key.Time * ratio, 0, to.Duration)
            }));
        to.Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
    }

    public static bool CanBatch(TimelineClip clip, StackEffectKind kind) =>
        clip.IsAudio == StackEffectRules.IsAudio(kind) &&
        (clip.IsAudio || clip.Title is null);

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
                        AmountKeys = Array.Empty<StackAmountKeyframe>()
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
