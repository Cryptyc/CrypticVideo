# FFmpeg binary distribution notice

CrypticVideo downloads and redistributes **two separate executables**,
`ffmpeg.exe` and `ffprobe.exe`, produced by BtbN/FFmpeg-Builds.
The editor invokes these executables as separate processes, rather than
statically or dynamically linking FFmpeg libraries into CrypticVideo.

- Upstream project: https://ffmpeg.org/
- FFmpeg source for this release series: https://github.com/FFmpeg/FFmpeg/tree/n9.0.2
- Third-party binary build scripts: https://github.com/BtbN/FFmpeg-Builds
- Selected LGPL-only release: https://github.com/BtbN/FFmpeg-Builds/releases/tag/autobuild-2026-11-04-12-51
- Binary archive: `ffmpeg-n9.0.2-47-gb204e94e90-win64-lgpl-9.0.zip`
- Release archive SHA-256:
  `b0c31bfb357a54131eba431fc2e313157109e457e82d89c9117915892252909c`
- FFmpeg revision reported by BtbN for this build: `n9.0.2-47-gb204e94e90`

The LGPL-only variant deliberately omits GPL-only external libraries,
including libx264 and libx265. This can reduce available encoding formats
relative to GPL builds, but video *decoding* for CrypticVideo's preview
does not need those optional encoders.

FFmpeg is licensed under the LGPL v2.1 or later, subject to the exact
configuration and individually licensed components of the downloaded build.
The included `licenses` directory has FFmpeg's licensing overview and
the LGPL v2.1/v3 texts. Any upstream notice files included by the
binary builder are also copied there. FFmpeg is copyright its respective
authors and contributors. See https://ffmpeg.org/legal.html .

**Source availability:** The corresponding FFmpeg revision can be fetched
from its upstream source Git repository and the BtbN build scripts are
available at the links above. The exact build configuration can be
inspected with `ffmpeg.exe -buildconf` after packaging.

**Redistribution:** If shipping a CrypticVideo installer, include the
`ffmpeg` directory and all accompanying notices/licenses. Evaluate
the precise licensing and patent obligations of your chosen binary build
before releasing commercially. FFmpeg and other codec-related trademarks
remain the property of their respective owners.
