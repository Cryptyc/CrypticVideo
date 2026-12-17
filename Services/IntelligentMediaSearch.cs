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
    internal sealed record Hit(MediaAsset Asset, double? Time, string Kind, string Text, double Score,
        MediaSourceFileStamp? Stamp = null, SourceTranscript? Transcript = null, bool GeneratedDialogue = false)
    {
        public override string ToString() => Asset.Name + (Time is double t ? $"  @ {t:0.000}s" : "") +
            $"  [{(GeneratedDialogue ? "generated dialogue" : Kind)}]  {Text}";
    }

    private const int MaxBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    internal static string CacheDirectory => PersistentCacheBudget.AnalysisDirectory;
    internal static bool ValidVector(float[] vector) => vector.Length is > 0 and <= 2048 &&
        vector.All(float.IsFinite) && vector.Sum(x => (double)x * x) is > .90 and < 1.10;

    internal static MediaSourceFileStamp? TryStamp(MediaAsset asset)
    {
        try { return MediaSourceFileStamp.CapturePersistent(asset.FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return null; }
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

    internal static async Task AnalyzeAsync(MediaAsset asset, string python, string visual,
        string audio, CancellationToken token, bool force = false, bool scenes = false,
        bool background = true)
    {
        var stamp = MediaSourceFileStamp.CapturePersistent(asset.FilePath);
        var store = MediaSearchIndexStore.Shared;
        var priority = background ? GlobalResourceManager.Priority.Low : GlobalResourceManager.Priority.Normal;
        var errors = new List<string>();
        async Task Stage(string kind, Func<Task<string>> modelKey,
            Func<CancellationToken, Task<Observation[]>> run)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var key = await modelKey().ConfigureAwait(false);
                var existing = await store.ReadHeaderAsync(asset, kind, stamp, token).ConfigureAwait(false);
                if (!force && existing?.Model == key &&
                    (kind != "visual" || await store.ReadAsync(asset, kind, stamp, token).ConfigureAwait(false) is not null)) return;
                var items = await run(token).ConfigureAwait(false);
                if (key != await modelKey().ConfigureAwait(false))
                    throw new InvalidDataException("Model changed during analysis.");
                await PublishComponentAsync(store, asset, MediaSearchIndexStore.Create(asset, stamp, kind, key, items),
                    priority, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (!UiErrorGuard.IsFatal(ex)) { errors.Add(kind + ": " + ex.Message); }
        }
        if (scenes && asset.HasVideo && !asset.IsStillImage && asset.DurationSeconds > 0)
            await Stage("scene", () => Task.FromResult("ffmpeg-scene-035-v1"),
                t => DetectScenesAsync(asset, t, priority)).ConfigureAwait(false);

        async Task<Observation[]> Model(string kind, string folder, CancellationToken t)
        {
            var cutHeader = kind == "visual" ? await store.ReadHeaderAsync(asset, "scene", stamp, t).ConfigureAwait(false) : null;
            var cuts = cutHeader?.Items ?? Array.Empty<Observation>();
            return await RunAsync<Observation[]>(python, new[] { "index", FfmpegMediaService.FindTool("ffmpeg"),
                asset.FilePath, Math.Max(0, asset.DurationSeconds).ToString("R", CultureInfo.InvariantCulture),
                asset.IsStillImage ? "1" : "0", kind == "visual" ? folder : "", kind == "audio" ? folder : "",
                string.Join(",", cuts.Select(c => c.Time.ToString("R", CultureInfo.InvariantCulture))) }, t, priority).ConfigureAwait(false)
                ?? throw new InvalidDataException("No analysis output.");
        }
        if (visual.Length > 0 && (asset.HasVideo || asset.IsStillImage))
            await Stage("visual", () => Task.FromResult(ModelKey(visual)), t => Model("visual", visual, t)).ConfigureAwait(false);
        if (audio.Length > 0 && asset.HasAudio)
            await Stage("audio", () => Task.FromResult(ModelKey(audio)), t => Model("audio", audio, t)).ConfigureAwait(false);
        if (errors.Count > 0) throw new InvalidOperationException(string.Join("; ", errors));
    }

    internal static async Task AnalyzeSpeechAsync(MediaAsset asset, MediaSearchSettings settings,
        bool force, bool background, CancellationToken token)
    {
        var stamp = MediaSourceFileStamp.CapturePersistent(asset.FilePath);
        var store = MediaSearchIndexStore.Shared;
        string Identity()
        {
            var exe = MediaSourceFileStamp.Capture(settings.Whisper);
            var model = MediaSourceFileStamp.Capture(settings.WhisperModel);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"whisper-v1\n{exe}\n{model}")));
        }
        var key = Identity();
        var existing = await store.ReadHeaderAsync(asset, "dialogue", stamp, token).ConfigureAwait(false);
        if (!force && existing?.Model == key &&
            await store.ReadAsync(asset, "dialogue", stamp, token).ConfigureAwait(false) is not null) return;
        var clip = new TimelineClip { MediaId = asset.Id, Duration = asset.DurationSeconds, IsAudio = true };
        var cues = await LocalTranscriptionService.TranscribeAsync(clip, asset, settings.Whisper,
            settings.WhisperModel, null, token, wordCues: true, background: background, constrained: true).ConfigureAwait(false);
        var transcript = TranscriptEditingService.Import(asset, cues, joinWordCues: true, trustSingleWordCues: false)
            with { RecordingStamp = new(stamp.Size, stamp.LastWriteTicks) };
        if (key != Identity()) throw new InvalidDataException("Whisper model changed during analysis.");
        await PublishComponentAsync(store, asset, MediaSearchIndexStore.Create(asset, stamp, "dialogue", key,
            Array.Empty<Observation>(), transcript), background ? GlobalResourceManager.Priority.Low : GlobalResourceManager.Priority.Normal,
            token).ConfigureAwait(false);
    }

    // No process lease is held here: each inference helper has already exited.
    // Budget serialization, cache enumeration, eviction and disk publication too.
    private static async Task PublishComponentAsync(MediaSearchIndexStore store, MediaAsset asset,
        MediaSearchIndexStore.Component component, GlobalResourceManager.Priority priority, CancellationToken token)
    {
        using var lease = await GlobalResourceManager.Shared.AcquireAsync(priority,
            1, 1, token, "Publish media search component").ConfigureAwait(false);
        await store.PublishAsync(asset, component, lease.Token).ConfigureAwait(false);
    }

    internal static async Task<SourceTranscript?> GeneratedTranscriptAsync(MediaAsset asset, CancellationToken token)
    {
        if (TryStamp(asset) is not { } stamp) return null;
        var c = await MediaSearchIndexStore.Shared.ReadAsync(asset, "dialogue", stamp, token).ConfigureAwait(false);
        return c?.Payload.Transcript;
    }

    // Decode consecutive frames with FFmpeg's scene score.
    internal static async Task<Observation[]> DetectScenesAsync(MediaAsset asset, CancellationToken token,
        GlobalResourceManager.Priority priority = GlobalResourceManager.Priority.Normal)
    {
        var info = new ProcessStartInfo { FileName = FfmpegMediaService.FindTool("ffmpeg"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-threads", "1",
            "-filter_threads", "1", "-t", Math.Min(asset.DurationSeconds, 4 * 3600).ToString("R", CultureInfo.InvariantCulture),
            "-i", asset.FilePath, "-map", "0:v:0", "-an", "-sn",
            "-vf", @"scale=320:-2,select=gt(scene\,0.35),metadata=print:key=lavfi.scene_score:file=-",
            "-fps_mode", "passthrough", "-frames:v", "192", "-f", "null", "NUL" }) info.ArgumentList.Add(arg);
        await using var child = await ChildProcess.StartScheduledAsync(info, "Detect scene boundaries", token,
            priority, executionLimit: TimeSpan.FromMinutes(30)).ConfigureAwait(false);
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
        IReadOnlyList<Observation> Items, SourceTranscript? GeneratedTranscript = null);

    internal static async Task<TagSummary?> ReadTagsAsync(MediaAsset asset, bool includeDialogue, CancellationToken token)
    {
        if (TryStamp(asset) is not { } stamp) return null;
        var items = new List<Observation>();
        foreach (var kind in new[] { "visual", "audio", "scene" })
        {
            var header = await MediaSearchIndexStore.Shared.ReadHeaderAsync(asset, kind, stamp, token).ConfigureAwait(false);
            if (header is not null) items.AddRange(header.Items);
        }
        var speech = includeDialogue && asset.SourceSettings.Transcript is null
            ? (await MediaSearchIndexStore.Shared.ReadAsync(asset, "dialogue", stamp, token).ConfigureAwait(false))?.Payload.Transcript
            : null;
        return new(stamp, asset.SourceGeneration, items, speech);
    }

    internal static bool TagMatches(MediaAsset asset, string kind, string query,
        IReadOnlyDictionary<string, TagSummary>? tags) =>
        query.Length > 0 && tags is not null && tags.TryGetValue(asset.Id, out var tag) &&
        tag.Generation == asset.SourceGeneration && (tag.Stamp with { SampleHash = null }).Matches(asset.FilePath) &&
        tag.Items.Any(i => i.Kind == kind && (query == "*" || Contains(i.Text, query)));

    internal static bool HitCurrent(Hit hit) =>
        (hit.Stamp is null || hit.Stamp.Value.Matches(hit.Asset.FilePath)) &&
        (hit.GeneratedDialogue ? hit.Asset.SourceSettings.Transcript is null :
            hit.Transcript is null || (ReferenceEquals(hit.Transcript, hit.Asset.SourceSettings.Transcript) &&
            TranscriptEditingService.RecordingCurrent(hit.Asset, hit.Transcript)));

    internal static async Task<(string Key, float[] Vector)> EmbedAsync(string python, string model,
        string query, CancellationToken token)
    {
        var key = ModelKey(model);
        if (key.Length == 0 || query.Length is < 1 or > 512) throw new ArgumentException("Choose a CLIP model and query.");
        var vector = await RunAsync<float[]>(python, new[] { "query", model, query }, token, GlobalResourceManager.Priority.Visible).ConfigureAwait(false);
        if (vector is null || !ValidVector(vector) || key != ModelKey(model))
            throw new InvalidDataException("Invalid text embedding or changed model.");
        return (key, vector);
    }

    private static async Task<T?> RunAsync<T>(string python, string[] args, CancellationToken token, GlobalResourceManager.Priority priority)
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
            info.Environment["CUDA_VISIBLE_DEVICES"] = "";
            info.ArgumentList.Add("-I"); info.ArgumentList.Add(script); info.ArgumentList.Add(output);
            foreach (var arg in args) info.ArgumentList.Add(arg);
            await using var child = await ChildProcess.StartScheduledAsync(info, "Local media analysis", token,
                priority, cpu: 1, disk: 1,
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

    internal static bool DialogueMatches(MediaAsset asset, string query, IReadOnlyDictionary<string, TagSummary>? tags = null)
    {
        var t = asset.SourceSettings.Transcript;
        if (t is null && tags is not null && tags.TryGetValue(asset.Id, out var generated) &&
            generated.Generation == asset.SourceGeneration && (generated.Stamp with { SampleHash = null }).Matches(asset.FilePath))
            t = generated.GeneratedTranscript;
        return query.Length > 0 && t is not null && TranscriptEditingService.RecordingCurrent(asset, t) &&
            t.Passages.Any(p => Contains(p.Text + " " + p.Speaker, query));
    }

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

    internal static double MontageScore(double textScore, double similarity)
    {
        // Put lexical and semantic evidence on comparable scales. Prefer
        // corroborating labels without drowning out strong semantic-only hits.
        var text = Math.Clamp(textScore / 2, 0, 1);
        var semantic = similarity >= .20 ? Math.Clamp((similarity - .20) / .25 + .1, 0, 1) : 0;
        return Math.Max(text, semantic) + .15 * Math.Min(text, semantic);
    }

    internal static async Task<Hit[]> SearchAsync(IReadOnlyList<MediaAsset> assets, string query,
        string kind, (string Key, float[] Vector)? semantic, CancellationToken token, int perAssetLimit = 0,
        double shotSeconds = 3, (double Start, double End)? sourceWindow = null)
    {
        if (perAssetLimit is < 0 or > 100 || (perAssetLimit > 0 || sourceWindow.HasValue) && kind != "visual" ||
            !double.IsFinite(shotSeconds) || shotSeconds < .25 || shotSeconds > 30 ||
            sourceWindow is { } w && (!double.IsFinite(w.Start) || !double.IsFinite(w.End) || w.Start < 0 || w.End <= w.Start))
            throw new ArgumentException("Per-source candidate limits apply only to visual search.");
        query = query.Trim();
        if (query.Length is < 1 or > 512) return Array.Empty<Hit>();
        using var lease = await GlobalResourceManager.Shared.AcquireAsync(GlobalResourceManager.Priority.Normal,
            1, 1, token, "Search media index").ConfigureAwait(false);
        token = lease.Token;
        var hits = new List<Hit>();
        var perAsset = new List<Hit>();
        var tiers = Enumerable.Range(0, perAssetLimit).Select(_ => new List<Hit>()).ToArray();
        void Add(Hit hit)
        {
            if (hit.Score <= 0) return;
            if (perAssetLimit > 0)
            {
                perAsset.Add(hit);
                return;
            }
            hits.Add(hit);
            if (hits.Count >= 2000) hits = hits.OrderByDescending(h => h.Score).Take(500).ToList();
        }
        foreach (var asset in assets)
        {
            token.ThrowIfCancellationRequested();
            perAsset.Clear();
            if (kind is "all" or "metadata")
            {
                var metadata = string.Join(" ", asset.Name, asset.Tags, asset.Notes, asset.Kind);
                Add(new Hit(asset, null, "metadata", metadata, TextScore(metadata, query)));
            }
            if (TryStamp(asset) is not { } stamp) continue;
            if (kind is "all" or "dialogue")
            {
                var transcript = asset.SourceSettings.Transcript;
                bool generated = transcript is null;
                if (generated) transcript = (await MediaSearchIndexStore.Shared.ReadAsync(asset, "dialogue", stamp, token)
                    .ConfigureAwait(false))?.Payload.Transcript;
                if (transcript is not null && TranscriptEditingService.RecordingCurrent(asset, transcript))
                    foreach (var p in transcript.Passages)
                    {
                        token.ThrowIfCancellationRequested();
                        Add(new Hit(asset, p.Start, "dialogue", p.Text, TextScore(p.Text + " " + p.Speaker, query),
                            stamp, generated ? null : transcript, generated));
                    }
            }
            foreach (var componentKind in new[] { "visual", "audio", "scene" })
            {
                if (kind != "all" && kind != componentKind) continue;
                var header = await MediaSearchIndexStore.Shared.ReadHeaderAsync(asset, componentKind, stamp, token).ConfigureAwait(false);
                if (header is null) continue;
                float[]?[]? vectors = null;
                if (semantic is { } sem && componentKind == "visual" && sem.Key == header.Model)
                {
                    var full = await MediaSearchIndexStore.Shared.ReadAsync(asset, componentKind, stamp, token).ConfigureAwait(false);
                    if (full is not null) { header = full.Header; if (header.Model == sem.Key) vectors = full.Payload.Vectors; }
                }
                for (int i = 0; i < header.Items.Length; i++)
                {
                    var item = header.Items[i];
                    if (sourceWindow is { } bounds && (!double.IsFinite(item.Time) || item.Time < bounds.Start || item.Time >= bounds.End)) continue;
                    var score = TextScore(item.Text, query);
                    if (perAssetLimit > 0 || sourceWindow.HasValue)
                    {
                        var similarity = semantic.HasValue && vectors is not null
                            ? Similarity(vectors[i], semantic.Value.Vector) : -1;
                        score = MontageScore(score, similarity);
                    }
                    else if (semantic.HasValue && vectors is not null)
                    {
                        var similarity = Similarity(vectors[i], semantic.Value.Vector);
                        if (similarity >= .20) score = Math.Max(score, similarity);
                    }
                    Add(new Hit(asset, item.Time, item.Kind, item.Text, score, stamp));
                }
            }
            if (perAssetLimit > 0)
            {
                var diverse = DiverseVisualCandidates(perAsset, shotSeconds, perAssetLimit, sourceWindow);
                for (int i = 0; i < diverse.Length; i++)
                {
                    tiers[i].Add(diverse[i]);
                    if (tiers[i].Count >= 1000)
                        tiers[i] = RankVisual(tiers[i]).Take(500).ToList();
                }
            }
        }
        if (perAssetLimit > 0) return tiers.SelectMany(tier => RankVisual(tier)).Take(500).ToArray();
        return hits.OrderByDescending(h => h.Score).ThenBy(h => h.Asset.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(h => h.Time).Take(500).ToArray();
    }

    private static IOrderedEnumerable<Hit> RankVisual(IEnumerable<Hit> hits) =>
        hits.OrderByDescending(h => h.Score).ThenBy(h => h.Asset.Id, StringComparer.Ordinal)
            .ThenBy(h => h.Time).ThenBy(h => h.Text, StringComparer.Ordinal);

    internal static Hit[] DiverseVisualCandidates(IEnumerable<Hit> hits, double seconds, int limit,
        (double Start, double End)? sourceWindow = null)
    {
        var kept = new List<(Hit Hit, double Start, double End)>();
        foreach (var hit in RankVisual(hits))
        {
            if (hit.Time is not double time || !double.IsFinite(time) || hit.Kind != "visual" ||
                !double.IsFinite(hit.Score) || hit.Score <= 0) continue;
            double lo = sourceWindow?.Start ?? 0;
            double hi = Math.Min(sourceWindow?.End ?? hit.Asset.DurationSeconds, hit.Asset.DurationSeconds);
            if (!double.IsFinite(hi) || hi <= lo || time < lo || time >= hi) continue;
            double length = Math.Min(seconds, hi - lo);
            double start = Math.Clamp(time - length / 2, lo, hi - length);
            double end = start + length;
            if (kept.Any(k => k.Hit.Asset.Id == hit.Asset.Id && k.Start < end - 1e-7 && start < k.End - 1e-7))
                continue;
            kept.Add((hit, start, end));
            if (kept.Count >= limit) break;
        }
        return kept.Select(k => k.Hit).ToArray();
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
                   "-filter_threads", "1", "-ss", format(t, ".6f"), "-i", source, "-threads", "1"] + extra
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
