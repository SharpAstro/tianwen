# Which members take which of the input's bright compact peaks on nebula, beside StarXTerminator as the judge.
# A measurement aid (reads plates, writes nothing but its table):
#   python -I knots.py <master fits> <judge plate> <name>=<plate> [<name>=<plate> ...]
# The peaks are nebula_rows.py's (the input's local maxima of the 1 px less 4 px band over 50 sigma, on the nebula),
# and a peak STANDS in a plate when it keeps over half its height there (the same rule). Per plate: how many stand,
# how many of those the judge also leaves standing (knots by the judge's reading), how many the plate TAKES that
# the judge leaves (knots eaten), how many it leaves that the judge takes (stars left). Then, over the named
# plates as members: the peaks that fewer than k members take, for k = 1, 2, 3 (a combination by "taken when at
# least k members take it"), against the judge.
import sys
import numpy as np
from astropy.io import fits
from scipy.ndimage import gaussian_filter, maximum_filter, median_filter

BLOCK, FILTER, NEBULA_SIGMA, BORDER = 8, 7, 20.0, 32
STRONG_SIGMA, PEAK_NOISE = 50.0, 0.28


def luminance(path):
    a = np.asarray(fits.getdata(path), np.float32)
    return a if a.ndim == 2 else a[:3].mean(axis=0)


def band(a):
    return gaussian_filter(a, 1) - gaussian_filter(a, 4)


master, judge = sys.argv[1], sys.argv[2]
plates = [a.split("=", 1) for a in sys.argv[3:]]
inp = luminance(master)
valid = np.isfinite(inp)
inp = np.nan_to_num(inp)
h, w = inp.shape
valid[:BORDER] = valid[-BORDER:] = False
valid[:, :BORDER] = valid[:, -BORDER:] = False
sig = 1.4826 * float(np.median(np.abs(np.diff(inp[::4], axis=1)))) / np.sqrt(2)
bh, bw = h // BLOCK, w // BLOCK
blocks = np.median(inp[:bh * BLOCK, :bw * BLOCK].reshape(bh, BLOCK, bw, BLOCK).transpose(0, 2, 1, 3).reshape(bh, bw, -1), axis=2)
small = median_filter(blocks, FILTER)
big = np.zeros_like(inp)
big[:bh * BLOCK, :bw * BLOCK] = np.repeat(np.repeat(small, BLOCK, 0), BLOCK, 1)
sky = float(np.percentile(small, 5))
neb = valid & (big - sky > NEBULA_SIGMA * sig)
di = band(inp)
peak = (di == maximum_filter(di, 7)) & neb & (di > STRONG_SIGMA * PEAK_NOISE * sig)
amp = di[peak]
top = amp >= np.percentile(amp, 90)
print(f"{int(peak.sum())} peaks on the nebula, {int(top.sum())} in the brightest tenth")


def standing(path):
    out = np.nan_to_num(luminance(path))
    return (maximum_filter(band(out), 3)[peak] / amp) > 0.5


j = standing(judge)
print(f"{'plate':28s} standing all / top | top: also standing in the judge, knots eaten (judge keeps, plate takes), stars left (judge takes, plate keeps)")
print(f"{'judge':28s} {int(j.sum()):5d} / {int((j & top).sum()):3d}")
st = {}
for name, path in plates:
    s = standing(path)
    st[name] = s
    print(f"{name:28s} {int(s.sum()):5d} / {int((s & top).sum()):3d} | {int((s & j & top).sum()):3d}  {int((~s & j & top).sum()):3d}  {int((s & ~j & top).sum()):3d}"
          f"   all: {int((s & j).sum()):4d} {int((~s & j).sum()):4d} {int((s & ~j).sum()):4d}")
import os
sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
np.savez(machine_path("rounds") + '/union/knot-flags-' + os.path.basename(sys.argv[1]).split('.')[0] + '.npz', judge=j, top=top,
         **{kk.replace('-', '_'): ~v for kk, v in st.items()})
taken = np.stack([~s for s in st.values()]).sum(axis=0)
n = len(st)
for k in (1, 2, 3, 4):
    if k > n:
        break
    s = taken < k
    print(f"{'taken by at least ' + str(k) + ' of ' + str(n):28s} {int(s.sum()):5d} / {int((s & top).sum()):3d} | {int((s & j & top).sum()):3d}  {int((~s & j & top).sum()):3d}  {int((s & ~j & top).sum()):3d}"
          f"   all: {int((s & j).sum()):4d} {int((~s & j).sum()):4d} {int((s & ~j).sum()):4d}")
