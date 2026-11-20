using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// Persistent, contiguous ordered-effect groups. Each effect stores its group
/// identity and its own enabled value before a temporary group bypass so
/// re-enabling a group restores mixed on/off states exactly. All operations
/// participate in the existing clip snapshot undo/redo and project save path.
/// </summary>
internal static class StackEffectGroupEditing
{
    internal static bool CanGroup(TimelineClip clip, IReadOnlyCollection<string> selected)
    {
        if (selected.Count < 2) return false;
        var indices = clip.EffectStack.Select((effect, index) => (effect, index))
            .Where(entry => selected.Contains(entry.effect.Id)).Select(entry => entry.index)
            .OrderBy(index => index).ToArray();
        return indices.Length == selected.Count &&
            indices.Length >= 2 &&
            indices[^1] - indices[0] + 1 == indices.Length &&
            indices.All(index => string.IsNullOrEmpty(clip.EffectStack[index].GroupId));
    }

    internal static bool Group(TimelineClip clip, IReadOnlyCollection<string> selected)
    {
        if (!CanGroup(clip, selected)) return false;
        var groupId = Guid.NewGuid().ToString("N");
        var count = clip.EffectStack.Select(e => e.GroupId).Where(x => x.Length > 0)
            .Distinct(StringComparer.Ordinal).Count();
        var name = $"Group {count + 1}";
        for (var index = 0; index < clip.EffectStack.Count; index++)
        {
            var effect = clip.EffectStack[index];
            if (!selected.Contains(effect.Id)) continue;
            clip.EffectStack[index] = effect with
            {
                GroupId = groupId, GroupName = name,
                GroupEnabledBeforeBypass = null
            };
        }
        return true;
    }

    internal static bool IsBypassed(TimelineClip clip, string groupId) =>
        !string.IsNullOrEmpty(groupId) && clip.EffectStack.Any(effect =>
            effect.GroupId == groupId && effect.GroupEnabledBeforeBypass.HasValue);

    internal static bool ToggleBypass(TimelineClip clip, string groupId)
    {
        if (string.IsNullOrEmpty(groupId) ||
            !clip.EffectStack.Any(effect => effect.GroupId == groupId))
            return false;
        var bypassed = IsBypassed(clip, groupId);
        for (var index = 0; index < clip.EffectStack.Count; index++)
        {
            var effect = clip.EffectStack[index];
            if (effect.GroupId != groupId) continue;
            clip.EffectStack[index] = bypassed
                ? effect with
                {
                    Enabled = effect.GroupEnabledBeforeBypass ?? effect.Enabled,
                    GroupEnabledBeforeBypass = null
                }
                : effect with
                {
                    GroupEnabledBeforeBypass = effect.Enabled,
                    Enabled = false
                };
        }
        return true;
    }

    internal static bool Ungroup(TimelineClip clip, string groupId)
    {
        if (string.IsNullOrEmpty(groupId)) return false;
        var changed = false;
        for (var index = 0; index < clip.EffectStack.Count; index++)
        {
            var effect = clip.EffectStack[index];
            if (effect.GroupId != groupId) continue;
            clip.EffectStack[index] = effect with
            {
                Enabled = effect.GroupEnabledBeforeBypass ?? effect.Enabled,
                GroupEnabledBeforeBypass = null,
                GroupId = "", GroupName = ""
            };
            changed = true;
        }
        return changed;
    }

    internal static bool Rename(TimelineClip clip, string groupId, string name)
    {
        name = (name ?? "").Trim();
        if (groupId.Length == 0 || name.Length is < 1 or > 48 ||
            !clip.EffectStack.Any(e => e.GroupId == groupId)) return false;
        for (var index = 0; index < clip.EffectStack.Count; index++)
        {
            var effect = clip.EffectStack[index];
            if (effect.GroupId == groupId)
                clip.EffectStack[index] = effect with { GroupName = name };
        }
        return true;
    }

    /// <summary>Move an entire group past the adjacent effect/group without
    /// splitting either unit. Group metadata never changes on reordering.</summary>
    internal static bool Move(TimelineClip clip, string groupId, int direction)
    {
        if (string.IsNullOrEmpty(groupId) || direction is not (-1 or 1))
            return false;
        var items = clip.EffectStack;
        var start = items.FindIndex(e => e.GroupId == groupId);
        if (start < 0) return false;
        var end = start;
        while (end + 1 < items.Count && items[end + 1].GroupId == groupId)
            end++;
        // Reject invalid, noncontiguous group membership rather than moving
        // only half of the group.
        if (items.Skip(end + 1).Any(e => e.GroupId == groupId)) return false;
        var neighborStart = direction < 0 ? start - 1 : end + 1;
        if (neighborStart < 0 || neighborStart >= items.Count) return false;
        var adjacentId = items[neighborStart].GroupId;
        var blockStart = neighborStart;
        var blockEnd = neighborStart;
        if (adjacentId.Length > 0)
        {
            while (blockStart > 0 && items[blockStart - 1].GroupId == adjacentId)
                blockStart--;
            while (blockEnd + 1 < items.Count && items[blockEnd + 1].GroupId == adjacentId)
                blockEnd++;
        }
        var current = items.GetRange(start, end - start + 1);
        var adjacent = items.GetRange(blockStart, blockEnd - blockStart + 1);
        var from = Math.Min(start, blockStart);
        var count = current.Count + adjacent.Count;
        items.RemoveRange(from, count);
        items.InsertRange(from, direction < 0
            ? current.Concat(adjacent) : adjacent.Concat(current));
        return true;
    }
}
