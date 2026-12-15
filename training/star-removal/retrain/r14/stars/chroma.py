"""R14: the chromatic halo of real saturated stars on TRAINING sessions, from the master's own ring medians
(<experiments>/explore/r9c_w3f5_s0/bright-stars.txt, the `master:` block, R / G / B less the plate's sky, pixel sigma). The far
rings (170 to 300 px) are taken as what is left of the sky round the star and subtracted. For each star and channel the
colour ratio (c/R) in each outer ring over its value in the 8-22 px ring, and the Moffat exponent difference
d_beta_c = beta_R - beta_c that gives it, (r2/r1)^(2 d_beta). No StarXTerminator plate is read."""
import math
import re
import os
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path

P = machine_path("experiments") + "/explore/r9c_w3f5_s0/bright-stars.txt"
stars, cur, blk = {}, None, None
for line in open(P, encoding="utf8"):
    m = re.match(r"=== (\S+) \((.*)\)", line)
    if m:
        cur = m.group(1)
        stars[cur] = {"label": m.group(2), "rings": {}}
        blk = None
        continue
    m = re.match(r"(\S.*?): ring medians", line)
    if m:
        blk = m.group(1)
        continue
    m = re.match(r"\s+(\d+) to\s+(\d+)\s+([-\d.]+) /\s+([-\d.]+) /\s+([-\d.]+)", line)
    if m and cur and blk == "master":
        stars[cur]["rings"][(int(m.group(1)), int(m.group(2)))] = [float(m.group(i)) for i in (3, 4, 5)]

train = {k: v for k, v in stars.items() if v["label"].rstrip().endswith("train")}
print("training stars:", ", ".join(train))
allg, allb = [], []
for k, v in train.items():
    rings = v["rings"]
    far = [rings[r] for r in rings if r[0] >= 170]
    sky = [sum(f[c] for f in far) / len(far) for c in range(3)] if far else [0.0, 0.0, 0.0]
    star = {r: [rings[r][c] - sky[c] for c in range(3)] for r in rings}
    ref = star[(8, 22)]
    mid = lambda r: math.sqrt(r[0] * r[1])
    print(f"{k} ({v['label']}): 8-22 R/G/B {ref[0]:.0f}/{ref[1]:.0f}/{ref[2]:.0f}, far sky {sky[0]:.1f}/{sky[1]:.1f}/{sky[2]:.1f}")
    for r in sorted(star):
        if r[0] < 22 or r[0] >= 120:
            continue
        s = star[r]
        if min(s) <= 3:
            continue
        ratio = [(s[c] / s[0]) / (ref[c] / ref[0]) for c in range(3)]
        dbeta = [math.log(ratio[c]) / (2 * math.log(mid(r) / mid((8, 22)))) for c in range(3)]
        allg.append(dbeta[1])
        allb.append(dbeta[2])
        print(f"    {r[0]}-{r[1]}: G/R x{ratio[1]:.2f} B/R x{ratio[2]:.2f}  d_beta G {dbeta[1]:+.3f} B {dbeta[2]:+.3f}")
if allg:
    print(f"d_beta over every ring: G {min(allg):+.3f} to {max(allg):+.3f} (median {sorted(allg)[len(allg) // 2]:+.3f}), "
          f"B {min(allb):+.3f} to {max(allb):+.3f} (median {sorted(allb)[len(allb) // 2]:+.3f})")
