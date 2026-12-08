using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private CancellationTokenSource? _audioStemExport;

    private async void ExportAudioStems_Click(object? sender, RoutedEventArgs e)
    {
        if (_audioStemExport is not null) { SetStatus("An audio stem export is already active."); return; }
        var origin = _project;
        var id = origin.ActiveSequenceId;
        try
        {
            var kind = await AskAsync("Export audio stems",
                "Export aligned 48 kHz, 24-bit WAV files from sequence zero. Track and bus taps are post-fader; nested and upstream/downstream stems can overlap.",
                "Master + tracks + buses", "Master + buses", "Cancel");
            if (kind == "Cancel" || !ReferenceEquals(origin, _project) || id != origin.ActiveSequenceId) return;
            if (kind != "Master + tracks + buses" && kind != "Master + buses") return;
            var layout = await AskAsync("Master layout", "Stems are stereo; the master can be stereo or discrete 5.1.",
                "Stereo", "5.1 surround", "Cancel");
            if (layout != "Stereo" && layout != "5.1 surround") return;
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose parent folder for audio stems", AllowMultiple = false
            });
            var folder = folders.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(folder) || !ReferenceEquals(origin, _project) ||
                id != origin.ActiveSequenceId || _closing || _audioStemExport is not null) return;
            var snapshot = TimelineRenderService.Capture(origin);
            using var cancel = new CancellationTokenSource();
            _audioStemExport = cancel;
            try
            {
                var progress = new Progress<RenderProgress>(p => { if (!_closing) SetStatus(p.Detail); });
                var result = await AudioStemExportService.ExportAsync(snapshot, folder,
                    tracks: kind == "Master + tracks + buses", buses: true,
                    layout == "5.1 surround" ? AudioDeliveryLayout.Surround51 : AudioDeliveryLayout.Stereo,
                    progress, cancel.Token);
                if (!_closing) SetStatus("Audio stems exported: " + result);
            }
            finally { if (ReferenceEquals(_audioStemExport, cancel)) _audioStemExport = null; }
        }
        catch (OperationCanceledException) { if (!_closing) SetStatus("Audio stem export cancelled."); }
        catch (Exception ex) { if (!_closing) await ShowMessageAsync("Audio stem export failed", ex.Message); }
    }

    private void CancelAudioStemExport_Click(object? sender, RoutedEventArgs e) =>
        _audioStemExport?.Cancel();
}
