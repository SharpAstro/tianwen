"""R14: StarSpikeDraw.Measure's reading done again in Python on a session's catalogued saturated stars (brightest amplitudes
first, the first 25), with the radial model interpolated at each pixel's radius as the C# does, printing each star's top,
annulus, 4-fold significance and angle, then the weighted vote. Read-only."""
import csv
import sys

import numpy as np
from astropy.io import fits

master, catalogue = sys.argv[1], sys.argv[2]
data = np.asarray(fits.getdata(master), np.float64)
lum = np.nan_to_num(data.sum(0) if data.ndim == 3 else data)
H, W = lum.shape
rows = [r for r in csv.DictReader(open(catalogue, encoding="utf8")) if r["outcome"] == "Subtracted" and r["saturated"] == "1"]
amp = lambda r: max(float(a) for a in r["amplitudes"].split(";")) if r["amplitudes"] else float(r["amplitude"])
rows.sort(key=amp, reverse=True)
votes = []
MIN_TOP = int(sys.argv[3]) if len(sys.argv) > 3 else 0
LIMIT = int(sys.argv[4]) if len(sys.argv) > 4 else 25
# StarSpikeDraw.SameStarPx: a row this close to a star already read is that star listed again (lambda Cen has seven rows on
# Running Chicken 2026-02-20) and is passed over; 0 reads every row, as before the review of #2699. MaxStars stars at most.
SAME_PX = float(sys.argv[5]) if len(sys.argv) > 5 else 0.0
MAX_STARS = 25
read = []
for r in rows[:LIMIT]:
    cx, cy = float(r["x"]), float(r["y"])
    if any((qx - cx) ** 2 + (qy - cy) ** 2 < SAME_PX ** 2 for qx, qy in read):
        print(f"({cx:.0f},{cy:.0f}) a star already read, listed again")
        continue
    if len(votes) == MAX_STARS:
        break
    ix, iy = int(round(cx)), int(round(cy))
    if ix < 130 or iy < 130 or ix >= W - 130 or iy >= H - 130:
        print(f"({cx:.0f},{cy:.0f}) too near the edge")
        continue
    yy, xx = np.mgrid[iy - 128:iy + 129, ix - 128:ix + 129]
    dx, dy = xx - cx, yy - cy
    rr = np.hypot(dx, dy)
    cut = lum[iy - 128:iy + 129, ix - 128:ix + 129]
    core = lum[iy - 2:iy + 3, ix - 2:ix + 3].max()
    top = next((k for k in range(1, 61) if np.median(cut[(rr >= k) & (rr < k + 1)]) < 0.25 * core), 0)
    if top == 0:
        print(f"({cx:.0f},{cy:.0f}) no top")
        continue
    if top < MIN_TOP:
        continue
    inner, outer = max(6, 2 * top), min(128, 3 * max(6, 2 * top) + 20)
    rad, med, mad = [], [], []
    for r0 in range(inner - 1, outer + 1):
        v = cut[(rr >= r0) & (rr < r0 + 1)]
        m = np.median(v)
        rad.append(r0 + 0.5); med.append(m); mad.append(np.median(np.abs(v - m)))
    sel = (rr >= inner) & (rr < outer)
    model = np.interp(rr[sel], rad, med)
    scale = np.interp(rr[sel], rad, mad)
    x = np.clip((cut[sel] - model) / np.where(scale > 0, scale, np.inf), -10, 10)
    z = (x * np.exp(4j * np.arctan2(dy[sel], dx[sel]))).sum()
    sig = abs(z) / np.sqrt((x ** 2).sum())
    ang = np.degrees(np.angle(z) / 4) % 90
    print(f"({cx:.0f},{cy:.0f}) amp {amp(r):.0f} top {top} annulus {inner}-{outer}: z {sig:5.1f} angle {ang:5.1f}")
    votes.append((sig, np.exp(1j * np.angle(z))))
    read.append((cx, cy))
v = [(s, p) for s, p in votes if s >= 4]
w = sum(s * s for s, _ in v)
tot = sum(s * s * p for s, p in v)
print(f"voting {len(v)}; weighted coherence {abs(tot) / w if w else 0:.2f}, angle {np.degrees(np.angle(tot) / 4) % 90:.1f}")
