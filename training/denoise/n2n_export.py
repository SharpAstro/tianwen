r"""Export a trained n2n checkpoint to ONNX, and PROVE the export reproduces torch.

The conditioning plane is the whole risk here. The model takes CH+1 channels: three image
planes plus one holding the tile's own measured background sigma, and that plane is what
makes denoising strength an input rather than a constant baked in at training time. An export
that silently drops it, or a host that recomputes it slightly differently, produces a model
that still runs and still looks like a denoiser while being fed a number it was never trained
on. So this script exports TWO shapes and measures both against torch:

  baked  -- one image input [N,3,H,W] plus a scalar `strength`; the graph computes sigma
            itself, exactly as `with_sigma` does. The host cannot get it wrong because the
            host does not do it. Requires torch.quantile to survive the export.
  plain  -- the bare net, [N,4,H,W], sigma supplied by the caller. Always exportable; moves
            the estimator into C# where it has to be re-verified.

Prefer `baked`. `plain` exists so a quantile-export failure is a fallback rather than a stop,
and so the two can be compared against each other as well as against torch.

A `--cond-map` checkpoint (E16: the per-pixel noise plane) exports ONE shape instead, `mapped`: an
`image` input [N,3,256,256] and a `plane` input [N,1,256,256], the plane in `StretchedNoise.PlaneScale`
units exactly as the cache stores it. The host computes the plane (N2nLinearRunner, through the same
`StretchedNoise.Plane` the eval planes came from), so there is no estimator to bake; the tile stays fixed at
256 because the plane's two low-passes see the tile's edges, which makes the tile part of the plane's
definition. Parity is measured on real master tiles WITH their stored planes (`--eval`, a cache prepared
with planes).

A `--context` checkpoint (R15, #2702: the net also reads the window round its tile, some times down) exports
`context` instead: inputs `image`, `plane`, `context` [N,C,256,256] and `context_plane` [N,1,256,256], the
context plane in the plane's units, all with a dynamic batch. Only a draw has a context, so its parity is
measured on draw tiles of a cache prepared WITH contexts, each with its plane, context and context plane
(export_context), and its contract states the two inputs and the window (write_contract).

Both are checked on REAL master tiles from the eval cache, not on noise: the estimator reads
the darkest half of the luminance, so a uniform-random tile exercises none of the distribution
the model actually meets. The run also writes a fixture of per-tile sigma values, which is what
lets a C# unit test pin the estimator without shipping a torch dependency.

Usage (from this directory; --cache defaults to n2n-d8 under TIANWEN_SCRATCH, see n2n_paths.py):
  python n2n_export.py --ckpt n2n_v19d_s2_final.pt
"""
import argparse
import io
import json
import os
import sys

import numpy as np

import n2n_smoke as S
from n2n_paths import cache

EVAL = cache("n2n-eval4")
OPSET = 17
TILE = 256


def reference_sigma(tile):
    """`bg_sigma_torch` in numpy, so the fixture is independent of the torch call it pins.

    Every pixel in the darkest half sits below the median, so |v - med| there is med - v, and
    the median of that is the 25th percentile measured down from the median. Stated here in
    the plainest possible form because this is the expression C# has to reproduce.
    """
    lum = tile.mean(axis=0).ravel().astype(np.float64)
    med = np.quantile(lum, 0.5)
    q25 = np.quantile(lum, 0.25)
    return (med - q25) * S.SIGMA_SCALE


def sorted_quantile(flat_sorted, q):
    """`torch.quantile`'s linear interpolation, spelled out over an already-sorted row.

    `aten::quantile` has no opset-17 lowering, so the baked graph cannot call it. The
    definition is a position and a lerp: q lands at q*(n-1) in the sorted row, between two
    samples. Verified bit-identical to `bg_sigma_torch` on real tiles before being adopted --
    a "should be equivalent" reimplementation of the estimator is exactly the kind of thing
    that shifts the conditioning by a few percent and is invisible in the output.
    """
    n = flat_sorted.shape[1]
    pos = q * (n - 1)
    lo = int(pos)
    hi = min(lo + 1, n - 1)
    frac = pos - lo
    a = flat_sorted[:, lo:lo + 1]
    b = flat_sorted[:, hi:hi + 1]
    return a + (b - a) * frac


