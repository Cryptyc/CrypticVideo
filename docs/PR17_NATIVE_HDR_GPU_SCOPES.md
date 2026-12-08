# PR 17 — GPU scopes and HDR precision groundwork (partial)

## Implemented
- FP16 SDR compositor scratch targets on supporting D3D11 devices, reverting to BGRA8 under memory pressure. Final output, export encoder and decoder ABI are unchanged.
- Optional native compute shader: RGB/luma histogram, luma waveform, BT.709 approximate vectorscope and RGB parade. Bounded sample grid, 47,105 32-bit counters (188,420 bytes), no CPU pixel readback.
- Only the clean native viewer requests scopes, with a nominal 100 ms cadence and paused-frame update exceptions. The worker copies bin data before the existing frame fence and attempts a nonblocking map after it; no extra fence. Old native binaries retain preview without GPU scopes. Scope plots do not consume shared texture mutex keys.
- Software scopes also support parade, and histogram normalization accounts for every channel.
- Inspect display queries the current window's DXGI output via IDXGIOutput6, reports the OS output colour space, bit depth and reported luminance; never implies that the editor itself is displaying HDR.
- Managed contract checks for scope plane packing, invalid data and parade orientation.

## Not yet implemented
True HDR is not achieved by changing the scratch format. Existing decoder and shaders remain SDR/display-referred, clamp values and present BGRA8 through Avalonia. PQ/HLG decoding and linear-light compositing, Rec.2020 transforms, native 10-bit HDR swapchain, DXGI swapchain color-space negotiation, HDR metadata, nits-based calibrated scopes, independent asynchronous query ring and HDR export remain outstanding. HDR-to-SDR preparation is unchanged. No HDR capabilities are advertised by this draft.

## Windows manual validation (not run)
- Build managed and native targets using existing README commands.
- Compare native and software histogram, waveform, UV and parade for flat black/white, RGB patches and gradients. Every channel/grid must sum to the same sample count. Verify no clipping of RGB histogram plot.
- Enable GPU viewer with Color workspace; check playback, scrubbing, paused parameter edits, overlay selection, project switches, native failure and software fallback. Recheck with older compatible DLL.
- Inspect display on SDR and HDR-enabled Windows monitors, including moving the window between outputs. The editor remains SDR.
- Test 4K and memory pressure; compare FP16 versus prior BGRA8 multilayer rendering and export parity. Inspect D3D11 debug layer for resource binding/copy warnings.
