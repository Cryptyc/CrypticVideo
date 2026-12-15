using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private readonly ScrubSnapshotCache _scrubSnapshots = new();
    private long _scrubIntermediateEpoch;
    private ScrubSnapshotCache.Key ScrubKey() => new(_project, _project.ActiveSequenceId,
        _revision, _proxies.Revision, _proxyMode, _viewerBypassEffects,
        _viewerBypassClipId, _viewerBypassSequenceId, _scrubIntermediateEpoch);

    private RenderSequence CaptureScrubSequence(bool transportRequest)
    {
        if (!transportRequest || _pendingEdit is not null || _liveTimelineDirty ||
            _loadingProject || _replayingEdit)
        {
            _scrubSnapshots.Clear();
            return CapturePreviewSequence();
        }
        return _scrubSnapshots.Get(ScrubKey(), CapturePreviewSequence, ScrubKey);
    }
}
