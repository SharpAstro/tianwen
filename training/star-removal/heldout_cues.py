"""Which cue costs a net on a frame whose three channels are one: the lost colour, the noise being the same in all
three channels, or the frame's higher signal to noise? A test on the trainer's own forward pass, on stored tiles and
their stored planes, so the product's stretch (which is set by a frame's darkest pixel and so differs between a frame
and any altered copy of it) plays no part. No training.

docs/plans/star-remover-training.md quotes it in "Corrections: a fault in the review's altered test frames" and in "The
Lagoon's guard across eighteen models", and R6's registration reads its G row on the held-out cells' bright ground (the
first column, "taken, bright 0.45+") from each seed's weights before any plate is scored. The trainer directory is the
frozen copy the weights were trained from: the script imports its n2n_smoke.py and uses the model and the cache readers
of it, nothing else.

Per tile (the draw x, its truth y, its stored plane p; sigma = p / PLANE_SCALE is the noise of the channels' mean):
  C    the tile as it is, plane p
  Gi   the channels' mean in all three channels, plus noise of variance 2 sigma^2 drawn for EACH channel: no colour,
       the per-channel noise a colour tile has, mostly independent between channels (correlation 1/3); plane p
  Gc   the same with ONE noise field in all three channels: no colour, the same per-channel noise, identical; plane p
  G    the channels' mean in all three channels and nothing added: identical noise a root of three lower; plane p / root 3
       (what the trainer's --grey-share shows)
C to Gi is the colour; Gi to Gc the noise's sameness; Gc to G the signal to noise. Measured on the luminance against
the truth's, in units of sigma, by where a pixel lies:
  taken   mean of truth less output on bright ground (the truth's level, a 4 px low-pass, at 0.45 or over, and from
          0.3 to 0.45): light taken from nebula or a core; the added noise averages out of a mean
  left    mean of output less truth on the drawn stars' pixels, on dark ground and on bright: star light left
Cells: the cache's held-out cells, and (--cores) the training cells that hold a block of 8 px at 0.5 or over.

    python -I heldout_cues.py <trainer dir> <cache> <label>=<checkpoint.pt> [...] [--cores] [--seed 0]
"""
import argparse
import json
import os
import sys

