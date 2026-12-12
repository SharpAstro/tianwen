"""Pins R16's two scorer pieces (#2713) on a synthetic master: plant_stars.py's plants-<seed>.catalogue.tsv (each plant's
whole planted light, for `image remove-stars --catalogue-extra`) and catalogue_use.py's "use" read. No GPU, no owner data.
Run with `python -I test_plant_catalogue.py`; exit 0 is a pass."""
import csv
import subprocess
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))        # -I leaves the script's folder off sys.path
import numpy as np
from astropy.io import fits

import catalogue_use as cu

SIZE, SIGMA = 512, 1.0


def master_and_catalogue(folder):
    """A one-plane master: unit noise on zero sky, a nebula 40 sigma bright over the left half, and 25 round stars on the
    dark right half, listed in a csv as plant_stars.py's catalogue reads one."""
    rng = np.random.default_rng(4)
    m = SIGMA * rng.standard_normal((SIZE, SIZE))
    m[:, :SIZE // 2] += 40.0
    yy, xx = np.mgrid[0:SIZE, 0:SIZE]
    stars, at = [], []
    while len(stars) < 25:
        x, y = rng.uniform(300, 490), rng.uniform(24, 488)
        if all(np.hypot(x - sx, y - sy) > 30 for sx, sy in at):
            flux = rng.uniform(300, 900)
            m += flux / (2 * np.pi * 1.5 ** 2) * np.exp(-((xx - x) ** 2 + (yy - y) ** 2) / (2 * 1.5 ** 2))
            at.append((x, y))
            stars.append((x, y, rng.uniform(12, 15)))
    fits.writeto(folder / "master.fits", m.astype(np.float32))
    with open(folder / "gaia.csv", "w", encoding="utf-8", newline="\n") as fh:
        fh.write("x,y,mag\n" + "".join(f"{x:.3f},{y:.3f},{mag:.2f}\n" for x, y, mag in stars))
    return m.astype(np.float32).astype(np.float64), stars


def check_plants():
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        m, _ = master_and_catalogue(folder)
        run = subprocess.run([sys.executable, "-I", str(HERE / "plant_stars.py"), str(folder / "master.fits"),
                              str(folder / "gaia.csv"), str(folder / "out"), "--stamp", "psf", "--seeds", "1"],
                             capture_output=True, text=True)
        assert run.returncode == 0, run.stdout[-2000:] + run.stderr[-2000:]
        with open(folder / "out" / "plants-1.tsv", encoding="utf-8") as fh:
            plants = list(csv.DictReader(fh, delimiter="\t"))
        with open(folder / "out" / "plants-1.catalogue.tsv", encoding="utf-8") as fh:
            entries = list(csv.DictReader(fh, delimiter="\t"))
        assert list(entries[0].keys()) == ["x", "y", "flux"], entries[0].keys()
        assert len(plants) == len(entries) > 20, (len(plants), len(entries))
        assert [(p["x"], p["y"]) for p in plants] == [(e["x"], e["y"]) for e in entries], "one entry a plant, in order"
        flux = np.array([float(e["flux"]) for e in entries])
        assert (flux > 0).all(), flux.min()
        planted = np.asarray(fits.getdata(folder / "out" / "planted-1.fits")).astype(np.float64)
        added = float((planted - m).sum())
        assert abs(added - flux.sum()) < 1e-4 * flux.sum(), (added, flux.sum())
        # A plant planted twice (once on the nebula, once on dark sky) is the same stamp: the same flux.
        assert np.allclose(flux[0::2], flux[1::2]), "the bright and the dark twin carry one stamp"
    print(f"plant_stars: {len(entries)} catalogue entries, their flux the planted light to {abs(added / flux.sum() - 1):.1e}")


def check_use():
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        rng = np.random.default_rng(6)
        master = rng.standard_normal((200, 200)).astype(np.float32)
        blank = master * 0.5
        bump = blank.copy()
        yy, xx = np.mgrid[0:200, 0:200]
        bump[np.hypot(xx - 100, yy - 100) <= 6] += 2.0
        for name, a in (("master", master), ("blank", blank), ("bump", bump), ("rgb", np.stack([bump] * 3))):
            fits.writeto(folder / f"{name}.fits", a)
        stars = [(100.0, 100.0, 4.0), (30.0, 30.0, 12.5)]       # the second is past V 11: not near anything
        moved = cu.read(folder / "master.fits", folder / "bump.fits", folder / "blank.fits", stars)
        assert moved["used"] and moved["max"] > 1.5, moved
        assert moved["stars"] == 1 and moved["near_mean"] > 10 * moved["elsewhere_mean"], moved
        # A bump over under 0.1 % of the frame (a disc of 10 px is 0.78 % of this small frame, so a 3 px one: 0.07 %) moves
        # the 99.9th percentile by nothing, and reads used only through the stars.
        tiny = blank.copy()
        tiny[np.hypot(xx - 100, yy - 100) <= 1.5] += 20.0
        fits.writeto(folder / "tiny.fits", tiny)
        few = cu.read(folder / "master.fits", folder / "tiny.fits", folder / "blank.fits")
        assert not few["used"] and few["p999"] < cu.USED_SIGMA, few
        few = cu.read(folder / "master.fits", folder / "tiny.fits", folder / "blank.fits", [(100.0, 100.0, 4.0)])
        assert few["p999"] < cu.USED_SIGMA and few["used"], few
        same = cu.read(folder / "master.fits", folder / "blank.fits", folder / "blank.fits")
        assert not same["used"] and same["max"] == 0.0, same
        colour = cu.read(folder / "master.fits", folder / "rgb.fits", folder / "blank.fits")
        assert abs(colour["max"] - moved["max"]) < 1e-6, "a colour plate reads its planes' mean"
        out = subprocess.run([sys.executable, "-I", str(HERE / "catalogue_use.py"), str(folder / "master.fits"),
                              str(folder / "blank.fits"), str(folder / "blank.fits")], capture_output=True, text=True)
        assert out.returncode == 0 and out.stdout.startswith("planes NOT USED"), out.stdout + out.stderr
    print("catalogue_use: a moved plate reads USED, near its catalogued star; an unmoved one reads NOT USED")


if __name__ == "__main__":
    check_plants()
    check_use()
    print("OK")
