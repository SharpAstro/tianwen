"""E17: map E16b's session ids onto 2026-09-29-full as it stands after the rekey of 2026-10-02, which appended the filter
to some ids (the cells' positions are unchanged). An id is kept when the store holds it; otherwise it becomes the one
current id that starts with it plus '|' and is not a flip half. Anything else stops. The eval's train list
(arms/eval-rf-train-1.txt, the Pleiades) needs no mapping: the store still holds its id as written, and run-e17.ps1 reads
it from arms/ as it stands.
    python -I e17_rekey_lists.py <training/denoise folder>"""
import json, sys

import os
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
from machine_paths import machine_path
STORE = machine_path("datasets") + '/2026-09-29-full/tiles-manifest.jsonl'
ids = set()
for line in open(STORE, encoding='utf-8'):
    ids.add(json.loads(line)['SessionId'])


def remap(old):
    if old in ids:
        return old
    hits = [s for s in ids if s.startswith(old + '|') and 'flip=' not in s]
    if len(hits) != 1:
        raise SystemExit(f'{old!r}: {len(hits)} candidates {hits}')
    return hits[0]


def arms(src, dst):
    out = []
    for line in open(src, encoding='utf-8'):
        s = line.rstrip('\r\n')
        if not s.strip() or s.startswith('#'):
            out.append(s)
            continue
        new = remap(s.strip())
        if new != s.strip():
            print(f'  {s.strip()}\n    -> {new}')
        out.append(new)
    open(dst, 'w', encoding='utf-8', newline='\n').write('\n'.join(out) + '\n')


def cells(src, dst):
    out, moved = [], 0
    for line in open(src, encoding='utf-8'):
        s = line.rstrip('\r\n')
        if not s or s.startswith('#'):
            out.append(s)
            continue
        x, y, sid = s.split('\t')
        new = remap(sid)
        moved += new != sid
        out.append(f'{x}\t{y}\t{new}')
    open(dst, 'w', encoding='utf-8', newline='\n').write('\n'.join(out) + '\n')
    print(f'  {src}: {moved} cells re-keyed')


arms(sys.argv[1] + '/arms/e16b-eval-bright.txt', machine_path("experiments") + '/e17-lists/e16b-eval-bright.txt')
cells(machine_path("experiments") + '/e16b-lists/bright-eval-added.txt', machine_path("experiments") + '/e17-lists/bright-eval-added.txt')
