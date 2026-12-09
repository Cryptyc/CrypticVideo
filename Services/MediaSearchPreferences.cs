using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

internal sealed record MediaSearchSettings(string Python = "", string Visual = "", string Audio = "",
    string Whisper = "", string WhisperModel = "", bool Scenes = true, bool AutoAnalyze = false)
{
    internal bool HasModels => Python.Length > 0 && (Visual.Length > 0 || Audio.Length > 0);
    internal bool HasSpeech => Whisper.Length > 0 && WhisperModel.Length > 0;
    internal bool Applies(MediaAsset media) =>
        (Scenes && media.HasVideo && !media.IsStillImage) ||
        (HasModels && ((Visual.Length > 0 && (media.HasVideo || media.IsStillImage)) ||
            (Audio.Length > 0 && media.HasAudio))) || (HasSpeech && media.HasAudio);
}

internal static class MediaSearchPreferences
{
    private static string PathName => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "CrypticVideo", "media-search.json");
    private static readonly object Gate = new();
    private static MediaSearchSettings? _current;
    internal static MediaSearchSettings Load()
    {
        lock (Gate) return _current ??= Read(PathName);
    }
    internal static MediaSearchSettings Read(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 32768) return new();
            var value = JsonSerializer.Deserialize<MediaSearchSettings>(File.ReadAllText(path));
            return value is not null && Valid(value) ? value : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return new(); }
    }
    internal static bool Valid(MediaSearchSettings s) => new[] { s.Python, s.Visual, s.Audio, s.Whisper, s.WhisperModel }
        .All(p => p is { Length: <= 4096 } && (p.Length == 0 || Path.IsPathFullyQualified(p)));
    internal static void ValidateSetup(MediaSearchSettings s)
    {
        if (!Valid(s)) throw new InvalidDataException("Choose absolute local paths.");
        if ((s.Visual.Length > 0 || s.Audio.Length > 0) && !File.Exists(s.Python))
            throw new InvalidDataException("Choose an installed Python executable.");
        foreach (var model in new[] { s.Visual, s.Audio }.Where(p => p.Length > 0))
        {
            if (!Directory.Exists(model) || !File.Exists(Path.Combine(model, "config.json")) ||
                !Directory.EnumerateFiles(model, "*.safetensors").Any())
                throw new InvalidDataException("Model folder must contain config.json and safetensors weights: " + model);
        }
        if ((s.Whisper.Length > 0 || s.WhisperModel.Length > 0) &&
            (!File.Exists(s.Whisper) || !File.Exists(s.WhisperModel)))
            throw new InvalidDataException("Choose both whisper-cli and its GGML model.");
    }
    internal static void Save(MediaSearchSettings value)
    {
        ValidateSetup(value);
        lock (Gate)
        {
            AtomicFile.WriteAllText(PathName, JsonSerializer.Serialize(value));
            _current = value;
        }
    }
}