def build_wrappers(model, planes):
    import torch
    import torch.nn as nn

    class Baked(nn.Module):
        """Image in, denoised image out. Sigma is computed inside, so it cannot be mis-fed.

        SPATIALLY FIXED AT 256 on purpose, and this is a correctness constraint rather than a
        packaging shortcut. The sigma estimator reads the darkest half of the tile it is given,
        so its support region IS the tile: measured over 512 px it is a different statistic
        from the one the model was trained against, and a dynamic spatial axis would let a
        caller change the conditioning silently just by chunking differently. Fixing it makes
        the tile size the model's own contract, which is what it always was.
        """

        def __init__(self):
            super().__init__()
            self.net = model

        def forward(self, x, strength):
            b = x.shape[0]
            flat = x[:, :S.CH].mean(dim=1).reshape(b, -1).float()
            fs, _ = torch.sort(flat, dim=1)
            sigma = (sorted_quantile(fs, 0.5) - sorted_quantile(fs, 0.25)).view(b, 1, 1, 1)
            s = sigma * S.SIGMA_SCALE * strength
            xc = torch.cat([x, s.expand(-1, -1, x.shape[2], x.shape[3])], dim=1)
            return self.net(xc)

    class Plain(nn.Module):
        """The bare net: caller supplies the already-concatenated CH+planes input."""

        def __init__(self):
            super().__init__()
            self.net = model

        def forward(self, xc):
            return self.net(xc)

    return Baked().eval(), Plain().eval()


def export_mapped(model, a, nparam):
    """A --cond-map checkpoint: image + stored plane in, denoised image out, checked against torch on real
    master tiles and the planes the cache holds for them."""
    import torch
    import torch.nn as nn

    class Mapped(nn.Module):
        def __init__(self):
            super().__init__()
            self.net = model

        def forward(self, image, plane):
            return self.net(torch.cat([image, plane], dim=1))

    mm, meta = S.open_cache(a.eval)
    sig, has = S.open_sigma(a.eval, meta)
    if sig is None:
        raise SystemExit(f"{a.eval} holds no planes; a --cond-map export is checked on tiles WITH their planes")
    ok = [i for i in range(meta["cells"]) if has[i, S.SLOT_MASTER]]
    idx = np.asarray(ok)[np.linspace(0, len(ok) - 1, a.tiles).astype(int)]
    tiles = np.asarray(mm[idx, S.SLOT_MASTER], dtype=np.float32)
    planes = np.asarray(sig[idx, S.SLOT_MASTER], dtype=np.float32)[:, None]
    print(f"parity tiles: {tiles.shape} and planes {planes.shape} from {a.eval}")
    with torch.no_grad():
        ref = model(S.with_plane(torch.from_numpy(tiles), torch.from_numpy(planes[:, 0]))).numpy()
    scale = float(np.mean([np.std(t.mean(axis=0)) for t in tiles]))
    print(f"tile signal sigma ~{scale:.5f}\n")

    path = os.path.join(os.path.abspath(a.out), a.name or os.path.splitext(a.ckpt)[0] + ".onnx")
    mod = Mapped().eval()
    mb = export(mod, (torch.from_numpy(tiles[:1]), torch.from_numpy(planes[:1])), path, ["image", "plane"],
                {"image": {0: "n"}, "plane": {0: "n"}, "output": {0: "n"}})
    got, names = run_ort(path, {"image": tiles, "plane": planes})
    print(f"mapped -> {os.path.basename(path)} ({mb:.2f} MiB), inputs {names}")
    worst = report("mapped", ref, got, scale)
    meta_out = {
        "checkpoint": a.ckpt, "cache": a.cache, "eval": a.eval, "cond_map": True, "model_file": os.path.basename(path),
        "params": int(nparam), "opset": OPSET, "tile": TILE, "border_px": S.BORDER, "plane_scale": S.PLANE_SCALE,
        "parity_max_abs": worst, "tile_signal_sigma": scale, "parity_cells": [int(i) for i in idx],
    }
    with io.open(os.path.splitext(path)[0] + "_export.json", "w", encoding="utf-8", newline="\n") as f:
        json.dump(meta_out, f, indent=1)
    print(f"\nwritten {os.path.basename(os.path.splitext(path)[0])}_export.json")
    print(f"written {os.path.basename(write_contract(path, a.cache))}")
    return 0


# The context's effect on the parity tiles must clear this (ten times the 1e-4 parity bar) for the parity to count as
# evidence that the exported graph reads its context.
CONTEXT_EFFECT_MIN = 1e-3
# The parity bar the plan and the tests use: the exported graph may differ from torch by less than this.
PARITY_BAR = 1e-4


