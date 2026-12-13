"""R16's planted rows binned by ground (#2713; fork A's M2, review-2026-12-12/A-synthesis.md): reported beside the guard
line, which is plant_read.py's own "planted ... bright ... left" line. Same arguments as plant_read.py:

    python -I r16t_plant_bins.py <master> <plate of the master> <plant folder> <label> <seed>=<plate of planted-<seed>.fits> ...

Per plant, plant_read.py's share taken, by its own rule (the taken light in a 2 px disc less its ring median 5 to 9 px
out, over the planted light's own; LEFT means under half taken), binned two ways:
  - the GROUND under the plant: the master's luminance in the net's units, low-passed at 4 px (fork A's ground, as
    n2n_smoke.ground_weights reads the truth at 4 px). The units: the 1e-5 quantile black point (R16's contract) and an
    MTF to a 0.25 median, fix-clippedcore/stretched_core.py's stretch with the quantile in place of the minimum. Bins
    under 0.15, 0.15 to 0.30, 0.30 to 0.45 (the band R14's kept truth fills, fork A's H1) and 0.45 or over;
  - the TEXTURE: the spot's local noise over the sky's (plants-<seed>.tsv's local_noise): under 1.5, 1.5 to 3, 3 or over.
Bright plants of 20 to 150 sky sigma (the guard line's plants) and dark plants of the same light, each bin's n and left %.
"""
import csv
import os
import sys

import numpy as np
from astropy.io import fits
from scipy.ndimage import gaussian_filter

master, plate0, folder, label = sys.argv[1:5]
runs = [s.split("=", 1) for s in sys.argv[5:]]


def load(path):
    x = np.nan_to_num(np.asarray(fits.getdata(path), np.float64))
    return x[:3].mean(axis=0) if x.ndim == 3 else x


m, s0 = load(master), load(plate0)
noise = 1.4826 * float(np.median(np.abs(np.diff(m[::3], axis=1)))) / np.sqrt(2)
yy, xx = np.mgrid[-9:10, -9:10]
rr2 = xx ** 2 + yy ** 2
disc, ring = rr2 <= 4, (rr2 >= 25) & (rr2 <= 81)


def row_light(q):
    return float((q - np.median(q[ring]))[disc].sum())


# the ground in the net's units: the quantile over the frame's covered pixels (its exact-zero canvas ring left out, as the
# well-covered stretch leaves it out), so the ring's zeros do not set the black point
v = m[np.isfinite(m) & (m != 0)]
bp = float(np.quantile(v, 1e-5))
md = float(np.median(v - bp))
beta = md * (0.25 - 1) / (0.25 * (2 * md - 1) - md)
x = np.clip(m - bp, 0, 1)
stretched = (beta - 1) * x / ((2 * beta - 1) * x - beta)
ground = gaussian_filter(stretched, 4.0)

rows = []
for seed, plate in runs:
    pm, sp = load(os.path.join(folder, f"planted-{seed}.fits")), load(plate)
    t = pm - m
    took = t - (sp - s0)
    for r in csv.DictReader(open(os.path.join(folder, f"plants-{seed}.tsv"), encoding="utf-8"), delimiter="\t"):
        x0, y0 = int(r["x"]), int(r["y"])
        box = (slice(y0 - 9, y0 + 10), slice(x0 - 9, x0 + 10))
        rows.append((r["kind"], float(r["light"]), float(r["local_noise"]), float(ground[y0, x0]),
                     row_light(took[box]) / row_light(t[box])))
kind = np.array([r[0] for r in rows])
light, tex, gr, taken = (np.array([r[i] for r in rows], float) for i in (1, 2, 3, 4))
sel_light = (light >= 20) & (light < 150)


def part(sel):
    if sel.sum() < 5:
        return f"n {int(sel.sum()):3d} left     -  "
    return f"n {int(sel.sum()):3d} left {(taken[sel] < 0.5).mean() * 100:5.1f} %"


print(f"{label}: {len(rows)} plants; ground in the net's units (black point {bp:.4g}, MTF {beta:.4f} to a 0.25 median, 4 px low-pass)")
print("  plants of 20 to 150 sky sigma by the ground under them:")
for lo, hi in ((0, 0.15), (0.15, 0.30), (0.30, 0.45), (0.45, 9)):
    g = sel_light & (gr >= lo) & (gr < hi)
    print(f"    {lo:4.2f} to {'more' if hi > 1 else f'{hi:4.2f}'}        bright {part(g & (kind == 'bright'))} | dark {part(g & (kind == 'dark'))}")
print("  plants of 20 to 150 sky sigma by the spot's texture (local noise over the sky's):")
for lo, hi in ((0, 1.5), (1.5, 3.0), (3.0, 1e9)):
    g = sel_light & (tex >= lo) & (tex < hi)
    print(f"    {lo:4.1f} to {'more' if hi > 1e8 else f'{hi:4.1f}'}         bright {part(g & (kind == 'bright'))} | dark {part(g & (kind == 'dark'))}")
b = sel_light & (kind == "bright")
print(f"ground-binned {label} bright n {int(b.sum())}: " + "; ".join(
    f"{lo:.2f}-{hi if hi < 1 else 'more'} {part(b & (gr >= lo) & (gr < hi))}" for lo, hi in ((0, 0.15), (0.15, 0.30), (0.30, 0.45), (0.45, 9))))
