"""The planted-star test, step 1 (2026-11-23): copy real faint dark-sky stars onto bright nebula and onto dark sky.

    python -I plant_stars.py <master> <gaia.csv> <out folder> [--seeds 1,2,3] [--per-block 2] [--light 7,150]

The question: is a faint star on bright nebula left because of the nebula under it? A donor is a catalogued star on
dark sky (its 32 px block under 5 sky sigma over the frame's sky, as nebula_stars_row.py has it) with no other
catalogued star within 2.5 mag of it inside 12 px (the field holds a catalogued star every 8 px, most of them far
under the noise), whose light in a 2 px disc over its annulus is --light sky sigma. Its stamp is the
master's 21 px patch less the median of the ring 7.5 to 10 px out, tapered from 1 at 4.5 px to 0 at 7.5 px. Each donor
is added twice, at whole-pixel offsets: once on bright nebula (a block 20 sky sigma or more over the sky) and once on
dark sky, each spot with no catalogued star brighter than BP 17.5 within 8 px and no other plant within 14 px. So the same light, with its
own noise and the master's own point spread, sits on the two backgrounds. Per seed: planted-<seed>.fits (the master
plus the stamps, the master's header) and plants-<seed>.tsv (kind, x, y, the donor, its light in sky sigma, the spot's
level and its local noise over the sky's).
"""
import argparse
import csv
import os

import numpy as np
from astropy.io import fits
from scipy.spatial import cKDTree

p = argparse.ArgumentParser()
p.add_argument("master")
p.add_argument("gaia")
p.add_argument("out")
p.add_argument("--seeds", default="1,2,3")
p.add_argument("--per-block", type=int, default=2)
p.add_argument("--light", default="7,150")
p.add_argument("--psf", action="store_true",
               help="plant a noise-free copy of the master's own mean star (the median of its bright isolated dark-sky stars, "
                    "150 to 1500 sky sigma, centred and normalised), at a random sub-pixel place and a light drawn evenly in "
                    "log over --light, in place of a donor's own stamp (which carries the donor's noise a second time)")
a = p.parse_args()
LO, HI = (float(v) for v in a.light.split(","))
BRIGHT, DARK, B, R = 20.0, 5.0, 32, 10

hdr = fits.getheader(a.master)
raw = np.asarray(fits.getdata(a.master))
if raw.ndim != 2:
    raise SystemExit("a one-plane master is expected (the Sagittarius master)")
m = np.nan_to_num(raw.astype(np.float64))
H, W = m.shape
noise = 1.4826 * float(np.median(np.abs(np.diff(m[::3], axis=1)))) / np.sqrt(2)
bh, bw = H // B, W // B
lvl = np.median(m[:bh * B, :bw * B].reshape(bh, B, bw, B).transpose(0, 2, 1, 3).reshape(bh, bw, -1), axis=2)
lvl = (lvl - np.percentile(lvl, 5)) / noise
cat = np.array([(float(r["x"]), float(r["y"]), float(r["mag"])) for r in csv.DictReader(open(a.gaia, encoding="utf-8"))])
tree = cKDTree(cat[:, :2])

yy, xx = np.mgrid[-R:R + 1, -R:R + 1]
rr = np.hypot(xx, yy)
taper = np.clip((7.5 - rr) / 3.0, 0.0, 1.0)
taper = 0.5 - 0.5 * np.cos(np.pi * taper)
far = (rr >= 7.5) & (rr <= 10.0)
disc = rr <= 2.0
ring = (rr >= 5.0) & (rr <= 9.0)


def local_noise(x, y):
    q = m[y - R:y + R + 1, x - R:x + R + 1]
    return 1.4826 * float(np.median(np.abs(np.diff(q, axis=1)))) / np.sqrt(2) / noise


def row_light(stamp):
    return float((stamp - np.median(stamp[ring]))[disc].sum())


