"""R13 (#2695): R12's copy with R13's models and R12's beside them (R11 arm b's left out). R11 (#2684), R10's copy with
R11's models. R10 (#2674, 2026-12-08): the three faults' rows of R10's registration (docs/plans/star-remover-training.md, "R10: the
known faults taught in the training truth", predictions 2 and 3; prediction 1 is read from each model's bright-stars.txt
that r10-step.sh writes). Every measure is the one the registration names, by the investigators' own code, read on the
plates the other R10 scripts made (as trained unless a row says the chain); nothing is decided here.

  NGC 1365's nucleus: m31_nucleus.py (<experiments>/r3u-src) at (2031, 1406), the share of the input's light taken in the
    central 6 px and 6 to 12 px per channel (median over the ring, as that script reads it), on r10_heldout.py's plates;
  NGC 1365's 400 px box and the part of it within 6 / 12 / 24 px of the nucleus: fix-nuclei/ngc1365_box_parts.py's read
    (the box at (2031, 1406), light above the box's 10th percentile);
  M31's nucleus: m31_nucleus.py at (2071, 1487) on each model's scorecard plate of the owner's Andromeda;
  the comet frame's core (C/2025 R3, 2026-05-11): mean G over mean R in the 16 px box at (1352, 2694) (the input 0.484,
    R7 and R8 as trained 1.02 to 1.37), as trained and through the chain; red at 8 to 13 px in the net's units as
    fix-clippedcore/stretched_core.py stretches (each channel's finite minimum, MTF to a 0.25 median; the input 0.946),
    on r10_split_heldout.py's plates.

    python -I r10_faults.py > faults.txt
"""
import os

import numpy as np
from astropy.io import fits

import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
NEW = machine_path("rounds") + "/newmasters-plates/ngc1365"
NGC1365 = (machine_path("rounds") + "/stack-ngc1365-1017/"
           "master_GreatBarredSpiralGalaxy_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits")
M31 = machine_path("starnet") + "/Andromeda_Galaxy-RGB-session_1.fits"
WHOLE = machine_path("scratch") + "/f2-whole-master"
COMET = (machine_path("rounds") + "/stack-all/"
         "hd115190-asi533-0511_master_C2025_R3_light_30s_-5C_OptolongL-QuadEnhance_g121_autocrop.fits")
SPLIT = machine_path("scratch") + "/r8/split-heldout/comet"
MODELS = [("StarXTerminator", "sxt"), ("R9c s0", "r9c_w3f5_s0"), ("R9c s1", "r9c_w3f5_s1"),
          ("R12 s0", "r12_s0"), ("R12 s1", "r12_s1"), ("R13 s0", "r13_s0"), ("R13 s1", "r13_s1")]


def load(p):
    d = np.asarray(fits.getdata(p), np.float64)
    return d[:3] if d.ndim == 3 else np.repeat(d[None], 3, 0)


def nucleus(inp, plate, x, y):
    """m31_nucleus.py's read, cut to a 40 px window (the rings reach 12 px)."""
    h = 20
    a = inp[:, y - h:y + h, x - h:x + h]
    st = a - plate[:, y - h:y + h, x - h:x + h]
    yy, xx = np.mgrid[-h:h, -h:h]
    r = np.hypot(xx, yy)
    out = []
    for lo, hi in ((0, 6), (6, 12)):
        m = (r >= lo) & (r < hi)
        out.append(" / ".join(f"{100 * np.nanmedian(st[c][m]) / np.nanmedian(a[c][m]):5.1f}" for c in range(3)))
    return f"central 6 px {out[0]} %   6-12 px {out[1]} %"


def box_parts(inp, plate):
    """ngc1365_box_parts.py's read."""
    cx, cy, half = 2031, 1406, 200
    a = np.nan_to_num(inp[:, cy - half:cy + half, cx - half:cx + half]).mean(0)
    b = np.nan_to_num(plate[:, cy - half:cy + half, cx - half:cx + half]).mean(0)
    sky = np.percentile(a, 10)
    den = (a - sky).clip(0).sum()
    yy, xx = np.mgrid[-half:half, -half:half]
    rr = np.hypot(xx, yy)
    taken = a - b
    return f"box {taken.sum() / den:.3f}; " + ", ".join(f"within {r} px {taken[rr < r].sum() / den:.3f}" for r in (6, 12, 24))


def mtf(m, x):
    x = np.clip(x, 0, 1)
    return (m - 1) * x / ((2 * m - 1) * x - m)


def main():
    print("== NGC 1365's nucleus (m31_nucleus.py at 2031, 1406), share of the input's light taken, R / G / B, as trained")
    inp = load(NGC1365)
    for label, k in MODELS:
        p = f"{NEW}/{k}.fits"
        print(f"{label:16s} {nucleus(inp, load(p), 2031, 1406) if os.path.exists(p) else 'no plate'}")
    print("\n== NGC 1365's 400 px box (r9c_heldout.py's) and its part near the nucleus (ngc1365_box_parts.py), as trained")
    for label, k in MODELS:
        p = f"{NEW}/{k}.fits"
        print(f"{label:16s} {box_parts(inp, load(p)) if os.path.exists(p) else 'no plate'}")
    print("   through the chain (bin-fix's remove-stars defaults, --no-stars)")
    for label, k in MODELS[1:]:
        p = f"{NEW}/{k}-chainbf.fits"
        print(f"{label:16s} {box_parts(inp, load(p)) if os.path.exists(p) else 'no plate'}")
    del inp
    print("\n== M31's nucleus on the owner's Andromeda (m31_nucleus.py at 2071, 1487), R / G / B, as trained (scorecard plates)")
    inp = load(M31)
    for label, k in MODELS[1:]:
        p = f"{WHOLE}/w-{k}/andromeda_starless.fits"
        print(f"{label:16s} {nucleus(inp, load(p), 2071, 1487) if os.path.exists(p) else 'no plate'}")
    del inp
    print("\n== The comet frame's core: mean G / mean R in the 16 px box at (1352, 2694); red at 8-13 px in the net's units")
    inp = load(COMET)
    mins, betas = [], []
    for c in range(3):
        v = inp[c][np.isfinite(inp[c])]
        mn = float(v.min()); md = float(np.median(v - mn))
        mins.append(mn); betas.append(md * (0.25 - 1) / (0.25 * (2 * md - 1) - md))
    cx, cy, h = 1353, 2697, 60
    yy, xx = np.mgrid[-h:h, -h:h]
    ring = (np.hypot(yy, xx) >= 8) & (np.hypot(yy, xx) < 13)

    def core(d):
        b = d[:, 2694 - 8:2694 + 8, 1352 - 8:1352 + 8]
        red = mtf(betas[0], np.maximum(d[0, cy - h:cy + h, cx - h:cx + h] - mins[0], 0))[ring].mean()
        return b[1].mean() / b[0].mean(), red

    g, red0 = core(inp)
    print(f"{'input':16s} G/R {g:.3f}   red 8-13 px {red0:.3f}")
    for label, k in MODELS:
        for tag, suffix in (("as trained", ""), ("chain", "-chainbf")):
            if k == "sxt" and suffix:
                continue
            p = f"{SPLIT}/{k}{suffix}.fits"
            if not os.path.exists(p):
                print(f"{label:16s} {tag:10s} no plate"); continue
            g, red = core(load(p))
            print(f"{label:16s} {tag:10s} G/R {g:.3f}   red 8-13 px {red:.3f} ({red / red0:.3f} of the input's)")


if __name__ == "__main__":
    main()
