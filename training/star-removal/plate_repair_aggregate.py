"""The plate audit's table, totals and worst sessions (owner, 2026-12-10: "I still see quite a bit of residue on some of the
plates, and some have small black spots"). Reads plate_repair_audit.py's rows (tianwen dataset starless-check stars per master, per
plate, per band and background) and writes, per plate kind:

  * a per-session TSV: the share of the master's compact stars the plate leaves (LEFT, any channel's 6 px mean over +0.5 sigma
    of the input's background) and digs (DUG, under -0.5 sigma: the "small black spots"), on dark sky and smooth-bright
    background, all bands pooled and the 1000-max band alone;
  * the totals over sessions, star-weighted;
  * the worst 20 sessions for each defect.

    python -I plate_repair_aggregate.py <rows-dir> <out-dir> [--kinds store teacher ...]
"""
import argparse
import glob
import json
import os


def pooled(rows, bg=None, band=None):
    n = left = dug = 0.0
    for r in rows:
        if (bg is None or r["bg"] == bg) and (band is None or r["band"] == band):
            n += r["n"]
            left += r["n"] * r["left"] / 100
            dug += r["n"] * r["dug"] / 100
    return n, left, dug


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("rows")
    ap.add_argument("out")
    ap.add_argument("--kinds", nargs="*")
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    recs = [json.load(open(p, encoding="utf-8")) for p in sorted(glob.glob(f"{a.rows}/*.json"))]
    recs = [r for r in recs if r.get("exit") == 0 and r.get("plates")]
    kinds = a.kinds or sorted({k for r in recs for k in r["plates"]})
    views = [("all", None, None), ("dark", "dark sky", None), ("bright", "smooth-bright background", None),
             ("dark_1000", "dark sky", "1000-max"), ("bright_1000", "smooth-bright background", "1000-max")]
    summary = []
    for kind in kinds:
        table = []
        for r in recs:
            p = r["plates"].get(kind)
            if not p:
                continue
            row = {"session": r["session"], "stars": r["stars"]}
            for name, bg, band in views:
                n, left, dug = pooled(p["rows"], bg, band)
                row[f"{name}_n"] = int(n)
                row[f"{name}_left"] = 100 * left / n if n else float("nan")
                row[f"{name}_dug"] = 100 * dug / n if n else float("nan")
            c = p.get("crowded")
            row["crowded_n"], row["crowded_left"], row["crowded_dug"] = (c["n"], c["left"], c["dug"]) if c else (0, float("nan"), float("nan"))
            table.append(row)
        if not table:
            continue
        cols = list(table[0].keys())
        with open(f"{a.out}/{kind}-sessions.tsv", "w", encoding="utf-8") as o:
            o.write("\t".join(cols) + "\n")
            for row in table:
                o.write("\t".join(f"{row[c]:.1f}" if isinstance(row[c], float) else str(row[c]) for c in cols) + "\n")
        tot = {"kind": kind, "sessions": len(table)}
        for name, bg, band in views:
            n = left = dug = 0.0
            for r in recs:
                p = r["plates"].get(kind)
                if p:
                    nn, ll, dd = pooled(p["rows"], bg, band)
                    n, left, dug = n + nn, left + ll, dug + dd
            tot[name] = {"stars": int(n), "left_pct": round(100 * left / n, 2) if n else None, "dug_pct": round(100 * dug / n, 2) if n else None}
        summary.append(tot)
        with open(f"{a.out}/{kind}-worst.txt", "w", encoding="utf-8") as o:
            for metric in ("all_left", "all_dug", "bright_left", "dark_1000_dug", "bright_1000_left"):
                ranked = sorted((r for r in table if r[metric.replace("left", "n").replace("dug", "n")] >= 30),
                                key=lambda r: -r[metric])[:20]
                o.write(f"## worst 20 by {metric} (sessions with 30 or more stars in the view)\n")
                for r in ranked:
                    o.write(f"{r[metric]:6.1f}  n={r[metric.replace('left', 'n').replace('dug', 'n')]:6d}  {r['session']}\n")
                o.write("\n")
    json.dump(summary, open(f"{a.out}/totals.json", "w", encoding="utf-8"), indent=1)
    for t in summary:
        print(t["kind"], t["sessions"], "sessions;", "; ".join(f"{k} left {v['left_pct']} % dug {v['dug_pct']} % of {v['stars']}"
                                                         for k, v in t.items() if isinstance(v, dict)))


if __name__ == "__main__":
    main()
