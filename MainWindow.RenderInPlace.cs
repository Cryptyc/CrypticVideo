using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private bool _renderInPlaceHandover;
    private bool RendererTransitionBusy => _renderInPlaceHandover || _gpuCompositeChanging ||
        _nativeGpuChanging || _d3dInteropChanging;

    private void UpdateRendererTransitionButtons()
    {
        UpdateGpuCompositeButton();
        UpdateNativeGpuButton();
        UpdateD3D11InteropButton();
    }

    private async void RenderInPlace_Click(object? sender, RoutedEventArgs e)
    {
        if (_closing || _project.Clips.Count == 0)
        {
            SetStatus("Add timeline media before pre-rendering.");
            return;
        }
        if (!_renderCache.Enabled)
        {
            SetStatus("Enable the viewer Cache button before using Render in Place.");
            return;
        }
        if (RendererTransitionBusy)
        {
            SetStatus("Finish the current GPU operation before pre-rendering.");
            return;
        }
        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var revision = _revision;
        var duration = project.ActiveSequence.DurationSeconds;
        var selected = project.Clips.Where(c => Timeline.SelectedClipIds.Contains(c.Id)).ToArray();
        var start = selected.Length > 0 ? selected.Min(c => c.Start) :
            Math.Min(project.PlayheadSeconds, Math.Max(0, duration - 1 / project.FrameRate));
        var end = selected.Length > 0 ? selected.Max(c => c.Start + c.Duration) :
            Math.Min(duration, start + 6);
        var dialog = new Window
        {
            Title = "Render in Place — CrypticVideo",
            Width = 570, Height = 530, MinWidth = 480, MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#171B24")
        };
        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 9 };
        panel.Children.Add(new TextBlock { Text = "NON-DESTRUCTIVE PRE-RENDER",
            FontSize = 17, FontWeight = FontWeight.Bold });
        panel.Children.Add(new TextBlock { Text =
            selected.Length > 0 ? $"Selected {selected.Length} clips — render their full visible timeline span." :
                "Enter a timeline range in seconds.", TextWrapping = TextWrapping.Wrap });
        var from = new TextBox { Text = start.ToString("R", CultureInfo.InvariantCulture) };
        var to = new TextBox { Text = Math.Min(end, duration).ToString("R", CultureInfo.InvariantCulture) };
        var handles = new TextBox { Text = "0" };
        var quality = new ComboBox { ItemsSource = new[] {
            "960 × 540 — lossless preview", "1920 × 1080 — lossless HD",
            "3840 × 2160 — lossless 4K" }, SelectedIndex = 1,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        void Field(string label, Control control)
        {
            panel.Children.Add(new TextBlock { Text = label });
            panel.Children.Add(control);
        }
        Field("Start (seconds)", from);
        Field("End (seconds, exclusive)", to);
        Field("Context handles on each side (timeline frames, 0–600)", handles);
        Field("Render quality", quality);
        panel.Children.Add(new TextBlock { Text =
            "Renders the visible SDR composite including layers, nested sequences and effects. " +
            "Uses canonical effects (temporary FX bypass is never baked). Playback follows proxy selection; HD/4K uses originals. " +
            "Audio and export remain live. Cache tiles can extend " +
            "past your range; cache size limits apply. Original edits are never replaced. " +
            "Software preview is used; native GPU display is stopped.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B6E1FF") };
        panel.Children.Add(message);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var cancel = new Button { Content = "Cancel" };
        var render = new Button { Content = "Render in Place" };
        buttons.Children.Add(cancel); buttons.Children.Add(render); panel.Children.Add(buttons);
        dialog.Content = new ScrollViewer { Content = panel };
        ManualPrerenderRange? request = null;
        cancel.Click += (_, _) => dialog.Close();
        render.Click += (_, _) =>
        {
            try
            {
                if (!double.TryParse(from.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ||
                    !double.TryParse(to.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ||
                    !int.TryParse(handles.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
                    throw new ArgumentException("Enter numeric seconds and an integer handle count.");
                var width = quality.SelectedIndex switch { 0 => 960, 2 => 3840, _ => 1920 };
                request = ManualPrerenderRange.Create(a, b, duration,
                    project.SequenceSettings.FrameRate, h, width);
                dialog.Close();
            }
            catch (ArgumentException ex) { message.Text = ex.Message; }
        };
        try
        {
            await dialog.ShowDialog(this);
            if (request is null || _closing || !ReferenceEquals(project, _project) ||
                project.ActiveSequenceId != sequenceId || _revision != revision ||
                !_renderCache.Enabled) return;
            if (RendererTransitionBusy) { SetStatus("A GPU operation is already active."); return; }
            _renderInPlaceHandover = true;
            UpdateRendererTransitionButtons();
            var ownership = _renderCache.ManualGeneration;
            bool StillCurrent() => !_closing && ReferenceEquals(project, _project) &&
                project.ActiveSequenceId == sequenceId && _revision == revision &&
                _renderCache.Enabled && ownership == _renderCache.ManualGeneration;
            try
            {
                _ = CapturePreviewSequence(canonical: true);
                PausePlayback();
                _gpuAdvancedPreparationCancel?.Cancel();
                await StopGpuCompositingAsync();
                if (!StillCurrent()) return;
                await StopNativeGpuVideoAsync();
                if (!StillCurrent()) return;
                if (_d3dInteropPreview is { } diagnostic)
                    await diagnostic.StopAsync();
                if (_d3dInteropNotice is not null) _d3dInteropNotice.IsVisible = false;
                if (!StillCurrent()) return;
                PausePlayback(); // A play command during teardown must not own the viewer.
                CancelRenderCachePlanning();
                _renderCache.SetManualRange(request);
                _renderCache.SetManualViewerBypass(_viewerBypassEffects);
                InvalidateRenderCacheStills();
                RequestRenderCacheSchedule();
                QueueStillPreview();
                SetStatus($"Pre-render requested: {request.Width}×{request.Height}, " +
                    $"{request.LastTile - request.FirstTile + 1} cache tiles. " +
                    "Use Workflow → Pre-render Status or Restore Original.");
            }
            finally
            {
                _renderInPlaceHandover = false;
                UpdateRendererTransitionButtons();
            }
        }
        catch (Exception ex) { SetStatus("Unable to pre-render: " + ex.Message); }
    }

    private void PreRenderStatus_Click(object? sender, RoutedEventArgs e)
    {
        var range = _renderCache.ManualRange;
        if (range is null) { SetStatus("No explicit pre-render is active."); return; }
        var status = _renderCache.ManualStatus;
        SetStatus($"Pre-render {range.Width}×{range.Height}: {status.Ready}/{status.Total} tiles ready, " +
            $"{status.Failed} failed. Remaining tiles wait for the foreground viewer; " +
            "failed tiles can be retried with Render in Place." +
            (_renderCache.ManualFailure is { } failure ? " " + failure : ""));
    }

    private void RestorePreRender_Click(object? sender, RoutedEventArgs e)
    {
        if (_renderInPlaceHandover)
        {
            // Withdraw ownership even if the new request has not been installed.
            CancelRenderCachePlanning();
            _renderCache.SetManualRange(null);
            InvalidateRenderCacheStills();
            RequestRenderCacheSchedule();
            SetStatus("Pre-render handover cancelled.");
            return;
        }
        if (_renderCache.ManualRange is null)
        {
            SetStatus("No explicit pre-render to restore.");
            return;
        }
        PausePlayback();
        CancelRenderCachePlanning();
        _renderCache.SetManualRange(null);
        InvalidateRenderCacheStills();
        RequestRenderCacheSchedule();
        QueueStillPreview();
        SetStatus("Original live edits restored; explicit pre-render disabled. " +
            "Ordinary background preview caching is unchanged.");
    }
}
