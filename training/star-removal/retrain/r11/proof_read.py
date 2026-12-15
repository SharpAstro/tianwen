"""R11's proof export (proof.ps1), read before any registration:
  1. every row stretched at the 1e-5 quantile over the well-covered area and none at a depth;
  2. the giants: how many, their flat tops in the stretched draw (census.py's rule: brightest channel >= 0.95 and the
     luminance 0.3 over the truth), the truth's light inside each top (the background's, so near 0), and where they stand:
     the truth's luminance at the centre over the tile's median (--giant-on-nebula puts them on the brightest of eight
     tries, so above 1 where the tile holds nebula);
  3. a sheet of the six giants standing on the most nebula: input (the draw) and truth, 160 px at 2x, so the far wing can be
     seen against the nebula it must leave.
    python -I proof_read.py
"""
import json

import numpy as np
from PIL import Image
from scipy.ndimage import label

import os
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
ROOT = machine_path("rounds") + '/r11-proof/export'
OUT = machine_path("experiments") + '/r11'
N = 256


def tile(path):
    return np.fromfile(path, dtype=np.float16).astype(np.float32).reshape(-1, N, N)


rows = [json.loads(l) for l in open(f'{ROOT}/degradations.jsonl', encoding='utf8') if l.strip()]
bad = [r['Tile'] for r in rows if r.get('StretchBlackPointQuantile') != 1e-5 or r.get('StretchWellCovered') is not True
       or r.get('StretchBlackPointSigma') is not None]
print(f'1. {len(rows)} rows; {len(rows) - len(bad)} at the 1e-5 quantile over the well-covered area with no depth; bad {len(bad)} {bad[:3]}')

inj = [json.loads(l) for l in open(f'{ROOT}/injections.jsonl', encoding='utf8') if l.strip()]
giants = [(r, s) for r in inj for s in r['Stars'] if s.get('Giant')]
burnt = sum(1 for r in inj if r.get('Burnt'))
print(f'2. {len(giants)} giants in {len(inj)} draws; {burnt} draws with a burnt core')
recs = []
for r, s in giants:
    x = tile(f"{ROOT}/{r['Tile']}")
    y = tile(f"{ROOT}/{r['Tile'].rsplit('_', 1)[0]}_master.f16")
    xl, yl = x.mean(0), y.mean(0)
    lab, _ = label((x.max(0) >= 0.95) & (xl - yl >= 0.3))
    cy, cx = int(round(s['Y'])), int(round(s['X']))
    k = lab[cy, cx]
    rt = float(np.sqrt((lab == k).sum() / np.pi)) if k else 0.0
    med = float(np.median(yl))
    kept = float((yl[lab == k] - med).sum() / max(1e-9, (xl[lab == k] - med).sum())) if k else float('nan')
    stand = float(yl[max(0, cy - 2):cy + 3, max(0, cx - 2):cx + 3].mean() / max(1e-6, med))
    recs.append((rt, kept, stand, r, s))
rts = np.array([q[0] for q in recs])
stands = np.array([q[2] for q in recs])
print('   stretched top radius, px: ' + ', '.join(f'p{p} {np.percentile(rts, p):.1f}' for p in (0, 10, 50, 90, 100)))
print(f"   truth inside the tops over the tile median, share of the input's: median {np.nanmedian([q[1] for q in recs]):.4f}, "
      f"max {np.nanmax([q[1] for q in recs]):.4f}")
print('   where they stand, the truth at the centre over the tile median: ' + ', '.join(f'p{p} {np.percentile(stands, p):.2f}' for p in (10, 50, 90))
      + f'; over 1.2 on {int((stands > 1.2).sum())} of {len(stands)}')

C = 160
pick = sorted(recs, key=lambda q: -q[2])[:6]
rowsimg = []
for rt, kept, stand, r, s in pick:
    x = tile(f"{ROOT}/{r['Tile']}")
    y = tile(f"{ROOT}/{r['Tile'].rsplit('_', 1)[0]}_master.f16")
    cx = int(np.clip(round(s['X']) - C // 2, 0, N - C)); cy = int(np.clip(round(s['Y']) - C // 2, 0, N - C))
    panels = []
    for t in (x, y):
        c = t[:, cy:cy + C, cx:cx + C]
        c = np.repeat(c, 3, 0) if c.shape[0] == 1 else c
        panels.append(np.clip(c.transpose(1, 2, 0), 0, 1)); panels.append(np.ones((C, 4, 3)))
    rowsimg.append(np.concatenate(panels[:-1], 1)); rowsimg.append(np.ones((4, rowsimg[-1].shape[1], 3)))
    print(f"   sheet row: {r['Tile']} giant at ({s['X']:.0f}, {s['Y']:.0f}), top {rt:.1f} px, stands at {stand:.2f} x the median, truth keeps {kept:.4f}")
img = np.concatenate(rowsimg[:-1], 0)
Image.fromarray((np.kron(img, np.ones((2, 2, 1))) * 255).astype(np.uint8)).save(f'{OUT}/proof-giants.png')
print(f'3. {OUT}/proof-giants.png: each row the draw (input) and the truth, 160 px at 2x, the giants on the most nebula')
