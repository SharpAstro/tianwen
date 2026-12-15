"""The review of R5a: the planted-star test of the scorecard (plant_stars.py, plant_read.py), made on a THREE-CHANNEL
master of the Lagoon and read twice: with the frame in colour, and with the same planted frame as mono (its channels'
mean, run with --mono-as-rgb as the scorecard's Sagittarius master is). The same real stars, at the same spots, on the
same nebula; only how the frame is handed to the net differs.

    python -I mono_plant.py <tag> [--seeds 1,2] [--models a,b,c]

plant_stars.py's method, per channel: a donor is a faint star on dark sky (its 32 px block under 5 sky sigma over the
frame's sky), its stamp the master's 21 px patch less the median of the ring 7.5 to 10 px out, tapered from 1 at 4.5 px
to 0 at 7.5 px, cut from each channel; each donor is added twice at whole-pixel offsets, on bright nebula (a block 20
sky sigma or more over the sky) and on dark sky. The one difference from the scorecard's test: this master has no
catalogue at hand, so the stars are taken from R4h's own colour plate of it (the peaks of master less plate, luminance):
a donor has no other such star within 2.5 mag of it inside 12 px, and a spot none of 20 sky sigma of disc light or more
within 8 px, and no other plant within 14 px. Then, per model: its plate of each planted frame in colour and as mono,
and plant_read.py (the repo's) on each. Plates and frames under D:/temp/tianwen-scratch/h4-review/plant-<tag>. Resumable.
No training; existing weights."""
import argparse, os, subprocess, sys, time
import numpy as np
from astropy.io import fits
from scipy.ndimage import uniform_filter, maximum_filter
from scipy.spatial import cKDTree

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.environ.get("TIANWEN_REPO") or os.path.abspath(os.path.join(HERE, "..", "..", "..", "..", "..", ".."))
sys.path.insert(0, HERE)
import mono_test2 as M
import true_mono_plant as TM

READ = os.path.join(REPO, "training", "star-removal", "retrain", "frozen", "r16-score", "plant_read.py")
if not os.path.isfile(READ):
    sys.exit(f"plant_read.py not found: {READ} (set TIANWEN_REPO to the tianwen folder)")
BRIGHT, DARK, B, R = 20.0, 5.0, 32, 10
LO, HI = 7.0, 150.0
NOWIN = 0x08000000

