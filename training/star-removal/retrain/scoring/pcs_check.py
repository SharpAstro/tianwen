"""#2242, the product path (tianwen image protect-cores) on a model's plates: against protection without a catalogue, the
old scored folder and the Python prototype. python -I pcs_check.py <model> <cli>"""
import json, os, subprocess, sys
import numpy as np
from astropy.io import fits
W = "C:/temp/tianwen-scratch/f2-whole-master"; D = "D:/temp/tianwen-scratch/pcg-masters"
cfg = json.load(open("C:/temp/tianwen-scratch/whole-blend3-scorecard.json"))
M, CLI = sys.argv[1], sys.argv[2]
SPOT = {"andromeda": (1487, 2071), "tarantula": (1516, 1456), "sag": (1337, 1929)}
def P(p):
    a = np.asarray(fits.getdata(p), np.float32); return a[None] if a.ndim == 2 else a
for name in ("andromeda", "tarantula", "sag"):
    orig = P(cfg["masters"][name]); solved = P(f"{D}/{name}.fits")
    same = np.array_equal(orig, solved, equal_nan=True)
    raw = P(f"{W}/w-{M}/{name}_starless.fits"); pcs = P(f"{W}/w-{M}-pcs/{name}_starless.fits")
    plain = f"{W}/w-{M}-pcs/{name}_plain.fits"
    subprocess.run([CLI, "image", "protect-cores", "--input", f"{D}/{name}.fits", "--starless", f"{W}/w-{M}/{name}_starless.fits", "-o", plain, "--no-core-catalogue"], check=True, stdout=subprocess.DEVNULL)
    pl = P(plain); old = P(f"{W}/w-{M}-pc/{name}_starless.fits")
    cy, cx = SPOT[name]; box = (slice(None), slice(cy - 7, cy + 8), slice(cx - 7, cx + 8)); sky = float(np.nanpercentile(orig[0, ::16, ::16], 5))
    taken = lambda v: " / ".join(f"{100 * (np.nanmean(orig[c][box[1:]]) - np.nanmean(v[c][box[1:]])) / (np.nanmean(orig[c][box[1:]]) - sky):5.1f}" for c in range(orig.shape[0]))
    line = f"{name}: solved copy's pixels are the original's: {same} | verb without a catalogue equals the old scored plate: {np.array_equal(pl, old, equal_nan=True)} (differing values {int((pl != old).sum() - (np.isnan(pl) & np.isnan(old)).sum())})"
    print(line)
    print(f"   light taken in the central 15 px box: as trained {taken(raw)} | without a catalogue {taken(pl)} | with the catalogue {taken(pcs)} %")
    proto = f"{W}/w-{M}-pcg/{name}_starless.fits"
    if os.path.exists(proto):
        pg = P(proto); d = np.abs(np.nan_to_num(pcs - pg)); ch = np.abs(np.nan_to_num(pl - pcs)) > 0; cg = np.abs(np.nan_to_num(pl - pg)) > 0
        print(f"   pixels the catalogue changes: product {int(ch.any(0).sum())}, prototype {int(cg.any(0).sum())}, in both {int((ch & cg).any(0).sum())}")