def export_context(model, a, nparam):
    """A --context checkpoint (R15, #2702): `image`, `plane`, `context` and `context_plane` in (dynamic batch), denoised image
    out. Checked against torch on draw tiles of a cache prepared with contexts (--eval), each with its plane, its context
    and the context's plane, as the trainer feeds them: only a draw has a context, so the parity tiles are each cell's
    first draw (sub slot 1), not its master. The contract names the two context inputs and the window."""
    import torch
    import torch.nn as nn

    class Contexted(nn.Module):
        def __init__(self):
            super().__init__()
            self.net = model

        def forward(self, image, plane, context, context_plane):
            return self.net(image, plane, context, context_plane)

    mm, meta = S.open_cache(a.eval)
    sig, has = S.open_sigma(a.eval, meta)
    contexts, context_planes = S.open_context(a.eval, meta)
    if sig is None or contexts is None or context_planes is None:
        raise SystemExit(f"{a.eval} holds no draws' contexts with their planes; a --context export is checked on draw tiles "
                         f"WITH their planes and contexts (a cache prepared from `{S.CONTEXT_EXPORT}`)")
    if (int(meta["context_px"]), int(meta["context_down"])) != (model.context_px, model.context_down):
        raise SystemExit(f"{a.eval}'s contexts are a {meta['context_px']} px window {meta['context_down']} times down, the "
                         f"model reads a {model.context_px} px window {model.context_down} times down")
    ok = [i for i in range(meta["cells"]) if has[i, 1]]
    if not ok:
        raise SystemExit(f"{a.eval}: no cell's first draw has its plane")
    idx = np.asarray(ok)[np.linspace(0, len(ok) - 1, a.tiles).astype(int)]
    tiles = np.asarray(mm[idx, 1], dtype=np.float32)
    planes = np.asarray(sig[idx, 1], dtype=np.float32)[:, None]
    ctx = np.asarray(contexts[idx, 0], dtype=np.float32)
    ctx_planes = np.asarray(context_planes[idx, 0], dtype=np.float32)[:, None]
    print(f"parity tiles: {tiles.shape}, planes {planes.shape}, contexts {ctx.shape} and their planes {ctx_planes.shape} "
          f"from {a.eval}")
    feeds = (tiles, planes, ctx, ctx_planes)
    with torch.no_grad():
        ref = model(*(torch.from_numpy(f) for f in feeds)).numpy()
    scale = float(np.mean([np.std(t.mean(axis=0)) for t in tiles]))
    print(f"tile signal sigma ~{scale:.5f}\n")

    names = ["image", "plane", "context", "context_plane"]
    path = os.path.join(os.path.abspath(a.out), a.name or os.path.splitext(a.ckpt)[0] + ".onnx")
    mb = export(Contexted().eval(), tuple(torch.from_numpy(f[:1]) for f in feeds), path, names,
                {**{n: {0: "n"} for n in names}, "output": {0: "n"}})
    got, inputs = run_ort(path, dict(zip(names, feeds)))
    print(f"context -> {os.path.basename(path)} ({mb:.2f} MiB), inputs {inputs}")
    worst = report("context", ref, got, scale)
    # Parity alone cannot tell a graph that reads its context from one that ignores it when the join is weak (a net trained
    # a few steps moves its output by ~1e-7 with or without the context). So measure what the context does to the output on
    # these tiles, and what a zero context does to the exported graph; a verified export needs both well above the bar.
    with torch.no_grad():
        blind = model(*(torch.from_numpy(f) for f in (tiles, planes, np.zeros_like(ctx), np.zeros_like(ctx_planes)))).numpy()
    effect = float(np.abs(ref - blind).max())
    zero_feed = dict(zip(names, (tiles, planes, np.zeros_like(ctx), np.zeros_like(ctx_planes))))
    # The exported graph's own sensitivity: near zero for a graph that ignores its context, near `effect` for one that reads it.
    onnx_zero_gap = float(np.abs(got - run_ort(path, zero_feed)[0]).max())
    parity_ok = worst < PARITY_BAR
    verified = parity_ok and effect >= CONTEXT_EFFECT_MIN and onnx_zero_gap >= CONTEXT_EFFECT_MIN
    print(f"  context effect (torch with context vs zeros) max |diff| {effect:.3e}; exported graph with context vs fed "
          f"zeros {onnx_zero_gap:.3e}; needed {CONTEXT_EFFECT_MIN:.0e}; parity {worst:.3e} against {PARITY_BAR:.0e}")
    if not verified:
        why = []
        if not parity_ok:
            why.append(f"the exported graph differs from torch by {worst:.3e}, over the {PARITY_BAR:.0e} parity bar")
        if effect < CONTEXT_EFFECT_MIN:
            why.append(f"the context moves torch's output by {effect:.3e}, under {CONTEXT_EFFECT_MIN:.0e}, so the parity "
                       "would pass for a graph that ignores `context` and `context_plane`")
        if onnx_zero_gap < CONTEXT_EFFECT_MIN:
            why.append(f"the exported graph moves by {onnx_zero_gap:.3e} when its context is zeroed, under "
                       f"{CONTEXT_EFFECT_MIN:.0e}: it does not read its context")
        print("\nWARNING: THE CONTEXT PATH IS NOT VERIFIED: " + "; ".join(why) + ". The export is written, marked "
              "context_verified false.", file=sys.stderr)
    meta_out = {
        "checkpoint": a.ckpt, "cache": a.cache, "eval": a.eval, "cond_map": True, "context": True,
        "context_px": model.context_px, "context_down": model.context_down, "model_file": os.path.basename(path),
        "params": int(nparam), "opset": OPSET, "tile": TILE, "border_px": S.BORDER, "plane_scale": S.PLANE_SCALE,
        "parity_max_abs": worst, "tile_signal_sigma": scale, "parity_cells": [int(i) for i in idx],
        "context_effect_max_abs": effect, "context_zero_gap_max_abs": onnx_zero_gap,
        "context_effect_min": CONTEXT_EFFECT_MIN, "parity_bar": PARITY_BAR, "context_verified": verified,
    }
    with io.open(os.path.splitext(path)[0] + "_export.json", "w", encoding="utf-8", newline="\n") as f:
        json.dump(meta_out, f, indent=1)
    print(f"\nwritten {os.path.basename(os.path.splitext(path)[0])}_export.json")
    written = write_contract(path, a.cache, context=(S.CH, model.context_px, model.context_down))
    print(f"written {os.path.basename(written)}")
    return 0


