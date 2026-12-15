"""R10 (#2674, 2026-12-08): the owner's 1:1 look before any ship call. One row per fault spot of the registration, one
column per remover (the input, StarXTerminator the judge, R9c seed 0 that ships today, R10's two seeds, R10's control),
each crop at 1:1 (one screen pixel per image pixel), every column of a row through the input crop's own percentiles
(r9c_heldout.py's stretch: 1st to 99.8th, asinh 8), so a row compares like with like. Reads the plates the scoring made;
writes PNGs only.

    python -I r10_owner_sheets.py        -> <rounds>/r10/look/r10-faults-1to1.png and one PNG per row
"""
import os

import numpy as np
from astropy.io import fits
from PIL import Image, ImageDraw

import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
OUT = machine_path("rounds") + "/r13/look"
S = machine_path("datasets") + "/2026-10-12-full/session-masters"
PL = machine_path("rounds") + "/r4g/pleiades"
PL4 = machine_path("rounds") + "/r4g/pleiades-0104"
W = machine_path("scratch") + "/f2-whole-master"
NEW = machine_path("rounds") + "/newmasters-plates/ngc1365"
SPLIT = machine_path("scratch") + "/r8/split-heldout/comet"
PLEIADES5 = f"{S}/iTelescope-T68_No-Filter_Pleiades_2022-01-05_ASCOM_M45_Color.fits"
PLEIADES4 = f"{S}/iTelescope-T68_No-Filter_Pleiades_2022-01-04_ASCOM_M45_Color.fits"
# R13 (#2695): R13's seeds, with R12's seed 0 beside (the same data less the kept cores).
COLS = [("input", None), ("judge (SXT)", "sxt"), ("R9c s0 (ships)", "r9c_w3f5_s0"), ("R13 s0", "r13_s0"),
        ("R13 s1", "r13_s1"), ("R12 s0 (R12)", "r12_s0")]
HALF = 150


def pleiad(master, folder, x, y, label):
    def path(k):
        return f"{folder}/sxt_starless.fits" if k == "sxt" else f"{folder}/{k}-trained_starless.fits"
    return (label, master, x, y, path)


ROWS = [
    pleiad(PLEIADES5, PL, 3262, 2160, "Alcyone 2022-01-05 (P1)"),
    pleiad(PLEIADES5, PL, 3980, 1015, "Maia 2022-01-05 (P1)"),
    pleiad(PLEIADES4, PL4, 3906, 1210, "Maia 2022-01-04 (P1)"),
    ("NGC 1365 nucleus (P2), as trained",
     machine_path("rounds") + "/stack-ngc1365-1017/master_GreatBarredSpiralGalaxy_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits",
     2031, 1406, lambda k: f"{NEW}/{k}.fits"),
    ("M31 nucleus (P2), as trained", machine_path("starnet") + "/Andromeda_Galaxy-RGB-session_1.fits", 2071, 1487,
     lambda k: f"{W}/w-{k}/andromeda_starless.fits"),
    ("Orion core in C/2025 R3's frame (P3), as trained",
     machine_path("rounds") + "/stack-all/hd115190-asi533-0511_master_C2025_R3_light_30s_-5C_OptolongL-QuadEnhance_g121_autocrop.fits",
     1353, 2697, lambda k: f"{SPLIT}/{k}.fits"),
    ("Orion core (P3), through the chain",
     machine_path("rounds") + "/stack-all/hd115190-asi533-0511_master_C2025_R3_light_30s_-5C_OptolongL-QuadEnhance_g121_autocrop.fits",
     1353, 2697, lambda k: f"{SPLIT}/{k}.fits" if k == "sxt" else f"{SPLIT}/{k}-chainbf.fits"),
    ("Lagoon core, Sagittarius OIII (guard), as trained", machine_path("starnet") + "/Sag_Triplet_OIII-RGB-session_1.fits", 1929, 1337,
     lambda k: f"{W}/w-{k}/sag_starless.fits"),
]


def crop(p, x, y):
    with fits.open(p, memmap=True) as f:
        d = f[0].data
        if d.ndim == 2:
            c = np.asarray(d[y - HALF:y + HALF, x - HALF:x + HALF], np.float32)[None].repeat(3, 0)
        else:
            c = np.asarray(d[:3, y - HALF:y + HALF, x - HALF:x + HALF], np.float32)
    return np.nan_to_num(c)


def main():
    os.makedirs(OUT, exist_ok=True)
    tile = 2 * HALF + 4
    sheet = Image.new("RGB", (len(COLS) * tile, len(ROWS) * tile), (40, 40, 40))
    for r, (label, master, x, y, path) in enumerate(ROWS):
        ref = crop(master, x, y)
        lo = np.percentile(ref, 1, axis=(1, 2), keepdims=True)
        hi = np.percentile(ref, 99.8, axis=(1, 2), keepdims=True)
        row = Image.new("RGB", (len(COLS) * tile, tile), (40, 40, 40))
        for c, (name, k) in enumerate(COLS):
            p = master if k is None else path(k)
            if k is not None and not os.path.exists(p):
                im = Image.new("RGB", (2 * HALF, 2 * HALF), (60, 0, 0))
                ImageDraw.Draw(im).text((6, 20), "no plate", fill=(255, 255, 255))
            else:
                a = ref if k is None else crop(p, x, y)
                v = np.arcsinh(8 * np.clip((a - lo) / (hi - lo), 0, 1)) / np.arcsinh(8)
                im = Image.fromarray((255 * v.transpose(1, 2, 0)).astype(np.uint8))
            ImageDraw.Draw(im).text((6, 4), name, fill=(255, 255, 0))
            if c == 0:
                ImageDraw.Draw(im).text((6, 2 * HALF - 14), label, fill=(255, 255, 0))
            row.paste(im, (c * tile, 0))
        row.save(f"{OUT}/row-{r + 1}.png")
        sheet.paste(row, (0, r * tile))
        print(f"row {r + 1}: {label}", flush=True)
    os.makedirs(OUT, exist_ok=True)
    sheet.save(f"{OUT}/r13-faults-1to1.png")
    print(f"written {OUT}/r13-faults-1to1.png")


if __name__ == "__main__":
    main()
