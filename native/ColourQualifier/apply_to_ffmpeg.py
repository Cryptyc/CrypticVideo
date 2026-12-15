#!/usr/bin/env python3
"""Install the filter source into a separate FFmpeg 9.x source checkout before configure."""
import argparse
from pathlib import Path
import shutil

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("source", type=Path)
args = parser.parse_args()
src = args.source.resolve()
here = Path(__file__).resolve().parent
filters = src / "libavfilter"
allfilters = filters / "allfilters.c"
makefile = filters / "Makefile"
if not (src / "configure").is_file() or not allfilters.is_file() or not makefile.is_file():
    parser.error("Expected an FFmpeg source tree")
declaration = "extern const FFFilter ff_vf_cvqualifier;"
rule = "OBJS-$(CONFIG_CVQUALIFIER_FILTER) += vf_cvqualifier.o"
a = allfilters.read_text(encoding="utf-8")
m = makefile.read_text(encoding="utf-8")
anchor = "extern const FFFilter ff_vf_curves;"
if anchor not in a:
    parser.error("Unsupported FFmpeg filter registration layout; use the pinned FFmpeg 9 source")
if declaration not in a:
    a = a.replace(anchor, declaration + "\n" + anchor, 1)
if rule not in m:
    m += "\n" + rule + "\n"
for name in ("cvqualifier_kernel.h", "vf_cvqualifier.c"):
    shutil.copyfile(here / name, filters / name)
allfilters.write_text(a, encoding="utf-8")
makefile.write_text(m, encoding="utf-8")
print("Installed cvqualifier source. Re-run configure (enable cvqualifier if using a restricted filter list), build and install FFmpeg.")