def export_catalogue(model, a, nparam):
    """A --catalogue checkpoint (R16, #2713): `image`, `plane` and `catalogue` [N, 4, 256, 256] in, and with R15's branch
    as well `context` and `context_plane` after them (dynamic batch), denoised image out. Checked against torch on draw
    tiles of a cache prepared with the planes (--eval), each with its plane and its planes (and its context), as the
    trainer feeds them: only a draw has planes, so the parity tiles are each cell's first draw. By R15's rule the planes
    count as read only when parity holds, the planes move torch's output by more than CATALOGUE_EFFECT_MIN, and the
    exported graph moves by as much when its planes are zeroed (`catalogue_verified`; the context's flag likewise when the
    net has the branch). The contract names the planes' input, their version and the blank share the net was trained with."""
    import torch
    import torch.nn as nn

    has_ctx = bool(getattr(model, "has_context", False))

    class Catalogued(nn.Module):
        def __init__(self):
            super().__init__()
            self.net = model

        def forward(self, image, plane, catalogue):
            return self.net(image, plane, catalogue)

    class CataloguedContexted(nn.Module):
        def __init__(self):
            super().__init__()
            self.net = model

        def forward(self, image, plane, catalogue, context, context_plane):
            return self.net(image, plane, catalogue, context, context_plane)

    mm, meta = S.open_cache(a.eval)
    sig, has = S.open_sigma(a.eval, meta)
    cats = S.open_catalogue(a.eval, meta)
    if sig is None or cats is None:
        raise SystemExit(f"{a.eval} holds no draws' catalogue planes with their planes; a --catalogue export is checked on "
                         f"draw tiles WITH their planes and catalogue planes (a cache prepared from `{S.CATALOGUE_EXPORT}`)")
    if int(meta["catalogue_version"]) != model.catalogue_version:
        raise SystemExit(f"{a.eval}'s catalogue planes are version {meta['catalogue_version']}, the model reads version "
                         f"{model.catalogue_version}")
    contexts = context_planes = None
    if has_ctx:
        contexts, context_planes = S.open_context(a.eval, meta)
        if contexts is None or context_planes is None:
            raise SystemExit(f"{a.eval} holds no draws' contexts with their planes, and the model has the context branch "
                             f"as well (a cache prepared from `{S.CONTEXT_EXPORT}` and `{S.CATALOGUE_EXPORT}`)")
        if (int(meta["context_px"]), int(meta["context_down"])) != (model.context_px, model.context_down):
            raise SystemExit(f"{a.eval}'s contexts are a {meta['context_px']} px window {meta['context_down']} times down, "
                             f"the model reads a {model.context_px} px window {model.context_down} times down")
    ok = [i for i in range(meta["cells"]) if has[i, 1]]
    if not ok:
        raise SystemExit(f"{a.eval}: no cell's first draw has its plane")
    idx = np.asarray(ok)[np.linspace(0, len(ok) - 1, a.tiles).astype(int)]
    tiles = np.asarray(mm[idx, 1], dtype=np.float32)
    planes = np.asarray(sig[idx, 1], dtype=np.float32)[:, None]
    cat = np.asarray(cats[idx, 0], dtype=np.float32)
    feeds = [tiles, planes, cat]
    names = ["image", "plane", "catalogue"]
    if has_ctx:
        feeds += [np.asarray(contexts[idx, 0], dtype=np.float32), np.asarray(context_planes[idx, 0], dtype=np.float32)[:, None]]
        names += ["context", "context_plane"]
    solved = int((cat[:, 0] > 0).any(axis=(1, 2)).sum())
    print(f"parity tiles: {tiles.shape}, planes {planes.shape}, catalogue planes {cat.shape} ({solved} of {len(idx)} "
          f"solved)" + (", contexts and their planes" if has_ctx else "") + f" from {a.eval}")

    def torch_run(fs):
        with torch.no_grad():
            return model(*(torch.from_numpy(np.ascontiguousarray(f)) for f in fs)).numpy()

    ref = torch_run(feeds)
    scale = float(np.mean([np.std(t.mean(axis=0)) for t in tiles]))
    print(f"tile signal sigma ~{scale:.5f}\n")

    path = os.path.join(os.path.abspath(a.out), a.name or os.path.splitext(a.ckpt)[0] + ".onnx")
    wrapper = CataloguedContexted() if has_ctx else Catalogued()
    mb = export(wrapper.eval(), tuple(torch.from_numpy(f[:1]) for f in feeds), path, names,
                {**{n: {0: "n"} for n in names}, "output": {0: "n"}})
    got, inputs = run_ort(path, dict(zip(names, feeds)))
    print(f"catalogue -> {os.path.basename(path)} ({mb:.2f} MiB), inputs {inputs}")
    worst = report("catalogue", ref, got, scale)
    parity_ok = worst < PARITY_BAR

    def sensitivity(slots, what):
        """What zeroing the inputs at `slots` does: to torch's output on these tiles, and to the exported graph's."""
        zeroed = [np.zeros_like(f) if i in slots else f for i, f in enumerate(feeds)]
        effect = float(np.abs(ref - torch_run(zeroed)).max())
        gap = float(np.abs(got - run_ort(path, dict(zip(names, zeroed)))[0]).max())
        verified = parity_ok and effect >= CATALOGUE_EFFECT_MIN and gap >= CATALOGUE_EFFECT_MIN
        print(f"  {what} effect (torch with it vs zeros) max |diff| {effect:.3e}; exported graph with it vs fed zeros "
              f"{gap:.3e}; needed {CATALOGUE_EFFECT_MIN:.0e}; parity {worst:.3e} against {PARITY_BAR:.0e}")
        if not verified:
            why = []
            if not parity_ok:
                why.append(f"the exported graph differs from torch by {worst:.3e}, over the {PARITY_BAR:.0e} parity bar")
            if effect < CATALOGUE_EFFECT_MIN:
                why.append(f"the {what} moves torch's output by {effect:.3e}, under {CATALOGUE_EFFECT_MIN:.0e}, so the "
                           f"parity would pass for a graph that ignores it")
            if gap < CATALOGUE_EFFECT_MIN:
                why.append(f"the exported graph moves by {gap:.3e} when its {what} is zeroed, under "
                           f"{CATALOGUE_EFFECT_MIN:.0e}: it does not read it")
            print(f"\nWARNING: THE {what.upper()} PATH IS NOT VERIFIED: " + "; ".join(why) + f". The export is written, "
                  f"marked {what}_verified false.", file=sys.stderr)
        return effect, gap, verified

    cat_effect, cat_gap, cat_ok = sensitivity({2}, "catalogue")
    meta_out = {
        "checkpoint": a.ckpt, "cache": a.cache, "eval": a.eval, "cond_map": True, "model_file": os.path.basename(path),
        "params": int(nparam), "opset": OPSET, "tile": TILE, "border_px": S.BORDER, "plane_scale": S.PLANE_SCALE,
        "parity_max_abs": worst, "tile_signal_sigma": scale, "parity_cells": [int(i) for i in idx],
        "catalogue": True, "catalogue_version": model.catalogue_version, "catalogue_blank": model.catalogue_blank,
        "catalogue_solved_tiles": solved, "catalogue_effect_max_abs": cat_effect, "catalogue_zero_gap_max_abs": cat_gap,
        "catalogue_effect_min": CATALOGUE_EFFECT_MIN, "parity_bar": PARITY_BAR, "catalogue_verified": cat_ok,
    }
    if has_ctx:
        ctx_effect, ctx_gap, ctx_ok = sensitivity({3, 4}, "context")
        meta_out.update(context=True, context_px=model.context_px, context_down=model.context_down,
                        context_effect_max_abs=ctx_effect, context_zero_gap_max_abs=ctx_gap,
                        context_effect_min=CONTEXT_EFFECT_MIN, context_verified=ctx_ok)
    with io.open(os.path.splitext(path)[0] + "_export.json", "w", encoding="utf-8", newline="\n") as f:
        json.dump(meta_out, f, indent=1)
    print(f"\nwritten {os.path.basename(os.path.splitext(path)[0])}_export.json")
    written = write_contract(path, a.cache, context=(S.CH, model.context_px, model.context_down) if has_ctx else None,
                             catalogue=(model.catalogue_version, model.catalogue_blank))
    print(f"written {os.path.basename(written)}")
    return 0


