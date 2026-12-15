"""R21 (draft, not registered): the two train lists of R21's caches, from R19's r19tea cache (<rounds>/r19/cache-tea).
  none: R19's sessions.txt less omega Cen 2026-02-20 (18 sessions); the nucleus cells as R19 listed them.
  half: R19's 19 sessions; 20 of omega Cen's 40 cells excluded from the pick (kept: random.Random("r21-half").sample of its 40
        cells as cache-tea holds them, sorted), on top of R19's nucleus exclusions; the nucleus extra cells as R19 listed them.
The prepare picks each session's cells from a stream seeded by the session's name (n2n_smoke.py, choose.pick), so every
other session's cells are the ones cache-tea holds; verify_caches.py checks that to the byte after the prepares.
    python -I make_lists.py
"""
import json, random
import os
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path

R19 = machine_path("rounds") + "/r19"
T = machine_path("rounds") + "/r21"
OMEGA = "QHYCCD-QHY294C/IDAS-LPS-D3/Omega-Cen-Cluster/2026-02-20|QHY294PROC|ome Cen Cluster|IDAS LPS D3"

sessions = [s for s in open(f"{R19}/sessions.txt", encoding="utf-8").read().splitlines() if s.strip()]
if len(sessions) != 19 or OMEGA not in sessions:
    raise SystemExit(f"R19's sessions.txt: {len(sessions)} sessions, omega Cen in: {OMEGA in sessions}")
open(f"{T}/sessions-none.txt", "w", encoding="utf-8", newline="\n").write("\n".join(s for s in sessions if s != OMEGA) + "\n")
open(f"{T}/sessions-half.txt", "w", encoding="utf-8", newline="\n").write("\n".join(sessions) + "\n")

m = json.load(open(f"{R19}/cache-tea/meta.json", encoding="utf-8"))
omega = sorted((int(x), int(y)) for s, x, y in m["keys"] if s == OMEGA)
if len(omega) != 40:
    raise SystemExit(f"cache-tea holds {len(omega)} omega Cen cells, 40 expected")
keep = sorted(random.Random("r21-half").sample(omega, 20))
drop = [c for c in omega if c not in keep]
nuc = open(f"{R19}/nucleus-cells-root-tea.tsv", encoding="utf-8").read()
if OMEGA in nuc:
    raise SystemExit("R19's nucleus list names an omega Cen cell; the half list would re-add it")
with open(f"{T}/exclude-half.tsv", "w", encoding="utf-8", newline="\n") as f:
    f.write(nuc if nuc.endswith("\n") else nuc + "\n")
    f.write("# R21 half: 20 of omega Cen 2026-02-20's 40 cells left out of the pick (make_lists.py)\n")
    for x, y in drop:
        f.write(f"{x}\t{y}\t{OMEGA}\n")
with open(f"{T}/omega-half-kept.tsv", "w", encoding="utf-8", newline="\n") as f:
    for x, y in keep:
        f.write(f"{x}\t{y}\t{OMEGA}\n")
print(f"sessions-none.txt 18, sessions-half.txt 19; omega Cen cells kept in half: {len(keep)}, left out: {len(drop)}")