if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("tag"); p.add_argument("--seeds", default="1,2"); p.add_argument("--models", default=",".join(M.MODELS))
    a = p.parse_args()
    master = dict(M.MASTERS)[a.tag]
    models = a.models.split(",")
    seeds = [int(s) for s in a.seeds.split(",")]
    D = f"{M.OUT}/plant-{a.tag}"
    os.makedirs(f"{D}/colour", exist_ok=True); os.makedirs(f"{D}/mono", exist_ok=True)
    with fits.open(master, memmap=False) as f:
        hdr = f[0].header.copy(); raw = np.nan_to_num(np.asarray(f[0].data, np.float64))
    if raw.ndim != 3:
        raise SystemExit("a three-channel master is expected")
    raw = raw[:3]
    m = raw.mean(axis=0)
    H, W = m.shape
    hmono = hdr.copy()
    if "NAXIS3" in hmono:
        del hmono["NAXIS3"]
    mono0 = f"{M.OUT}/{a.tag}-mono.fits"
    noise = 1.4826 * float(np.median(np.abs(np.diff(m[::3], axis=1)))) / np.sqrt(2)
    bh, bw = H // B, W // B
    lvl = np.median(m[:bh * B, :bw * B].reshape(bh, B, bw, B).transpose(0, 2, 1, 3).reshape(bh, bw, -1), axis=2)
    lvl = (lvl - np.percentile(lvl, 5)) / noise
    yy, xx = np.mgrid[-R:R + 1, -R:R + 1]
    rr = np.hypot(xx, yy)
    taper = np.clip((7.5 - rr) / 3.0, 0.0, 1.0)
    taper = 0.5 - 0.5 * np.cos(np.pi * taper)
    far = (rr >= 7.5) & (rr <= 10.0)
    disc = rr <= 2.0
    ring = (rr >= 5.0) & (rr <= 9.0)

    def row_light(q):
        return float((q - np.median(q[ring]))[disc].sum())

    # the stars of the field, from R4h's own colour plate of it
    plate = np.nan_to_num(np.asarray(fits.getdata(f"{M.OUT}/{a.tag}-colour-r4h_synth32_s0.fits"), np.float64))[:3].mean(axis=0)
    layer = m - plate
    L3 = uniform_filter(layer, 3)
    pk = (L3 == maximum_filter(L3, 5)) & (L3 >= 3 * noise)
    pk[:16] = pk[-16:] = False; pk[:, :16] = pk[:, -16:] = False
    py, px = np.nonzero(pk)
    light_all = np.array([row_light(layer[y - R:y + R + 1, x - R:x + R + 1]) / noise for y, x in zip(py, px)])
    ok = light_all > 0
    py, px, light_all = py[ok], px[ok], light_all[ok]
    tree = cKDTree(np.stack([px, py], axis=1))
    donors = []
    for i, (x, y, lt) in enumerate(zip(px, py, light_all)):
        if not (16 <= x < bw * B - 16 and 16 <= y < bh * B - 16) or lvl[y // B, x // B] >= DARK:
            continue
        if any(j != i and light_all[j] > lt / 10.0 for j in tree.query_ball_point((x, y), 12.0)):
            continue
        q = raw[:, y - R:y + R + 1, x - R:x + R + 1]
        stamp = np.stack([(q[c] - np.median(q[c][far])) * taper for c in range(3)])
        light = row_light(stamp.mean(axis=0)) / noise
        if LO <= light < HI:
            donors.append((x, y, -2.5 * np.log10(max(lt, 1e-6)), light, stamp))
    print(f"{a.tag}: sky noise {noise:.4g}; {len(px)} stars in R4h's layer; {len(donors)} donors of {LO:g} to {HI:g} sky sigma on dark sky; "
          f"{int((lvl >= BRIGHT).sum())} bright blocks, {int((lvl < DARK).sum())} dark blocks", flush=True)
    logl = np.log([d[3] for d in donors])

    def local_noise(x, y):
        q = m[y - R:y + R + 1, x - R:x + R + 1]
        return 1.4826 * float(np.median(np.abs(np.diff(q, axis=1)))) / np.sqrt(2) / noise

    for seed in seeds:
        if os.path.exists(f"{D}/colour/plants-{seed}.tsv") and os.path.exists(f"{D}/mono/planted-{seed}.fits"):
            continue
        rng = np.random.default_rng(seed)
        planted = raw.copy()
        spots = []

        def free(x, y):
            if not (16 <= x < bw * B - 16 and 16 <= y < bh * B - 16):
                return False
            if any(light_all[j] >= 20.0 for j in tree.query_ball_point((x, y), 8.0)):
                return False
            return all((x - sx) ** 2 + (y - sy) ** 2 >= 14 ** 2 for sx, sy in spots)

        def place(blocks, n):
            got = []
            for by, bx in blocks:
                k = 0
                for _ in range(200):
                    if k == n:
                        break
                    x, y = int(bx * B + rng.integers(0, B)), int(by * B + rng.integers(0, B))
                    if free(x, y):
                        spots.append((x, y)); got.append((x, y)); k += 1
            return got

        bright_blocks = [tuple(v) for v in np.argwhere(lvl >= BRIGHT)]
        # at most 150 bright blocks, drawn at random, so a seed's plants stay near the scorecard's count
        if len(bright_blocks) > 150:
            bright_blocks = [bright_blocks[j] for j in rng.permutation(len(bright_blocks))[:150]]
        bright = place(bright_blocks, 1)
        dark_blocks = [tuple(v) for v in np.argwhere(lvl < DARK)]
        order = rng.permutation(len(dark_blocks))
        dark = place([dark_blocks[j] for j in order[:len(bright)]], 1)
        n = min(len(bright), len(dark))
        want = rng.uniform(logl.min(), logl.max(), n)
        rows, used = [], set()
        for k in range(n):
            j = int(np.argmin(np.abs(logl - want[k]) + np.where(np.isin(np.arange(len(donors)), list(used)), 1e9, 0.0)))
            used.add(j)
            dx, dy, mag, light, stamp = donors[j]
            for kind, (x, y) in (("bright", bright[k]), ("dark", dark[k])):
                planted[:, y - R:y + R + 1, x - R:x + R + 1] += stamp
                rows.append((kind, x, y, dx, dy, mag, light, float(lvl[y // B, x // B]), local_noise(x, y)))
        fits.writeto(f"{D}/colour/planted-{seed}.fits", planted.astype(np.float32), hdr, overwrite=True)
        # The mono planted master is the unplanted mean plus the planted light's channel mean, absent exactly where
        # the unplanted mean is. (Until 2026-11-30 it was planted.mean(axis=0): a pixel absent in one or two channels
        # was averaged with zeros, became the frame's darkest present pixel, and the product, which takes its black
        # point from that pixel, stretched the planted frames 8.6 times softer than the unplanted one. Those rows
        # are void; see findings.md, section 20.)
        mono0d = np.squeeze(np.asarray(fits.getdata(mono0), np.float32))
        present0 = np.isfinite(mono0d) & (mono0d != 0)
        pm = mono0d.copy()
        pm[present0] = (mono0d[present0] + (planted - raw).mean(axis=0)[present0]).astype(np.float32)
        fits.writeto(f"{D}/mono/planted-{seed}.fits", pm, hmono, overwrite=True)
        for sub in ("colour", "mono"):
            with open(f"{D}/{sub}/plants-{seed}.tsv", "w", encoding="utf-8", newline="\n") as f:
                f.write("kind\tx\ty\tdonor_x\tdonor_y\tmag\tlight\tlevel\tlocal_noise\n")
                for r in rows:
                    f.write(f"{r[0]}\t{r[1]}\t{r[2]}\t{r[3]}\t{r[4]}\t{r[5]:.2f}\t{r[6]:.2f}\t{r[7]:.1f}\t{r[8]:.2f}\n")
        print(f"seed {seed}: {n} donors planted twice ({len(bright)} bright spots, {len(dark)} dark spots found)", flush=True)

    with open(f"{HERE}/mono-plant-{a.tag}.txt", "w", encoding="utf-8", newline="\n") as fo:
        for mdl in models:
            for sub, src0, plate0, extra in (("colour", master, f"{M.OUT}/{a.tag}-colour-{mdl}.fits", []),
                                             ("mono", mono0, f"{M.OUT}/{a.tag}-mono-{mdl}.fits", ["--mono-as-rgb"])):
                if not (TM.sxt(src0, plate0) if mdl == "sxt" else M.run(src0, mdl, plate0, extra)):
                    continue
                args = []
                for seed in seeds:
                    out = f"{D}/{sub}/{mdl}-{seed}.fits"
                    if (TM.sxt(f"{D}/{sub}/planted-{seed}.fits", out) if mdl == "sxt"
                            else M.run(f"{D}/{sub}/planted-{seed}.fits", mdl, out, extra)):
                        args.append(f"{seed}={out}")
                r = subprocess.run([sys.executable, "-I", READ, src0, plate0, f"{D}/{sub}", f"{mdl} {sub}"] + args,
                                   capture_output=True, text=True, creationflags=NOWIN)
                text = r.stdout + (("\n" + r.stderr) if r.returncode else "")
                fo.write(text + "\n"); fo.flush()
                print(text, flush=True)
    print(f"{time.strftime('%H:%M:%S')} done", flush=True)
