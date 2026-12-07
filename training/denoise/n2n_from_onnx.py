"""A trainer checkpoint rebuilt from a shipped `mapped` ONNX export, for --init-from when the run's own .pt is gone.

The shipped denoiser's checkpoint (`bb_e16barm_s2.pt`, in `n2n-e16b-arm`) was deleted with E16b's caches on 2026-10-11; the
ONNX in the repo holds every weight under the state dict's own names behind `net.` (n2n_export.py wraps the model), so the
checkpoint is its initializers loaded into `build_model` with the shape the export records. Proved before it is written:
the rebuilt torch model and onnxruntime on the CPU agree on --cells eval tiles with their stored planes to --tolerance
(the export's own parity was 1.49e-7).

    python -I n2n_from_onnx.py --onnx <model>.onnx --eval-cache <cache with planes> --out <name>.pt
"""
import argparse
import hashlib
import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import n2n_smoke as S  # noqa: E402


def state_from_onnx(path):
    """The ONNX initializers as a state dict, `net.` taken off each name."""
    import onnx
    import torch
    from onnx import numpy_helper
    model = onnx.load(path)
    state = {}
    for t in model.graph.initializer:
        if not t.name.startswith("net."):
            raise SystemExit(f"{path}: initializer {t.name} is not under net.; not an n2n_export.py graph")
        state[t.name[len("net."):]] = torch.from_numpy(numpy_helper.to_array(t).copy())
    return state


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--onnx", required=True)
    ap.add_argument("--eval-cache", required=True, help="a cache with stored planes, for the parity check")
    ap.add_argument("--out", required=True)
    ap.add_argument("--base", type=int, default=32)
    ap.add_argument("--levels", type=int, default=2)
    ap.add_argument("--cells", type=int, default=16)
    ap.add_argument("--tolerance", type=float, default=1e-6)
    args = ap.parse_args()
    import torch

    state = state_from_onnx(args.onnx)
    S.use_channels(3)
    model = S.build_model(args.base, upsample=True, cond=1, levels=args.levels, max_ch=0)
    model.load_state_dict(state, strict=True)
    model.eval()

    mm, meta = S.open_cache(args.eval_cache)
    planes, has = S.open_sigma(args.eval_cache, meta)
    if planes is None:
        raise SystemExit(f"{args.eval_cache} holds no planes")
    cells = [i for i in np.linspace(0, meta["cells"] - 1, args.cells).round().astype(int) if has[i, 0]]
    x = np.asarray(mm[cells, 0], np.float32)
    p = np.asarray(planes[cells, 0], np.float32)
    ref = S.denoise_onnx(args.onnx, x, planes=p, views=1)
    with torch.no_grad():
        got = model(S.with_plane(torch.from_numpy(x), p)).numpy()
    worst = float(np.max(np.abs(got - ref)))
    print(f"torch against onnxruntime on {len(cells)} tiles of {os.path.basename(args.eval_cache)}: max |diff| {worst:.3e}")
    if not worst <= args.tolerance:
        raise SystemExit(f"parity {worst:.3e} over {args.tolerance:g}: not written")

    sha = hashlib.sha256(open(args.onnx, "rb").read()).hexdigest()
    torch.save({"model": model.state_dict(), "base": args.base, "upsample": True, "channels": 3, "levels": args.levels,
                "max_ch": 0, "dihedral": False, "ema": 0.0, "cond": 1, "cond_map": True, "from_onnx": os.path.basename(args.onnx),
                "onnx_sha256": sha, "parity_max_abs": worst}, args.out)
    print(f"wrote {args.out} (from {os.path.basename(args.onnx)}, sha256 {sha[:16]})")


if __name__ == "__main__":
    main()
