"""R14 (docs/plans/star-remover-training.md, "R14: the teacher's galaxies masked, and losses that see digs and large
structure"): a few hundred CPU steps of R9c seed 0 with and without the two new terms, on the same batches, to show the
terms train and what they cost the pixel term. Not a round: no schedule, no teacher, no held-out selection.

Both arms start from R9c seed 0 and draw the same batches (seeded) of its own synthetic cache (r2-synth32n). Half the
training tiles carry a hand-made galaxy (r14_terms_probe.galaxy, a random place, peak 0.1 to 0.4 and size) in input and
truth alike, as R13's kept cores do. The control's loss is R9c's pixel L2 plus its band term (3 x the 2-4 and 4-8 px
bands); the arm adds --undershoot-weight's and --coarse-loss's terms at the weights given. Read before and after on 16
held-out draws and on one held-out galaxy tile: the pixel term, the two terms, and the galaxy's light the output takes.

    python -I r14_terms_train_probe.py [--steps 200] [--undershoot 3e-5] [--coarse 3] [--batch 4]   (CPU only)
"""
import argparse
import json
import math
import os
import sys
import time

os.environ["CUDA_VISIBLE_DEVICES"] = "-1"

import numpy as np  # noqa: E402

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))  # -I leaves the script's own folder out
import n2n_smoke as S  # noqa: E402
from r14_terms_probe import CACHE, MODEL, TILE, galaxy  # noqa: E402


def main():
    import torch
    ap = argparse.ArgumentParser()
    ap.add_argument("--steps", type=int, default=200)
    ap.add_argument("--undershoot", type=float, default=3e-5)
    ap.add_argument("--coarse", type=float, default=3.0)
    ap.add_argument("--batch", type=int, default=4)
    ap.add_argument("--threads", type=int, default=4)
    a = ap.parse_args()
    torch.set_num_threads(a.threads)
    dev = torch.device("cpu")
    meta = json.load(open(os.path.join(CACHE, "meta.json"), encoding="utf-8"))
    slots, ch = int(meta.get("slots", S.SLOTS_SUBS_ONLY)), int(meta.get("channels", 3))
    tiles = np.memmap(os.path.join(CACHE, "tiles.f16"), dtype=np.float16, mode="r", shape=(meta["cells"], slots, ch, TILE, TILE))
    sigma, _ = S.open_sigma(CACHE, meta)
    n_train, draws = int(meta["train_cells"]), int(meta.get("draws", 4))

    def batch(rng, n, with_galaxy):
        idx = rng.integers(0, n_train, size=n)
        d = rng.integers(1, draws + 1, size=n)
        x = np.stack([np.asarray(tiles[i, k], np.float32) for i, k in zip(idx, d)])
        y = np.stack([np.asarray(tiles[i, 0], np.float32) for i in idx])
        p = np.stack([np.asarray(sigma[i, k], np.float32) for i, k in zip(idx, d)])
        if with_galaxy:
            for j in range(n):
                if rng.random() < 0.5:
                    g = galaxy(rng.uniform(64, 192), rng.uniform(64, 192), rng.uniform(0.1, 0.4),
                               fwhm_minor=rng.uniform(4, 10), fwhm_major=rng.uniform(6, 14), angle=rng.uniform(0, math.pi))
                    x[j] += g
                    y[j] += g
        return x, y, p

    held = batch(np.random.default_rng(99), 16, False)
    gx, gy, gp = batch(np.random.default_rng(98), 1, False)
    gal = galaxy(128, 128, 0.35)
    gx, gy = gx + gal, gy + gal
    k2, k4, k8 = (S._gauss_kernel(s, dev) for s in (2.0, 4.0, 8.0))
    b = S.BORDER

    def read(model, x, y, p):
        with torch.no_grad():
            xt, yt, pt = (torch.from_numpy(v) for v in (x, y, p))
            pred = model(S.with_plane(xt, pt))
            pix = float(((pred - yt)[:, :, b:-b, b:-b] ** 2).mean())
            u, _ = S.undershoot_term(pred, xt, yt, pt, 5.0, 12, 1.5)
            c = S.coarse_term(pred, yt, [32, 64, 128])
            return pix, float(u), float(c), pred.numpy()

    def galaxy_taken(pred):
        taken = (gy - pred)[0].mean(0)
        yy, xx = np.mgrid[0:TILE, 0:TILE]
        rr = np.hypot(xx - 128, yy - 128)
        return [float(taken[(rr >= lo) & (rr < hi)].sum() / gal[(rr >= lo) & (rr < hi)].sum()) for lo, hi in ((0, 6), (6, 12), (12, 25), (25, 50))]

    results = {}
    for arm, (wu, wc) in (("control", (0.0, 0.0)), ("terms", (a.undershoot, a.coarse))):
        model, _ = S.load_plain_model(CACHE, MODEL, dev)
        model.train()
        opt = torch.optim.Adam(model.parameters(), lr=5e-5)
        before = read(model.eval(), *held), read(model, gx, gy, gp)
        model.train()
        rng = np.random.default_rng(1)
        t0 = time.perf_counter()
        for step in range(1, a.steps + 1):
            x, y, p = batch(rng, a.batch, True)
            xt, yt, pt = (torch.from_numpy(v) for v in (x, y, p))
            pred = model(S.with_plane(xt, pt))
            pc, yc = pred[:, :, b:-b, b:-b], yt[:, :, b:-b, b:-b]
            loss = ((pc - yc) ** 2).mean()
            band = 0.0
            for k1, kk in ((k2, k4), (k4, k8)):
                band = band + (((S._blur(pc, k1) - S._blur(pc, kk)) - (S._blur(yc, k1) - S._blur(yc, kk))) ** 2).mean()
            loss = loss + 3.0 * band / 2
            if wu:
                u, _ = S.undershoot_term(pred, xt, yt, pt, 5.0, 12, 1.5)
                loss = loss + wu * u
            if wc:
                loss = loss + wc * S.coarse_term(pred, yt, [32, 64, 128])
            opt.zero_grad()
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 8.0)
            opt.step()
            if step % 50 == 0:
                print(f"  {arm} step {step}/{a.steps}  loss {float(loss.detach()):.4e}  {(time.perf_counter() - t0) / step:.2f} s/step", flush=True)
        model.eval()
        after = read(model, *held), read(model, gx, gy, gp)
        results[arm] = (before, after)
        print(f"{arm} (undershoot {wu:g}, coarse {wc:g}):")
        for when, (h, g) in (("before", before), ("after", after)):
            print(f"  {when:6s} held-out pixel {h[0]:.4e} undershoot {h[1]:.4e} coarse {h[2]:.4e} | galaxy tile pixel {g[0]:.4e} "
                  f"undershoot {g[1]:.3e} coarse {g[2]:.3e}; taken " + ", ".join(f"{100 * s:.0f} %" for s in galaxy_taken(g[3]))
                  + " at 0-6 / 6-12 / 12-25 / 25-50 px", flush=True)


if __name__ == "__main__":
    main()
