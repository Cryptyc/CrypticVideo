# PR 16 — Intelligent media search and organisation

Open **Intelligent search…** in the Media Bin. Search metadata and existing
source-relative transcript passages without installing a model. The Media Bin
and smart collections also accept `dialogue:"spoken phrase"`. Stale
transcripts are excluded rather than used for editing or search.

Optional offline inference:
- Select a trusted Windows Python executable with PyTorch, Transformers,
  Pillow and NumPy installed.
- Choose a locally installed Hugging Face CLIP model directory (for example
  clip-vit-base-patch32) and/or a compatible AudioSet AST model directory
  with safetensors weights and feature extractor/config/tokenizer files.
  Download dependencies and model files separately; the editor never downloads them.
- Analyze imported or selected media. Existing matching indexes are reused;
  select Rebuild to refresh them. Cancellation preserves completed media indexes.
- Use Visual or Audio to search automatically generated tags. Enable CLIP
  semantic search and select the same CLIP model to compare a natural-language
  text embedding against cached image embeddings. Results show source timestamps.
- Locate a result in the Media Bin. No timeline changes are made.

Indexes are disposable JSON files under LocalAppData/CrypticVideo/MediaSearch/v1.
They include a source path/size/mtime/generation stamp and model metadata identity.
They are not project data, and generated labels never overwrite hand-authored
metadata. Removing this cache folder with the editor closed clears the indexes.
No cloud API or network service is required. Use only trusted models and Python.

Analysis is explicitly started and uses the global resource manager's Low
priority child process admission. It processes one source at a time, caps visual
and audio sampling at 96 each, limits helper runtime and validates index size.
Sampling can miss brief events; visual tags and audio classes are approximate
model predictions, not verified detections or shot boundaries. Dialogue search
requires a current source transcript produced/imported through PR15. It does
not automatically transcribe previously untranscribed media.

Validation: run the headless regression executable on Windows with
`dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false`.
For manual acceptance, analyze a still, video with dialogue, and audio-only
recording; search a known visual concept, spoken phrase and sound; restart and
repeat without reanalysis; replace a source and confirm stale results disappear;
cancel a batch; test playback responsiveness and model errors.
