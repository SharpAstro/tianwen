"""R10 (#2674, 2026-12-08): <experiments>/n2n-r9c/r9c_split_heldout.py with CLI made bin-fix (see r10_heldout.py), MODELS
R9c's seeds and R10's three, every chain plate made through bin-fix under "-chainbf" (R9c's too: the chain's own steps
are the binary's), R9c's as-trained plates reused, the sheet as wide as its columns, sheets to
<experiments>/r11/score/split-heldout. Prediction 3 reads the comet box here, as trained and through the chain.
    python -I r10_split_heldout.py
R9c's header follows.
R9c's copy of <experiments>/r8/r8_split_heldout.py (2026-12-07, after R9c shipped: R7's weak spots re-read on R9c, the
Orion core in C/2025 R3's frame turning green among them): MODELS are R7's and R9c's seeds; plates in R8's folder (R7's
and the judge's reused), sheets to <experiments>/n2n-r9c/split-heldout. R8's header follows.
R8's reported look at the newer split's held-out masters (registration "R8, pre-registered 2026-12-03": "the split's
other held-out masters, read as trained and through the chain against the judge at 1:1: the comet's head and tail and
Omega Centauri's core in HD 115190's field, NGC 1962's clusters, and the Helix"). The 2023-09-15 Helix was never
stacked (not in stack-all), so it is not read here.
Plates by r7_heldout.py's two lines (bh-bin14): as trained (--views 1 --no-stars --no-protect-cores --no-fill-digs
--keep-overshoot) and through the chain (the default remove-stars, --no-stars only), for R7's and R8's seeds;
StarXTerminator through true_mono_plant.sxt (the judge). The spot: the brightest smoothed spot 300 px from the edges
(the smoothing per field below). Sheets: a 400 px box at 1:1, row 1 as trained, row 2 through the chain; columns the
input, the judge, R7 s0, R7 s1, R8 s0, R8 s1; each box through the input box's own percentiles (r7_heldout.py's stretch).
Prints each plate's light taken from the box (r7_heldout.py's share above sky). Plates and sheets under
<scratch>/r8/split-heldout.
    python -I r8_split_heldout.py      (log via the caller's redirect)
"""
import os, subprocess, sys, time
import numpy as np
from astropy.io import fits
from PIL import Image, ImageDraw
from scipy.ndimage import uniform_filter

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
sys.path.insert(0, machine_path("experiments") + "/h4/review")
import true_mono_plant as TM

CLI = machine_path("rounds") + "/r11/bin/tianwen.exe"
LOGS = machine_path("scratch") + "/f2-logs-master"
OUT = machine_path("scratch") + "/r8/split-heldout"
SA = machine_path("rounds") + "/stack-all"
FIELDS = {  # tag: (master, label, smoothing px)
    "comet": (f"{SA}/hd115190-asi533-0511_master_C2025_R3_light_30s_-5C_OptolongL-QuadEnhance_g121_autocrop.fits", "C/2025 R3", 61),
    "omegacen": (f"{SA}/hd115190-asi533-0511_master_HD115190_light_30s_-5C_OptolongL-QuadEnhance_g121_drizzle_autocrop.fits", "Omega Cen core", 61),
    "ngc1962": (f"{SA}/helix-0831_master_NGC1962_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits", "NGC 1962", 41),
    "helix0831": (f"{SA}/helix-0831_master_HelixNebula_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits", "Helix 08-31", 101),
    "helix0717": (f"{SA}/rcw161-asi533-0717_master_HelixNebula_light_30s_-5C_OptolongL-QuadEnhance_g121_drizzle_autocrop.fits", "Helix 07-17", 101),
}
MODELS = [("R9c s0", "r9c_w3f5_s0"), ("R9c s1", "r9c_w3f5_s1"), ("R12 s0", "r12_s0"), ("R12 s1", "r12_s1"),
          ("R13 s0", "r13_s0"), ("R13 s1", "r13_s1")]   # R13 (#2695): R12's plates are reused, R13's made
