"""Two arms' seeds side by side at 1:1 (arm_look.py's crops and stretch, with any columns): 300 px crops shown at 2x,
every picture of a region on one stretch (black from the StarXTerminator crop, white from the input crop).
    python -I seeds_look.py <out png> <col label>=<plate path template with {n}> [...] -- <master> <y> <x> <label> [...]
A column of "input" takes the master itself. Reads plates, writes one PNG."""
import json, sys
import numpy as np
from astropy.io import fits
from PIL import Image, ImageDraw

import os
sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
cfg = json.load(open(machine_path("scratch") + "/whole-blend3-scorecard.json"))
H, Z = 150, 2
out = sys.argv[1]
cut = sys.argv.index("--")
cols = [a.split("=", 1) for a in sys.argv[2:cut]]
args = sys.argv[cut + 1:]
spots = [(args[i], int(args[i + 1]), int(args[i + 2]), args[i + 3]) for i in range(0, len(args), 4)]


def crop(path, y, x):
    with fits.open(path, memmap=True) as f:
        a = f[0].data; a = a[None] if a.ndim == 2 else a[:3]
        a = np.nan_to_num(np.asarray(a[:, y - H:y + H, x - H:x + H], np.float32))
        return np.repeat(a, 3, axis=0) if a.shape[0] == 1 else a


S = 2 * H * Z
sheet = Image.new("RGB", (len(cols) * (S + 6) + 6, len(spots) * (S + 26) + 6), (20, 20, 20)); dr = ImageDraw.Draw(sheet)
sxt = [i for i, (t, _) in enumerate(cols) if "StarXTerminator" in t][0]
for r, (n, y, x, label) in enumerate(spots):
    crops = [crop(cfg["masters"][n] if p == "input" else p.format(n=n), y, x) for _, p in cols]
    lo = np.percentile(crops[sxt].reshape(3, -1), 1, axis=1); hi = np.maximum(np.percentile(crops[0].reshape(3, -1), 99.7, axis=1), lo + 1e-6)
    for c, ((title, _), v) in enumerate(zip(cols, crops)):
        t = np.clip((v - lo[:, None, None]) / (hi - lo)[:, None, None], 0, 1)
        im = Image.fromarray((255 * np.arcsinh(t * 30) / np.arcsinh(30)).astype(np.uint8).transpose(1, 2, 0)).resize((S, S), Image.NEAREST)
        sheet.paste(im, (6 + c * (S + 6), 24 + r * (S + 26))); dr.text((6 + c * (S + 6), 8 + r * (S + 26)), f"{label} ({x},{y}): {title}", fill=(230, 230, 230))
sheet.save(out); print("wrote", out, sheet.size)
