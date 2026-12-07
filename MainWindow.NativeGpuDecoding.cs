using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Phase 3 GPU-native FFmpeg decoding is strictly opt-in and restricted to
/// an unmodified, single-source SDR sequence. All other timelines continue
/// through the complete, colour-managed FFmpeg render graph unchanged.
/// The Phase 1 test-pattern viewer remains separately available.
/// </summary>
public partial class MainWindow
{
    private NativeGpuVideoSurface? _nativeGpuSurface;
    private Button? _nativeGpuButton;
    private TextBlock? _nativeGpuNotice;
    private RenderClip? _nativeGpuClip;
    private EditorProject? _nativeGpuProject;
    private string? _nativeGpuSequenceId;
    private long _nativeGpuRevision = -1;
    private bool _nativeGpuChanging;

    private void InitializeNativeGpuVideo(Grid viewerSurface,
        StackPanel previewSettings)
    {
        var surface = new NativeGpuVideoSurface();
        _nativeGpuSurface = surface;
        surface.Ready += message =>
        {
            if (_closing) return;
            if (_nativeGpuNotice is { } notice)
            {
                notice.IsVisible = true;
                notice.Text = "NATIVE D3D11VA VIDEO • " + message;
            }
            UpdateNativeGpuButton();
            SetStatus("Persistent FFmpeg library decoder active. " +
                "NV12/P010 conversion and Avalonia presentation run on the GPU. " +
                "FFmpeg audio/compositing fallback remains available.");
        };
        surface.Failed += message =>
        {
            _nativeGpuClip = null;
            _nativeGpuProject = null;
            _nativeGpuSequenceId = null;
            _nativeGpuRevision = -1;
            if (_nativeGpuNotice is not null)
                _nativeGpuNotice.IsVisible = false;
            UpdateNativeGpuButton();
            if (!_closing)
            {
                SetStatus(message + " Existing FFmpeg preview restored.");
                DiagnosticsLog.Write("Persistent native GPU video: " + message);
            }
        };
        surface.FrameSubmitted += (pts, bits, frames) =>
        {
            if (_nativeGpuNotice is { } notice)
                notice.Text = "NATIVE D3D11VA VIDEO • " + bits +
                    "-bit NV12/P010 → GPU BGRA • " + frames +
                    " frames • pts " + pts.ToString("0.000");
        };
        // The phase-1 D3D11 test and native GPU video share the viewer.
        // Both are composited between software image and editor overlays;
        // toggling one disables the other.
        viewerSurface.Children.Insert(3, surface);
        var label = new TextBlock
        {
            IsVisible = false, IsHitTestVisible = false,
            Text = "NATIVE D3D11VA VIDEO",
            Foreground = Brush.Parse("#B6F1E8"),
            Background = Brush.Parse("#B20B2332"),
            FontSize = 10, FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom,
            Margin = new Thickness(12, 12)
        };
        _nativeGpuNotice = label;
        viewerSurface.Children.Add(label);

        var button = new Button { Classes = { "ghost" }, FontSize = 11,
            MinWidth = 122 };
        _nativeGpuButton = button;
        button.Click += ToggleNativeGpuVideo_Click;
        ToolTip.SetTip(button,
            "Phase 3 experimental hardware video path: FFmpeg 9 shared-library " +
            "persistent D3D11VA decoding of a single untouched SDR clip; " +
            "GPU NV12/P010-to-BGRA conversion; 3 shared GPU surfaces. " +
            "Other clips/effects/HDR use the existing FFmpeg compositor. " +
            "Build the optional native bridge via scripts/Build-GpuDecoder.ps1. " +
            "Click again to restore the ordinary preview.");
        previewSettings.Children.Add(button);
        UpdateNativeGpuButton();
    }

    private void UpdateNativeGpuButton()
    {
        if (_nativeGpuButton is not { } button) return;
        button.Content = _nativeGpuSurface?.IsReady == true
            ? "Native GPU: On" : "Native GPU: Off";
        button.IsEnabled = !RendererTransitionBusy;
    }

