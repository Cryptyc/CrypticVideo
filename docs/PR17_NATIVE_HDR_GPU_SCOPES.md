# PR 17 — Native HDR and GPU scopes

## Implementation
- Existing native SDR compositing uses FP16 scratch surfaces when supported; BGRA8 presentation remains unchanged.
- Experimental separate Native HDR monitor accepts original matching tagged PQ/HLG 10-bit limited-range Rec.2020 video, up to four D3D11VA sources and the existing 16:9 plan limit. It requires exact frame tags and P010, checks driver conversion capabilities, converts to full-range RGB10 PQ, decodes PQ into FP16 linear Rec.2020, interpolates and blends in linear light, and encodes PQ at the final stage.
- Dedicated owned confidence-monitor window uses a Win32 child HWND and DXGI RGB10 flip swapchain with explicit PQ/2020 colour space and user-configured HDR metadata; it requires Windows HDR active on a 10-bit output. Moving to SDR, project/sequence/proxy changes or driver failure fail closed; main SDR viewer is retained. It samples the playhead at up to 10 Hz, not full-rate audio-master playback.
- SDR and HDR GPU histograms, waveform, vectorscope and RGB parade use compact counter readback. HDR waveform computes Rec.2020 linear luminance, then PQ-spaced absolute-nit grid. RGB and chroma plots remain PQ signal-domain. Three query/staging slots with nonblocking GetData/Map; stale results are never published as a different frame. Scope GPU work is still submitted before the existing compositor fence, not an independent GPU queue.
- Experimental native Main10 HEVC export requires both CRYPTICVIDEO_EXPERIMENTAL_NATIVE_GPU_EXPORT=1 and CRYPTICVIDEO_EXPERIMENTAL_NATIVE_HDR_EXPORT=1. Matching PQ or HLG working/output profile only; explicit driver RGB10 PQ-to-P010 conversion, tags and PQ MaxCLL/MaxFALL side data, metadata checks and 10-bit YUV sample parity against FFmpeg. Any unsupported conversion or validation failure retains existing production fallback. No CI/build changes.
- CPU-side ST2084 reference and ten-bit parity assertions added.

## Deliberate limits / remaining validation
No native HDR effects parity for arbitrary grades, masks, graphics, adjustment layers, non-normal blend modes, mixed SDR/HDR, overrides, nested sequences or complex effects. Unsupported timelines are refused before native admission. HDR monitor is independent and sampled, not integrated into the GPU-first full-rate playback scheduler. HLG conversion depends on driver OOTF/colour conversion; display tone mapping is OS/display-managed; no custom display-specific tone mapping. HDR export is experimental, only native HEVC Main10 on supported drivers; HLG output requires explicit driver support. No mastering-display metadata is fabricated for encoded files. GPU scope query ring does not remove scope compute from the existing composition fence. No Windows build or GPU tests were executed.

## Windows validation
- Rebuild optional native DLL and managed app. Verify shader compilation and DXGI debug layer.
- Use known Rec.2020 PQ and HLG 10-bit tagged ramps and patches. Compare PQ nits against reference (100 nits = .508078, 1000 = .751827); test alpha/dissolves, scope plots, moving display, project changes, window close and device loss.
- Compare SDR scopes, FP16 parity, legacy DLL fallback and memory pressure. Run GPU contract tests and native smoke test.
- Exercise native HDR export separately for PQ and HLG. Verify ffprobe tags, 10-bit precision, content light metadata, timestamps, frame counts and 10-bit sample parity. If driver/NVENC refuses or parity fails, FFmpeg fallback must preserve delivery.
