"""#2242: the three cores at 6x, 100 px across: input, StarXTerminator, as trained, protection today, a prototype plate.
python -I pc_zoom.py <model> <prototype folder suffix, e.g. -pcg>"""
import json, os, sys
import numpy as np
from astropy.io import fits
from PIL import Image, ImageDraw
sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
W = machine_path("scratch") + "/f2-whole-master"; OUT = machine_path("rounds") + "/r4-look"
cfg = json.load(open(machine_path("scratch") + "/whole-blend3-scorecard.json"))
M, SUF = sys.argv[1], sys.argv[2]
SPOTS = [("andromeda", 1487, 2071, "M31 nucleus"), ("tarantula", 1510, 1462, "30 Doradus, R136"), ("sag", 1350, 1915, "Lagoon, the two bright stars and the Hourglass")]
H, Z = 50, 6
def L(p, y, x):
    with fits.open(p, memmap=True) as f:
        a = f[0].data; a = a[None] if a.ndim == 2 else a[:3]
        a = np.nan_to_num(np.asarray(a[:, y - H:y + H, x - H:x + H], np.float32))
        return np.repeat(a, 3, axis=0) if a.shape[0] == 1 else a
S = 2 * H * Z; rows = []
for name, y, x, label in SPOTS:
    ps = [("input", cfg["masters"][name]), ("StarXTerminator", f"{W}/w-sxt/{name}_starless.fits"), ("as trained", f"{W}/w-{M}/{name}_starless.fits"),
          ("protection today", f"{W}/w-{M}-pc/{name}_starless.fits"), ("protection, catalogued stars left removed", f"{W}/w-{M}{SUF}/{name}_starless.fits")]
    chain = f"{W}/w-{M}{SUF}+floor4/{name}_starless.post.fits"
    if os.path.exists(chain): ps.append(("the same, then the dig fill (floor4): the product's chain", chain))
    crops = [(k, L(p, y, x)) for k, p in ps]
    lo = np.percentile(crops[1][1].reshape(3, -1), 1, axis=1); hi = np.percentile(crops[0][1].reshape(3, -1), 99.5, axis=1)
    rows.append((label, [(k, np.clip((v - lo[:, None, None]) / (hi - lo)[:, None, None], 0, 1)) for k, v in crops]))
sheet = Image.new("RGB", (max(len(r[1]) for r in rows) * (S + 8) + 8, len(rows) * (S + 22) + 8), (20, 20, 20)); dr = ImageDraw.Draw(sheet)
for r, (label, ps) in enumerate(rows):
    for c, (k, t) in enumerate(ps):
        im = Image.fromarray((255 * np.arcsinh(t * 30) / np.arcsinh(30)).astype(np.uint8).transpose(1, 2, 0)).resize((S, S), Image.NEAREST)
        sheet.paste(im, (8 + c * (S + 8), 24 + r * (S + 22))); dr.text((8 + c * (S + 8), 8 + r * (S + 22)), f"{label}: {k}", fill=(230, 230, 230))
sheet.save(f"{OUT}/pc-zoom-{M}{SUF}.png"); print("wrote", f"{OUT}/pc-zoom-{M}{SUF}.png")
