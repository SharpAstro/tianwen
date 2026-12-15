"""The M45 synthetic's preview (preview.ps1): for each cell with a reflection nebula, its first draw (the input: nebula, giant,
field stars, noise), its clean tile (the truth: the nebula kept, every star taken) and what the model is asked to take
(input less truth), each 256 px at 1:1 in the training tile's own stretch. Rows: the nebula's level 40 px out (sigma), its
scale, contrast and streaks; and, 40 to 60 px and 100 to 140 px from the star, the glow the model must take (input less
truth) beside the nebula it must keep (truth less the tile's sky), luminance in the stretched tile.
    python -I sheet.py   -> <rounds>/m45syn/sheet-*.png and the rows on stdout
"""
import json
import os

import numpy as np
from PIL import Image, ImageDraw

import sys
sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
ROOT = machine_path("rounds") + '/m45syn/export'
OUT = machine_path("rounds") + '/m45syn'
N = 256


def tile(path):
    return np.fromfile(path, dtype=np.float16).astype(np.float32).reshape(-1, N, N)


def rgb(a):
    a = np.clip(a, 0, 1)
    if a.shape[0] == 1:
        a = np.repeat(a, 3, axis=0)
    return Image.fromarray((255 * a.transpose(1, 2, 0)).astype(np.uint8))


def ring(lum, x, y, r0, r1):
    yy, xx = np.mgrid[0:N, 0:N]
    d = np.hypot(xx - x, yy - y)
    m = (d >= r0) & (d < r1)
    return float(np.median(lum[m])) if m.any() else float('nan')


rows = [json.loads(l) for l in open(f'{ROOT}/injections.jsonl', encoding='utf8') if l.strip()]
cells = [r for r in rows if r.get('Reflection') and r['Draw'] == 0]
def at_centre(r):
    """Whether the draw's one giant stands at its reflection nebula's centre (the row carries both)."""
    giants = [s for s in r['Stars'] if s.get('Giant')]
    neb = r['Reflection']
    return len(giants) == 1 and abs(giants[0]['X'] - neb['X']) < 1e-9 and abs(giants[0]['Y'] - neb['Y']) < 1e-9


with_nebula = [r for r in rows if r.get('Reflection')]
print(f'{len(rows)} draws, {len(with_nebula)} with a reflection nebula; {sum(1 for r in with_nebula if at_centre(r))} of them with '
      f'their one giant at its centre; {sum(1 for r in rows if not r.get("Reflection") and any(s.get("Giant") for s in r["Stars"]))} '
      f'giants without a nebula')
print(f'{"tile":58} {"level":>6} {"scale":>6} {"contr":>5} {"streak":>6}   glow/nebula 40-60 px   100-140 px')
panels = []
for r in cells:
    t = r['Tile']
    d = os.path.dirname(t)
    stem = os.path.basename(t).rsplit('_', 1)[0]
    inp = tile(f'{ROOT}/{t}')
    truth = tile(f'{ROOT}/{d}/{stem}_master.f16')
    neb = r['Reflection']
    giant = next((s for s in r['Stars'] if s.get('Giant')), None)
    lum_in, lum_tr = inp.mean(0), truth.mean(0)
    sky = float(np.percentile(lum_tr, 10))
    x, y = neb['X'], neb['Y']
    g1, n1 = ring(lum_in - lum_tr, x, y, 40, 60), ring(lum_tr, x, y, 40, 60) - sky
    g2, n2 = ring(lum_in - lum_tr, x, y, 100, 140), ring(lum_tr, x, y, 100, 140) - sky
    print(f'{t:58} {neb["LevelSigma"]:6.1f} {neb["ScalePx"]:6.0f} {neb["Contrast"]:5.2f} {neb["StreakRatio"]:6.2f}   '
          f'{g1:6.3f} / {n1:6.3f}      {g2:6.3f} / {n2:6.3f}   giant {"yes" if giant else "NO"}')
    row = Image.new('RGB', (3 * N + 12, N + 16), (30, 30, 30))
    for i, a in enumerate([inp, truth, np.clip(inp - truth, 0, 1)]):
        row.paste(rgb(a), (i * (N + 6), 16))
    ImageDraw.Draw(row).text((4, 2), f'{os.path.basename(d)[:28]} x{r["CellX"]} y{r["CellY"]}  level {neb["LevelSigma"]:.0f} sigma, scale {neb["ScalePx"]:.0f} px'
                             f'   input | truth (kept) | taken', fill=(255, 255, 0))
    panels.append(row)

per = 6
for k in range(0, len(panels), per):
    part = panels[k:k + per]
    sheet = Image.new('RGB', (part[0].width, sum(p.height for p in part)), (30, 30, 30))
    yy = 0
    for p in part:
        sheet.paste(p, (0, yy))
        yy += p.height
    out = f'{OUT}/sheet-{k // per + 1}.png'
    sheet.save(out)
    print('written', out)
