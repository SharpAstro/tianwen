"""R4h's stall rule on a trainer log, as R6's read applied it: the first halving's step; the median of the log's WINDOW
column from step 30,000 to that halving, and over the next 60,000 steps; their ratio (trained when under 0.60); the new
bests in that second span; every halving's step; the final line. The window column, not the held-out one, is what
reproduces R6's recorded numbers (seed 0: 3.306e-5, 1.383e-5, 0.42, 15 new bests; stall_variants.py, 2026-12-03).
    python -I stall_rule.py <log>
"""
import re
import statistics
import sys

VAL = re.compile(r"^\s+val\s+(\d+)\s+held-out\s+\S+\s+window\s+([0-9.eE+-]+)\s+best\s+([0-9.eE+-]+)\s+at\s+(\d+)\s+lr\s+([0-9.eE+-]+)")


def main(path):
    rows = []
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            m = VAL.match(line)
            if m:
                rows.append((int(m[1]), float(m[2]), float(m[3]), int(m[4]), float(m[5])))
    # a resumed run repeats steps: keep the last reading of each step
    by_step = {}
    for r in rows:
        by_step[r[0]] = r
    rows = [by_step[s] for s in sorted(by_step)]
    halvings = [rows[i][0] for i in range(1, len(rows)) if rows[i][4] < rows[i - 1][4]]
    first = halvings[0]
    before = [r[1] for r in rows if 30000 <= r[0] <= first]
    after = [r for r in rows if first < r[0] <= first + 60000]
    m1 = statistics.median(before)
    m2 = statistics.median(r[1] for r in after)
    best_before = min(r[2] for r in rows if r[0] <= first)
    bests = 0
    cur = best_before
    for r in after:
        if r[2] < cur:
            bests += 1
            cur = r[2]
    print(f"{len(rows)} val lines, steps {rows[0][0]} to {rows[-1][0]}")
    print(f"halvings at {', '.join(str(h) for h in halvings)}")
    print(f"first halving {first}: median window {m1:.4g} over 30,000 to {first}, {m2:.4g} over the next 60,000 "
          f"steps: ratio {m2 / m1:.2f} ({'under' if m2 / m1 < 0.60 else 'NOT under'} 0.60), {bests} new bests")
    last = rows[-1]
    print(f"last val {last[0]}: window {last[1]:.6g}, best {last[2]:.6g} at {last[3]}, lr {last[4]:g}")


if __name__ == "__main__":
    main(sys.argv[1])