psf = None
if a.psf:
    from scipy.ndimage import shift as nd_shift
    stack = []
    peak_cap = 0.5 * float(m.max())
    for i, (fx, fy, mag) in enumerate(cat):
        x, y = int(round(fx)), int(round(fy))
        if not (16 <= x < bw * B - 16 and 16 <= y < bh * B - 16) or lvl[y // B, x // B] >= DARK:
            continue
        if any(j != i and cat[j, 2] < mag + 4.0 for j in tree.query_ball_point((fx, fy), 12.0)):
            continue
        q = m[y - R:y + R + 1, x - R:x + R + 1]
        s = q - np.median(q[far])
        light = row_light(s) / noise
        if not (150 <= light < 1500) or q.max() > peak_cap:
            continue
        core = np.clip(s, 0, None) * (rr <= 4)
        cy, cx = float((core * yy).sum() / core.sum()), float((core * xx).sum() / core.sum())
        s = nd_shift(s, (-cy, -cx), order=3, mode="nearest")
        stack.append(s / row_light(s))
    psf = np.median(np.array(stack), axis=0) * taper
    psf /= row_light(psf)
    half = psf[R, R] / 2
    print(f"the master's mean star: {len(stack)} stars stacked; width at half its peak about "
          f"{2 * np.sqrt((psf >= half).sum() / np.pi):.2f} px; light inside 2 px over all of it {psf[disc].sum() / psf.sum():.2f}")

donors = []
for i, (fx, fy, mag) in enumerate(cat):
    x, y = int(round(fx)), int(round(fy))
    if not (16 <= x < bw * B - 16 and 16 <= y < bh * B - 16) or lvl[y // B, x // B] >= DARK:
        continue
    # the field is crowded (a catalogued star every 8 px): a neighbour counts when it is within 2.5 mag of the donor
    if any(j != i and cat[j, 2] < mag + 2.5 for j in tree.query_ball_point((fx, fy), 12.0)):
        continue
    q = m[y - R:y + R + 1, x - R:x + R + 1]
    stamp = (q - np.median(q[far])) * taper
    light = float((stamp - np.median(stamp[ring]))[disc].sum()) / noise
    if LO <= light < HI:
        donors.append((x, y, mag, light, stamp))
print(f"sky noise {noise:.4g}; {len(donors)} donors of {LO:g} to {HI:g} sky sigma on dark sky; "
      f"{int((lvl >= BRIGHT).sum())} bright blocks, {int((lvl < DARK).sum())} dark blocks")
logl = np.log([d[3] for d in donors])
os.makedirs(a.out, exist_ok=True)

for seed in (int(s) for s in a.seeds.split(",")):
    rng = np.random.default_rng(seed)
    planted = m.copy()
    spots = []

    def free(x, y):
        if not (16 <= x < bw * B - 16 and 16 <= y < bh * B - 16):
            return False
        if any(cat[j, 2] < 17.5 for j in tree.query_ball_point((x, y), 8.0)):
            return False
        return all((x - sx) ** 2 + (y - sy) ** 2 >= 14 ** 2 for sx, sy in spots)

    def place(blocks, n):
        got = []
        for by, bx in blocks:
            k = 0
            for _ in range(200):
                if k == n:
                    break
                x, y = int(bx * B + rng.integers(0, B)), int(by * B + rng.integers(0, B))
                if free(x, y):
                    spots.append((x, y))
                    got.append((x, y))
                    k += 1
        return got

    bright_blocks = [tuple(v) for v in np.argwhere(lvl >= BRIGHT)]
    bright = place(bright_blocks, a.per_block)
    dark_blocks = [tuple(v) for v in np.argwhere(lvl < DARK)]
    order = rng.permutation(len(dark_blocks))
    dark = place([dark_blocks[j] for j in order[:len(bright)]], 1)
    n = min(len(bright), len(dark))
    # donors drawn evenly in log light, so every band of light is filled
    want = rng.uniform(logl.min(), logl.max(), n)
    rows = []
    used = set()
    if a.psf:
        want = rng.uniform(np.log(LO), np.log(HI), n)
    for k in range(n):
        if a.psf:
            sy, sx = rng.uniform(-0.5, 0.5, 2)
            stamp = nd_shift(psf, (sy, sx), order=3, mode="constant")
            light = float(np.exp(want[k]))
            stamp = stamp * (light * noise / row_light(stamp))
            dx, dy, mag = -1, -1, 0.0
        else:
            j = int(np.argmin(np.abs(logl - want[k]) + np.where(np.isin(np.arange(len(donors)), list(used)), 1e9, 0.0)))
            used.add(j)
            dx, dy, mag, light, stamp = donors[j]
        for kind, (x, y) in (("bright", bright[k]), ("dark", dark[k])):
            ln = local_noise(x, y)
            planted[y - R:y + R + 1, x - R:x + R + 1] += stamp
            rows.append((kind, x, y, dx, dy, mag, light, float(lvl[y // B, x // B]), ln))
    fits.writeto(os.path.join(a.out, f"planted-{seed}.fits"), planted.astype(np.float32), hdr, overwrite=True)
    with open(os.path.join(a.out, f"plants-{seed}.tsv"), "w", encoding="utf-8", newline="\n") as f:
        f.write("kind\tx\ty\tdonor_x\tdonor_y\tmag\tlight\tlevel\tlocal_noise\n")
        for r in rows:
            f.write(f"{r[0]}\t{r[1]}\t{r[2]}\t{r[3]}\t{r[4]}\t{r[5]:.2f}\t{r[6]:.2f}\t{r[7]:.1f}\t{r[8]:.2f}\n")
    print(f"seed {seed}: {n} donors planted twice ({len(bright)} bright spots, {len(dark)} dark spots found)")
