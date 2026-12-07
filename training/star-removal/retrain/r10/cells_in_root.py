"""R10's nucleus cells for ONE prepare (#2674): the lines of a cell list whose cell the root holds, the way that root's
frozen trainer lists its cells (load_cells, then the foreign-channel drop, mono sessions kept under --mono-as-rgb).

The chain first handed both prepares the store's and R8's lists joined, and the synthetic prepare refused it on
2026-12-07 20:40 ("22 listed cells are not in this root"): the store list covers every store session, the teacher's
included, and two cells (10P 2026-08-16 at 3890,461 and Centaurus A 2023-04-02 at 645,41, edge tiles of sessions both
roots hold) are in neither root. The kept count is pinned (--expect), so a cell lost for any other reason stops the chain.
    python cells_in_root.py --trainer <n2n_smoke.py> --root <root> --list <cells.tsv> --out <cells.tsv> --expect N [--mono-as-rgb]
"""
import argparse
import collections
import importlib.util

ap = argparse.ArgumentParser()
ap.add_argument("--trainer", required=True)
ap.add_argument("--root", required=True)
ap.add_argument("--list", required=True)
ap.add_argument("--out", required=True)
ap.add_argument("--expect", type=int, required=True)
ap.add_argument("--mono-as-rgb", action="store_true")
args = ap.parse_args()

spec = importlib.util.spec_from_file_location("frozen_trainer", args.trainer)
t = importlib.util.module_from_spec(spec)
spec.loader.exec_module(t)
cells = t.load_cells(args.root, "tiles-manifest.jsonl")
if args.mono_as_rgb:
    cells = t.drop_foreign_channel_sessions(args.root, cells, keep=t.mono_as_rgb_sessions(args.root, cells))
else:
    cells = t.drop_foreign_channel_sessions(args.root, cells)
cells = set(cells)

kept, dropped, out = 0, collections.Counter(), []
with open(args.list, encoding="utf-8") as fh:
    for line in fh:
        s = line.rstrip("\r\n")
        if not s or s.startswith("#"):
            out.append(s)
            continue
        x, y, session = s.split("\t")
        if (session, int(x), int(y)) in cells:
            out.append(s)
            kept += 1
        else:
            dropped[session] += 1
print(f"{args.root}: kept {kept} listed cells, left out {sum(dropped.values())}")
for session, n in sorted(dropped.items()):
    print(f"  left out {n}: {session}")
if kept != args.expect:
    raise SystemExit(f"{kept} listed cells in {args.root}, {args.expect} expected")
with open(args.out, "w", encoding="utf-8", newline="\n") as fh:
    fh.write("\n".join(out) + "\n")
