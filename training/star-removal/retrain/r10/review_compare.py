"""What the review fixes of #2677/#2678 change in R10's data (review-compare.ps1's exports).
1. synthetic: <rounds>/r10-review/synth-new against r10-proof5/export (R10's frozen binary): every file under
   tiles/ byte for byte, and the rows of degradations.jsonl field by field;
2. real pairs: teach-new against teach-old, the four teacher sessions' nucleus cells: tiles byte for byte, and each keep
   mask's counted pixels (fp16 0/1, one channel).
    python -I review_compare.py
"""
import json
import os
import numpy as np

import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
R = machine_path("rounds") + "/r10-review"


def files(root):
    out = {}
    for d, _, names in os.walk(os.path.join(root, "tiles")):
        for n in names:
            p = os.path.join(d, n)
            out[os.path.relpath(p, root).replace("\\", "/")] = p
    return out


def rows(root, name):
    with open(os.path.join(root, name), encoding="utf-8") as fh:
        return [json.loads(l) for l in fh if l.strip()]


def compare(old, new, label):
    a, b = files(old), files(new)
    print(f"== {label}: {len(a)} files before, {len(b)} after; only before {len(a.keys() - b.keys())}, only after {len(b.keys() - a.keys())}")
    differ = []
    for k in sorted(a.keys() & b.keys()):
        with open(a[k], "rb") as f1, open(b[k], "rb") as f2:
            if f1.read() != f2.read():
                differ.append(k)
    kinds = {}
    for k in differ:
        kind = "keep" if ".keep" in k or "keep" in os.path.basename(k) else ("sigma" if ".sigma." in k else "tile")
        kinds[kind] = kinds.get(kind, 0) + 1
    print(f"   differing files: {len(differ)} {kinds}")
    masks = [k for k in differ if "keep" in os.path.basename(k)]
    added = removed = total = 0
    for k in masks:
        m0 = np.fromfile(a[k], "<f2") > 0.5
        m1 = np.fromfile(b[k], "<f2") > 0.5
        added += int((m1 & ~m0).sum()); removed += int((m0 & ~m1).sum()); total += int(m0.sum())
    if masks:
        print(f"   keep masks: {len(masks)} differ; counted before {total}, after: {added} added, {removed} removed")
    allmasks = [k for k in a if "keep" in os.path.basename(k)]
    if allmasks:
        before = sum(int((np.fromfile(a[k], "<f2") > 0.5).sum()) for k in allmasks)
        print(f"   all keep masks: {len(allmasks)}, counted pixels before {before}")
    for name in ("degradations.jsonl",):
        if not (os.path.exists(os.path.join(old, name)) and os.path.exists(os.path.join(new, name))):
            continue
        r0, r1 = rows(old, name), rows(new, name)
        fields = {}
        key = lambda r: r.get("Tile")
        d1 = {key(r): r for r in r1}
        for r in r0:
            s = d1.get(key(r))
            if s is None:
                continue
            for f in set(r) | set(s):
                if r.get(f) != s.get(f):
                    fields[f] = fields.get(f, 0) + 1
        print(f"   {name}: {len(r0)} rows before, {len(r1)} after; fields that differ: {fields or 'none'}")


compare(machine_path("rounds") + "/r10-proof5/export", f"{R}/synth-new", "synthetic, five switches")
if os.path.exists(f"{R}/teach-new/tiles-manifest.jsonl"):
    compare(f"{R}/teach-old", f"{R}/teach-new", "teacher real pairs, nucleus cells")
