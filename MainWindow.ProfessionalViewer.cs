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
    private ProfessionalViewerOverlay? _professionalViewerOverlay;
    private Button? _professionalGuidesButton, _professionalSignalButton,
        _professionalZebraButton, _professionalHdrButton;
    private TextBlock? _professionalMonitorStatus;
    private TextBlock? _professionalScopesNote;
    private bool _professionalGpuScopesSuspended;
    private ViewerGuideMode _professionalGuide = ViewerGuideMode.Off;
    private ViewerSignalMode _professionalSignal = ViewerSignalMode.Clean;
    private double _professionalZebraThreshold = .90;

    private bool CurrentSequenceContainsHdrSource()
    {
        var ids = _project.Clips.Where(clip => !clip.IsAudio)
            .Select(clip => clip.MediaId).ToHashSet();
        return _project.Media.Any(asset => ids.Contains(asset.Id) &&
            asset.ColourInfo is { } info &&
            VideoColourManagement.Hdr(info.Profile));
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
        var gpuDisplay = _gpuCompositeSurface?.IsReady == true &&
            HasEligibleGpuFirstPlan();
        if (gpuDisplay && !_professionalGpuScopesSuspended)
        {
            // No CPU BGRA frame exists for the native presentation path.
            // Clear old plots rather than presenting stale SDR scopes as
            // if they described the live GPU/HDR monitor.
            _videoScopes?.Reset();
            _lastScopeFrame = -1;
        }
        _professionalGpuScopesSuspended = gpuDisplay;
        _professionalScopesNote.Text = gpuDisplay
            ? "GPU monitor active: software scopes are unavailable for " +
              "this output (no GPU readback). Zebra/false colour analyse " +
              "the display-referred GPU signal; not calibrated HDR nits."
            : "Analysing composited SDR BGRA8 preview (Rec.709 chroma " +
              "approximation), up to 10×/s. Not HDR mastering scopes.";
    }

    private void RefreshProfessionalViewerTools()
    {
        if (_professionalViewerOverlay is not null)
        {
            _professionalViewerOverlay.Guide = _professionalGuide;
            _professionalViewerOverlay.CanvasAspect =
                _project.SequenceSettings.AspectRatio;
        }
        var native = _gpuCompositeSurface?.IsReady == true;
        _gpuCompositeSurface?.ConfigureMonitoring(
            _professionalSignal, _professionalZebraThreshold);

        if (_professionalGuidesButton is not null)
            _professionalGuidesButton.Content = _professionalGuide switch
            {
                ViewerGuideMode.ActionTitleSafe => "Safe: 90%/80%",
                ViewerGuideMode.Thirds => "Guides: Thirds",
                ViewerGuideMode.Centre => "Guides: Centre",
                ViewerGuideMode.Cinema239 => "Guide: 2.39:1",
                _ => "Safe guides: Off"
            };
        if (_professionalSignalButton is not null)
        {
            _professionalSignalButton.Content = _professionalSignal switch
            {
                ViewerSignalMode.Zebra => "Signal: Zebra",
                ViewerSignalMode.FalseColour => "Signal: False colour",
                _ => "Signal: Clean"
            };
            _professionalSignalButton.IsEnabled = native;
            if (_professionalSignal == ViewerSignalMode.FalseColour)
                ToolTip.SetTip(_professionalSignalButton,
                    "SDR luma false-colour legend: <8% purple; 8–20% blue; " +
                    "20–40% cyan; 40–60% green; 60–80% yellow; " +
                    "80–92% orange; above 92% red. Display-referred Rec.709 " +
                    "only—not HDR nits or clipping.");
            else
                ToolTip.SetTip(_professionalSignalButton,
                    "GPU HLSL monitor: Clean / SDR zebras / false colour. " +
                    "No changes to the timeline, cache or final export.");
        }
        if (_professionalZebraButton is not null)
        {
            _professionalZebraButton.Content =
                "Zebra: " + (_professionalZebraThreshold * 100).ToString("0") + "%";
            _professionalZebraButton.IsEnabled =
                native && _professionalSignal == ViewerSignalMode.Zebra;
        }

        var colour = _project.ColourSettings;
        var hdrSource = CurrentSequenceContainsHdrSource();
        if (_professionalHdrButton is not null)
        {
            _professionalHdrButton.IsEnabled =
                (VideoColourManagement.Hdr(colour.WorkingSpace) || hdrSource) &&
                (!_gpuCompositeChanging ||
                    _gpuAdvancedPreparationCancel is not null);
            _professionalHdrButton.Content = _gpuAdvancedPreparationCancel is null
                ? "HDR → GPU SDR" : "Cancel HDR GPU";
        }
        RefreshProfessionalScopesStatus();
        if (_professionalMonitorStatus is not null)
        {
            var prepared = _gpuCompositePlan?.PreparedByFfmpeg == true &&
                native;
            _professionalMonitorStatus.Text =
                ProfessionalViewerPolicy.MonitoringLabel(colour,
                    prepared, native, hdrSource) +
                (VideoColourManagement.Hdr(colour.WorkingSpace) || hdrSource
                    ? " · " + ProfessionalViewerPolicy.ToneMapLabel(
                        colour.PreviewToneMap) +
                      " · peak " + colour.HdrPeakNits + " nits (source setting)"
                    : "");
            ToolTip.SetTip(_professionalMonitorStatus,
                _professionalMonitorStatus.Text);
        }
    }
}
