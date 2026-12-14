"""R18's census of the new draws (the owner's go, 2026-12-13: "once confirmed fixed lets go"): does each fix show in the data?
  #2739  spikes by the optics: per session the spiked stars, their line count (2 four-vane spikes, more for an iris) and the
         angles drawn (one a session); the share of big saturated stars (top 4 px or more) and giants that carry them;
         giants' listed V (R17's drew them at about -1.3); the spiked stars beside the burnt cores;
  #2740  the catalogue planes: the share of draws whose .cat.f16 is all zero, R18 against R16's export of the same session;
  #2738  the teacher export's big-star targets (big-star-targets.jsonl choices, .bigstar.f16 planes written).
    python -I census_draws.py <r18 root> <r16 root> <r18 teacher export>
"""
import collections
import glob
import json
import os
import statistics
import sys

import numpy as np

root, r16, teach = sys.argv[1:4]


def short(sid):
    p = sid.split("|")[0].split("/")
    flip = "|flip=" + sid.split("|flip=")[1] if "|flip=" in sid else ""
    return f"{p[2]} {p[3]}{flip}"


def blank_share(folder):
    files = glob.glob(f"{folder}/*_deg*.cat.f16")
    if not files:
        return None, 0
    blank = sum(1 for f in files if not np.any(np.fromfile(f, dtype=np.float16)))
    return blank / len(files), len(files)


sessions = collections.OrderedDict()
for line in open(f"{root}/injections.jsonl", encoding="utf-8"):
    r = json.loads(line)
    s = sessions.setdefault(r["SessionId"], dict(draws=0, spiked=0, lines=collections.Counter(), angles=set(), big=0, big_spiked=0,
                                                  giants=0, giant_spiked=0, giant_v=[], beside=0, burnt_draws=0, tile=r["Tile"].split("/")[1]))
    s["draws"] += 1
    if r.get("Burnt"):
        s["burnt_draws"] += 1
    for st in r.get("Stars") or []:
        sp = st.get("Spikes")
        if sp:
            s["spiked"] += 1
            s["lines"][sp.get("Lines")] += 1
            s["angles"].add(round(float(sp.get("AngleDeg", 0.0)), 2))
        if st.get("BesideBurnt"):
            s["beside"] += 1
        elif st.get("Giant"):
            s["giants"] += 1
            s["giant_spiked"] += bool(sp)
            if st.get("ListedV") is not None:
                s["giant_v"].append(float(st["ListedV"]))
        elif st.get("Saturated") and (st.get("TopPx") or 0) >= 4:
            s["big"] += 1
            s["big_spiked"] += bool(sp)

print("session | draws | spiked stars (lines: count) | angles | big sat. spiked | giants spiked | giants' listed V min / median / max | beside burnt (burnt draws) | blank cat. R18 / R16")
for sid, s in sessions.items():
    b18, n18 = blank_share(f"{root}/tiles/{s['tile']}")
    b16, n16 = blank_share(f"{r16}/tiles/{s['tile']}") if os.path.isdir(f"{r16}/tiles/{s['tile']}") else (None, 0)
    gv = s["giant_v"]
    v = f"{min(gv):.1f} / {statistics.median(gv):.1f} / {max(gv):.1f}" if gv else "-"
    ang = sorted(s["angles"])
    print(f"{short(sid)} | {s['draws']} | {s['spiked']} ({', '.join(f'{k}: {c}' for k, c in sorted(s['lines'].items()))}) | "
          f"{ang[:3] if ang else '-'}{' ...' if len(ang) > 3 else ''} | {s['big_spiked']} of {s['big']} | {s['giant_spiked']} of {s['giants']} | {v} | "
          f"{s['beside']} ({s['burnt_draws']}) | "
          f"{'-' if b18 is None else f'{b18:.0%}'} / {'-' if b16 is None else f'{b16:.0%}'}")

print()
rows = [json.loads(l) for l in open(f"{teach}/big-star-targets.jsonl", encoding="utf-8") if l.strip()]
planes = glob.glob(f"{teach}/tiles/*/*.bigstar.f16")
print(f"teacher big-star targets: {len(rows)} tops, {collections.Counter(str(r.get('Choice')).lower() for r in rows)}; {len(planes)} .bigstar.f16 planes")
for r in rows:
    print(f"  {short(r['SessionId'])} ({r['X']:.0f}, {r['Y']:.0f}) r {r['Radius']:.1f}: {str(r.get('Choice')).lower()}, "
          f"teacher core {r['TeacherCoreShare']:.1%}, classical {r['ClassicalCoreShare']:.1%}, inner {r.get('InnerRadiusPx', 0):.0f} px, cells {r.get('ExportedCells')}")
