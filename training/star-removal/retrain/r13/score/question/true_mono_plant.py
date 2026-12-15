"""The review of R5a: the planted-star test of the scorecard on ANOTHER true mono master (a mono camera's one-plane
session master from the archive, never trained on), ours beside the judge. Is the Sagittarius master's reading (the
judge far ahead of our nets on bright nebula) what a mono camera's frame gives, or that master's own?

    python -I true_mono_plant.py <tag>=<one-plane master> [--seeds 1,2] [--models a,b,c]

mono_plant.py's method on one plane (plant_stars.py's stamps; the field's stars from R4h's own plate of the master,
since no catalogue is at hand). Every remover as the scorecard runs a mono master: ours with --mono-as-rgb, one view,
no core protection, no dig fill, --keep-overshoot; StarXTerminator as it is, judge only. Read by the repo's
plant_read.py, and neb_curve.py's broad light by level. Frames and plates under
D:/temp/tianwen-scratch/h4-review/plant-<tag>. Resumable. No training."""
import argparse, os, subprocess, sys, time
import numpy as np
from astropy.io import fits
from scipy.ndimage import uniform_filter, maximum_filter
from scipy.spatial import cKDTree

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.environ.get("TIANWEN_REPO") or os.path.abspath(os.path.join(HERE, "..", "..", "..", "..", "..", ".."))
sys.path.insert(0, HERE)
import mono_test2 as M

READ = os.path.join(REPO, "training", "star-removal", "retrain", "frozen", "r16-score", "plant_read.py")
if not os.path.isfile(READ):
    sys.exit(f"plant_read.py not found: {READ} (set TIANWEN_REPO to the tianwen folder)")
BRIGHT, DARK, B, R = 20.0, 5.0, 32, 10
LO, HI = 7.0, 150.0
NOWIN = 0x08000000


def sxt(src, out):
    if os.path.exists(out):
        return True
    part = out[:-5] + ".part.fits"
    if os.path.exists(part):
        os.remove(part)
    with open(out[:-5] + ".log", "w", encoding="utf-8") as lg:
        rc = subprocess.run([M.CLI, "image", "remove-stars", src, "--no-stars", "--no-protect-cores", "-o", part], stdout=lg,
                            stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, creationflags=NOWIN).returncode
    if rc != 0 or not os.path.exists(part):
        print(f"FAILED sxt on {src} (exit {rc})", flush=True); return False
    os.replace(part, out); return True


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("spec"); p.add_argument("--seeds", default="1,2"); p.add_argument("--models", default=",".join(M.MODELS))
    a = p.parse_args()
    tag, master = a.spec.split("=", 1)
    models = a.models.split(",")
    seeds = [int(s) for s in a.seeds.split(",")]
    D = f"{M.OUT}/plant-{tag}"
    os.makedirs(D, exist_ok=True)
    with fits.open(master, memmap=False) as f:
        hdr = f[0].header.copy(); m = np.nan_to_num(np.asarray(f[0].data, np.float64))
    if m.ndim != 2:
        raise SystemExit("a one-plane master is expected")
    H, W = m.shape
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

    ref = f"{M.OUT}/{tag}-mono-r4h_synth32_s0.fits"
    if not M.run(master, "r4h_synth32_s0", ref, ["--mono-as-rgb"]):
        raise SystemExit("no reference plate")
    plate = np.nan_to_num(np.asarray(fits.getdata(ref), np.float64))
    plate = plate if plate.ndim == 2 else plate[:3].mean(axis=0)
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
        q = m[y - R:y + R + 1, x - R:x + R + 1]
        stamp = (q - np.median(q[far])) * taper
        light = row_light(stamp) / noise
        if LO <= light < HI:
            donors.append((x, y, -2.5 * np.log10(max(lt, 1e-6)), light, stamp))
    print(f"{tag}: frame {W}x{H}; sky noise {noise:.4g}; {len(px)} stars in R4h's layer; {len(donors)} donors of {LO:g} to {HI:g} sky sigma on dark sky; "
          f"{int((lvl >= BRIGHT).sum())} bright blocks, {int((lvl < DARK).sum())} dark blocks", flush=True)
    logl = np.log([d[3] for d in donors])

    def local_noise(x, y):
        q = m[y - R:y + R + 1, x - R:x + R + 1]
        return 1.4826 * float(np.median(np.abs(np.diff(q, axis=1)))) / np.sqrt(2) / noise

    for seed in seeds:
        if os.path.exists(f"{D}/plants-{seed}.tsv") and os.path.exists(f"{D}/planted-{seed}.fits"):
            continue
        rng = np.random.default_rng(seed)
        planted = m.copy()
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
                planted[y - R:y + R + 1, x - R:x + R + 1] += stamp
                rows.append((kind, x, y, dx, dy, mag, light, float(lvl[y // B, x // B]), local_noise(x, y)))
        fits.writeto(f"{D}/planted-{seed}.fits", planted.astype(np.float32), hdr, overwrite=True)
        with open(f"{D}/plants-{seed}.tsv", "w", encoding="utf-8", newline="\n") as f:
            f.write("kind\tx\ty\tdonor_x\tdonor_y\tmag\tlight\tlevel\tlocal_noise\n")
            for r in rows:
                f.write(f"{r[0]}\t{r[1]}\t{r[2]}\t{r[3]}\t{r[4]}\t{r[5]:.2f}\t{r[6]:.2f}\t{r[7]:.1f}\t{r[8]:.2f}\n")
        print(f"seed {seed}: {n} donors planted twice ({len(bright)} bright spots, {len(dark)} dark spots found)", flush=True)

    lst = []
    with open(f"{HERE}/true-mono-plant-{tag}.txt", "w", encoding="utf-8", newline="\n") as fo:
        for mdl in ["sxt"] + models:
            plate0 = f"{M.OUT}/{tag}-mono-{mdl}.fits"
            ok0 = sxt(master, plate0) if mdl == "sxt" else M.run(master, mdl, plate0, ["--mono-as-rgb"])
            if not ok0:
                continue
            lst.append((f"{mdl}|{tag}", master, plate0))
            args = []
            for seed in seeds:
                out = f"{D}/{mdl}-{seed}.fits"
                okk = sxt(f"{D}/planted-{seed}.fits", out) if mdl == "sxt" else M.run(f"{D}/planted-{seed}.fits", mdl, out, ["--mono-as-rgb"])
                if okk:
                    args.append(f"{seed}={out}")
            r = subprocess.run([sys.executable, "-I", READ, master, plate0, D, mdl] + args, capture_output=True, text=True, creationflags=NOWIN)
            text = r.stdout + (("\n" + r.stderr) if r.returncode else "")
            fo.write(text + "\n"); fo.flush()
            print(text, flush=True)
    with open(f"{HERE}/true-mono-{tag}-pairs.tsv", "w", encoding="utf-8", newline="\n") as f:
        for q in lst:
            f.write("\t".join(q) + "\n")
    subprocess.run([sys.executable, "-I", os.path.join(HERE, "neb_curve.py"), f"{HERE}/true-mono-{tag}-curve.tsv", "--list",
                    f"{HERE}/true-mono-{tag}-pairs.tsv", "--jobs", "4"], creationflags=NOWIN)
    print(f"{time.strftime('%H:%M:%S')} done", flush=True)
