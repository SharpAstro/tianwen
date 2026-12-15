"""R10 (#2674): <experiments>/r9c-s1/question/r9cs1_question.py with one more edit, mono_test2.CLI made bin-fix (the binary
R10's data was made with; it reads the contract's stretchWellCovered, bh-bin14 does not; on R9c s0 it gives bh-bin14's
scorecard rows to the digit, <experiments>/r10/score/r10-step.sh). StarXTerminator's and R9c's plates exist and are read
again, not made. The rows land in this folder.
    python -I r10_question.py --models r9c_w3f5_s0,r9c_w3f5_s1,r10_s0,r10_s1,r10ctl_s0
R9c's second seed's header follows.
R9c's second seed (#2664): <experiments>/r8/review/r8_question.py copied here unchanged, so the rows (mono-plant-<tag>.txt)
land in this folder and R8's and R9c's are left as they are; the planted frames and every earlier plate (OUT) are shared.
    python -I r9cs1_question.py --models r7b_synth32twgm_s1,r9c_w3f5_s1,r9c_ctl_s1   (R7 s1's plates exist: read again)
R8's header follows.
R8's question, its baseline before R8 trains (the plan's R8 registration, PR #2639): the planted stars on the held-out
L-Quad Lagoon of 2026-07-06 (and, reported, the L-Quad Lagoon with the Trifid of 2026-07-17), planted and read as the
three more Lagoon masters are: R6's review scripts mono_test2.py and mono_plant.py from <experiments>/h4/review, COPIED here
with three edits made by this driver and nothing else:
  1. mono_test2.MASTERS names these two masters (the 2026-12-01 stacks in <rounds>/stack-all);
  2. mono_test2.OUT is <scratch>/r8/review (D: is kept for the bake chain), and its path ends with the
     source folder so the modules it imports (star_take, core_cover, ...) are the review folder's own;
  3. mono_plant.py's model loop takes "sxt" through true_mono_plant.sxt (StarXTerminator as it is, judge only, bh-bin14,
     the line every judge column of the Lagoon rows used), every other model through mono_test2.run (the raw line).
Then per master: the channel-mean mono frame (mono_test2's own code), R4h's colour plate (the donor finder's input),
and mono_plant.py <tag> --seeds 1,2,3 --models sxt,r7b_synth32twgm_s0,r7b_synth32twgm_s1. R8's seeds are added to the
same planted frames after its training, by rerunning with --models r8b_...; frames and earlier plates are reused.
    python -I r8_question.py [--models a,b]   (log: <experiments>/r8/review/r8-question.log via the caller's redirect)
"""
import argparse, os, re, shutil, subprocess, sys, time

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
SRC = machine_path("experiments") + "/h4/review"
HERE = os.path.dirname(os.path.abspath(__file__))
OUT = machine_path("scratch") + "/r8/review"
SA = machine_path("rounds") + "/stack-all"
MASTERS = [
    ("lagoon-lq-2026-07-06", f"{SA}/lagoon-asi533-0706_master_LagoonNebula_light_30s_-5C_OptolongL-QuadEnhance_g121_drizzle_autocrop.fits"),
    ("lagoon-trifid-lq-2026-07-17", f"{SA}/rcw161-asi533-0717_master_Lagoon+Trifid_light_30s_-5C_OptolongL-QuadEnhance_g121_drizzle_autocrop.fits"),
]
NOWIN = 0x08000000
CLI = machine_path("rounds") + "/r10/bin-fix/tianwen.exe"


