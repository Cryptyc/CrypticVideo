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
    private bool _dirty;
    private bool _loadingProject;
    private bool _allowClose;
    private bool _closeDialogActive;
    private long _revision;
    private long _lastAutosavedRevision = -1;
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
    private TextBlock? _inspectorBody;
    private StackPanel? _videoEffectsSection;
    private StackPanel? _audioEffectsSection;
    private StackPanel? _titleEffectsSection;
    private Button? _resetClipEffectsButton;
    private TextBox? _titleText, _titleColor, _titleOutlineColor,
        _titleShadowColor, _titlePanelColor;
    private TextBox? _titleFont;
    private ComboBox? _titleLayout, _titleWeight;
    private Slider? _titleSize, _titleOutline, _titleShadowX,
        _titleShadowY, _titleShadowBlur;
    private Slider? _rotationSlider, _zoomSlider, _positionXSlider, _positionYSlider, _volumeSlider;
    private TextBox? _rotationValue, _zoomValue, _positionXValue, _positionYValue, _volumeValue;
    private Slider? _opacitySlider, _videoFadeInSlider, _videoFadeOutSlider,
        _audioFadeInSlider, _audioFadeOutSlider;
    private TextBox? _opacityValue, _videoFadeInValue, _videoFadeOutValue,
        _audioFadeInValue, _audioFadeOutValue;
    private ComboBox? _effectPresetPicker, _canvasFitPicker, _videoTransitionPicker,
        _audioTransitionPicker, _keyframePropertyPicker;
    private TextBlock? _keyframeListText;
    private ComboBox? _keyframeEasingPicker;
    private Button? _keyframePreviousButton, _keyframeAddButton,
        _keyframeRemoveButton, _keyframeNextButton;
    private KeyframeCurveEditor? _curveEditor;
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
    private int _lastPlaybackUiFrame = -1;
    private int _activePlaybackGeneration = -1;
    private bool _playingRequested;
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
                _stillCache.Clear();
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
        TimelineScroll.ScrollChanged += (_, _) => UpdateTimelineViewport();
        TimelineScroll.SizeChanged += (_, _) => UpdateTimelineViewport();
        Timeline.SelectionChanged += OnTimelineSelectionChanged;
        Timeline.KeyframeActivated += (property, time) =>
        {
            if (_keyframePropertyPicker is not null)
                _keyframePropertyPicker.SelectedIndex = (int)property;
            Timeline.ActiveKeyframeProperty = property;
            SeekTo(time);
        };
        Timeline.PlayheadChanged += OnTimelineSeek;
        Timeline.ContextCommand += TimelineContextCommand;
        Timeline.MediaDropped += OnMediaDropped;
        Timeline.ExplorerFilesDropped += (paths, track, time) =>
            _ = AddExplorerFilesToTimelineAsync(paths, track, time);
        Timeline.EditStarting += BeginEdit;
        Timeline.EditCompleted += CommitEdit;
        Timeline.ClipMoved += OnTimelineGeometryChanged;
        Timeline.AnimationDragChanged += clip =>
        {
            _stillCache.Clear();
            _curveEditor?.InvalidateVisual();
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
            Dispatcher.UIThread.InvokeAsync(() => DisplayFrame(frame)).GetTask();
        _compositePlayer.SegmentFinished += (generation, end) =>
            Dispatcher.UIThread.Post(() => OnSegmentFinished(generation, end));
        _compositePlayer.PlaybackFailed += (generation, message) =>
            Dispatcher.UIThread.Post(() => OnPlaybackFailure(generation, message));
        _compositePlayer.AudioLevels += (generation, left, right) =>
            Dispatcher.UIThread.Post(() => UpdateAudioMeters(generation, left, right));
        _compositePlayer.AudioTelemetry += (generation, snapshot) =>
            Dispatcher.UIThread.Post(() => UpdateAudioWorkspaceTelemetry(generation, snapshot));
        Timeline.TrackMuteChanged += (track, value) =>
            UpdateTrackMix(track, settings => settings with { Mute = value });
        Timeline.TrackSoloChanged += (track, value) =>
            UpdateTrackMix(track, settings => settings with { Solo = value });
        Timeline.TrackLockChanged += ToggleTrackLock;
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
            await TryRestoreCrashedSessionAsync();
            if (_projectPath is null && !_dirty && !_handledCrashRecoveryPrompt)
                await TryRecoverUntitledAsync();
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
            _autosaveTimer.Stop();
            _effectHistoryTimer.Stop();
            RecoveryJournal.Finish(_recoverySession);
            StopReverseShuttle();
            SetExplorerDropHighlight(false);
            _seekCancellation?.Cancel();
            _effectRefreshCancellation?.Cancel();
            _maskTrackingCancellation?.Cancel();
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
            _effectPresetsWindow?.Close();
        _transitionLibraryWindow?.Close();
        _deliveryWindow?.CloseForOwner();
            _deliveryWindow = null;
            _compositePlayer.Dispose();
            _renderCacheDebounce.Stop();
            CancelRenderCachePlanning();
            _renderCache.Dispose();
            _proxies.Dispose();
            _stillCache.Clear();
            _timelineMediaCache.Dispose();
            _previewBitmap?.Dispose();
        };
    }


    // A project is an editable snapshot, not a packaged video file.
    // Keep collection hooks on the active model so Open/New cannot leave
    // detached event handlers watching the previous project's collections.
    private void AttachProjectEvents(EditorProject project)
    {
        project.Clips.CollectionChanged += ProjectClipsChanged;
        project.Media.CollectionChanged += ProjectMediaChanged;
    }

    private void DetachProjectEvents(EditorProject project)
    {
        CloseMulticamMonitor();
        project.Clips.CollectionChanged -= ProjectClipsChanged;
        project.Media.CollectionChanged -= ProjectMediaChanged;
    }

    private void ProjectClipsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Timeline.Refresh();
        UpdateInspector();
        RefreshCaptionWorkspace();
        if (!_replayingEdit)
        {
            RefreshReviewWorkspace();
            MarkDirty();
        }
    }

    private void ProjectMediaChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        RefreshMediaBin();
        Timeline.Refresh();
        _proxies.Queue(_project.Media);
        MarkDirty();
    }

    private void MarkDirty()
    {
        if (_loadingProject || _closing) return;
        _revision++;
        _dirty = true;
        UpdateProjectTitle();
        RequestRenderCacheSchedule();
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
            // All mutable editor state is captured on the UI thread before I/O.
            var document = ProjectFileService.Capture(_project, path!, _swapped,
                WorkspaceGrid.ColumnDefinitions[0].Width.Value,
                WorkspaceGrid.ColumnDefinitions[4].Width.Value);
            document.ProjectName = Path.GetFileNameWithoutExtension(path!);
            var savedRevision = _revision;
            await ProjectFileService.SaveAsync(document, path!);
            if (_revision == savedRevision) _dirty = false;
            _projectPath = path;
            _project.ProjectName = document.ProjectName;
            _lastAutosavedRevision = savedRevision;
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
            SetStatus($"Project saved: {path}");
            return true;
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Save failed", ex.Message);
            SetStatus($"Could not save project: {ex.Message}");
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
        if (path is null || !await ConfirmReplaceProjectAsync()) return;
        await OpenProjectPathAsync(path);
    }

    private async void NewProject_Click(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmReplaceProjectAsync()) return;
        // Wait for in-flight import and autosave I/O before swapping models.
        await _importGate.WaitAsync();
        try
        {
            await _saveGate.WaitAsync();
            try
            {
                if (_dirty) RemoveAutosave(_projectPath); // Explicit discard only.
                ApplyProject(new EditorProject(), null, false, 310, 290, isRecovery: false);
                RefreshRecoveryJournal();
                SetStatus("New project created.");
            }
            finally { _saveGate.Release(); }
        }
        finally { _importGate.Release(); }
    }

    private async Task<bool> ConfirmReplaceProjectAsync()
    {
        if (!_dirty) return true;
        var answer = await AskAsync("Unsaved changes",
            "Save your changes before replacing this project?", "Save", "Discard", "Cancel");
        if (answer == "Save") return await SaveProjectAsync(choosePath: false);
        return answer == "Discard";
    }

    private async Task OpenProjectPathAsync(string path)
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
            await _importGate.WaitAsync();
            try
            {
                await _saveGate.WaitAsync();
                try
                {
                    if (_dirty) RemoveAutosave(_projectPath); // Explicit discard only.
                    ApplyProject(loaded, path, data.MediaInspectorSwapped,
                        data.LeftDockWidth, data.RightDockWidth, recovered);
                    RefreshRecoveryJournal();
                }
                finally { _saveGate.Release(); }
            }
            finally { _importGate.Release(); }

            var missing = loaded.Media.Where(m => m.IsMissing).ToArray();
            if (missing.Length > 0)
                await ShowMissingMediaWarningAsync(missing);
            var integrity = ProjectIntegrityService.Check(loaded);
            DiagnosticsLog.Write("Opened project integrity: " +
                ProjectIntegrityService.Summarize(integrity));
            SetStatus(recovered
                ? $"Recovered autosave for {loaded.ProjectName}. Save to keep the recovered changes."
                : missing.Length > 0
                    ? $"Opened {loaded.ProjectName}: {missing.Length} source(s) missing. Use Find missing for a folder, or Relink an individual file."
                    : $"Opened project: {path}");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Unable to open project", ex.Message);
            SetStatus($"Open failed: {ex.Message}");
            DiagnosticsLog.Write("Open project failed", ex);
        }
    }

    private void ApplyProject(EditorProject loaded, string? path, bool swapped,
        double leftWidth, double rightWidth, bool isRecovery)
    {
        _maskTrackingCancellation?.Cancel();
        _effectHistoryTimer.Stop();
        _pendingEdit = null;
        _editHistory.Clear();
        _sequenceHistories.Clear();
        _editHistory = new TimelineEditHistory();
        _clipClipboard = Array.Empty<TimelineClipState>();
        _loadingProject = true;
        try
        {
            PausePlayback();
            _seekCancellation?.Cancel();
            _effectRefreshCancellation?.Cancel();
            DetachProjectEvents(_project);
            _project = loaded;
            _stillCache.Clear();
            SyncHdrControls();
            _stabilizationCancellation?.Cancel();
            CancelRenderCachePlanning();
            _renderCache.ResetProject();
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
            WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(Math.Clamp(leftWidth, 150, 1200));
            WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(Math.Clamp(rightWidth, 150, 1200));
            RebuildTrackDependentPanels();
            RefreshSequencePicker();
            RefreshMediaBin();
            Timeline.Refresh();
            UpdateInspector();
            UpdateTimecode();
            RefreshCaptionWorkspace();
        RefreshReviewWorkspace();
            _sourceWindow?.Refresh();
            _revision++;
            _dirty = isRecovery;
            _lastAutosavedRevision = isRecovery ? _revision : -1;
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
        var answer = await AskAsync("Recover unsaved project",
            "A previous unsaved project was recovered from the autosave folder. Restore it?",
            "Recover", "Discard");
        if (answer != "Recover")
        {
            if (answer == "Discard") RemoveAutosave(null);
            return;
        }
        try
        {
            var data = await ProjectFileService.ReadAsync(path);
            var loaded = ProjectFileService.ToModel(data, path);
            ApplyProject(loaded, null, data.MediaInspectorSwapped,
                data.LeftDockWidth, data.RightDockWidth, isRecovery: true);
            RefreshRecoveryJournal();
            var missing = loaded.Media.Where(m => m.IsMissing).ToArray();
            if (missing.Length > 0) await ShowMissingMediaWarningAsync(missing);
            SetStatus("Recovered an unsaved project. Use Save As to keep it permanently.");
        }
        catch (Exception ex)
        {
            await ShowMessageAsync("Autosave recovery failed", ex.Message);
            DiagnosticsLog.Write("Untitled autosave recovery failed", ex);
        }
    }

    private async Task AutosaveAsync()
    {
        if (_closing || !_dirty || _revision == _lastAutosavedRevision) return;
        if (!_saveGate.Wait(0)) return;
        try
        {
            var path = ProjectFileService.AutosavePath(_projectPath);
            var snapshot = ProjectFileService.Capture(_project, path, _swapped,
                WorkspaceGrid.ColumnDefinitions[0].Width.Value,
                WorkspaceGrid.ColumnDefinitions[4].Width.Value);
            var version = _revision;
            await ProjectFileService.SaveAsync(snapshot, path);
            _lastAutosavedRevision = version;
            RefreshRecoveryJournal();
        }
        catch (Exception ex)
        {
            SetStatus($"Autosave failed: {ex.Message}");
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
        var original = _mediaList?.SelectedItem as MediaAsset;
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
            var probed = await FfmpegMediaService.ProbeAsync(path);
            // Include every inactive sequence and multicam reference when
            // validating replacements; keep the original stable media ID,
            // bin, tags, rating and notes.
            var longestUsed = _project.Sequences.SelectMany(s => s.Clips)
                .Where(c => c.MediaId == original.Id)
                .Select(c => c.SourceIn + c.Duration).DefaultIfEmpty(0).Max();
            if (!MediaLibraryService.IsSuitableReplacement(original,
                    probed, longestUsed))
                throw new InvalidDataException(
                    "The replacement has incompatible streams, dimensions, " +
                    "frame rate or insufficient duration for an existing edit.");
            if (_project.Media.Any(asset => asset.Id != original.Id &&
                string.Equals(asset.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException(
                    "This replacement file is already imported under another media ID.");
            var index = _project.Media.IndexOf(original);
            if (index < 0) return;
            var updated = MediaLibraryService.WithRelinkedFile(original, probed);
            _project.Media[index] = updated;
            _timelineMediaCache.Clear();
            _stillCache.Clear();
            Timeline.Refresh();
            if (_mediaList is not null) _mediaList.SelectedItem = updated;
            QueueStillPreview();
            SetStatus($"Relinked {original.Name} to {path}");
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

    private async void MainWindow_Closing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose || !_dirty)
        {
            // Mark the editor as shutting down before Avalonia closes
            // owned floating windows, so the detached timeline's Closed
            // handler cannot reattach controls during owner teardown.
            _closing = true;
            return;
        }
        e.Cancel = true;
        if (_closeDialogActive) return;
        _closeDialogActive = true;
        try
        {
            if (!await ConfirmReplaceProjectAsync()) return;
            if (_dirty) RemoveAutosave(_projectPath);
            _allowClose = true;
            Close();
        }
        finally { _closeDialogActive = false; }
    }

    // Each gesture or toolbar command produces one reversible history item.
    // Project files remain the source of truth for persisted clip geometry;
    // undo is in-memory and intentionally resets when Open/New is used.
    private void OnTimelineSelectionChanged()
    {
        // Flush the previous clip's slider transaction before switching the
        // inspector to another selection; each clip keeps its own undo step.
        if (_effectHistoryTimer.IsEnabled) CommitEdit();
        if (SelectedClip() is { IsAudio: true } &&
            _keyframePropertyPicker is not null)
            _keyframePropertyPicker.SelectedIndex = (int)ClipKeyframeProperty.VolumeDb;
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
        if (_replayingEdit || _loadingProject) return;
        if (_pendingEdit is not null) CommitEdit();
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
        _effectHistoryTimer.Stop();
        var original = _pendingEdit;
        _pendingEdit = null;
        var current = TimelineState.Capture(_project, Timeline.SelectedClipIds);
        if (_editHistory.Record(original, current)) MarkDirty();
        Timeline.Refresh();
        UpdateInspector();
        if (_reviewWindow is not null) UpdateReviewComparison();
    }

    private void ApplyHistoryState(TimelineState state)
    {
        PausePlayback();
        var settingsBefore = _project.SequenceSettings;
        _replayingEdit = true;
        try
        {
            state.Restore(_project);
            Timeline.SelectClips(state.Selection);
        }
        finally { _replayingEdit = false; }
        if (settingsBefore != _project.SequenceSettings) OnSequenceSettingsChanged();
        MarkDirty();
        RebuildTrackDependentPanels();
        Timeline.Refresh();
        UpdateInspector();
        RefreshReviewWorkspace();
        QueueStillPreview();
    }

    private void Undo_Click(object? sender, RoutedEventArgs e)
    {
        CommitEdit();
        var current = TimelineState.Capture(_project, Timeline.SelectedClipIds);
        var previous = _editHistory.Undo(current);
        if (previous is null) { SetStatus("Nothing to undo."); return; }
        ApplyHistoryState(previous);
        SetStatus("Undid timeline edit.");
    }

    private void Redo_Click(object? sender, RoutedEventArgs e)
    {
        CommitEdit();
        var current = TimelineState.Capture(_project, Timeline.SelectedClipIds);
        var next = _editHistory.Redo(current);
        if (next is null) { SetStatus("Nothing to redo."); return; }
        ApplyHistoryState(next);
        SetStatus("Redid timeline edit.");
    }

    private void ToggleSnapping_Click(object? sender, RoutedEventArgs e)
    {
        Timeline.SnappingEnabled = !Timeline.SnappingEnabled;
        SnapToggleButton.Content = Timeline.SnappingEnabled ? "Snap: On" : "Snap: Off";
        SetStatus(Timeline.SnappingEnabled
            ? "Magnetic snapping enabled (hold Shift during a drag to bypass)."
            : "Magnetic snapping disabled (edits remain frame-aligned).");
    }

    private void ExecuteTimelineCommand(Func<bool> edit, string success, string failure,
        bool clearSelection = false)
    {
        BeginEdit();
        var changed = edit();
        if (changed && clearSelection) Timeline.ClearSelection();
        CommitEdit();
        if (changed)
        {
            PausePlayback();
            QueueStillPreview();
        }
        SetStatus(changed ? success : failure);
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
        Timeline.SetViewport(TimelineScroll.Offset.X, TimelineScroll.Viewport.Width);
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
            Background = Brush.Parse("#171B24"), BorderBrush = Brush.Parse("#303848"), BorderThickness = new Thickness(1),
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
            Title = $"CrypticVideo — {DisplayName(key)}", Width = key == "viewer" ? 760 : 440, Height = 550,
            MinWidth = 280, MinHeight = 240, Background = Brush.Parse("#0E1015"),
            Content = _panels[key]
        };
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
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Height = 43, Background = Brush.Parse("#202632") };
        var name = new TextBlock
        {
            Text = DisplayName(key).ToUpperInvariant(), FontWeight = FontWeight.SemiBold,
            FontSize = 11, Foreground = Brush.Parse("#DCE4F2"), Margin = new Thickness(14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var floatButton = new Button { Content = "↗", Classes = { "ghost" } };
        floatButton.Click += (_, _) => FloatPanel(key);
        Grid.SetColumn(floatButton, 2);
        header.Children.Add(name);
        header.Children.Add(floatButton);
        var stack = new Grid { RowDefinitions = new RowDefinitions("43,*") };
        Grid.SetRow(body, 1);
        stack.Children.Add(header);
        stack.Children.Add(body);
        var frame = new Border
        {
            Background = Brush.Parse("#171B24"), BorderBrush = Brush.Parse("#303848"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Child = stack
        };
        frame.PointerEntered += (_, _) => _keyboardHoveredPanelKey = key;
        return frame;
    }

    private Control BuildMediaPanel() => BuildAdvancedMediaPanel();

    private void RefreshMediaBin(string? filter = null) =>
        RefreshAdvancedMediaBin(filter);

    private void AddSelectedMediaToTimeline()
    {
        var asset = _mediaList?.SelectedItem as MediaAsset;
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
        var root = new Grid { RowDefinitions = new RowDefinitions("*,56,44") };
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
        previewSurface.Children.Add(_viewerImage);
        previewSurface.Children.Add(_previewPlaceholder);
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
            "Playback Engine 2.0: Adaptive selects 640x360 internal " +
            "compositing for busy timelines/slow playback and upscales to the " +
            "existing viewer. Full uses 960x540; Fast forces 640x360. " +
            "Delivery and lossless preview-cache quality never change.");
        UpdatePreviewQualityButton();
        previewSettings.Children.Add(_previewQualityButton);
        previewSettings.Children.Add(_gpuDecodeButton);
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
        Grid.SetRow(transport, 1); Grid.SetRow(footer, 2);
        root.Children.Add(preview); root.Children.Add(transport); root.Children.Add(footer);
        return PanelFrame("viewer", root);
    }

    private Control BuildInspectorPanel()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("44,*") };

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Background = Brush.Parse("#202632"),
            Margin = new Thickness(0)
        };
        toolbar.Children.Add(new TextBlock
        {
            Text = "CLIP PROPERTIES", Margin = new Thickness(14, 12),
            FontSize = 11, FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#DCE4F2")
        });
        var resetAll = new Button { Content = "Reset all", Margin = new Thickness(6, 4, 10, 4) };
        _resetClipEffectsButton = resetAll;
        resetAll.Click += (_, _) =>
        {
            var clip = SelectedClip();
            if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
            BeginEdit();
            clip.ResetEffects();
            CommitEdit();
            UpdateInspector();
            QueueEffectRefresh(clip);
            SetStatus($"Reset video and audio effects on {clip.Name}.");
        };
        Grid.SetColumn(resetAll, 1);
        toolbar.Children.Add(resetAll);
        root.Children.Add(toolbar);

        var body = new StackPanel { Spacing = 14, Margin = new Thickness(14, 16, 14, 20) };
        _inspectorBody = new TextBlock
        {
            Text = "Select a timeline clip to edit its properties.",
            FontSize = 11, Foreground = Brush.Parse("#A1AEC1"),
            TextWrapping = TextWrapping.Wrap, LineHeight = 17
        };
        body.Children.Add(_inspectorBody);
        body.Children.Add(BuildTitleEditor());
        // Visible for both video and audio clips; all effects are
        // independently reorderable and maintain stable per-instance IDs.
        body.Children.Add(BuildStackEffectsPanel());
        body.Children.Add(BuildMaskPanel());
        body.Children.Add(BuildKeyingPanel());
        body.Children.Add(BuildStabilizationPanel());
        body.Children.Add(BuildTimeRemapPanel());

        _videoEffectsSection = new StackPanel { Spacing = 10 };
        _videoTransformSection = new StackPanel { Spacing = 10 };
        _videoTransformSection.Children.Add(SectionTitle("VIDEO TRANSFORM"));
        _canvasFitPicker = BuildEffectPicker("Canvas fit: how the clip is sized to the sequence frame",
            new[] { "Fit (whole picture)", "Fill (crop to canvas)", "Stretch" },
            (clip, index) => clip.Fit = (CanvasFit)index);
        _videoTransformSection.Children.Add(_canvasFitPicker);
        _videoTransformSection.Children.Add(BuildAutoReframeButton());
        _videoTransformSection.Children.Add(BuildEffectControl("Rotation", -180, 180, 0, "°",
            (c, v) => c.RotationDegrees = v, out _rotationSlider, out _rotationValue));
        _videoTransformSection.Children.Add(BuildEffectControl("Zoom", 0.25, 4, 1, "×",
            (c, v) => c.Zoom = v, out _zoomSlider, out _zoomValue));
        _videoTransformSection.Children.Add(BuildEffectControl("Position X", -960, 960, 0, "px",
            (c, v) => c.PositionX = v, out _positionXSlider, out _positionXValue));
        _videoTransformSection.Children.Add(BuildEffectControl("Position Y", -540, 540, 0, "px",
            (c, v) => c.PositionY = v, out _positionYSlider, out _positionYValue));
        _videoEffectsSection.Children.Add(_videoTransformSection);
        _videoEffectsSection.Children.Add(SectionTitle("BASE VIDEO EFFECTS (LEGACY)"));
        _effectPresetPicker = BuildEffectPicker("Base style", Enum.GetNames<ClipEffectPreset>(),
            (clip, index) => clip.EffectPreset = (ClipEffectPreset)index);
        _videoEffectsSection.Children.Add(_effectPresetPicker);
        _videoEffectsSection.Children.Add(BuildColorGradePanel());
        _videoEffectsSection.Children.Add(BuildAdjustmentStrengthPanel());
        _videoEffectsSection.Children.Add(BuildEffectControl("Opacity", 0, 1, 1, "×",
            (c, v) => c.Opacity = v, out _opacitySlider, out _opacityValue));
        _videoEffectsSection.Children.Add(SectionTitle("VIDEO TRANSITIONS"));
        _videoTransitionPicker = BuildEffectPicker("Transition",
            ProfessionalTransitionLibrary.All.Select(d => d.Name).ToArray(),
            SelectTransitionInInspector);
        _videoEffectsSection.Children.Add(_videoTransitionPicker);
        _videoEffectsSection.Children.Add(BuildProfessionalTransitionSettings());
        _videoEffectsSection.Children.Add(BuildEffectControl("Video fade in", 0, 3, 0, "s",
            (c, v) => SetVideoFade(c, true, v), out _videoFadeInSlider, out _videoFadeInValue));
        _videoEffectsSection.Children.Add(BuildEffectControl("Video fade out", 0, 3, 0, "s",
            (c, v) => SetVideoFade(c, false, v), out _videoFadeOutSlider, out _videoFadeOutValue));
        body.Children.Add(_videoEffectsSection);

        _audioEffectsSection = new StackPanel { Spacing = 10 };
        _audioEffectsSection.Children.Add(SectionTitle("AUDIO LEVELS"));
        _audioEffectsSection.Children.Add(BuildEffectControl("Volume", -60, 12, 0, "dB",
            (c, v) => c.VolumeDb = v, out _volumeSlider, out _volumeValue));
        _audioEffectsSection.Children.Add(SectionTitle("AUDIO TRANSITIONS"));
        _audioTransitionPicker = BuildEffectPicker("Transition",
            new[] { "None", "Fade to/from silence", "Crossfade (overlap)" },
            (clip, index) => clip.AudioTransition = (AudioTransitionKind)index);
        _audioEffectsSection.Children.Add(_audioTransitionPicker);
        _audioEffectsSection.Children.Add(BuildEffectControl("Audio fade in", 0, 3, 0, "s",
            (c, v) => SetAudioFade(c, true, v), out _audioFadeInSlider, out _audioFadeInValue));
        _audioEffectsSection.Children.Add(BuildEffectControl("Audio fade out", 0, 3, 0, "s",
            (c, v) => SetAudioFade(c, false, v), out _audioFadeOutSlider, out _audioFadeOutValue));
        body.Children.Add(_audioEffectsSection);
        body.Children.Add(BuildAudioMixerPanel());

        var animation = new StackPanel { Spacing = 7 };
        animation.Children.Add(SectionTitle("ANIMATION KEYFRAMES"));
        _keyframePropertyPicker = new ComboBox
        {
            ItemsSource = new[]
            {
                "Rotation", "Zoom", "Position X", "Position Y",
                "Volume", "Adjustment strength"
            },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _keyframePropertyPicker.SelectionChanged += (_, _) =>
        {
            Timeline.ActiveKeyframeProperty = ActiveKeyframeProperty();
            RefreshKeyframeList(SelectedClip());
            UpdateEasingSelection(SelectedClip());
            if (_curveEditor is not null)
            {
                _curveEditor.Property = ActiveKeyframeProperty();
                _curveEditor.InvalidateVisual();
            }
            Timeline.InvalidateVisual();
        };
        animation.Children.Add(_keyframePropertyPicker);
        var keyframeButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5
        };
        var prev = new Button { Content = "◀", Padding = new Thickness(9, 4) };
        prev.Click += (_, _) => JumpKeyframe(-1);
        var add = new Button { Content = "◆ Add / replace", Padding = new Thickness(7, 4) };
        add.Click += (_, _) => AddKeyframeAtPlayhead();
        var remove = new Button { Content = "Remove", Padding = new Thickness(7, 4) };
        remove.Click += (_, _) => RemoveKeyframeAtPlayhead();
        var next = new Button { Content = "▶", Padding = new Thickness(9, 4) };
        next.Click += (_, _) => JumpKeyframe(1);
        _keyframePreviousButton = prev;
        _keyframeAddButton = add;
        _keyframeRemoveButton = remove;
        _keyframeNextButton = next;
        keyframeButtons.Children.Add(prev);
        keyframeButtons.Children.Add(add);
        keyframeButtons.Children.Add(remove);
        keyframeButtons.Children.Add(next);
        animation.Children.Add(keyframeButtons);

        _curveEditor = new KeyframeCurveEditor();
        _curveEditor.EditStarting += BeginEdit;
        _curveEditor.Edited += () =>
        {
            _stillCache.Clear(); // Dragging changes the same revision until commit.
            var selected = SelectedClip();
            if (selected is not null) QueueEffectRefresh(selected);
        };
        _curveEditor.EditCompleted += CommitEdit;
        _curveEditor.SeekRequested += SeekTo;
        animation.Children.Add(_curveEditor);

        animation.Children.Add(new TextBlock
        {
            Text = "Interpolation leaving the keyframe at the playhead",
            FontSize = 10, Foreground = Brush.Parse("#9DAEC7")
        });
        _keyframeEasingPicker = new ComboBox
        {
            ItemsSource = new[] { "Linear", "Ease in", "Ease out", "Ease in + out", "Hold" },
            SelectedIndex = 0, IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _keyframeEasingPicker.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || _keyframeEasingPicker.SelectedIndex < 0) return;
            var selected = SelectedClip();
            var keyframe = KeyframeAtPlayhead(selected);
            if (selected is null || keyframe is null) return;
            var newEasing = (KeyframeEasing)_keyframeEasingPicker.SelectedIndex;
            if (keyframe.Easing == newEasing) return;
            BeginEdit();
            selected.Keyframes.Remove(keyframe);
            selected.Keyframes.Add(keyframe with { Easing = newEasing });
            CommitEdit();
            QueueEffectRefresh(selected);
        };
        animation.Children.Add(_keyframeEasingPicker);

        _keyframeListText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 10,
            Foreground = Brush.Parse("#9DAEC7")
        };
        animation.Children.Add(_keyframeListText);
        body.Children.Add(animation);

        body.Children.Add(new TextBlock
        {
            Text = "Drag blue fade handles on the timeline to adjust transitions. " +
                   "Drag gold keyframe diamonds horizontally, or edit their time/value in the curve graph. " +
                   "Double-click the graph to create a keyframe. Choose easing for the point at the playhead. " +
                   "Overlapping clips are needed for cross dissolves and crossfades.",
            TextWrapping = TextWrapping.Wrap, FontSize = 10, LineHeight = 16,
            Foreground = Brush.Parse("#A6B8D0")
        });

        var scroll = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        return PanelFrame("inspector", root);
    }

    private void EditTitle(Func<TitleGraphic, TitleGraphic> update)
    {
        if (_updatingEffects) return;
        var clip = SelectedClip();
        if (clip?.Title is not { } current) return;
        var updated = update(current);
        if (updated == current) return;
        try { GraphicOverlayService.Validate(updated); }
        catch (InvalidDataException ex)
        {
            SetStatus(ex.Message);
            return;
        }
        BeginEffectEdit();
        clip.Title = updated;
        if (updated.Layout != TitleLayout.Caption)
        {
            clip.CaptionWords.Clear();
            clip.CaptionGroupId = "";
            clip.Title = clip.Title with { HighlightWordIndex = -1 };
        }
        MarkDirty();
        _stillCache.Clear();
        QueueEffectRefresh(clip);
    }

    private Control BuildTitleEditor()
    {
        _titleEffectsSection = new StackPanel { Spacing = 8 };
        var panel = _titleEffectsSection;
        panel.Children.Add(SectionTitle("TEXT / TITLE GRAPHIC"));

        _titleText = new TextBox
        {
            Text = "Your title", AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 76, MaxHeight = 125, FontSize = 12,
            Watermark = "Enter your title or lower-third text…"
        };
        _titleText.TextChanged += (_, _) =>
            EditTitle(t => t with { Text = _titleText.Text ?? "" });
        panel.Children.Add(_titleText);

        panel.Children.Add(new TextBlock
        {
            Text = "Title layout", FontSize = 11,
            Foreground = Brush.Parse("#DCE4F2")
        });
        _titleLayout = new ComboBox
        {
            ItemsSource = new[] { "Centred title", "Lower third", "Top title", "Captions" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _titleLayout.SelectionChanged += (_, _) =>
        {
            if (_titleLayout.SelectedIndex >= 0)
                EditTitle(t => t with { Layout = (TitleLayout)_titleLayout.SelectedIndex });
        };
        panel.Children.Add(_titleLayout);

        var fontRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 5 };
        _titleFont = new TextBox { Text = "Arial", Watermark = "Font family", FontSize = 12 };
        void CommitFont()
        {
            var family = (_titleFont?.Text ?? "").Trim();
            if (family.Length > 0)
                EditTitle(t => t with { FontFamily = family });
        }
        _titleFont.LostFocus += (_, _) => CommitFont();
        _titleFont.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitFont();
            e.Handled = true;
        };
        _titleWeight = new ComboBox { ItemsSource = new[] { "Regular", "Bold" },
            SelectedIndex = 1, Width = 95 };
        _titleWeight.SelectionChanged += (_, _) =>
        {
            if (_titleWeight.SelectedIndex >= 0)
                EditTitle(t => t with { Bold = _titleWeight.SelectedIndex == 1 });
        };
        Grid.SetColumn(_titleWeight, 1);
        fontRow.Children.Add(_titleFont);
        fontRow.Children.Add(_titleWeight);
        panel.Children.Add(fontRow);

        panel.Children.Add(TitleNumber("Font size (1080p px)", 18, 240, 92,
            (t, n) => t with { FontSize = n }, out _titleSize));
        panel.Children.Add(TitleColor("Text colour", "#FFFFFFFF",
            (t, c) => t with { Color = c }, out _titleColor));
        panel.Children.Add(TitleColor("Outline colour", "#D9000000",
            (t, c) => t with { OutlineColor = c }, out _titleOutlineColor));
        panel.Children.Add(TitleNumber("Outline width", 0, 24, 4,
            (t, n) => t with { OutlineWidth = n }, out _titleOutline));

        panel.Children.Add(SectionTitle("SHADOW AND PANEL"));
        panel.Children.Add(TitleColor("Shadow colour", "#99000000",
            (t, c) => t with { ShadowColor = c }, out _titleShadowColor));
        panel.Children.Add(TitleNumber("Shadow X", -32, 32, 5,
            (t, n) => t with { ShadowX = n }, out _titleShadowX));
        panel.Children.Add(TitleNumber("Shadow Y", -32, 32, 6,
            (t, n) => t with { ShadowY = n }, out _titleShadowY));
        panel.Children.Add(TitleNumber("Shadow blur", 0, 24, 3,
            (t, n) => t with { ShadowBlur = n }, out _titleShadowBlur));
        panel.Children.Add(TitleColor("Lower-third panel", "#AA101726",
            (t, c) => t with { PanelColor = c }, out _titlePanelColor));
        panel.Children.Add(SectionTitle("ONE-CLICK TITLE ANIMATION"));
        var animationButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5
        };
        foreach (var (name, preset) in new[]
        {
            ("Fade", "fade"), ("Slide up", "slide"), ("Pop", "pop")
        })
        {
            var button = new Button { Content = name, Padding = new Thickness(8, 5) };
            button.Click += (_, _) => ApplyTitleAnimation(preset);
            animationButtons.Children.Add(button);
        }
        panel.Children.Add(animationButtons);
        var advancedMotion = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        foreach (var (name, preset) in new[]
        {
            ("Fly left", "fly-left"), ("Fly right", "fly-right"),
            ("Drift", "drift"), ("Spin", "spin")
        })
        {
            var button = new Button { Content = name, Padding = new Thickness(7, 5) };
            button.Click += (_, _) => ApplyTitleAnimation(preset);
            advancedMotion.Children.Add(button);
        }
        panel.Children.Add(advancedMotion);
        panel.Children.Add(BuildMotionGraphicsPanel());

        panel.Children.Add(new TextBlock
        {
            Text = "Use #RRGGBB or #AARRGGBB hex colours. Position, zoom, " +
                   "rotation, opacity and video fades below animate this title " +
                   "using the standard keyframe graph.",
            TextWrapping = TextWrapping.Wrap, FontSize = 10,
            Foreground = Brush.Parse("#A9BBD4")
        });
        return panel;
    }

    private void ApplyTitleAnimation(string preset)
    {
        var clip = SelectedClip();
        if (clip?.Title is null) return;
        CommitEdit(); // Close any pending text/slider transaction first.
        BeginEdit();
        var seconds = Math.Min(.65, clip.Duration / 2);
        clip.VideoTransition = VideoTransitionKind.Dissolve;
        clip.VideoFadeIn = Math.Min(.4, clip.Duration / 3);
        clip.VideoFadeOut = Math.Min(.4, clip.Duration / 3);
        if (preset == "slide")
        {
            clip.Keyframes.RemoveAll(k => k.Property == ClipKeyframeProperty.PositionY);
            clip.SetKeyframe(ClipKeyframeProperty.PositionY, 0,
                Math.Clamp(clip.PositionY + 130, -540, 540),
                KeyframeEasing.EaseOut);
            clip.SetKeyframe(ClipKeyframeProperty.PositionY, seconds, clip.PositionY);
        }
        else if (preset == "pop" || preset == "drift")
        {
            clip.Keyframes.RemoveAll(k => k.Property == ClipKeyframeProperty.Zoom);
            clip.SetKeyframe(ClipKeyframeProperty.Zoom, 0,
                Math.Clamp(clip.Zoom * (preset == "drift" ? 1.2 : .7), .25, 4),
                KeyframeEasing.EaseOut);
            clip.SetKeyframe(ClipKeyframeProperty.Zoom, seconds, clip.Zoom);
        }
        else if (preset == "fly-left" || preset == "fly-right")
        {
            clip.Keyframes.RemoveAll(k => k.Property == ClipKeyframeProperty.PositionX);
            clip.SetKeyframe(ClipKeyframeProperty.PositionX, 0,
                Math.Clamp(clip.PositionX + (preset == "fly-left" ? -460 : 460),
                    -960, 960), KeyframeEasing.EaseOut);
            clip.SetKeyframe(ClipKeyframeProperty.PositionX, seconds, clip.PositionX);
        }
        else if (preset == "spin")
        {
            clip.Keyframes.RemoveAll(k => k.Property == ClipKeyframeProperty.Rotation);
            clip.SetKeyframe(ClipKeyframeProperty.Rotation, 0,
                Math.Clamp(clip.RotationDegrees - 45, -180, 180),
                KeyframeEasing.EaseOut);
            clip.SetKeyframe(ClipKeyframeProperty.Rotation, seconds,
                clip.RotationDegrees);
        }
        CommitEdit();
        QueueEffectRefresh(clip);
        SetStatus($"Applied {preset} animation to {clip.Name}.");
    }

    private Control TitleNumber(string label, double min, double max, double initial,
        Func<TitleGraphic, double, TitleGraphic> transform, out Slider slider)
    {
        var field = new StackPanel { Spacing = 3 };
        field.Children.Add(new TextBlock
        {
            Text = label, FontSize = 11, Foreground = Brush.Parse("#DCE4F2")
        });
        var control = new Slider
        {
            Minimum = min, Maximum = max, Value = initial,
            SmallChange = 1, LargeChange = 5
        };
        control.ValueChanged += (_, _) =>
            EditTitle(t => transform(t, Math.Round(control.Value, 1)));
        field.Children.Add(control);
        slider = control;
        return field;
    }

    private Control TitleColor(string label, string initial,
        Func<TitleGraphic, string, TitleGraphic> transform, out TextBox box)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,110"), ColumnSpacing = 6 };
        row.Children.Add(new TextBlock
        {
            Text = label, FontSize = 11,
            Foreground = Brush.Parse("#DCE4F2"),
            VerticalAlignment = VerticalAlignment.Center
        });
        var entry = new TextBox { Text = initial, FontSize = 11 };
        void Commit()
        {
            var color = (entry.Text ?? "").Trim();
            if (!GraphicOverlayService.IsColor(color))
            {
                SetStatus("Enter a colour using #RRGGBB or #AARRGGBB.");
                UpdateInspector();
                return;
            }
            EditTitle(t => transform(t, color.ToUpperInvariant()));
        }
        entry.LostFocus += (_, _) => Commit();
        entry.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Commit();
            e.Handled = true;
        };
        Grid.SetColumn(entry, 1);
        row.Children.Add(entry);
        box = entry;
        return row;
    }

    private static TextBlock SectionTitle(string title) => new()
    {
        Text = title, FontSize = 10, FontWeight = FontWeight.Bold,
        Foreground = Brush.Parse("#8CA7D7"), Margin = new Thickness(0, 5, 0, 0)
    };

    private ComboBox BuildEffectPicker(string label, string[] options,
        Action<TimelineClip, int> setter)
    {
        var picker = new ComboBox
        {
            ItemsSource = options,
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || picker.SelectedIndex < 0) return;
            var clip = SelectedClip();
            if (clip is null) return;
            BeginEdit();
            setter(clip, picker.SelectedIndex);
            CommitEdit();
            QueueEffectRefresh(clip);
        };
        ToolTip.SetTip(picker, label);
        return picker;
    }

    private static void SetVideoFade(TimelineClip clip, bool incoming, double seconds)
    {
        if (incoming) clip.VideoFadeIn = Math.Min(seconds, clip.Duration);
        else clip.VideoFadeOut = Math.Min(seconds, clip.Duration);
        if (seconds > 0 && clip.VideoTransition == VideoTransitionKind.None)
            clip.VideoTransition = VideoTransitionKind.Dissolve;
        clip.ClampTransitionsToDuration(clip.Duration);
    }

    private static void SetAudioFade(TimelineClip clip, bool incoming, double seconds)
    {
        if (incoming) clip.AudioFadeIn = Math.Min(seconds, clip.Duration);
        else clip.AudioFadeOut = Math.Min(seconds, clip.Duration);
        if (seconds > 0 && clip.AudioTransition == AudioTransitionKind.None)
            clip.AudioTransition = AudioTransitionKind.Fade;
        clip.ClampTransitionsToDuration(clip.Duration);
    }

    private static ClipKeyframeProperty? PropertyForSlider(string title) => title switch
    {
        "Rotation" => ClipKeyframeProperty.Rotation,
        "Zoom" => ClipKeyframeProperty.Zoom,
        "Position X" => ClipKeyframeProperty.PositionX,
        "Position Y" => ClipKeyframeProperty.PositionY,
        "Volume" => ClipKeyframeProperty.VolumeDb,
        "Adjustment strength" => ClipKeyframeProperty.AdjustmentStrength,
        _ => null
    };

    private double ClipRelativeTime(TimelineClip clip) =>
        Math.Clamp(Math.Round((_project.PlayheadSeconds - clip.Start) * _project.FrameRate) /
            _project.FrameRate, 0, clip.Duration);

    private ClipKeyframeProperty ActiveKeyframeProperty() =>
        (ClipKeyframeProperty)Math.Clamp(_keyframePropertyPicker?.SelectedIndex ?? 0, 0, 5);

    private void AddKeyframeAtPlayhead()
    {
        var clip = SelectedClip();
        if (clip is null || _project.PlayheadSeconds < clip.Start ||
            _project.PlayheadSeconds > clip.Start + clip.Duration)
        {
            SetStatus("Select a clip and move the playhead inside it to add a keyframe.");
            return;
        }
        var property = ActiveKeyframeProperty();
        if (clip.IsAdjustmentLayer !=
            (property == ClipKeyframeProperty.AdjustmentStrength))
        {
            SetStatus("Adjustment layers animate Adjustment strength. " +
                "Other clips use the ordinary transform or audio keyframes.");
            return;
        }
        var time = ClipRelativeTime(clip);
        var value = clip.EffectValue(property, time);
        BeginEdit();
        foreach (var item in property == ClipKeyframeProperty.VolumeDb &&
                 !string.IsNullOrEmpty(clip.LinkGroupId)
            ? TimelineEditing.WithLinkedClips(_project, new[] { clip.Id })
            : new[] { clip })
            item.SetKeyframe(property, time, value);
        CommitEdit();
        QueueEffectRefresh(clip);
        SetStatus($"Added {property} keyframe at {time:0.00}s in {clip.Name}.");
    }

    private void RemoveKeyframeAtPlayhead()
    {
        var clip = SelectedClip();
        if (clip is null) return;
        var property = ActiveKeyframeProperty();
        var time = ClipRelativeTime(clip);
        BeginEdit();
        var changed = false;
        foreach (var item in property == ClipKeyframeProperty.VolumeDb &&
                 !string.IsNullOrEmpty(clip.LinkGroupId)
            ? TimelineEditing.WithLinkedClips(_project, new[] { clip.Id })
            : new[] { clip })
            changed |= item.RemoveKeyframe(property, time);
        CommitEdit();
        if (changed) QueueEffectRefresh(clip);
        SetStatus(changed ? "Keyframe removed." : "No keyframe at this playhead position.");
    }

    private void JumpKeyframe(int direction)
    {
        var clip = SelectedClip();
        if (clip is null) return;
        var property = ActiveKeyframeProperty();
        var time = ClipRelativeTime(clip);
        var frames = clip.Keyframes.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        var target = direction < 0
            ? frames.LastOrDefault(k => k.Time < time - .015)
            : frames.FirstOrDefault(k => k.Time > time + .015);
        if (target is not null) SeekTo(clip.Start + target.Time);
    }

    private ClipKeyframe? KeyframeAtPlayhead(TimelineClip? clip)
    {
        if (clip is null || _project.PlayheadSeconds < clip.Start ||
            _project.PlayheadSeconds > clip.Start + clip.Duration) return null;
        var time = ClipRelativeTime(clip);
        var tolerance = 0.5 / _project.FrameRate + 1e-6;
        return clip.Keyframes.FirstOrDefault(k =>
            k.Property == ActiveKeyframeProperty() &&
            Math.Abs(k.Time - time) <= tolerance);
    }

    private void UpdateEasingSelection(TimelineClip? clip)
    {
        if (_keyframeEasingPicker is null) return;
        var keyframe = KeyframeAtPlayhead(clip);
        var wasUpdating = _updatingEffects;
        _updatingEffects = true;
        try
        {
            _keyframeEasingPicker.IsEnabled = keyframe is not null &&
                clip is not null && !_project.LockedTracks[clip.TrackIndex];
            _keyframeEasingPicker.SelectedIndex =
                (int)(keyframe?.Easing ?? KeyframeEasing.Linear);
        }
        finally { _updatingEffects = wasUpdating; }
    }

    private void RefreshKeyframeList(TimelineClip? clip)
    {
        if (_keyframeListText is null) return;
        if (clip is null)
        {
            _keyframeListText.Text = "Select a timeline clip to edit animation.";
            return;
        }
        var prop = ActiveKeyframeProperty();
        var frames = clip.Keyframes.Where(k => k.Property == prop)
            .OrderBy(k => k.Time).ToArray();
        _keyframeListText.Text = frames.Length == 0
            ? $"No {prop} keyframes. Add ◆ at the playhead to animate."
            : $"{frames.Length} {prop} keyframes (clip-relative):\n" +
              string.Join("\n", frames.Take(12).Select(k =>
                  $"◆ {k.Time:0.00}s  →  {k.Value:0.##}  ·  {k.Easing}")) +
              (frames.Length > 12 ? $"\n… and {frames.Length - 12} more" : "");
    }

    private Control BuildEffectControl(string title, double minimum, double maximum,
        double defaultValue, string unit, Action<TimelineClip, double> write,
        out Slider slider, out TextBox number)
    {
        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,82,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            RowSpacing = 5,
            ColumnSpacing = 7
        };
        layout.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12, Foreground = Brush.Parse("#DCE4F2"),
            VerticalAlignment = VerticalAlignment.Center
        });

        // Grading spans fractional ranges; keyboard and wheel adjustments
        // must not jump directly between extremes on these sliders.
        var grading = title is "Exposure" or "Contrast" or "Saturation" or
            "Vibrance" or "Gamma" or "Temperature" or "Tint" or
            "Shadows" or "Highlights" or "Wipe feather";
        var control = new Slider
        {
            Minimum = minimum, Maximum = maximum, Value = defaultValue,
            SmallChange = grading ? 0.02 : title == "Zoom" ? 0.05 :
                title == "Volume" ? 0.5 : 1,
            LargeChange = grading ? 0.2 : title == "Zoom" ? 0.25 :
                title == "Volume" ? 3 : 10,
            HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 1)
        };
        var entry = new TextBox
        {
            Text = NumberText(defaultValue), Width = 66, FontSize = 11,
            HorizontalContentAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(5, 3)
        };
        var unitLabel = new TextBlock
        {
            Text = unit, FontSize = 10, Foreground = Brush.Parse("#A8B8CF"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var reset = new Button
        {
            Content = "↺", Classes = { "ghost" }, Padding = new Thickness(4, 2)
        };
        ToolTip.SetTip(reset, $"Reset {title}");
        reset.Click += (_, _) => control.Value = defaultValue;

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        right.Children.Add(entry);
        right.Children.Add(unitLabel);
        Grid.SetColumn(right, 1);
        Grid.SetColumn(reset, 2);
        Grid.SetRow(control, 1);
        Grid.SetColumnSpan(control, 3);
        layout.Children.Add(right);
        layout.Children.Add(reset);
        layout.Children.Add(control);

        control.ValueChanged += (_, _) =>
        {
            entry.Text = NumberText(control.Value);
            if (_updatingEffects) return;
            var clip = SelectedClip();
            if (clip is null) return;
            BeginEffectEdit();
            var property = PropertyForSlider(title);
            var animated = property is { } p && clip.Keyframes.Any(k => k.Property == p);
            var time = ClipRelativeTime(clip);
            if (animated && property is { } key)
                clip.SetKeyframe(key, time, control.Value);
            else
                write(clip, control.Value);

            if (title == "Volume" && !string.IsNullOrEmpty(clip.LinkGroupId))
            {
                foreach (var linked in TimelineEditing.WithLinkedClips(_project, new[] { clip.Id }))
                {
                    if (linked.Id == clip.Id) continue;
                    if (animated) linked.SetKeyframe(ClipKeyframeProperty.VolumeDb, time, control.Value);
                    else linked.VolumeDb = control.Value;
                }
            }
            MarkDirty();
            _curveEditor?.InvalidateVisual();
            QueueEffectRefresh(clip);
        };

        void CommitEntry()
        {
            if (double.TryParse(entry.Text, NumberStyles.Float, CultureInfo.CurrentCulture,
                out var value) && double.IsFinite(value))
                control.Value = Math.Clamp(value, minimum, maximum);
            entry.Text = NumberText(control.Value);
        }
        entry.LostFocus += (_, _) => CommitEntry();
        entry.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitEntry();
            e.Handled = true;
        };

        slider = control;
        number = entry;
        return layout;
    }

    private static string NumberText(double number) =>
        number.ToString("0.##", CultureInfo.CurrentCulture);

    private TimelineClip? SelectedClip() =>
        _project.Clips.FirstOrDefault(clip => clip.Id == Timeline.SelectedClipId);

    private void UpdateInspector()
    {
        if (_inspectorBody is null) return;
        var clip = SelectedClip();
        var asset = clip is null ? null : _project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        _inspectorBody.Text = clip is null
            ? "No selection\n\nChoose a clip in the timeline to adjust its video and audio properties."
            : clip.Title is not null
            ? $"EDITABLE TITLE  {clip.Name}\nTRACK  {_project.Tracks[clip.TrackIndex].Name}\nSTART {clip.Start:0.000}s  LENGTH {clip.Duration:0.000}s"
            : $"SOURCE  {clip.Name}\nTRACK  {_project.Tracks[clip.TrackIndex].Name}\n" +
              $"START  {clip.Start:0.000}s   LENGTH  {clip.Duration:0.000}s";

        if (_titleEffectsSection is not null)
            _titleEffectsSection.IsVisible = clip?.Title is not null;
        if (_videoEffectsSection is not null)
            _videoEffectsSection.IsVisible = clip is { IsAudio: false };
        if (_videoTransformSection is not null)
            _videoTransformSection.IsVisible = clip?.IsAdjustmentLayer != true;
        if (_adjustmentStrengthPanel is not null)
            _adjustmentStrengthPanel.IsVisible = clip?.IsAdjustmentLayer == true;
        if (_audioEffectsSection is not null)
            _audioEffectsSection.IsVisible = clip is not null &&
            (clip.IsAudio || (asset?.HasAudio ?? false));
        var clipUnlocked = clip is not null && !_project.LockedTracks[clip.TrackIndex];
        if (_titleEffectsSection is not null) _titleEffectsSection.IsEnabled = clipUnlocked;
        if (_videoEffectsSection is not null) _videoEffectsSection.IsEnabled = clipUnlocked;
        if (_audioEffectsSection is not null) _audioEffectsSection.IsEnabled = clipUnlocked;
        // Keep the animation heading, graph and explanatory text readable
        // even when no clip is selected. Only the editing controls should
        // become disabled (a disabled parent dims all descendants).
        if (_keyframePropertyPicker is not null)
        {
            _keyframePropertyPicker.IsEnabled = clip is not null;
            if (clip?.IsAdjustmentLayer == true &&
                _keyframePropertyPicker.SelectedIndex != 5)
                _keyframePropertyPicker.SelectedIndex = 5;
            else if (clip?.IsAdjustmentLayer != true &&
                _keyframePropertyPicker.SelectedIndex == 5)
                _keyframePropertyPicker.SelectedIndex = 0;
        }
        if (_keyframePreviousButton is not null)
            _keyframePreviousButton.IsEnabled = clip is not null;
        if (_keyframeNextButton is not null)
            _keyframeNextButton.IsEnabled = clip is not null;
        if (_keyframeAddButton is not null)
            _keyframeAddButton.IsEnabled = clipUnlocked;
        if (_keyframeRemoveButton is not null)
            _keyframeRemoveButton.IsEnabled = clipUnlocked;
        if (_curveEditor is not null)
            _curveEditor.IsEnabled = clip is null || clipUnlocked;
        if (_resetClipEffectsButton is not null) _resetClipEffectsButton.IsEnabled = clipUnlocked;

        _updatingEffects = true;
        try
        {
            var title = clip?.Title;
            if (_titleText is not null) _titleText.Text = title?.Text ?? "";
            if (_titleFont is not null) _titleFont.Text = title?.FontFamily ?? "Arial";
            if (_titleLayout is not null)
                _titleLayout.SelectedIndex = (int)(title?.Layout ?? TitleLayout.Center);
            if (_titleWeight is not null)
                _titleWeight.SelectedIndex = (title?.Bold ?? true) ? 1 : 0;
            if (_titleColor is not null) _titleColor.Text = title?.Color ?? "#FFFFFFFF";
            if (_titleOutlineColor is not null)
                _titleOutlineColor.Text = title?.OutlineColor ?? "#D9000000";
            if (_titleShadowColor is not null)
                _titleShadowColor.Text = title?.ShadowColor ?? "#99000000";
            if (_titlePanelColor is not null)
                _titlePanelColor.Text = title?.PanelColor ?? "#AA101726";
            if (_titleSize is not null) _titleSize.Value = title?.FontSize ?? 92;
            if (_titleOutline is not null)
                _titleOutline.Value = title?.OutlineWidth ?? 4;
            if (_titleShadowX is not null) _titleShadowX.Value = title?.ShadowX ?? 5;
            if (_titleShadowY is not null) _titleShadowY.Value = title?.ShadowY ?? 6;
            if (_titleShadowBlur is not null)
                _titleShadowBlur.Value = title?.ShadowBlur ?? 3;
            RefreshMotionGraphicsPanel(title);
            var values = clip?.GetEffectsAt(clip is null ? 0 : ClipRelativeTime(clip));
            SetEffectValue(_rotationSlider, _rotationValue, values?.RotationDegrees ?? 0);
            SetEffectValue(_zoomSlider, _zoomValue, values?.Zoom ?? 1);
            SetEffectValue(_positionXSlider, _positionXValue, values?.PositionX ?? 0);
            SetEffectValue(_positionYSlider, _positionYValue, values?.PositionY ?? 0);
            SetEffectValue(_volumeSlider, _volumeValue, values?.VolumeDb ?? 0);
            SetEffectValue(_opacitySlider, _opacityValue, clip?.Opacity ?? 1);
            SetEffectValue(_adjustmentStrengthSlider, _adjustmentStrengthValue,
                values?.AdjustmentStrength ?? 1);
            // Draggable transition handles can exceed the old fixed 3-second
            // preset range, so the property sliders must show their real value.
            var maxFade = Math.Max(3, clip?.Duration ?? 3);
            if (_videoFadeInSlider is not null) _videoFadeInSlider.Maximum = maxFade;
            if (_videoFadeOutSlider is not null) _videoFadeOutSlider.Maximum = maxFade;
            if (_audioFadeInSlider is not null) _audioFadeInSlider.Maximum = maxFade;
            if (_audioFadeOutSlider is not null) _audioFadeOutSlider.Maximum = maxFade;
            SetEffectValue(_videoFadeInSlider, _videoFadeInValue, clip?.VideoFadeIn ?? 0);
            SetEffectValue(_videoFadeOutSlider, _videoFadeOutValue, clip?.VideoFadeOut ?? 0);
            SetEffectValue(_audioFadeInSlider, _audioFadeInValue, clip?.AudioFadeIn ?? 0);
            SetEffectValue(_audioFadeOutSlider, _audioFadeOutValue, clip?.AudioFadeOut ?? 0);
            if (_effectPresetPicker is not null)
                _effectPresetPicker.SelectedIndex = (int)(clip?.EffectPreset ?? ClipEffectPreset.None);
            if (_canvasFitPicker is not null)
                _canvasFitPicker.SelectedIndex = (int)(clip?.Fit ?? CanvasFit.Fit);
            SyncColorGradeControls(clip);
            SyncColorWorkspaceControls(clip);
            SyncStackEffects(clip);
            SyncMaskPanel(clip);
            SyncKeyingPanel(clip, asset);
            SyncStabilizationPanel(clip, asset);
            SyncTimeRemapPanel(clip);
            if (_videoTransitionPicker is not null)
                _videoTransitionPicker.SelectedIndex = (int)(clip?.VideoTransition ?? VideoTransitionKind.None);
            SyncProfessionalTransitionSettings(clip);
            if (_audioTransitionPicker is not null)
                _audioTransitionPicker.SelectedIndex = (int)(clip?.AudioTransition ?? AudioTransitionKind.None);
            RefreshKeyframeList(clip);
            SyncAudioMixerControls();
            SyncAudioWorkspaceControls();
            UpdateEasingSelection(clip);
            if (_curveEditor is not null)
            {
                _curveEditor.EditedClip = clip;
                _curveEditor.Property = ActiveKeyframeProperty();
                _curveEditor.PlayheadTime = _project.PlayheadSeconds;
                _curveEditor.FrameRate = _project.FrameRate;
                _curveEditor.InvalidateVisual();
            }
        }
        finally { _updatingEffects = false; }
    }

    private static void SetEffectValue(Slider? slider, TextBox? field, double value)
    {
        if (slider is not null) slider.Value = value;
        if (field is not null) field.Text = NumberText(value);
    }

    private void QueueEffectRefresh(TimelineClip changedClip)
    {
        Timeline.Refresh();
        _effectRefreshCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _effectRefreshCancellation = cancellation;
        var changedId = changedClip.Id;
        _ = RefreshEffectPreviewAsync(changedId, cancellation.Token);
    }

    private async Task RefreshEffectPreviewAsync(string changedId, CancellationToken token)
    {
        try
        {
            // Restart at the current sequence position only after a short
            // delay: moving a slider should not start dozens of FFmpeg processes.
            await Task.Delay(160, token);
            Dispatcher.UIThread.Post(() =>
            {
                if (_closing || token.IsCancellationRequested) return;
                var changed = _project.Clips.FirstOrDefault(c => c.Id == changedId);
                // Every visible layer and independent audio track contributes
                // to the live composite. Editing a lower video track or A2
                // must refresh too, not only the former topmost video.
                if (changed is null ||
                    _project.PlayheadSeconds < changed.Start ||
                    _project.PlayheadSeconds >= changed.Start + changed.Duration)
                    return;
                if (_playingRequested) PlayCurrentSegment();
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

    private void SetStatus(string message) => StatusText.Text = message;

    /// <summary>
    /// A UI action failed but the editor kept running (see UiErrorGuard).
    /// Close any half-finished edit first: otherwise its partial change would
    /// be folded into the next, unrelated undo step instead of its own.
    /// </summary>
    private void OnUiActionFailed(string action, Exception error)
    {
        if (_closing) return;
        if (_pendingEdit is not null)
        {
            try { CommitEdit(); }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex))
            {
                _pendingEdit = null;
                DiagnosticsLog.Write("Could not close the edit of a failed action", ex,
                    includeStack: true);
            }
        }
        SetStatus(UiErrorGuard.Describe(action, error));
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
        if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
        _mediaDragAsset = asset;
        _mediaDragOrigin = e.GetPosition(row);
        _mediaDragPress = e;
    }

    private async void MediaPointerMoved(MediaAsset asset, Control row, PointerEventArgs e)
    {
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
        _timelineDockHeight = new GridLength(390);
        EditorRootGrid.RowDefinitions[4].Height = _timelineDockHeight;
        WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(310);
        WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(290);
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
        var fps = Math.Max(1, _project.FrameRate);
        var current = (long)Math.Round(_project.PlayheadSeconds * fps,
            MidpointRounding.AwayFromZero);
        var last = Math.Max(0L, (long)Math.Ceiling(
            _project.ActiveSequence.DurationSeconds * fps));
        var next = Math.Clamp(current + direction, 0L, last);
        SeekTo(next / (double)fps);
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
        var symbol = _playingRequested ? "Ⅱ" : "▶";
        TimelinePlayButton.Content = symbol;
        if (_viewerPlayButton is not null) _viewerPlayButton.Content = symbol;
    }

    private void PausePlayback()
    {
        StopReverseShuttle();
        var wasPlaying = _playingRequested;
        _playingRequested = false;
        _activePlaybackGeneration = -1;
        _compositePlayer.Stop();
        ResetAudioMeters();
        ResetAudioWorkspaceTelemetry();
        SetPlayButtons();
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
        PausePlayback();
        _project.PlayheadSeconds = Math.Max(0, time);
        UpdateTimecode();
        Timeline.Refresh();
        UpdateInspector();
        QueueStillPreview();
    }

    private void OnTimelineSeek()
    {
        PausePlayback();
        UpdateTimecode();
        UpdateInspector();
        QueueStillPreview();
    }

    private RenderSequence CapturePreviewSequence()
    {
        var source = TimelineRenderService.Capture(_project);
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
        _stillCache.Clear();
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
            _compositePlayer.Stop();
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

    private void PlayCurrentSegment()
    {
        if (!_playingRequested || _closing) return;
        _seekCancellation?.Cancel();
        RequestRenderCacheSchedule();
        try
        {
            // The exact same graph feeds live preview and MP4 export. It
            // composites every video layer, renders black gaps, and mixes all audio
            // audio (plus legacy embedded audio) without duplication.
            var sequence = CapturePreviewSequence();
            if (_project.PlayheadSeconds >= sequence.DurationSeconds - .001)
            {
                PausePlayback();
                SetStatus("Playback reached the end of the timeline.");
                return;
            }
            _lastPlaybackUiFrame = -1;
            _activePlaybackGeneration = _compositePlayer.Play(sequence,
                _project.PlayheadSeconds, _decodeMode);
            _previewBackendLabel = "Buffering composite preview • continuous audio clock";
            if (_viewerDetail is not null)
                _viewerDetail.Text = _previewBackendLabel;
            SetStatus($"Buffering continuous timeline preview at {_project.PlayheadSeconds:0.00}s…");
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

        _project.PlayheadSeconds = end;
        UpdateTimecode();
        Timeline.Refresh();
        // The player owns all internal FFmpeg windows. This callback occurs
        // after the actual audio output clock reaches the sequence end.
        // Do not restart the player at a window boundary.
        PausePlayback();
        SetStatus("Playback reached the end of the complete timeline.");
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
            _compositePlayer.Stop();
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
        // Reassess the retained still-cache budget once per telemetry tick.
        // GC / system memory pressure may change while the user plays a
        // sequence; a bounded queue alone does not bound the UI still LRU.
        _stillCache.SetCapacity(AdaptivePreviewPolicy.StillCacheFrames());
        var observed = sample.Presented + sample.Dropped;
        var percentage = observed == 0 ? 0 : sample.Dropped * 100.0 / observed;
        var cacheMiB = _stillCache.EstimatedBytes / (1024.0 * 1024);
        var quality = _previewResolutionMode == PreviewResolutionMode.Adaptive &&
            _compositePlayer.SlowPreviewWindows >= 2
            ? "Auto→Fast" : _previewResolutionMode.ToString();
        _viewerDetail.Text = $"{_previewBackendLabel} • {quality} • dropped " +
            $"{sample.Dropped}/{observed} ({percentage:0.0}%) • " +
            $"late {sample.MaximumLatenessMs:0} ms • stills {cacheMiB:0} MiB";
    }

    private void OnPlaybackFailure(int generation, string error)
    {
        if (_closing || generation != _activePlaybackGeneration) return;
        if (error.StartsWith("Audio preview:", StringComparison.Ordinal))
        {
            SetStatus(error);
            return;
        }
        PausePlayback();
        DiagnosticsLog.Write("Preview playback failure: " + error);
        SetStatus($"Preview error: {error}");
    }

    private void DisplayFrame(PreviewFrame frame)
    {
        if (_closing || (!_playingRequested && frame.Generation >= 0) ||
            (frame.Generation >= 0 && frame.Generation != _activePlaybackGeneration))
            return;
        if (_previewBitmap is null || _viewerImage is null) return;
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
        // Sampling the already-composited display frame avoids spawning
        // an additional FFmpeg decoder for histogram/waveform/vectorscope.
        UpdateVideoScopes(frame);

        if (frame.Generation >= 0)
        {
            _project.PlayheadSeconds = frame.TimelineTime;
            var frameNumber = (int)Math.Round(
                frame.TimelineTime * _project.FrameRate);

            // Cache a few recent, fully composited playback frames so
            // pausing, stepping back or scrubbing nearby is instant.
            // Pooled decoder frames MUST be copied before FrameReady
            // returns them to ArrayPool<byte>.
            if (frameNumber % 6 == 0)
            {
                var copy = new byte[FfmpegMediaService.FrameByteCount];
                Buffer.BlockCopy(frame.Pixels, 0, copy, 0, copy.Length);
                _stillCache.Store(_revision, frameNumber,
                    _proxies.Revision, copy);
            }

            // Timeline.Refresh invalidates a much larger visual tree
            // than the preview bitmap. Update it around ten times per
            // second instead of thirty; the image still displays at
            // native preview cadence. Pause commits the final position.
            if (_lastPlaybackUiFrame < 0 ||
                Math.Abs(frameNumber - _lastPlaybackUiFrame) >= 3)
            {
                _lastPlaybackUiFrame = frameNumber;
                UpdateTimecode();
                Timeline.Refresh();
                OnRenderCachePlaybackFrame(frame.TimelineTime);
            }
        }
    }

    private void QueueStillPreview()
    {
        if (_playingRequested || _closing) return;
        RequestRenderCacheSchedule();
        _stillCache.SetCapacity(AdaptivePreviewPolicy.StillCacheFrames());
        if (_project.Clips.Count == 0)
        {
            _videoScopes?.Reset();
            _lastScopeFrame = -1;
            _seekCancellation?.Cancel();
            _seekBurstActive = false;
            if (_viewerImage is not null) _viewerImage.IsVisible = false;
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
            var frame = (int)Math.Round(
                _project.PlayheadSeconds * _project.FrameRate);
            var proxyRevision = _proxies.Revision;
            var covered = _seekBurstActive &&
                _seekCancellation is { IsCancellationRequested: false } &&
                _seekBurstRevision == revision &&
                _seekBurstProxyRevision == proxyRevision &&
                frame >= _seekBurstStartFrame &&
                frame <= _seekBurstEndFrame;

            if (_stillCache.TryGet(revision, frame, proxyRevision, out var cached))
            {
                if (!covered)
                    _seekCancellation?.Cancel();
                DisplayFrame(new PreviewFrame(-1, cached, _project.PlayheadSeconds));
                return;
            }

            // One FFmpeg seek is already decoding this range. Keep it
            // alive when the user advances a frame or two instead of
            // killing it and launching another process on each step.
            if (covered) return;

            _seekCancellation?.Cancel();
            _seekBurstActive = false;
            var sequence = CapturePreviewSequence();
            if (_project.PlayheadSeconds >= sequence.DurationSeconds)
            {
                if (_viewerImage is not null) _viewerImage.IsVisible = false;
                if (_previewPlaceholder is not null)
                {
                    _previewPlaceholder.Text = "END OF TIMELINE";
                    _previewPlaceholder.IsVisible = true;
                }
                return;
            }

            // A reusable seek-decoder session progressively warms the next
            // fraction of a second. A nearby second seek attaches to the
            // same active process rather than relaunching a new FFmpeg graph.
            // Bound the prefetch size by complexity and memory pressure.
            var warmWindow = TimelinePreviewGraph.VideoWindowSeconds(
                sequence, frame / (double)_project.FrameRate);
            var maxFramesToWarm = Math.Min(
                AdaptivePreviewPolicy.PrefetchFrames(sequence,
                    frame / (double)_project.FrameRate, _previewResolutionMode),
                Math.Max(1, (int)Math.Ceiling(warmWindow * _project.FrameRate)));
            var remainingFrames = Math.Max(1, (int)Math.Ceiling(
                (sequence.DurationSeconds - frame / (double)_project.FrameRate) *
                _project.FrameRate - .0001));
            var framesToWarm = Math.Min(maxFramesToWarm, remainingFrames);
            var cancellation = new CancellationTokenSource();
            _seekCancellation = cancellation;
            _seekBurstActive = true;
            _seekBurstStartFrame = frame;
            _seekBurstEndFrame = frame + framesToWarm - 1;
            _seekBurstRevision = revision;
            _seekBurstProxyRevision = proxyRevision;
            _ = WarmCompositeStillsAsync(sequence, frame, framesToWarm,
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
            SetStatus($"Cannot preview timeline: {ex.Message}");
        }
    }

    private async Task WarmCompositeStillsAsync(RenderSequence sequence,
        int firstFrame, int frameCount, long revision, int proxyRevision,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            // Wait for the seek gesture to settle, but do not postpone
            // the first frame until all ten frames have decoded.
            await Task.Delay(55, token);
            var start = firstFrame / (double)sequence.FramesPerSecond;
            await _stillDecodeGate.WaitAsync(token);
            try
            {
            token.ThrowIfCancellationRequested();
            await Task.Run(() => FfmpegTimelinePreviewPlayer.DecodeStillBurstAsync(
                sequence, start, frameCount, _decodeMode, async (offset, pixels) =>
                {
                    var frameNumber = firstFrame + offset;
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (_closing || token.IsCancellationRequested ||
                            revision != _revision ||
                            proxyRevision != _proxies.Revision)
                            return;

                        _stillCache.Store(revision, frameNumber, proxyRevision, pixels);
                        var requested = (int)Math.Round(
                            _project.PlayheadSeconds * _project.FrameRate);
                        if (!_playingRequested && requested == frameNumber)
                            DisplayFrame(new PreviewFrame(-1, pixels,
                                frameNumber / (double)_project.FrameRate));
                    }).GetTask();
                }, token, _renderCache, _previewResolutionMode), token);
            }
            finally { _stillDecodeGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closing && !token.IsCancellationRequested)
                    DiagnosticsLog.Write("Composite still preview failed", ex);
                    SetStatus($"Composite still preview failed: {ex.Message}");
            });
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_seekCancellation, cancellation))
                {
                    _seekBurstActive = false;
                    _seekCancellation = null;
                }
                // A completed burst no longer owns a native process or
                // cancellation registration. Dispose each CTS even when
                // it was superseded by another seek.
                cancellation.Dispose();
            });
        }
    }

    private void MainWindow_FrameStepKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _closing) return;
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
        if (e.Source is TextBox or ComboBox or Slider or NumericUpDown)
            return;
        if (command is "StepBack" or "StepForward")
            StepFrame(command == "StepForward" ? 1 : -1);
        else DispatchKeyboardWorkflow(command);
        e.Handled = true;
    }

    private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        // Text editors keep their character/navigation keys. Application-level
        // save/open/delivery shortcuts remain accessible while editing text.
        var editingText = e.Source is TextBox or ComboBox or Slider or NumericUpDown;
        var command = EditingShortcuts.Match(_editingShortcuts, e.Key, e.KeyModifiers);
        if (command is null) return;
        if (editingText && command is not ("Save" or "SaveAs" or "Open" or "New" or "Export"))
            return;
        DispatchShortcut(command, new RoutedEventArgs());
        e.Handled = true;
    }
}
