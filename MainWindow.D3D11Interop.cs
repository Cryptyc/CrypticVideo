using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Phase 1 GPU surface proof, intentionally separate from the FFmpeg media
/// renderer. The viewer continues rendering audio/video and frame caches
/// normally underneath the opt-in D3D11 test pattern.
/// </summary>
public partial class MainWindow
{
    private D3D11InteropPreview? _d3dInteropPreview;
    private Button? _d3dInteropButton;
    private TextBlock? _d3dInteropNotice;
    private bool _d3dInteropChanging;

    private void InitializeD3D11Interop(Grid viewerSurface, StackPanel previewButtons)
    {
        var pattern = new D3D11InteropPreview();
        _d3dInteropPreview = pattern;
        pattern.Ready += device =>
        {
            if (_closing) return;
            if (_d3dInteropNotice is { } notice)
            {
                notice.IsVisible = true;
                notice.Text = "D3D11 GPU TEXTURE TEST • " + device +
                    " • CPU video playback still active underneath";
            }
            UpdateD3D11InteropButton();
            SetStatus("Native D3D11 shared-texture rendering enabled. " +
                "This is a GPU test image; the actual timeline still renders with FFmpeg.");
        };
        pattern.Failed += reason =>
        {
            if (_d3dInteropNotice is not null)
                _d3dInteropNotice.IsVisible = false;
            UpdateD3D11InteropButton();
            if (!_closing)
            {
                SetStatus(reason + " Existing software preview remains available.");
                DiagnosticsLog.Write("D3D11 preview prototype: " + reason);
            }
        };

        // The composition GPU visual lives in its own Avalonia Control,
        // between the original preview and editing overlays. Closing or
        // failing the GPU path reveals the existing WriteableBitmap again.
        // Keep GPU presentation BELOW editor handles/masks, not above.
        viewerSurface.Children.Insert(2, pattern);
        _d3dInteropNotice = new TextBlock
        {
            Text = "D3D11 GPU TEXTURE TEST",
            IsVisible = false, IsHitTestVisible = false,
            Foreground = Brush.Parse("#B6F1E8"),
            Background = Brush.Parse("#B20B2332"),
            FontSize = 10, FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Margin = new Thickness(12, 12),
            Padding = new Thickness(9, 5)
        };
        viewerSurface.Children.Add(_d3dInteropNotice);

        _d3dInteropButton = new Button
        {
            Classes = { "ghost" },
            MinWidth = 92,
            FontSize = 11
        };
        _d3dInteropButton.Click += ToggleD3D11Interop_Click;
        ToolTip.SetTip(_d3dInteropButton,
            "Phase 1 diagnostic: draw an animated HLSL pattern directly into a " +
            "native D3D11 shared GPU texture and display it through Avalonia " +
            "composition without CPU pixel copies. This does NOT render video " +
            "clips on the GPU. Click again to restore the ordinary FFmpeg viewer.");
        previewButtons.Children.Add(_d3dInteropButton);
        UpdateD3D11InteropButton();
    }

    private void UpdateD3D11InteropButton()
    {
        if (_d3dInteropButton is not { } button) return;
        button.Content = _d3dInteropPreview?.IsReady == true
            ? "D3D11 Test: On" : "D3D11 Test: Off";
        button.IsEnabled = !RendererTransitionBusy;
    }

    private async void ToggleD3D11Interop_Click(object? sender, RoutedEventArgs e)
    {
        var pattern = _d3dInteropPreview;
        if (pattern is null || RendererTransitionBusy) return;
        _d3dInteropChanging = true;
        UpdateRendererTransitionButtons();
        try
        {
            if (pattern.IsReady)
            {
                await pattern.StopAsync();
                if (_d3dInteropNotice is not null)
                    _d3dInteropNotice.IsVisible = false;
                SetStatus("D3D11 interop test off. Standard FFmpeg software viewer restored.");
            }
            else
            {
                if (_nativeGpuSurface?.IsReady == true)
                    await StopNativeGpuVideoAsync();
                if (_gpuCompositeSurface?.IsReady == true)
                    await StopGpuCompositingAsync();
                await pattern.StartAsync();
            }
        }
        catch (Exception ex)
        {
            if (_d3dInteropNotice is not null)
                _d3dInteropNotice.IsVisible = false;
            SetStatus("Cannot switch D3D11 interop: " + ex.Message);
            try { await pattern.StopAsync(); }
            catch (Exception releaseError)
            {
                DiagnosticsLog.LogIgnored("D3D11 test teardown", releaseError);
            }
        }
        finally
        {
            _d3dInteropChanging = false;
            UpdateRendererTransitionButtons();
        }
    }

    private async void ResetD3D11Interop_Click(object? sender, RoutedEventArgs e)
    {
        var pattern = _d3dInteropPreview;
        if (pattern is null || RendererTransitionBusy) return;
        _d3dInteropChanging = true;
        UpdateRendererTransitionButtons();
        try
        {
            if (_nativeGpuSurface?.IsReady == true)
                await StopNativeGpuVideoAsync();
            if (_gpuCompositeSurface?.IsReady == true)
                await StopGpuCompositingAsync();
            var started = await pattern.ResetAsync();
            if (started)
                SetStatus("D3D11 GPU device and shared texture resources recreated successfully.");
        }
        catch (Exception ex)
        {
            SetStatus("D3D11 reset failed, using software preview: " + ex.Message);
            try { await pattern.StopAsync(); }
            catch (Exception releaseError)
            {
                DiagnosticsLog.LogIgnored("D3D11 reset teardown", releaseError);
            }
        }
        finally
        {
            _d3dInteropChanging = false;
            UpdateRendererTransitionButtons();
        }
    }

    private void SimulateD3D11Loss_Click(object? sender, RoutedEventArgs e)
    {
        if (RendererTransitionBusy) return;
        if (_d3dInteropPreview?.IsReady != true)
        {
            SetStatus("Enable D3D11 Test before simulating a device failure.");
            return;
        }
        _d3dInteropPreview.SimulateDeviceLoss();
    }
}
