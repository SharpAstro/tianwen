"""R16's "use" read (#2713, CATALOGUE-SPEC.md section 6): how far a catalogue model's starless plate moves when its
catalogue planes are blanked. Two plates of one master from one model, run with the frame's planes and with blank planes
(`image remove-stars`, its catalogue fed and fed blank), against the master's sky noise.

    python -I catalogue_use.py <master.fits> <plate with planes.fits> <plate with blank planes.fits> [--stars <csv>]

It prints the change in sky sigma over the whole frame (the median, the 99th and the 99.9th percentile, the largest, and
the share of pixels moved by a sigma or more), and with --stars (a csv with x, y and mag columns, the frame's catalogued
stars in 0-based pixels, as plant_stars.py's catalogue reads) the mean change within 10 px of the stars of V 11 or
brighter against the mean elsewhere. Its first line says whether the planes were used: a model whose plate moves by under
USED_SIGMA at the 99.9th percentile read nothing from them, and that is said before any other read of the arm. The stars
can cover under 0.1 % of a frame, so with --stars a mean change of USED_SIGMA near them also reads as used.

The sky noise is plant_stars.py's estimator (the median absolute step along every third row, over the root of two), on
the master's luminance (the mean of its planes).
"""
import argparse
import csv
import sys

import numpy as np
from astropy.io import fits

USED_SIGMA = 0.1     # the 99.9th percentile change, in sky sigma, under which the planes were not used
NEAR_PX = 10.0       # "near a catalogued star"
MAX_MAGNITUDE = 11.0  # the planes' catalogue cut (CataloguePlanes version 1)


def luminance(path):
    """A FITS image as [H, W] float64: its one plane, or the mean of its planes."""
    data = np.nan_to_num(np.asarray(fits.getdata(path)).astype(np.float64))
    return data if data.ndim == 2 else data.mean(axis=0)


def sky_noise(m):
    """plant_stars.py's estimator: the median absolute step along every third row, over the root of two."""
    return 1.4826 * float(np.median(np.abs(np.diff(m[::3], axis=1)))) / np.sqrt(2)


def read(master, with_planes, blank, stars=None):
    """The read as a dict: the change |with - blank| over the master's sky noise, whole-frame and, with `stars`
    [(x, y, mag)], near the catalogued stars of V 11 or brighter against elsewhere."""
    m, a, b = luminance(master), luminance(with_planes), luminance(blank)
    if not (m.shape == a.shape == b.shape):
        raise SystemExit(f"the master and the two plates differ in shape: {m.shape}, {a.shape}, {b.shape}")
    noise = sky_noise(m)
    if not noise > 0:
        raise SystemExit("the master's sky noise reads 0: not a frame to read against")
    d = np.abs(a - b) / noise
    out = {"noise": noise, "p50": float(np.percentile(d, 50)), "p99": float(np.percentile(d, 99)),
           "p999": float(np.percentile(d, 99.9)), "max": float(d.max()), "over_1": float((d >= 1.0).mean())}
    out["used"] = out["p999"] >= USED_SIGMA
    if stars is not None:
        near = np.zeros(d.shape, dtype=bool)
        yy, xx = np.mgrid[0:d.shape[0], 0:d.shape[1]]
        bright = [(x, y) for x, y, mag in stars if mag <= MAX_MAGNITUDE]
        for x, y in bright:
            x0, x1 = int(max(0, np.floor(x - NEAR_PX))), int(min(d.shape[1], np.ceil(x + NEAR_PX) + 1))
            y0, y1 = int(max(0, np.floor(y - NEAR_PX))), int(min(d.shape[0], np.ceil(y + NEAR_PX) + 1))
            near[y0:y1, x0:x1] |= np.hypot(xx[y0:y1, x0:x1] - x, yy[y0:y1, x0:x1] - y) <= NEAR_PX
        out["stars"] = len(bright)
        out["near_mean"] = float(d[near].mean()) if near.any() else float("nan")
        out["elsewhere_mean"] = float(d[~near].mean()) if (~near).any() else float("nan")
        # A model that reads its planes moves the plate at the catalogued stars, which can cover under 0.1 % of a frame
        # (60 stars of V 11 within 10 px: 0.08 % of 24 MP), so the 99.9th percentile alone reads near 0 for it. With the
        # stars given, a mean change near them of USED_SIGMA also counts as used.
        out["used_near"] = out["near_mean"] >= USED_SIGMA
        out["used"] = out["used"] or out["used_near"]
    return out


def read_stars(path):
    with open(path, encoding="utf-8") as fh:
        return [(float(r["x"]), float(r["y"]), float(r["mag"])) for r in csv.DictReader(fh)]


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    p.add_argument("master")
    p.add_argument("with_planes")
    p.add_argument("blank")
    p.add_argument("--stars", default=None, help="a csv with x, y and mag: the frame's catalogued stars")
    a = p.parse_args(argv)
    r = read(a.master, a.with_planes, a.blank, read_stars(a.stars) if a.stars else None)
    print(f"planes {'USED' if r['used'] else 'NOT USED'}: the plate moves {r['p999']:.3f} sky sigma at the 99.9th "
          f"percentile when its planes are blanked (used from {USED_SIGMA:g}"
          + ("; with --stars, also from that mean change near the catalogued stars)" if "stars" in r else ")"))
    print(f"change |with - blank| in sky sigma ({r['noise']:.4g}): median {r['p50']:.4f}, p99 {r['p99']:.3f}, "
          f"p99.9 {r['p999']:.3f}, max {r['max']:.2f}; {100 * r['over_1']:.3f} % of the pixels moved a sigma or more")
    if "stars" in r:
        print(f"near the {r['stars']} catalogued stars of V {MAX_MAGNITUDE:g} or brighter (within {NEAR_PX:g} px): mean "
              f"{r['near_mean']:.4f} sky sigma; elsewhere {r['elsewhere_mean']:.4f}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
