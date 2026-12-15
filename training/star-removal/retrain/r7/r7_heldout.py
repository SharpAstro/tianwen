"""R7's read of the held-out masters (registration "R7, pre-registered 2026-12-01": "After R7 the same masters are re-read
the same way"), rebuilt from the 12-01 first look's own commands (found in the session transcript, since
<experiments>/r6/new-test-masters.md names the folders but not the commands):
  plates as trained: tianwen image remove-stars <master> --model <onnx> --views 1 --no-stars --no-protect-cores
    --no-fill-digs --keep-overshoot (bh-bin14), into <rounds>/sculptor-plates and newmasters-plates/<t>/;
  NGC 1365 through the chain: the model with remove-stars' defaults (--no-stars only). The 12-01 chain command was not
    found in the transcript; "the default remove-stars" is what the notes say, so this is that, stated as a rebuild;
  the light taken from a 400 px box as a share of the box's light above sky (12-01's measure, its spots and its snap),
    and 1:1 sheets of each box with R6 and R7 beside the judge.
Existing plates are reused (R5b, R6 and the judge's from 12-01). Writes plates on D: and sheets to R7_SHEETS (the
repo copy's default; the run of 2026-12-03 wrote them to the session's scratchpad).
    python -I r7_heldout.py
"""
import os, subprocess, time
import numpy as np
from astropy.io import fits
from PIL import Image, ImageDraw
from scipy.ndimage import uniform_filter

import sys
sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
CLI = machine_path("rounds") + "/bh-bin14/tianwen.exe"
LOGS = machine_path("scratch") + "/f2-logs-master"
SCRATCH = os.environ.get("R7_SHEETS", machine_path("experiments") + "/r7/r7-heldout")
NEW = machine_path("rounds") + "/newmasters-plates"
MASTERS = {
    "sculptor": (machine_path("rounds") + "/sculptor-2026-10-17-dark/master_SculptorGalaxy_light_120s_-5C_OptolongL-QuadEnhance_g120_drizzle_autocrop.fits",
                 machine_path("rounds") + "/sculptor-plates"),
    "ngc1365": (machine_path("rounds") + "/stack-ngc1365-1017/master_GreatBarredSpiralGalaxy_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits", f"{NEW}/ngc1365"),
    "helix": (machine_path("rounds") + "/stack-helix-lmc-0910-0912/master_HelixNebula_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits", f"{NEW}/helix"),
    "lmc": (machine_path("rounds") + "/stack-helix-lmc-0910-0912/master_LMC_light_60s_-5C_IDASD3LPS_g1600_11MMODE_drizzle_autocrop.fits", f"{NEW}/lmc"),
}
# 12-01's spots: a guess snapped to the brightest 41 px-smoothed spot within 150 px; the Sculptor's galaxy is the
# brightest 61 px-smoothed spot 300 px or more from every edge.
SPOTS = {"sculptor": [("NGC 253", None)], "ngc1365": [("NGC 1365", (2060, 1414)), ("NGC 1399", (1472, 2135))],
         "helix": [("Helix", (2017, 1389))], "lmc": [("30 Doradus", (1986, 2044))]}
NEW_MODELS = ["r7b_synth32twgm_s0", "r7b_synth32twgm_s1"]
NETS = [("input", None), ("StarXTerminator", "sxt"), ("R5b s0", "r5b_synth32tw_s0"), ("R5b s1", "r5b_synth32tw_s1"),
        ("R6 s0", "r6b_synth32twg_s0"), ("R6 s1", "r6b_synth32twg_s1"), ("R7 s0", "r7b_synth32twgm_s0"), ("R7 s1", "r7b_synth32twgm_s1")]
NOWIN = 0x08000000
AS_TRAINED = ["--views", "1", "--no-stars", "--no-protect-cores", "--no-fill-digs", "--keep-overshoot"]


def plate(src, model, out, extra):
    if os.path.exists(out):
        return
    t0 = time.time()
    with open(out[:-5] + ".log", "w", encoding="utf-8") as lg:
        rc = subprocess.run([CLI, "image", "remove-stars", src, "--model", f"{LOGS}/score-{model}/{model}.onnx"] + extra + ["-o", out],
                            stdout=lg, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, creationflags=NOWIN).returncode
    print(f"{time.strftime('%H:%M:%S')} {os.path.basename(out)} exit {rc} in {time.time() - t0:.0f} s", flush=True)
    if rc != 0 or not os.path.exists(out):
        raise SystemExit(f"FAILED {model} on {src}")


def load(p):
    d = np.nan_to_num(np.asarray(fits.getdata(p), np.float32))
    return d[:3] if d.ndim == 3 else np.repeat(d[None], 3, 0)


def main():
    os.makedirs(SCRATCH, exist_ok=True)
    for t, (src, out) in MASTERS.items():
        for m in NEW_MODELS:
            plate(src, m, f"{out}/{m}.fits", AS_TRAINED)
    for m in NEW_MODELS:
        plate(MASTERS["ngc1365"][0], m, f"{NEW}/ngc1365/{m}-chain.fits", ["--no-stars"])
    half = 200
    for t, spots in SPOTS.items():
        src, out = MASTERS[t]
        inp = load(src)
        plates = {k: load(f"{out}/{k}.fits") for _, k in NETS if k}
        for name, guess in spots:
            if guess is None:
                sm = uniform_filter(inp.mean(0), 61); sm[:300] = sm[-300:] = 0; sm[:, :300] = sm[:, -300:] = 0
                cy2, cx2 = np.unravel_index(np.argmax(sm), sm.shape)
            else:
                cx, cy = guess
                lum = uniform_filter(inp.mean(0), 41)
                y0, x0 = max(cy - 150, half), max(cx - 150, half)
                win = lum[y0:cy + 150, x0:cx + 150]; dy, dx = np.unravel_index(np.argmax(win), win.shape); cy2, cx2 = y0 + dy, x0 + dx
            box = (slice(None), slice(cy2 - half, cy2 + half), slice(cx2 - half, cx2 + half))
            ref = inp[box]; lo = np.percentile(ref, 1, axis=(1, 2), keepdims=True); hi = np.percentile(ref, 99.8, axis=(1, 2), keepdims=True)
            sky = np.percentile(ref.mean(0), 10)
            tiles, line = [], []
            for label, k in NETS:
                a = ref if k is None else plates[k][box]
                v = np.arcsinh(8 * np.clip((a - lo) / (hi - lo), 0, 1)) / np.arcsinh(8)
                im = Image.fromarray((255 * v.transpose(1, 2, 0)).astype(np.uint8)); ImageDraw.Draw(im).text((6, 4), f"{name}: {label}", fill=(255, 255, 0)); tiles.append(im)
                if k:
                    line.append(f"{label} {(ref.mean(0) - a.mean(0)).sum() / (ref.mean(0) - sky).clip(0).sum():.3f}")
            sheet = Image.new("RGB", (4 * 404, 2 * 404), (40, 40, 40))
            for i, im in enumerate(tiles):
                sheet.paste(im, ((i % 4) * 404, (i // 4) * 404))
            sheet.save(f"{SCRATCH}/sheet-{t}-{name.replace(' ', '')}.png")
            print(f"{name} at ({cx2},{cy2}): light taken (share of the box above sky): " + ", ".join(line), flush=True)
    print(f"{time.strftime('%H:%M:%S')} done", flush=True)


if __name__ == "__main__":
    main()
