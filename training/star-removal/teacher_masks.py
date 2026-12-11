"""R14 (docs/plans/star-remover-training.md, "R14: the teacher's galaxies masked, and losses that see digs and large
structure"): the loss masks of a real-pair teacher cache, packed apart from it for the trainer's --extra-keep with
--extra-loss-mask, so the cache another run reads is never written to.

Investigators 1 and 3 (2026-12-09, D:/temp/tianwen-scratch/investigate/ngc1365 and truth) read what the teacher's targets
teach wrongly where no other cell teaches the right thing:
  - a catalogued galaxy beyond its nucleus: the target keeps a round blob at each listed nucleus and takes the body, the
    bar, the arms and the knots (M83 2023-05-15: 94 / 74 / 62 / 55 / 45 % taken at 0-4 / 4-8 / 8-16 / 16-32 / 32-64 px);
  - the biggest stars: their targets keep a median 13 % of the light at 0-8 px and 55 % at 22-70 px, spikes included.
Neither can be made right without another target, so both are left out of the loss: a pixel there teaches nothing,
where now it teaches the wrong thing.

What is left out (0 in the mask), per cell:
  - inside every catalogued galaxy's ellipse (tianwen dataset galaxy-nuclei --ellipses-out: the catalogue's 25 B-mag
    isophote through the master's WCS) up to --max-semi-px in semi-major axis (past it the galaxy is the frame resolved into
    stars, the Magellanic Clouds), grown --galaxy-scale times, its semi-axes at least --min-semi-px, except within
    --nucleus-keep-px of a listed nucleus inside it (the export put that nucleus back, so there the target is right; the
    put-back reaches at least GalaxyNuclei.MinRadiusPx, 8 px, so a disc of 8 never reaches past it);
  - within 20 + 6 r px of every star whose clipped top (the input's brightest channel at --top-level or over, one
    connected region) has an equivalent radius r of --top-radius px or more.
Everything else counts (1): the teacher's every other star still teaches its removal.

    python -I teacher_masks.py --cache <teacher cache> --ellipses <ellipses.tsv> --nuclei <list.tsv> [...] --out <keep.u8>
                               [--look <session substring> ...] [--look-out <dir>]

Writes <keep.u8> ([cells, 1, 256, 256] uint8 in the cache's cell order) and <keep.u8>.json (its cells, draws and the
cache's keys digest, which the trainer checks), and prints what was left out. --look draws 1:1 sheets of the cells of the
named sessions holding a galaxy: input | target | input with the left-out pixels tinted.
"""
import argparse
import json
import math
import os
import sys

import numpy as np
from scipy.ndimage import label

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
import n2n_smoke as N  # noqa: E402  (keys_digest, BORDER: one definition with the trainer)

TILE = 256


def read_ellipses(path):
    """session -> [(name, x, y, a, b, angle_rad)] from tianwen dataset galaxy-nuclei --ellipses-out."""
    out = {}
    for line in open(path, encoding="utf-8"):
        if not line.strip() or line.startswith("#"):
            continue
        p = line.rstrip("\n").split("\t")
        if len(p) != 8:
            raise SystemExit(f"{path}: expected 8 columns, got {line!r}")
        out.setdefault(p[0], []).append((p[1], float(p[2]), float(p[3]), float(p[4]), float(p[5]), math.radians(float(p[6]))))
    return out


def read_nuclei(paths):
    """session -> [(name, x, y)] from one or more nuclei lists (tianwen dataset galaxy-nuclei --out)."""
    out = {}
    for path in paths:
        for line in open(path, encoding="utf-8"):
            if not line.strip() or line.startswith("#"):
                continue
            p = line.rstrip("\n").split("\t")
            out.setdefault(p[0], []).append((p[1], int(p[2]), int(p[3])))
    return out


def inside(ex, ey, a, b, ang, px, py):
    """GalaxyNuclei.Inside's rule on arrays: frame pixels (px, py) inside the ellipse."""
    c, s = math.cos(ang), math.sin(ang)
    dx, dy = px - ex, py - ey
    u = (dx * c + dy * s) / a
    v = (-dx * s + dy * c) / b
    return u * u + v * v <= 1.0


