"""M31's nucleus through the chain (protect-cores + floor5 plates), r12_faults.py's nucleus() read. Not a registered row."""
import os
import numpy as np
from astropy.io import fits

import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
M31 = machine_path("starnet") + "/Andromeda_Galaxy-RGB-session_1.fits"
WHOLE = machine_path("scratch") + "/f2-whole-master"

def load(p):
    d = np.asarray(fits.getdata(p), np.float64)
    return d[:3] if d.ndim == 3 else np.repeat(d[None], 3, 0)

def nucleus(inp, plate, x, y):
    h = 20
    a = inp[:, y - h:y + h, x - h:x + h]
    st = a - plate[:, y - h:y + h, x - h:x + h]
    yy, xx = np.mgrid[-h:h, -h:h]
    r = np.hypot(xx, yy)
    out = []
    for lo, hi in ((0, 6), (6, 12)):
        m = (r >= lo) & (r < hi)
        out.append(" / ".join(f"{100 * np.nanmedian(st[c][m]) / np.nanmedian(a[c][m]):5.1f}" for c in range(3)))
    return f"central 6 px {out[0]} %   6-12 px {out[1]} %"

inp = load(M31)
for k in ("r9c_w3f5_s0", "r9c_w3f5_s1", "r11b_s0", "r11b_s1", "r12_s0", "r12_s1"):
    for tag, p in (("as trained", f"{WHOLE}/w-{k}/andromeda_starless.fits"), ("chain", f"{WHOLE}/w-{k}-pcs+floor5/andromeda_starless.post.fits")):
        print(f"{k:12s} {tag:10s} {nucleus(inp, load(p), 2071, 1487) if os.path.exists(p) else 'no plate: ' + p}")