import numpy as np


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("trainer"); ap.add_argument("cache"); ap.add_argument("models", nargs="+")
    ap.add_argument("--cores", action="store_true"); ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--device", default="cuda"); ap.add_argument("--out", default=None)
    a = ap.parse_args()
    sys.path.insert(0, a.trainer)
    import torch
    import torch.nn as nn
    import n2n_smoke as S

    dev = torch.device(a.device if (a.device == "cpu" or torch.cuda.is_available()) else "cpu")
    mm, meta = S.open_cache(a.cache)
    sigma, _ = S.open_sigma(a.cache, meta)
    draws, n_train = meta["draws"], meta["train_cells"]
    B = S.BORDER
    g1, g4 = S._gauss_kernel(1.0, dev), S._gauss_kernel(4.0, dev)
    if a.cores:
        cells = []
        for i in range(n_train):
            lum = np.asarray(mm[i, 0], dtype=np.float32).mean(axis=0)[B:-B, B:-B]
            n = lum.shape[0] // 8
            blocks = np.median(lum[:n * 8, :n * 8].reshape(n, 8, n, 8).transpose(0, 2, 1, 3).reshape(n, n, -1), axis=2)
            if (blocks >= 0.5).any():
                cells.append(i)
        cells = np.array(cells)
        what = f"{len(cells)} TRAINING cells that hold a block at 0.5 or over (seen in colour)"
    else:
        vall = np.arange(n_train, meta["cells"])
        cells = vall[np.linspace(0, len(vall) - 1, min(240, len(vall))).round().astype(int)]
        what = f"{len(cells)} held-out cells"
    print(f"{a.cache}: {what}; one draw each; noise seed {a.seed}")
    conds = ("C", "Gi", "Gc", "G")
    classes = ("bright 0.45+", "bright 0.3-0.45", "stars on dark", "stars on bright")
    lines = []
    for spec in a.models:
        label, path = spec.split("=", 1)
        ck = torch.load(path, map_location="cpu", weights_only=False)
        S.use_channels(ck.get("channels", 3))
        model = S.build_model(ck["base"], ck.get("upsample", False), int(ck.get("cond", 0)), ck.get("levels", 2),
                              ck.get("max_ch", 0)).to(dev)
        model.load_state_dict(ck["model"]); model.eval()
        gen = torch.Generator(device="cpu").manual_seed(a.seed)
        acc = {c: np.zeros((len(classes), 3)) for c in conds}   # sum of signed value in sigma, sum of squares, pixels
        with torch.no_grad():
            for j0 in range(0, len(cells), 4):
                vi = cells[j0:j0 + 4]
                slots = 1 + (np.arange(j0, j0 + len(vi))) % draws
                y = torch.from_numpy(np.ascontiguousarray(mm[vi, 0])).to(dev).float()
                x = torch.from_numpy(np.ascontiguousarray(mm[vi, slots])).to(dev).float()
                p = torch.from_numpy(np.ascontiguousarray(sigma[vi, slots], dtype=np.float32)).to(dev)
                sg = (p / S.PLANE_SCALE).clamp_min(1e-6)                      # [b, H, W], the mean's noise
                yl, xl = y.mean(dim=1), x.mean(dim=1)
                g3 = xl.unsqueeze(1).expand_as(x)
                ni = (torch.randn(x.shape, generator=gen) * np.sqrt(2.0)).to(dev) * sg.unsqueeze(1)
                nc = (torch.randn(xl.shape, generator=gen) * np.sqrt(2.0)).to(dev) * sg
                inputs = {"C": (x, p), "Gi": (g3 + ni, p), "Gc": (g3 + nc.unsqueeze(1), p), "G": (g3, p / np.sqrt(3.0))}
                level = S._blur(yl.unsqueeze(1), g4)[:, 0]
                add = (xl - yl).unsqueeze(1)
                star = (S._blur(add, g1)[:, 0] > 3 * 0.28 * sg).float().unsqueeze(1)
                star = nn.functional.max_pool2d(star, 5, stride=1, padding=2)[:, 0] > 0
                inner = torch.zeros_like(star); inner[:, B:-B, B:-B] = True
                masks = (inner & ~star & (level >= 0.45), inner & ~star & (level >= 0.3) & (level < 0.45),
                         inner & star & (level < 0.3), inner & star & (level >= 0.3))
                for c in conds:
                    xi, pi = inputs[c]
                    pl = model(S.with_plane(xi, pi)).mean(dim=1)
                    taken = (yl - pl) / sg          # light taken, in sigma
                    for k, m in enumerate(masks):
                        if bool(m.any()):
                            v = taken[m] if k < 2 else -taken[m]     # stars: light LEFT is output less truth
                            acc[c][k] += [float(v.sum().item()), float((v ** 2).sum().item()), float(m.sum().item())]
        print(f"{label} ({sum(q.numel() for q in model.parameters()) / 1e6:.2f} M):")
        print("    " + "".join(f"{n:>22s}" for n in ("taken, " + classes[0], "taken, " + classes[1], "left, " + classes[2], "left, " + classes[3])))
        for c in conds:
            row = acc[c]
            print(f"  {c:3s}" + "".join(f"{(row[k, 0] / row[k, 2] if row[k, 2] else float('nan')):22.3f}" for k in range(len(classes))))
            lines.append("\t".join([label, c] + [f"{(row[k, 0] / row[k, 2] if row[k, 2] else float('nan')):.4f}" for k in range(len(classes))]))
        print("  pixels " + "".join(f"{int(acc['C'][k, 2]):22d}" for k in range(len(classes))))
        del model
        if dev.type == "cuda":
            torch.cuda.empty_cache()
    if a.out:
        with open(a.out, "w", encoding="utf-8", newline="\n") as f:
            f.write("\n".join(lines) + "\n")


if __name__ == "__main__":
    main()
