"""The dig a removed bright star leaves, read over every bright star of the four held-out masters (Sculptor, NGC 1365's
field, the Helix, the LMC) on each arm's as-trained heldout plate (1 view, no dig fill, no core protection). The owner
flagged one on NGC 253 (2026-12-15: "there's a black dot in R22 (both seeds) where the bright star was, R9 could do that
one"; and "SXT afaik doesn't have this step, so the model knows how to avoid these": the model should not dig, rather than
lean on the dig fill), so a next round's dig line rests on many stars, read as trained.
Stars (found in the INPUT, the same for every arm):
  bright   a 3x3 peak at least 300 sky-noise above its ring;
  isolated the brightest point within 41 px;
  ground   the input's 22-40 px ring: "smooth" when its four quadrant medians lie within 4 sky-noise, "gradient" up to 60;
           no source in the ring over 300 sky-noise (fainter ones are clipped by the plane fit);
  inside   150 px or more from the frame's edge.
  (sky-noise: the MAD x 1.4826 of the input, half-sampled, minus its 5 px median.)
  colour   log10 of the star's blue over red light above its ring, in the input.
Per arm and star, per channel and grey: the disc (r <= 8 px) against the plane fitted to the 22-40 px ring of the SAME plate
(least squares, refitted twice without 3-sigma outliers), over the ring's residual sigma; a dig is negative. Summaries per
ground class, and on smooth ground per colour third; every row goes to dig-rows.json.
    python -I dig_read.py [label=sculptor:path,ngc1365:path,helix:path,lmc:path ...]   (extra arms)
"""
import json, os, sys
import numpy as np
from astropy.io import fits
from scipy.ndimage import uniform_filter, maximum_filter, median_filter

NEW = "D:/temp/tianwen-scratch/newmasters-plates"
MASTERS = {
    "sculptor": "D:/temp/tianwen-scratch/sculptor-2026-10-17-dark/master_SculptorGalaxy_light_120s_-5C_OptolongL-QuadEnhance_g120_drizzle_autocrop.fits",
    "ngc1365": "D:/temp/tianwen-scratch/stack-ngc1365-1017/master_GreatBarredSpiralGalaxy_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits",
    "helix": "D:/temp/tianwen-scratch/stack-helix-lmc-0910-0912/master_HelixNebula_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits",
    "lmc": "D:/temp/tianwen-scratch/stack-helix-lmc-0910-0912/master_LMC_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits"}
OLDDIR = {"sculptor": "D:/temp/tianwen-scratch/sculptor-plates", "ngc1365": f"{NEW}/ngc1365", "helix": f"{NEW}/helix", "lmc": f"{NEW}/lmc"}
ARMS = [("StarXTerminator", lambda t: f"{OLDDIR[t]}/sxt.fits"),
        ("R9c s0", lambda t: f"{OLDDIR[t]}/r9c_w3f5_s0.fits"), ("R9c s1", lambda t: f"{OLDDIR[t]}/r9c_w3f5_s1.fits"),
        ("R14 s0", lambda t: f"{OLDDIR[t]}/r14_s0.fits"), ("R14 s1", lambda t: f"{OLDDIR[t]}/r14_s1.fits"),
        ("R17 spikes s0", lambda t: f"C:/temp/tianwen-scratch/r17-heldout/{t}/r17t_spk_s0.fits"),
        ("R17 spikes s1", lambda t: f"C:/temp/tianwen-scratch/r17-heldout/{t}/r17t_spk_s1.fits"),
        ("R21 half s0", lambda t: f"E:/tianwen-scratch/r21-heldout/{t}/r21h_s0.fits"),
        ("R21 half s1", lambda t: f"E:/tianwen-scratch/r21-heldout/{t}/r21h_s1.fits"),
        ("R22 half s0", lambda t: f"E:/tianwen-scratch/r22-heldout/{t}/r22h_s0.fits"),
        ("R22 half s1", lambda t: f"E:/tianwen-scratch/r22-heldout/{t}/r22h_s1.fits"),
        ("R22 half s2", lambda t: f"E:/tianwen-scratch/r22-heldout/{t}/r22h_s2.fits"),
        ("R22 half s3", lambda t: f"E:/tianwen-scratch/r22-heldout/{t}/r22h_s3.fits")]
for a in sys.argv[1:]:
    label, spec = a.split("=", 1)
    m = dict(kv.split(":", 1) for kv in spec.split(","))
    ARMS.append((label, lambda t, m=m: m.get(t, "")))
R_DISC, R_IN, R_OUT = 8, 22, 40
yy, xx = np.mgrid[-R_OUT:R_OUT + 1, -R_OUT:R_OUT + 1]
rr = np.hypot(yy, xx)
DISC, RING = rr <= R_DISC, (rr >= R_IN) & (rr <= R_OUT)
QUADS = [RING & (yy < 0) & (xx < 0), RING & (yy < 0) & (xx >= 0), RING & (yy >= 0) & (xx < 0), RING & (yy >= 0) & (xx >= 0)]
A = np.stack([np.ones(RING.sum()), xx[RING], yy[RING]], 1)
AD = np.stack([np.ones(DISC.sum()), xx[DISC], yy[DISC]], 1)


