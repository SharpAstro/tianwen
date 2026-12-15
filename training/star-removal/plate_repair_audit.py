"""The training plates' audit (owner, 2026-12-10: "I still see quite a bit of residue on some of the plates, and some have small
black spots"). Glue only: every number comes from the scorecard's own star check, `tianwen dataset starless-check stars`
(StarlessStarCheck, #2694), run on each training master with its plates beside each other, so one detection of the input
serves them all. Per star (compact on green, 5 sigma), per plate: flat, DUG (a pit: any channel's mean inside 6 px below
-0.5 of the noise map's sigma under the input's own background) or LEFT (residue: above +0.5), by brightness band, on dark
sky and on smooth-bright background, and crowded.

    python -I plate_repair_audit.py --cli <tianwen.exe> --out <dir> [--repaired <root label=dir ...>] [--only <substring> ...]

Sessions: the 138 of <experiments>/r10/synth-sessions.txt (store plates in the bake's starless store) and R8's nine (its own
store), each with its teacher plate (<fast_scratch>/h4/teacher-med) where one exists. Results per session as JSON in
<out>/rows/, resumable; the maps the check writes are deleted after each master. Runs at below-normal priority.
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
from machine_paths import machine_path
BAKE = machine_path("datasets") + "/2026-10-12-full"
STORE = f"{BAKE}/starless/plates"
R8 = machine_path("scratch") + "/r8"
TEACHER = machine_path("fast_scratch") + "/h4/teacher-med/plates"
BELOW_NORMAL, NO_WINDOW = 0x00004000, 0x08000000

LINE = re.compile(r"^\s+(dark sky|smooth-bright background)\s+SNR\s+(\S+)\s+n\s+(\d+): flat\s+([\d.]+) %, dug\s+([\d.]+) %, left\s+([\d.]+) %")
CROWD = re.compile(r"^\s+crowded \(3\+ within 15 px\)\s+n\s+(\d+): flat\s+([\d.]+) %, dug\s+([\d.]+) %, left\s+([\d.]+) %")
STARS = re.compile(r": (\d+) stars \(compact, 5 sigma, green\)")


def stem(session):
    return session.replace("/", "_").replace("|", "_")


def sessions(extra_roots):
    out = []
    for line in open(machine_path("experiments") + "/r10/synth-sessions.txt", encoding="utf-8"):
        s = line.strip()
        if s:
            k = stem(s)
            out.append({"session": s, "stem": k, "master": f"{BAKE}/session-masters/{k}.fits", "store": f"{STORE}/{k}_plate.fits"})
    for line in open(f"{R8}/r8-new-sessions.txt", encoding="utf-8"):
        s = line.strip()
        if s:
            k = stem(s)
            out.append({"session": s, "stem": k, "master": f"{R8}/bake/session-masters/{k}.fits", "store": f"{R8}/starless/plates/{k}_plate.fits"})
    for r in out:
        t = f"{TEACHER}/{r['stem']}_plate.fits"
        r["teacher"] = t if os.path.exists(t) else None
        for label, root in extra_roots:
            p = f"{root}/{r['stem']}_plate.fits"
            r[label] = p if os.path.exists(p) else None
    return out


def parse(text):
    res, cur, stars = {}, None, None
    for line in text.splitlines():
        m = STARS.search(line)
        if m:
            stars = int(m.group(1))
        m = re.match(r"^  (\S+)$", line)
        if m:
            cur = m.group(1)
            res[cur] = {"rows": [], "crowded": None}
            continue
        if cur is None:
            continue
        m = LINE.match(line)
        if m:
            res[cur]["rows"].append({"bg": m.group(1), "band": m.group(2), "n": int(m.group(3)), "flat": float(m.group(4)),
                                     "dug": float(m.group(5)), "left": float(m.group(6))})
            continue
        m = CROWD.match(line)
        if m:
            res[cur]["crowded"] = {"n": int(m.group(1)), "flat": float(m.group(2)), "dug": float(m.group(3)), "left": float(m.group(4))}
    return stars, res


def run(r, cli, out, labels):
    dest = f"{out}/rows/{r['stem']}.json"
    if os.path.exists(dest):
        return "kept"
    plates = [f"{lab}={r[lab]}" for lab in labels if r.get(lab) and os.path.exists(r[lab])]
    if not os.path.exists(r["master"]) or not plates:
        json.dump({**r, "error": "no master or no plate"}, open(dest, "w", encoding="utf-8"))
        return "missing"
    work = f"{out}/work/{r['stem']}"
    os.makedirs(work, exist_ok=True)
    p = subprocess.run([cli, "dataset", "starless-check", "stars", r["master"], work, *plates, "--workers", "4"],
                       capture_output=True, text=True, creationflags=BELOW_NORMAL | NO_WINDOW)
    shutil.rmtree(work, ignore_errors=True)
    stars, res = parse(p.stdout)
    json.dump({**r, "exit": p.returncode, "stars": stars, "plates": res, "stderr": p.stderr[-800:] if p.returncode else ""},
              open(dest, "w", encoding="utf-8"), indent=1)
    return f"exit {p.returncode}"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cli", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--repaired", nargs="*", default=[], help="label=plates-dir of repaired plates")
    ap.add_argument("--only", nargs="*", default=[])
    ap.add_argument("--jobs", type=int, default=2)
    a = ap.parse_args()
    extra = [tuple(x.split("=", 1)) for x in a.repaired]
    labels = ["store", "teacher"] + [lab for lab, _ in extra]
    os.makedirs(f"{a.out}/rows", exist_ok=True)
    rows = sessions(extra)
    if a.only:
        rows = [r for r in rows if any(o.lower() in r["session"].lower() for o in a.only)]
    print(f"{len(rows)} sessions, {sum(1 for r in rows if r['teacher'])} with a teacher plate", flush=True)
    with ThreadPoolExecutor(a.jobs) as pool:
        for r, status in zip(rows, pool.map(lambda r: run(r, a.cli, a.out, labels), rows)):
            print(f"{status:8} {r['stem']}", flush=True)
    print("done", flush=True)


if __name__ == "__main__":
    main()
