# PR 16 — Intelligent media search and organisation

Open **Intelligent search…** in the Media Bin. Search metadata, source-relative
dialogue, visual/audio tags, and detected scene changes. Select a result to
locate the original asset or open the source monitor at the matching timestamp.
Double-click opens the source monitor where supported. Stale recording results
are rejected before navigation; no timeline edits are performed.

## Local setup

Scene detection uses bundled FFmpeg and does not require AI models.
Expand **Local analysis setup and automatic indexing** to select trusted local
executables and model folders. Paths are saved only when you choose Validate
paths and save settings. Settings are machine-local, never loaded from projects.

For visual/audio analysis, install PyTorch, Transformers, Pillow and NumPy in a
trusted Windows Python environment. Choose a local CLIP folder (e.g.
openai/clip-vit-base-patch32, with safetensors weights) and/or AudioSet AST
folder (compatible with Transformers AutoModelForAudioClassification, using
safetensors weights). The optional, explicitly user-run Setup-MediaSearch.ps1
creates a separate CPU Python environment and can download user-selected model
repositories:

    .\scripts\Setup-MediaSearch.ps1 -Python 'C:\Python311\python.exe' -VisualRepository 'openai/clip-vit-base-patch32'

Add -AudioRepository with a compatible AudioSet AST repository if desired.
Review repository trust and model licensing before installation. The setup
script requires internet access. Normal editor analysis never downloads models.
The UI validates file layout, not model compatibility; actual inference reports
dependency/model errors. Speech setup uses a separately installed trusted
whisper-cli and compatible local GGML model.

## Analysis

Select scene detection and/or model folders. Analyze imported media or just
selected media. Enable Rebuild existing indexes to regenerate derived data.
When speech is configured, sources without transcripts are transcribed
automatically, including in manually started analysis batches. Existing
transcripts (including corrections) are never overwritten. Generated speech is stored in the disposable search cache with estimated Whisper timing.
It is searchable without changing the project or its undo/redo history. To use it
in Professional Transcript editing, select a generated dialogue result and click
**Adopt generated transcript for editing**. This explicit edit uses the existing
source history and project validation. Authored transcripts take precedence.
Silent sources can have empty transcripts. Sources longer than four hours require
shorter source analysis.

To analyze new imports automatically, explicitly enable automatic analysis
and save settings. A single project-bound queue processes eligible sources at
low priority. Cancel queued automatic analysis to stop the current batch;
disabling automatic analysis and saving stops future import jobs. Project
switch and application shutdown cancel project-bound work. Completed
indexes are retained. Automatic transcripts, visual/audio/scene data are disposable machine-local
indexes; only explicit adoption changes project history. Manual search and analysis
preempt queued/running automatic jobs, which resume afterward. Scene, visual,
audio and speech components publish independently, including after partial
failures. Whisper and FFmpeg extraction are constrained to CPU-only single-threaded
processing for search jobs. Semantic queries use visible-priority admission.

Scene changes are detected via FFmpeg consecutive-frame scene scores (0.35
threshold), limited to the first four hours or 192 detected cuts. Visual
embeddings sample up to 96 frames, combining cut-adjacent frames with uniform
coverage. Audio uses up to 96 ten-second samples. These limits, scene heuristic
and model predictions can miss cuts, objects, short events or words; there is
no guarantee of exhaustive recognition.

## Search and smart collections

Choose a category or All; CLIP semantic search compares text embeddings with
image embeddings from the same selected model. Without a model, use text
matching against existing tags, source metadata and dialogue. Scene category
with an empty query lists detected cuts. The Media Bin's saved smart collections
and text field accept combined queries such as:

- dialogue:"hello world"
- visual:beach audio:applause
- scene:* type:video rating>=4

Generated tag queries load cache data asynchronously and reject stale
recordings. Manual tags are never overwritten. Generated tags are local to
each machine; saved criteria travel with the project, but indexes may need to
be regenerated there.

Indexes live in LocalAppData/CrypticVideo/MediaSearch/v3. Each component includes
recording path, size, mtime and generation, its own model identity, and an atomic
publication ID. Unselected components are retained when reanalyzing a subset.
Text-only searches read lightweight headers without deserializing visual vectors;
up to 64 headers are retained in memory. The shared store enforces a 1 GiB disk
budget within the editor process, evicting oldest publications as needed. V1/V2
indexes are not reused; regenerate them and remove old cache folders if desired.
Deleting the cache folder while the editor is closed clears generated data. No cloud API is
required. Use only trusted executables and models.

## Verification

Run the headless regression suite on Windows:

    dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false

For scene-filter acceptance generate a two-shot fixture with a cut at 1 second:

    ffmpeg -f lavfi -i color=black:s=320x180:r=25:d=1 -f lavfi -i color=white:s=320x180:r=25:d=1 -filter_complex "[0:v][1:v]concat=n=2:v=1:a=0[v]" -map "[v]" -c:v ffv1 cuts.mkv
    dotnet run --project tests/PlaybackEffectsChecks -p:BundleFFmpeg=false -- --media-search-scene-smoke cuts.mkv

Set CRYPTICVIDEO_FFMPEG_DIR to the Windows FFmpeg bin folder if necessary.
Manually test model setup, search/seek, restart cache reuse, generated smart
collections, automatic import transcription, cancellation, project switching,
relink and source replacement, and playback responsiveness. Confirm a manually
corrected transcript remains unchanged. The FFmpeg scene filter was verified
with a synthetic black-to-white fixture in Linux; Windows GUI, actual model
inference and the .NET regression executable still require runtime validation.
