"""Look at a teacher cache's loss mask (docs/plans/star-remover-training.md, "The teacher pairs' mask in our own code", #2738).

The mask itself is built by `tianwen dataset teacher-mask`, which writes <keep.u8> ([cells, draws, 256, 256] uint8, 1 =
counted in the loss) and <keep.u8>.json. This script only draws 1:1 sheets of the cells of the named sessions that have
pixels left out (inside the 16 px border, where the stats count): input | target | input with the left-out pixels tinted red.

    python -I teacher_mask_look.py --cache <teacher cache> --keep <keep.u8> --look <session substring> [...] --look-out <dir>
"""
import argparse
import json
import os

import numpy as np
from PIL import Image, ImageDraw

TILE = 256
BORDER = 16


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--cache", required=True)
    ap.add_argument("--keep", required=True, help="the keep.u8 that `tianwen dataset teacher-mask` wrote")
    ap.add_argument("--look", nargs="+", required=True, help="case-insensitive session substrings")
    ap.add_argument("--look-out", required=True)
    a = ap.parse_args()

    meta = json.load(open(os.path.join(a.cache, "meta.json"), encoding="utf-8"))
    cells, slots, channels = int(meta["cells"]), int(meta.get("slots", 9)), int(meta.get("channels", 3))
    side = json.load(open(a.keep + ".json", encoding="utf-8"))
    if int(side["cells"]) != cells:
        raise SystemExit(f"{a.keep}: {side['cells']} cells, the cache has {cells}")
    draws = int(side["draws"])
    tiles = np.memmap(os.path.join(a.cache, "tiles.f16"), dtype=np.float16, mode="r", shape=(cells, slots, channels, TILE, TILE))
    keep = np.memmap(a.keep, dtype=np.uint8, mode="r", shape=(cells, draws, TILE, TILE))

    os.makedirs(a.look_out, exist_ok=True)
    b = BORDER
    n = 0
    for i, (session, cx, cy) in enumerate(meta["keys"]):
        if not any(t.lower() in session.lower() for t in a.look):
            continue
        off = keep[i, 0] == 0
        if not off[b:-b, b:-b].any():
            continue
        inp = np.asarray(tiles[i, 1], dtype=np.float32)
        tgt = np.asarray(tiles[i, 0], dtype=np.float32)
        rgb = lambda t: (255 * np.clip(t if t.shape[0] == 3 else np.repeat(t[:1], 3, 0), 0, 1)).transpose(1, 2, 0).astype(np.uint8)
        tint = rgb(inp).astype(np.float32)
        tint[off] = 0.55 * tint[off] + 0.45 * np.array([255, 40, 40])
        sheet = Image.new("RGB", (3 * TILE + 8, TILE + 16), (30, 30, 30))
        for j, im in enumerate((rgb(inp), rgb(tgt), tint.astype(np.uint8))):
            sheet.paste(Image.fromarray(im), (j * (TILE + 4), 16))
        ImageDraw.Draw(sheet).text((4, 2), f"{session.split('|')[0][-38:]} x{cx} y{cy}: input | target | left out (red)", fill=(255, 255, 0))
        sheet.save(os.path.join(a.look_out, f"look-{n:02d}.png"))
        n += 1
    print(f"{n} look sheets in {a.look_out}")


if __name__ == "__main__":
    main()