# The planes' effect on the parity tiles must clear this, as the context's must (R15's rule), for the parity to count as
# evidence that the exported graph reads its planes.
CATALOGUE_EFFECT_MIN = CONTEXT_EFFECT_MIN


def cache_black_point(cache):
    """The black point the cache's tiles were stretched from, as `--prepare` recorded it (n2n_smoke.BLACK_POINT_KEY): a
    number of sky-noise sigma under each channel's median, or None for the channel's minimum (#2309)."""
    if not cache:
        return None
    with io.open(os.path.join(cache, "meta.json"), encoding="utf-8") as f:
        return json.load(f).get(S.BLACK_POINT_KEY)


def write_contract(path, cache=None, context=None, catalogue=None):
    """The model contract (#824, ModelContract in C#) beside a `mapped` export: what the graph was trained on, which the
    loader checks against what the runner feeds before it builds a session, and refuses the model without. Written from
    the trainer's own constants, never typed by hand: the domain the cache tiles are stored in (the exporter's whole-frame
    MTF stretch to n2n_operator.TARGET_MEDIAN), the plane's units (StretchedNoise.PlaneScale) and the weights' SHA-256.
    The C# reader is strict, so this writes no field it does not know.

    The stretch's black point is read from `cache` (#2309): where its export set it by sky noise the contract says how
    deep (`stretchBlackPointSigma`), and the remover then stretches a frame that way; where it is each channel's minimum
    the contract says nothing, as every contract before did. A build older than the field refuses a contract that has
    it, which is right: it could not stretch that way.

    `context` (R15, #2702) is None for a plain net, whose contract is the file it always was, or (channels, window px,
    down) for a --context net: its inputs then go on with `context` (role context, the tile's channels, window / down px
    square) and `context_plane` (role contextPlane, one channel, scaled exactly as the plane is), and two fields state the
    window (`contextPx`) and its downsampling (`contextDown`). A build that does not know them refuses the contract.

    `catalogue` (R16, #2713) is None for a net without the stem, or (version, blank share) for a --catalogue net: the
    input `catalogue` (role catalogue, CATALOGUE_CHANNELS planes, the tile's size) goes on after the plane, and four fields
    say which planes it reads (`catalogueVersion`, `catalogueMaxMagnitude`, `catalogueSource`) and the share of rows it was
    fed blank (`catalogueBlankShare`, the flag a runner reads before it feeds blank planes for an unsolved frame)."""
    import hashlib

    import n2n_operator as OP

    with open(path, "rb") as f:
        sha = hashlib.sha256(f.read()).hexdigest()
    contract = {
        "contractVersion": 1,
        "model": os.path.basename(path),
        "onnxSha256": sha,
        "domain": "mtfStretched",
        "stretchMedianTarget": OP.TARGET_MEDIAN,
        "inputs": [
            {"name": "image", "role": "image", "channels": 3, "height": TILE, "width": TILE},
            {"name": "plane", "role": "plane", "channels": 1, "height": TILE, "width": TILE, "scale": S.PLANE_SCALE},
        ],
        "output": "output",
    }
    if catalogue is not None:
        contract["inputs"].append({"name": "catalogue", "role": "catalogue", "channels": S.CATALOGUE_CHANNELS,
                                   "height": TILE, "width": TILE})
    if context is not None:
        channels, px, down = (int(v) for v in context)
        side = px // down
        contract["inputs"] += [
            {"name": "context", "role": "context", "channels": channels, "height": side, "width": side},
            {"name": "context_plane", "role": "contextPlane", "channels": 1, "height": side, "width": side,
             "scale": S.PLANE_SCALE},
        ]
        contract["contextPx"] = px
        contract["contextDown"] = down
    if catalogue is not None:
        version, blank = catalogue
        contract["catalogueVersion"] = int(version)
        contract["catalogueMaxMagnitude"] = S.CATALOGUE_MAX_MAGNITUDE
        contract["catalogueSource"] = S.CATALOGUE_SOURCE
        contract["catalogueBlankShare"] = float(blank)
    black_point = cache_black_point(cache)
    if black_point is not None:
        contract["stretchBlackPointSigma"] = black_point
    # The well-covered stretch (2026-12-07, ModelContract.StretchWellCovered), stated only when the cache was cut that way,
    # and the black point's quantile (R11, ModelContract.StretchBlackPointQuantile), likewise.
    if cache:
        with io.open(os.path.join(cache, "meta.json"), encoding="utf-8") as f:
            meta = json.load(f)
        if meta.get(S.WELL_COVERED_KEY):
            contract["stretchWellCovered"] = True
        if meta.get(S.BLACK_POINT_QUANTILE_KEY) is not None:
            contract["stretchBlackPointQuantile"] = meta[S.BLACK_POINT_QUANTILE_KEY]
    out = os.path.splitext(path)[0] + ".contract.json"
    with io.open(out, "w", encoding="utf-8", newline="\n") as f:
        json.dump(contract, f, indent=2)
        f.write("\n")
    return out


