"""R14 (docs/plans/star-remover-training.md, "R14: the teacher's galaxies masked, and losses that see digs and large
structure"): what the trainer's two new terms read on a converged model, before any weight is chosen. CPU only.

R9c seed 0 (the model that ships) is run on training draws of its own synthetic cache (r2-synth32n) and on one hand-made
galaxy tile, and for each tile the pixel term (the plain L2 over the inner tile, the trainer's), --undershoot-weight's term
(undershoot_term at the defaults: 5 sigma, 12 px, 1.5 px) and --coarse-loss's (coarse_term over 32, 64 and 128 px blocks)
are printed: their spread over the draws, the tile R9c digs worst, and the galaxy.

The galaxy tile: a draw's truth with a galaxy added to input and truth alike (KeptCores' shape: a Gaussian core of 6 by
9 px FWHM over a Moffat bulge of 0.55 of the peak, 1.5 core widths in scale, index 0.75, tapered at 8 to 16 scales), so the
truth keeps it exactly; its peak is 0.35 in the tile's stretched units, a bright nucleus on a mid-grey sky.

    python -I r14_terms_probe.py [--cells 48] [--seed 1]      (it hides every GPU from itself)
"""
import argparse
import json
import math
import os
import sys

# CPU only, whatever the shell passed: no GPU is touched while another run holds it.
os.environ["CUDA_VISIBLE_DEVICES"] = "-1"

import numpy as np  # noqa: E402

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
import n2n_smoke as S  # noqa: E402

from machine_paths import machine_path
CACHE = machine_path("scratch") + "/r2-synth32n"
MODEL = machine_path("experiments") + "/r9c/r9c_w3f5_s0.pt"
TILE = 256


def galaxy(cy, cx, peak, fwhm_minor=6.0, fwhm_major=9.0, angle=0.6, share=0.55, scale=1.5, beta=0.75):
    yy, xx = np.mgrid[0:TILE, 0:TILE].astype(np.float64)
    c, s = math.cos(angle), math.sin(angle)
    u = ((xx - cx) * c + (yy - cy) * s) / fwhm_major
    v = (-(xx - cx) * s + (yy - cy) * c) / fwhm_minor
    r2 = u * u + v * v
    b2 = r2 / (scale * scale)
    g = np.exp(-4.0 * math.log(2.0) * r2)
    bulge = (1.0 + b2) ** (-beta)
    bb = np.sqrt(b2)
    taper = np.where(bb <= 8, 1.0, np.where(bb >= 16, 0.0, np.cos(0.5 * math.pi * (bb - 8) / 8) ** 2))
    return (peak * taper * ((1 - share) * g + share * bulge)).astype(np.float32)


def terms(torch, pred, x, y, plane):
    b = S.BORDER
    p = torch.from_numpy(pred).float()
    xt = torch.from_numpy(x).float()
    yt = torch.from_numpy(y).float()
    pl = torch.from_numpy(plane).float()
    pixel = float(((p - yt)[:, :, b:-b, b:-b] ** 2).mean())
    under, share = S.undershoot_term(p, xt, yt, pl, 5.0, 12, 1.5)
    coarse = S.coarse_term(p, yt, [32, 64, 128])
    return pixel, float(under), share, float(coarse)


def main():
    import torch
    ap = argparse.ArgumentParser()
    ap.add_argument("--cells", type=int, default=48)
    ap.add_argument("--seed", type=int, default=1)
    a = ap.parse_args()
    if torch.cuda.is_available():
        raise SystemExit("set CUDA_VISIBLE_DEVICES empty: this probe runs on the CPU only")
    torch.set_num_threads(max(1, (os.cpu_count() or 4) // 4))
    meta = json.load(open(os.path.join(CACHE, "meta.json"), encoding="utf-8"))
    slots, ch = int(meta.get("slots", S.SLOTS_SUBS_ONLY)), int(meta.get("channels", 3))
    tiles = np.memmap(os.path.join(CACHE, "tiles.f16"), dtype=np.float16, mode="r", shape=(meta["cells"], slots, ch, TILE, TILE))
    sigma, has = S.open_sigma(CACHE, meta)
    rng = np.random.default_rng(a.seed)
    picks = rng.choice(int(meta["train_cells"]), size=a.cells, replace=False)
    draws = rng.integers(1, int(meta.get("draws", 4)) + 1, size=a.cells)
    x = np.stack([np.asarray(tiles[i, d], np.float32) for i, d in zip(picks, draws)])
    y = np.stack([np.asarray(tiles[i, 0], np.float32) for i in picks])
    plane = np.stack([np.asarray(sigma[i, d], np.float32) for i, d in zip(picks, draws)])
    pred = S.denoise(CACHE, MODEL, x, torch.device("cpu"), batch=4, planes=plane)

    rows = [terms(torch, pred[k:k + 1], x[k:k + 1], y[k:k + 1], plane[k:k + 1]) for k in range(a.cells)]
    pix = np.array([r[0] for r in rows]); und = np.array([r[1] for r in rows]); coa = np.array([r[3] for r in rows])
    print(f"R9c s0 on {a.cells} training draws of {os.path.basename(CACHE)} (seed {a.seed}):")
    for name, v in (("pixel", pix), ("undershoot", und), ("coarse", coa)):
        print(f"  {name:10s} median {np.median(v):.3e}  mean {v.mean():.3e}  90th {np.percentile(v, 90):.3e}  max {v.max():.3e}")
    k = int(np.argmax(und))
    print(f"  the worst dig: cell {meta['keys'][picks[k]]} draw {draws[k]}: pixel {pix[k]:.3e}, undershoot {und[k]:.3e} "
          f"over {100 * rows[k][2]:.1f} % of the pixels, coarse {coa[k]:.3e}")
    batch = terms(torch, pred, x, y, plane)
    print(f"  as one batch of {a.cells}: pixel {batch[0]:.3e}, undershoot {batch[1]:.3e} over {100 * batch[2]:.1f} %, coarse {batch[3]:.3e}")

    # The galaxy tile: the draw with the least star light (the cleanest sky), a galaxy added to its input and truth.
    q = int(np.argmin(np.abs(x - y).mean(axis=(1, 2, 3))))
    gal = galaxy(128, 128, 0.35)
    xg = x[q:q + 1] + gal[None, None]
    yg = y[q:q + 1] + gal[None, None]
    pg = S.denoise(CACHE, MODEL, xg, torch.device("cpu"), batch=1, planes=plane[q:q + 1])
    g = terms(torch, pg, xg, yg, plane[q:q + 1])
    lum_in = (xg - yg + gal[None, None])[0].mean(0)
    taken = ((yg - pg)[0].mean(0))
    yy, xx = np.mgrid[0:TILE, 0:TILE]
    rr = np.hypot(xx - 128, yy - 128)
    rings = [(0, 6), (6, 12), (12, 25), (25, 50)]
    shares = [float(taken[(rr >= lo) & (rr < hi)].sum() / max(1e-9, gal[(rr >= lo) & (rr < hi)].sum())) for lo, hi in rings]
    print(f"  the galaxy tile (cell {meta['keys'][picks[q]]}): pixel {g[0]:.3e}, undershoot {g[1]:.3e} over {100 * g[2]:.1f} %, "
          f"coarse {g[3]:.3e}; R9c takes " + ", ".join(f"{100 * s:.0f} % at {lo}-{hi} px" for (lo, hi), s in zip(rings, shares))
          + " of the galaxy's light")


if __name__ == "__main__":
    main()