def galaxy_mask(cx, cy, ellipses, nuclei, scale, min_semi, keep_px, max_semi):
    """The cell's pixels inside a grown ellipse less the discs about the listed nuclei in it: [TILE, TILE] bool, and the
    names of the galaxies that reach the cell. A galaxy whose semi-major axis passes `max_semi` px is left alone: at the
    training scales it is the frame itself resolved into stars (the Magellanic Clouds, 2,700 to 5,700 px), whose targets
    take real stars, as they should."""
    yy, xx = np.mgrid[cy:cy + TILE, cx:cx + TILE].astype(np.float64)
    out = np.zeros((TILE, TILE), dtype=bool)
    names = []
    for name, ex, ey, a, b, ang in ellipses:
        if a > max_semi:
            continue
        a2, b2 = max(a * scale, min_semi), max(b * scale, min_semi)
        if ex + a2 < cx or ex - a2 >= cx + TILE or ey + a2 < cy or ey - a2 >= cy + TILE:
            continue
        m = inside(ex, ey, a2, b2, ang, xx, yy)
        if not m.any():
            continue
        names.append(name)
        for _, nx, ny in nuclei:
            if inside(ex, ey, a2, b2, ang, float(nx), float(ny)):
                m &= (xx - nx) ** 2 + (yy - ny) ** 2 > keep_px * keep_px
        out |= m
    return out, names


