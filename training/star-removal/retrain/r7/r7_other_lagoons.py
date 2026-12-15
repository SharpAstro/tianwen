"""R7's reported rows on the three more Lagoon masters, run as R6's read ran them (read-r6.md "Three more Lagoon
masters"; R6's command lines were not recorded, so this driver rebuilds them from R6's log, review/r6-other-lagoons.log,
and its args file, review/r6-lagoons-broad.args):
  1. each model's plain plates of the two colour masters, in colour and as the channels' mean with --mono-as-rgb
     (mono_test2.run, the scorer's line: one view, no core protection, no dig fill, --keep-overshoot);
  2. mono_plant.py on the one-shot-colour master with seeds 1,2,3 and on the dual-band master with seeds 1,2 (R6's log);
  3. true_mono_plant.py on the mono camera's Lagoon of 2022-06-28 (seeds 1,2, its default);
  4. neb_curve.py's broad light on the plain plates, R6's two seeds and StarXTerminator beside R7's.
The planted frames are R6's own (the scripts reuse a frame that exists), so R6's rows and R7's are on the same plants.
R6's outputs of the same names were copied to <experiments>/r6/other-lagoons-outputs first. Writes under
<rounds>/h4-review and <experiments>/h4/review. No training.
    python -I r7_other_lagoons.py        (log: <experiments>/h4/review/r7-other-lagoons.log, via the caller's redirect)
"""
import os, subprocess, sys, time

sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
REVIEW = machine_path("experiments") + "/h4/review"
sys.path.insert(0, REVIEW)
import mono_test2 as M

MODELS = ["r7b_synth32twgm_s0", "r7b_synth32twgm_s1"]
BESIDE = ["r6b_synth32twg_s0", "r6b_synth32twg_s1"]
MONO_MASTER = ("lagoon-mm-2022-06-28", machine_path("datasets") + "/2026-10-12-full/session-masters/ZWO-ASI294MM_Luminance_"
               "Lagoon-and-Trifid_2022-06-28_ZWO ASI294MM_Trifit + Lagoon 250mm 30s LUM_Luminance.fits")
SEEDS = {"lagoon-osc-2023-08-03": "1,2,3", "lagoon-nb-2023-08-09": "1,2"}
NOWIN = 0x08000000


def step(args):
    print(f"{time.strftime('%H:%M:%S')} {' '.join(args)}", flush=True)
    rc = subprocess.run([sys.executable, "-I"] + args, cwd=REVIEW, stdin=subprocess.DEVNULL, creationflags=NOWIN).returncode
    print(f"{time.strftime('%H:%M:%S')} exited {rc}", flush=True)
    if rc != 0:
        raise SystemExit(f"FAILED: {args[0]} exited {rc}")


def main():
    print(f"{time.strftime('%H:%M:%S')} start", flush=True)
    pairs = []
    for tag, master in M.MASTERS:
        mono = f"{M.OUT}/{tag}-mono.fits"
        if not os.path.exists(mono):
            raise SystemExit(f"FAILED: no {mono} (R6's run made it)")
        for m in MODELS:
            col, mon = f"{M.OUT}/{tag}-colour-{m}.fits", f"{M.OUT}/{tag}-mono-{m}.fits"
            if not (M.run(master, m, col, []) and M.run(mono, m, mon, ["--mono-as-rgb"])):
                raise SystemExit(f"FAILED plates of {m} on {tag}")
        for m in ["sxt"] + BESIDE + MODELS:
            col = f"{M.OUT}/{tag}-colour-{m}.fits"
            if os.path.exists(col):
                pairs.append(f"{m} colour|{tag}={master}={col}")
            mon = f"{M.OUT}/{tag}-mono-{m}.fits"
            if m != "sxt" and os.path.exists(mon):
                pairs.append(f"{m} MONO|{tag}={mono}={mon}")
    for tag, seeds in SEEDS.items():
        step(["mono_plant.py", tag, "--seeds", seeds, "--models", ",".join(MODELS)])
    step(["true_mono_plant.py", f"{MONO_MASTER[0]}={MONO_MASTER[1]}", "--models", ",".join(MODELS)])
    with open(f"{REVIEW}/r7-lagoons-broad.args", "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(pairs) + "\n")
    step(["neb_curve.py", f"{REVIEW}/r7-lagoons-curve.tsv"] + pairs)
    print(f"{time.strftime('%H:%M:%S')} done", flush=True)


if __name__ == "__main__":
    main()
