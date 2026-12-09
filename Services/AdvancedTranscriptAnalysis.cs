using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Explicitly selected local Python environment. No installation,
/// credential storage, shell expansion or media upload by the editor.</summary>
internal static class AdvancedTranscriptAnalysis
{
    // PCM is decoded by our FFmpeg, so Python needs no additional codec setup.
    // Use actual sample counts, not rounded VAD timestamps. Credentials are
    // obtained by huggingface_hub from its cache/environment, never argv.
    private const string Script = """
        import sys, json, wave, gc, math, os
        import numpy as np
        import torch
        import whisperx
        from silero_vad import load_silero_vad, get_speech_timestamps

        wav, output, model_name, diarize = sys.argv[1:5]
        os.environ['HF_HUB_DISABLE_TELEMETRY'] = '1'
        torch.set_num_threads(2)
        with wave.open(wav, 'rb') as stream:
            if (stream.getframerate(), stream.getnchannels(), stream.getsampwidth()) != (16000, 1, 2):
                raise ValueError("Expected 16 kHz mono signed PCM")
            audio = np.frombuffer(stream.readframes(stream.getnframes()), dtype='<i2').astype(np.float32) / 32768.0
        if audio.size == 0:
            raise ValueError('Decoded audio is empty')
        vad = load_silero_vad()
        speech = get_speech_timestamps(torch.from_numpy(audio), vad, sampling_rate=16000,
                                      min_silence_duration_ms=300, speech_pad_ms=100)
        regions = [{"start": int(r["start"]) / 16000.0, "end": int(r["end"]) / 16000.0} for r in speech]
        del vad
        result = {"segments": []}
        if regions:
            asr = whisperx.load_model(model_name, "cpu", compute_type="int8", vad_method="silero")
            result = asr.transcribe(audio, batch_size=4)
            del asr
            gc.collect()
            if result.get("segments"):
                aligner, metadata = whisperx.load_align_model(language_code=result["language"], device="cpu")
                result = whisperx.align(result["segments"], aligner, metadata, audio, "cpu",
                                        interpolate_method="ignore", return_char_alignments=False)
                del aligner
                gc.collect()
                if diarize == "1":
                    from huggingface_hub import get_token
                    from whisperx.diarize import DiarizationPipeline, assign_word_speakers
                    token = get_token()
                    if not token:
                        raise RuntimeError("Sign in to Hugging Face in the selected environment and accept the diarization model terms.")
                    pipeline = DiarizationPipeline(token=token, device="cpu")
                    result = assign_word_speakers(pipeline(audio), result)
        # Strip model-specific fields (and any speaker embeddings). Only
        # editorial timestamps, text and anonymous per-recording labels persist.
        segments = []
        for segment in result.get("segments", []):
            if not str(segment.get("text", "")).strip():
                continue
            entry = {key: segment[key] for key in ("start", "end", "text", "speaker") if key in segment}
            if "words" in segment:
                entry["words"] = [{key: word[key] for key in ("word", "start", "end", "speaker") if key in word and
                                   (key not in ("start", "end") or (word[key] is not None and math.isfinite(float(word[key]))))}
                                  for word in segment["words"]]
            segments.append(entry)
        with open(output, "w", encoding="utf-8") as stream:
            json.dump({"segments": segments, "speech_regions": regions, "analyzed_through_seconds": len(audio) / 16000.0}, stream, ensure_ascii=False, allow_nan=False,
                      default=lambda value: value.item())
        """;

    internal static async Task<SourceTranscript> AnalyzeAsync(MediaAsset media, string python,
        string model, bool diarize, IProgress<string>? progress, CancellationToken token)
    {
        if (!media.HasAudio || !File.Exists(media.FilePath) || !double.IsFinite(media.DurationSeconds) ||
            media.DurationSeconds <= 0 || media.DurationSeconds > 3600)
            throw new InvalidOperationException("Aligned transcription supports online audio sources up to one hour.");
        if (!File.Exists(python) || model is not ("tiny" or "base" or "small" or "medium" or "large-v3"))
            throw new ArgumentException("Select an installed Python interpreter and supported Whisper model.");
        var folder = Path.Combine(Path.GetTempPath(), "CrypticVideo-aligned-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var wav = Path.Combine(folder, "audio.wav");
            var output = Path.Combine(folder, "result.json");
            var script = Path.Combine(folder, "analysis.py");
            await File.WriteAllTextAsync(script, Script, token);
            progress?.Report("Extracting source audio…");
            await LocalTranscriptionService.RunAsync(FfmpegMediaService.FindTool("ffmpeg"), new[]
            {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-i", media.FilePath,
                "-t", media.DurationSeconds.ToString("R", CultureInfo.InvariantCulture),
                "-map", "0:a:0", "-vn", "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", "-y", wav
            }, token);
            progress?.Report("Running local neural speech detection, transcription, forced alignment and optional speaker diarisation…");
            await LocalTranscriptionService.RunAsync(python,
                new[] { "-I", script, wav, output, model, diarize ? "1" : "0" }, token);
            token.ThrowIfCancellationRequested();
            if (!File.Exists(output) || new FileInfo(output).Length > 32 * 1024 * 1024)
                throw new InvalidDataException("Missing or oversized analysis output.");
            var json = await File.ReadAllTextAsync(output, token);
            var result = await Task.Run(() => TranscriptEditingService.ImportJson(media, json), token);
            if (result.SpeechRegions is null)
                throw new InvalidDataException("Analysis did not return voice activity regions.");
            return result;
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
