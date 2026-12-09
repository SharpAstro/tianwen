"""R14's bright-star smoke sheet: for the draws of a one-session export that hold a giant (in a reflection nebula or on plain
ground) and for draws whose brightest saturated star carries spikes, the draw (input), the cell's clean tile (the truth) and
what the model is asked to take (input less truth), 256 px at 1:1 in the training tile's own stretch. Rows also print, round
each giant, what is taken at 14-25 / 25-40 / 40-80 px against the truth's own light there (the nebula kept), and the colour
of the taken light per ring, so a halo bluer outward shows.
    python -I sheet.py <export dir> <out png>"""
import json
import os
import sys

import numpy as np
from PIL import Image, ImageDraw

ROOT, OUT = sys.argv[1], sys.argv[2]
N = 256


def tile(path):
    return np.fromfile(path, dtype=np.float16).astype(np.float32).reshape(-1, N, N)


def rgb(a):
    a = np.clip(a, 0, 1)
    if a.shape[0] == 1:
        a = np.repeat(a, 3, axis=0)
    return Image.fromarray((255 * a.transpose(1, 2, 0)).astype(np.uint8))


yy, xx = np.mgrid[0:N, 0:N]


def ring(a, x, y, r0, r1):
    m = (np.hypot(xx - x, yy - y) >= r0) & (np.hypot(xx - x, yy - y) < r1)
    return a[:, m].mean(1) if m.any() else np.full(a.shape[0], np.nan)


rows = [json.loads(l) for l in open(f"{ROOT}/injections.jsonl", encoding="utf8") if l.strip()]
picked, spiked = [], 0
for r in rows:
    giant = next((s for s in r["Stars"] if s.get("Giant")), None)
    spikes = [s for s in r["Stars"] if s.get("Spikes")]
    spiked += len(spikes)
    if giant is not None and len([p for p in picked if p[1] == "giant"]) < 6:
        picked.append((r, "giant", giant))
    elif spikes and len([p for p in picked if p[1] == "spikes"]) < 3:
        brightest = max(spikes, key=lambda s: max(s["Amplitude"]))
        picked.append((r, "spikes", brightest))
print(f"{len(rows)} draws; {sum(1 for r in rows if any(s.get('Giant') for s in r['Stars']))} with a giant; "
      f"{sum(1 for r in rows if r.get('Reflection'))} in a reflection nebula; {spiked} stars with spikes")
panels = []
for r, kind, star in picked:
    t = r["Tile"]
    d, stem = os.path.dirname(t), os.path.basename(t).rsplit("_", 1)[0]
    inp, truth = tile(f"{ROOT}/{t}"), tile(f"{ROOT}/{d}/{stem}_master.f16")
    taken = inp - truth
    x, y = star["X"], star["Y"]
    neb = r.get("Reflection")
    words = [f"{kind} at ({x:.0f},{y:.0f})"]
    if kind == "giant":
        words.append("in a nebula lit from " + (f"({neb['LightX']:.0f},{neb['LightY']:.0f})" if neb and neb.get("LightX") is not None else "its star") if neb else "on plain ground")
        if star.get("Pedestal"):
            words.append(f"pedestal {star['Pedestal']['Fraction']:.4f} to {star['Pedestal']['HalfRadiusPx']:.0f} px")
        if star.get("OuterHalo"):
            words.append("aureole beta " + "/".join(f"{h['Beta']:.2f}" for h in star["OuterHalo"]))
        for r0, r1 in ((14, 25), (25, 40), (40, 80)):
            tk, kept = ring(taken, x, y, r0, r1), ring(truth, x, y, r0, r1)
            colour = "" if tk.shape[0] < 3 or not (tk[0] > 0) else f" taken G/R {tk[1] / tk[0]:.2f} B/R {tk[2] / tk[0]:.2f}"
            print(f"  {t} {r0}-{r1} px: taken {tk.mean():.4f}, kept {kept.mean():.4f}{colour}")
    if star.get("Spikes"):
        sp = star["Spikes"]
        words.append(f"spikes {sp['AngleDeg']:.1f} deg, width {sp['WidthPx']:.1f} px")
    row = Image.new("RGB", (3 * N + 12, N + 16), (30, 30, 30))
    for i, a in enumerate([inp, truth, np.clip(taken, 0, 1)]):
        row.paste(rgb(a), (i * (N + 6), 16))
    ImageDraw.Draw(row).text((4, 2), "; ".join(words) + "   input | truth | taken", fill=(255, 255, 0))
    panels.append(row)
    print(f"{t}: " + "; ".join(words))
sheet = Image.new("RGB", (3 * N + 12, sum(p.height for p in panels)), (30, 30, 30))
yy0 = 0
for p in panels:
    sheet.paste(p, (0, yy0))
    yy0 += p.height
sheet.save(OUT)
print("written", OUT)
