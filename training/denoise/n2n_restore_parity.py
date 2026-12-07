"""E18a's parity fixture for the level restore: one real eval tile through the shipped graph (onnxruntime, CPU), and the
scorer's restore_level on it in both modes, written as raw float32 for N2nLevelRestoreTests.TheScorersRestoreIsTheRunners
(opt-in, TIANWEN_N2N_RESTORE_PARITY=<dir>), which runs the C# runner's RestoreLevel on the same bytes and compares.

    python n2n_restore_parity.py --cache <eval cache> --bake <the export root> --session <substring> --x <px> --y <px> --out <dir>
"""
import argparse
import json
import os

import numpy as np

import n2n_smoke as S


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cache", required=True)
    ap.add_argument("--bake", required=True)
    ap.add_argument("--session", required=True, help="a substring of the session id")
    ap.add_argument("--x", type=int, required=True, help="a pixel of the field the cell must hold")
    ap.add_argument("--y", type=int, required=True)
    ap.add_argument("--model", required=True)
    ap.add_argument("--out", required=True)
    args = ap.parse_args()
    mm, meta = S.open_cache(args.cache)
    planes, _ = S.open_sigma(args.cache, meta)
    cell = next(i for i, k in enumerate(meta["keys"]) if args.session in k[0]
                and k[1] <= args.x < k[1] + S.TILE and k[2] <= args.y < k[2] + S.TILE)
    src = np.asarray(mm[[cell], S.SLOT_HALF_A], np.float32)
    plane = np.asarray(planes[[cell], S.SLOT_HALF_A], np.float32)
    balances = S.tile_balances(meta, [cell], S.SLOT_HALF_A, [args.bake])
    out = S.denoise_onnx(args.model, src, planes=plane, views=4)
    os.makedirs(args.out, exist_ok=True)
    src[0].astype("<f4").tofile(os.path.join(args.out, "src.f32"))
    out[0].astype("<f4").tofile(os.path.join(args.out, "out.f32"))
    for mode in S.RESTORES:
        S.restore_level(out.copy(), src, mode, balances)[0].astype("<f4").tofile(os.path.join(args.out, f"py_{mode}.f32"))
    with open(os.path.join(args.out, "meta.json"), "w", encoding="utf-8") as fh:
        json.dump({"cell": meta["keys"][cell], "channels": int(src.shape[1]), "size": S.TILE,
                   "balances": [float(b) for b in balances[0]]}, fh, indent=1)
    print(f"cell {meta['keys'][cell][1:]} of {meta['keys'][cell][0][:50]}: balances {balances[0]}, written to {args.out}")


if __name__ == "__main__":
    main()