def load(p):
    d = np.nan_to_num(np.asarray(fits.getdata(p), np.float32))
    return d[:3] if d.ndim == 3 else np.repeat(d[None], 3, 0)


def stars(inp):
    lum = inp.mean(0)
    small = lum[::2, ::2]
    noise = 1.4826 * np.median(np.abs(small - median_filter(small, 5)))
    pk = uniform_filter(lum, 3)
    peaks = (pk == maximum_filter(pk, 2 * R_OUT + 1))
    h, w = lum.shape
    ys, xs = np.nonzero(peaks)
    keep = []
    for y, x in zip(ys, xs):
        if y < 150 or x < 150 or y >= h - 150 or x >= w - 150:
            continue
        win = lum[y - R_OUT:y + R_OUT + 1, x - R_OUT:x + R_OUT + 1]
        g = np.median(win[RING])
        if pk[y, x] - g < 300 * noise:
            continue
        q = [np.median(win[m]) for m in QUADS]
        spread = (max(q) - min(q)) / noise
        if spread > 60 or (win[RING] - g).max() > 300 * noise:
            continue
        cw = inp[:, y - R_OUT:y + R_OUT + 1, x - R_OUT:x + R_OUT + 1]
        fl = [(c[DISC] - np.median(c[RING])).clip(0).sum() for c in cw]
        colour = float(np.log10(max(fl[2], 1e-9) / max(fl[0], 1e-9)))
        keep.append((int(y), int(x), float((pk[y, x] - g) / noise), "smooth" if spread <= 4 else "gradient", colour))
    return keep, noise


def dig(plate, y, x):
    win = plate[:, y - R_OUT:y + R_OUT + 1, x - R_OUT:x + R_OUT + 1]
    out = []
    for c in list(win) + [win.mean(0)]:
        v = c[RING]; ok = np.ones(v.size, bool)
        for _ in range(2):
            coef, *_ = np.linalg.lstsq(A[ok], v[ok], rcond=None)
            res = v - A @ coef; s = 1.4826 * np.median(np.abs(res[ok])); ok = np.abs(res) < 3 * s
        out.append(float((c[DISC] - AD @ coef).mean() / s) if s > 0 else float("nan"))
    return out   # R, G, B, grey


def main():
    rows = {label: [] for label, _ in ARMS}
    for t, src in MASTERS.items():
        inp = load(src)
        found, noise = stars(inp)
        print(f"{t}: {sum(1 for f in found if f[3] == 'smooth')} smooth, {sum(1 for f in found if f[3] == 'gradient')} on a gradient "
              f"(sky noise {noise:.2e})", flush=True)
        for label, where in ARMS:
            p = where(t)
            if not p or not os.path.exists(p):
                continue
            pl = load(p)
            for y, x, snr, cls, colour in found:
                rows[label].append((t, cls, x, y, snr, dig(pl, y, x), colour))
    for cls in ("smooth", "gradient"):
        print(f"\n# {cls} ground: per arm, the grey disc against the ring's plane, in the ring's sigma (a dig is negative)")
        print(f"{'arm':16} {'stars':>5} {'median':>7} {'10th pct':>9} {'dug < -0.25':>12} {'dug < -0.5':>11}")
        for label, _ in ARMS:
            r = [row for row in rows[label] if row[1] == cls]
            if not r:
                continue
            g = np.array([row[5][3] for row in r])
            print(f"{label:16} {len(r):5d} {np.median(g):+7.2f} {np.percentile(g, 10):+9.2f} {100 * np.mean(g < -0.25):11.0f}% "
                  f"{100 * np.mean(g < -0.5):10.0f}%")
    allc = np.array([row[6] for row in rows[ARMS[0][0]] if row[1] == "smooth"])
    t1, t2 = np.percentile(allc, [33.3, 66.7])
    print(f"\n# smooth ground by the star's colour (log10 B/R of its light; thirds at {t1:+.2f} and {t2:+.2f}): per arm, the median "
          "R / G / B / grey of the disc against the ring's plane, in the ring's sigma")
    for name, lo, hi in (("bluest third", t2, 9), ("middle third", t1, t2), ("reddest third", -9, t1)):
        print(f"\n## {name}")
        for label, _ in ARMS:
            r = [row for row in rows[label] if row[1] == "smooth" and lo <= row[6] < hi]
            if not r:
                continue
            d = np.array([row[5] for row in r])
            print(f"{label:16} {len(r):4d} " + " / ".join(f"{v:+.2f}" for v in np.median(d, 0))
                  + f"   grey dug < -0.25: {100 * np.mean(d[:, 3] < -0.25):.0f}%")
    json.dump({k: [list(r) for r in v] for k, v in rows.items()},
              open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "dig-rows.json"), "w"))
    print("dig_read.py done")


if __name__ == "__main__":
    main()