def star_mask(inp, level, top_radius, reach0, reach_per):
    """The cell's pixels within reach0 + reach_per * r of each clipped top of equivalent radius r >= top_radius: [TILE, TILE]
    bool, and the tops' radii."""
    top = inp.max(axis=0) >= level
    out = np.zeros((TILE, TILE), dtype=bool)
    radii = []
    if top.sum() < math.pi * top_radius * top_radius:
        return out, radii
    lab, k = label(top)
    if k == 0:
        return out, radii
    sizes = np.bincount(lab.ravel())[1:]
    yy, xx = np.mgrid[:TILE, :TILE]
    for j in np.nonzero(sizes >= math.pi * top_radius * top_radius)[0]:
        ys, xs = np.nonzero(lab == j + 1)
        r = math.sqrt(sizes[j] / math.pi)
        reach = reach0 + reach_per * r
        out |= (xx - xs.mean()) ** 2 + (yy - ys.mean()) ** 2 <= reach * reach
        radii.append(r)
    return out, radii


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--cache", required=True)
    ap.add_argument("--ellipses", required=True)
    ap.add_argument("--nuclei", nargs="*", default=[])
    ap.add_argument("--out", required=True)
    ap.add_argument("--galaxy-scale", type=float, default=1.25)
    ap.add_argument("--min-semi-px", type=float, default=16.0)
    ap.add_argument("--nucleus-keep-px", type=float, default=8.0)
    ap.add_argument("--max-semi-px", type=float, default=1000.0,
                    help="a galaxy whose semi-major axis passes this is the frame resolved into stars and is left alone")
    ap.add_argument("--top-level", type=float, default=0.95)
    ap.add_argument("--top-radius", type=float, default=8.0)
    ap.add_argument("--star-reach", default="20,6", help="reach0,reach_per: the disc about a top of radius r is reach0 + reach_per * r")
    ap.add_argument("--look", nargs="*", default=[])
    ap.add_argument("--look-out", default=None)
    a = ap.parse_args()
    reach0, reach_per = (float(v) for v in a.star_reach.split(","))

    meta = json.load(open(os.path.join(a.cache, "meta.json"), encoding="utf-8"))
    cells, draws, slots = int(meta["cells"]), int(meta.get("draws", 1)), int(meta.get("slots", N.SLOTS_SUBS_ONLY))
    channels = int(meta.get("channels", 3))
    tiles = np.memmap(os.path.join(a.cache, "tiles.f16"), dtype=np.float16, mode="r", shape=(cells, slots, channels, TILE, TILE))
    ellipses, nuclei = read_ellipses(a.ellipses), read_nuclei(a.nuclei)
    keys = [tuple(k) for k in meta["keys"]]
    n_train = int(meta["train_cells"])

    keep = np.memmap(a.out, dtype=np.uint8, mode="w+", shape=(cells, draws, TILE, TILE))
    b = N.BORDER
    inner = (TILE - 2 * b) ** 2
    stats = {"galaxy_cells": 0, "galaxy_train_cells": 0, "galaxy_px": 0, "star_cells": 0, "star_train_cells": 0, "star_px": 0,
             "any_px": 0, "any_train_px": 0}
    galaxies_seen, look_cells = set(), []
    for i, (session, cx, cy) in enumerate(keys):
        m = np.zeros((TILE, TILE), dtype=bool)
        g, names = galaxy_mask(int(cx), int(cy), ellipses.get(session, []), nuclei.get(session, []),
                               a.galaxy_scale, a.min_semi_px, a.nucleus_keep_px, a.max_semi_px)
        inp = np.asarray(tiles[i, 1], dtype=np.float32)
        s, radii = star_mask(inp, a.top_level, a.top_radius, reach0, reach_per)
        m = g | s
        gi, si, mi = int(g[b:-b, b:-b].sum()), int(s[b:-b, b:-b].sum()), int(m[b:-b, b:-b].sum())
        if gi:
            stats["galaxy_cells"] += 1
            stats["galaxy_train_cells"] += int(i < n_train)
            stats["galaxy_px"] += gi
            galaxies_seen.update((session, n) for n in names)
            if any(t.lower() in session.lower() for t in a.look):
                look_cells.append((i, session, cx, cy, names))
        if si:
            stats["star_cells"] += 1
            stats["star_train_cells"] += int(i < n_train)
            stats["star_px"] += si
        stats["any_px"] += mi
        stats["any_train_px"] += mi if i < n_train else 0
        keep[i, :] = (~m).astype(np.uint8)
        if (i + 1) % 500 == 0:
            print(f"  {i + 1}/{cells} cells", flush=True)
    keep.flush()
    side = {"cells": cells, "draws": draws, "keys_sha256": N.keys_digest(meta), "cache": os.path.basename(os.path.normpath(a.cache)),
            "rule": {k: getattr(a, k) for k in ("galaxy_scale", "min_semi_px", "nucleus_keep_px", "max_semi_px", "top_level",
                                                "top_radius", "star_reach")},
            "ellipses": a.ellipses, "nuclei": a.nuclei, **stats}
    with open(a.out + ".json", "w", encoding="utf-8") as fh:
        json.dump(side, fh, indent=1)
    print(f"{cells} cells ({n_train} training): galaxies reach {stats['galaxy_cells']} ({stats['galaxy_train_cells']} training), "
          f"{len(galaxies_seen)} galaxy-sessions, {stats['galaxy_px']} px inside the rim; big stars in {stats['star_cells']} "
          f"({stats['star_train_cells']} training), {stats['star_px']} px; left out {stats['any_px']} px of {cells * inner} "
          f"({100.0 * stats['any_px'] / (cells * inner):.3f} %), training cells {stats['any_train_px']} px "
          f"({100.0 * stats['any_train_px'] / (n_train * inner):.3f} % of theirs)")
    print(f"written {a.out} and {a.out}.json")

    if look_cells and a.look_out:
        from PIL import Image, ImageDraw
        os.makedirs(a.look_out, exist_ok=True)
        for k, (i, session, cx, cy, names) in enumerate(look_cells):
            inp = np.asarray(tiles[i, 1], dtype=np.float32)
            tgt = np.asarray(tiles[i, 0], dtype=np.float32)
            rgb = lambda t: (255 * np.clip(t if t.shape[0] == 3 else np.repeat(t[:1], 3, 0), 0, 1)).transpose(1, 2, 0).astype(np.uint8)
            tint = rgb(inp).astype(np.float32)
            off = keep[i, 0] == 0
            tint[off] = 0.55 * tint[off] + 0.45 * np.array([255, 40, 40])
            sheet = Image.new("RGB", (3 * TILE + 8, TILE + 16), (30, 30, 30))
            for j, im in enumerate((rgb(inp), rgb(tgt), tint.astype(np.uint8))):
                sheet.paste(Image.fromarray(im), (j * (TILE + 4), 16))
            ImageDraw.Draw(sheet).text((4, 2), f"{session.split('|')[0][-38:]} x{cx} y{cy} {','.join(names)}: input | target | left out (red)",
                                       fill=(255, 255, 0))
            sheet.save(os.path.join(a.look_out, f"look-{k:02d}.png"))
        print(f"{len(look_cells)} look sheets in {a.look_out}")


if __name__ == "__main__":
    main()