    /// <summary>
    /// The existing typed graph supplies stable source identity and the
    /// same snapshot used for FFmpeg preview. Phase 3 intentionally does
    /// not claim hardware rendering of effects, blending or HDR.
    /// </summary>
    private RenderClip NativeVideoCandidate()
    {
        var sequence = CapturePreviewSequence();
        var graph = RenderExecutionGraphBuilder.Build(sequence,
            new RenderGraphRequest(FfmpegMediaService.PreviewWidth,
                FfmpegMediaService.PreviewHeight, VideoColourSpace.Rec709,
                IncludeVideo: true, IncludeAudio: false));
        var videoClips = sequence.Clips.Where(c => !c.IsAudio).ToArray();
        if (videoClips.Length != 1 || graph.Nodes.Count(node =>
            node.Stage == RenderStage.VideoInput) != 1)
            throw new NotSupportedException(
                "Native GPU decoding currently supports one video source and no extra video layers.");
        var clip = videoClips[0];
        var fx = clip.Effects;
        var track = sequence.Tracks is { } tracks &&
            clip.TrackIndex >= 0 && clip.TrackIndex < tracks.Count
                ? tracks[clip.TrackIndex] : null;
        var unaffected = clip.NestedSequence is null && !clip.IsAdjustmentLayer &&
            !clip.IsStillImage && clip.PreviewVideoPath is null &&
            clip.TimeRemap.Enabled == false &&
            !string.IsNullOrWhiteSpace(clip.SourcePath) &&
            File.Exists(clip.SourcePath) &&
            (sequence.ColourSettings?.WorkingSpace ?? VideoColourSpace.Rec709) ==
                VideoColourSpace.Rec709 &&
            (clip.ColourInfo?.Profile ?? VideoColourSpace.Rec709) ==
                VideoColourSpace.Rec709 &&
            clip.ColourInfo?.FullRange != true &&
            clip.ColourInfo?.Rgb != true &&
            clip.VideoTransition == VideoTransitionKind.None &&
            clip.VideoFadeIn == 0 && clip.VideoFadeOut == 0 &&
            clip.VideoFadeLead == 0 &&
            clip.Keyframes.Count == 0 &&
            clip.CaptionText is null &&
            clip.BlendMode == ClipBlendMode.Normal &&
            clip.Fit == CanvasFit.Fit &&
            fx.EffectPreset == ClipEffectPreset.None &&
            fx.EffectStack?.Any(effect => effect.Enabled) != true &&
            fx.Masks?.Any(mask => mask.Enabled) != true &&
            (fx.Key?.Mode ?? VideoKeyMode.Off) == VideoKeyMode.Off &&
            (fx.Grade?.IsNeutral ?? true) &&
            (clip.SourceCorrection?.IsNeutral ?? true) &&
            clip.SourceEffects?.Any(e => e.Enabled && !StackEffectRules.IsAudio(e.Kind)) != true &&
            Math.Abs(fx.RotationDegrees) < 0.0001 &&
            Math.Abs(fx.Zoom - 1) < 0.0001 &&
            Math.Abs(fx.PositionX) < 0.0001 &&
            Math.Abs(fx.PositionY) < 0.0001 &&
            Math.Abs(fx.Opacity - 1) < 0.0001 &&
            (track?.Visible ?? true) &&
            Math.Abs((track?.Opacity ?? 1) - 1) < 0.0001 &&
            Math.Abs(clip.Start) < 0.0001 &&
            Math.Abs(sequence.Settings.AspectRatio - 16.0 / 9) < .001;
        if (!unaffected)
            throw new NotSupportedException(
                "Native D3D11VA currently supports one unmodified SDR 16:9 video " +
                "(no proxy, transform, effects, title, transition, masks, nested " +
                "sequence or non-default blend). Use FFmpeg for edited/HDR projects.");
        return clip;
    }

