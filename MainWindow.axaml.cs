using System.Runtime.InteropServices;
using System.Text.Json;
using System.Globalization;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Controls;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow : Window
{
    private EditorProject _project = new();
    private TimelineEditHistory _editHistory = new();
    private TimelineState? _pendingEdit;
    private TimelineClipState[] _clipClipboard = Array.Empty<TimelineClipState>();
    private bool _replayingEdit;
    private readonly DispatcherTimer _effectHistoryTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private string? _projectPath;
    private readonly ProjectEditState _projectEditState = new();
    private bool _dirty => _projectEditState.IsDirty;
    private double _pendingEditPlayhead;
    private string? _pendingEditPrimary;
    private bool _liveTimelineDirty;
    private bool _liveTimelineRefreshQueued;
    private bool _loadingProject;
    private bool _allowClose;
    private bool _closeDialogActive;
    private long _revision => _projectEditState.RenderRevision;
    private long _documentRevision => _projectEditState.DocumentRevision;
    private long _lastAutosavedRevision => _projectEditState.LastAutosavedRevision;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly DispatcherTimer _autosaveTimer = new() { Interval = TimeSpan.FromSeconds(45) };
    private RecoverySession? _recoverySession;
    private bool _handledCrashRecoveryPrompt;
    private readonly Dictionary<string, Control> _panels = new();
    private readonly Dictionary<string, Window> _floating = new();
    private ListBox? _mediaList;
    private TextBox? _mediaSearchBox;
    private Border? _mediaDropFrame;
    private string _mediaSearch = "";
    private readonly SemaphoreSlim _importGate = new(1, 1);
    private PointerPressedEventArgs? _mediaDragPress;
    private MediaAsset? _mediaDragAsset;
    private Point _mediaDragOrigin;
    private TextBlock? _mediaCount;
    private CancellationTokenSource? _effectRefreshCancellation;
    private bool _updatingEffects;
    private TextBlock? _viewerTimecode;
    private TextBlock? _viewerDetail;
    private bool _swapped;
    private readonly FfmpegTimelinePreviewPlayer _compositePlayer = new();
    private DeliveryWindow? _deliveryWindow;
    private readonly ProxyMediaService _proxies = new();
    private readonly CompositeStillCache _stillCache = new();
    private readonly BackgroundPreviewCache _renderCache = new();
    private readonly DispatcherTimer _renderCacheDebounce = new()
        { Interval = TimeSpan.FromMilliseconds(320) };
    private Button? _renderCacheButton;
    private int _lastCachePlaybackTile = -1;
    private ProxyMode _proxyMode = ProxyMode.Auto;
    private Button? _proxyButton;
    private Button? _rebuildProxyButton;
    private ProxyUpdate? _lastProxyUpdate;
    private PreviewDecodeMode _decodeMode;
    private readonly TimelineMediaCache _timelineMediaCache = new();
    private WriteableBitmap? _previewBitmap;
    private Image? _viewerImage;
    private TextBlock? _previewPlaceholder;
    private Button? _viewerPlayButton;
    private Button? _gpuDecodeButton;
    private Button? _previewQualityButton;
    private PreviewResolutionMode _previewResolutionMode = PreviewEngine2Settings.Load();
    private CancellationTokenSource? _seekCancellation;
    // At most one native still-render process per editor. Cancelled scrubs
    // release this slot before the newest request starts FFmpeg.
    private readonly SemaphoreSlim _stillDecodeGate = new(1, 1);
    private string _previewBackendLabel = "Composite preview";
    private bool _seekBurstActive;
    private int _seekBurstStartFrame = -1;
    private int _seekBurstEndFrame = -1;
    private long _seekBurstRevision = -1;
    private int _seekBurstProxyRevision = -1;
    // PR 4: one live demand-driven FFmpeg decoder per scrub window. Its
    // target may change repeatedly without relaunching the filter graph.
    private ScrubDecoderSession? _scrubDecoderSession;
    private CancellationTokenSource? _reverseScrubWarmCancellation;
    private int _previousScrubFrame = -1;
    private long _previousScrubRevision = -1;
    private int _previousScrubProxyRevision = -1;
    private string? _previousScrubSequenceId;
    private int _lastPlaybackUiFrame = -1;
    private int _activePlaybackGeneration = -1;
    // A playback generation renders an immutable clip/effect graph. Its
    // frames must never be cached under a newer project revision.
    private long _activePlaybackRevision = -1;
    // Which video compositor of the active generation may present frames
    // (see FfmpegTimelinePreviewPlayer.ReplaceVideoGraph).
    private int _activePlaybackVideoGraph;
    // The snapshot whose audio is playing, and its lazily computed
    // PlaybackAudioIdentity. Video-only edits keep this audio running.
    private RenderSequence? _activePlaybackSequence;
    private string? _activePlaybackAudioIdentity;
    private RenderSequence? _activePlaybackVideoSequence;
    // Render Diagnostics timings: edit → first fresh playback frame, and
    // paused seek → displayed still frame.
    private bool _playbackVideoStale;
    private long _playbackEditStamp;
    // MarkDirty skipped the render-cache refresh for a live GPU edit made
    // during playback; PausePlayback schedules it.
    private bool _renderCacheDeferredForLiveGpu;
    private bool _playbackEditKeptAudio;
    private long _stillSeekStamp;
    private bool _stillSeekCacheHit;
    private bool _timelineScrubbing;
    private long _scrubInspectorUpdatedAt;
    private bool _playingRequested;
    private int _gpuQualityStartSerial;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        UiErrorGuard.Reported += OnUiActionFailed;
        _editorSettings = EditorPreferences.Load();
        Timeline.ThumbnailMode = _editorSettings.Thumbnails;
        InitializeRenderCache();
        _decodeMode = PlaybackPreferences.Load();
        _compositePlayer.ResolutionMode = _previewResolutionMode;
        _proxyMode = ProxyPreferences.Load();
        _proxies.SetEnabled(_proxyMode == ProxyMode.Auto);
        _proxies.Changed += progress => Dispatcher.UIThread.Post(() =>
        {
            if (_closing) return;
            _lastProxyUpdate = progress;
            UpdateProxyButton();
            if (progress.State == ProxyState.Ready)
            {
                if (_gpuCompositePlan is not null &&
                    _gpuCompositeProxyRevision != _proxies.Revision)
                {
                    var wasGpuFirst = _activeGpuFirstPlayback;
                    _activeGpuFirstPlayback = false;
                    _ = StopGpuCompositingAsync();
                    if (wasGpuFirst && _playingRequested) PlayCurrentSegment();
                }
                _stillCache.Clear();
                CancelRenderCachePlanning();
                _renderCache.InvalidateManualPlan();
                RequestRenderCacheSchedule();
                Timeline.InvalidateVisual(); // Filmstrips switch source path too.
                if (!_playingRequested) QueueStillPreview();
                SetStatus($"Editing proxy ready: {progress.Name}. Future preview seeks use it.");
            }
            else if (progress.State == ProxyState.Failed)
                SetStatus($"Proxy generation failed for {progress.Name}: {progress.Error}. Original media remains available.");
        });
        Timeline.Project = _project;
        Timeline.MediaCache = _timelineMediaCache;
        Timeline.ProxyVideoLookup = media => _proxies.GetReadyProxy(media);
        _timelineMediaCache.Updated += () =>
        {
            if (!_closing) Timeline.InvalidateVisual();
        };
        _timelineMediaCache.ConsumersUpdated += consumers =>
        {
            if (!_closing) Timeline.InvalidateMediaConsumers(consumers);
        };
        TimelineScroll.ScrollChanged += (_, _) => UpdateTimelineViewport();
        TimelineScroll.SizeChanged += (_, _) => UpdateTimelineViewport();
        SizeChanged += (_, _) => ConstrainDockDimensionsToClient();
        Timeline.SelectionChanged += OnTimelineSelectionChanged;
        Timeline.KeyframeActivated += (property, time) =>
        {
            if (_inspector is not null) _inspector.Keyframes.ActiveProperty = property;
            Timeline.ActiveKeyframeProperty = property;
            SeekTo(time);
        };
        Timeline.PlayheadChanged += OnTimelineSeek;
        Timeline.ScrubStarted += BeginTimelineScrub;
        Timeline.ScrubCompleted += EndTimelineScrub;
        Timeline.ContextCommand += command =>
        {
            if (command == "RenderInPlace") RenderInPlace_Click(null, new RoutedEventArgs());
            else if (command == "ManagePrerenders") PreRenderStatus_Click(null, new RoutedEventArgs());
            else TimelineContextCommand(command);
        };
        Timeline.MediaDropped += OnMediaDropped;
        Timeline.ExplorerFilesDropped += (paths, track, time) =>
            _ = AddExplorerFilesToTimelineAsync(paths, track, time);
        Timeline.EditStarting += BeginEdit;
        Timeline.EditCompleted += CommitEdit;
        Timeline.ClipMoved += OnTimelineGeometryChanged;
        Timeline.AnimationDragChanged += clip =>
        {
            _stillCache.Clear();
            _inspector?.Keyframes.InvalidateCurve();
            QueueEffectRefresh(clip);
        };
        Timeline.MediaDropStarting += BeginEdit;
        Timeline.ZoomChanged += (anchor, offset) => ApplyTimelineZoom(
            _project.ZoomPixelsPerSecond, anchor, offset);
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, ExplorerDragOver);
        DragDrop.AddDragLeaveHandler(this, (_, _) => SetExplorerDropHighlight(false));
        DragDrop.AddDropHandler(this, ExplorerDrop);
        _compositePlayer.FrameReady += frame =>
        {
            var submitted = RendererProfiler.Enabled
                ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            return Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (submitted != 0)
                    RendererProfiler.Observe("UI dispatch wait",
                        System.Diagnostics.Stopwatch.GetElapsedTime(submitted).TotalMilliseconds);
                DisplayFrame(frame);
            }).GetTask();
        };
        _compositePlayer.GpuFrameDeadlineDue += (generation, time, deadline) =>
            Dispatcher.UIThread.InvokeAsync<Task<bool>>(() =>
                PresentGpuFirstFrameAsync(generation, time, deadline)).GetTask().Unwrap();
        _compositePlayer.RollingSoftwareFrameSkipped += (generation,time) =>
            Dispatcher.UIThread.InvokeAsync(() =>
            {
                if(_closing || !_playingRequested || generation!=_activePlaybackGeneration ||
                    generation!=_compositePlayer.Generation || _activePlaybackRevision!=_revision ||
                    _embeddedHdr is not {} hdr || hdr.Covers(time))return;
                hdr.HideForSoftware(time);
                _project.PlayheadSeconds=time;
                ObserveVoiceoverPlaybackFrame(time);
                Timeline.ShowPlayhead();
                UpdateTimecode();
            }).GetTask();
        _compositePlayer.SegmentFinished += (generation, end) =>
            Dispatcher.UIThread.Post(() => OnSegmentFinished(generation, end));
        _compositePlayer.PlaybackFailed += (generation, message) =>
            Dispatcher.UIThread.Post(() => OnPlaybackFailure(generation, message));
        _compositePlayer.AudioLevels += (generation, left, right) =>
            Dispatcher.UIThread.Post(() => UpdateAudioMeters(generation, left, right));
        _compositePlayer.BusLevels += (generation, peaks) =>
            Dispatcher.UIThread.Post(() => UpdateBusMeters(generation, peaks));
        _compositePlayer.AudioTelemetry += (generation, snapshot) =>
            Dispatcher.UIThread.Post(() => UpdateAudioWorkspaceTelemetry(generation, snapshot));
        Timeline.TrackMuteChanged += (track, value) =>
            UpdateTrackMix(track, settings => settings with { Mute = value });
        Timeline.TrackSoloChanged += (track, value) =>
            UpdateTrackMix(track, settings => settings with { Solo = value });
        Timeline.TrackLockChanged += ToggleTrackLock;
        Timeline.TrackTargetChanged += (track, value) => ChangeProfessionalTrackPolicy(track, target: value);
        Timeline.TrackSyncLockChanged += (track, value) => ChangeProfessionalTrackPolicy(track, sync: value);
        Timeline.MarkerEditRequested += marker => _ = RenameMarkerAsync(marker);
        Timeline.ReviewCommentRequested += OpenReviewNote;
        Timeline.SequenceClipOpened += OpenNestedSequence;
        Timeline.EditRejected += SetStatus;
        _reverseTimer.Tick += (_, _) => AdvanceReverseShuttle();
        _compositePlayer.BackendChanged += (generation, backend, fallbackReason) =>
            Dispatcher.UIThread.Post(() => OnVideoBackendChanged(generation, backend, fallbackReason));
        _compositePlayer.PlaybackTelemetry += (generation, sample) =>
            Dispatcher.UIThread.Post(() => OnPlaybackTelemetry(generation, sample));
        AttachProjectEvents(_project);
        _panels["media"] = BuildMediaPanel();
        _panels["effects"] = BuildEffectsPanel();
        _panels["color"] = BuildColorWorkspacePanel();
        _panels["scopes"] = BuildVideoScopesPanel();
        _panels["audio"] = BuildAudioWorkspacePanel();
        _panels["audio-analysis"] = BuildAudioAnalysisPanel();
        _panels["viewer"] = BuildViewerPanel();
        _panels["inspector"] = BuildInspectorPanel();
        Timeline.EffectDropped += OnTimelineEffectDropped;
        // The hovered-panel maximise shortcut also works on the timeline.
        TimelinePanel.PointerEntered += (_, _) => _keyboardHoveredPanelKey = "timeline";
        DockAll();
        UpdateEffectsWorkspaceButtons();
        RefreshSequencePicker();
        Timeline.Refresh();
        UpdateTimelineViewport();
        UpdateTimecode();
        UpdateInspector();
        UpdateProjectTitle();
        UpdateProfessionalShortcutHints();
        // Preview/tunnel frame-step bindings before timeline children can
        // consume arrow keys. Other editor shortcuts keep normal bubbling.
        AddHandler(InputElement.KeyDownEvent, MainWindow_FrameStepKeyDown,
            RoutingStrategies.Tunnel);
        KeyDown += MainWindow_KeyDown;
        Closing += MainWindow_Closing;
        try { _recoverySession = RecoveryJournal.Start(_projectPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticsLog.Write("Crash-session journal initialization failed", ex);
        }
        Opened += async (_, _) =>
        {
            RestoreStartupWorkspace();
            await RunProjectReplacementAsync(async _ =>
            {
                await TryRestoreCrashedSessionAsync();
                if (!_closing && _projectPath is null && !_dirty && !_handledCrashRecoveryPrompt)
                    await TryRecoverUntitledAsync();
            }, confirm: false, requireClean: true);
        };
        _autosaveTimer.Tick += async (_, _) => await AutosaveAsync();
        _autosaveTimer.Start();
        _effectHistoryTimer.Tick += (_, _) =>
        {
            _effectHistoryTimer.Stop();
            CommitEdit();
        };
        Closed += (_, _) =>
        {
            _closing = true;
            _clipIntermediateCancel?.Cancel();
            _nativeCachePlaybackCancel?.Cancel();
            ReleaseClipIntermediates();
            _audioStemExport?.Cancel();
            CancelProjectResourceJobs();
            _matchFrameCancel?.Cancel();
            _ = CleanupVstAudioPreviewAsync();
            _autosaveTimer.Stop();
            _effectHistoryTimer.Stop();
            RecoveryJournal.Finish(_recoverySession);
            StopReverseShuttle();
            SetExplorerDropHighlight(false);
            _seekCancellation?.Cancel();
            _reverseScrubWarmCancellation?.Cancel();
            _effectRefreshCancellation?.Cancel();
            _maskTrackingCancellation?.Cancel();
        _reframeCancellation?.Cancel();
            _stabilizationCancellation?.Cancel();
            _mediaOperationCancellation?.Cancel();
            _mediaIngestCancellation?.Cancel();
            _mediaIngestWindow?.Close();
            _smartEditCancellation?.Cancel();
            _smartEditWindow?.Close();
            CancelKeyColorPicker();
            CloseMulticamMonitor();
            _mixerRefreshCancellation?.Cancel();
            _sourceWindow?.Close();
            _reviewPackageCancellation?.Cancel();
            _reviewWindow?.Close();
            // Owned timeline must close with the editor. _closing is already
            // set, so its Closed handler won't attempt to redock UI during
            // application teardown.
            _timelineWindow?.Close();
            _beatCancellation?.Cancel();
            _beatWindow?.Close();
            _colourMatchCancellation?.Cancel();
            _colourMatchWindow?.Close();
            _activityWindow?.Close();
            _rendererDiagnosticsWindow?.Close();
            _resourceMonitorWindow?.Close();
            if (_d3dInteropPreview is not null)
                _ = _d3dInteropPreview.StopAsync();
            if (_nativeGpuSurface is not null)
                _ = _nativeGpuSurface.StopAsync();
            if (_gpuCompositeSurface is not null)
                _ = StopGpuCompositingAsync();
            _motionTemplateWindow?.Close();
            _effectPresetsWindow?.Close();
        _transitionLibraryWindow?.Close();
        _deliveryWindow?.CloseForOwner();
            _deliveryWindow = null;
            _compositePlayer.Dispose();
            _renderCacheDebounce.Stop();
            _manualCachePoll.Stop();
            CancelRenderCachePlanning();
            _renderCache.Dispose();
            _proxies.Dispose();
            _stillCache.Clear();
            _timelineMediaCache.Dispose();
            ClearHighFidelityStill(releaseMemory: true);
            _previewBitmap?.Dispose();
            _viewerComparison?.Dispose();
        };
    }


    // A project is an editable snapshot, not a packaged video file.
    // Keep collection hooks on the active model so Open/New cannot leave
    // detached event handlers watching the previous project's collections.
    private void AttachProjectEvents(EditorProject project)
    {
        // Subscribe the indexes before synchronous view observers so a
        // collection callback cannot read the previous spatial/asset snapshot.
        _ = TimelineClipIndex.For(project);
        _ = TimelineMediaLookup.For(project.Media);
        project.Clips.CollectionChanged += ProjectClipsChanged;
        project.Media.CollectionChanged += ProjectMediaChanged;
    }

    private void DetachProjectEvents(EditorProject project)
    {
        _scrubSnapshots.Clear();
        CloseMulticamMonitor();
        project.Clips.CollectionChanged -= ProjectClipsChanged;
        project.Media.CollectionChanged -= ProjectMediaChanged;
    }

    private void ProjectClipsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // A restore replaces every clip one at a time; the views are
        // refreshed once it has finished (see RestoreTimelineState).
        if (_replayingEdit || _pendingEdit is not null) return;
        RefreshClipViews();
        RefreshReviewWorkspace();
        MarkDirty();
    }

    private void RefreshClipViews()
    {
        Timeline.Refresh();
        UpdateInspector();
        RefreshCaptionWorkspace();
    }

    /// <summary>
    /// Put a captured timeline state back without refreshing the views for
    /// each clip it restores. Halfway through, the project has only some of
    /// its clips, and panels can still be built for the old track list, so
    /// callers refresh once afterwards.
    /// </summary>
    private void RestoreTimelineState(TimelineState state, bool restoreSelection = false)
    {
        _replayingEdit = true;
        try
        {
            state.Restore(_project);
            if (restoreSelection) Timeline.SelectClips(state.Selection);
        }
        finally { _replayingEdit = false; }
    }

    private void ProjectMediaChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Reset)
        {
            _dialogueAnalysisCancellation?.Cancel();
            if (!_applyingSourceReplacement)
            {
                if (e.Action == NotifyCollectionChangedAction.Reset) _sourceHistory.Clear();
                else if (e.OldItems is not null)
                    foreach (var old in e.OldItems.OfType<MediaAsset>()) _sourceHistory.ForgetAsset(old.Id);
            }
        }
        RefreshMediaBin();
        _sourceWindow?.RefreshMediaSources();
        Timeline.Refresh();
        _proxies.Queue(_project.Media);
        MarkDirty();
        if (!_replayingEdit && e.Action == NotifyCollectionChangedAction.Add && e.NewItems is not null)
            QueueAutomaticMediaSearch(e.NewItems.OfType<MediaAsset>());
    }

    private void MarkDocumentDirty()
    {
        if (_loadingProject || _closing) return;
        _projectEditState.Changed(render: false);
        UpdateProjectTitle();
    }

    private void MarkDirty() => MarkDirtyCore(null);

    private void MarkDirtyCore(TimelineEditImpact? impact)
    {
        if (_loadingProject || _closing) return;
        var previous = _revision;
        _projectEditState.Changed(render: true);
        UpdateProjectTitle();
        var selective = impact is { CanReuseStills: true } &&
            !_liveTimelineDirty && !_playingRequested ? impact : null;
        if (selective is not null)
            _stillCache.AdvanceRevision(previous, _revision, _proxies.Revision,
                _project.SequenceSettings.FrameRate, selective);
        else _stillCache.Clear();
        RefreshRenderAfterEdit(selective);
    }

    // Live edits are speculative until CommitEdit. Cancel stale work now
    // and coalesce expensive graph/cache publication to one dispatcher pass.
    private void MarkLiveTimelineDirty()
    {
        if (_pendingEdit is null) { MarkDirty(); return; }
        _liveTimelineDirty = true;
        _seekCancellation?.Cancel();
        _seekBurstActive = false;
        _stillCache.Clear();
        if (_liveTimelineRefreshQueued) return;
        _liveTimelineRefreshQueued = true;
        _projectEditState.InvalidateRender();
        Dispatcher.UIThread.Post(() =>
        {
            if (!_liveTimelineRefreshQueued) return;
            _liveTimelineRefreshQueued = false;
            if (!_closing && _pendingEdit is not null) RefreshRenderAfterEdit();
        }, DispatcherPriority.Background);
    }

    private void RefreshRenderAfterEdit(TimelineEditImpact? selective = null)
    {
        if (_clipIntermediates.Count != 0)
        {
            // Reconcile against the canonical edit, not temporary FX bypass.
            // Compatible static clips keep their rendered source interval.
            _ = ApplyClipIntermediates(CapturePreviewSequence(canonical: true));
            InvalidateRenderCacheStills();
        }
        CancelRenderCachePlanning();
        var activeSequence = _project.ActiveSequence;
        var normalizedRegions = ManualPrerenderRange.Normalize(activeSequence.PrerenderRegions,
            activeSequence.DurationSeconds, activeSequence.Settings.FrameRate);
        // Normalization is a runtime projection, not a destructive model
        // mutation. A cancelled trim or undo can restore the original range.
        if (_renderCache.Enabled && !_renderCache.ManualRanges.SequenceEqual(normalizedRegions))
            _renderCache.SetManualRanges(normalizedRegions);
        _renderCache.InvalidateManualPlan(selective, activeSequence.Settings.FrameRate);
        // Captured first: a rejected GPU live edit stops GPU-first playback
        // itself, and that playback must still be restarted below.
        var wasPlaying = _playingRequested && _activePlaybackGeneration >= 0;
        // A shader-parameter-only GPU edit swaps an immutable plan on a
        // frame boundary without reopening decoders or restarting audio.
        // Structural/audio/unsupported edits still invalidate native output.
        _gpuAdvancedPreparationCancel?.Cancel();
        var liveGpuUpdate = TryApplyGpuLiveEdit();
        if (!liveGpuUpdate)
            InvalidateGpuPlanForEdit();
        // Keep the background FFmpeg render cache from competing with the
        // native GPU while a compatible live edit is being played. Pausing
        // schedules the content-addressed refresh with the new fingerprint.
        if (!liveGpuUpdate || !_playingRequested)
            RequestRenderCacheSchedule();
        else
            _renderCacheDeferredForLiveGpu = true;
        // Some editing commands mutate the render graph without going through
        // the clip inspector. Never keep playing a snapshot from before an
        // edit: it would show stale effects and run against old audio settings.
        // A video-only edit keeps the audio running and replaces only the
        // video compositor once the edit settles.
        if (wasPlaying && !liveGpuUpdate)
        {
            InvalidatePlaybackForEdit();
            ScheduleCompositeRefresh();
        }
    }

    private void UpdateProjectTitle()
    {
        var name = _project.ProjectName;
        var marker = _dirty ? " *" : "";
        Title = $"CrypticVideo — {name}{marker}";
        ProjectTitleLabel.Text = $"{name}{marker}  /  {_project.ActiveSequence.Name}";
    }

    private static FilePickerFileType ProjectPickerType() =>
        new("CrypticVideo Project") { Patterns = new[] { "*.crypticvideo" } };

    private async void SaveProject_Click(object? sender, RoutedEventArgs e) =>
        await SaveProjectAsync(choosePath: false);

    private async void SaveAsProject_Click(object? sender, RoutedEventArgs e) =>
        await SaveProjectAsync(choosePath: true);

    private async Task<bool> SaveProjectAsync(bool choosePath)
    {
        var savingProject = _project;
        var previousPath = _projectPath;
        var path = previousPath;
        if (choosePath || path is null)
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save CrypticVideo project",
                DefaultExtension = "crypticvideo",
                SuggestedFileName = (Path.GetFileNameWithoutExtension(_projectPath) ??
                    (_project.ProjectName == "Untitled Project" ? "Untitled" : _project.ProjectName)) +
                    ProjectFileService.Extension,
                FileTypeChoices = new[] { ProjectPickerType() },
                ShowOverwritePrompt = true
            });
            path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (!path.EndsWith(ProjectFileService.Extension, StringComparison.OrdinalIgnoreCase))
                path += ProjectFileService.Extension;
        }

        await _saveGate.WaitAsync();
        try
        {
            if (!ReferenceEquals(savingProject, _project)) return false;
            if (_effectHistoryTimer.IsEnabled) CommitEdit();
            if (_pendingEdit is not null)
            {
                SetStatus("Finish the active timeline edit before saving.");
                return false;
            }
            // All mutable editor state is captured on the UI thread before I/O.
            var document = ProjectFileService.Capture(_project, path!, _swapped,
                WorkspaceGrid.ColumnDefinitions[0].Width.Value,
                WorkspaceGrid.ColumnDefinitions[4].Width.Value);
            document.ProjectName = Path.GetFileNameWithoutExtension(path!);
            var savedRevision = _documentRevision;
            var savedFingerprint = ProjectSaveFingerprint.Of(document);
            await ProjectFileService.SaveAsync(document, path!);
            if (!ReferenceEquals(savingProject, _project)) return false;
            _projectEditState.Saved(savedRevision, savedFingerprint);
            _projectPath = path;
            _project.ProjectName = document.ProjectName;
            if (_pendingEdit is null) ReconcileSavedState();
            // Save As is a copy: never delete recovery data for the original
            // saved project. Only clear the old untitled autosave or the
            // current project's recovered sidecar.
            if (previousPath is null ||
                string.Equals(previousPath, path, StringComparison.OrdinalIgnoreCase))
                RemoveAutosave(previousPath);
            RemoveAutosave(path);
            RefreshRecoveryJournal();
            DiagnosticsLog.Write("Project saved: " + path);
            UpdateProjectTitle();
            RememberRecentProject(path!);
            SetStatus($"Project saved: {path}");
            return true;
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Save failed", ex.Message);
            SetStatus($"Could not save project: {ex.Message}", isError: true);
            DiagnosticsLog.Write("Save project failed", ex);
            return false;
        }
        finally { _saveGate.Release(); }
    }

    private async void OpenProject_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open CrypticVideo project", AllowMultiple = false,
            FileTypeFilter = new[] { ProjectPickerType() }
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null) await OpenProjectWithConfirmationAsync(path);
    }

    private async void NewProject_Click(object? sender, RoutedEventArgs e)
    {
        await RunProjectReplacementAsync(async stamp =>
        {
            await ReplaceProjectUnderGatesAsync(stamp, () =>
            {
                var discard = _dirty;
                ApplyProject(new EditorProject(), null, false, 310, 290, isRecovery: false);
                if (discard) RemoveAutosave(stamp.Path);
                RefreshRecoveryJournal();
                SetStatus("New project created.");
            });
        });
    }

    // Existing operation tokens are captured when each project job begins,
    // rather than acquiring a fresh project token at process launch.
    private void CancelProjectResourceJobs()
    {
        CancelIntelligentMediaJobs();
        _matchFrameCancel?.Cancel();
        _captionTranscription?.Cancel();
        _professionalTranscriptCancellation?.Cancel();
        _dialogueAnalysisCancellation?.Cancel();
        _maskTrackingCancellation?.Cancel();
        _reframeCancellation?.Cancel();
        _stabilizationCancellation?.Cancel();
        _mediaOperationCancellation?.Cancel();
        _mediaIngestCancellation?.Cancel();
        _smartEditCancellation?.Cancel();
        _beatCancellation?.Cancel();
        _colourMatchCancellation?.Cancel();
        _reviewPackageCancellation?.Cancel();
    }

    private async Task<ProjectReplacementStamp?> ConfirmReplacementAsync()
    {
        if (_closing) return null;
        // Dirty publication is deferred until the gesture commits.
        if (_effectHistoryTimer.IsEnabled) CommitEdit();
        if (_pendingEdit is not null)
        {
            SetStatus("Finish the active timeline edit before closing or replacing the project.");
            return null;
        }
        var confirmed = CaptureReplacement();
        if (!_dirty) return confirmed;
        var answer = await AskAsync("Unsaved changes",
            "Save your changes before replacing this project?", "Save", "Discard", "Cancel");
        if (!ReplacementCurrent(confirmed)) return null;
        if (answer == "Save")
        {
            if (!await SaveProjectAsync(choosePath: false) || _closing ||
                !ReferenceEquals(confirmed.Project, _project) || _dirty || _pendingEdit is not null ||
                confirmed.Revision != _documentRevision) return null;
            // Save As may legitimately have assigned a path to an untitled project.
            return CaptureReplacement();
        }
        return answer == "Discard" ? confirmed : null;
    }

    private async Task OpenProjectPathAsync(string path, ProjectReplacementStamp stamp)
    {
        try
        {
            var readPath = path;
            var recovered = false;
            var autosave = ProjectFileService.AutosavePath(path);
            if (File.Exists(autosave) &&
                File.GetLastWriteTimeUtc(autosave) > File.GetLastWriteTimeUtc(path))
            {
                var answer = await AskAsync("Autosave available",
                    "A newer autosave was found for this project. Recover it or open the last saved version?",
                    "Recover", "Open saved", "Cancel");
                if (answer == "Cancel") return;
                if (answer == "Recover") { readPath = autosave; recovered = true; }
            }

            ProjectFile data;
            try
            {
                data = await ProjectFileService.ReadAsync(readPath);
            }
            catch (Exception failure) when (failure is IOException or InvalidDataException
                or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                DiagnosticsLog.Write("Project open failed; offering valid recovery", failure);
                var candidate = await OfferRecoveryFallbackAsync(path, failure.Message);
                if (candidate is null) return;
                readPath = candidate.Value.Path;
                data = candidate.Value.Document;
                recovered = true;
            }
            var loaded = ProjectFileService.ToModel(data, readPath);

            // Do not discard the currently open project until the new one has
            // been parsed and validated (including every clip/media reference).
            if (!await ReplaceProjectUnderGatesAsync(stamp, () =>
            {
                var discard = _dirty;
                ApplyProject(loaded, path, data.MediaInspectorSwapped,
                    data.LeftDockWidth, data.RightDockWidth, recovered);
                // Do not delete the autosave just selected as the recovery
                // source, nor discard the old sidecar before a successful swap.
                if (discard && !(recovered && string.Equals(stamp.Path, path, StringComparison.OrdinalIgnoreCase)))
                    RemoveAutosave(stamp.Path);
                RefreshRecoveryJournal();
            })) return;

            RememberRecentProject(path);
            var repaired = await ReportLoadRepairsAsync(data, readPath);
            var missing = loaded.Media.Where(m => m.IsMissing).ToArray();
            if (missing.Length > 0)
                await ShowMissingMediaWarningAsync(missing);
            var integrity = ProjectIntegrityService.Check(loaded);
            DiagnosticsLog.Write("Opened project integrity: " +
                ProjectIntegrityService.Summarize(integrity));
            if (repaired)
                SetStatus($"Opened {loaded.ProjectName}: {RepairSummary(data)} while opening. " +
                    "Save to keep the repairs, or Save As to keep the original file.");
            else SetStatus(recovered
                ? $"Recovered autosave for {loaded.ProjectName}. Save to keep the recovered changes."
                : missing.Length > 0
                    ? $"Opened {loaded.ProjectName}: {missing.Length} source(s) missing. Use Find missing for a folder, or Relink an individual file."
                    : $"Opened project: {path}");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Unable to open project", ex.Message);
            SetStatus($"Open failed: {ex.Message}", isError: true);
            DiagnosticsLog.Write("Open project failed", ex);
        }
    }

    private void ApplyProject(EditorProject loaded, string? path, bool swapped,
        double leftWidth, double rightWidth, bool isRecovery)
    {
        _maskTrackingCancellation?.Cancel();
        _reframeCancellation?.Cancel();
        _effectHistoryTimer.Stop();
        _pendingEdit = null;
        _liveTimelineDirty = false;
        _liveTimelineRefreshQueued = false;
        _editHistory.Clear();
        _sequenceHistories.Clear();
        _sourceHistory.Clear();
        _editHistory = new TimelineEditHistory();
        _clipClipboard = Array.Empty<TimelineClipState>();
        _attributeClipboard = null;
        _loadingProject = true;
        try
        {
            // Native hardware resources are tied to the previous project's
            // single-source video. Hide/release them before project swap.
            _ = StopNativeGpuVideoAsync();
            _gpuAdvancedPreparationCancel?.Cancel();
            _ = StopGpuCompositingAsync();
            PausePlayback();
            _seekCancellation?.Cancel();
            _effectRefreshCancellation?.Cancel();
            CancelProjectResourceJobs();
            _proxies.ResetProject();
            DetachProjectEvents(_project);
            _project = loaded;
            _stillCache.Clear();
            SyncHdrControls();
            _stabilizationCancellation?.Cancel();
            CancelRenderCachePlanning();
            _renderCache.ResetProject();
            RestoreSavedPrerenderRegions();
            _lastCachePlaybackTile = -1;
            _videoScopes?.Reset();
            _lastScopeFrame = -1;
            ResetAudioWorkspaceTelemetry();
            _timelineMediaCache.Clear();
            _proxies.SetPortableProjectDirectory(path);
            _proxies.Queue(loaded.Media);
            _projectPath = path;
            Timeline.Project = loaded;
            AttachProjectEvents(loaded);
            Timeline.ClearSelection();
            ResetMediaManagement();
            _mediaSearch = "";
            if (_mediaSearchBox is not null) _mediaSearchBox.Text = "";
            _swapped = swapped;
            ApplyFittedDockDimensions(leftWidth, rightWidth);
            RebuildTrackDependentPanels();
            RefreshSequencePicker();
            RefreshMediaBin();
            Timeline.Refresh();
            UpdateInspector();
            UpdateTimecode();
            RefreshCaptionWorkspace();
        RefreshReviewWorkspace();
            _sourceWindow?.Refresh();
            _projectEditState.Replace(isRecovery);
            if (!isRecovery && path is not null)
            {
                try { _projectEditState.SetSavedFingerprint(CaptureSaveFingerprint()); }
                catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
                { DiagnosticsLog.Write("Could not initialize saved-state fingerprint", ex); }
            }
            UpdateProjectTitle();
            QueueStillPreview();
        }
        finally { _loadingProject = false; }
        RequestRenderCacheSchedule();
    }

    private async Task TryRecoverUntitledAsync()
    {
        var path = ProjectFileService.UntitledAutosavePath;
        if (!File.Exists(path) || _projectPath is not null || _dirty) return;
        var stamp = CaptureReplacement();
        var answer = await AskAsync("Recover unsaved project",
            "A previous unsaved project was recovered from the autosave folder. Restore it?",
            "Recover", "Discard");
        if (!ReplacementCurrent(stamp)) return;
        if (answer != "Recover")
        {
            if (answer == "Discard") RemoveAutosave(null);
            return;
        }
        try
        {
            var data = await ProjectFileService.ReadAsync(path);
            var loaded = ProjectFileService.ToModel(data, path);
            if (!await ReplaceProjectUnderGatesAsync(stamp, () =>
            {
                ApplyProject(loaded, null, data.MediaInspectorSwapped,
                    data.LeftDockWidth, data.RightDockWidth, isRecovery: true);
                RefreshRecoveryJournal();
            })) return;
            var repaired = await ReportLoadRepairsAsync(data, path);
            var missing = loaded.Media.Where(m => m.IsMissing).ToArray();
            if (missing.Length > 0) await ShowMissingMediaWarningAsync(missing);
            SetStatus("Recovered an unsaved project" + (repaired ? $" ({RepairSummary(data)})" : "") +
                ". Use Save As to keep it permanently.");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Autosave recovery failed", ex.Message);
            DiagnosticsLog.Write("Untitled autosave recovery failed", ex);
        }
    }

    private async Task AutosaveAsync()
    {
        if (_closing || _pendingEdit is not null || !_dirty || _documentRevision == _lastAutosavedRevision) return;
        if (!_saveGate.Wait(0)) return;
        try
        {
            var path = ProjectFileService.AutosavePath(_projectPath);
            var snapshot = ProjectFileService.Capture(_project, path, _swapped,
                WorkspaceGrid.ColumnDefinitions[0].Width.Value,
                WorkspaceGrid.ColumnDefinitions[4].Width.Value);
            var version = _documentRevision;
            await ProjectFileService.SaveAsync(snapshot, path);
            _projectEditState.Autosaved(version);
            if (!_dirty && _pendingEdit is null) RemoveAutosave(_projectPath);
            RefreshRecoveryJournal();
        }
        catch (Exception ex)
        {
            SetStatus($"Autosave failed: {ex.Message}", isError: true);
            DiagnosticsLog.Write("Autosave failed", ex);
        }
        finally { _saveGate.Release(); }
    }

    private static void RemoveAutosave(string? projectPath)
    {
        try
        {
            var path = ProjectFileService.AutosavePath(projectPath);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { /* Autosave is best-effort; never fail a successful main save. */ }
        catch (UnauthorizedAccessException) { }
    }

    private async Task ShowMissingMediaWarningAsync(MediaAsset[] missing)
    {
        var names = string.Join("\n", missing.Take(8).Select(m => "• " + m.FilePath));
        if (missing.Length > 8) names += $"\n… plus {missing.Length - 8} other source(s)";
        await ShowMessageAsync("Missing media",
            $"{missing.Length} source file(s) are missing. Timeline edits and effects are retained.\n\n" +
            names + "\n\nUse Find missing to scan a replacement folder, or select an offline item and click Relink.");
    }

    private async void RelinkMedia_Click(object? sender, RoutedEventArgs e)
    {
        var original = SelectedCurrentMedia();
        if (original is null || !original.IsMissing)
        {
            SetStatus("Select a missing (orange) media item to relink.");
            return;
        }
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Locate missing media: {original.Name}", AllowMultiple = false
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var stamp = MediaSourceFileStamp.Capture(path);
            var probed = await FfmpegMediaService.ProbeAsync(path);
            await MediaLibraryService.VerifyEquivalentRecordingAsync(original, probed, stamp);
            if (!_project.Media.Contains(original) || !original.IsMissing || !stamp.Matches(probed.FilePath))
                throw new InvalidOperationException("Source or destination changed during relink.");
            // Include every inactive sequence and multicam reference when
            // validating replacements; keep the original stable media ID,
            // bin, tags, rating and notes.
            var longestUsed = MediaLibraryService.RequiredSourceEnd(_project, original);
            if (!MediaLibraryService.IsSuitableReplacement(original,
                    probed, longestUsed))
                throw new InvalidDataException(
                    "The replacement has incompatible streams, dimensions, " +
                    "frame rate or insufficient duration for an existing edit.");
            if (_project.Media.Any(asset => asset.Id != original.Id &&
                string.Equals(asset.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(
                    "This replacement file is already imported under another media ID.");
            var updated = MediaLibraryService.WithRelinkedFile(original, probed);
            if (MediaSourceTransaction.Problem(_project, original, updated) is { } problem)
                throw new InvalidOperationException(problem);
            if (MediaSourceTransaction.RecordingChanged(original, updated) &&
                _project.Sequences.SelectMany(s => s.Clips).Any(c => c.MediaId == original.Id &&
                    SourceProcessingService.HasSampledAnalysis(c.DialogueCleanup)))
            {
                var answer = await AskAsync("Relink unverified recording",
                    "This file has not been verified as the original recording. Relinking will clear sampled dialogue analysis and incompatible history.",
                    "Relink", "Cancel");
                if (answer != "Relink") return;
                if (!_project.Media.Contains(original) || !original.IsMissing || !stamp.Matches(probed.FilePath) ||
                    !MediaLibraryService.IsSuitableReplacement(original, probed,
                        MediaLibraryService.RequiredSourceEnd(_project, original)))
                    throw new InvalidOperationException("Source or destination changed before relink commit.");
                updated = MediaLibraryService.WithRelinkedFile(original, probed);
            }
            if (original.InterchangeUnresolvedTimecode &&
                TimelineInterchangeService.TryRelinkOrigin(original, updated, out var sourceOffset) && sourceOffset > 0)
            {
                var confirm = await AskAsync("Resolve source timecode",
                    $"The recording starts at {updated.SourceTimecode}. Existing EDL edits will be converted from absolute timecode to file-relative positions; record timing is unchanged. Incompatible history will be discarded.",
                    "Relink", "Cancel");
                if (confirm != "Relink") return;
                if (!_project.Media.Contains(original) || !original.IsMissing || !stamp.Matches(probed.FilePath))
                    throw new InvalidOperationException("Source or destination changed before relink commit.");
                updated = MediaLibraryService.WithRelinkedFile(original, probed);
            }
            var result = PublishMediaSourceSwitch(original, updated);
            RefreshAfterMediaSourceSwitch();
            if (_mediaList is not null) _mediaList.SelectedItem = updated;
            QueueStillPreview();
            SetStatus($"Relinked {original.Name} to {path}." + SourceSwitchNotice(result.RemovedHistory, result.InvalidatedAudio));
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Media relink failed", ex);
            await ShowMessageAsync("Relink failed", ex.Message);
        }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        await AskAsync(title, message, "OK");
    }

    private async Task<string> AskAsync(string title, string message, params string[] responses)
    {
        var window = new Window
        {
            Title = title, Width = 550, MinWidth = 400, Height = 250,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false, Background = Brush.Parse("#171B24")
        };
        var text = new TextBlock
        {
            Text = message, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#DCE4F2"), FontSize = 12
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 9, Margin = new Thickness(0, 12, 0, 0)
        };
        foreach (var response in responses)
        {
            var button = new Button { Content = response, MinWidth = 86 };
            button.Click += (_, _) => window.Close(response);
            buttons.Children.Add(button);
        }
        var body = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(18) };
        body.Children.Add(new ScrollViewer { Content = text, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Grid.SetRow(buttons, 1);
        body.Children.Add(buttons);
        window.Content = body;
        return await window.ShowDialog<string>(this) ?? "Cancel";
    }

    private bool _waitingForHdrShutdown;
    private async void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        CancelVoiceoverTake();
        if (_allowClose || (!_dirty && _pendingEdit is null))
        {
            // Mark the editor as shutting down before Avalonia closes
            // owned floating windows, so the detached timeline's Closed
            // handler cannot reattach controls during owner teardown.
            SaveWorkspaceOnExit();
            _closing = true;
            _embeddedHdrPreparation?.Cancel();
            if (_nativeHdrMonitor is not null || _embeddedHdr is not null || !_embeddedHdrRetirement.IsCompleted ||
                !_embeddedHdrPreparationTask.IsCompleted)
            {
                e.Cancel=true;
                if (_waitingForHdrShutdown) return;
                _waitingForHdrShutdown=true;
                try
                {
                    // Do not destroy an HWND while native code still owns it.
                    // If a quarantined driver never returns, an explicitly
                    // confirmed application exit must terminate the process
                    // rather than destroy individual controls underneath it.
                    var embedded=ShutdownEmbeddedHdrAsync();
                    var detached=_nativeHdrMonitor?.ShutdownAsync()??Task.CompletedTask;
                    try {await Task.WhenAll(embedded,detached).WaitAsync(TimeSpan.FromSeconds(15));}
                    catch(TimeoutException ex)
                    {
                        DiagnosticsLog.LogIgnored("HDR shutdown exceeded bounded retirement; terminating editor",ex);
                        Environment.Exit(0);
                    }
                }
                finally { _waitingForHdrShutdown=false; }
                _allowClose=true;
                Close();
            }
            return;
        }
        e.Cancel = true;
        if (_closeDialogActive) return;
        _closeDialogActive = true;
        try
        {
            if (await ConfirmReplacementAsync() is not { } stamp) return;
            await ReplaceProjectUnderGatesAsync(stamp, () =>
            {
                if (_dirty) RemoveAutosave(_projectPath);
                _allowClose = true;
                Close();
            });
        }
        finally { _closeDialogActive = false; }
    }

    // Each gesture or toolbar command produces one reversible history item.
    // Project files remain the source of truth for persisted clip geometry;
    // undo is in-memory and intentionally resets when Open/New is used.
    private void OnTimelineSelectionChanged()
    {
        // Undo restores the selection with the clips; the inspector is
        // refreshed once the restore has finished and its panels match.
        if (_replayingEdit) return;
        // Flush the previous clip's slider transaction before switching the
        // inspector to another selection; each clip keeps its own undo step.
        if (_effectHistoryTimer.IsEnabled) CommitEdit();
        if (SelectedClip() is { IsAudio: true } && _inspector is not null)
            _inspector.Keyframes.ActiveProperty = ClipKeyframeProperty.VolumeDb;
        OnViewerSelectionChanged();
        UpdateInspector();
    }

    private void OnTimelineGeometryChanged()
    {
        // Commit before decoding the new still frame, otherwise the old
        // project revision could return a stale cached composite.
        CommitEdit();
        PausePlayback();
        QueueStillPreview();
        UpdateInspector();
    }

    private void BeginEdit()
    {
        if (_replayingEdit || _loadingProject || _closing) return;
        if (_pendingEdit is not null) CommitEdit();
        _scrubSnapshots.Clear();
        _liveTimelineDirty = false;
        _liveTimelineRefreshQueued = false;
        _pendingEditPlayhead = _project.PlayheadSeconds;
        _pendingEditPrimary = Timeline.SelectedClipId;
        _pendingEdit = TimelineState.Capture(_project, Timeline.SelectedClipIds);
    }

    private void BeginEffectEdit()
    {
        if (_pendingEdit is null) BeginEdit();
        _effectHistoryTimer.Stop();
        _effectHistoryTimer.Start();
    }

    private void CommitEdit()
    {
        if (_pendingEdit is null) return;
        var original = _pendingEdit;
        TimelineState current;
        try
        {
            current = TimelineState.Capture(_project, Timeline.SelectedClipIds);
            TimelineEditValidation.Validate(_project, original, current);
        }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        {
            RollbackPendingTimelineEdit();
            DiagnosticsLog.Write("Timeline edit rejected", ex);
            // Abort the calling command too, rather than report success or
            // continue with clip references that rollback just replaced.
            throw new InvalidOperationException("Timeline edit rejected: " + ex.Message, ex);
        }
        PublishTimelineEdit(original, current);
    }

    private void PublishTimelineEdit(TimelineState original, TimelineState current)
    {
        _effectHistoryTimer.Stop();
        _pendingEdit = null;
        _liveTimelineRefreshQueued = false;
        if (_editHistory.Record(original, current))
        {
            ClearProjectRedo();
            TrimProjectHistory();
            PublishTimelineChange(original, current);
        }
        else if (_liveTimelineDirty) RefreshAfterTimelineRollback();
        _liveTimelineDirty = false;
        if (!original.Tracks.SequenceEqual(current.Tracks) ||
            !original.LockedTracks.SequenceEqual(current.LockedTracks)) _sourceWindow?.RefreshTracks();
        RefreshClipViews();
        RefreshReviewWorkspace();
        if (_reviewWindow is not null) UpdateReviewComparison();
    }

    private void PublishTimelineChange(TimelineState before, TimelineState after)
    {
        var impact = TimelineEditImpact.Between(before, after);
        _projectEditState.SetTimelineChange(impact);
        if (impact.RenderChanged) MarkDirtyCore(impact);
        else MarkDocumentDirty();
    }

    private void RollbackPendingTimelineEdit()
    {
        var before = _pendingEdit;
        _pendingEdit = null;
        _liveTimelineRefreshQueued = false;
        _liveTimelineDirty = false;
        _effectHistoryTimer.Stop();
        if (before is null || before.SequenceId != _project.ActiveSequenceId) return;
        PausePlayback();
        RestoreTimelineState(before, restoreSelection: false);
        _replayingEdit = true;
        try { Timeline.SelectClips(before.Selection, _pendingEditPrimary); }
        finally { _replayingEdit = false; }
        _project.PlayheadSeconds = _pendingEditPlayhead;
        // Intermediate effect/drag frames may already have been displayed.
        RefreshAfterTimelineRollback();
    }

    private void RefreshAfterTimelineRollback()
    {
        // Cancel in-flight preview work and advance the render generation
        // without marking the restored document dirty. Otherwise an old
        // speculative frame can be accepted under the pre-edit revision.
        _projectEditState.InvalidateRender();
        _seekCancellation?.Cancel();
        _effectRefreshCancellation?.Cancel();
        _seekBurstActive = false;
        _stillCache.Clear();
        InvalidateGpuPlanForEdit();
        CancelRenderCachePlanning();
        RestoreSavedPrerenderRegions();
        _renderCache.InvalidateManualPlan();
        RequestRenderCacheSchedule();
        RebuildTrackDependentPanels();
        RefreshClipViews();
        RefreshReviewWorkspace();
        _sourceWindow?.RefreshTracks();
        UpdateTimecode();
        QueueStillPreview();
    }

    private void ReplayTimelineHistory(bool redo)
    {
        CommitEdit();
        var current = TimelineState.Capture(_project, Timeline.SelectedClipIds);
        var state = _editHistory.Peek(redo);
        if (state is null) { SetStatus(redo ? "Nothing to redo." : "Nothing to undo."); return; }
        try { TimelineEditValidation.Validate(_project, current, state); }
        catch (InvalidOperationException ex)
        {
            SetStatus("Timeline history blocked: " + ex.Message +
                " Use Edit > Discard blocked timeline history… to recover.");
            return;
        }
        PausePlayback();
        var settingsBefore = _project.SequenceSettings;
        var primary = Timeline.SelectedClipId;
        try { RestoreTimelineState(state, restoreSelection: true); }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        {
            RestoreTimelineState(current, restoreSelection: false);
            _replayingEdit = true;
            try { Timeline.SelectClips(current.Selection, primary); }
            finally { _replayingEdit = false; }
            RefreshAfterTimelineRollback();
            throw;
        }
        _editHistory.Complete(redo, current, state);
        TrimProjectHistory();
        _sourceWindow?.RefreshTracks();
        PublishTimelineChange(current, state);
        if (settingsBefore != _project.SequenceSettings) OnSequenceSettingsChanged();
        RebuildTrackDependentPanels();
        RefreshClipViews();
        RefreshReviewWorkspace();
        QueueStillPreview();
        ReconcileSavedState();
        SetStatus(redo ? "Redid timeline edit." : "Undid timeline edit.");
    }

    private void Undo_Click(object? sender, RoutedEventArgs e) => ReplayProjectHistory(false);

    private void Redo_Click(object? sender, RoutedEventArgs e) => ReplayProjectHistory(true);

    private void ToggleSnapping_Click(object? sender, RoutedEventArgs e)
    {
        Timeline.SnappingEnabled = !Timeline.SnappingEnabled;
        SnapToggleButton.Content = Timeline.SnappingEnabled ? "Snap: On" : "Snap: Off";
        SetStatus(Timeline.SnappingEnabled
            ? "Magnetic snapping enabled (hold Shift during a drag to bypass)."
            : "Magnetic snapping disabled (edits remain frame-aligned).");
    }

    // Shared transaction for timeline, keyboard, source placement, paste and
    // professional trims. Drag gestures retain their own history lifecycle.
    private bool TryTimelineEdit(Func<bool> apply, out string? error)
    {
        error = null;
        if (_replayingEdit || _loadingProject || _closing)
        { error = "Editor is busy."; return false; }
        BeginEdit();
        if (_pendingEdit is not { } before) { error = "Editor is busy."; return false; }
        var primary = Timeline.SelectedClipId;
        bool changed, restored;
        TimelineState? after;
        Exception? failure;
        _replayingEdit = true;
        try
        {
            changed = TimelineEditTransaction.TryApply(_project, before,
                () => Timeline.SelectedClipIds, apply, out after, out failure, out restored);
            if (restored) Timeline.SelectClips(before.Selection, primary);
        }
        finally { _replayingEdit = false; }
        if (!changed)
        {
            _pendingEdit = null;
            _effectHistoryTimer.Stop();
            _liveTimelineRefreshQueued = false;
            _liveTimelineDirty = false;
            if (failure is not null)
            {
                error = failure.Message;
                DiagnosticsLog.Write("Timeline edit rolled back", failure);
            }
            if (restored)
            {
                PausePlayback();
                RefreshAfterTimelineRollback();
            }
            return false;
        }
        PublishTimelineEdit(before, after!);
        return true;
    }

    private void ExecuteTimelineCommand(Func<bool> edit, string success, string failure,
        bool clearSelection = false)
    {
        PausePlayback();
        var changed = TryTimelineEdit(() =>
        {
            if (!edit()) return false;
            if (clearSelection) Timeline.ClearSelection();
            return true;
        }, out var error);
        if (changed) QueueStillPreview();
        SetStatus(changed ? success : error ?? failure);
    }

    private void CopyClips_Click(object? sender, RoutedEventArgs e)
    {
        var clips = TimelineEditing.WithLinkedClips(_project, Timeline.SelectedClipIds);
        _clipClipboard = clips.Select(TimelineClipState.Capture).ToArray();
        SetStatus(_clipClipboard.Length == 0 ? "Select clips to copy." :
            $"Copied {_clipClipboard.Length} clip(s) for pasting in this project.");
    }

    private void PasteClips_Click(object? sender, RoutedEventArgs e)
    {
        if (_clipClipboard.Length == 0) { SetStatus("Copy timeline clips before pasting."); return; }
        if (_clipClipboard.Any(c => _project.LockedTracks[c.TrackIndex]))
        {
            SetStatus("Unlock the destination tracks before pasting clips.");
            return;
        }
        if (_clipClipboard.Any(clip => !string.IsNullOrEmpty(clip.MediaId) &&
            !_project.Media.Any(m => m.Id == clip.MediaId)))
        {
            SetStatus("Copied source media is not available in this project.");
            return;
        }
        if (_clipClipboard.Any(clip =>
            !string.IsNullOrEmpty(clip.MulticamGroupId) &&
            !_project.MulticamGroups.Any(g => g.Id == clip.MulticamGroupId)))
        {
            SetStatus("Multicam cut clips can only be pasted into the sequence " +
                "containing their angle group.");
            return;
        }
        if (_clipClipboard.Any(clip =>
            !string.IsNullOrEmpty(clip.SourceSequenceId) &&
            !_project.CanNest(clip.SourceSequenceId, _project.ActiveSequenceId)))
        {
            SetStatus("Cannot paste a nested clip that would create a reference cycle.");
            return;
        }

        BeginEdit();
        var origin = _clipClipboard.Min(c => c.Start);
        var offset = TimelineEditing.Quantize(_project, _project.PlayheadSeconds) - origin;
        var newGroups = _clipClipboard.Where(c => !string.IsNullOrEmpty(c.LinkGroupId))
            .Select(c => c.LinkGroupId).Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, _ => Guid.NewGuid().ToString("N"));
        var newIds = new List<string>();

        foreach (var state in _clipClipboard)
        {
            var id = Guid.NewGuid().ToString("N");
            var moved = state with
            {
                Id = id,
                LinkGroupId = !string.IsNullOrEmpty(state.LinkGroupId) ?
                    newGroups[state.LinkGroupId] : "",
                Start = Math.Max(0, state.Start + offset)
            };
            _project.Clips.Add(moved.Restore());
            newIds.Add(id);
        }
        Timeline.SelectClips(newIds);
        CommitEdit();
        QueueStillPreview();
        SetStatus($"Pasted {newIds.Count} clip(s) at the playhead, with independent link groups.");
    }

    private void SelectAllClips_Click(object? sender, RoutedEventArgs e)
    {
        Timeline.SelectClips(_project.Clips.Select(c => c.Id));
        SetStatus($"Selected {Timeline.SelectedClipIds.Count} timeline clips.");
    }

    private void RippleDelete_Click(object? sender, RoutedEventArgs e) =>
        ExecuteTimelineCommand(
            () => TimelineEditing.RippleDelete(_project, Timeline.SelectedClipIds.ToArray()),
            "Ripple deleted the selected time range across all tracks.",
            "Select at least one clip before ripple deleting.", clearSelection: true);

    private void LinkClips_Click(object? sender, RoutedEventArgs e) =>
        ExecuteTimelineCommand(
            () => TimelineEditing.Link(_project, Timeline.SelectedClipIds.ToArray()),
            "Linked selected timeline clips.",
            "Select two or more clips (Ctrl+click) to link.");

    private void UnlinkClips_Click(object? sender, RoutedEventArgs e) =>
        ExecuteTimelineCommand(
            () => TimelineEditing.Unlink(_project, Timeline.SelectedClipIds.ToArray()),
            "Unlinked the selected clips.",
            "Select a linked clip to unlink its group.");

    private void SeparateVideoAudio_Click()
    {
        var clickedId = Timeline.SelectedClipId;
        if (clickedId is null) return;
        var separated = false;
        ExecuteTimelineCommand(
            () => separated = TimelineEditing.SeparateVideoAudio(_project, clickedId),
            "Video and audio separated. Move, trim or mute them independently.",
            "Select a video/audio clip on unlocked tracks.");
        // The context menu initially selects the entire link group.
        // Only retain the clicked clip after a successful detachment.
        if (separated)
            Timeline.SelectClips(new[] { clickedId }, clickedId);
    }

    private void UpdateTimelineViewport()
    {
        Timeline.SetViewport(TimelineScroll.Offset.X, TimelineScroll.Viewport.Width,
            TimelineScroll.Offset.Y, TimelineScroll.Viewport.Height);
    }

    private void DockAll()
    {
        LeftDock.Content = null;
        CenterDock.Content = null;
        RightDock.Content = null;
        // The Effects workspace swaps the media browser for the effects
        // browser while leaving the timeline, viewer, and inspector intact.
        // Respect the user's Media ↔ Inspector dock swap as well.
        var browser = _audioWorkspaceVisible ? "audio" :
            _colourWorkspaceVisible ? "color" :
            _effectsBrowserVisible ? "effects" : "media";
        var auxiliary = _audioWorkspaceVisible ? "audio-analysis" :
            _colourWorkspaceVisible ? "scopes" : "inspector";
        SetDock(LeftDock, _swapped ? auxiliary : browser);
        SetDock(CenterDock, "viewer");
        SetDock(RightDock, _swapped ? browser : auxiliary);
    }

    private void SetDock(ContentControl host, string key)
    {
        if (_floating.ContainsKey(key))
        {
            host.Content = MakePlaceholder(key);
            return;
        }
        host.Content = _panels[key];
    }

    private Control MakePlaceholder(string key)
    {
        var restore = new Button { Content = $"Dock {DisplayName(key)}" };
        restore.Click += (_, _) => DockPanel(key);
        return new Border
        {
            Background = EditorTheme.Canvas, BorderBrush = EditorTheme.Border,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7), Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Spacing = 14, Children = { new TextBlock { Text = $"{DisplayName(key)} is floating", Foreground = Brush.Parse("#A7B8D0") }, restore }
            }
        };
    }

    private static string DisplayName(string key) => key switch
    {
        "media" => "Media Bin",
        "effects" => "Effects Browser",
        "color" => "Colour Grading",
        "scopes" => "Video Scopes",
        "audio" => "Audio Mixing Console",
        "audio-analysis" => "Audio Analysis & Automation",
        "viewer" => "Preview Monitor",
        _ => "Clip Effects"
    };

    private void FloatPanel(string key)
    {
        if (_floating.TryGetValue(key, out var existing)) { existing.Activate(); return; }
        // Detach the control from its previous content presenter before reparenting.
        var host = new[] { LeftDock, CenterDock, RightDock }.FirstOrDefault(d => ReferenceEquals(d.Content, _panels[key]));
        if (host is null) return;
        host.Content = MakePlaceholder(key);
        var floating = new Window
        {
            Title = $"CrypticVideo — {DisplayName(key)}",
            Width = key == "viewer" ? 760 : key == "inspector" ? 560 : 440,
            Height = key == "inspector" ? 740 : 550,
            MinWidth = key == "inspector" ? 405 : 280,
            MinHeight = 280, Background = EditorTheme.Canvas,
            Content = _panels[key]
        };
        floating.AddHandler(InputElement.KeyDownEvent, MainWindow_FrameStepKeyDown, RoutingStrategies.Tunnel);
        floating.KeyDown += MainWindow_KeyDown;
        _floating[key] = floating;
        floating.Closed += (_, _) =>
        {
            floating.Content = null;
            _floating.Remove(key);
            DockAll();
        };
        floating.Show(this);
        SetStatus($"{DisplayName(key)} floated. Close the floating window to dock it again.");
    }

    private void DockPanel(string key)
    {
        if (_floating.TryGetValue(key, out var window)) window.Close();
        else DockAll();
    }

    private Border PanelFrame(string key, Control body)
    {
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Height = 44, Background = EditorTheme.Panel
        };
        var name = new TextBlock
        {
            Text = DisplayName(key).ToUpperInvariant(), FontWeight = FontWeight.SemiBold,
            FontSize = 12, Foreground = EditorTheme.Text, Margin = new Thickness(14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var floatButton = new Button
        {
            Content = "↗ Detach", Classes = { "ghost" },
            Margin = new Thickness(0, 5, 9, 5)
        };
        ToolTip.SetTip(floatButton, $"Detach {DisplayName(key)} to a separate window");
        floatButton.Click += (_, _) => FloatPanel(key);
        Grid.SetColumn(floatButton, 1);
        header.Children.Add(name);
        header.Children.Add(floatButton);
        var stack = new Grid { RowDefinitions = new RowDefinitions("44,*") };
        Grid.SetRow(body, 1);
        stack.Children.Add(header);
        stack.Children.Add(body);
        var frame = new Border
        {
            Background = EditorTheme.Canvas, BorderBrush = EditorTheme.Border,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Child = stack
        };
        frame.PointerEntered += (_, _) => _keyboardHoveredPanelKey = key;
        return frame;
    }

    private Control BuildMediaPanel() => BuildAdvancedMediaPanel();

    private void RefreshMediaBin(string? filter = null) =>
        RefreshAdvancedMediaBin(filter);

    private void AddSelectedMediaToTimeline()
    {
        var asset = SelectedCurrentMedia();
        if (asset is null) { SetStatus("Choose a media file in the bin first."); return; }
        var track = asset.IsStillImage ? 0 :
            asset.HasVideo ? _project.VideoTrackCount - 1 : _project.FirstAudioTrack;
        if (_project.LockedTracks[track] ||
            (_project.IsVideoTrack(track) && asset.HasAudio &&
             _project.LockedTracks[_project.LinkedAudioTrackForVideo(track)]))
        {
            SetStatus("Unlock the destination video/audio tracks before adding media.");
            return;
        }
        BeginEdit();
        var clip = _project.AddLinkedToTimeline(asset, track);
        Timeline.SelectClips(new[] { clip.Id }, clip.Id);
        OnMediaDropped(clip);
    }

    private void AddTitleToTimeline(bool lowerThird)
    {
        var title = lowerThird
            ? new TitleGraphic(Text: "NAME HERE\nRole or description",
                FontSize: 62, OutlineWidth: 2, Layout: TitleLayout.LowerThird)
            : new TitleGraphic();
        if (_project.LockedTracks[0])
        {
            SetStatus("Unlock the top video track before adding a title.");
            return;
        }
        BeginEdit();
        var clip = _project.AddTitle(title, track: 0,
            start: _project.PlayheadSeconds);
        clip.VideoTransition = VideoTransitionKind.Dissolve;
        clip.VideoFadeIn = .35;
        clip.VideoFadeOut = .35;
        Timeline.SelectClips(new[] { clip.Id }, clip.Id);
        CommitEdit();
        SeekTo(clip.Start);
        SetStatus(lowerThird
            ? "Added a 5-second editable lower third on the top video track."
            : "Added a 5-second editable title on the top video track.");
    }

    private Control BuildViewerPanel()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("*,44,56,44") };
        _previewBitmap = new WriteableBitmap(
            new PixelSize(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight),
            new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
        _viewerImage = new Image { Source = _previewBitmap, Stretch = Stretch.Uniform, IsVisible = false };
        _previewPlaceholder = new TextBlock
        {
            Text = "IMPORT MEDIA AND ADD A CLIP TO THE TIMELINE",
            FontSize = 12, Foreground = Brush.Parse("#A9BCD3"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(18)
        };
        var previewSurface = new Grid { Background = Brush.Parse("#080A0E") };
        _hdrViewerSurface=previewSurface;
        previewSurface.Children.Add(_viewerImage);
        previewSurface.Children.Add(_previewPlaceholder);
        // Phase 1: opt-in native D3D11 texture surface, inserted above the
        // existing software image but below editor interaction overlays.
        _viewerComparison = new ViewerComparisonOverlay { IsHitTestVisible = false };
        previewSurface.Children.Add(_viewerComparison);
        _professionalViewerOverlay = new ProfessionalViewerOverlay
        {
            IsHitTestVisible = false,
            CanvasAspect = _project.SequenceSettings.AspectRatio
        };
        previewSurface.Children.Add(_professionalViewerOverlay);
        _viewerTransform = new ViewerTransformOverlay { IsHitTestVisible = false };
        ConfigureViewerTransform();
        previewSurface.Children.Add(_viewerTransform);
        _viewerMotionPath = new KeyframeMotionPath(viewer: true) { IsVisible = false, IsHitTestVisible = false };
        ConfigureViewerMotionPath();
        previewSurface.Children.Add(_viewerMotionPath);
        _maskOverlay = new MaskOverlay();
        ConfigureMaskOverlay();
        previewSurface.Children.Add(_maskOverlay);
        _keyColorPicker = new KeyColorPickerOverlay();
        _keyColorPicker.Picked += (x, y) => _ = SampleKeyColorAsync(x, y);
        previewSurface.Children.Add(_keyColorPicker);
        var preview = new Border
        {
            Background = Brush.Parse("#080A0E"), Margin = new Thickness(12, 12, 12, 0),
            CornerRadius = new CornerRadius(5), ClipToBounds = true, Child = previewSurface
        };
        var viewerTools = BuildViewerInteractionToolbar();
        var transport = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,*"), Margin = new Thickness(12, 9) };
        var back = new Button { Content = "◀", Classes = { "ghost" } }; back.Click += StepBack_Click;
        var play = new Button { Content = "▶", Classes = { "ghost" } }; play.Click += Play_Click;
        _viewerPlayButton = play;
        var next = new Button { Content = "▶|", Classes = { "ghost" } }; next.Click += StepForward_Click;
        _gpuDecodeButton = new Button { Classes = { "ghost" }, HorizontalAlignment = HorizontalAlignment.Left,
            FontSize = 11, MinWidth = 96 };
        _gpuDecodeButton.Click += ToggleGpuDecode_Click;
        ToolTip.SetTip(_gpuDecodeButton,
            "Auto uses CUDA GPU compositing for multi-layer timelines on NVIDIA GPUs, or D3D11 video decoding. Unsupported hardware and effects fall back to the software renderer; audio stays on CPU.");
        UpdateGpuButton();
        _proxyButton = new Button { Classes = { "ghost" }, FontSize = 11, MinWidth = 105 };
        _proxyButton.Click += ToggleProxy_Click;
        ToolTip.SetTip(_proxyButton,
            "Auto builds and uses lightweight proxies for 1080p or larger video. Audio and export always use originals.");
        _rebuildProxyButton = new Button { Classes = { "ghost" },
            Content = "Rebuild", FontSize = 11, MinWidth = 60 };
        _rebuildProxyButton.Click += RebuildProxies_Click;
        ToolTip.SetTip(_rebuildProxyButton,
            "Cancel background jobs, clear cached proxy videos, and regenerate eligible project media.");
        UpdateProxyButton();
        _renderCacheButton = new Button { Classes = { "ghost" },
            FontSize = 11, MinWidth = 92 };
        _renderCacheButton.Click += ToggleRenderCache_Click;
        ToolTip.SetTip(_renderCacheButton,
            "Automatically render nearby six-second previews. Green ruler bars are ready; amber is rendering.");
        UpdateRenderCacheButton();
        var previewSettings = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _previewQualityButton = new Button
        {
            Classes = { "ghost" }, FontSize = 11, MinWidth = 84
        };
        _previewQualityButton.Click += TogglePreviewQuality_Click;
        ToolTip.SetTip(_previewQualityButton,
            "Preview Engine 3.0: Auto adapts realtime quality and refines paused " +
            "frames from original media. Balanced and Full control the native " +
            "GPU resolution cap and paused monitoring fidelity. Performance " +
            "prefers speed. Export quality is unchanged.");
        UpdatePreviewQualityButton();
        previewSettings.Children.Add(_previewQualityButton);
        previewSettings.Children.Add(_gpuDecodeButton);
        InitializeD3D11Interop(previewSurface, previewSettings);
        InitializeNativeGpuVideo(previewSurface, previewSettings);
        InitializeGpuCompositing(previewSurface, previewSettings);
        previewSettings.Children.Add(_proxyButton);
        previewSettings.Children.Add(_rebuildProxyButton);
        previewSettings.Children.Add(_renderCacheButton);
        Grid.SetColumn(back, 1); Grid.SetColumn(play, 2); Grid.SetColumn(next, 3);
        transport.Children.Add(previewSettings);
        transport.Children.Add(back); transport.Children.Add(play); transport.Children.Add(next);
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _viewerTimecode = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 13, Foreground = Brush.Parse("#DCE4F2"), Margin = new Thickness(20, 11) };
        _viewerDetail = new TextBlock { Text = "Live composite • dynamic video + audio tracks • 30 FPS", FontSize = 11, Foreground = Brush.Parse("#A6B8D0"), Margin = new Thickness(20, 11) };
        Grid.SetColumn(_viewerDetail, 1); footer.Children.Add(_viewerTimecode); footer.Children.Add(_viewerDetail);
        Grid.SetRow(viewerTools, 1);
        Grid.SetRow(transport, 2);
        Grid.SetRow(footer, 3);
        root.Children.Add(preview);
        root.Children.Add(viewerTools);
        root.Children.Add(transport);
        root.Children.Add(footer);
        return PanelFrame("viewer", root);
    }

    private TimelineClip? SelectedClip() => Timeline.SelectedClipId is { } id
        ? TimelineClipIndex.For(_project).ById(id) : null;

    // Every editor transport stop/replacement invalidates native HDR
    // before the player retires its generation. The native callback also
    // checks the player's authoritative generation independently.
    private void InvalidateHdrTransportRequests()
    {
        _embeddedHdr?.InvalidateTransport();
        _nativeHdrMonitor?.InvalidateTransport();
    }

    private void StopCompositeTransport()
    {
        InvalidateHdrTransportRequests();
        _compositePlayer.Stop();
    }

    private void StopOutdatedPlayback()
    {
        if (!_playingRequested || _activePlaybackGeneration < 0) return;
        // Keep the transport in Play mode, but stop both the old audio clock
        // and video decoder until they can restart from ONE new graph. Letting
        // the old audio advance while rejecting stale video causes A/V jumps.
        _activePlaybackGeneration = -1;
        _activePlaybackRevision = -1;
        StopCompositeTransport();
        ResetAudioMeters();
        ResetAudioWorkspaceTelemetry();
    }

    private void ScheduleCompositeRefresh()
    {
        _effectRefreshCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _effectRefreshCancellation = cancellation;
        _ = RefreshEffectPreviewAsync(cancellation.Token);
    }

    private void QueueEffectRefresh(TimelineClip changedClip)
    {
        if (_pendingEdit is not null) _liveTimelineDirty = true;
        Timeline.Refresh();
        // Live drag/keyframe callbacks frequently run before CommitEdit
        // advances the project revision. Capture those intermediate values
        // directly, without hiding the GPU preview or resetting the clock.
        if (GpuLiveEditPossible())
        {
            QueueGpuLiveEdit();
            return;
        }
        RefreshEffectsWithoutGpuLiveEdit();
    }

    /// <summary>The established effect refresh: drop native output, hide
    /// the old picture and rebuild the preview from the new graph.</summary>
    private void RefreshEffectsWithoutGpuLiveEdit()
    {
        InvalidateGpuPlanForEdit();
        _seekCancellation?.Cancel();
        _seekBurstActive = false;
        _stillCache.Clear();
        _viewerDisplayedFrameValid = false;
        // An old still is not proof that an edit has taken effect. Hide the
        // old pixels until a frame from the new immutable graph is accepted.
        if (_viewerImage is not null) _viewerImage.IsVisible = false;
        if (_previewPlaceholder is not null)
        {
            _previewPlaceholder.Text = "UPDATING PREVIEW";
            _previewPlaceholder.IsVisible = true;
        }
        SetViewerPreviewFeedback("Refreshing clip effects…");
        UpdateViewerToolButtons();
        InvalidatePlaybackForEdit();
        ScheduleCompositeRefresh();
    }

    /// <summary>
    /// The project changed while playing. Frames of the old graph are
    /// rejected from now on (their revision is stale). When the edit leaves
    /// the preview audio identical, keep the WaveOut device and PCM clock
    /// running; RefreshEffectPreviewAsync then swaps in a new video
    /// compositor. Otherwise stop audio and video together as before, so
    /// old audio settings are never heard against new pictures.
    /// </summary>
    private void InvalidatePlaybackForEdit()
    {
        if (!_playingRequested || _activePlaybackGeneration < 0) return;
        if (_playbackEditStamp == 0)
            _playbackEditStamp = System.Diagnostics.Stopwatch.GetTimestamp();
        if (CanKeepPlaybackAudio())
        {
            _playbackEditKeptAudio = true;
            // Some refreshes (e.g. viewer effect bypass) change the preview
            // graph without bumping the project revision.
            _playbackVideoStale = true;
            return;
        }
        _playbackEditKeptAudio = false;
        StopOutdatedPlayback();
    }

    /// <summary>True when the current project would produce exactly the
    /// audio that the active playback generation is already producing.</summary>
    private bool CanKeepPlaybackAudio()
    {
        // GPU-first audio continuity is managed by TryApplyGpuLiveEdit.
        // VST3 stems remain snapshot-scoped and cannot use this fast path.
        if (_exportReferenceMonitoring || _activeGpuFirstPlayback || _professionalTrimPlaybackEnd.HasValue ||
            !_compositePlayer.IsPlaying || _activePlaybackSequence is not { } playing)
            return false;
        try
        {
            var current = CapturePreviewSequence();
            if (Vst3AudioPreparation.HasStatefulRestoration(current) || Vst3AudioPreparation.HasStatefulRestoration(playing)) return false;
            var hasPlugins = Vst3AudioPreparation.HasEffects(current);
            if (_surroundMonitoring && !hasPlugins) return false;
            if (hasPlugins && !CanStreamVst3Preview(current)) return false;
            _activePlaybackAudioIdentity ??= PlaybackSoundIdentity(playing);
            var identity = PlaybackSoundIdentity(current);
            if (string.Equals(_activePlaybackAudioIdentity, identity, StringComparison.Ordinal))
                return true;
            // A new picture must never be shown against the old audio
            // during the replacement graph's 1.25–2.5 s preparation lead.
            if (!CanRetainPictureForAudioEdit(playing, current)) return false;
            var updated = hasPlugins
                ? _compositePlayer.TryUpdateVst3Audio(current, _activePlaybackGeneration)
                : _compositePlayer.TryUpdateRealtimeAudio(current, _activePlaybackGeneration);
            if (!updated && !_compositePlayer.TryQueueAudioGraphUpdate(current, _activePlaybackGeneration))
                return false;
            _activePlaybackSequence = current;
            _activePlaybackAudioIdentity = identity;
            return true;
        }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        {
            // Offline media or an invalid graph: fall back to a full restart,
            // which reports the problem through the normal playback path.
            DiagnosticsLog.LogIgnored("Playback audio identity", ex);
            return false;
        }
    }

    private static bool CanRetainPictureForAudioEdit(RenderSequence previous, RenderSequence next) =>
        PlaybackVideoIdentity.Of(previous) == PlaybackVideoIdentity.Of(next);

    private string PlaybackSoundIdentity(RenderSequence sequence) =>
        Vst3AudioPreparation.HasEffects(sequence) ? Vst3RealtimePreview.Identity(sequence, _surroundMonitoring) :
            PlaybackAudioIdentity.Of(sequence, _surroundMonitoring);

    /// <summary>Replace only the video compositor of the active generation
    /// with the current project. False when playback must restart.</summary>
    private bool TryReplacePlaybackVideo()
    {
        if (!_playingRequested || _activePlaybackGeneration < 0 ||
            !_compositePlayer.IsPlaying || _professionalTrimPlaybackEnd.HasValue) return false;
        // Already showing this revision (a multicam cut swapped immediately
        // and its debounced refresh arrived afterwards).
        if (!_playbackVideoStale && _activePlaybackRevision == _revision) return true;
        if (!CanKeepPlaybackAudio()) return false;
        var fresh = CapturePreviewSequence();
        // Audio-only edits do not reopen a software video decoder. Use the
        // exact video graph and source identity, not the mutable project model.
        var sameVideo = false;
        try
        {
            sameVideo = _activePlaybackVideoSequence is { } previous &&
                PlaybackVideoIdentity.Of(previous) == PlaybackVideoIdentity.Of(fresh);
        }
        catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
        {
            DiagnosticsLog.LogIgnored("Playback video identity", ex);
        }
        if (!sameVideo)
        {
            if (!_compositePlayer.ReplaceVideoGraph(fresh, _project.PlayheadSeconds,
                    out var videoGraph)) return false;
            _activePlaybackVideoGraph = videoGraph;
        }
        _activePlaybackVideoSequence = fresh;
        _activePlaybackRevision = _revision;
        _playbackVideoStale = false;
        return true;
    }

    private async Task RefreshEffectPreviewAsync(CancellationToken token)
    {
        try
        {
            // Coalesce rapid slider changes without presenting an older graph.
            await Task.Delay(120, token);
            Dispatcher.UIThread.Post(() =>
            {
                if (_closing || token.IsCancellationRequested) return;
                // An edit to an off-playhead clip can still affect a later
                // frame in this decoder's already-captured playback window.
                // Always refresh the complete sequence, not only when the
                // edited clip intersects the playhead after the debounce.
                if (_playingRequested)
                {
                    // Audio kept running through a video-only edit: swap
                    // the picture only. Anything else restarts both.
                    if (_activePlaybackGeneration >= 0 && !TryReplacePlaybackVideo())
                    {
                        _playbackEditKeptAudio = false;
                        StopOutdatedPlayback();
                    }
                    if (_activePlaybackGeneration < 0) PlayCurrentSegment();
                }
                else QueueStillPreview();
            });
        }
        catch (OperationCanceledException) { }
    }

    private void UpdateTimecode()
    {
        var tc = SequenceTimecode.Format(_project.PlayheadSeconds, _project.SequenceSettings);
        TimelineTimecode.Text = tc;
        if (_viewerTimecode is not null) _viewerTimecode.Text = tc;
    }

    private void SetStatus(string message) => SetStatus(message, false);

    private void SetStatus(string message, bool isError)
    {
        StatusText.Text = message;
        ToolTip.SetTip(StatusText, message);
        _editorActivity.Add(message, DateTimeOffset.Now, isError);
    }

    /// <summary>
    /// A UI action failed but the editor kept running (see UiErrorGuard).
    /// Roll back any half-finished timeline edit instead of recording a
    /// partially executed action as an intentional undo step.
    /// </summary>
    private void OnUiActionFailed(string action, Exception error)
    {
        if (_closing) return;
        if (_pendingEdit is not null)
        {
            try { RollbackPendingTimelineEdit(); }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
            {
                _pendingEdit = null;
                DiagnosticsLog.Write("Could not roll back the edit of a failed action", ex,
                    includeStack: true);
            }
        }
        SetStatus(UiErrorGuard.Describe(action, error), isError: true);
    }


    private static readonly HashSet<string> AcceptedMediaExtensions =
        MediaFileTypes.Extensions;

    private async void Import_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import video, audio, images and logos",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Video, audio and graphics")
                {
                    Patterns = AcceptedMediaExtensions.Select(extension => "*" + extension).ToArray()
                }
            }
        });
        await ImportMediaPathsAsync(files.Select(file => file.TryGetLocalPath()));
    }

    private void ExplorerDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.DragEffects = DragDropEffects.Copy;
        SetExplorerDropHighlight(true);
        e.Handled = true;
    }

    private void ExplorerDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        // Capture paths synchronously; Avalonia owns/disposes drag data after this event.
        var paths = e.DataTransfer.TryGetFiles()?
            .OfType<IStorageFile>()
            .Select(file => file.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray() ?? Array.Empty<string>();
        SetExplorerDropHighlight(false);
        e.DragEffects = paths.Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        _ = ImportMediaPathsAsync(paths);
    }

    private void SetExplorerDropHighlight(bool active)
    {
        if (_mediaDropFrame is null) return;
        _mediaDropFrame.BorderBrush = Brush.Parse(active ? "#6AA8FA" : "#303848");
        _mediaDropFrame.BorderThickness = active ? new Thickness(2) : new Thickness(1);
    }

    private async Task ImportMediaPathsAsync(IEnumerable<string?> paths)
    {
        var incoming = paths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (incoming.Length == 0) return;
        await _importGate.WaitAsync();
        try
        {
            var imported = 0;
            var warnings = 0;
            var duplicates = 0;
            var failures = new List<string>();
            foreach (var path in incoming)
            {
                if (_closing) break;
                if (!File.Exists(path) || !AcceptedMediaExtensions.Contains(Path.GetExtension(path)))
                {
                    failures.Add($"{Path.GetFileName(path)}: not a supported local media or image file");
                    continue;
                }
                if (_project.Media.Any(asset =>
                    string.Equals(asset.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                {
                    duplicates++;
                    continue;
                }
                try
                {
                    SetStatus($"Importing {Path.GetFileName(path)}…");
                    var asset = await FfmpegMediaService.ProbeAsync(path);
                    if (_closing) break;
                    asset.BinId = SelectedImportBinId();
                    _project.AddImportedMedia(asset);
                    imported++;
                    warnings += MediaIngestService.QuickWarnings(asset).Count;
                }
                catch (Exception ex)
                {
                    failures.Add($"{Path.GetFileName(path)}: {ex.Message}");
                }
            }
            if (_closing) return;
            var summary = $"Imported {imported} media file(s)";
            if (duplicates > 0) summary += $"; {duplicates} already imported";
            if (warnings > 0)
                summary += $"; {warnings} compatibility advisory/advisories — use Inspect / Conform";
            if (failures.Count > 0) summary += $"; {failures.Count} failed — {failures[0]}";
            else summary += ". Drag an asset onto a video or audio track.";
            SetStatus(summary);
        }
        finally
        {
            _importGate.Release();
        }
    }

    private void MediaPointerPressed(MediaAsset asset, Control row, PointerPressedEventArgs e)
    {
        if (_mediaFilterPending || !_project.Media.Contains(asset) || !e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
        _mediaDragAsset = asset;
        _mediaDragOrigin = e.GetPosition(row);
        _mediaDragPress = e;
    }

    private async void MediaPointerMoved(MediaAsset asset, Control row, PointerEventArgs e)
    {
        if (_mediaFilterPending || !_project.Media.Contains(asset)) { ResetMediaDrag(); return; }
        if (_mediaDragAsset != asset || _mediaDragPress is null) return;
        if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
        {
            ResetMediaDrag();
            return;
        }
        var position = e.GetPosition(row);
        if (Math.Abs(position.X - _mediaDragOrigin.X) < 6 &&
            Math.Abs(position.Y - _mediaDragOrigin.Y) < 6)
            return;

        var trigger = _mediaDragPress;
        ResetMediaDrag();
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(MediaDragData.AssetId, asset.Id));
        try
        {
            await DragDrop.DoDragDropAsync(trigger, data, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            SetStatus($"Unable to start media drag: {ex.Message}");
        }
    }

    private void ResetMediaDrag()
    {
        _mediaDragAsset = null;
        _mediaDragPress = null;
    }

    private void OnMediaDropped(TimelineClip clip)
    {
        CommitEdit();
        SeekTo(clip.Start);
        var track = _project.Tracks[clip.TrackIndex].Name;
        SetStatus($"Added {clip.Name} to {track} at {clip.Start:0.000}s.");
    }

    private void Swap_Click(object? sender, RoutedEventArgs e) { _swapped = !_swapped; DockAll(); MarkDirty(); SetStatus("Media bin and inspector dock positions swapped."); }
    private void ResetLayout_Click(object? sender, RoutedEventArgs e)
    {
        DockTimeline();
        foreach (var window in _floating.Values.ToArray()) window.Close();
        _swapped = false;
        var fitted = FitDockDimensions(310, 360, 390);
        _timelineDockHeight = new GridLength(fitted.Timeline);
        EditorRootGrid.RowDefinitions[4].Height = _timelineDockHeight;
        WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(fitted.Left);
        WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(fitted.Right);
        DockAll(); MarkDirty(); SetStatus("Workspace layout reset.");
    }
    private void Demo_Click(object? sender, RoutedEventArgs e)
    {
        if (_project.Clips.Count > 0) { SetStatus("Demo clips can only be loaded into an empty timeline."); return; }
        if (_project.LockedTracks.Any(locked => locked))
        {
            SetStatus("Unlock all tracks before loading the demo sequence.");
            return;
        }
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Opening Shot", TrackIndex = 2, Start = 0, Duration = 8 });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Street Scene", TrackIndex = 2, Start = 8, Duration = 12 });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Cutaway", TrackIndex = 1, Start = 5, Duration = 7 });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Title Overlay", TrackIndex = 0, Start = 2, Duration = 5 });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Background Music", TrackIndex = 3, Start = 0, Duration = 25, IsAudio = true });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Voiceover", TrackIndex = 4, Start = 3, Duration = 14, IsAudio = true });
        SetStatus("Loaded illustration-only demo clips. They are not linked to actual media.");
    }
    private void ZoomIn_Click(object? sender, RoutedEventArgs e) => StepTimelineZoom(1);
    private void ZoomOut_Click(object? sender, RoutedEventArgs e) => StepTimelineZoom(-1);
    private void Split_Click(object? sender, RoutedEventArgs e) =>
        ExecuteTimelineCommand(
            () => TimelineEditing.Split(_project, Timeline.SelectedClipIds.ToArray(), _project.PlayheadSeconds),
            "Split selected clips at the playhead (linked audio/video stays aligned).",
            "Select a clip and position the playhead inside it before splitting.");

    private void Delete_Click(object? sender, RoutedEventArgs e) =>
        ExecuteTimelineCommand(
            () => TimelineEditing.Delete(_project, Timeline.SelectedClipIds.ToArray()),
            "Deleted selected clips (linked clips removed together).",
            "Select one or more clips before deleting.", clearSelection: true);
    // Step in integer frame coordinates instead of repeatedly adding a
    // floating-point frame duration; this stays accurate during long edits.
    private void StepFrame(int direction)
    {
        SeekTo(PreviewFrameConsistency.Step(_project.PlayheadSeconds,
            direction, TimelineClipIndex.For(_project).EndTime(),
            _project.SequenceSettings.FrameRate));
    }

    private void StepBack_Click(object? sender, RoutedEventArgs e) => StepFrame(-1);
    private void StepForward_Click(object? sender, RoutedEventArgs e) => StepFrame(1);
    private void Play_Click(object? sender, RoutedEventArgs e)
    {
        StopReverseShuttle();
        if (_playingRequested) PausePlayback();
        else
        {
            _playingRequested = true;
            SetPlayButtons();
            PlayCurrentSegment();
        }
    }
    private void Export_Click(object? sender, RoutedEventArgs e)
    {
        // Keep the editor active while delivery jobs work from immutable
        // sequence captures. The dialog is modeless and retains the queue
        // when hidden and reopened through File > Export or Ctrl+E.
        _deliveryWindow ??= new DeliveryWindow(
            () => (TimelineRenderService.Capture(_project,
                requirePreparedStabilization: true), _project.ProjectName),
            () => _project.SequenceSettings, _editorSettings.ExportEncoding);
        if (!_deliveryWindow.IsVisible) _deliveryWindow.Show(this);
        _deliveryWindow.Activate();
        SetStatus("Delivery workspace opened. Queue exports and keep editing.");
    }

    private void ViewMenu_Click(object? sender, RoutedEventArgs e) =>
        SetStatus("Use ↗ on any panel to float it. Use Detach Timeline in the " +
            "timeline header or Layout toolbar to move the timeline to another monitor; " +
            "close the floating window to dock it again.");
    private void Help_Click(object? sender, RoutedEventArgs e) => SetStatus("CrypticVideo 0.25 — dedicated audio mixing, track automation, ducking, spectrum and LUFS.");

    private void SetPlayButtons()
    {
        if (_playingRequested) GlobalResourceManager.Shared.ObserveInteractive();
        var symbol = _playingRequested ? "Ⅱ" : "▶";
        TimelinePlayButton.Content = symbol;
        if (_viewerPlayButton is not null) _viewerPlayButton.Content = symbol;
    }

    private void PausePlayback()
    {
        _timelineScrubbing = false;
        _reverseScrubWarmCancellation?.Cancel();
        StopVoiceoverForPause();
        StopReverseShuttle();
        CancelVstAudioPreparation();
        // Explicit pause/seek ends any persistent trim transport. Ordinary
        // Play must not inherit a stale loop range before the dialog ticks.
        _professionalTrimPlaybackStart = null;
        _professionalTrimPlaybackEnd = null;
        _vstLatencyRecoveryRevision = -1;
        _vstPreparedRecoveryRevision = -1;
        var wasPlaying = _playingRequested;
        ClearHighFidelityStill();
        _playingRequested = false;
        _activeGpuFirstPlayback = false;
        _embeddedHdr?.SupersedePausedFrame(_project.PlayheadSeconds);
        _nativeHdrMonitor?.SupersedePausedFrame(_project.PlayheadSeconds);
        // Do not let an earlier coalesced effects refresh restart playback
        // after the user explicitly pauses, seeks, or switches projects.
        _effectRefreshCancellation?.Cancel();
        _activePlaybackGeneration = -1;
        _activePlaybackRevision = -1;
        _activePlaybackSequence = null;
        _activePlaybackAudioIdentity = null;
        _activePlaybackVideoSequence = null;
        _playbackVideoStale = false;
        _playbackEditStamp = 0;
        StopCompositeTransport();
        ResetAudioMeters();
        ResetAudioWorkspaceTelemetry();
        SetPlayButtons();
        if (wasPlaying)
        {
            // No playback telemetry will arrive after pause. Recover any
            // pressure-throttled background cache and release the
            // GPU-first suspension only after the current settled
            // playhead has been replanned.
            // Establish foreground ownership BEFORE resetting pressure.
            // Otherwise clearing a previous throttle could briefly wake an
            // old FFV1 job between pause and replanning.
            CancelRenderCachePlanning();
            _renderCache.SetForegroundDemand(
                interactiveSeek: true, gpuFirstPlayback: false);
            ResetCachePlaybackPressure();
            RequestRenderCacheSchedule();
        }
        if (_renderCacheDeferredForLiveGpu)
        {
            // Live GPU edits during playback skipped the cache refresh.
            _renderCacheDeferredForLiveGpu = false;
            RequestRenderCacheSchedule();
        }
        if (wasPlaying)
        {
            // Continuous video redraws the ruler at a lower cadence.
            // Always commit the exact final playhead when paused.
            UpdateTimecode();
            Timeline.Refresh();
        }
        _lastPlaybackUiFrame = -1;
        _previewBackendLabel = "Composite preview";
    }

    private void SeekTo(double time)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        GlobalResourceManager.Shared.ObserveInteractive();
        PausePlayback();
        _project.PlayheadSeconds = PreviewFrameConsistency.Snap(time,
            TimelineClipIndex.For(_project).EndTime(), _project.SequenceSettings.FrameRate);
        UpdateTimecode();
        Timeline.ShowPlayhead();
        UpdateInspector();
        QueueStillPreview(started);
    }

    private void BeginTimelineScrub()
    {
        if (_closing) return;
        PausePlayback();
        _timelineScrubbing = true;
        _scrubInspectorUpdatedAt = 0;
    }

    private void EndTimelineScrub()
    {
        if (!_timelineScrubbing) return;
        _timelineScrubbing = false;
        _scrubSnapshots.Clear();
        UpdateInspector();
        Timeline.ShowPlayhead();
    }

    private void OnTimelineSeek()
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        GlobalResourceManager.Shared.ObserveInteractive();
        if (!_timelineScrubbing || _playingRequested || _reverseActive)
            BeginTimelineScrub();
        _project.PlayheadSeconds = PreviewFrameConsistency.Snap(
            _project.PlayheadSeconds, TimelineClipIndex.For(_project).EndTime(),
            _project.SequenceSettings.FrameRate);
        UpdateTimecode();
        // Keep animated inspector controls responsive without repeating all
        // workspace/model-to-control synchronization for every pointer event.
        if (_scrubInspectorUpdatedAt == 0 ||
            System.Diagnostics.Stopwatch.GetElapsedTime(_scrubInspectorUpdatedAt).TotalMilliseconds >= 100)
        {
            UpdateInspector();
            _scrubInspectorUpdatedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        QueueStillPreview(started);
    }

    private RenderSequence CapturePreviewSequence() => CapturePreviewSequence(canonical: false);

    private RenderSequence CapturePreviewSequence(bool canonical)
    {
        var source = TimelineRenderService.Capture(_project);
        if (!canonical) source = ApplyViewerEffectBypass(ApplyClipIntermediates(source));
        if (_proxyMode == ProxyMode.Off) return source;
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var media in _project.Media)
        {
            // Existing editing proxies are not guaranteed to preserve
            // PQ/HLG transfer functions or 10-bit samples. Reading an
            // 8-bit transcoded proxy as if it were the original HDR source
            // would produce the wrong monitor and export colours.
            if (media.ColourInfo.Profile != VideoColourSpace.Rec709)
                continue;
            var proxy = _proxies.GetReadyProxy(media);
            if (proxy is not null)
                paths[Path.GetFullPath(media.FilePath)] = proxy;
        }
        if (paths.Count == 0) return source;

        // Proxy substitution must traverse nested sequences too; their
        // leaf inputs remain ordinary media files in the shared project.
        RenderSequence WithProxies(RenderSequence sequence) => sequence with
        {
            Clips = sequence.Clips.Select(clip =>
                clip.NestedSequence is { } child
                    ? clip with { NestedSequence = WithProxies(child) }
                    : !clip.IsAudio && paths.TryGetValue(clip.SourcePath, out var proxy)
                        ? clip with { PreviewVideoPath = proxy }
                        : clip).ToArray()
        };
        return WithProxies(source);
    }

    private void UpdateProxyButton()
    {
        if (_proxyButton is null) return;
        if (_proxyMode == ProxyMode.Off)
        {
            _proxyButton.Content = "Proxy: Off";
            return;
        }
        var eligible = _project.Media.Count(ProxyMediaService.IsEligible);
        var ready = _project.Media.Count(media => _proxies.GetReadyProxy(media) is not null);
        if (_lastProxyUpdate is { State: ProxyState.Building } status)
            _proxyButton.Content = $"Proxy: {status.Fraction:P0}";
        else
            _proxyButton.Content = eligible == 0
                ? "Proxy: Auto" : $"Proxy: {ready}/{eligible}";
    }

    private void ToggleProxy_Click(object? sender, RoutedEventArgs e)
    {
        _proxyMode = _proxyMode == ProxyMode.Auto ? ProxyMode.Off : ProxyMode.Auto;
        _proxies.SetEnabled(_proxyMode == ProxyMode.Auto);
        _lastProxyUpdate = null;
        if (_proxyMode == ProxyMode.Auto) _proxies.Queue(_project.Media);
        UpdateProxyButton();
        // Native plans capture exact proxy paths. Switching proxy mode
        // invalidates that plan before the next playback generation.
        if (_gpuCompositePlan is not null)
            _ = StopGpuCompositingAsync();
        InvalidateRenderCacheStills();
        CancelRenderCachePlanning();
        _renderCache.InvalidateManualPlan();
        RequestRenderCacheSchedule();
        Timeline.InvalidateVisual();
        try { ProxyPreferences.Save(_proxyMode); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"Could not save proxy preference: {ex.Message}");
        }

        if (_playingRequested)
        {
            _activePlaybackGeneration = -1;
            StopCompositeTransport();
            PlayCurrentSegment();
        }
        else QueueStillPreview();

        SetStatus(_proxyMode == ProxyMode.Auto
            ? "Proxy editing enabled. 1080p/4K sources encode in the background."
            : "Proxy editing disabled. Preview uses original media.");
    }

    private async void RebuildProxies_Click(object? sender, RoutedEventArgs e)
    {
        PausePlayback();
        _seekCancellation?.Cancel();
        _stillCache.Clear();
        if (_rebuildProxyButton is not null) _rebuildProxyButton.IsEnabled = false;
        try
        {
            SetStatus("Removing old proxies and canceling background generation…");
            await _proxies.ClearAsync();
            if (_proxyMode == ProxyMode.Auto) _proxies.Queue(_project.Media);
            _lastProxyUpdate = null;
            UpdateProxyButton();
            QueueStillPreview();
            SetStatus("Proxy cache cleared." +
                (_proxyMode == ProxyMode.Auto ? " Regenerating source proxies in the background." : ""));
        }
        catch (Exception ex)
        {
            SetStatus($"Unable to clear proxy cache: {ex.Message}");
        }
        finally
        {
            if (_rebuildProxyButton is not null) _rebuildProxyButton.IsEnabled = true;
        }
    }

    private async void PlayCurrentSegment()
    {
        if (_renderInPlaceHandover)
        {
            _playingRequested = false;
            SetPlayButtons();
            return;
        }
        if (!_playingRequested || _closing) return;
        var qualityStart = ++_gpuQualityStartSerial;
        _seekCancellation?.Cancel();
        try
        {
            // After a full-resolution paused still, restore the selected
            // realtime GPU output BEFORE the audio clock starts. A texture
            // resize during playback would otherwise force an A/V fallback.
            if (_gpuCompositePlan is not null &&
                _gpuCompositeSurface?.IsReady == true)
            {
                _gpuCompositeSurface.ConfigureQuality(
                    (_nativeCachePlayback is not null || _gpuCompositePlan.PreparedByFfmpeg)
                        ? _gpuPreparedMonitorHighQuality
                            ? PreviewResolutionMode.Balanced
                            : PreviewResolutionMode.Performance
                        : _previewResolutionMode,
                    _project.SequenceSettings, paused: false);
                // Some callers (mixer refresh, viewer bypass) restart while a
                // generation is still running. Stop it BEFORE the surface is
                // torn down: otherwise its GPU-first deadlines see an
                // ineligible plan and switch GPU FX off.
                if (_gpuCompositeSurface.NeedsResize && _activePlaybackGeneration >= 0)
                {
                    _activePlaybackGeneration = -1;
                    _activePlaybackRevision = -1;
                    _activeGpuFirstPlayback = false;
                    StopCompositeTransport();
                }
                await _gpuCompositeSurface.ApplyQualityNowAsync();
                if (_closing || !_playingRequested ||
                    qualityStart != _gpuQualityStartSerial)
                    return;
            }
            // The same immutable edit graph supplies native playback and the
            // FFmpeg compatibility/export backend. Audio is always produced
            // by the existing sample-accurate FFmpeg mix on one master clock. It
            // composites every video layer, renders black gaps, and mixes all audio
            // audio (plus legacy embedded audio) without duplication.
            var sequence = CapturePreviewSequence();
            // Keep the snapshot from BEFORE VST3 stems replace its audio, so
            // CanKeepPlaybackAudio still sees that plug-ins are involved.
            var captured = sequence;
            if (_surroundMonitoring) NativeSurroundRouting.Validate(sequence);
            // Both layouts use persistent native workers when graph admission permits.
            var exportReference = _exportReferenceMonitoring && !_professionalTrimPlaybackEnd.HasValue;
            var streamVst3 = !exportReference && CanStreamVst3Preview(sequence);
            if (!ResolveVst3PreviewAudio(ref sequence, streamVst3)) return;
            var playbackStart = _professionalTrimPlaybackStart ?? _project.PlayheadSeconds;
            if (playbackStart >= sequence.DurationSeconds - .001)
            {
                PausePlayback();
                SetStatus("Playback reached the end of the timeline.");
                return;
            }
            _lastPlaybackUiFrame = -1;
            ClearHighFidelityStill(releaseMemory: true);
            // Capture the revision of the graph passed to the compositor.
            // Editing during playback can bump _revision before the old
            // decoder has emitted its last few buffered frames.
            var graphRevision = _revision;
            _activeGpuFirstPlayback = HasEligibleHdrFirstPlan() || HasEligibleGpuFirstPlan();
            var hdrSchedule=HasEligibleHdrFirstPlan()?_embeddedHdr!.CacheSchedule:null;
            INativePreviewSchedule? hybrid=hdrSchedule?.UsesSoftwareFallback==true?hdrSchedule:
                _activeGpuFirstPlayback && _nativeCachePlayback?.UsesSoftwareFallback==true?_nativeCachePlayback:null;
            // Cancel an older graph-fingerprinting task *before* releasing
            // cache pressure or starting the new playback generation. The
            // future debounce does not own this earlier task's completion.
            CancelRenderCachePlanning();
            _renderCacheDebounce.Stop();
            _renderCache.SetForegroundDemand(interactiveSeek: true,
                gpuFirstPlayback: _activeGpuFirstPlayback);
            ResetCachePlaybackPressure();
            // Software playback is itself starting a new decode graph.
            // Keep old speculative cache tiles suspended until the
            // 320 ms debounce publishes a snapshot for this generation.
            _renderCache.SetForegroundDemand(
                interactiveSeek: !_activeGpuFirstPlayback,
                gpuFirstPlayback: _activeGpuFirstPlayback);
            if (_activeGpuFirstPlayback)
            {
                _gpuCompositeSurface?.CancelPendingStillTime();
                RendererProfiler.SetBackend("GPU-first native D3D11VA/HLSL (audio-master)");
                // No parallel FFmpeg video composite, no raw BGRA pipe, and
                // no background preview rendering during GPU-first playback.
                _renderCacheDebounce.Stop();
                CancelRenderCachePlanning();
                _stillCache.Clear();
                _videoScopes?.Reset();
                _lastScopeFrame = -1;
                if (hybrid is null && _viewerImage is not null) _viewerImage.IsVisible = false;
            }
            else
                RequestRenderCacheSchedule();

            InvalidateHdrTransportRequests();
            _activePlaybackGeneration = _compositePlayer.Play(sequence,
                playbackStart, _decodeMode, gpuFirst: _activeGpuFirstPlayback && hybrid is null,
                endAt: _professionalTrimPlaybackEnd, streamVst3: streamVst3,
                loop: _professionalTrimPlaybackEnd.HasValue, rolling: hybrid, surround: _surroundMonitoring, fullAudioHistory: _fullAudioHistory, exportReference: exportReference);
            if (_professionalTrimPlaybackEnd.HasValue)
                _professionalTrimLoopStarted?.Invoke(_activePlaybackGeneration, qualityStart);
            _activePlaybackRevision = graphRevision;
            _activePlaybackVideoGraph = 0;
            _activePlaybackSequence = captured;
            _activePlaybackVideoSequence = captured;
            _activePlaybackAudioIdentity = null;
            _playbackVideoStale = false;
            _previewBackendLabel = hybrid is NativeHdrCachePlayback
                ? "Rolling HDR10 / colour-managed SDR fallback • audio master"
                : hybrid is not null
                ? "Rolling GPU/software • audio master • software only in fallback spans"
                : _activeGpuFirstPlayback
                ? HasEligibleHdrFirstPlan() ? "Native HDR10 • audio master • no CPU video pipe" :
                    "GPU-first • D3D11VA/HLSL • audio master • no CPU video pipe"
                : "Buffering FFmpeg composite preview • continuous audio clock";
            if (_vstPreparedAudio is { RecoveredFrames: > 0 } recovered && ReferenceEquals(sequence, recovered.Sequence))
                _previewBackendLabel += $" • degraded VST3 preview ({recovered.RecoveredFrames / 48d:0.0} ms dry recovery)";
            if (_viewerDetail is not null)
                _viewerDetail.Text = _previewBackendLabel;
            SetStatus(hybrid is not null
                ? "Rolling playback: native spans use timestamp-only video; software decodes fallback spans."
                : _activeGpuFirstPlayback
                ? "GPU-first playback: native GPU frames driven directly by the mixed-audio clock."
                : $"Buffering continuous FFmpeg preview at {_project.PlayheadSeconds:0.00}s…");
        }
        catch (Exception ex)
        {
            PausePlayback();
            SetStatus($"Unable to start composite preview: {ex.Message}");
        }
    }

    private void OnSegmentFinished(int generation, double end)
    {
        if (_closing || !_playingRequested ||
            generation != _activePlaybackGeneration) return;

        _project.PlayheadSeconds = PreviewFrameConsistency.Snap(end,
            _project.ActiveSequence.DurationSeconds, _project.SequenceSettings.FrameRate);
        UpdateTimecode();
        Timeline.Refresh();
        if (_voiceoverRecorder is not null && _voiceoverUsePlayback)
        {
            _ = FinishVoiceoverAsync(!_voiceoverIsPunch ||
                _voiceoverCapturedAtIn is not null);
            return;
        }
        // The player owns all internal FFmpeg windows. This callback occurs
        // after the actual audio output clock reaches the sequence end.
        // Do not restart the player at a window boundary.
        var trimLoop = _professionalTrimLoopEnded;
        PausePlayback();
        trimLoop?.Invoke(generation, end);
        SetStatus(trimLoop is null ? "Playback reached the end of the complete timeline." :
            "Trim loop reached its frame-aligned Out.");
    }

    private void UpdateGpuButton()
    {
        if (_gpuDecodeButton is null) return;
        _gpuDecodeButton.Content = _decodeMode == PreviewDecodeMode.Auto
            ? "GPU: Auto" : "GPU: Off";
    }

    private void ToggleGpuDecode_Click(object? sender, RoutedEventArgs e)
    {
        var next = _decodeMode == PreviewDecodeMode.Auto
            ? PreviewDecodeMode.Software : PreviewDecodeMode.Auto;
        _decodeMode = next;
        if (next == PreviewDecodeMode.Auto)
            {
                FfmpegMediaService.RetryGpuDevices(); // User explicitly asked to try again.
                GpuCompositingSupport.Retry();
            }
        UpdateGpuButton();

        try { PlaybackPreferences.Save(next); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus($"GPU preference could not be saved: {ex.Message}");
        }

        if (_playingRequested)
        {
            // Reopen the active clip at the current playhead with the selected
            // decoder, without losing selection, effects, or edit state.
            _activePlaybackGeneration = -1;
            StopCompositeTransport();
            PlayCurrentSegment();
        }
        else
        {
            QueueStillPreview();
            SetStatus(next == PreviewDecodeMode.Auto
                ? "GPU Auto: trying CUDA layer compositing or D3D11VA decoding where supported."
                : "GPU Off: using FFmpeg software decoding.");
        }
    }

    private void OnVideoBackendChanged(int generation, VideoDecodeBackend backend,
        string? fallbackReason)
    {
        if (_closing || generation != _activePlaybackGeneration) return;
        if (_activeGpuFirstPlayback && (_nativeCachePlayback?.UsesSoftwareFallback == true ||
            _embeddedHdr?.CacheSchedule?.UsesSoftwareFallback==true))
        {
            // Producer runs ahead of presentation. Its software backend
            // notification describes only a fallback span, not the viewer
            // backend for the entire rolling schedule.
            return;
        }
        SetViewerPreviewFeedback(backend switch
        {
            VideoDecodeBackend.CachedPreview => "Playing · cached preview",
            VideoDecodeBackend.CudaCompositing => "Playing · CUDA",
            VideoDecodeBackend.Direct3D11 => "Playing · D3D11",
            _ => "Playing · software FFmpeg"
        });
        if (backend == VideoDecodeBackend.CachedPreview)
        {
            _previewBackendLabel = "Composite • lossless render cache • audio-synced 30 FPS";
            if (_viewerDetail is not null)
                _viewerDetail.Text = _previewBackendLabel;
            SetStatus("Live composite: playing a cached preview segment, with original mixed audio.");
        }
        else if (backend == VideoDecodeBackend.CudaCompositing)
        {
            _previewBackendLabel = "Composite • CUDA GPU layers • audio-synced 30 FPS";
            if (_viewerDetail is not null)
                _viewerDetail.Text = _previewBackendLabel;
            SetStatus("Live composite: CUDA GPU layer blending with FFmpeg effects and mixed audio.");
        }
        else if (backend == VideoDecodeBackend.Direct3D11)
        {
            _previewBackendLabel = "Composite • D3D11 decode • CPU layers • 30 FPS";
            if (_viewerDetail is not null)
                _viewerDetail.Text = _previewBackendLabel;
            SetStatus("Live composite: D3D11VA video decode and FFmpeg software compositing with mixed audio.");
        }
        else
        {
            _previewBackendLabel = "Composite • software decode • audio-synced 30 FPS";
            if (_viewerDetail is not null)
                _viewerDetail.Text = _previewBackendLabel;
            if (!string.IsNullOrEmpty(fallbackReason))
                SetStatus($"GPU acceleration unavailable; continuing in software. {fallbackReason}");
            else
                SetStatus("Live composite: CPU video decoding and mixed audio.");
        }
    }

    private void OnPlaybackTelemetry(int generation, PreviewPlaybackTelemetry sample)
    {
        if (_closing || !_playingRequested || generation != _activePlaybackGeneration ||
            _viewerDetail is null) return;
        GlobalResourceManager.Shared.ObserveInteractive();
        RendererProfiler.ObservePlayback(generation, sample);
        // Reassess the retained still-cache budget once per telemetry tick.
        // GC / system memory pressure may change while the user plays a
        // sequence; a bounded queue alone does not bound the UI still LRU.
        _stillCache.SetCapacity(AdaptivePreviewPolicy.StillCacheFrames());
        UpdateCachePlaybackPressure(sample);
        var observed = sample.Presented + sample.Dropped;
        var percentage = observed == 0 ? 0 : sample.Dropped * 100.0 / observed;
        var cacheMiB = _stillCache.EstimatedBytes / (1024.0 * 1024);
        var quality = _previewResolutionMode == PreviewResolutionMode.Adaptive &&
            _compositePlayer.SlowPreviewWindows >= 2
            ? "Auto→Fast" : _previewResolutionMode.ToString();
        var nativeWorkload = _gpuCompositeSurface?.EstimatedNativeRenderWallMs ?? 0;
        var nativeWorkloadLabel = nativeWorkload > 0
            ? $" • native wall {nativeWorkload:0.0} ms" : "";
        var audioLabel = sample.AudioBackend is null ? "" :
            $" • {sample.AudioBackend} {sample.EndpointLeadMs:0} ms endpoint lead / {sample.AudioQueueMs:0} ms PCM";
        _viewerDetail.Text = _activeGpuFirstPlayback
            ? $"{_previewBackendLabel} • " +
              (HasEligibleHdrFirstPlan() ? $"{_embeddedHdr!.OutputWidth}×{_embeddedHdr.OutputHeight}" :
                  $"{_gpuCompositeSurface?.OutputSize.Width}×{_gpuCompositeSurface?.OutputSize.Height}") +
              $" • dropped {sample.Dropped}/{observed} " +
              $"({percentage:0.0}%) • late {sample.MaximumLatenessMs:0} ms" +
              nativeWorkloadLabel + audioLabel
            : $"{_previewBackendLabel} • {quality} • dropped " +
              $"{sample.Dropped}/{observed} ({percentage:0.0}%) • " +
              $"late {sample.MaximumLatenessMs:0} ms • stills {cacheMiB:0} MiB" + audioLabel;
    }

    private void OnPlaybackFailure(int generation, string error)
    {
        if (_closing || generation != _activePlaybackGeneration) return;
        if (_playingRequested && !_professionalTrimPlaybackEnd.HasValue && AudioGraphHandoff.RequiresRestart(error))
        {
            // Only speculative handoff errors take this path. The replacement
            // primary graph has no pending handoff, so a genuine start/worker
            // failure follows the ordinary error path rather than looping.
            DiagnosticsLog.Write(error);
            StopOutdatedPlayback();
            SetStatus("Restarting audio preview with updated routing…");
            PlayCurrentSegment();
            return;
        }
        if (TryRecoverVstLatency(error)) return;
        if (_professionalTrimPlaybackEnd.HasValue && _professionalTrimLoopFailed is { } loopFailed)
        {
            loopFailed(error);
            SetViewerPreviewFeedback("Trim loop failed · see status bar");
            SetStatus(error);
            return;
        }
        PausePlayback();
        SetViewerPreviewFeedback("Playback failed · see status bar");
        DiagnosticsLog.Write("Preview playback failure: " + error);
        SetStatus($"Preview error: {error}", isError: true);
    }

    private void DisplayFrame(PreviewFrame frame)
    {
        if (_closing || (frame.Generation >= 0 &&
            !PreviewFrameConsistency.AcceptPlayback(frame.Generation,
                _playingRequested, _activePlaybackGeneration,
                _activePlaybackRevision, _revision,
                frame.VideoGraph, _activePlaybackVideoGraph)))
            return;
        // An already-dispatched software still must not repopulate the
        // image, comparison state or scopes after a native handover.
        if (ProfessionalGpuDisplayActive() && _nativeCachePlayback?.UsesSoftwareFallback != true) return;
        if(HasEligibleHdrFirstPlan() && _embeddedHdr is {} hdr)
        {
            if(hdr.Covers(frame.TimelineTime))return;
            // A delayed paused still must not cover a newer cached seek.
            if(frame.Generation<0 && (hdr.Covers(_project.PlayheadSeconds) ||
                PreviewFrameConsistency.FrameAt(frame.TimelineTime,_project.SequenceSettings.FrameRate)!=
                PreviewFrameConsistency.FrameAt(_project.PlayheadSeconds,_project.SequenceSettings.FrameRate)))return;
            hdr.HideForSoftware(frame.TimelineTime);
        }
        if (_previewBitmap is null || _viewerImage is null) return;
        // Return to the fixed, bounded playback bitmap after an earlier
        // full-quality paused frame; never copy 960x540 bytes into a 4K frame.
        // A low-res still of the SAME frame that is already refined (e.g. a
        // still-cache hit on a repeat refresh) must not cover the sharp one.
        var keepRefined = frame.Generation < 0 && RefinedStillCovers(frame.TimelineTime);
        if (!keepRefined && !ReferenceEquals(_viewerImage.Source, _previewBitmap))
            _viewerImage.Source = _previewBitmap;
        using (RendererProfiler.Measure("Avalonia BGRA bitmap copy"))
        using (var framebuffer = _previewBitmap.Lock())
        {
            var rowBytes = FfmpegMediaService.PreviewWidth * 4;
            // Framebuffer.RowBytes is normally tightly packed BGRA. One
            // contiguous memcpy via Marshal.Copy replaces 540 per-row
            // interop calls for each displayed 960x540 frame. Keep a
            // stride-aware fallback for DPI/backends with row padding.
            if (framebuffer.RowBytes == rowBytes)
                Marshal.Copy(frame.Pixels, 0, framebuffer.Address,
                    FfmpegMediaService.FrameByteCount);
            else
                for (var y = 0; y < FfmpegMediaService.PreviewHeight; y++)
                    Marshal.Copy(frame.Pixels, y * rowBytes,
                        IntPtr.Add(framebuffer.Address, y * framebuffer.RowBytes),
                        rowBytes);
        }
        _viewerImage.IsVisible = true;
        if (_previewPlaceholder is not null) _previewPlaceholder.IsVisible = false;
        _viewerImage.InvalidateVisual();
        ObservePreviewLatency(frame);
        // The optional native decoder follows this existing audio-master
        // presentation time, without changing FFmpeg fallback frame timing.
        ScheduleNativeGpuVideo(frame);
        ScheduleGpuCompositing(frame);
        OnViewerFramePresented(frame.TimelineTime,
            frame.Generation < 0 || _activePlaybackRevision == _revision);
        // Sampling the already-composited display frame avoids spawning
        // an additional FFmpeg decoder for histogram/waveform/vectorscope.
        using (RendererProfiler.Measure("Viewer scopes update"))
            UpdateVideoScopes(frame);

        if (frame.Generation >= 0)
        {
            _project.PlayheadSeconds = frame.TimelineTime;
            ObserveVoiceoverPlaybackFrame(frame.TimelineTime);
            var frameNumber = PreviewFrameConsistency.FrameAt(
                frame.TimelineTime, _project.SequenceSettings.FrameRate);

            // Cache a few recent, fully composited playback frames so
            // pausing, stepping back or scrubbing nearby is instant.
            // Pooled decoder frames MUST be copied before FrameReady
            // returns them to ArrayPool<byte>.
            if (frameNumber % 6 == 0 &&
                _activePlaybackRevision == _revision)
            {
                // Previous compositor generations can still have buffered
                // frames when an effect changes, especially while the
                // 160ms effect-preview debounce is pending. Caching those
                // pixels using the *current* revision makes a reset to 0°
                // appear ineffective: the still preview retrieves 180°
                // pixels from a supposedly fresh revision.
                var copy = _stillCache.RentBuffer();
                Buffer.BlockCopy(frame.Pixels, 0, copy, 0, copy.Length);
                _stillCache.Store(_activePlaybackRevision, frameNumber,
                    _proxies.Revision, copy);
            }

            // The playhead has its own layer, so it follows every frame
            // without redrawing the clips. The timecode and cache
            // scheduling update around ten times per second.
            Timeline.ShowPlayhead();
            if (_lastPlaybackUiFrame < 0 ||
                Math.Abs(frameNumber - _lastPlaybackUiFrame) >= 3)
            {
                _lastPlaybackUiFrame = frameNumber;
                UpdateTimecode();
                OnRenderCachePlaybackFrame(frame.TimelineTime);
            }
        }
    }

    /// <summary>Render Diagnostics baseline for the playback-engine work:
    /// how long an edit takes to reach the screen during playback (and
    /// whether it cost an audio restart), and how long a paused seek takes
    /// to show its frame. Only recorded while the profiler is running.</summary>
    private void ObservePreviewLatency(PreviewFrame frame)
    {
        if (frame.Generation >= 0)
        {
            if (_playbackEditStamp == 0) return;
            var ms = System.Diagnostics.Stopwatch.GetElapsedTime(
                _playbackEditStamp).TotalMilliseconds;
            _playbackEditStamp = 0;
            RendererProfiler.Observe(_playbackEditKeptAudio
                ? "Edit → fresh playback frame (audio kept)"
                : "Edit → fresh playback frame (audio restarted)", ms);
        }
        else if (_stillSeekStamp != 0 &&
            PreviewFrameConsistency.FrameAt(frame.TimelineTime, _project.SequenceSettings.FrameRate) ==
            PreviewFrameConsistency.FrameAt(_project.PlayheadSeconds, _project.SequenceSettings.FrameRate))
        {
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_stillSeekStamp).TotalMilliseconds;
            RendererProfiler.Observe("Paused seek → displayed frame", elapsed);
            RendererProfiler.Observe(_stillSeekCacheHit
                ? "Timeline scrub cached software submission ms"
                : "Timeline scrub uncached software submission ms", elapsed);
            _stillSeekStamp = 0;
        }
    }

    private void QueueStillPreview() => QueueStillPreview(0);

    private void QueueStillPreview(long requestStarted)
    {
        if (requestStarted == 0 || _pendingEdit is not null || _liveTimelineDirty)
            _scrubSnapshots.Clear();
        if (_playingRequested || _closing) return;
        _embeddedHdr?.SupersedePausedFrame(_project.PlayheadSeconds);
        _nativeHdrMonitor?.SupersedePausedFrame(_project.PlayheadSeconds);
        var started = requestStarted != 0 ? requestStarted : System.Diagnostics.Stopwatch.GetTimestamp();
        _reverseScrubWarmCancellation?.Cancel();
        NoteCacheSeek(_project.PlayheadSeconds);
        // A paused GPU-first-compatible timeline seeks directly on native
        // decoder textures. Avoid an unnecessary FFmpeg BGRA still render.
        if (TryPresentGpuStill(started)) { _stillSeekStamp = 0; return; }
        _stillSeekStamp = started;
        _stillSeekCacheHit = false;
        RequestRenderCacheSchedule();
        SetViewerPreviewFeedback("Resolving preview frame…");
        _stillCache.SetCapacity(AdaptivePreviewPolicy.StillCacheFrames());
        if (_project.Clips.Count == 0)
        {
            _stillSeekStamp = 0;
            _videoScopes?.Reset();
            _lastScopeFrame = -1;
            _seekCancellation?.Cancel();
            _seekBurstActive = false;
            if (_viewerImage is not null) _viewerImage.IsVisible = false;
            SetViewerPreviewFeedback("No clips to preview");
            if (_previewPlaceholder is not null)
            {
                _previewPlaceholder.Text = "EMPTY TIMELINE";
                _previewPlaceholder.IsVisible = true;
            }
            return;
        }
        try
        {
            var revision = _revision;
            var frame = PreviewFrameConsistency.FrameAt(
                _project.PlayheadSeconds, _project.SequenceSettings.FrameRate);
            var frameTime = SequenceTimecode.SecondsAt(frame,
                _project.SequenceSettings.FrameRate);
            var proxyRevision = _proxies.Revision;
            var previousScrubFrame = _previousScrubRevision == revision &&
                _previousScrubProxyRevision == proxyRevision &&
                _previousScrubSequenceId == _project.ActiveSequenceId
                ? _previousScrubFrame : -1;
            _previousScrubFrame = frame;
            _previousScrubRevision = revision;
            _previousScrubProxyRevision = proxyRevision;
            _previousScrubSequenceId = _project.ActiveSequenceId;
            ScheduleHighFidelityStill(frame, frameTime, revision);
            var covered = _seekBurstActive &&
                _seekCancellation is { IsCancellationRequested: false } &&
                _seekBurstRevision == revision &&
                _seekBurstProxyRevision == proxyRevision &&
                frame >= _seekBurstStartFrame &&
                frame <= _seekBurstEndFrame;

            if (_stillCache.TryGet(revision, frame, proxyRevision, out var cached))
            {
                _stillSeekCacheHit = true;
                // A cached backward frame can be displayed instantly even
                // while the forward decoder stays hot. If the cursor moves
                // ahead again, the session resumes from the same process.
                if (!covered ||
                    _scrubDecoderSession?.RetargetCached(frame) != true)
                {
                    _scrubDecoderSession?.Complete();
                    _seekCancellation?.Cancel();
                }
                DisplayFrame(new PreviewFrame(-1, cached, frameTime));
                _scrubDecoderSession?.MarkPresented(frame);
                return;
            }

            // A live FFmpeg process can satisfy the newest target even if
            // it has not decoded that frame yet. Retarget without
            // starting another process or queueing stale presentation.
            if (covered && _scrubDecoderSession?.TryRetarget(frame) == true)
            {
                RendererProfiler.Observe("Paused scrub decoder reused", 1);
                return;
            }

            _scrubDecoderSession?.Complete();
            _seekCancellation?.Cancel();
            _seekBurstActive = false;
            var sequence = CaptureScrubSequence(requestStarted != 0);
            if (_project.PlayheadSeconds >= sequence.DurationSeconds)
            {
                _stillSeekStamp = 0;
                if (_viewerImage is not null) _viewerImage.IsVisible = false;
                if (_previewPlaceholder is not null)
                {
                    _previewPlaceholder.Text = "END OF TIMELINE";
                    _previewPlaceholder.IsVisible = true;
                }
                return;
            }

            // Demand-driven process reuse: a bounded FFmpeg window follows
            // the current direction. Reverse seeks include a small prior
            // frame region; forward scrubs retain an ahead window. Neither
            // path eagerly decodes all frames. Idle reads backpressure.
            var prefetch = AdaptivePreviewPolicy.PrefetchFrames(
                sequence, frameTime, _previewResolutionMode);
            var lastPlayable = Math.Max(frame, (int)Math.Min(
                int.MaxValue, Math.Ceiling(
                    sequence.DurationSeconds * sequence.FramesPerSecond - 1e-7) - 1));
            var window = ScrubDecoderSession.Plan(frame,
                previousScrubFrame, lastPlayable, prefetch,
                AdaptivePreviewPolicy.HighMemoryPressure());
            var session = new ScrubDecoderSession(window, frame);
            // The first reverse frame MUST be presented before any
            // speculative lookbehind work competes for the decoder gate.
            var reverseStart = ScrubDecoderSession.ReversePrefetchStart(
                frame, previousScrubFrame);
            if (reverseStart < frame)
            {
                var reverseWarm = new CancellationTokenSource();
                _reverseScrubWarmCancellation = reverseWarm;
                _ = WarmReverseLookbehindAsync(sequence, session,
                    reverseStart, frame, revision, proxyRevision, reverseWarm);
            }
            var cancellation = new CancellationTokenSource();
            _seekCancellation = cancellation;
            _scrubDecoderSession = session;
            _seekBurstActive = true;
            _seekBurstStartFrame = window.FirstFrame;
            _seekBurstEndFrame = window.LastFrame;
            _seekBurstRevision = revision;
            _seekBurstProxyRevision = proxyRevision;
            _ = WarmCompositeStillsAsync(sequence, session,
                revision, proxyRevision, cancellation);
        }
        catch (Exception ex)
        {
            if (_viewerImage is not null) _viewerImage.IsVisible = false;
            if (_previewPlaceholder is not null)
            {
                _previewPlaceholder.IsVisible = true;
                _previewPlaceholder.Text = "SOURCE OFFLINE OR UNAVAILABLE";
            }
            SetViewerPreviewFeedback("Preview unavailable · see status bar");
            _scrubSnapshots.Clear();
            SetStatus($"Cannot preview timeline: {ex.Message}");
        }
    }

    private async Task WarmCompositeStillsAsync(RenderSequence sequence,
        ScrubDecoderSession session, long revision, int proxyRevision,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            // Wait for the seek gesture to settle, but do not postpone
            // the first frame until all ten frames have decoded.
            await Task.Delay(20, token);
            var start = SequenceTimecode.SecondsAt(
                session.FirstFrame, sequence.FrameRate);
            var count = session.LastFrame - session.FirstFrame + 1;
            await _stillDecodeGate.WaitAsync(token);
            try
            {
            token.ThrowIfCancellationRequested();
            await Task.Run(() => FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(
                sequence, start, count, _decodeMode, async (offset, pixels) =>
                {
                    var frameNumber = session.FirstFrame + offset;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_closing || !PreviewFrameConsistency.AcceptStill(
                            token.IsCancellationRequested, revision, _revision,
                            proxyRevision, _proxies.Revision))
                            return;

                        _stillCache.Store(revision, frameNumber, proxyRevision, pixels);
                        var requested = PreviewFrameConsistency.FrameAt(
                            _project.PlayheadSeconds, _project.SequenceSettings.FrameRate);
                        if (!_playingRequested && requested == frameNumber)
                        {
                            DisplayFrame(new PreviewFrame(-1, pixels,
                                SequenceTimecode.SecondsAt(frameNumber,
                                    _project.SequenceSettings.FrameRate)));
                            session.MarkPresented(frameNumber);
                        }
                    }).GetTask();
                }, token, _renderCache, _previewResolutionMode,
                session.BeforeReadAsync, session.ShouldRetain), token);
            }
            finally { _stillDecodeGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closing && !token.IsCancellationRequested)
                {
                    DiagnosticsLog.Write("Composite still preview failed", ex);
                    SetViewerPreviewFeedback("Preview failed · see status bar");
                    SetStatus($"Composite still preview failed: {ex.Message}");
                }
            });
        }
        finally
        {
            session.Complete();
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_seekCancellation, cancellation))
                {
                    _seekBurstActive = false;
                    _seekCancellation = null;
                    _scrubDecoderSession = null;
                }
                // A completed burst no longer owns a native process or
                // cancellation registration. Dispose each CTS even when
                // it was superseded by another seek.
                cancellation.Dispose();
            });
        }
    }

    /// <summary>Reverse prefetch is opportunistic, not a prerequisite for
    /// showing the requested image. Only a confirmed first-frame
    /// presentation can trigger the extra bounded FFmpeg read.</summary>
    private async Task WarmReverseLookbehindAsync(RenderSequence sequence,
        ScrubDecoderSession session, int firstFrame, int targetFrame,
        long revision, int proxyRevision, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        var count = targetFrame - firstFrame;
        try
        {
            if (count <= 0) return;
            // The primary decoder starts immediately; allow the 220 ms
            // high-quality refiner to queue ahead of this speculative work.
            await Task.Delay(450, token);
            await _stillDecodeGate.WaitAsync(token);
            try
            {
                if (_closing || _playingRequested ||
                    revision != _revision ||
                    proxyRevision != _proxies.Revision ||
                    !ReferenceEquals(_reverseScrubWarmCancellation, cancellation) ||
                    !session.WasPresented(targetFrame))
                    return;
                await Task.Run(() =>
                    FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(
                        sequence, SequenceTimecode.SecondsAt(firstFrame,
                            sequence.FrameRate), count, _decodeMode,
                        async (offset, pixels) =>
                        {
                            await Dispatcher.UIThread.InvokeAsync(() =>
                            {
                                if (_closing || _playingRequested ||
                                    !PreviewFrameConsistency.AcceptStill(
                                        token.IsCancellationRequested,
                                        revision, _revision, proxyRevision,
                                        _proxies.Revision))
                                    return;
                                // Speculative frames are never presented to
                                // the viewer over the requested still.
                                _stillCache.Store(revision, firstFrame + offset,
                                    proxyRevision, pixels);
                            }).GetTask();
                        }, token, _renderCache, _previewResolutionMode),
                    token);
                RendererProfiler.Observe("Paused reverse frames warmed", count);
            }
            finally { _stillDecodeGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closing && !token.IsCancellationRequested)
                DiagnosticsLog.LogIgnored("Optional reverse scrub lookbehind", ex);
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_reverseScrubWarmCancellation,
                    cancellation))
                    _reverseScrubWarmCancellation = null;
                cancellation.Dispose();
            });
        }
    }

    private void MainWindow_FrameStepKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _closing) return;
        // The multi-lane dope sheet owns arrow-key keyframe nudging while
        // focused. Do not intercept it in the editor's tunnelling frame-step
        // handler before the focused control receives its key event.
        if (IsLocalKeyboardTarget(e.Source, includeKeyframes: true)) return;
        // Respect user-remapped shortcuts, including disabled/default-changed
        // arrow gestures. Never steal cursor movement from editable controls.
        var command = EditingShortcuts.Match(_editingShortcuts, e.Key, e.KeyModifiers);
        if (command is not ("StepBack" or "StepForward" or
            "StepFiveBack" or "StepFiveForward" or
            "StepSecondBack" or "StepSecondForward" or
            "TimelineStart" or "TimelineEnd" or
            "NudgeLeft" or "NudgeRight" or
            "MoveTrackUp" or "MoveTrackDown" or
            "PreviousKeyframe" or "NextKeyframe")) return;

        if (command is "StepBack" or "StepForward")
            StepFrame(command == "StepForward" ? 1 : -1);
        else DispatchKeyboardWorkflow(command);
        e.Handled = true;
    }

    private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        // Text editors keep their character/navigation keys. Application-level
        // save/open/delivery shortcuts remain accessible while editing text.
        if (e.Handled || _closing) return;
        var editingText = IsLocalKeyboardTarget(e.Source, includeKeyframes: true);
        var command = EditingShortcuts.Match(_editingShortcuts, e.Key, e.KeyModifiers);
        if (command is null || command.StartsWith("TrimMonitor", StringComparison.Ordinal)) return;
        if (editingText && !ProfessionalUsability.IsGlobalCommand(command))
            return;
        DispatchShortcut(command, new RoutedEventArgs());
        e.Handled = true;
    }
}
