"""R11 (#2684): prediction 1 and the clipped-star guard of R11's registration, from each model's explore/<model>/bright-stars.txt
(r11-step.sh: the 26 stars of bright_star_list.tsv on their own masters, ring medians less the sky in the master's pixel
sigma, as trained at one view, the channels' mean), as ../../r10/score/r10_bright_read.py reads them, per arm.

  P1 (arm a; arm b reported): the eight Pleiads whose stretched top is 19 px or more keep at most 10 % of their master's 0-8 px
     ring on every one and at most 20 % at 8-22 px, on the mean of the arm's seeds AND on each seed alone; over the 26 the
     geometric mean of the arm over R9c (seed means) at most 0.3 at 0-8 px and 0.8 at 22-40 px.
  Kill 1 (arm a): four or more of the eight left over 25 % on the arm's mean.
  Guard (both arms): the 14 stars under 15 px within R9c's rings plus 10 sigma in every ring to 40 px, on the arm's mean AND
     on each seed alone.

    python -I r11_bright_read.py
"""
import math
import re

TOPS = {'antares-2026-04-21': 13.8, 'sigma-sco-2026-04-21': 6.0, 'antares-2024-05-28': 12.2, 'antares-2023-05-15': 10.9,
        'sigma-sco-2023-05-15': 5.4, 'taygeta-2022-01-05': 18.7, 'asterope-2022-01-05': 14.8, '22-tau-2022-01-05': 13.3,
        'maia-2022-01-05': 20.3, 'merope-2022-01-05': 19.0, 'alcyone-2022-01-05': 24.2, 'electra-2022-01-05': 21.0,
        'atlas-2022-01-05': 20.2, 'taygeta-2022-01-04': 18.7, 'asterope-2022-01-04': 14.9, '22-tau-2022-01-04': 13.5,
        'maia-2022-01-04': 19.9, 'merope-2022-01-04': 18.6, 'alcyone-2022-01-04': 22.9, 'electra-2022-01-04': 20.7,
        'atlas-2022-01-04': 18.8, 'alnitak-2025-10-28': 13.9, 'iota-ori-2025-10-15': 12.3, 'lambda-cen-2026-02-20': 12.2,
        'south-of-merope-2022-01-04': 8.8, 'south-of-merope-2022-01-05': 9.7}
R9C = ['r9c_w3f5_s0', 'r9c_w3f5_s1']
# R12 (#2687): its two seeds, with R11's arm b beside for reference (the same data less the reflection nebulae and at four
# times the nucleus dose).
ARMS = {'r12': ['r12_s0', 'r12_s1'], 'r11b': ['r11b_s0', 'r11b_s1']}
RINGS = ('0', '8', '22')


import os
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
def parse(model):
    out, star, blk = {}, None, None
    for line in open(f'{machine_path("experiments")}/explore/{model}/bright-stars.txt', encoding='utf8'):
        m = re.match(r'=== (\S+) ', line)
        if m:
            star = m.group(1); out[star] = {}; continue
        m = re.match(r'(.+?): ring medians', line)
        if m:
            blk = 'model' if m.group(1).endswith('as trained') and model in m.group(1) else m.group(1)
            out[star][blk] = {}; continue
        m = re.match(r'\s+(\d+) to\s+(\d+)\s+([-\d.]+) /\s+([-\d.]+) /\s+([-\d.]+)', line)
        if m and star and blk:
            out[star][blk][m.group(1)] = sum(float(m.group(i)) for i in (3, 4, 5)) / 3
    return out


d = {m: parse(m) for m in R9C + [k for seeds in ARMS.values() for k in seeds]}
master = {s: d[R9C[0]][s]['master'] for s in TOPS}
eight = sorted((s for s, t in TOPS.items() if t >= 19.0), key=lambda q: TOPS[q])
small = sorted((s for s, t in TOPS.items() if t < 15.0), key=lambda q: TOPS[q])


def left(models, s, ring):
    return sum(d[m][s]['model'][ring] for m in models) / len(models)


for arm, seeds in ARMS.items():
    print(f"===== {arm} ({', '.join(seeds)}){'' if arm == 'r12' else ' (R11 arm b, for reference)'}")
    print(f"{'star':22} {'top':>5}   0-8: R9c mean  {seeds[0]:>8} {seeds[1]:>8}  mean    8-22: R9c mean  {seeds[0]:>8} {seeds[1]:>8}  mean")
    verdict = {k: [True, True] for k in seeds + ['mean']}
    over25 = 0
    for s in eight:
        m0, m8 = master[s]['0'], master[s]['8']
        a = [d[k][s]['model']['0'] / m0 for k in seeds]
        b = [d[k][s]['model']['8'] / m8 for k in seeds]
        am, bm = sum(a) / 2, sum(b) / 2
        over25 += am > 0.25
        for k, x, y in ((seeds[0], a[0], b[0]), (seeds[1], a[1], b[1]), ('mean', am, bm)):
            verdict[k][0] &= x <= 0.10
            verdict[k][1] &= y <= 0.20
        print(f"{s:22} {TOPS[s]:5.1f}   {left(R9C, s, '0') / m0:13.3f}  {a[0]:8.3f} {a[1]:8.3f} {am:5.3f}    "
              f"{left(R9C, s, '8') / m8:13.3f}  {b[0]:8.3f} {b[1]:8.3f} {bm:5.3f}")
    for k in seeds + ['mean']:
        print(f"  P1 {k:8}: 0-8 px at most 10 % on every one {'HOLDS' if verdict[k][0] else 'MISSES'}; "
              f"8-22 px at most 20 % {'HOLDS' if verdict[k][1] else 'MISSES'}")
    print(f"  kill 1: {over25} of the eight over 25 % on the mean (fires at four)")
    for ring, bar in (('0', 0.3), ('22', 0.8)):
        logs = [math.log(left(seeds, s, ring) / left(R9C, s, ring)) for s in TOPS if left(seeds, s, ring) > 0 and left(R9C, s, ring) > 0]
        g = math.exp(sum(logs) / len(logs))
        print(f"  geometric mean over the 26 of the arm over R9c, ring from {ring:>2} px: {g:.3f} (bar {bar}: {'HOLDS' if g <= bar else 'MISSES'})")
    for k in seeds + ['mean']:
        bad = []
        for s in small:
            for ring in RINGS:
                v = left(seeds, s, ring) if k == 'mean' else d[k][s]['model'][ring]
                if v > left(R9C, s, ring) + 10:
                    bad.append(f"{s} {ring} ({v:.0f} vs R9c {left(R9C, s, ring):.0f})")
        print(f"  clipped-star guard {k:8}: {'HOLDS' if not bad else 'FAILS on ' + '; '.join(bad)}")
