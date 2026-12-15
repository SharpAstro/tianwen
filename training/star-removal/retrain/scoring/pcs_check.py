"""#2242, the product path (tianwen image protect-cores) on a model's plates: against protection without a catalogue, the
old scored folder and the Python prototype. python -I pcs_check.py <model> <cli> [<folder for the plates without a catalogue>]

#2688: the protection without a catalogue is `--core-catalogue none`, the option the scoring's binary has (bin-floor5,
2026-11-20: `--core-catalogue <auto|embedded|none>`). The `--no-core-catalogue` this asked for before exists in no build, so
the check stopped at its first master every time it ran (all 78 pcs.log files of <experiments>/explore, 2026-12-09). The old scored folder (w-<model>-pc,
R4d's era) is read only where it exists: a model scored since has none, and its absence no longer ends the check. The plates
without a catalogue go beside the protected ones (w-<model>-pcs) unless a folder is given."""
import json, os, subprocess, sys
import numpy as np
from astropy.io import fits
sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
W = machine_path("scratch") + "/f2-whole-master"; D = machine_path("rounds") + "/pcg-masters"
cfg = json.load(open(machine_path("scratch") + "/whole-blend3-scorecard.json"))
M, CLI = sys.argv[1], sys.argv[2]
PLAIN = sys.argv[3] if len(sys.argv) > 3 else f"{W}/w-{M}-pcs"
SPOT = {"andromeda": (1487, 2071), "tarantula": (1516, 1456), "sag": (1337, 1929)}
def P(p):
    a = np.asarray(fits.getdata(p), np.float32); return a[None] if a.ndim == 2 else a
for name in ("andromeda", "tarantula", "sag"):
    orig = P(cfg["masters"][name]); solved = P(f"{D}/{name}.fits")
    same = np.array_equal(orig, solved, equal_nan=True)
    raw = P(f"{W}/w-{M}/{name}_starless.fits"); pcs = P(f"{W}/w-{M}-pcs/{name}_starless.fits")
    plain = f"{PLAIN}/{name}_plain.fits"
    os.makedirs(PLAIN, exist_ok=True)  # after the model's plates were read: a mistyped model leaves no empty folder
    subprocess.run([CLI, "image", "protect-cores", "--input", f"{D}/{name}.fits", "--starless", f"{W}/w-{M}/{name}_starless.fits", "-o", plain,
                    "--core-catalogue", "none"], check=True, stdout=subprocess.DEVNULL)
    pl = P(plain)
    cy, cx = SPOT[name]; box = (slice(None), slice(cy - 7, cy + 8), slice(cx - 7, cx + 8)); sky = float(np.nanpercentile(orig[0, ::16, ::16], 5))
    taken = lambda v: " / ".join(f"{100 * (np.nanmean(orig[c][box[1:]]) - np.nanmean(v[c][box[1:]])) / (np.nanmean(orig[c][box[1:]]) - sky):5.1f}" for c in range(orig.shape[0]))
    old_path = f"{W}/w-{M}-pc/{name}_starless.fits"
    if os.path.exists(old_path):
        old = P(old_path)
        versus = f"{np.array_equal(pl, old, equal_nan=True)} (differing values {int((pl != old).sum() - (np.isnan(pl) & np.isnan(old)).sum())})"
    else:
        versus = "no old scored plate (w-{M}-pc) to compare".replace("{M}", M)
    print(f"{name}: solved copy's pixels are the original's: {same} | verb without a catalogue equals the old scored plate: {versus}")
    changed = np.abs(np.nan_to_num(pl - pcs)) > 0
    print(f"   light taken in the central 15 px box: as trained {taken(raw)} | without a catalogue {taken(pl)} | with the catalogue {taken(pcs)} %")
    print(f"   pixels the catalogue changes (catalogued stars inside a core left removed): {int(changed.any(0).sum())}")
    proto = f"{W}/w-{M}-pcg/{name}_starless.fits"
    if os.path.exists(proto):
        pg = P(proto); ch = changed; cg = np.abs(np.nan_to_num(pl - pg)) > 0
        print(f"   pixels the catalogue changes: product {int(ch.any(0).sum())}, prototype {int(cg.any(0).sum())}, in both {int((ch & cg).any(0).sum())}")
