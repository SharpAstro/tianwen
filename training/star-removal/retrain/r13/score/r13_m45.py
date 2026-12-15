"""R10 (#2674, 2026-12-08): M45's reflection nebula, a REPORTED row added after the owner's look at R10 s0 ("this is still
not great M45"), not a registered guard. The Pleiades master of 2022-01-05 at 1:2, every panel through ONE stretch (the
judge's plate's 0.5th to 99.9th percentile, asinh 10), and the light each plate leaves 40 to 170 px from Merope, Maia and
Electra (bright-stars.txt's ring medians less the plate's sky, the master's pixel sigma, the channels' mean) beside the
judge's, which keeps the nebula.

    python -I r10_m45.py      -> <rounds>/r10/look/m45-wide.png, and the rows on stdout
"""
import os
import re

import numpy as np
from astropy.io import fits
from PIL import Image, ImageDraw

import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
M = machine_path("datasets") + "/2026-10-12-full/session-masters/iTelescope-T68_No-Filter_Pleiades_2022-01-05_ASCOM_M45_Color.fits"
P = machine_path("rounds") + "/r4g/pleiades"
OUT = machine_path("rounds") + "/r13/look/m45-wide.png"
# R13 (#2695): R13's seeds, with R12's seed 0 beside (the same data less the kept cores).
COLS = [("input", None), ("judge (StarXTerminator)", "sxt"), ("R9c s0 (ships today)", "r9c_w3f5_s0"), ("R13 s0", "r13_s0"),
        ("R13 s1", "r13_s1"), ("R12 s0 (no kept cores, R12)", "r12_s0")]
X0, X1, Y0, Y1 = 2400, 4600, 200, 2400
STARS = ["merope-2022-01-05", "maia-2022-01-05", "electra-2022-01-05", "alcyone-2022-01-05"]
NEB = (40, 60, 80, 100, 120, 140)


def path(k):
    return M if k is None else (f"{P}/sxt_starless.fits" if k == "sxt" else f"{P}/{k}-trained_starless.fits")


def crop(p):
    with fits.open(p, memmap=True) as f:
        return np.nan_to_num(np.asarray(f[0].data[:3, Y0:Y1, X0:X1], np.float32))


def rings(model):
    out, star, blk = {}, None, None
    f = f"{machine_path('experiments')}/explore/{model}/bright-stars.txt"
    if not os.path.exists(f"{machine_path('experiments')}/explore/{model}/done"):
        return None
    for line in open(f, encoding="utf8"):
        m = re.match(r"=== (\S+) ", line)
        if m:
            star = m.group(1); out[star] = {}; continue
        m = re.match(r"(.+?): ring medians", line)
        if m:
            blk = "model" if m.group(1).endswith("as trained") and model in m.group(1) else m.group(1)
            out[star][blk] = {}; continue
        m = re.match(r"\s+(\d+) to\s+(\d+)\s+([-\d.]+) /\s+([-\d.]+) /\s+([-\d.]+)", line)
        if m and star and blk:
            out[star][blk][int(m.group(1))] = sum(float(m.group(i)) for i in (3, 4, 5)) / 3
    return out


def main():
    cols = [(n, k) for n, k in COLS if k is None or os.path.exists(path(k))]
    j = crop(path("sxt"))
    lo = np.percentile(j, 0.5, axis=(1, 2), keepdims=True); hi = np.percentile(j, 99.9, axis=(1, 2), keepdims=True)
    tiles = []
    for name, k in cols:
        a = crop(path(k))
        v = np.arcsinh(10 * np.clip((a - lo) / (hi - lo), 0, 1)) / np.arcsinh(10)
        im = Image.fromarray((255 * v.transpose(1, 2, 0)).astype(np.uint8)).resize(((X1 - X0) // 2, (Y1 - Y0) // 2), Image.LANCZOS)
        ImageDraw.Draw(im).text((8, 6), name + "  (1:2)", fill=(255, 255, 0)); tiles.append(im)
    w, h = tiles[0].size
    ncol = 3 if len(tiles) > 4 else 2
    nrow = (len(tiles) + ncol - 1) // ncol
    sheet = Image.new("RGB", (ncol * (w + 6), nrow * (h + 6)), (30, 30, 30))
    for i, t in enumerate(tiles):
        sheet.paste(t, ((i % ncol) * (w + 6), (i // ncol) * (h + 6)))
    os.makedirs(os.path.dirname(OUT), exist_ok=True)
    sheet.save(OUT)
    print(f"written {OUT} {sheet.size}: " + ", ".join(n for n, _ in cols))
    base = rings("r9c_w3f5_s0")
    print("\nLight left 40 to 170 px from each star, summed over the rings 40-60 ... 140-170 (pixel sigma less the plate's"
          " sky, channels' mean), and as a share of the judge's (which keeps the nebula):")
    models = [("judge", None), ("R9c s0", "r9c_w3f5_s0"), ("R13 s0", "r13_s0"), ("R13 s1", "r13_s1"), ("R12 s0", "r12_s0"), ("R12 s1", "r12_s1")]
    data = {k: rings(k) for _, k in models if k}
    print(f"{'star':22} " + " ".join(f"{n:>16}" for n, _ in models))
    for s in STARS:
        judge = sum(base[s]["sxt"][r] for r in NEB)
        cells = []
        for n, k in models:
            if k is None:
                cells.append(f"{judge:16.1f}"); continue
            d = data.get(k)
            if d is None:
                cells.append(f"{'not yet':>16}"); continue
            v = sum(d[s]["model"][r] for r in NEB)
            cells.append(f"{v:8.1f} ({v / judge:4.2f})")
        print(f"{s:22} " + " ".join(cells))
    # R11's guard (#2684): on Merope, Maia and Electra the light left at least 0.8 of the judge's, on each seed and on the
    # mean of an arm's two seeds.
    print("\nGuard, M45's reflection nebula: at least 0.8 of the judge's on Merope, Maia and Electra (2022-01-05)")
    guarded = STARS[:3]
    for arm, seeds in (("R13", ("r13_s0", "r13_s1")), ("R12", ("r12_s0", "r12_s1"))):
        if any(data.get(k) is None for k in seeds):
            print(f"  arm {arm}: not yet scored"); continue
        share = {k: {s: sum(data[k][s]["model"][r] for r in NEB) / sum(base[s]["sxt"][r] for r in NEB) for s in guarded} for k in seeds}
        mean = {s: (share[seeds[0]][s] + share[seeds[1]][s]) / 2 for s in guarded}
        for label, row in ((seeds[0], share[seeds[0]]), (seeds[1], share[seeds[1]]), ("mean", mean)):
            worst = min(row.values())
            print(f"  arm {arm} {label:8}: " + ", ".join(f"{s.split('-')[0]} {row[s]:.2f}" for s in guarded)
                  + f"  -> {'HOLDS' if worst >= 0.8 else 'FAILS'} (lowest {worst:.2f})")


if __name__ == "__main__":
    main()
