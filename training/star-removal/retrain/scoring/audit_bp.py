"""Fork B (2026-11-19): are the faint stars our removers leave on bright nebula inside what training shows?

One space for both sides, in the STRETCHED domain the model sees (the master's own MTF stretch, sky median at 0.25):
  B  the local level under a star: the 15 px median of the starless image there
  N  the local noise: 1.4826 * the 15 px median of |horizontal neighbour difference| of the starless image / sqrt 2
  A  the star's peak in (input - starless), luminance
  contrast = A / N.
Training: the export's tiles, input `_degNNN.f16` less target `_master.f16` (they share the noise, so the difference is the
drawn stars alone). Real: the master less StarXTerminator's starless image in a 300 px box on a core, and for each star
found there the share of its peak our model's starless image still holds (over half = left).

    python -I audit.py train <export tiles dir> <label> [cells per session]
    python -I audit_bp.py real <out dir> <plate folder under the whole-master root>=<label> [...]
Results append to <rounds>/fork-b/audit.txt and are kept as .npz beside it.
"""
import json, os, random, sys
import numpy as np
from scipy.ndimage import maximum_filter, median_filter, uniform_filter

sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
OUT = sys.argv[2] if len(sys.argv) > 2 and sys.argv[1] == "real" else machine_path("experiments") + "/explore/r4g"
TAGS = [tuple(a.split("=", 1)) for a in sys.argv[3:]] if len(sys.argv) > 3 and sys.argv[1] == "real" else []
B_EDGES = [0.0, 0.2, 0.3, 0.4, 0.5, 0.6, 0.75, 1.01]
C_EDGES = [1, 3, 5, 10, 30, 1e9]
TARGET_MEDIAN = 0.25


def say(s):
    print(s, flush=True)
    open(f"{OUT}/audit.txt", "a", encoding="utf-8").write(s + "\n")


def lum(a):
    return a if a.ndim == 2 else a.mean(axis=0)


def maps(starless):
    """(B, N) of a stretched starless luminance plane."""
    b = median_filter(starless, 15)
    d = np.abs(np.diff(starless, axis=1)); d = np.concatenate([d, d[:, -1:]], axis=1)
    n = 1.4826 * median_filter(d, 15) / np.sqrt(2)
    return b, np.maximum(n, 1e-6)


def stars(inp, starless, floor):
    """Peaks of (inp - starless) over `floor` local sigmas: rows of (y, x, A, B, N)."""
    s = inp - starless
    b, n = maps(starless)
    pk = (s == maximum_filter(s, 5)) & (s > floor * n)
    pk[:8] = pk[-8:] = False; pk[:, :8] = pk[:, -8:] = False
    y, x = np.nonzero(pk)
    return np.stack([y, x, s[y, x], b[y, x], n[y, x]], axis=1), b


def table(rows, title, extra=None):
    """A count per (level, contrast) bin; `extra` a boolean per star whose share is printed beside the count."""
    say(title)
    say("  level B \\ contrast A/N  " + "".join(f"{('%g-%g' % (lo, hi)) if hi < 1e8 else ('%g+' % lo):>14s}" for lo, hi in zip(C_EDGES[:-1], C_EDGES[1:])))
    c = rows[:, 2] / rows[:, 4]
    for lo, hi in zip(B_EDGES[:-1], B_EDGES[1:]):
        line = f"  {lo:4.2f}-{min(hi, 1):4.2f}              "
        for clo, chi in zip(C_EDGES[:-1], C_EDGES[1:]):
            m = (rows[:, 3] >= lo) & (rows[:, 3] < hi) & (c >= clo) & (c < chi)
            line += f"{int(m.sum()):8d}" + (f" ({100 * extra[m].mean():3.0f}%)" if extra is not None and m.any() else "      " if extra is not None else "      ")
        say(line)


def train(tiles_dir, label, per_session=3):
    random.seed(7)
    rows, levels, n_tiles = [], [], 0
    for sess in sorted(os.listdir(tiles_dir)):
        d = f"{tiles_dir}/{sess}"
        cells = sorted({"_".join(f.split("_")[:2]) for f in os.listdir(d) if f.endswith("_master.f16")})
        for cell in random.sample(cells, min(per_session, len(cells))):
            draw = random.randrange(4)
            try:
                t = lum(np.fromfile(f"{d}/{cell}_master.f16", np.float16).astype(np.float32).reshape(-1, 256, 256))
                i = lum(np.fromfile(f"{d}/{cell}_deg{draw:03d}.f16", np.float16).astype(np.float32).reshape(-1, 256, 256))
            except (OSError, ValueError):
                continue
            r, b = stars(i, t, 1.0)
            rows.append(r); levels.append(b[::8, ::8].ravel()); n_tiles += 1
    rows = np.concatenate(rows); levels = np.concatenate(levels)
    np.savez(f"{OUT}/train-{label}.npz", rows=rows, levels=levels, tiles=n_tiles)
    say(f"\n=== TRAINING {label}: {n_tiles} tiles, {len(rows)} drawn-star peaks over 1 local sigma ({len(rows) / n_tiles:.0f} a tile)")
    say("  tile area by level B: " + ", ".join(f"{lo:.2f}-{min(hi, 1):.2f} {100 * ((levels >= lo) & (levels < hi)).mean():.2f}%" for lo, hi in zip(B_EDGES[:-1], B_EDGES[1:])))
    say("  level B percentiles of the tile area 50/90/99/99.9: " + " / ".join(f"{np.percentile(levels, p):.3f}" for p in (50, 90, 99, 99.9)))
    table(rows, f"  stars per (level, contrast) bin over {n_tiles} tiles:")
    c = rows[:, 2] / rows[:, 4]
    faint = (c >= 3) & (c < 10)
    say(f"  faint stars (contrast 3 to 10): {faint.sum()} ({faint.sum() / n_tiles:.1f} a tile); of them on B >= 0.4: {100 * (rows[faint, 3] >= 0.4).mean():.2f} %, "
        f"on B >= 0.5: {100 * (rows[faint, 3] >= 0.5).mean():.2f} %, on B >= 0.6: {100 * (rows[faint, 3] >= 0.6).mean():.3f} %")
    for lo in (0.4, 0.5, 0.6):
        area = (levels >= lo).mean() * n_tiles * 65536
        m = faint & (rows[:, 3] >= lo)
        say(f"  on B >= {lo}: {m.sum()} faint stars over {area / 1e6:.2f} Mpx of such background = {m.sum() / max(area, 1) * 1e4:.2f} per 100x100 px; "
            f"all stars over contrast 3 there: {((c >= 3) & (rows[:, 3] >= lo)).sum()}")


