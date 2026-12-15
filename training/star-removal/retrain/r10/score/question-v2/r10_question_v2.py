"""R9c's second seed (#2664): <experiments>/r8/review-v2/r8_question_v2.py copied here unchanged, so the rows land in this
folder and R8's and R9c's are left as they are; the two-view plates folder (OUT) is shared, R7 s1's plates are reused.
    python -I r9cs1_question_v2.py --models r7b_synth32twgm_s1,r9c_w3f5_s1,r9c_ctl_s1
R8's header follows.
R8's question at the product's TWO views (the owner, 2026-12-05: "R8 still needs 2 different rotations, right?"), for
R7 and R8 both, on the SAME planted frames as the registered one-view question (<experiments>/r8/review/r8_question.py).
This is that driver with one more edit and its own output folder:
  - mono_test2.py's BASE "--views", "1" becomes "--views", "2" (nothing else of the run line changes);
  - OUT is <scratch>/r8/review-v2, so no one-view plate is reused or overwritten (mono_test2.run skips an
    output that exists); the planted frames, their plant lists, the channel-mean masters and R4h's colour plate (the
    donor finder's input) are HARD-LINKED in from the one-view folder, so the plants are the same plants.
StarXTerminator is not run again (it has no views; its figures are the one-view folder's).
    python -I r8_question_v2.py [--models a,b]   (log via the caller's redirect)
"""
import argparse, os, re, shutil, subprocess, sys, time

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
SRC = machine_path("experiments") + "/h4/review"
HERE = os.path.dirname(os.path.abspath(__file__))
ONE = machine_path("scratch") + "/r8/review"
OUT = machine_path("scratch") + "/r8/review-v2"
SA = machine_path("rounds") + "/stack-all"
MASTERS = [
    ("lagoon-lq-2026-07-06", f"{SA}/lagoon-asi533-0706_master_LagoonNebula_light_30s_-5C_OptolongL-QuadEnhance_g121_drizzle_autocrop.fits"),
    ("lagoon-trifid-lq-2026-07-17", f"{SA}/rcw161-asi533-0717_master_Lagoon+Trifid_light_30s_-5C_OptolongL-QuadEnhance_g121_drizzle_autocrop.fits"),
]
NOWIN = 0x08000000
CLI = machine_path("rounds") + "/r10/bin-fix/tianwen.exe"   # R10 (#2674): see question/r10_question.py's header


def copy_and_edit():
    t2 = open(f"{SRC}/mono_test2.py", encoding="utf-8").read()
    t2, n1 = re.subn(r'^OUT = .*$', f'OUT = "{OUT}"', t2, count=1, flags=re.M)
    t2, n2 = re.subn(r"^MASTERS = \[.*?\]\n(?=MODELS)", "MASTERS = " + repr(MASTERS) + "\n", t2, count=1, flags=re.M | re.S)
    t2, n3 = re.subn(r"^sys\.path\.insert\(0, HERE\)$", f'sys.path.insert(0, HERE)\nsys.path.append("{SRC}")', t2, count=1, flags=re.M)
    t2, n4 = re.subn(r'^BASE = \["--views", "1", ', 'BASE = ["--views", "2", ', t2, count=1, flags=re.M)
    # R10 (#2674): the one more edit, the binary (bin-fix reads the contract's stretchWellCovered; bh-bin14 predates it)
    t2, n5 = re.subn(r'^CLI = .*$', f'CLI = "{CLI}"', t2, count=1, flags=re.M)
    if (n1, n2, n3, n4, n5) != (1, 1, 1, 1, 1):
        raise SystemExit(f"mono_test2.py edit failed ({n1}, {n2}, {n3}, {n4}, {n5})")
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
    shutil.copyfile(f"{SRC}/true_mono_plant.py", f"{HERE}/true_mono_plant.py")


def link(src, dst):
    if os.path.exists(dst):
        if os.stat(dst).st_ino != os.stat(src).st_ino:
            raise SystemExit(f"{dst} exists and is not {src}")
        return
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    os.link(src, dst)


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--models", default="r7b_synth32twgm_s0,r7b_synth32twgm_s1,r8b_synth32twgn_s0,r8b_synth32twgn_s1")
    a = p.parse_args()
    if "sxt" in a.models.split(","):
        raise SystemExit("StarXTerminator has no views: its rows are the one-view folder's")
    os.makedirs(OUT, exist_ok=True)
    copy_and_edit()
    for tag, _ in MASTERS:
        link(f"{ONE}/{tag}-mono.fits", f"{OUT}/{tag}-mono.fits")
        link(f"{ONE}/{tag}-colour-r4h_synth32_s0.fits", f"{OUT}/{tag}-colour-r4h_synth32_s0.fits")
        for sub in ("colour", "mono"):
            for s in (1, 2, 3):
                for name in (f"planted-{s}.fits", f"plants-{s}.tsv"):
                    link(f"{ONE}/plant-{tag}/{sub}/{name}", f"{OUT}/plant-{tag}/{sub}/{name}")
    sys.path.insert(0, HERE)
    import mono_test2 as M
    if M.OUT != OUT or M.BASE[:2] != ["--views", "2"]:
        raise SystemExit(f"the copy is not the two-view one: {M.OUT} {M.BASE}")
    print(f"{time.strftime('%H:%M:%S')} start; OUT {M.OUT}; BASE {M.BASE}", flush=True)
    for tag, _ in MASTERS:
        rc = subprocess.run([sys.executable, "-I", f"{HERE}/mono_plant.py", tag, "--seeds", "1,2,3", "--models", a.models],
                            cwd=HERE, stdin=subprocess.DEVNULL, creationflags=NOWIN).returncode
        print(f"{time.strftime('%H:%M:%S')} mono_plant {tag} exited {rc}", flush=True)
    print(f"{time.strftime('%H:%M:%S')} done", flush=True)


if __name__ == "__main__":
    main()
