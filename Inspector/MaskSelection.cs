using CrypticVideo.Models;

namespace CrypticVideo.Inspector;

/// <summary>
/// Which mask, polygon vertex and tracking target the user is working with.
/// The editor owns it: the viewer's mask overlay edits the same mask and
/// picks vertices, and the choice must survive the inspector being rebuilt
/// by undo or track changes.
/// </summary>
internal sealed class MaskSelection
{
    /// <summary>The active mask's id; the clip's first mask is used when it is unset or gone.</summary>
    public string? MaskId { get; set; }

    /// <summary>The selected vertex of a roto polygon.</summary>
    public int Vertex { get; set; }

    /// <summary>The clip that "Follow movement" and "Pin to subject" animate.</summary>
    public string? MotionTargetId { get; set; }

    public ClipMask? MaskOf(TimelineClip? clip) =>
        clip is null ? null :
        clip.Masks.FirstOrDefault(m => m.Id == MaskId) ?? clip.Masks.FirstOrDefault();
}
