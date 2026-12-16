using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// PR6 monitor-only tools. None of these settings are stored in the project,
/// passed into a RenderSequence, or used by final export. HDR10/PQ/HLG
/// inputs are converted by the existing FFmpeg colour-managed pipeline
/// before this BGRA8 D3D11 presentation path.
/// </summary>
public partial class MainWindow
{
    private NativeHdrMonitorWindow? _nativeHdrMonitor;
    private NativeHdrMonitorView? _embeddedHdr;
    private Grid? _hdrViewerSurface;
    private Task _embeddedHdrRetirement=Task.CompletedTask;
    private Button? _embeddedHdrButton;
    private CancellationTokenSource? _embeddedHdrPreparation;
    private Task _embeddedHdrPreparationTask=Task.CompletedTask;

    // Native child HWNDs cannot be composited with Avalonia editor overlays.
    // Return to the ordinary viewer before interactive comparison or editing.
    private bool HdrViewerToolsCompatible() =>
        !_viewerBypassEffects && !_viewerTransformEnabled && !_viewerMotionPathEnabled && !_viewerGuidesEnabled &&
        _professionalGuide == ViewerGuideMode.Off &&
        _professionalSignal == ViewerSignalMode.Clean &&
        (_viewerComparison?.Mode ?? ViewerComparisonMode.After) == ViewerComparisonMode.After &&
        _keyColorPicker?.Active != true && _maskOverlay?.Editable != true;

    private bool HasEligibleHdrFirstPlan() =>
        _embeddedHdr is { IsReady: true, IsCurrent: true } && !_closing && HdrViewerToolsCompatible() &&
        !IsCurrentFidelityRejected() && GpuWorkloadAdmission.Shared.NativeGpuAllowed &&
        _gpuCompositePlan is null && _nativeGpuSurface?.IsReady != true &&
        _d3dInteropPreview?.IsReady != true;

    private void ToggleEmbeddedHdr()
    {
        if(_embeddedHdrPreparation is { } pending){pending.Cancel();return;}
        if(!_embeddedHdrPreparationTask.IsCompleted)return;
        _embeddedHdrPreparationTask=ToggleEmbeddedHdrAsync();
    }

