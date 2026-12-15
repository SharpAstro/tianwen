"""The review of R5a: is a training master's bright core inside the cells the net was trained on?

    python -I core_cover.py

For each master of the judge check (cores-pairs.tsv, the teacher's rows): neb_curve.py's own level map (the nebula's
level over the sky in pixel sigmas, 8 px blocks), and per level bin the pixels of it that lie inside the union of that
session's cells in the teacher's export (256 px cells at CellX, CellY of degradations.jsonl; the interior the trainer
scores, 16 px rim dropped). The cell grid's orientation is checked first on one cell (the stretched tile against the
master's crop, as stored and flipped). Reads only."""
import json, os, sys
import numpy as np
from scipy.ndimage import median_filter

sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
sys.path.insert(0, machine_path("experiments") + "/explore/reg")
import nebula_rows as NR

HERE = os.path.dirname(os.path.abspath(__file__))
EXPORT = machine_path("rounds") + "/r3-train-teach1/teach1"
BLOCK, FILTER, RIM = 8, 7, 16
EDGES = [20, 50, 100, 200, 500, 1000, 2000, 5000, 1e9]


def level_map(inp):
    live = np.isfinite(inp) & (inp != 0.0)
    inp = np.nan_to_num(inp)
    h, w = inp.shape
    rows_ = inp[::4]; both = live[::4][:, 1:] & live[::4][:, :-1]
    sig = 1.4826 * float(np.median(np.abs(np.diff(rows_, axis=1))[both])) / np.sqrt(2)
    bh, bw = h // BLOCK, w // BLOCK
    blocks = np.median(inp[:bh * BLOCK, :bw * BLOCK].reshape(bh, BLOCK, bw, BLOCK).transpose(0, 2, 1, 3).reshape(bh, bw, -1), axis=2)
    blive = live[:bh * BLOCK, :bw * BLOCK].reshape(bh, BLOCK, bw, BLOCK).all(axis=(1, 3))
    small = median_filter(blocks, FILTER)
    big = np.zeros_like(inp); big[:bh * BLOCK, :bw * BLOCK] = np.repeat(np.repeat(small, BLOCK, 0), BLOCK, 1)
    sky = float(np.percentile(small[blive], 5))
    valid = live.copy(); valid[:32] = valid[-32:] = False; valid[:, :32] = valid[:, -32:] = False
    return (big - sky) / sig, valid


if __name__ == "__main__":
    cells = {}
    for line in open(os.path.join(EXPORT, "degradations.jsonl"), encoding="utf-8"):
        d = json.loads(line)
        slug = d["SessionId"].replace("/", "_").replace("|", "_")
        cells.setdefault(slug, []).append((d["CellX"], d["CellY"], d["Tile"]))
    pairs = [l.rstrip("\n").split("\t") for l in open(os.path.join(HERE, "cores-pairs.tsv"), encoding="utf-8") if l.startswith("teacher|")]
    for label, master, _ in pairs:
        tag = label.split("|", 1)[1]
        slug = os.path.splitext(os.path.basename(master))[0]
        mine = cells.get(slug)
        if not mine:
            hits = [s for s in cells if s.startswith(slug[:60])]
            print(f"{tag}: no cells under {slug} (near: {hits[:2]})"); continue
        inp = NR.luminance(master)
        level, valid = level_map(inp)
        h, w = inp.shape
        # orientation: the first cell's stored tile against the master's crop, as stored and with the rows flipped
        cx, cy, tile = mine[0]
        t = np.fromfile(os.path.join(EXPORT, tile), dtype=np.float16).astype(np.float32)
        ch = t.size // (256 * 256)
        t = t.reshape(ch, 256, 256).mean(axis=0)
        a = np.nan_to_num(inp[cy:cy + 256, cx:cx + 256]); b = np.nan_to_num(inp[::-1][cy:cy + 256, cx:cx + 256])
        ca = float(np.corrcoef(np.argsort(np.argsort(a.ravel())), np.argsort(np.argsort(t.ravel())))[0, 1]) if a.shape == (256, 256) else float("nan")
        cb = float(np.corrcoef(np.argsort(np.argsort(b.ravel())), np.argsort(np.argsort(t.ravel())))[0, 1]) if b.shape == (256, 256) else float("nan")
        flip = cb > ca
        inside = np.zeros((h, w), bool)
        for x, y, _ in mine:
            yy = (h - y - 256) if flip else y
            inside[yy + RIM:yy + 256 - RIM, x + RIM:x + 256 - RIM] = True
        out = []
        for lo, hi in zip(EDGES[:-1], EDGES[1:]):
            m = valid & (level >= lo) & (level < hi)
            k = int(m.sum())
            if k:
                out.append(f"{lo}+: {int((m & inside).sum())} of {k}")
        print(f"{tag}: {len(mine)} cells, frame {w}x{h}, rank correlation of cell 0 with the master's crop {ca:.3f} as stored and {cb:.3f} flipped; "
              f"pixels inside the cells' interiors by level: " + "; ".join(out), flush=True)
