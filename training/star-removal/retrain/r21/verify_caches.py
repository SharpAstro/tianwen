"""R21 (draft): proves each of R21's caches is R19's r19tea cache (<rounds>/r19/cache-tea) less omega Cen's cells
it should lack, to the byte: the cell keys, and per cell its tiles, noise planes (and which slots have one), catalogue planes
and star targets. Its empty-window targets are compared too and reported (they are seeded per cell).
    python -I verify_caches.py <cache> none|half
Exit 0 only when every check holds.
"""
import json, sys
import numpy as np
import os
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path

TEA = machine_path("rounds") + "/r19/cache-tea"
T = machine_path("rounds") + "/r21"
OMEGA = "QHYCCD-QHY294C/IDAS-LPS-D3/Omega-Cen-Cluster/2026-02-20|QHY294PROC|ome Cen Cluster|IDAS LPS D3"
TILE = 256

cache, dose = sys.argv[1], sys.argv[2]
mt = json.load(open(f"{TEA}/meta.json", encoding="utf-8"))
mn = json.load(open(f"{cache}/meta.json", encoding="utf-8"))
for k in ("slots", "injected", "has_subs", "draws", "channels", "catalogue_version", "catalogue_draws", "mono_as_rgb_sessions", "val_cells"):
    if mt.get(k) != mn.get(k) and k != "catalogue_draws":
        raise SystemExit(f"meta {k}: tea {mt.get(k)!r}, new {mn.get(k)!r}")
tea_keys = [tuple(k) for k in mt["keys"]]
new_keys = [tuple(k) for k in mn["keys"]]
if dose == "none":
    want = [k for k in tea_keys if k[0] != OMEGA]
elif dose == "half":
    kept = set()
    for line in open(f"{T}/omega-half-kept.tsv", encoding="utf-8"):
        x, y, s = line.rstrip("\n").split("\t")
        kept.add((s, int(x), int(y)))
    want = [k for k in tea_keys if k[0] != OMEGA or k in kept]
else:
    raise SystemExit("dose: none or half")
if sorted(new_keys) != sorted(want):
    extra = sorted(set(new_keys) - set(want))[:3]
    lack = sorted(set(want) - set(new_keys))[:3]
    raise SystemExit(f"keys differ: {len(new_keys)} in the cache, {len(want)} wanted; extra {extra}, lacking {lack}")
n_omega = sum(1 for k in new_keys if k[0] == OMEGA)
idx = {k: i for i, k in enumerate(tea_keys)}
S, C, D = mt["slots"], mt["channels"], mt["draws"]


def mm(path, n, shape):
    return np.memmap(path, dtype=np.float16, mode="r", shape=(n,) + shape)


nt, nn = len(tea_keys), len(new_keys)
pairs = [
    ("tiles", "tiles.f16", (S, C, TILE, TILE)),
    ("noise planes", "sigma.f16", (S, TILE, TILE)),
    ("catalogue", "catalogue.f16", (D, 4, TILE, TILE)),
]
for what, f, shape in pairs:
    a, b = mm(f"{TEA}/{f}", nt, shape), mm(f"{cache}/{f}", nn, shape)
    bad = [new_keys[j] for j in range(nn) if not np.array_equal(a[idx[new_keys[j]]].view(np.uint16), b[j].view(np.uint16))]
    if bad:
        raise SystemExit(f"{what}: {len(bad)} of {nn} cells differ from cache-tea, e.g. {bad[:2]}")
    print(f"{what}: all {nn} cells equal cache-tea's to the byte")
for what, f in (("noise-plane slots", "sigma_has.npy"), ("star targets", "stars.npy")):
    a, b = np.load(f"{TEA}/{f}"), np.load(f"{cache}/{f}")
    bad = [new_keys[j] for j in range(nn) if not np.array_equal(a[idx[new_keys[j]]], b[j])]
    if bad:
        raise SystemExit(f"{what}: {len(bad)} of {nn} cells differ from cache-tea, e.g. {bad[:2]}")
    print(f"{what}: all {nn} cells equal cache-tea's")
a, b = np.load(f"{TEA}/empty.npy"), np.load(f"{cache}/empty.npy")
same = sum(1 for j in range(nn) if np.array_equal(a[idx[new_keys[j]]], b[j]))
print(f"empty-window targets: {same} of {nn} cells equal cache-tea's (reported, not a check)")
print(f"verified {dose}: {nn} cells ({n_omega} of omega Cen's), cache-tea's {nt} less {nt - nn}")