    private async Task ToggleEmbeddedHdrAsync()
    {
        if (_embeddedHdrPreparation is { } preparing) { preparing.Cancel(); return; }
        if (_embeddedHdr is { } existing) { existing.Invalidate(); return; }
        if (_closing || _hdrViewerSurface is null || !_embeddedHdrRetirement.IsCompleted) return;
        NativeHdrCachePlayback? cached = null;
        try
        {
            if (!OperatingSystem.IsWindows() || RendererTransitionBusy || _gpuCompositePlan is not null ||
                _nativeGpuSurface?.IsReady == true || _d3dInteropPreview?.IsReady == true ||
                _nativeHdrMonitor is not null || !HdrViewerToolsCompatible() || IsCurrentFidelityRejected())
                throw new NotSupportedException("Disable other GPU modes and viewer editing overlays before enabling native HDR.");
            var project=_project;
            var sequence=project.ActiveSequenceId;
            var revision=_revision;
            var proxies=_proxies.Revision;
            var snapshot=ApplyClipIntermediates(TimelineRenderService.Capture(project));
            if(snapshot.Clips.Any(c=>c.PreviewIntermediate is not null))
                throw new NotSupportedException("Restore active independent clip intermediates before enabling native HDR; their FFV1 alpha decode requires software preview.");
            var media=project.Media.ToArray();
            var quality=_previewResolutionMode;
            var playhead=project.PlayheadSeconds;
            var (width,height)=NativeHdrQualityPolicy.Select(snapshot,quality);
            if (NativeGpuPrerender.HdrEnabled && _renderCache.Enabled)
            {
                using var preparation = new CancellationTokenSource();
                _embeddedHdrPreparation = preparation;
                UpdateRendererTransitionButtons();
                try
                {
                    cached = await Task.Run(() => NativeHdrCachePlayback.PrepareAsync(_renderCache,
                        snapshot, width, height, preparation.Token,media,playhead), preparation.Token);
                    preparation.Token.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { DiagnosticsLog.LogIgnored("HDR cache preparation", ex); }
                finally { _embeddedHdrPreparation = null; if (!_closing) UpdateRendererTransitionButtons(); }
            }
            if (_closing || !ReferenceEquals(project,_project) || sequence!=project.ActiveSequenceId ||
                revision!=_revision || proxies!=_proxies.Revision || quality!=_previewResolutionMode || RendererTransitionBusy ||
                !HdrViewerToolsCompatible() || _gpuCompositePlan is not null ||
                _nativeGpuSurface?.IsReady == true || _d3dInteropPreview?.IsReady == true ||
                _nativeHdrMonitor is not null || IsCurrentFidelityRejected()) return;
            if (cached is not null && !cached.IsCurrent) { cached.Dispose(); cached = null; }
            var plan=cached?.Plan ?? GpuCompositePlan.BuildHdrMonitor(snapshot,media,width,height);
            var cacheLease=cached;
            var surface=_hdrViewerSurface;
            var view=new NativeHdrMonitorView(plan,project.ColourSettings,() =>
                !_closing && ReferenceEquals(project,_project) &&
                sequence==project.ActiveSequenceId && revision==_revision &&
                proxies==_proxies.Revision && quality==_previewResolutionMode && (cacheLease is null || cacheLease.IsCurrent) && HdrViewerToolsCompatible() &&
                !IsCurrentFidelityRejected() && GpuWorkloadAdmission.Shared.NativeGpuAllowed &&
                _gpuCompositePlan is null && _nativeGpuSurface?.IsReady!=true &&
                _d3dInteropPreview?.IsReady!=true ? project.PlayheadSeconds : null,
                embedded:true,externalClock:()=>_playingRequested && _activeGpuFirstPlayback,cacheLease:cacheLease,
                width:width,height:height);
            cached=null;
            _embeddedHdr=view;
            view.PresentationModeChanged+=()=>
            {
                if(ReferenceEquals(_embeddedHdr,view))RefreshProfessionalViewerTools();
            };
            view.ScopesInvalidated+=() =>
            {
                if (!ReferenceEquals(_embeddedHdr,view)) return;
                _nativeScopeSampleAvailable=false;
                _videoScopes?.Reset();
            };
            view.Ready+=() =>
            {
                if (!ReferenceEquals(_embeddedHdr,view) || !HasEligibleHdrFirstPlan()) return;
                SetStatus(cacheLease is null ? "Native HDR10 viewer active; playback uses the mixed-audio clock." :
                    "Native HDR10 cached viewer active; original mixed audio remains live.");
                RefreshProfessionalViewerTools();
                if (_playingRequested) PlayCurrentSegment();
                else if(!view.Covers(project.PlayheadSeconds))QueueStillPreview();
            };
            view.ScopesReady+=sample =>
            {
                if (!ReferenceEquals(_embeddedHdr,view) || !HasEligibleHdrFirstPlan() ||
                    !view.ShowingHdr || !_colourWorkspaceVisible || _videoScopes is null) return;
                _videoScopes.HdrNits=true;
                _videoScopes.Update(sample);
                _nativeScopeSampleAvailable=true;
                RefreshProfessionalScopesStatus();
            };
            view.Withdrawn+=reason =>
            {
                if (!ReferenceEquals(_embeddedHdr,view)) return;
                _embeddedHdr=null;
                var wasGpuFirst=_activeGpuFirstPlayback;
                _activeGpuFirstPlayback=false;
                if (wasGpuFirst) StopOutdatedPlayback();
                _embeddedHdrRetirement=RetireEmbeddedHdrAsync(view,surface);
                _ = RefreshAfterHdrRetirementAsync(_embeddedHdrRetirement);
                _nativeScopeSampleAvailable=false;
                if (_videoScopes is { } scopes) { scopes.HdrNits=false; scopes.Reset(); }
                RefreshProfessionalViewerTools();
                if (_closing) return;
                SetStatus(reason is null ? "Native HDR withdrawn; SDR preview restored." :
                    "Native HDR unavailable: "+reason+"; SDR preview restored.");
                // Avoid re-entering the transport while an edit or a frame
                // deadline is invalidating the view.
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (_closing) return;
                    if (_playingRequested && _activePlaybackGeneration < 0) PlayCurrentSegment();
                    else if (!_playingRequested) QueueStillPreview();
                });
            };
            surface.Children.Add(view);
            UpdateRendererTransitionButtons();
        }
        catch(Exception ex)
        {
            _embeddedHdr?.Invalidate();
            SetStatus("Native HDR viewer unavailable: "+ex.Message);
        }
        finally { cached?.Dispose(); }
    }

    private async Task RefreshAfterHdrRetirementAsync(Task retirement)
    {
        await retirement;
        if (!_closing && ReferenceEquals(_embeddedHdrRetirement,retirement))
            UpdateRendererTransitionButtons();
    }

    private static async Task RetireEmbeddedHdrAsync(NativeHdrMonitorView view,Grid surface)
    {
        try { await view.ShutdownAsync(); }
        catch(Exception ex) { DiagnosticsLog.LogIgnored("Embedded HDR teardown",ex); }
        finally { surface.Children.Remove(view); }
    }

    private async Task ShutdownEmbeddedHdrAsync()
    {
        _embeddedHdrPreparation?.Cancel();
        await _embeddedHdrPreparationTask;
        _embeddedHdr?.Invalidate();
        await _embeddedHdrRetirement;
    }
    private ProfessionalViewerOverlay? _professionalViewerOverlay;
    private Button? _professionalGuidesButton, _professionalSignalButton,
        _professionalZebraButton, _professionalHdrButton;
    private TextBlock? _professionalMonitorStatus;
    private TextBlock? _professionalScopesNote;
    private bool _professionalGpuScopesSuspended;
    private bool _nativeScopeSampleAvailable;
    private ViewerSignalMode _scopeSignalMode;
    private ViewerGuideMode _professionalGuide = ViewerGuideMode.Off;
    private ViewerSignalMode _professionalSignal = ViewerSignalMode.Clean;
    private double _professionalZebraThreshold = .90;

    private EditorProject? _professionalHdrProject;
    private string? _professionalHdrSequenceId;
    private long _professionalHdrRevision = -1;
    private bool _professionalHasHdrSource;

    private bool CurrentSequenceContainsHdrSource()
    {
        if (!ReferenceEquals(_professionalHdrProject, _project) ||
            _professionalHdrSequenceId != _project.ActiveSequenceId ||
            _professionalHdrRevision != _revision)
        {
            _professionalHasHdrSource = ProfessionalViewerPolicy.HasHdrSource(_project);
            _professionalHdrProject = _project;
            _professionalHdrSequenceId = _project.ActiveSequenceId;
            _professionalHdrRevision = _revision;
        }
        return _professionalHasHdrSource;
    }

    private bool ProfessionalGpuDisplayActive() =>
        _gpuCompositeSurface?.IsVisible == true && HasEligibleGpuFirstPlan();

    private static void SetProfessionalText(TextBlock control, string value)
    {
        if (control.Text != value) control.Text = value;
    }

    private static void SetProfessionalButton(Button control, string value)
    {
        if (!Equals(control.Content, value)) control.Content = value;
    }

    private static void SetProfessionalTip(Control control, string value)
    {
        if (!Equals(ToolTip.GetTip(control), value)) ToolTip.SetTip(control, value);
    }

    private void AddProfessionalViewerTools(StackPanel tools)
    {
        Button Tool(string label, string description, Action change)
        {
            var control = new Button
            {
                Content = label, Classes = { "ghost" }, FontSize = 11,
                Padding = new Avalonia.Thickness(9, 5)
            };
            ToolTip.SetTip(control, description);
            control.Click += (_, _) => change();
            tools.Children.Add(control);
            return control;
        }

        _professionalGuidesButton = Tool("Safe guides: Off",
            "Cycle action/title safe (90%/80%), thirds, centre crosshair, " +
            "and a 2.39:1 cinema crop preview. Guides never export.",
            () =>
            {
                _professionalGuide = (ViewerGuideMode)(
                    ((int)_professionalGuide + 1) % 5);
                RefreshProfessionalViewerTools();
            });
        _professionalSignalButton = Tool("Signal: Clean",
            "GPU-only Rec.709 display-referred zebra/false-colour. HDR " +
            "sources are inspected AFTER FFmpeg tone mapping to SDR; this " +
            "does not measure HDR nits or change final output.",
            () =>
            {
                _professionalSignal = (ViewerSignalMode)(
                    ((int)_professionalSignal + 1) % 3);
                RefreshProfessionalViewerTools();
                if (!_playingRequested && _gpuCompositeSurface?.IsReady == true)
                    TryPresentGpuStill();
            });
        _professionalZebraButton = Tool("Zebra: 90%",
            "Set zebra warning to 85%, 90%, 95% or 98% of SDR " +
            "display-referred luma (not HDR peak nits).",
            () =>
            {
                _professionalZebraThreshold = _professionalZebraThreshold switch
                {
                    < .88 => .90,
                    < .93 => .95,
                    < .97 => .98,
                    _ => .85
                };
                RefreshProfessionalViewerTools();
                if (!_playingRequested && _gpuCompositeSurface?.IsReady == true)
                    TryPresentGpuStill();
            });

        _professionalHdrButton = new Button
        {
            Content = "HDR → GPU SDR", Classes = { "ghost" },
            Padding = new Avalonia.Thickness(9, 5), FontSize = 11
        };
        // The established transactional, cancellable FFmpeg preparation
        // is already colour-managed. Reuse it; do NOT introduce a fake
        // PQ/HLG-to-BGRA8 native decoder or silently switch export output.
        _professionalHdrButton.Click += PrepareAdvancedGpu_Click;
        ToolTip.SetTip(_professionalHdrButton,
            "Explicit HDR monitoring: FFmpeg prepares a tone-mapped " +
            "Rec.709 preview, then native D3D11VA/HLSL displays it. " +
            "This is SDR GPU monitoring, not a native HDR10 swapchain. " +
            "The source HDR working space and final HDR export remain intact. " +
            "Requires an eligible 16:9 sequence no longer than five minutes.");
        tools.Children.Add(_professionalHdrButton);
        _embeddedHdrButton = Tool("Native HDR: Off",
            "Present a native HDR10 swapchain inside the main viewer; uses original media or verified complete HDR intermediates with the audio-master playback scheduler. Editing overlays require SDR fallback.",
            ToggleEmbeddedHdr);
        var nativeHdr = new Button
        {
            Content = "Native HDR monitor", Classes = { "ghost" },
            Padding = new Avalonia.Thickness(9, 5), FontSize = 11
        };
        ToolTip.SetTip(nativeHdr, "Delivery-compatible native HDR10 confidence monitor. Requires Windows HDR and matching original 10-bit tagged PQ/HLG video with frame-aligned edits. Unsupported edits retain the SDR viewer.");
        nativeHdr.Click += (_, _) =>
        {
            try
            {
                if (_embeddedHdr is not null || !_embeddedHdrRetirement.IsCompleted)
                    throw new NotSupportedException("Disable the main HDR viewer first.");
                if (_nativeHdrMonitor is not null) { _nativeHdrMonitor.Activate(); return; }
                var project = _project;
                var sequence = project.ActiveSequenceId;
                var revision = _revision;
                var proxies = _proxies.Revision;
                // Confidence monitoring must not inherit the main viewer's effect bypass/proxy substitution.
                var snapshot = TimelineRenderService.Capture(project);
                var (width,height)=NativeHdrQualityPolicy.Select(snapshot,_previewResolutionMode);
                var plan = GpuCompositePlan.BuildHdrMonitor(snapshot, project.Media.ToArray(),width,height);
                var window = new NativeHdrMonitorWindow(plan, project.ColourSettings, () =>
                    !_closing && ReferenceEquals(project, _project) &&
                    sequence == project.ActiveSequenceId && revision == _revision &&
                    proxies == _proxies.Revision ? project.PlayheadSeconds : null,width,height);
                _nativeHdrMonitor = window;
                window.Closed += (_, _) => { if (ReferenceEquals(_nativeHdrMonitor, window)) _nativeHdrMonitor = null; };
                window.Show(this);
            }
            catch (Exception ex) { _nativeHdrMonitor = null; SetStatus("Native HDR monitor unavailable: " + ex.Message); }
        };
        tools.Children.Add(nativeHdr);
        var inspectDisplay = new Button
        {
            Content = "Inspect display", Classes = { "ghost" }, FontSize = 11,
            Padding = new Avalonia.Thickness(9, 5)
        };
        ToolTip.SetTip(inspectDisplay,
            "Query the current Windows DXGI output; this does not enable HDR presentation.");
        inspectDisplay.Click += async (_, _) =>
        {
            var window = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            inspectDisplay.IsEnabled = false;
            try
            {
                var description = await Task.Run(() => NativeGpuCompositor.InspectDisplay(window));
                if (!_closing)
                {
                    SetStatus(description);
                    ToolTip.SetTip(inspectDisplay, description);
                }
            }
            catch (Exception ex)
            {
                if (!_closing) SetStatus("DXGI display inspection failed: " + ex.Message);
            }
            finally { if (!_closing) inspectDisplay.IsEnabled = true; }
        };
        tools.Children.Add(inspectDisplay);
        _professionalMonitorStatus = new TextBlock
        {
            Text = "Rec.709 monitor", FontSize = 10,
            Foreground = Brush.Parse("#BBCFE2"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Avalonia.Thickness(5, 0, 6, 0),
            MaxWidth = 440, TextTrimming = TextTrimming.CharacterEllipsis
        };
        tools.Children.Add(_professionalMonitorStatus);
        RefreshProfessionalViewerTools();
    }

    private void RefreshProfessionalScopesStatus()
    {
        if (_professionalScopesNote is null) return;
        var hdrDisplay=HasEligibleHdrFirstPlan() && _embeddedHdr!.ShowingHdr;
        if (_videoScopes is { } scopes && scopes.HdrNits!=hdrDisplay)
        {
            scopes.HdrNits=hdrDisplay;
            scopes.Reset();
            _nativeScopeSampleAvailable=false;
        }
        if (hdrDisplay)
        {
            SetProfessionalText(_professionalScopesNote,_nativeScopeSampleAvailable ?
                "Native HDR scopes · pre-display PQ / Rec.2020 · luminance in nits." :
                "Waiting for native HDR scope sample.");
            return;
        }
        var gpuDisplay = ProfessionalGpuDisplayActive();
        if (gpuDisplay != _professionalGpuScopesSuspended || _scopeSignalMode != _professionalSignal)
        {
            // No CPU BGRA frame exists for the native presentation path.
            // Clear old plots rather than presenting stale SDR scopes as
            // if they described the live GPU/HDR monitor.
            _videoScopes?.Reset();
            _lastScopeFrame = -1;
            _nativeScopeSampleAvailable = false;
        }
        _professionalGpuScopesSuspended = gpuDisplay;
        _scopeSignalMode = _professionalSignal;
        SetProfessionalText(_professionalScopesNote, gpuDisplay
            ? _professionalSignal != ViewerSignalMode.Clean
                ? "GPU scopes paused while zebra/false colour overlays are active. Select Clean."
                : _nativeScopeSampleAvailable
                    ? "GPU-computed Rec.709 SDR scopes · compact bin readback · not HDR nits."
                    : "Waiting for GPU scope sample (requires rebuilt native DLL; may skip under load)."

            : "Analysing composited SDR BGRA8 preview (Rec.709 chroma " +
              "approximation), up to 10×/s. Not HDR mastering scopes.");
    }

    private void RefreshProfessionalViewerTools()
    {
        if (_professionalViewerOverlay is not null)
        {
            _professionalViewerOverlay.Guide = _professionalGuide;
            _professionalViewerOverlay.CanvasAspect =
                _project.SequenceSettings.AspectRatio;
        }
        var native = ProfessionalGpuDisplayActive();
        if (_embeddedHdrButton is not null)
        {
            SetProfessionalButton(_embeddedHdrButton,_embeddedHdr?.IsReady==true ? "Native HDR: On" :
                _embeddedHdr is not null ? "Native HDR: Opening" :
                _embeddedHdrPreparation is not null ? "Native HDR: Cancel preparation" : "Native HDR: Off");
            _embeddedHdrButton.IsEnabled=_embeddedHdr is not null || _embeddedHdrPreparation is not null ||
                (_embeddedHdrRetirement.IsCompleted && VideoColourManagement.Hdr(_project.ColourSettings.WorkingSpace));
        }
        _gpuCompositeSurface?.ConfigureMonitoring(
            _professionalSignal, _professionalZebraThreshold);

        if (_professionalGuidesButton is not null)
            SetProfessionalButton(_professionalGuidesButton, _professionalGuide switch
            {
                ViewerGuideMode.ActionTitleSafe => "Safe: 90%/80%",
                ViewerGuideMode.Thirds => "Guides: Thirds",
                ViewerGuideMode.Centre => "Guides: Centre",
                ViewerGuideMode.Cinema239 => "Guide: 2.39:1",
                _ => "Safe guides: Off"
            });
        if (_professionalSignalButton is not null)
        {
            SetProfessionalButton(_professionalSignalButton, _professionalSignal switch
            {
                ViewerSignalMode.Zebra => "Signal: Zebra",
                ViewerSignalMode.FalseColour => "Signal: False colour",
                _ => "Signal: Clean"
            });
            _professionalSignalButton.IsEnabled = native;
            if (_professionalSignal == ViewerSignalMode.FalseColour)
                SetProfessionalTip(_professionalSignalButton,
                    "SDR luma false-colour legend: <8% purple; 8–20% blue; " +
                    "20–40% cyan; 40–60% green; 60–80% yellow; " +
                    "80–92% orange; above 92% red. Display-referred Rec.709 " +
                    "only—not HDR nits or clipping.");
            else
                SetProfessionalTip(_professionalSignalButton,
                    "GPU HLSL monitor: Clean / SDR zebras / false colour. " +
                    "No changes to the timeline, cache or final export.");
        }
        if (_professionalZebraButton is not null)
        {
            SetProfessionalButton(_professionalZebraButton,
                "Zebra: " + (_professionalZebraThreshold * 100).ToString("0") + "%");
            _professionalZebraButton.IsEnabled =
                native && _professionalSignal == ViewerSignalMode.Zebra;
        }

        var colour = _project.ColourSettings;
        var hdrSource = CurrentSequenceContainsHdrSource();
        if (_professionalHdrButton is not null)
        {
            _professionalHdrButton.IsEnabled =
                _gpuAdvancedPreparationCancel is not null ||
                (!RendererTransitionBusy &&
                    (VideoColourManagement.Hdr(colour.WorkingSpace) || hdrSource));
            SetProfessionalButton(_professionalHdrButton, _gpuAdvancedPreparationCancel is null
                ? "HDR → GPU SDR" : "Cancel GPU preparation");
        }
        RefreshProfessionalScopesStatus();
        if (_professionalMonitorStatus is not null)
        {
            var prepared = _gpuCompositePlan?.PreparedByFfmpeg == true &&
                native;
            var label = ProfessionalViewerPolicy.MonitoringLabel(colour,
                    prepared, native, hdrSource) +
                (prepared ? (_gpuPreparedMonitorHighQuality
                    ? " · reference 1920×1080" : " · reference 960×540") : "") +
                (native && _gpuCompositeSurface is { } surface
                    ? $" · GPU output {surface.OutputSize.Width}×{surface.OutputSize.Height}" : "") +
                (VideoColourManagement.Hdr(colour.WorkingSpace) || hdrSource
                    ? " · " + ProfessionalViewerPolicy.ToneMapLabel(
                        colour.PreviewToneMap) +
                      " · peak " + colour.HdrPeakNits + " nits (source setting)"
                    : "");
            if (HasEligibleHdrFirstPlan()) label=_embeddedHdr!.ShowingHdr?
                $"Native HDR10 · Rec.2020 · {_embeddedHdr.OutputWidth}×{_embeddedHdr.OutputHeight} · audio master":
                "Colour-managed SDR fallback · HDR cache enabled";
            SetProfessionalText(_professionalMonitorStatus, label);
            SetProfessionalTip(_professionalMonitorStatus, label);
        }
    }
}
