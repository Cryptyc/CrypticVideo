# FFmpeg binary distribution notice

CrypticVideo downloads and redistributes **two separate executables**,
`ffmpeg.exe` and `ffprobe.exe`, from gyan.dev's static "full" Windows build.
The editor invokes these executables as separate processes, rather than
statically or dynamically linking FFmpeg libraries into CrypticVideo.

- Upstream project: https://ffmpeg.org/
- FFmpeg source for this release series: https://github.com/FFmpeg/FFmpeg/tree/n9.0.2
- Binary builder: https://www.gyan.dev/ffmpeg/builds/
- Selected release: https://github.com/GyanD/codexffmpeg/releases/tag/9.0.2
- Binary archive: `ffmpeg-9.0.2-full_build.zip`
- Release archive SHA-256:
  `759d0a9831c436a0eb331ad36f236c06cb04aaa0005da46571f0e9d3d9206f6b`

This build is configured with `--enable-gpl --enable-version3`, so the
bundled executables are licensed under the **GPL version 3 or later**. It
includes GPL-only libraries that CrypticVideo uses: libvidstab for video
stabilisation, and libx264 and libx265 for H.264 and HEVC export.
CrypticVideo itself only runs these executables as separate processes and
does not link FFmpeg code.

The included `licenses` directory has FFmpeg's licensing overview, the GPL
v2/v3 and LGPL v2.1/v3 texts, and any notice files shipped in the binary
archive (gyan.dev's archive includes its own `LICENSE` and `README.txt`). FFmpeg is copyright its respective
authors and contributors. See https://ffmpeg.org/legal.html .

**Source availability:** The corresponding FFmpeg release can be fetched
from its upstream source Git repository at the link above; gyan.dev lists
the versions of every bundled library on its builds page. The exact build
configuration can be inspected with `ffmpeg.exe -buildconf` after packaging.

**Redistribution:** If shipping a CrypticVideo installer, include the
`ffmpeg` directory and all accompanying notices/licenses. Distributing GPL
binaries obliges you to make the corresponding source available to
recipients (GPL v3 section 6), for example by hosting or offering the
source of FFmpeg and the bundled libraries for this exact build. Evaluate
the precise licensing and patent obligations (x264 and x265 cover patented
formats) before releasing commercially. FFmpeg and other codec-related trademarks
remain the property of their respective owners.
