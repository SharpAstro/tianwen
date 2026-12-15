"""Read E18a against its registration (docs/plans/denoiser-training.md, "E18a"). READ-ONLY.

  python e18a_read.py            (the e18a-score-{orc,est}-* files in <experiments>, beside E17's e17-score-* files)

D1: `none` (the shipped graph at four views, no level restore) against E17's convmapb_s2_v4 rows, field by field. P1:
`stretched` against `none`, every number. P2: `pedestal` against `stretched`, every error left and detail kept row at every
level and band, star spend and R, as means over E17's twelve readable fields (the re-keyed two left out, as E17 read).
"""
import glob
import re
import statistics as st

LEVELS = ['<0.30', '0.30-0.45', '0.45-0.60', '>=0.60']
BANDS = ['0-1', '1-2', '2-4']
import os
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
from machine_paths import machine_path
DIR = machine_path("experiments")
REKEYED = ('ZWO-ASI533MC-Pro_Optolong-L-Ultimate-3nm_eta-Car-Nebula_2025-01-31',
           'ZWO-ASI585MC-Pro_Unidentified-Broadband-BlueCut_Lagoon-Nebula_2025-05-25')
model_re = re.compile(r'^(\S+)\s+(\S+)\s*/\s*(\S+)\s*/\s*(\S+)\s+(\S+)\s*/\s*(\S+)\s*/\s*(\S+)\s+([-\d.]+)%:\s*(\S+)/\s*(\S+)/\s*(\S+)')
detail_re = re.compile(r'detail kept\s+(\S+(?: ref)?):\s*(.+)$')
error_re = re.compile(r'error left\s+(\S+(?: ref)?):\s*(.+)$')


def num(v):
    v = v.strip()
    return None if v in ('-', 'nan') else float(v)


def cells(text):
    return [[num(v) for v in c.split(',')] for c in text.split('|')]


def field_of(path, prefix):
    s = re.sub(rf'^.*?{prefix}-(orc|est)-', '', path.replace('\\', '/'))[:-4]
    for pre in ('n2n-bb-eval4-', 'n2n-e2-eval4b-', 'n2n-eval4-', 'n2n-e16b-evalb-'):
        if s.startswith(pre):
            return s[len(pre):]
    return s


def parse(prefix, cond):
    """{model: {field: {key: number}}}: R, the star spends, the matched columns, and every error left / detail kept cell."""
    out = {}
    for path in sorted(glob.glob(f'{DIR}/{prefix}-{cond}-*.txt')):
        fl = field_of(path, prefix)
        cur = None
        for line in open(path, encoding='utf-8', errors='replace'):
            s = line.strip()
            for rx, key in ((error_re, 'err'), (detail_re, 'detail')):
                m = rx.search(s)
                if m:
                    if 'never reaches' not in m.group(2) and cur is not None and m.group(1).strip() == 'full':
                        for li, row in enumerate(cells(m.group(2))):
                            for bi, x in enumerate(row):
                                out.setdefault(cur, {}).setdefault(fl, {})[f'{key}.{li}.{bi}'] = x
                    break
            else:
                mm = model_re.match(s)
                if mm:
                    cur = mm.group(1)
                    d = out.setdefault(cur, {}).setdefault(fl, {})
                    d['R'] = float(mm.group(8))
                    for i, v in enumerate(mm.group(9, 10, 11)):
                        d[f'spend{i}'] = num(v)
                    for i, v in enumerate(mm.group(2, 3, 4, 5, 6, 7)):
                        d[f'm{4 if i < 3 else 10}.{i % 3}'] = num(v)
    return out


def unit(k):
    return 0.1 if k == 'R' or k.startswith(('spend', 'm4', 'm10')) else 0.001


def compare(a, b, fields, label):
    worst, off, total = 0.0, [], 0
    for fl in fields:
        x, y = a.get(fl, {}), b.get(fl, {})
        for k in sorted(set(x) | set(y)):
            total += 1
            p, q = x.get(k), y.get(k)
            if p is None or q is None:
                if p != q:
                    off.append(f'{fl} {k}: {p} against {q}')
                continue
            d = abs(p - q) / unit(k)
            worst = max(worst, d)
            if d > 1.0001:
                off.append(f'{fl} {k}: {p} against {q}')
    print(f'{label}: {len(fields)} fields, {total} numbers; largest difference {worst:.2f} of the last printed place; '
          f'{len(off)} beyond one')
    for o in off[:12]:
        print(f'    {o}')
    return off


for cond in ('orc', 'est'):
    new, old = parse('e18a-score', cond), parse('e17-score', cond)
    fields = sorted(fl for fl in new.get('none', {}) if not fl.endswith(REKEYED))
    print(f'\n=== {cond}: {len(fields)} fields')
    compare(new.get('none', {}), old.get('convmapb_s2_v4', {}), fields, 'D1 none against E17 v4')
    compare(new.get('stretched', {}), new.get('none', {}), fields, 'P1 stretched against none')
    ped, stc = new.get('pedestal', {}), new.get('stretched', {})
    print('P2 pedestal against stretched, means over the fields a bin reads on for both (pedestal - stretched):')
    worst = {}
    for key, what in (('err', 'error left'), ('detail', 'detail kept')):
        for li in range(4):
            row = []
            for bi in range(3):
                k = f'{key}.{li}.{bi}'
                r = [fl for fl in fields if ped.get(fl, {}).get(k) is not None and stc.get(fl, {}).get(k) is not None]
                if not r:
                    row.append('   -   ')
                    continue
                a, b = st.mean(ped[fl][k] for fl in r), st.mean(stc[fl][k] for fl in r)
                big = max(abs(ped[fl][k] - stc[fl][k]) for fl in r)
                worst[(key, li, bi)] = (a - b, big)
                row.append(f'{b:.3f}->{a:.3f} ({a - b:+.4f}, field max {big:.3f}, {len(r)})')
            print(f'  {what:11s} {LEVELS[li]:>9s}: ' + ' | '.join(f'{BANDS[i]} {c}' for i, c in enumerate(row)))
    for k, name in (('R', 'R'), ('spend0', 'stars spent full'), ('m4.0', 'stars at 4%'), ('m10.0', 'stars at 10%')):
        r = [fl for fl in fields if ped.get(fl, {}).get(k) is not None and stc.get(fl, {}).get(k) is not None]
        if r:
            a, b = st.mean(ped[fl][k] for fl in r), st.mean(stc[fl][k] for fl in r)
            print(f'  {name:16s} {b:.2f} -> {a:.2f} ({a - b:+.2f}, {len(r)} fields)')
    rows = [v[0] for v in worst.values()]
    bright_detail = [worst[('detail', li, 1)][0] for li in (2, 3) if ('detail', li, 1) in worst]
    err_worse = max([worst[(k, li, bi)][0] for (k, li, bi) in worst if k == 'err'], default=0.0)
    print(f'  largest mean move {max(abs(x) for x in rows) if rows else 0:.4f}; error left worse by at most {err_worse:+.4f}; '
          f'bright 1-2 px detail kept {", ".join(f"{x:+.4f}" for x in bright_detail)}')
    p2 = rows and max(abs(x) for x in rows) <= 0.005
    safe = p2 and all(x >= -0.002 for x in bright_detail)
    unsafe = err_worse > 0.01 or any(x < -0.005 for x in bright_detail)
    print(f'  P2 {"HOLDS" if p2 else "MISSES"}; verdict {"SAFE" if safe else ("NOT SAFE" if unsafe else "between the lines")}')
