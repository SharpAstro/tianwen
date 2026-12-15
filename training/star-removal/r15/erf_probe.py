"""How far a star remover looks, over its tile AND its context (R15's reach probe, docs/plans/star-remover-training.md,
"R15: a wider view (2026-12-10)", step 4; #2702).

Investigator 4's probe (<rounds>/investigate/innate/erf_probe.py and its REPORT.md, 2026-12-09) read the
gradient of the centre pixel's correction over one 256 px tile. A --context net (n2n_smoke.build_model with `context`)
also reads the 1024 px window round the tile 4 times down, so this copy reads the gradient over both inputs together:
  1. the gradient of the centre pixel's correction (output less input, the channels' sum) with respect to every input
     pixel, the tile's at their own radius from the centre pixel and each context pixel at its FULL-RESOLUTION radius (its
     block's centre on the frame, 4 px a pixel; n2n_smoke.context_offsets), as a cumulative share of the absolute mass
     within radius r: r50, r90 and r99 of the whole, the same of the tile alone, and the context's share of the mass. A
     context pixel is the mean of its 16 frame pixels, so its gradient at its centre is the summed gradient those pixels
     carry through it. No pixel of a 256 px tile lies farther than 128 x sqrt 2 = 181 px from its centre, so a radius
     past that can only come from the context (the plan's pass line is a p90 over 200 px);
  2. what the tile's context decides: the tile beyond radius R replaced by its own sky (its 10th percentile per channel,
     the planes unchanged, a context net's context unchanged), and the correction in the central 6 px disc compared with
     the full tile's, R = 8 ... 128 (investigator 4's read, kept for comparison).
The tiles are investigator 4's: M31's nucleus, the brightest dark-sky star in the same frame, and Alcyone (Pleiades
2022-01-05). The stretch is the runner's in outline (black point at the 1e-5 quantile, each channel's median to 0.25 by an
MTF) and the planes a constant at the tile's pixel noise, so the numbers are a net's reach, not its exact output. The
context is cut from the stretched frame by the format's rule (n2n_smoke.context_cut).

Each checkpoint is read as it is. A plain net reads the tile only, so its numbers are investigator 4's read on its weights.
A plain net's weights are also read as a context net at step 0 (its branch drawn, the join at zero: the context's mass is
then zero, which checks the join), and with the join drawn at random and scaled so the branch adds as much as the
bottleneck holds (scale_join; not a trained net: a check that the probe reads the second input and places it past the
tile).

    python -I erf_probe.py --ckpt R14=<experiments>/r14/r14_s0.pt [--ckpt NAME=PATH ...] [--out DIR]
CPU only (CUDA hidden, 4 threads, below-normal priority).
"""
import argparse
import ctypes
import json
import os
import sys

os.environ["CUDA_VISIBLE_DEVICES"] = "-1"   # an empty string does not hide the card on this torch build
if os.name == "nt":
    ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x4000)  # below normal
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "denoise"))
import numpy as np  # noqa: E402
import torch  # noqa: E402
from astropy.io import fits  # noqa: E402

import n2n_smoke as S  # noqa: E402

torch.set_num_threads(4)
assert not torch.cuda.is_available(), "the probe must not see a GPU"
CH, TILE = 3, S.TILE
PX, DOWN = 1024, 4
from machine_paths import machine_path
M31 = machine_path("starnet") + "/Andromeda_Galaxy-RGB-session_1.fits"
PLE = machine_path("datasets") + "/2026-10-12-full/session-masters/iTelescope-T68_No-Filter_Pleiades_2022-01-05_ASCOM_M45_Color.fits"
QUANTILES = (0.5, 0.9, 0.99)


