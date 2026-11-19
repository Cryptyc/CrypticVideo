using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Phase 4 opt-in native HLSL compositing of an explicit supported subset of
/// the existing typed graph. FFmpeg continues to produce full-fidelity
/// underlying preview frames and audio, ready for immediate fallback.
/// </summary>
public partial class MainWindow
{
    private NativeGpuCompositingSurface? _gpuCompositeSurface;
    private Button? _gpuCompositeButton;
    private TextBlock? _gpuCompositeNotice;
    private GpuCompositePlan? _gpuCompositePlan;
    private EditorProject? _gpuCompositeProject;
    private string? _gpuCompositeSequenceId;
    private long _gpuCompositeRevision = -1;
    private bool _gpuCompositeChanging;

    private void InitializeGpuCompositing(Grid viewerSurface,
        StackPanel previewSettings)
    {
        var control = new NativeGpuCompositingSurface();
        _gpuCompositeSurface = control;

        control.Ready += device =>
        {
            if (_closing) return;
            if (_gpuCompositeNotice is { } notice)
            {
                notice.IsVisible = true;
                notice.Text = "NATIVE HLSL COMPOSITE • " + device;
            }
            SetStatus("GPU-native transforms, opacity, layer blending, " +
                "basic colour, masks and wipes enabled. " +
                "FFmpeg renderer remains the full-fidelity fallback.");
            RendererProfiler.SetBackend("Native D3D11 HLSL multi-layer compositor");
            UpdateGpuCompositeButton();
        };
        control.Failed += error =>
        {
            _gpuCompositePlan = null;
            _gpuCompositeRevision = -1;
            _gpuCompositeProject = null;
            _gpuCompositeSequenceId = null;
            if (_gpuCompositeNotice is not null)
                _gpuCompositeNotice.IsVisible = false;
            UpdateGpuCompositeButton();
            if (!_closing)
            {
                SetStatus(error + " Full FFmpeg rendering remains active.");
                DiagnosticsLog.Write("Native GPU compositing: " + error);
            }
        };
        control.FrameSubmitted += (_, layers, frames) =>
        {
            if (_gpuCompositeNotice is { } label)
                label.Text = $"HLSL GPU COMPOSITE • {layers} layers • " +
                    $"{frames} frames • 3 shared textures";
        };

        // Insert ABOVE software and decode-test visuals but BELOW the
        // transform, mask and colour-key editing overlays.
        var overlayIndex = viewerSurface.Children.IndexOf(_viewerComparison);
        viewerSurface.Children.Insert(Math.Max(0, overlayIndex), control);
        _gpuCompositeNotice = new TextBlock
        {
            IsVisible = false,
            IsHitTestVisible = false,
            Text = "HLSL GPU COMPOSITE",
            Foreground = Brush.Parse("#B6F1E8"),
            Background = Brush.Parse("#B20B2332"),
            FontSize = 10, FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(12, 48)
        };
        viewerSurface.Children.Add(_gpuCompositeNotice);

        _gpuCompositeButton = new Button
        {
            Classes = { "ghost" },
            FontSize = 11,
            MinWidth = 120
        };
        _gpuCompositeButton.Click += ToggleGpuCompositing_Click;
        ToolTip.SetTip(_gpuCompositeButton,
            "Phase 4 experimental native D3D11 multi-layer compositing. " +
            "Up to four 16:9 SDR video clips with HLSL transform keyframes, " +
            "opacity, common blend modes, basic grading, one rectangle or " +
            "ellipse mask and dissolve/directional wipes. All unsupported " +
            "effects and HDR retain FFmpeg rendering. Requires the optional " +
            "native GPU decoder build; this does not change exports.");
        previewSettings.Children.Add(_gpuCompositeButton);
        UpdateGpuCompositeButton();
    }

    private void UpdateGpuCompositeButton()
    {
        if (_gpuCompositeButton is not { } button) return;
        button.Content = _gpuCompositeSurface?.IsReady == true
            ? "GPU FX: On" : "GPU FX: Off";
        button.IsEnabled = !_gpuCompositeChanging;
    }

