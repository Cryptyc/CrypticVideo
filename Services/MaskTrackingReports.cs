using System.Runtime.CompilerServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Session-only diagnostic data. A report belongs to the exact
/// immutable mask value and source-analysis request; edited or replaced
/// masks, undo snapshots, changed source files and project/sequence changes
/// cannot accidentally display confidence from unrelated analysis.</summary>
internal static class MaskTrackingReports
{
    private sealed record Entry(MaskGeometry.AnalysisRequest Request,
        MaskMotionTracker.TrackingReport Report);
    private static readonly ConditionalWeakTable<ClipMask,Entry> Entries=new();

    internal static void Set(ClipMask mask,MaskGeometry.AnalysisRequest request,
        MaskMotionTracker.TrackingReport report)
    {
        Entries.Remove(mask);
        Entries.Add(mask,new(request,report));
    }

    internal static MaskMotionTracker.TrackingReport? Get(ClipMask? mask,EditorProject project)
    {
        if(mask is null || !Entries.TryGetValue(mask,out var entry) || !entry.Request.Current(project))
            return null;
        return entry.Report;
    }

    // Called during viewer painting: avoid repeated file stats on each
    // displayed frame. The inspector checks full source identity on sync.
    internal static MaskMotionTracker.TrackingReport? GetValidated(ClipMask? mask,EditorProject project) =>
        Get(mask,project);
}
