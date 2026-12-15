"""R10 (#2674, 2026-12-08): prediction 1 and the clipped-star guard of R10's registration, from each model's
explore/<model>/bright-stars.txt (r10-step.sh / r4h1-step.sh: the 26 stars of bright_star_list.tsv on their own masters,
ring medians less the sky in the master's pixel sigma, as trained at one view). The channels' mean, as bright_read.py
(<experiments>/n2n-r9c) and top_vs_left.py (<experiments>/fix-brightstars) read it; the stretched tops are star_tops.py's.

  P1  the eight Pleiads whose stretched top is 19 px or more: 0-8 px at most 10 % of the master's on every one, 8-22 px at
      most 20 %; over the 26, the geometric mean of R10 over R9c (seed means) at most 0.3 at 0-8 px and 0.8 at 22-40 px;
      the control keeps 50 % or more at 0-8 px on at least five of the eight.
  Kill 1: four or more of the eight left over 25 % (R10's seed mean), or the control meets P1.
  Guard: the 14 stars under 15 px (top) stay within their R9c rings plus 10 sigma (seed means; R9c s0 shown too).

    python -I r10_bright_read.py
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
R10 = ['r10_s0', 'r10_s1']
CTL = 'r10ctl_s0'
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


d = {m: parse(m) for m in R9C + R10 + [CTL]}
master = {s: d[R9C[0]][s]['master'] for s in TOPS}


def left(models, s, ring):
    return sum(d[m][s]['model'][ring] for m in models) / len(models)


eight = [s for s, t in TOPS.items() if t >= 19.0]
print(f"P1: the {len(eight)} Pleiads with a stretched top of 19 px or more, share of the master's ring left (as trained)")
print(f"{'star':22} {'top':>5}  {'0-8: R9c s0':>11} {'R9c mean':>9} {'R10 s0':>7} {'R10 s1':>7} {'R10 mean':>9} {'ctl':>6}"
      f"   {'8-22: R9c mean':>14} {'R10 s0':>7} {'R10 s1':>7} {'R10 mean':>9}")
over25 = ctl50 = 0
p1_mean = p1_each = p2_mean = p2_each = True
for s in sorted(eight, key=lambda q: TOPS[q]):
    m0, m8 = master[s]['0'], master[s]['8']
    a = [d[m][s]['model']['0'] / m0 for m in R10]
    b = [d[m][s]['model']['8'] / m8 for m in R10]
    am, bm = sum(a) / 2, sum(b) / 2
    c = d[CTL][s]['model']['0'] / m0
    over25 += am > 0.25; ctl50 += c >= 0.50
    p1_mean &= am <= 0.10; p1_each &= max(a) <= 0.10; p2_mean &= bm <= 0.20; p2_each &= max(b) <= 0.20
    print(f"{s:22} {TOPS[s]:5.1f}  {d[R9C[0]][s]['model']['0'] / m0:11.3f} {left(R9C, s, '0') / m0:9.3f} {a[0]:7.3f} {a[1]:7.3f}"
          f" {am:9.3f} {c:6.3f}   {left(R9C, s, '8') / m8:14.3f} {b[0]:7.3f} {b[1]:7.3f} {bm:9.3f}")
print(f"  0-8 px at most 10 % on every one: seed mean {'HOLDS' if p1_mean else 'MISSES'}, each seed {'HOLDS' if p1_each else 'MISSES'}")
print(f"  8-22 px at most 20 % on every one: seed mean {'HOLDS' if p2_mean else 'MISSES'}, each seed {'HOLDS' if p2_each else 'MISSES'}")
print(f"  the control at 50 % or more at 0-8 px on {ctl50} of {len(eight)} (predicted: at least five)")
print(f"  KILL 1 check: {over25} of the eight left over 25 % on R10's seed mean (kill at four or more);"
      f" the control meets P1: {all(d[CTL][s]['model']['0'] / master[s]['0'] <= 0.10 for s in eight)}")
print("\nOver the 26, geometric mean of R10 over R9c (seed means; under 1 = R10 leaves less):")
for ring, bar in (('0', 0.3), ('8', None), ('22', 0.8)):
    logs = [math.log(left(R10, s, ring) / left(R9C, s, ring)) for s in TOPS if left(R10, s, ring) > 0 and left(R9C, s, ring) > 0]
    lo = sum(1 for v in logs if v < 0)
    g = math.exp(sum(logs) / len(logs))
    cl = [math.log(d[CTL][s]['model'][ring] / left(R9C, s, ring)) for s in TOPS if d[CTL][s]['model'][ring] > 0 and left(R9C, s, ring) > 0]
    print(f"  ring from {ring:>2} px: {g:.3f} over {len(logs)} (R10 less on {lo}){'' if bar is None else f', bar {bar}: ' + ('HOLDS' if g <= bar else 'MISSES')}"
          f"; the control over R9c {math.exp(sum(cl) / len(cl)):.3f}")
small = [s for s, t in TOPS.items() if t < 15.0]
print(f"\nGuard: the {len(small)} stars under 15 px, R10 within R9c plus 10 sigma in every ring to 40 px (seed means; R9c s0 beside)")
bad = []
for s in sorted(small, key=lambda q: TOPS[q]):
    cells = []
    for ring in RINGS:
        r9, r10 = left(R9C, s, ring), left(R10, s, ring)
        if r10 > r9 + 10:
            bad.append(f"{s} {ring}")
        cells.append(f"{ring:>2}: R9c {r9:8.1f} (s0 {d[R9C[0]][s]['model'][ring]:8.1f}) R10 {r10:8.1f} ctl {d[CTL][s]['model'][ring]:8.1f}")
    print(f"{s:28} {TOPS[s]:5.1f}  " + " | ".join(cells))
print(f"  {'HOLDS' if not bad else 'MISSES on ' + ', '.join(bad)}")
print("\nMean over the 26 of the ring medians, in the master's pixel sigma (as the plan's R7-limits table):")
for ring in RINGS:
    row = [sum(d[R9C[0]][s]['sxt'][ring] for s in TOPS) / len(TOPS)]
    row += [sum(d[m][s]['model'][ring] for s in TOPS) / len(TOPS) for m in R9C + R10 + [CTL]]
    print(f"  {ring:>2} px: " + "  ".join(f"{n} {v:8.1f}" for n, v in zip(['judge', 'R9c s0', 'R9c s1', 'R10 s0', 'R10 s1', 'ctl'], row)))