SHEETS = machine_path("experiments") + "/r13/score/split-heldout"
AS_TRAINED = ["--views", "1", "--no-stars", "--no-protect-cores", "--no-fill-digs", "--keep-overshoot"]
CHAIN = ["--no-stars"]
NOWIN = 0x08000000
HALF = 200


def plate(src, model, out, extra):
    if os.path.exists(out):
        return
    t0 = time.time()
    with open(out[:-5] + ".log", "w", encoding="utf-8") as lg:
        rc = subprocess.run([CLI, "image", "remove-stars", src, "--model", f"{LOGS}/score-{model}/{model}.onnx"] + extra + ["-o", out],
                            stdout=lg, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, creationflags=NOWIN).returncode
    print(f"{time.strftime('%H:%M:%S')} {os.path.basename(os.path.dirname(out))}/{os.path.basename(out)} exit {rc} in {time.time() - t0:.0f} s", flush=True)
    if rc != 0 or not os.path.exists(out):
        raise SystemExit(f"FAILED {model} on {src}")


def load(p):
    d = np.nan_to_num(np.asarray(fits.getdata(p), np.float32))
    return d[:3] if d.ndim == 3 else np.repeat(d[None], 3, 0)


def main():
    os.makedirs(OUT, exist_ok=True)
    print(f"{time.strftime('%H:%M:%S')} start", flush=True)
    for tag, (src, label, smooth) in FIELDS.items():
        d = f"{OUT}/{tag}"
        os.makedirs(d, exist_ok=True)
        if not os.path.exists(f"{d}/sxt.fits") and not TM.sxt(src, f"{d}/sxt.fits"):
            raise SystemExit(f"FAILED StarXTerminator on {tag}")
        for _, m in MODELS:
            plate(src, m, f"{d}/{m}.fits", AS_TRAINED)
            plate(src, m, f"{d}/{m}-chainbf.fits", CHAIN)
        inp = load(src)
        sm = uniform_filter(inp.mean(0), smooth); sm[:300] = sm[-300:] = 0; sm[:, :300] = sm[:, -300:] = 0
        cy, cx = np.unravel_index(np.argmax(sm), sm.shape)
        box = (slice(None), slice(cy - HALF, cy + HALF), slice(cx - HALF, cx + HALF))
        ref = inp[box]
        lo = np.percentile(ref, 1, axis=(1, 2), keepdims=True); hi = np.percentile(ref, 99.8, axis=(1, 2), keepdims=True)
        sky = np.percentile(ref.mean(0), 10)
        rows = [[("input", None), ("StarXTerminator", "sxt")] + [(f"{l} trained", m) for l, m in MODELS],
                [("input", None), ("StarXTerminator", "sxt")] + [(f"{l} chain", f"{m}-chainbf") for l, m in MODELS]]
        sheet = Image.new("RGB", ((2 + len(MODELS)) * 404, 2 * 404), (40, 40, 40))
        line = []
        for r, row in enumerate(rows):
            for c, (name, k) in enumerate(row):
                a = ref if k is None else load(f"{d}/{k}.fits")[box]
                v = np.arcsinh(8 * np.clip((a - lo) / (hi - lo), 0, 1)) / np.arcsinh(8)
                im = Image.fromarray((255 * v.transpose(1, 2, 0)).astype(np.uint8))
                ImageDraw.Draw(im).text((6, 4), f"{label}: {name}", fill=(255, 255, 0))
                sheet.paste(im, (c * 404, r * 404))
                if k and not (r == 1 and k == "sxt"):
                    line.append(f"{name} {(ref.mean(0) - a.mean(0)).sum() / (ref.mean(0) - sky).clip(0).sum():.3f}")
        os.makedirs(SHEETS, exist_ok=True)   # R13 (#2695): its own sheets folder, made here (R12's existed already)
        sheet.save(f"{SHEETS}/sheet-{tag}.png")
        print(f"{label} at ({cx},{cy}): light taken (share of the box above sky): " + ", ".join(line), flush=True)
    print(f"{time.strftime('%H:%M:%S')} done", flush=True)


if __name__ == "__main__":
    main()