    private async void ToggleNativeGpuVideo_Click(object? sender, RoutedEventArgs e)
    {
        if (RendererTransitionBusy || _nativeGpuSurface is null) return;
        _nativeGpuChanging = true;
        UpdateRendererTransitionButtons();
        try
        {
            if (_nativeGpuSurface.IsReady)
            {
                await StopNativeGpuVideoAsync();
                SetStatus("Native GPU decoding off; standard FFmpeg preview active.");
            }
            else
            {
                var source = NativeVideoCandidate();
                if (_gpuCompositeSurface?.IsReady == true)
                    await StopGpuCompositingAsync();
                // The older synthetic pattern must not obscure decoded
                // video or present into the GPU surface simultaneously.
                if (_d3dInteropPreview?.IsReady == true)
                {
                    await _d3dInteropPreview.StopAsync();
                    if (_d3dInteropNotice is not null)
                        _d3dInteropNotice.IsVisible = false;
                    UpdateD3D11InteropButton();
                }
                if (await _nativeGpuSurface.StartAsync(source.SourcePath))
                {
                    _nativeGpuClip = source;
                    _nativeGpuProject = _project;
                    _nativeGpuSequenceId = _project.ActiveSequenceId;
                    _nativeGpuRevision = _revision;
                    _nativeGpuSurface.RequestSourceTime(
                        source.SourceIn + _project.PlayheadSeconds - source.Start);
                    RendererProfiler.SetBackend("Persistent native D3D11VA video");
                }
            }
        }
        catch (Exception ex)
        {
            SetStatus("Native GPU decoder unavailable: " + ex.Message +
                " — continuing with FFmpeg preview.");
            await StopNativeGpuVideoAsync();
        }
        finally
        {
            _nativeGpuChanging = false;
            UpdateRendererTransitionButtons();
        }
    }

    private async Task StopNativeGpuVideoAsync()
    {
        _nativeGpuClip = null;
        _nativeGpuProject = null;
        _nativeGpuSequenceId = null;
        _nativeGpuRevision = -1;
        if (_nativeGpuNotice is not null) _nativeGpuNotice.IsVisible = false;
        if (_nativeGpuSurface is not null) await _nativeGpuSurface.StopAsync();
        UpdateNativeGpuButton();
    }

    private void ScheduleNativeGpuVideo(PreviewFrame frame)
    {
        var clip = _nativeGpuClip;
        var surface = _nativeGpuSurface;
        if (clip is null || surface?.IsReady != true) return;
        if (_revision != _nativeGpuRevision ||
            !ReferenceEquals(_nativeGpuProject, _project) ||
            _nativeGpuSequenceId != _project.ActiveSequenceId)
        {
            _ = StopNativeGpuVideoAsync();
            return;
        }
        var seconds = clip.SourceIn + frame.TimelineTime - clip.Start;
        if (seconds >= 0 && seconds < clip.SourceIn + clip.Duration)
            surface.RequestSourceTime(seconds);
    }

    private async void ResetNativeGpuDecoder_Click(object? sender, RoutedEventArgs e)
    {
        if (RendererTransitionBusy) return;
        if (_nativeGpuSurface?.IsReady != true)
        {
            SetStatus("Enable Native GPU preview on an eligible clip first.");
            return;
        }
        var saved = _nativeGpuClip;
        _nativeGpuChanging = true;
        UpdateRendererTransitionButtons();
        try
        {
            if (await _nativeGpuSurface.ResetAsync() && saved is not null)
            {
                _nativeGpuClip = saved;
                _nativeGpuRevision = _revision;
                _nativeGpuSurface.RequestSourceTime(
                    saved.SourceIn + _project.PlayheadSeconds - saved.Start);
                SetStatus("Persistent native FFmpeg decoder and 3 GPU surfaces recreated.");
            }
        }
        catch (Exception ex)
        {
            SetStatus("Native decoder reset failed; software preview: " + ex.Message);
            await StopNativeGpuVideoAsync();
        }
        finally
        {
            _nativeGpuChanging = false;
            UpdateRendererTransitionButtons();
        }
    }

    private void SimulateNativeGpuLoss_Click(object? sender, RoutedEventArgs e)
    {
        if (RendererTransitionBusy) return;
        if (_nativeGpuSurface?.IsReady != true)
        {
            SetStatus("Enable Native GPU preview first to test fallback.");
            return;
        }
        _nativeGpuSurface.SimulateDeviceLoss();
    }
}
