using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private CancellationTokenSource? _clipIntermediateCancel;

    private async void RenderClipIntermediate_Click(object? sender, RoutedEventArgs e)
    {
        if (_clipIntermediateCancel is { } running) { running.Cancel(); return; }
        if (_closing || RendererTransitionBusy) return;
        var origin = _project;
        var id = origin.ActiveSequenceId;
        var revision = _revision;
        bool Current() => !_closing && ReferenceEquals(origin, _project) &&
            id == origin.ActiveSequenceId && revision == _revision;
        var snapshot = CapturePreviewSequence(canonical: true);
        var selected = snapshot.Clips.Where(c => !c.IsAudio &&
            Timeline.SelectedClipIds.Contains(c.ClipId)).ToArray();
        if (selected.Length != 1)
        {
            SetStatus("Select exactly one visible video clip for an independent intermediate.");
            return;
        }
        var clip = selected[0];
        var dialog = new Window
        {
            Title = "Render independent clip intermediate", Width = 520, Height = 330,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(16), Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = "Lossless SDR BGRA / straight alpha (FFV1 MKV). " +
            "Bakes this clip's own effects and geometry, not other tracks, track opacity or audio. " +
            "The original clip and project are unchanged. Source handles are real available media frames. " +
            "Choose a new output file; GPU rendering falls back to software if unsupported.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        var handles = new NumericUpDown { Minimum = 0, Maximum = 600, Value = 0, Increment = 1 };
        var quality = new ComboBox { ItemsSource = new[] { "540p", "1080p", "4K" }, SelectedIndex = 1 };
        panel.Children.Add(new TextBlock { Text = "Requested source handles (frames per side)" });
        panel.Children.Add(handles);
        panel.Children.Add(new TextBlock { Text = "Resolution" });
        panel.Children.Add(quality);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var accept = new Button { Content = "Choose output…" };
        var dismiss = new Button { Content = "Cancel" };
        bool accepted = false;
        accept.Click += (_, _) => { accepted = true; dialog.Close(); };
        dismiss.Click += (_, _) => dialog.Close();
        buttons.Children.Add(accept); buttons.Children.Add(dismiss); panel.Children.Add(buttons);
        dialog.Content = panel;
        await dialog.ShowDialog(this);
        if (!accepted || !Current() || RendererTransitionBusy) return;
        var requested = (int)(handles.Value ?? 0);
        var width = quality.SelectedIndex switch { 0 => 960, 2 => 3840, _ => 1920 };
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save new lossless clip intermediate", SuggestedFileName = "Clip-intermediate.mkv",
            DefaultExtension = "mkv", ShowOverwritePrompt = true,
            FileTypeChoices = new[] { new FilePickerFileType("FFV1 Matroska") { Patterns = new[] { "*.mkv" } } }
        });
        var path = file?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path) || !Current() || RendererTransitionBusy) return;

        using var cancel = new CancellationTokenSource();
        _clipIntermediateCancel = cancel;
        UpdateRendererTransitionButtons();
        try
        {
            PausePlayback();
            SetStatus("Rendering independent clip; choose the same command again to cancel.");
            var result = await Task.Run(async () =>
            {
                var media = await FfmpegMediaService.ProbeAsync(clip.SourcePath, cancel.Token);
                var window = ClipIntermediateRender.Plan(snapshot, clip.ClipId, media.DurationSeconds, requested);
                var native = await ClipIntermediateRender.RenderAsync(window, width, path, cancel.Token);
                return (Window: window, Native: native);
            }, cancel.Token);
            if (!_closing)
                SetStatus($"Saved independent {(result.Native ? "GPU" : "software")} alpha intermediate: " +
                    $"{result.Window.LeadingFrames} leading + {result.Window.ClipFrames} body + " +
                    $"{result.Window.TrailingFrames} trailing frames. Original edits unchanged.");
        }
        catch (OperationCanceledException) { if (!_closing) SetStatus("Clip intermediate cancelled."); }
        catch (Exception ex) { if (!_closing) await ShowMessageAsync("Clip intermediate failed", ex.Message); }
        finally
        {
            _clipIntermediateCancel = null;
            UpdateRendererTransitionButtons();
        }
    }
}