def export(mod, args, path, input_names, dynamic_axes):
    import torch
    with io.BytesIO() as _probe:
        pass
    torch.onnx.export(
        mod, args, path,
        input_names=input_names, output_names=["output"],
        dynamic_axes=dynamic_axes, opset_version=OPSET,
        do_constant_folding=True, dynamo=False)
    return os.path.getsize(path) / 2**20


def run_ort(path, feeds):
    import onnxruntime as ort
    so = ort.SessionOptions()
    so.log_severity_level = 3
    sess = ort.InferenceSession(path, so, providers=["CPUExecutionProvider"])
    return sess.run(None, feeds)[0], [i.name for i in sess.get_inputs()]


def report(name, torch_out, ort_out, scale):
    d = np.abs(torch_out - ort_out)
    print(f"  {name:8s} max |diff| {d.max():.3e}   mean {d.mean():.3e}   "
          f"max/signal-sigma {d.max() / scale:.3e}")
    return float(d.max())


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--cache", default=cache("n2n-d8"))
    p.add_argument("--ckpt", default="n2n_v19d_s2_final.pt")
    p.add_argument("--out", default=".")
    p.add_argument("--tiles", type=int, default=8)
    p.add_argument("--strength", type=float, default=1.0)
    p.add_argument("--eval", default=EVAL, help="the cache the parity tiles come from; a --cond-map checkpoint "
                                                "needs one prepared with planes")
    p.add_argument("--name", default=None, help="the ONNX file name (default: the checkpoint's stem)")
    args = p.parse_args()

    import torch

    model, planes = S.load_model(args.cache, args.ckpt, "cpu")
    model.eval()
    nparam = sum(q.numel() for q in model.parameters())
    print(f"{args.ckpt}: cond planes {planes}, cond map {bool(getattr(model, 'cond_map', False))}, "
          f"context {bool(getattr(model, 'has_context', False))}, catalogue {bool(getattr(model, 'has_catalogue', False))}, "
          f"{nparam/1e6:.3f} M params")
    if getattr(model, "has_catalogue", False):
        return export_catalogue(model, args, nparam)
    if getattr(model, "has_context", False):
        return export_context(model, args, nparam)
    if getattr(model, "cond_map", False):
        return export_mapped(model, args, nparam)
    if planes != 1:
        print(f"NOTE: cond planes is {planes}, not the scalar 1 this exporter was written for.")

    mm, meta = S.open_cache(EVAL)
    idx = np.linspace(0, mm.shape[0] - 1, args.tiles).astype(int)
    tiles = np.asarray(mm[idx, S.SLOT_MASTER], dtype=np.float32)
    print(f"parity tiles: {tiles.shape} from {EVAL}")

    x = torch.from_numpy(tiles)
    st = torch.tensor(args.strength, dtype=torch.float32)

    # The reference the exports are judged against, plus the scale to judge them ON: a
    # difference is only meaningful next to the background noise of the tiles it is measured in.
    with torch.no_grad():
        xc = S.with_sigma(x, strength=args.strength, planes=planes)
        ref = model(xc).numpy()
    scale = float(np.mean([np.std(t.mean(axis=0)) for t in tiles]))
    print(f"tile signal sigma ~{scale:.5f}\n")

    baked, plain = build_wrappers(model, planes)
    outdir = os.path.abspath(args.out)
    stem = os.path.splitext(args.ckpt)[0]
    results = {}

    # ---- baked: image + strength scalar, sigma computed in-graph
    baked_path = os.path.join(outdir, stem + ".onnx")
    try:
        mb = export(baked, (x[:1], st), baked_path, ["image", "strength"],
                    {"image": {0: "n"}, "output": {0: "n"}})
        got, names = run_ort(baked_path, {"image": tiles,
                                          "strength": np.array(args.strength, dtype=np.float32)})
        print(f"baked  -> {os.path.basename(baked_path)} ({mb:.2f} MiB), inputs {names}")
        results["baked"] = report("baked", ref, got, scale)
    except Exception as e:
        print(f"baked  -> FAILED: {type(e).__name__}: {str(e)[:300]}")
        results["baked"] = None

    # ---- plain: caller-supplied 4-channel input
    plain_path = os.path.join(outdir, stem + "_plain.onnx")
    try:
        mb = export(plain, (xc[:1],), plain_path, ["input"],
                    {"input": {0: "n", 2: "h", 3: "w"}, "output": {0: "n", 2: "h", 3: "w"}})
        got, names = run_ort(plain_path, {"input": xc.numpy()})
        print(f"plain  -> {os.path.basename(plain_path)} ({mb:.2f} MiB), inputs {names}")
        results["plain"] = report("plain", ref, got, scale)
    except Exception as e:
        print(f"plain  -> FAILED: {type(e).__name__}: {str(e)[:300]}")
        results["plain"] = None

    # ---- the estimator fixture: what C# has to reproduce, and what torch actually produced
    print("\nsigma fixture (numpy reference vs torch, per tile):")
    with torch.no_grad():
        sig_torch = (S.bg_sigma_torch(x) * S.SIGMA_SCALE).view(-1).numpy()
    fixture = []
    worst = 0.0
    for k, t in enumerate(tiles):
        r = reference_sigma(t)
        worst = max(worst, abs(r - sig_torch[k]))
        fixture.append({"cell": int(idx[k]), "sigma": float(sig_torch[k]),
                        "numpy_ref": float(r)})
        print(f"  cell {idx[k]:5d}  torch {sig_torch[k]:.6f}   numpy {r:.6f}")
    print(f"  max |numpy - torch| {worst:.3e}")

    meta_out = {
        "checkpoint": args.ckpt, "cache": args.cache, "cond_planes": planes,
        "params": int(nparam), "opset": OPSET, "tile": TILE,
        "border_px": S.BORDER, "sigma_scale": S.SIGMA_SCALE,
        "strength": args.strength, "parity_max_abs": results,
        "tile_signal_sigma": scale, "sigma_fixture": fixture,
    }
    with io.open(os.path.join(outdir, stem + "_export.json"), "w", encoding="utf-8") as f:
        json.dump(meta_out, f, indent=1)
    print(f"\nwritten {stem}_export.json")
    return 0


if __name__ == "__main__":
    sys.exit(main())