def load(path, context=None, join=None):
    """A checkpoint's net. `context` builds a plain checkpoint as a context net ((window, down)); `join` "random" then draws
    the join's weights instead of leaving them at zero."""
    ck = torch.load(path, map_location="cpu", weights_only=False)
    geometry = (ck["context_px"], ck["context_down"]) if ck.get("context") else context
    torch.manual_seed(0)
    m = S.build_model(ck["base"], ck.get("upsample", False), ck.get("cond", 0), ck.get("levels", 2), ck.get("max_ch", 0),
                      context=geometry)
    if geometry is not None and not ck.get("context"):
        missing, unexpected = m.load_state_dict(ck["model"], strict=False)
        assert not unexpected and all(k.startswith(S.CONTEXT_PREFIX) for k in missing)
        if join == "random":
            torch.manual_seed(1)
            torch.nn.init.kaiming_uniform_(m.ctx.proj.weight, a=5 ** 0.5)
    else:
        m.load_state_dict(ck["model"])
    m.eval()
    return m, {k: ck.get(k) for k in ("base", "upsample", "cond", "levels", "max_ch", "cond_map", "context", "context_px",
                                       "context_down")}


class Frame:
    """A frame's channels and the outline stretch's per-channel parameters, read once."""

    def __init__(self, path):
        with fits.open(path, memmap=True) as f:
            d = np.asarray(f[0].data, np.float32)
        self.data = d[:3] if d.ndim == 3 else np.repeat(d[None], 3, 0)
        self.params = []
        for c in range(3):
            v = self.data[c]
            fin = v[np.isfinite(v)]
            samp = fin[:: max(1, fin.size // 2_000_000)]
            bp = np.quantile(samp, 1e-5)
            top = np.quantile(samp, 0.999999)
            med = float(np.median(((samp - bp) / max(top - bp, 1e-12)).clip(0, 1)))
            m = med * (0.25 - 1) / (0.25 * (2 * med - 1) - med) if 0 < med < 1 else 0.5   # MTF midtone that maps med to 0.25
            self.params.append((bp, top, m))

    @property
    def shape(self):
        return self.data.shape[1:]

    def stretched(self, x0, y0, x1, y1):
        """The stretched pixels of rows y0..y1 and columns x0..x1, both within the frame."""
        out = []
        for c, (bp, top, m) in enumerate(self.params):
            t = np.nan_to_num((self.data[c, y0:y1, x0:x1] - bp) / max(top - bp, 1e-12)).clip(0, 1)
            out.append((m - 1) * t / ((2 * m - 1) * t - m))
        return np.stack(out).astype(np.float32)


def tile_at(frame, cx, cy):
    """The 256 px tile centred on (cx, cy) (its centre pixel is TILE // 2 in), its top-left, and its context by the format's
    rule: cut from the stretched frame over the window's rows and columns inside the frame, which start on the frame's 4 px
    grid, so the cut's blocks are the frame's and its clamping is the frame's edge."""
    x0, y0 = cx - TILE // 2, cy - TILE // 2
    t = frame.stretched(x0, y0, x0 + TILE, y0 + TILE)
    h, w = frame.shape
    by0, bx0 = (y0 + TILE // 2 - PX // 2) // DOWN, (x0 + TILE // 2 - PX // 2) // DOWN
    sy0, sx0 = max(0, DOWN * by0), max(0, DOWN * bx0)
    sy1, sx1 = min(h, DOWN * by0 + PX), min(w, DOWN * bx0 + PX)
    window = frame.stretched(sx0, sy0, sx1, sy1)
    ctx = S.context_cut(window, x0 - sx0, y0 - sy0, tile=TILE, px=PX, down=DOWN)
    return t, (x0, y0), ctx


@torch.no_grad()
def scale_join(model, t, ctx):
    """For the drawn join (a check, not a trained net): scale its weights so the branch adds as much as the bottleneck it
    joins holds on this tile (equal RMS). A branch drawn from the default initialisation shrinks through its dozen
    convolutions and would add almost nothing, which checks nothing; this one does, so the probe shows the context's mass."""
    p = plane_for(t)
    side = ctx.shape[-1]
    bottleneck = model.encode(torch.cat([torch.from_numpy(t)[None], torch.from_numpy(p)[None]], 1))[-1]
    added = model.ctx(torch.cat([torch.from_numpy(ctx)[None], torch.full((1, 1, side, side), float(p.flat[0]))], 1))
    gain = float(bottleneck.pow(2).mean().sqrt() / added.pow(2).mean().sqrt())
    model.ctx.proj.weight.mul_(gain)    # the bias is zero, so the addition scales by the same gain
    return gain


def plane_for(t):
    """A constant plane at the tile's pixel noise, from first differences (a smooth bulge or halo does not count as noise:
    the first try, the darkest half's MAD, read a bulge's slope as noise and put the plane 14x too high)."""
    lum = t.mean(0)
    dx = np.diff(lum, axis=1).ravel()
    sigma = 1.4826 * np.median(np.abs(dx - np.median(dx))) / np.sqrt(2)
    return np.full((1, TILE, TILE), S.PLANE_SCALE * sigma, np.float32)


def run(model, t, ctx, p):
    """The net's output on a tile (and a context net's on its context), the planes constant at `p`."""
    x = torch.from_numpy(t)[None]
    plane = torch.from_numpy(p)[None]
    if not model.has_context:
        return model(torch.cat([x, plane], 1))
    side = ctx.shape[-1]
    return model(x, plane, torch.from_numpy(ctx)[None], torch.full((1, 1, side, side), float(p.flat[0])))


def radii(g, r):
    """The radii holding QUANTILES of the mass g placed at radii r."""
    order = np.argsort(r, kind="stable")
    cum = np.cumsum(g[order]) / g.sum()
    rs = r[order]
    return {q: float(rs[min(np.searchsorted(cum, q), len(rs) - 1)]) for q in QUANTILES}


def erf(model, t, origin, ctx):
    """The gradient of the centre pixel's correction over the tile, and a context net's over its context, each pixel at its
    full-resolution radius; the radii of the whole mass, of the tile's alone, and the context's share."""
    c = TILE // 2
    x = torch.from_numpy(np.concatenate([t, plane_for(t)], 0))[None].requires_grad_(True)
    cx = None
    if model.has_context:
        side = ctx.shape[-1]
        p = float(x.detach()[0, CH, 0, 0])
        cx = torch.from_numpy(np.concatenate([ctx, np.full((1, side, side), p, np.float32)], 0))[None].requires_grad_(True)
        y = model(x[:, :CH], x[:, CH:], cx[:, :CH], cx[:, CH:])
    else:
        y = model(x)
    corr = (y[0, :, c, c] - x[0, :CH, c, c]).sum()
    corr.backward()
    g_tile = x.grad[0, :CH].abs().sum(0).numpy().ravel().astype(np.float64)
    yy, xx = np.mgrid[0:TILE, 0:TILE]
    r_tile = np.hypot(xx - c, yy - c).ravel()
    out = {"tile_only": radii(g_tile, r_tile)}
    if cx is None:
        out.update(whole=out["tile_only"], context_share=0.0)
        return out
    g_ctx = cx.grad[0, :CH].abs().sum(0).numpy().ravel().astype(np.float64)
    oy, ox = S.context_offsets(origin[1], TILE, PX, DOWN), S.context_offsets(origin[0], TILE, PX, DOWN)
    r_ctx = np.hypot(ox[None, :], oy[:, None]).ravel()
    out["whole"] = radii(np.concatenate([g_tile, g_ctx]), np.concatenate([r_tile, r_ctx]))
    out["context_share"] = float(g_ctx.sum() / (g_tile.sum() + g_ctx.sum()))
    out["beyond_181_px"] = float(g_ctx[r_ctx > 128 * 2 ** 0.5].sum() / (g_tile.sum() + g_ctx.sum()))
    return out


@torch.no_grad()
def context(model, t, ctx):
    c = TILE // 2
    yy, xx = np.mgrid[0:TILE, 0:TILE]
    r = np.hypot(xx - c, yy - c)
    disc = r < 6
    p = plane_for(t)

    def corr(img):
        y = run(model, img, ctx, p)[0].numpy()
        return (y[:, disc] - img[:, disc]).mean()
    full = corr(t)
    sky = np.percentile(t, 10, axis=(1, 2)).reshape(3, 1, 1).astype(np.float32)
    res = {}
    for R in (8, 16, 32, 48, 64, 96, 128):
        m = np.where(r[None] < R, t, sky).astype(np.float32)
        res[R] = float(corr(m) / full) if abs(full) > 1e-9 else float("nan")
    return float(full), res


def brightest(frame, region):
    lum = np.nan_to_num(frame.data.mean(0))
    x0, y0, x1, y1 = region
    sub = lum[y0:y1, x0:x1]
    k = int(np.argmax(sub))
    return x0 + k % (x1 - x0), y0 + k // (x1 - x0)


def fmt(q):
    return " / ".join(f"r{int(k * 100)} {v:.1f}" for k, v in q.items())


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--ckpt", action="append", default=[],
                    help="NAME=PATH of a checkpoint to read (repeatable); default R14=" + machine_path("experiments") + "/r14/r14_s0.pt")
    ap.add_argument("--out", default=machine_path("rounds") + "/r15/probe")
    ap.add_argument("--no-branch-check", action="store_true",
                    help="skip reading the first plain checkpoint as a context net (join at zero, then drawn)")
    a = ap.parse_args()
    ckpts = [s.split("=", 1) for s in (a.ckpt or ["R14=" + machine_path("experiments") + "/r14/r14_s0.pt"])]
    os.makedirs(a.out, exist_ok=True)
    frames = {M31: Frame(M31), PLE: Frame(PLE)}
    tiles = {"M31 nucleus": (M31, 2071, 1487)}
    tiles["M31 frame, brightest dark-sky star"] = (M31, *brightest(frames[M31], (300, 300, 1100, 900)))
    tiles["Pleiades 01-05, brightest star (Alcyone)"] = (PLE, *brightest(frames[PLE], (2400, 200, 4600, 2400)))
    cut = {tn: tile_at(frames[fp], cx, cy) for tn, (fp, cx, cy) in tiles.items()}
    runs = [(name, path, None, None) for name, path in ckpts]
    first_plain = next((p for _, p in ckpts if not torch.load(p, map_location="cpu", weights_only=False).get("context")), None)
    if first_plain and not a.no_branch_check:
        stem = os.path.splitext(os.path.basename(first_plain))[0]
        runs += [(f"{stem} + branch, join at zero (step 0)", first_plain, (PX, DOWN), None),
                 (f"{stem} + branch, join drawn at random and scaled to the bottleneck (a check, not a trained net)",
                  first_plain, (PX, DOWN), "random")]
    out = {"tiles": {k: [v[1], v[2]] for k, v in tiles.items()}, "window": [PX, DOWN]}
    for name, path, geometry, join in runs:
        model, meta = load(path, geometry, join)
        out[name] = {"path": path, "meta": meta}
        if join == "random":
            t, _, ctx = cut["M31 nucleus"]
            out[name]["join_gain"] = scale_join(model, t, ctx)
            meta = dict(meta, join_gain=round(out[name]["join_gain"], 2))
        print(f"{name} ({path}): {meta}", flush=True)
        for tn, (fp, cx, cy) in tiles.items():
            t, origin, ctx = cut[tn]
            e = erf(model, t, origin, ctx)
            full, ctx_share = context(model, t, ctx)
            out[name][tn] = {"erf_radius_px": e, "centre_correction": full, "context_share": ctx_share}
            print(f"  {tn} at ({cx},{cy}): gradient mass within {fmt(e['whole'])} px over tile and context "
                  f"(the tile alone {fmt(e['tile_only'])} px; the context's share {100 * e['context_share']:.1f} %"
                  + (f", past 181 px {100 * e['beyond_181_px']:.1f} %" if 'beyond_181_px' in e else "")
                  + f"); centre 6 px correction {full:+.4f}; with only radius R of the tile kept, share of it: "
                  + ", ".join(f"R{R} {v:.2f}" for R, v in ctx_share.items()), flush=True)
    with open(os.path.join(a.out, "erf.json"), "w", encoding="utf-8") as f:
        json.dump(out, f, indent=1, default=str)
    print(f"written {os.path.join(a.out, 'erf.json')}")


if __name__ == "__main__":
    main()
