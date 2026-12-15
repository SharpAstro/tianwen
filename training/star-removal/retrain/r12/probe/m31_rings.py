"""M31's bulge rings, as trained and through the chain: share of the input's light taken (median per ring). Not a registered row."""
import numpy as np
from astropy.io import fits
import os
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
M31 = machine_path("starnet") + "/Andromeda_Galaxy-RGB-session_1.fits"
WHOLE = machine_path("scratch") + "/f2-whole-master"
def load(p):
    d = np.asarray(fits.getdata(p), np.float64)
    return d[:3] if d.ndim == 3 else np.repeat(d[None], 3, 0)
x, y, h = 2071, 1487, 220
inp = load(M31)[:, y - h:y + h, x - h:x + h]
yy, xx = np.mgrid[-h:h, -h:h]
r = np.hypot(xx, yy)
RINGS = ((0, 6), (6, 12), (12, 25), (25, 50), (50, 100), (100, 200))
print("ring px          " + "  ".join(f"{a:>3}-{b:<3}" for a, b in RINGS) + "   (green, % of the input's light taken)")
for k in ("sxt", "r9c_w3f5_s0", "r11b_s0", "r12_s0", "r12_s1"):
    tags = (("as trained", f"{WHOLE}/w-{k}/andromeda_starless.fits"),) if k == "sxt" else \
        (("as trained", f"{WHOLE}/w-{k}/andromeda_starless.fits"), ("chain", f"{WHOLE}/w-{k}-pcs+floor5/andromeda_starless.post.fits"))
    for tag, p in tags:
        pl = load(p)[:, y - h:y + h, x - h:x + h]
        st = inp - pl
        vals = [100 * np.nanmedian(st[1][(r >= a) & (r < b)]) / np.nanmedian(inp[1][(r >= a) & (r < b)]) for a, b in RINGS]
        print(f"{k:12s} {tag:10s} " + "  ".join(f"{v:7.1f}" for v in vals))
