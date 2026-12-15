"""The training plates' galaxy cores (owner, 2026-12-10: "why don't we use the core protection to prevent the core from being
taken as this large star?"). Glue only: the nuclei are `tianwen dataset galaxy-nuclei`'s (catalogued galaxies with a peak 20
pixel sigma or more over their 30-50 px annulus, on plate-solved masters), and the read is m31_nucleus.py's: the share of the
input's light a plate no longer holds, the median over the central 6 px and over 6 to 12 px, per channel, then the channels'
mean. Reads only a 40 px window of each file.

    python -I plate_repair_galaxy_cores.py --out <tsv> [label=plates-dir ...]
"""
import argparse
import os

import numpy as np
from astropy.io import fits

import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
from machine_paths import machine_path
BAKE = machine_path("datasets") + "/2026-10-12-full"
R8 = machine_path("scratch") + "/r8"
LISTS = [(machine_path("scratch") + "/plate-repair/galaxies/store-nuclei20.tsv", f"{BAKE}/session-masters", f"{BAKE}/starless/plates"),
         (machine_path("scratch") + "/plate-repair/galaxies/r8-nuclei20.tsv", f"{R8}/bake/session-masters", f"{R8}/starless/plates")]
TEACHER = machine_path("fast_scratch") + "/h4/teacher-med/plates"
H = 20


def stem(session):
    return session.replace("/", "_").replace("|", "_")


def window(path, x, y):
    with fits.open(path, memmap=True) as f:
        d = f[0].data
        a = np.asarray(d[..., y - H:y + H, x - H:x + H], np.float64)
    return a if a.ndim == 3 else a[None]


def taken(inp, plate):
    yy, xx = np.mgrid[-H:H, -H:H]
    r = np.hypot(xx, yy)
    out = []
    for lo, hi in ((0, 6), (6, 12)):
        m = (r >= lo) & (r < hi)
        per = [np.nanmedian(inp[c][m] - plate[min(c, plate.shape[0] - 1)][m]) / np.nanmedian(inp[c][m]) for c in range(inp.shape[0])]
        out.append(float(np.mean(per)))
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True)
    ap.add_argument("extra", nargs="*", help="label=plates-dir")
    a = ap.parse_args()
    extra = [tuple(e.split("=", 1)) for e in a.extra]
    cols = ["store", "teacher"] + [lab for lab, _ in extra]
    with open(a.out, "w", encoding="utf-8") as o:
        o.write("session\tgalaxy\tx\ty\tpeak_sigma\t" + "\t".join(f"{c}_0_6\t{c}_6_12" for c in cols) + "\n")
        for lst, masters, store in LISTS:
            for line in open(lst, encoding="utf-8"):
                if line.startswith("#") or not line.strip():
                    continue
                session, name, x, y, peak, _ = line.rstrip("\n").split("\t")
                x, y, k = int(x), int(y), stem(session)
                mpath = f"{masters}/{k}.fits"
                if not os.path.exists(mpath):
                    continue
                inp = window(mpath, x, y)
                paths = {"store": f"{store}/{k}_plate.fits", "teacher": f"{TEACHER}/{k}_plate.fits"}
                paths.update({lab: f"{d}/{k}_plate.fits" for lab, d in extra})
                cells = []
                for c in cols:
                    p = paths[c]
                    if os.path.exists(p):
                        t = taken(inp, window(p, x, y))
                        cells += [f"{t[0]:.3f}", f"{t[1]:.3f}"]
                    else:
                        cells += ["", ""]
                o.write(f"{session}\t{name}\t{x}\t{y}\t{peak}\t" + "\t".join(cells) + "\n")
    print("written", a.out)


if __name__ == "__main__":
    main()
