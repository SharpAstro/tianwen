"""The review of R5a (2026-11-29): broad light taken on bright nebula, by how bright the nebula is.

    python -I neb_curve.py <out tsv> <label>=<master fits>=<starless fits> [...]      (--jobs N, default 6)

For every pair: nebula_rows.py's own rows (so a scoring master's figure can be checked against its registered row), and
the same broad map (the 9 px median of input less starless, what exceeds a third of a sigma) summed in bins of the
nebula's level over the sky in pixel sigmas. The nebula map here is teacher_combine.py's corrected one (sky and sigma over
the live frame only), since 24 of the 113 training masters carry a wide absent ring that nebula_rows.py reads as sky.
Reads only; writes the one tsv.
"""
import argparse, os, sys
import numpy as np
from astropy.io import fits
from scipy.ndimage import median_filter

sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
sys.path.insert(0, machine_path("experiments") + "/explore/reg")
import nebula_rows as NR

BLOCK, FILTER, NEBULA_SIGMA, BORDER = 8, 7, 20.0, 32
EDGES = [20, 50, 100, 200, 500, 1000, 2000, 5000, 1e9]


def curve(args):
    label, master, plate = args
    try:
        import ctypes
        ctypes.windll.kernel32.SetPriorityClass(ctypes.windll.kernel32.GetCurrentProcess(), 0x00004000)  # below normal
    except Exception:
        pass
    try:
        inp, out = NR.luminance(master), NR.luminance(plate)
        if inp.shape != out.shape:
            return label, f"shape {out.shape} vs {inp.shape}", None
        finite = np.isfinite(inp) & np.isfinite(out)
        inp, out = np.nan_to_num(inp), np.nan_to_num(out)
        live = finite & (inp != 0.0)
        h, w = inp.shape
        valid = live.copy()
        valid[:BORDER] = valid[-BORDER:] = False; valid[:, :BORDER] = valid[:, -BORDER:] = False
        rows_ = inp[::4]; both = live[::4][:, 1:] & live[::4][:, :-1]
        sig = 1.4826 * float(np.median(np.abs(np.diff(rows_, axis=1))[both])) / np.sqrt(2)
        bh, bw = h // BLOCK, w // BLOCK
        blocks = np.median(inp[:bh * BLOCK, :bw * BLOCK].reshape(bh, BLOCK, bw, BLOCK).transpose(0, 2, 1, 3).reshape(bh, bw, -1), axis=2)
        blive = live[:bh * BLOCK, :bw * BLOCK].reshape(bh, BLOCK, bw, BLOCK).all(axis=(1, 3))
        small = median_filter(blocks, FILTER)
        big = np.zeros_like(inp); big[:bh * BLOCK, :bw * BLOCK] = np.repeat(np.repeat(small, BLOCK, 0), BLOCK, 1)
        sky = float(np.percentile(small[blive], 5))
        level = (big - sky) / sig
        neb = valid & (level > NEBULA_SIGMA)
        n = int(neb.sum())
        ring = 100.0 * (1.0 - live.mean())
        r = {"sigma": sig, "sky": sky, "ring_pct": ring, "nebula_px": n, "nebula_share": 100.0 * n / max(1, valid.sum()), "bins": []}
        if n < 2000:
            return label, None, r
        broad = np.clip(median_filter(inp - out, 9) - sig / 3, 0, None) / sig
        cut = np.percentile(big[neb], 90)
        bright = neb & (big >= cut)
        r["broad"] = float(broad[neb].mean()); r["broad_bright"] = float(broad[bright].mean())
        r["level_med"] = float(np.median(level[neb])); r["level_bright"] = float(level[bright].mean())
        r["level_max"] = float(level[neb].max())
        for lo, hi in zip(EDGES[:-1], EDGES[1:]):
            m = neb & (level >= lo) & (level < hi)
            k = int(m.sum())
            r["bins"].append((lo, k, float(broad[m].sum()) if k else 0.0, float(level[m].sum()) if k else 0.0))
        return label, None, r
    except Exception as e:  # one unreadable pair must not lose the rest
        return label, f"{type(e).__name__}: {e}", None


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("out"); p.add_argument("pairs", nargs="*"); p.add_argument("--jobs", type=int, default=6)
    p.add_argument("--list", help="a file of <label><tab><master><tab><starless> lines, in place of the pairs")
    a = p.parse_args()
    work = [tuple(q.split("=", 2)) for q in a.pairs]
    if a.list:
        work += [tuple(l.rstrip("\n").split("\t")) for l in open(a.list, encoding="utf-8") if l.strip()]
    from multiprocessing import Pool
    with Pool(a.jobs) as pool, open(a.out, "w", encoding="utf-8", newline="\n") as f:
        f.write("label\tsigma\tring_pct\tnebula_px\tnebula_share\tbroad\tbroad_bright\tlevel_med\tlevel_bright\tlevel_max\t"
                + "\t".join(f"n{e}\tb{e}\tl{e}" for e in EDGES[:-1]) + "\n")
        for label, err, r in pool.imap_unordered(curve, work):
            if err:
                print(f"FAILED {label}: {err}", flush=True); continue
            cells = [label, f"{r['sigma']:.6g}", f"{r['ring_pct']:.1f}", str(r["nebula_px"]), f"{r['nebula_share']:.2f}"]
            if r["bins"]:
                cells += [f"{r[k]:.3f}" for k in ("broad", "broad_bright", "level_med", "level_bright", "level_max")]
                for lo, k, b, l in r["bins"]:
                    cells += [str(k), f"{b:.1f}", f"{l:.1f}"]
            f.write("\t".join(cells) + "\n"); f.flush()
            print(f"{label}: nebula {r['nebula_share']:.1f} %" + (f", broad {r['broad']:.2f} (brightest tenth {r['broad_bright']:.2f})" if r["bins"] else ", none"), flush=True)
