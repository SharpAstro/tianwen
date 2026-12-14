"""R19 (split R18): the r19syn arm's teacher export (R18's teacher sessions with R16's teacher recipe, no --big-star-plates,
R16's cell list) against R18's own teacher export. It must hold R18's cells less the two R18 added for big stars, and every
cell R18 gave no big-star target must be the same to the byte, file by file. Prints the counts; exits 1 on any other
difference.
    python -I compare_teach.py <R18 teach root> <r19syn teach root> <cell id>... (the added cells, "<session-dir-part>:x_y")
"""
import hashlib
import os
import re
import sys


def cells(root):
    out = {}
    tiles = os.path.join(root, 'tiles')
    for d in sorted(os.listdir(tiles)):
        for f in os.listdir(os.path.join(tiles, d)):
            m = re.match(r'^(x\d+_y\d+)_(.+)$', f)
            if m:
                out.setdefault((d, m.group(1)), set()).add(m.group(2))
    return out


def digest(path):
    h = hashlib.sha256()
    with open(path, 'rb') as fh:
        for block in iter(lambda: fh.read(1 << 20), b''):
            h.update(block)
    return h.hexdigest()


def main():
    old_root, new_root, added = sys.argv[1], sys.argv[2], sys.argv[3:]
    old, new = cells(old_root), cells(new_root)
    added_keys = set()
    for a in added:
        part, cell = a.split(':')
        hits = [k for k in old if part in k[0] and k[1] == cell]
        if len(hits) != 1:
            print(f'the added cell {a} names {len(hits)} cells of R18'); sys.exit(1)
        added_keys.add(hits[0])
    want = set(old) - added_keys
    if set(new) != want:
        print('cell sets differ: only in R18 less the added', sorted(want - set(new))[:10], '; only in r19syn', sorted(set(new) - want)[:10])
        sys.exit(1)
    big = {k for k, files in old.items() if 'deg000.bigstar.f16' in files}
    same = differ = 0
    bad = []
    for k in sorted(want):
        names = old[k] - {'deg000.bigstar.f16'}
        if new[k] != names:
            bad.append(f'{k}: files {sorted(new[k] ^ names)}'); continue
        diff = [n for n in sorted(names) if digest(os.path.join(old_root, 'tiles', k[0], f'{k[1]}_{n}')) != digest(os.path.join(new_root, 'tiles', k[0], f'{k[1]}_{n}'))]
        if not diff:
            same += 1
        elif k in big:
            differ += 1
        else:
            bad.append(f'{k}: {diff}')
    print(f'cells: R18 {len(old)}, r19syn {len(new)} (R18 less the {len(added_keys)} added); R18 big-star cells kept {len(big & want)}; '
          f'the same to the byte {same}; differing where R18 had a big-star target {differ}; differing elsewhere {len(bad)}')
    if bad:
        print('\n'.join(bad[:20])); sys.exit(1)


if __name__ == '__main__':
    main()