def real():
    from astropy.io import fits
    sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training/star-removal"))
    cfg = json.load(open(machine_path("scratch") + "/whole-blend3-scorecard.json"))
    W = machine_path("scratch") + "/f2-whole-master"
    mtf = lambda beta, x: (beta - 1.0) * np.clip(x, 0, 1) / ((2.0 * beta - 1.0) * np.clip(x, 0, 1) - beta)
    for name, y, x, title in (("sag", 1337, 1929, "the Lagoon core"), ("tarantula", 1516, 1456, "30 Doradus")):
        m = np.asarray(fits.getdata(cfg["masters"][name]), np.float64)
        m3 = m[None] if m.ndim == 2 else m[:3]
        div = float(np.nanmax(m3))
        # The runner's rule (glow_ring.stretch_params): per channel, min and the midtones balance that puts the median at 0.25.
        par = []
        for p in m3:
            cov = np.isfinite(p) & (p != 0)
            u = p / div; mn = float(u[cov].min()); med = float(np.median(u[cov] - mn))
            par.append((mn, med * (TARGET_MEDIAN - 1.0) / (TARGET_MEDIAN * (2.0 * med - 1.0) - med)))
        H, PAD = 150, 24
        sl = (slice(y - H - PAD, y + H + PAD), slice(x - H - PAD, x + H + PAD))

        def st(path):
            a = np.asarray(fits.getdata(path), np.float64); a = a[None] if a.ndim == 2 else a[:3]
            return np.mean([mtf(par[c][1], np.clip(a[c][sl] / div - par[c][0], 0, None)) for c in range(a.shape[0])], axis=0).astype(np.float32)
        inp = st(cfg["masters"][name]); sxt = st(f"{W}/w-sxt/{name}_starless.fits")
        rows, b = stars(inp, sxt, 3.0)
        keep = (rows[:, 0] >= PAD) & (rows[:, 0] < 2 * H + PAD) & (rows[:, 1] >= PAD) & (rows[:, 1] < 2 * H + PAD)
        rows = rows[keep]
        yy, xx = rows[:, 0].astype(int), rows[:, 1].astype(int)
        c = rows[:, 2] / rows[:, 4]
        say(f"\n=== REAL {title} ({name}, x {x}, y {y}, 300 px): {len(rows)} stars over 3 local sigma in (input - StarXTerminator)")
        inner = b[PAD:-PAD, PAD:-PAD]
        say("  box area by level B: " + ", ".join(f"{lo:.2f}-{min(hi, 1):.2f} {100 * ((inner >= lo) & (inner < hi)).mean():.1f}%" for lo, hi in zip(B_EDGES[:-1], B_EDGES[1:])))
        say("  level B under the stars 10/50/90 %: " + " / ".join(f"{np.percentile(rows[:, 3], p):.3f}" for p in (10, 50, 90))
            + "; local noise N 10/50/90 %: " + " / ".join(f"{np.percentile(rows[:, 4], p):.4f}" for p in (10, 50, 90))
            + "; peak A 10/50/90 %: " + " / ".join(f"{np.percentile(rows[:, 2], p):.4f}" for p in (10, 50, 90)))
        left = {}
        for tag, lab in TAGS:
            ours = st(f"{W}/{tag}/{name}_starless.fits")
            res = maximum_filter(ours - sxt, 3)[yy, xx] / rows[:, 2]
            left[lab] = res > 0.5
            faint = (c >= 3) & (c < 10); mid = (c >= 10) & (c < 30); hi = c >= 30
            say(f"  {lab} as trained leaves (over half the peak): faint 3-10 {100 * left[lab][faint].mean():.0f} % of {faint.sum()}, 10-30 {100 * left[lab][mid].mean():.0f} % of {mid.sum()}, "
                f"30+ {100 * left[lab][hi].mean():.0f} % of {hi.sum()}; residue over a fifth: faint {100 * (res[faint] > 0.2).mean():.0f} %, 10-30 {100 * (res[mid] > 0.2).mean():.0f} %")
        for lab in left:
            table(rows, f"  stars per (level, contrast) bin, with the share {lab} leaves:", left[lab])
        np.savez(f"{OUT}/real-{name}.npz", rows=rows, **{f"left_{k}": v for k, v in left.items()})


if __name__ == "__main__":
    if sys.argv[1] == "train":
        train(sys.argv[2], sys.argv[3], int(sys.argv[4]) if len(sys.argv) > 4 else 3)
    else:
        real()