    private async void ToggleGpuCompositing_Click(object? sender, RoutedEventArgs e)
    {
        if (_gpuCompositeChanging || _gpuCompositeSurface is null) return;
        _gpuCompositeChanging = true;
        UpdateGpuCompositeButton();
        try
        {
            if (_gpuCompositeSurface.IsReady)
            {
                await StopGpuCompositingAsync();
                SetStatus("Native HLSL compositing disabled; FFmpeg preview restored.");
            }
            else
            {
                var snapshot = CapturePreviewSequence();
                var plan = GpuCompositePlan.Build(snapshot, _project.Media.ToArray());
                // These surfaces are independent and opt-in; only one may
                // be visible at a time above the normal software viewer.
                if (_d3dInteropPreview?.IsReady == true)
                {
                    await _d3dInteropPreview.StopAsync();
                    if (_d3dInteropNotice is not null)
                        _d3dInteropNotice.IsVisible = false;
                    UpdateD3D11InteropButton();
                }
                if (_nativeGpuSurface?.IsReady == true)
                    await StopNativeGpuVideoAsync();

                if (await _gpuCompositeSurface.StartAsync(plan))
                {
                    _gpuCompositePlan = plan;
                    _gpuCompositeProject = _project;
                    _gpuCompositeSequenceId = _project.ActiveSequenceId;
                    _gpuCompositeRevision = _revision;
                    _gpuCompositeSurface.RequestTime(_project.PlayheadSeconds);
                }
            }
        }
        catch (Exception ex)
        {
            SetStatus("GPU compositing unsupported for this timeline: " +
                ex.Message + " Existing FFmpeg preview is unchanged.");
            await StopGpuCompositingAsync();
        }
        finally
        {
            _gpuCompositeChanging = false;
            UpdateGpuCompositeButton();
        }
    }

    private async Task StopGpuCompositingAsync()
    {
        _gpuCompositePlan = null;
        _gpuCompositeProject = null;
        _gpuCompositeSequenceId = null;
        _gpuCompositeRevision = -1;
        if (_gpuCompositeNotice is not null)
            _gpuCompositeNotice.IsVisible = false;
        if (_gpuCompositeSurface is not null)
            await _gpuCompositeSurface.StopAsync();
        UpdateGpuCompositeButton();
    }

    private void ScheduleGpuCompositing(PreviewFrame frame)
    {
        if (_gpuCompositePlan is null ||
            _gpuCompositeSurface?.IsReady != true) return;
        if (_revision != _gpuCompositeRevision ||
            !ReferenceEquals(_gpuCompositeProject, _project) ||
            _gpuCompositeSequenceId != _project.ActiveSequenceId)
        {
            _ = StopGpuCompositingAsync();
            return;
        }
        _gpuCompositeSurface.RequestTime(frame.TimelineTime);
    }

    private async void ResetGpuCompositor_Click(object? sender, RoutedEventArgs e)
    {
        var surface = _gpuCompositeSurface;
        if (surface?.IsReady != true || _gpuCompositeChanging)
        {
            SetStatus("Enable GPU FX on a supported timeline before resetting.");
            return;
        }
        _gpuCompositeChanging = true;
        UpdateGpuCompositeButton();
        try
        {
            if (await surface.ResetAsync())
            {
                surface.RequestTime(_project.PlayheadSeconds);
                SetStatus("D3D11 HLSL compositor, source decoders and " +
                    "shared texture ring recreated successfully.");
            }
        }
        catch (Exception ex)
        {
            SetStatus("GPU compositor reset failed: " + ex.Message);
            await StopGpuCompositingAsync();
        }
        finally
        {
            _gpuCompositeChanging = false;
            UpdateGpuCompositeButton();
        }
    }

    private void SimulateGpuCompositorLoss_Click(object? sender, RoutedEventArgs e)
    {
        if (_gpuCompositeSurface?.IsReady == true)
            _gpuCompositeSurface.SimulateDeviceLoss();
        else
            SetStatus("Enable GPU FX to exercise GPU compositing fallback.");
    }
}
