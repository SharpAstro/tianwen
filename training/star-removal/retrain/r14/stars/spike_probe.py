"""R14: what symmetry a master's brightest stars' spikes have. For the N brightest local maxima of a master's luminance (each
the brightest within 40 px), the ring residual over its 1 px ring medians from 2 top radii out, projected on e^(i k theta)
for k = 2, 4 and 6, each with its significance (|sum| over the root of the summed squares). Prints per star; read-only."""
import sys

import numpy as np
from astropy.io import fits

path, n = sys.argv[1], int(sys.argv[2]) if len(sys.argv) > 2 else 12
data = np.asarray(fits.getdata(path), np.float64)
lum = np.nan_to_num(data.sum(0) if data.ndim == 3 else data)
H, W = lum.shape
flat = np.argsort(lum, axis=None)[::-1]
picked = []
for idx in flat[:20000]:
    y, x = divmod(int(idx), W)
    if x < 140 or y < 140 or x >= W - 140 or y >= H - 140:
        continue
    if any(abs(x - px) < 60 and abs(y - py) < 60 for px, py in picked):
        continue
    picked.append((x, y))
    if len(picked) >= n:
        break
yy, xx = np.mgrid[-128:129, -128:129]
rr = np.hypot(xx, yy)
th = np.arctan2(yy, xx)
for (x, y) in picked:
    cut = lum[y - 128:y + 129, x - 128:x + 129]
    core = cut[126:131, 126:131].max()
    top = next((r for r in range(1, 61) if np.median(cut[(rr >= r) & (rr < r + 1)]) < 0.25 * core), 0)
    if top == 0:
        continue
    inner, outer = max(6, 2 * top), min(128, 3 * max(6, 2 * top) + 20)
    res = np.zeros_like(cut)
    mask = (rr >= inner) & (rr < outer)
    for r0 in range(inner, outer):
        ring = (rr >= r0) & (rr < r0 + 1)
        v = cut[ring]
        med = np.median(v)
        mad = np.median(np.abs(v - med)) or 1.0
        res[ring] = np.clip((v - med) / mad, -10, 10)
    out = []
    for k in (2, 4, 6):
        z = (res[mask] * np.exp(1j * k * th[mask])).sum()
        sig = abs(z) / np.sqrt((res[mask] ** 2).sum())
        out.append(f"k{k} z {sig:5.1f} angle {np.degrees(np.angle(z) / k) % (360 / k):6.1f}")
    print(f"({x},{y}) top {top:2d} px, annulus {inner}-{outer}: " + "  ".join(out))
