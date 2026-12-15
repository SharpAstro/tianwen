"""E18's plates read as registered (docs/plans/denoiser-training.md, E18, predictions 1 and 2 and the kill's third line):
the "None" rows of CompareTheLevelRestoresAtTheTop at k 32 for each run's export on the twelve starless plates, the net's
own moves over 32 times their own noise at 0.97 stretched and up ("top") and under it, seed means per arm.
    python e18_probe_read.py
"""
import re

import os
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
from machine_paths import machine_path
HERE = machine_path("experiments") + "/e18-score/probe"
BASE = machine_path("experiments") + "/fix-denoise-top/probe"
PLATES = [(w, p) for p in ("etacar", "v1045", "tarantula", "lagoon") for w in ("sxt", "r7", "r9c")]
RUNS = ["e18ctl_s0", "e18ctl_s1", "e18arm_s0", "e18arm_s1"]


def none_row(path):
    text = open(path, encoding="utf-8", errors="replace").read()
    m = re.search(r"restore None:.*?k\s+32:\s+(\d+) \([\d.]+ per 1e5\); by stretched input [^:]+: ([\d / ]+)", text, re.S)
    if not m:
        raise SystemExit(f"no None row at k 32 in {path}")
    bins = [int(v) for v in m.group(2).split("/")]
    assert sum(bins) == int(m.group(1)), path
    return bins


def base_path(who, plate):
    name = plate if who == "r9c" else f"{who}-{plate}"
    return f"{BASE}/CompareTheLevelRestoresAtTheTop-{name}.txt"


rows = {}
for run in RUNS:
    rows[run] = {f"{w}-{p}": none_row(f"{HERE}/{run}/{w}-{p}.txt") for w, p in PLATES}
rows["shipped"] = {f"{w}-{p}": none_row(base_path(w, p)) for w, p in PLATES}

cols = ["shipped"] + RUNS
print("None rows, k 32: top (0.97 and up) / under 0.97 (of which under 0.5)")
print(f"{'plate':16}" + "".join(f"{c:>22}" for c in cols))
tot = {c: [0, 0, 0] for c in cols}
for w, p in PLATES:
    k = f"{w}-{p}"
    cells = []
    for c in cols:
        b = rows[c][k]
        top, under, lo = b[3] + b[4], b[0] + b[1] + b[2], b[0]
        tot[c][0] += top; tot[c][1] += under; tot[c][2] += lo
        cells.append(f"{top:>6d} / {under:>5d} ({lo:>4d})")
    print(f"{k:16}" + "".join(f"{s:>22}" for s in cells))
print(f"{'total':16}" + "".join(f"{f'{tot[c][0]:>6d} / {tot[c][1]:>5d} ({tot[c][2]:>4d})':>22}" for c in cols))

ctl = [(tot["e18ctl_s0"][i] + tot["e18ctl_s1"][i]) / 2 for i in range(3)]
arm = [(tot["e18arm_s0"][i] + tot["e18arm_s1"][i]) / 2 for i in range(3)]
print()
print(f"seed means: control top {ctl[0]:.1f}, under 0.97 {ctl[1]:.1f}; arm top {arm[0]:.1f}, under 0.97 {arm[1]:.1f}")
share = arm[0] / ctl[0] if ctl[0] else float("nan")
print(f"P1 (arm top at most 10 percent of the control's): {100 * share:.1f} percent -> {'holds' if share <= 0.10 else 'misses'}")
print(f"P2 (arm under 0.97 at most the control's plus 10 percent): {arm[1]:.1f} against {1.1 * ctl[1]:.1f} -> "
      f"{'holds' if arm[1] <= 1.1 * ctl[1] else 'misses'}")
print(f"kill (P1 above 50 percent): {'FIRES' if share > 0.5 else 'does not fire'}")
for s in ("s0", "s1"):
    c, a = tot[f"e18ctl_{s}"][0], tot[f"e18arm_{s}"][0]
    print(f"  seed {s}: arm top {a} against control {c} ({100 * a / c:.1f} percent)" if c else f"  seed {s}: control top 0")
