"""An arm's read, the look that comes before the rows (r4e_look.py made general, 2026-11-20): cores, bright nebula, a
crowded field and a bright star at 1:1 (300 px crops shown at 2x), every picture of a region on one stretch (black from
the StarXTerminator crop, white from the input crop). Columns: input, StarXTerminator, R4d as trained, the arm as
trained, R4d through the product's chain, the arm through the product's chain (protection without the stars, floor5).
    python -I arm_look.py <model> <short label> <sheet name> <master> <y> <x> <label> [<master> <y> <x> <label>]...
Writes <rounds>/r4-look/<model>-look-<sheet name>.png."""
import json, sys
import numpy as np
from astropy.io import fits
from PIL import Image, ImageDraw

import os
sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
W = machine_path("scratch") + "/f2-whole-master"; OUT = machine_path("rounds") + "/r4-look"
cfg = json.load(open(machine_path("scratch") + "/whole-blend3-scorecard.json"))
H, Z = 150, 2
M, LAB, name_ = sys.argv[1], sys.argv[2], sys.argv[3]
B = "r4d_synth29_s0"
COLS = [("input", None), ("StarXTerminator", "w-sxt/{n}_starless.fits"), ("R4d as trained", f"w-{B}/{{n}}_starless.fits"),
        (f"{LAB} as trained", f"w-{M}/{{n}}_starless.fits"), ("R4d through the chain", f"w-{B}-pcs+floor5/{{n}}_starless.post.fits"),
        (f"{LAB} through the chain", f"w-{M}-pcs+floor5/{{n}}_starless.post.fits")]
args = sys.argv[4:]
spots = [(args[i], int(args[i + 1]), int(args[i + 2]), args[i + 3]) for i in range(0, len(args), 4)]


def crop(path, y, x):
    with fits.open(path, memmap=True) as f:
        a = f[0].data; a = a[None] if a.ndim == 2 else a[:3]
        a = np.nan_to_num(np.asarray(a[:, y - H:y + H, x - H:x + H], np.float32))
        return np.repeat(a, 3, axis=0) if a.shape[0] == 1 else a


S = 2 * H * Z
sheet = Image.new("RGB", (len(COLS) * (S + 6) + 6, len(spots) * (S + 26) + 6), (20, 20, 20)); dr = ImageDraw.Draw(sheet)
for r, (n, y, x, label) in enumerate(spots):
    crops = [crop(cfg["masters"][n] if rel is None else f"{W}/" + rel.format(n=n), y, x) for _, rel in COLS]
    lo = np.percentile(crops[1].reshape(3, -1), 1, axis=1); hi = np.maximum(np.percentile(crops[0].reshape(3, -1), 99.7, axis=1), lo + 1e-6)
    for c, ((title, _), v) in enumerate(zip(COLS, crops)):
        t = np.clip((v - lo[:, None, None]) / (hi - lo)[:, None, None], 0, 1)
        im = Image.fromarray((255 * np.arcsinh(t * 30) / np.arcsinh(30)).astype(np.uint8).transpose(1, 2, 0)).resize((S, S), Image.NEAREST)
        sheet.paste(im, (6 + c * (S + 6), 24 + r * (S + 26))); dr.text((6 + c * (S + 6), 8 + r * (S + 26)), f"{label} ({x},{y}): {title}", fill=(230, 230, 230))
out = f"{OUT}/{M}-look-{name_}.png"; sheet.save(out); print("wrote", out, sheet.size)
