"""The review of R5a: the mono question on the Lagoon itself. The scorecard's Lagoon rows are read on a one-plane
master put in all three channels. The archive holds three-channel masters of the same object; each is run through a net
twice, as it is and as its channels' mean in all three channels, and the two plates are set side by side.

    python -I mono_test2.py

Per master and model: neb_curve.py's broad light by the nebula's level (the Lagoon guard's statistic), colour beside mono;
and star_take.py's count with the model's own COLOUR plate as the reference: of the stars the net takes when the frame
is colour, the share it leaves when the same frame is mono. No training; existing weights; the scorer's own line
(one view, no core protection, no dig fill, --keep-overshoot). Plates under <rounds>/h4-review. Resumable."""
import os, subprocess, sys, time
import numpy as np
from astropy.io import fits

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import star_take as ST

sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
CLI = machine_path("rounds") + "/bh-bin14/tianwen.exe"
LOGS = machine_path("scratch") + "/f2-logs-master"
OUT = machine_path("rounds") + "/h4-review"
S = machine_path("datasets") + "/2026-10-12-full/session-masters"
MASTERS = [("lagoon-osc-2023-08-03", f"{S}/Uranus-C-IMX585_Baader-Semi-APO_Lagoon-and-Trifid_2023-08-03_Uranus-C (IMX585)_M 8 + M 20_Baader Semi-APO.fits"),
           ("lagoon-nb-2023-08-09", f"{S}/Uranus-C-IMX585_Optolong-L-Ultimate-3nm_Lagoon-and-Trifid_2023-08-09_Uranus-C (IMX585)_M8 M20 OIII HA_Optolong L-Ultimate 3nm.fits")]
MODELS = ["r4h_synth32_s0", "r5a_synth32t_s1", "r5b_synth32tw_s1"]
NOWIN = 0x08000000
BASE = ["--views", "1", "--no-stars", "--no-protect-cores", "--no-fill-digs", "--keep-overshoot"]


def run(src, model, out, extra):
    if os.path.exists(out):
        return True
    part = out[:-5] + ".part.fits"
    if os.path.exists(part):
        os.remove(part)
    t0 = time.time()
    with open(out[:-5] + ".log", "w", encoding="utf-8") as lg:
        rc = subprocess.run([CLI, "image", "remove-stars", src, "--model", f"{LOGS}/score-{model}/{model}.onnx"] + BASE + extra + ["-o", part],
                            stdout=lg, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, creationflags=NOWIN).returncode
    if rc != 0 or not os.path.exists(part):
        print(f"FAILED {model} on {src} (exit {rc})", flush=True); return False
    os.replace(part, out)
    print(f"{time.strftime('%H:%M:%S')} {os.path.basename(out)} in {time.time() - t0:.0f} s", flush=True)
    return True


if __name__ == "__main__":
    lst = []
    with open(os.path.join(HERE, "mono-test2.txt"), "w", encoding="utf-8", newline="\n") as fo:
        def say(s=""):
            print(s, flush=True); fo.write(s + "\n"); fo.flush()
        for tag, master in MASTERS:
            if not os.path.exists(master):
                say(f"{tag}: no master"); continue
            mono = f"{OUT}/{tag}-mono.fits"
            if not os.path.exists(mono):
                with fits.open(master, memmap=False) as f:
                    d = np.asarray(f[0].data, np.float32); h = f[0].header.copy()
                if d.ndim != 3:
                    say(f"{tag}: not three-channel, skipped"); continue
                if "NAXIS3" in h:
                    del h["NAXIS3"]
                fits.PrimaryHDU(d[:3].mean(axis=0).astype(np.float32), header=h).writeto(mono + ".part", overwrite=True)
                os.replace(mono + ".part", mono)
            for m in MODELS:
                col, mon = f"{OUT}/{tag}-colour-{m}.fits", f"{OUT}/{tag}-mono-{m}.fits"
                if not (run(master, m, col, []) and run(mono, m, mon, ["--mono-as-rgb"])):
                    continue
                lst.append((f"{m} colour|{tag}", master, col)); lst.append((f"{m} MONO|{tag}", mono, mon))
                ST.one(f"{tag}, {m}: of the stars it takes in colour, the share it leaves in mono", master, col, [(f"{m} MONO", mon)], say)
    with open(os.path.join(HERE, "mono2-pairs.tsv"), "w", encoding="utf-8", newline="\n") as f:
        for q in lst:
            f.write("\t".join(q) + "\n")
    rc = subprocess.run([sys.executable, "-I", os.path.join(HERE, "neb_curve.py"), os.path.join(HERE, "mono2-curve.tsv"), "--list",
                         os.path.join(HERE, "mono2-pairs.tsv"), "--jobs", "4"], creationflags=NOWIN).returncode
    print(f"{time.strftime('%H:%M:%S')} done, neb_curve exit {rc}", flush=True)