def copy_and_edit():
    t2 = open(f"{SRC}/mono_test2.py", encoding="utf-8").read()
    t2, n1 = re.subn(r'^OUT = .*$', f'OUT = "{OUT}"', t2, count=1, flags=re.M)
    t2, n2 = re.subn(r"^MASTERS = \[.*?\]\n(?=MODELS)", "MASTERS = " + repr(MASTERS) + "\n", t2, count=1, flags=re.M | re.S)
    # the review folder's other modules (star_take, core_cover, ...) are read from where they are, after these copies
    t2, n3 = re.subn(r"^sys\.path\.insert\(0, HERE\)$", f'sys.path.insert(0, HERE)\nsys.path.append("{SRC}")', t2, count=1, flags=re.M)
    # R10 (#2674): the one more edit, the binary (bin-fix reads the contract's stretchWellCovered; bh-bin14 predates it)
    t2, n5 = re.subn(r'^CLI = .*$', f'CLI = "{CLI}"', t2, count=1, flags=re.M)
    if (n1, n2, n3, n5) != (1, 1, 1, 1):
        raise SystemExit(f"mono_test2.py edit failed ({n1}, {n2}, {n3}, {n5})")
    open(f"{HERE}/mono_test2.py", "w", encoding="utf-8", newline="\n").write(t2)
    mp = open(f"{SRC}/mono_plant.py", encoding="utf-8").read()
    old_a = "                if not M.run(src0, mdl, plate0, extra):"
    new_a = "                if not (TM.sxt(src0, plate0) if mdl == \"sxt\" else M.run(src0, mdl, plate0, extra)):"
    old_b = "                    if M.run(f\"{D}/{sub}/planted-{seed}.fits\", mdl, out, extra):"
    new_b = ("                    if (TM.sxt(f\"{D}/{sub}/planted-{seed}.fits\", out) if mdl == \"sxt\"\n"
             "                            else M.run(f\"{D}/{sub}/planted-{seed}.fits\", mdl, out, extra)):")
    imp_old = "import mono_test2 as M\n"
    imp_new = "import mono_test2 as M\nimport true_mono_plant as TM\n"
    if mp.count(old_a) != 1 or mp.count(old_b) != 1 or mp.count(imp_old) != 1:
        raise SystemExit("mono_plant.py edit points not found once each")
    mp = mp.replace(old_a, new_a).replace(old_b, new_b).replace(imp_old, imp_new)
    open(f"{HERE}/mono_plant.py", "w", encoding="utf-8", newline="\n").write(mp)
    # true_mono_plant imports mono_test2 from its own folder: copy it too, so it sees these copies
    shutil.copyfile(f"{SRC}/true_mono_plant.py", f"{HERE}/true_mono_plant.py")
    stray = f"{HERE}/star_take.py"   # an earlier run copied it; it is read from SRC now
    if os.path.exists(stray):
        os.remove(stray)


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--models", default="sxt,r7b_synth32twgm_s0,r7b_synth32twgm_s1")
    a = p.parse_args()
    os.makedirs(OUT, exist_ok=True)
    copy_and_edit()
    sys.path.insert(0, HERE)
    import numpy as np
    from astropy.io import fits
    import mono_test2 as M
    print(f"{time.strftime('%H:%M:%S')} start; OUT {M.OUT}", flush=True)
    for tag, master in MASTERS:
        mono = f"{OUT}/{tag}-mono.fits"
        if not os.path.exists(mono):
            with fits.open(master, memmap=False) as f:
                d = np.asarray(f[0].data, np.float32); h = f[0].header.copy()
            if "NAXIS3" in h:
                del h["NAXIS3"]
            fits.PrimaryHDU(d[:3].mean(axis=0).astype(np.float32), header=h).writeto(mono + ".part", overwrite=True)
            os.replace(mono + ".part", mono)
        if not M.run(master, "r4h_synth32_s0", f"{OUT}/{tag}-colour-r4h_synth32_s0.fits", []):
            raise SystemExit(f"FAILED R4h's plate of {tag}")
        rc = subprocess.run([sys.executable, "-I", f"{HERE}/mono_plant.py", tag, "--seeds", "1,2,3", "--models", a.models],
                            cwd=HERE, stdin=subprocess.DEVNULL, creationflags=NOWIN).returncode
        print(f"{time.strftime('%H:%M:%S')} mono_plant {tag} exited {rc}", flush=True)
    print(f"{time.strftime('%H:%M:%S')} done", flush=True)


if __name__ == "__main__":
    main()
