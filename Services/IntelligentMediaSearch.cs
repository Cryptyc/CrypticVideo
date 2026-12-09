using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Derived, machine-local search data. Never modifies source files or project annotations.</summary>
internal static class IntelligentMediaSearch
{
    internal sealed record Observation(double Time, string Kind, string Text, float[]? Vector = null);
    internal sealed record Index(int Version, MediaSourceFileStamp Stamp, string Generation,
        string VisualModel, string AudioModel, Observation[] Items, bool Scenes = false);
    internal sealed record Hit(MediaAsset Asset, double? Time, string Kind, string Text, double Score, MediaSourceFileStamp? Stamp = null, SourceTranscript? Transcript = null)
    {
        public override string ToString() => Asset.Name + (Time is double t ? $"  @ {t:0.000}s" : "") +
            $"  [{Kind}]  {Text}";
    }

    private const int Version = 2, MaxBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    internal static string CacheDirectory => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "CrypticVideo", "MediaSearch", "v2");
    private static string Key(MediaAsset asset) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.GetFullPath(asset.FilePath).ToUpperInvariant() + "\n" + asset.SourceGeneration)));
    private static string CachePath(MediaAsset asset) => Path.Combine(CacheDirectory, Key(asset) + ".json");

    internal static bool Valid(Index? index, MediaAsset asset) =>
        index is not null && index.Version == Version && index.Generation == asset.SourceGeneration &&
        index.Stamp.Matches(asset.FilePath) && index.VisualModel is { Length: <= 128 } &&
        index.AudioModel is { Length: <= 128 } && index.Items is { Length: <= 512 } &&
        index.Items.All(item => item is not null && double.IsFinite(item.Time) && item.Time >= 0 &&
            item.Time <= Math.Max(0, asset.DurationSeconds) + .05 &&
            (item.Kind is "visual" or "audio" or "scene") && item.Text is { Length: <= 2048 } &&
            (item.Vector is null || (item.Kind == "visual" && ValidVector(item.Vector))));

    private static bool ValidVector(float[] vector) => vector.Length is > 0 and <= 2048 &&
        vector.All(float.IsFinite) && vector.Sum(x => (double)x * x) is > .90 and < 1.10;

    internal static async Task<Index?> ReadAsync(MediaAsset asset, CancellationToken token)
    {
        try
        {
            var path = CachePath(asset);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxBytes) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                32768, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length > MaxBytes) return null;
            var result = await JsonSerializer.DeserializeAsync<Index>(stream, Json, token).ConfigureAwait(false);
            return Valid(result, asset) ? result : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            or NotSupportedException) { return null; }
    }

    private static async Task WriteAsync(MediaAsset asset, Index index, CancellationToken token)
    {
        if (!Valid(index, asset)) throw new InvalidDataException("Media changed or analysis is invalid.");
        Directory.CreateDirectory(CacheDirectory);
        var destination = CachePath(asset);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(index);
            if (data.Length > MaxBytes) throw new InvalidDataException("Index exceeds 8 MiB.");
            await File.WriteAllBytesAsync(temp, data, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!Valid(index, asset)) throw new InvalidDataException("Media changed during indexing.");
            File.Move(temp, destination, overwrite: true);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    // Model identity covers local model directory, including configuration and weight
    // file metadata. Models are trusted, explicitly selected, and never downloaded.
    internal static string ModelKey(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return "";
        var full = Path.GetFullPath(folder);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException(full);
        var builder = new StringBuilder(full.ToUpperInvariant());
        var modelFiles = Directory.EnumerateFiles(full).Take(257).ToArray();
        if (modelFiles.Length > 256) throw new InvalidDataException("Model folder contains too many files.");
        foreach (var f in modelFiles.OrderBy(p => p, StringComparer.Ordinal))
        {
            var info = new FileInfo(f);
            builder.Append('\n').Append(info.Name).Append(':').Append(info.Length)
                .Append(':').Append(info.LastWriteTimeUtc.Ticks);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    internal static async Task<Index> AnalyzeAsync(MediaAsset asset, string python, string visual,
        string audio, CancellationToken token, bool force = false, bool scenes = false)
    {
        var stamp = MediaSourceFileStamp.Capture(asset.FilePath);
        visual = asset.HasVideo || asset.IsStillImage ? visual : "";
        audio = asset.HasAudio ? audio : "";
        var vk = ModelKey(visual); var ak = ModelKey(audio);
        scenes = scenes && asset.HasVideo && !asset.IsStillImage && asset.DurationSeconds > 0;
        if (vk.Length == 0 && ak.Length == 0 && !scenes) throw new InvalidOperationException("No applicable analysis selected.");
        var existing = await ReadAsync(asset, token).ConfigureAwait(false);
        if (!force && existing is not null && existing.VisualModel == vk && existing.AudioModel == ak && existing.Scenes == scenes)
            return existing;
        var cuts = scenes ? await DetectScenesAsync(asset, token).ConfigureAwait(false) : Array.Empty<Observation>();
        var items = vk.Length > 0 || ak.Length > 0
            ? await RunAsync<Observation[]>(python, new[] { "index", FfmpegMediaService.FindTool("ffmpeg"),
                asset.FilePath, Math.Max(0, asset.DurationSeconds).ToString("R", CultureInfo.InvariantCulture),
                asset.IsStillImage ? "1" : "0", visual, audio,
                string.Join(",", cuts.Select(c => c.Time.ToString("R", CultureInfo.InvariantCulture))) }, token).ConfigureAwait(false)
            : Array.Empty<Observation>();
        if (items is null) throw new InvalidDataException("No analysis output.");
        if (vk != ModelKey(visual) || ak != ModelKey(audio)) throw new InvalidDataException("Model changed during analysis.");
        var index = new Index(Version, stamp, asset.SourceGeneration, vk, ak, items.Concat(cuts).ToArray(), scenes);
        await WriteAsync(asset, index, token).ConfigureAwait(false);
        return index;
    }

    // Decode consecutive frames with FFmpeg's scene score.
    internal static async Task<Observation[]> DetectScenesAsync(MediaAsset asset, CancellationToken token)
    {
        var info = new ProcessStartInfo { FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
            "-filter_threads", "1", "-t", Math.Min(asset.DurationSeconds, 4 * 3600).ToString("R", CultureInfo.InvariantCulture),
            "-i", asset.FilePath, "-map", "0:v:0", "-an", "-sn",
            "-vf", @"scale=320:-2,select=gt(scene\,0.35),metadata=print:key=lavfi.scene_score:file=-",
            "-fps_mode", "passthrough", "-frames:v", "192", "-f", "null", "NUL" }) info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info, "Detect scene boundaries", token,
            GlobalResourceManager.Priority.Low, executionLimit: TimeSpan.FromMinutes(30)).ConfigureAwait(false);
        var execution = child.ExecutionToken;
        var cuts = new List<Observation>();
        while (await child.Process.StandardOutput.ReadLineAsync(execution).ConfigureAwait(false) is { } line)
        {
            var match = Regex.Match(line, @"\bpts_time:(?<t>-?[\d.]+(?:[eE][+-]?\d+)?)");
            if (!match.Success || !double.TryParse(match.Groups["t"].Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var time) || !double.IsFinite(time) || time < 0 ||
                time > asset.DurationSeconds + .05 || cuts.Count >= 192) continue;
            if (cuts.Count == 0 || time > cuts[^1].Time)
                cuts.Add(new Observation(time, "scene", "Scene change / shot boundary"));
        }
        await child.Process.WaitForExitAsync(execution).ConfigureAwait(false);
        var error = await child.Errors.WaitAsync(execution).ConfigureAwait(false);
        execution.ThrowIfCancellationRequested();
        if (child.Process.ExitCode != 0) throw new InvalidOperationException("Scene analysis failed: " + error);
        return cuts.ToArray();
    }

    internal sealed record TagSummary(MediaSourceFileStamp Stamp, string Generation,
        IReadOnlyList<Observation> Items);
    internal static async Task<IReadOnlyDictionary<string, TagSummary>> ReadTagsAsync(
        IReadOnlyList<MediaAsset> assets, CancellationToken token)
    {
        using var lease = await GlobalResourceManager.Shared.AcquireAsync(GlobalResourceManager.Priority.Normal,
            1, 1, token, "Load generated media tags").ConfigureAwait(false);
        token = lease.Token;
        var results = new Dictionary<string, TagSummary>(StringComparer.Ordinal);
        foreach (var asset in assets)
        {
            token.ThrowIfCancellationRequested();
            var index = await ReadAsync(asset, token).ConfigureAwait(false);
            if (index is not null) results[asset.Id] = new(index.Stamp, index.Generation,
                index.Items.Select(i => i with { Vector = null }).ToArray());
        }
        return results;
    }
    internal static bool TagMatches(MediaAsset asset, string kind, string query,
        IReadOnlyDictionary<string, TagSummary>? tags) =>
        query.Length > 0 && tags is not null && tags.TryGetValue(asset.Id, out var tag) &&
        tag.Generation == asset.SourceGeneration && tag.Stamp.Matches(asset.FilePath) &&
        tag.Items.Any(i => i.Kind == kind && (query == "*" || Contains(i.Text, query)));

    internal static bool HitCurrent(Hit hit) =>
        (hit.Stamp is null || hit.Stamp.Value.Matches(hit.Asset.FilePath)) &&
        (hit.Transcript is null || (ReferenceEquals(hit.Transcript, hit.Asset.SourceSettings.Transcript) &&
            TranscriptEditingService.RecordingCurrent(hit.Asset, hit.Transcript)));

    internal static async Task<(string Key, float[] Vector)> EmbedAsync(string python, string model,
        string query, CancellationToken token)
    {
        var key = ModelKey(model);
        if (key.Length == 0 || query.Length is < 1 or > 512) throw new ArgumentException("Choose a CLIP model and query.");
        var vector = await RunAsync<float[]>(python, new[] { "query", model, query }, token).ConfigureAwait(false);
        if (vector is null || !ValidVector(vector) || key != ModelKey(model))
            throw new InvalidDataException("Invalid text embedding or changed model.");
        return (key, vector);
    }

    private static async Task<T?> RunAsync<T>(string python, string[] args, CancellationToken token)
    {
        if (!File.Exists(python)) throw new FileNotFoundException("Choose a trusted Python executable.", python);
        var dir = Path.Combine(Path.GetTempPath(), "CrypticVideo-media-search-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var script = Path.Combine(dir, "analyze.py");
            var output = Path.Combine(dir, "result.json");
            await File.WriteAllTextAsync(script, Worker, token).ConfigureAwait(false);
            var info = new ProcessStartInfo { FileName = python, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = dir };
            info.Environment["HF_HUB_OFFLINE"] = "1";
            info.Environment["TRANSFORMERS_OFFLINE"] = "1";
            info.Environment["OMP_NUM_THREADS"] = "1";
            info.Environment["MKL_NUM_THREADS"] = "1";
            info.ArgumentList.Add("-I"); info.ArgumentList.Add(script); info.ArgumentList.Add(output);
            foreach (var arg in args) info.ArgumentList.Add(arg);
            await using var child = await ChildProcess.StartScheduledAsync(info, "Local media analysis", token,
                GlobalResourceManager.Priority.Low, cpu: 1, disk: 1,
                executionLimit: TimeSpan.FromMinutes(30)).ConfigureAwait(false);
            var execution = child.ExecutionToken;
            var drain = child.Process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, execution);
            await child.Process.WaitForExitAsync(execution).ConfigureAwait(false);
            await drain.ConfigureAwait(false);
            var error = await child.Errors.WaitAsync(execution).ConfigureAwait(false);
            execution.ThrowIfCancellationRequested();
            if (child.Process.ExitCode != 0) throw new InvalidOperationException("Local media analysis failed: " + error);
            var fi = new FileInfo(output);
            if (!fi.Exists || fi.Length > MaxBytes) throw new InvalidDataException("Missing or oversized analysis output.");
            await using var stream = File.OpenRead(output);
            return await JsonSerializer.DeserializeAsync<T>(stream, Json, execution).ConfigureAwait(false);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    internal static bool DialogueMatches(MediaAsset asset, string query) =>
        query.Length > 0 && asset.SourceSettings.Transcript is { } t &&
        t.Generation == asset.SourceGeneration && TranscriptEditingService.RecordingCurrent(asset, t) &&
        t.Passages.Any(p => Contains(p.Text + " " + p.Speaker, query));

    private static bool Contains(string text, string query) =>
        text.Contains(query, StringComparison.OrdinalIgnoreCase);

    internal static double TextScore(string text, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return 0;
        if (Contains(text, query)) return 2;
        var words = Regex.Matches(query.ToLowerInvariant(), @"[\p{L}\p{N}]+")
            .Select(m => m.Value).Where(w => w.Length > 1 && w is not ("a" or "an" or "the" or "of" or "in" or "with" or "and" or "at" or "show" or "me"))
            .Distinct().Take(32).ToArray();
        if (words.Length == 0) return 0;
        var hits = words.Count(w => Regex.IsMatch(text, @"\b" + Regex.Escape(w) + @"\b", RegexOptions.IgnoreCase));
        return hits == 0 ? 0 : (double)hits / words.Length;
    }

    internal static double Similarity(float[]? left, float[]? right)
    {
        if (left is null || right is null || left.Length != right.Length || left.Length == 0) return -1;
        double sum = 0;
        for (int i = 0; i < left.Length; i++) sum += (double)left[i] * right[i];
        return double.IsFinite(sum) ? Math.Clamp(sum, -1, 1) : -1;
    }

    internal static async Task<Hit[]> SearchAsync(IReadOnlyList<MediaAsset> assets, string query,
        string kind, (string Key, float[] Vector)? semantic, CancellationToken token)
    {
        query = query.Trim();
        if (query.Length is < 1 or > 512) return Array.Empty<Hit>();
        using var lease = await GlobalResourceManager.Shared.AcquireAsync(GlobalResourceManager.Priority.Normal,
            1, 1, token, "Search media index").ConfigureAwait(false);
        token = lease.Token;
        var hits = new List<Hit>();
        void Add(Hit hit)
        {
            if (hit.Score <= 0) return;
            hits.Add(hit);
            if (hits.Count >= 2000) hits = hits.OrderByDescending(h => h.Score).Take(500).ToList();
        }
        foreach (var asset in assets)
        {
            token.ThrowIfCancellationRequested();
            if (kind is "all" or "metadata")
            {
                var metadata = string.Join(" ", asset.Name, asset.Tags, asset.Notes, asset.Kind);
                Add(new Hit(asset, null, "metadata", metadata, TextScore(metadata, query)));
            }
            if ((kind is "all" or "dialogue") && asset.SourceSettings.Transcript is { } transcript &&
                transcript.Generation == asset.SourceGeneration && TranscriptEditingService.RecordingCurrent(asset, transcript))
                foreach (var p in transcript.Passages)
                {
                    token.ThrowIfCancellationRequested();
                    Add(new Hit(asset, p.Start, "dialogue", p.Text, TextScore(p.Text + " " + p.Speaker, query), Transcript: transcript));
                }
            if (kind is "all" or "visual" or "audio" or "scene")
            {
                var index = await ReadAsync(asset, token).ConfigureAwait(false);
                if (index is null) continue;
                foreach (var item in index.Items)
                {
                    if (kind != "all" && kind != item.Kind) continue;
                    var score = TextScore(item.Text, query);
                    if (semantic is { } s && item.Kind == "visual" && s.Key == index.VisualModel)
                    {
                        var similarity = Similarity(item.Vector, s.Vector);
                        if (similarity >= .20) score = Math.Max(score, similarity);
                    }
                    Add(new Hit(asset, item.Time, item.Kind, item.Text, score, index.Stamp));
                }
            }
        }
        return hits.OrderByDescending(h => h.Score).ThenBy(h => h.Asset.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Time).Take(500).ToArray();
    }

    // CPU-only CLIP and AST on fixed, bounded source samples. Python and model
    // dependencies are opt-in; no remote code, cloud API, or implicit downloads.
    private const string Worker = """
import sys, os, json, subprocess, io, math
os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
import torch
torch.set_num_threads(1)
from transformers import CLIPModel, CLIPProcessor
out, mode, *args = sys.argv[1:]
def clip(folder):
    return (CLIPModel.from_pretrained(folder, local_files_only=True, use_safetensors=True).eval(),
            CLIPProcessor.from_pretrained(folder, local_files_only=True))
def normalize(x):
    if not isinstance(x, torch.Tensor):
        x = x.pooler_output
    return torch.nn.functional.normalize(x.float(), dim=-1)
with torch.inference_mode():
    if mode == "query":
        model, processor = clip(args[0])
        inputs = processor(text=[args[1]], return_tensors="pt", padding=True, truncation=True, max_length=77)
        result = normalize(model.get_text_features(**inputs))[0].tolist()
    elif mode == "index":
        ff, source, duration, still, visual, audio, scene_times = args
        duration = float(duration)
        if not math.isfinite(duration) or duration < 0: raise ValueError("Invalid duration")
        def sample(limit, interval):
            count = min(limit, max(1, math.ceil(duration / interval)))
            return [duration * i / count for i in range(count)]
        def ffmpeg(t, extra):
            cmd = [ff, "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
                   "-ss", format(t, ".6f"), "-i", source] + extra
            return subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE, check=True, timeout=90).stdout
        result = []
        if visual:
            from PIL import Image
            model, processor = clip(visual)
            labels = ["person", "crowd", "close up portrait", "wide shot", "interview", "city street",
                "building", "office", "interior", "outdoors", "forest", "mountains", "beach", "ocean",
                "river", "sky", "sunset", "night", "snow", "car", "train", "airplane", "boat",
                "dog", "cat", "bird", "food", "sports", "computer", "screen recording", "text",
                "concert", "stage", "nature", "road", "flowers", "hands", "product", "landscape"]
            text = normalize(model.get_text_features(**processor(text=["a photo of " + x for x in labels],
                return_tensors="pt", padding=True, truncation=True, max_length=77)))
            cuts = [float(x) for x in scene_times.split(",") if x]
            cut_samples = [min(max(0, duration - .001), x + .1) for x in cuts]
            if len(cut_samples) > 64:
                cut_samples = [cut_samples[i * len(cut_samples) // 64] for i in range(64)]
            times = sorted(set(sample(96 - len(cut_samples), 5) + cut_samples))
            for t in ([0.] if still == "1" else times):
                raw = ffmpeg(t, ["-map", "0:v:0", "-frames:v", "1", "-vf",
                    "scale=384:384:force_original_aspect_ratio=decrease", "-f", "image2pipe", "-vcodec", "mjpeg", "pipe:1"])
                if not raw: continue
                image = Image.open(io.BytesIO(raw)).convert("RGB")
                vec = normalize(model.get_image_features(**processor(images=image, return_tensors="pt")))[0]
                scores = text @ vec
                top = scores.topk(4).indices.tolist()
                tags = [labels[i] for i in top if float(scores[i]) >= .20]
                result.append(dict(Time=t, Kind="visual", Text=", ".join(tags) or "visual sample", Vector=vec.tolist()))
        if audio:
            import numpy as np
            from transformers import AutoFeatureExtractor, AutoModelForAudioClassification
            extractor = AutoFeatureExtractor.from_pretrained(audio, local_files_only=True, trust_remote_code=False)
            model = AutoModelForAudioClassification.from_pretrained(audio, local_files_only=True,
                trust_remote_code=False, use_safetensors=True).eval()
            for t in sample(96, 10):
                raw = ffmpeg(t, ["-map", "0:a:0", "-t", "10", "-vn", "-ac", "1", "-ar", "16000",
                                 "-f", "f32le", "pipe:1"])
                if not raw: continue
                wave = np.frombuffer(raw, dtype="<f4").copy()
                if len(wave) < 1600: continue
                scores = model(**extractor(wave, sampling_rate=16000, return_tensors="pt")).logits[0].sigmoid()
                tags = [str(model.config.id2label[i]) for i in scores.topk(min(4, len(scores))).indices.tolist()
                        if float(scores[i]) >= .20]
                if tags: result.append(dict(Time=t, Kind="audio", Text=", ".join(tags)))
    else: raise ValueError("Unknown analysis mode")
with open(out, "w", encoding="utf-8") as f:
    json.dump(result, f, allow_nan=False)
""";
}
