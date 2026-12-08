using System.Text.Json;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private static FilePickerFileType MixerConfigurationType() => new("CrypticVideo mixer configuration")
    { Patterns = new[] { "*.cvmix" } };

    private async void SaveMixerConfiguration_Click(object? sender, RoutedEventArgs e)
    {
        var origin = _project;
        var sequenceId = origin.ActiveSequence.Id;
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save mixer configuration", SuggestedFileName = "Mixer.cvmix",
                DefaultExtension = "cvmix", ShowOverwritePrompt = true,
                FileTypeChoices = new[] { MixerConfigurationType() }
            });
            var path = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path) || !ReferenceEquals(origin, _project) ||
                origin.ActiveSequence.Id != sequenceId) return;
            if (!path.EndsWith(".cvmix", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Use a .cvmix file.");
            var snapshot = MixerConfiguration.Capture(origin);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(snapshot));
            SetStatus("Saved static mixer configuration (automation and plug-ins excluded).");
        }
        catch (Exception ex) { await ShowMessageAsync("Mixer configuration save failed", ex.Message); }
    }

    private async void LoadMixerConfiguration_Click(object? sender, RoutedEventArgs e)
    {
        var origin = _project;
        var sequenceId = origin.ActiveSequence.Id;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Load mixer configuration", AllowMultiple = false,
                FileTypeFilter = new[] { MixerConfigurationType() }
            });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            // Bound data before deserialization, including concurrent file growth.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 256 * 1024) throw new InvalidDataException("Mixer configuration is too large.");
            var data = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(data);
            var configuration = JsonSerializer.Deserialize<MixerConfiguration>(data)
                ?? throw new InvalidDataException("Empty mixer configuration.");
            if (!ReferenceEquals(origin, _project) || origin.ActiveSequence.Id != sequenceId) return;
            if (!configuration.ValidFor(origin)) throw new InvalidDataException("Mixer layout does not match, or file is invalid.");
            var answer = await AskAsync("Apply mixer configuration?",
                "Replace static mixer and routing controls by track section and ordinal. Existing automation and VST3 chains remain intact.",
                "Apply", "Cancel");
            if (answer != "Apply" || !ReferenceEquals(origin, _project) ||
                origin.ActiveSequence.Id != sequenceId) return;
            var resolved = configuration.Resolve(origin);
            BeginEffectEdit();
            origin.AudioTracks = resolved.Tracks;
            origin.MasterAudio = resolved.Master;
            MarkLiveTimelineDirty();
            Timeline.InvalidateVisual();
            SynchronizeMixerPanels();
            QueueMixerRefresh();
            SetStatus("Mixer configuration applied.");
        }
        catch (Exception ex) { await ShowMessageAsync("Mixer configuration load failed", ex.Message); }
    }
}
