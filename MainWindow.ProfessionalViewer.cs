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
                if (_nativeHdrMonitor is not null) { _nativeHdrMonitor.Activate(); return; }
                var project = _project;
                var sequence = project.ActiveSequenceId;
                var revision = _revision;
                var proxies = _proxies.Revision;
                // Confidence monitoring must not inherit the main viewer's effect bypass/proxy substitution.
                var snapshot = TimelineRenderService.Capture(project);
                var plan = GpuCompositePlan.BuildHdrMonitor(snapshot, project.Media.ToArray(),
                    NativeHdrMonitorWindow.RenderWidth, NativeHdrMonitorWindow.RenderHeight);
                var window = new NativeHdrMonitorWindow(plan, project.ColourSettings, () =>
                    !_closing && ReferenceEquals(project, _project) &&
                    sequence == project.ActiveSequenceId && revision == _revision &&
                    proxies == _proxies.Revision ? project.PlayheadSeconds : null);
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
                (!_gpuCompositeChanging &&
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
            SetProfessionalText(_professionalMonitorStatus, label);
            SetProfessionalTip(_professionalMonitorStatus, label);
        }
    }
}
