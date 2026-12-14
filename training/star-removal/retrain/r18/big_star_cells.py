"""R18 (chain.ps1 step 3): the teacher export's --extra-cells list. The census pass (the teacher recipe with --big-star-plates
and --cells 1) wrote big-star-targets.jsonl, one row per big clipped top of every teacher master, with its choice and
BakeCells, the bake's cells that hold its centre. A top the export gives a right target (teacher or classical) joins the teacher
pairs through those cells; a top with neither keeps its zone out of the loss and adds nothing; a cell the exclusion list takes
(lambda Cen's) is left out here too, since the mask would drop it whole. The output is R16's nucleus cell list
(store-cells.tsv) followed by those rows (x, y, session, tab separated), each (session, x, y) once.
    python -I big_star_cells.py <census folder> <store-cells.tsv> <exclude.tsv> <out.tsv>
"""
import json
import math
import sys

census, store, exclude, out = sys.argv[1:5]
TILE = 256

ex = []
for line in open(exclude, encoding="utf-8"):
    if not line.strip() or line.startswith("#"):
        continue
    s, x, y, r, name = line.rstrip("\n").split("\t")
    ex.append((s, float(x), float(y), float(r), name))


def excluded(session, cx, cy):
    for s, x, y, r, _ in ex:
        if s != session:
            continue
        dx = max(cx - x, 0.0, x - (cx + TILE - 1))
        dy = max(cy - y, 0.0, y - (cy + TILE - 1))
        if math.hypot(dx, dy) <= r:
            return True
    return False


lines, seen = [], set()
for line in open(store, encoding="utf-8"):
    lines.append(line.rstrip("\n"))
    if line.strip() and not line.startswith("#"):
        p = line.rstrip("\n").split("\t")
        seen.add((p[2], int(p[0]), int(p[1])))

counts = {"teacher": 0, "classical": 0, "none": 0}
added, dropped = [], []
for line in open(f"{census}/big-star-targets.jsonl", encoding="utf-8"):
    if not line.strip():
        continue
    r = json.loads(line)
    choice = str(r.get("Choice", "")).lower()
    counts[choice] = counts.get(choice, 0) + 1
    session = r["SessionId"]
    label = f"{session.split('/')[2]} ({r['X']:.0f}, {r['Y']:.0f}) r {r['Radius']:.1f} {choice}"
    if choice not in ("teacher", "classical"):
        continue
    for cell in r.get("BakeCells") or []:
        if isinstance(cell, dict):
            cx, cy = int(cell.get("X", cell.get("x"))), int(cell.get("Y", cell.get("y")))
        else:
            cx, cy = int(cell[0]), int(cell[1])
        key = (session, cx, cy)
        if excluded(session, cx, cy):
            dropped.append(f"{label}: x{cx}_y{cy} (excluded)")
            continue
        if key in seen:
            continue
        seen.add(key)
        lines.append(f"{cx}\t{cy}\t{session}")
        added.append(f"{label}: x{cx}_y{cy}")

with open(out, "w", encoding="utf-8", newline="\n") as w:
    w.write("\n".join(lines) + "\n")
print(f"tops: {sum(counts.values())} ({', '.join(f'{k} {v}' for k, v in counts.items())}); "
      f"cells added {len(added)}, left out as excluded {len(dropped)}")
for a in added:
    print("  added", a)
for d in dropped:
    print("  left out", d)
