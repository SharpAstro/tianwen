"""Read E17 against its registration (#2647 and its amendment; docs/plans/denoiser-training.md, "E17"). READ-ONLY.

  python e17_read.py            (the e17-score-{orc,est}-* files in <experiments>, beside E16b's e16b-score-* files)

D1 first: the shipped graph at one view (convmapb_s2_v1) against E16b's convmapb_s2 rows, field by field. Then the
predictions, 2 views against 1, orc, full strength, means over the fields a bin is readable on for both.
"""
import glob
import re
import statistics as st

LEVELS = ['<0.30', '0.30-0.45', '0.45-0.60', '>=0.60']
import os
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
from machine_paths import machine_path
DIR = machine_path("experiments")
model_re = re.compile(r'^(\S+)\s+(\S+)\s*/\s*(\S+)\s*/\s*(\S+)\s+(\S+)\s*/\s*(\S+)\s*/\s*(\S+)\s+([-\d.]+)%:\s*(\S+)/\s*(\S+)/\s*(\S+)')
detail_re = re.compile(r'detail kept\s+(\S+(?: ref)?):\s*(.+)$')
error_re = re.compile(r'error left\s+(\S+(?: ref)?):\s*(.+)$')
VIEWS = [f'convmapb_s2_v{v}' for v in (1, 2, 4, 8)]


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
    d = dict(full={}, spend={}, matched={}, detail={}, err={})
    for path in sorted(glob.glob(f'{DIR}/{prefix}-{cond}-*.txt')):
        fl = field_of(path, prefix)
        cur = None
        for line in open(path, encoding='utf-8', errors='replace'):
            s = line.strip()
            for rx, key in ((error_re, 'err'), (detail_re, 'detail')):
                m = rx.search(s)
                if m:
                    label = m.group(1).strip()
                    if 'never reaches' not in m.group(2) and cur is not None and not label.startswith('gauss1'):
                        d[key].setdefault(fl, {})[(cur, label)] = cells(m.group(2))
                    break
            else:
                mm = model_re.match(s)
                if mm:
                    cur = mm.group(1)
                    vals = [num(v) for v in mm.group(2, 3, 4, 5, 6, 7)]
                    d['full'].setdefault(cur, {})[fl] = float(mm.group(8))
                    d['spend'].setdefault(cur, {})[fl] = tuple(num(x) for x in mm.group(9, 10, 11))
                    d['matched'].setdefault(cur, {})[(fl, 4)] = vals[0:3]
                    d['matched'].setdefault(cur, {})[(fl, 10)] = vals[3:6]
    return d


def flat(d, model, fl):
    """Every number a model's rows print on one field, keyed, for D1."""
    out = {}
    if fl in d['full'].get(model, {}):
        out['R'] = d['full'][model][fl]
        for i, x in enumerate(d['spend'][model][fl]):
            out[f'spend{i}'] = x
        for pct in (4, 10):
            for i, x in enumerate(d['matched'][model].get((fl, pct), [])):
                out[f'm{pct}.{i}'] = x
    for key in ('err', 'detail'):
        for (name, label), table in d[key].get(fl, {}).items():
            if name != model:
                continue
            for li, row in enumerate(table):
                for bi, x in enumerate(row):
                    out[f'{key}.{label}.{li}.{bi}'] = x
    return out


def d1(cond):
    new, old = parse('e17-score', cond), parse('e16b-score', cond)
    fields = sorted(new['full'].get('convmapb_s2_v1', {}))
    worst, off, total = 0.0, [], 0
    for fl in fields:
        a, b = flat(new, 'convmapb_s2_v1', fl), flat(old, 'convmapb_s2', fl)
        if not b:
            off.append((fl, 'no E16b row'))
            continue
        for k in sorted(set(a) | set(b)):
            x, y = a.get(k), b.get(k)
            total += 1
            if x is None or y is None:
                if x != y:
                    off.append((fl, f'{k}: {x} against {y}'))
                continue
            unit = 0.1 if k in ('R',) or k.startswith(('spend', 'm4', 'm10')) else 0.01
            diff = abs(x - y)
            worst = max(worst, diff / unit)
            if diff > unit * 1.0001:
                off.append((fl, f'{k}: {x} against {y}'))
    print(f'D1 ({cond}): {len(fields)} fields, {total} numbers; largest difference {worst:.2f} units of the last place; '
          f'{len(off)} beyond one unit')
    for fl, what in off[:20]:
        print(f'    {fl} {what}')
    # The fields by name, kept apart from the message, so a field with no E16b row is excluded like any other.
    return {fl for fl, _ in off}


def mean_over(d, key, label, li, bi, models, fields):
    """Each model's mean over the fields where all of them read the bin, and those fields."""
    readable = []
    for fl in fields:
        t = d[key].get(fl, {})
        if all((m, label) in t and t[(m, label)][li][bi] is not None for m in models):
            readable.append(fl)
    return {m: (st.mean(d[key][fl][(m, label)][li][bi] for fl in readable) if readable else None) for m in models}, readable


failed = set()
for cond in ('orc', 'est'):
    failed |= d1(cond)
# A field D1 fails is not E16b's cells (the re-keyed store's tiles changed there), and the registration stops the read for
# it: the verdicts read the fields that reproduce, and the run with every field is printed after them for the record.
def read(cond, scope):
    """One condition over one set of fields: the tables, and under orc the registered predictions."""
    d = parse('e17-score', cond)
    models = [m for m in VIEWS if m in d['full']]
    fields = sorted(set.intersection(*(set(d['full'][m]) for m in models))) if models else []
    if scope == 'D1 fields':
        fields = [fl for fl in fields if fl not in failed]
    elif cond == 'orc':
        print('\n\n######## the same over every field, D1 failures included, for the record ########')
    print(f'\n=== {cond} ({scope}): {len(fields)} fields, models {", ".join(models)}')
    if len(models) < 2:
        return
    print('R, full-strength removal (percent), mean over the fields: ' +
          ', '.join(f'{m[-2:]} {st.mean(d["full"][m][fl] for fl in fields):.2f}' for m in models))
    for pct in (4, 10):
        print(f'stars / compact / extended amplitude spent at {pct}% removed: ' + '; '.join(
            f'{m[-2:]} ' + ' / '.join(
                (f'{st.mean(v):.2f}' if (v := [d["matched"][m][(fl, pct)][i] for fl in fields
                                                 if d["matched"][m].get((fl, pct)) and d["matched"][m][(fl, pct)][i] is not None]) else '-')
                for i in range(3))
            for m in models))
    for key, what in (('err', 'ERROR LEFT'), ('detail', 'DETAIL KEPT')):
        print(f'{what} at full strength, bands 0-1 / 1-2 / 2-4 px:')
        for li in range(4):
            parts = []
            for bi in range(3):
                means, readable = mean_over(d, key, 'full', li, bi, models, fields)
                parts.append((bi, means, len(readable)))
            print(f'  {LEVELS[li]:>9s} ({parts[0][2]:2d} fields) ' + '   '.join(
                f'{m[-2:]} ' + '/'.join(f'{p[1][m]:.3f}' if p[1][m] is not None else '  -  ' for p in parts) for m in models))

    if cond != 'orc':
        return
    print('\nPREDICTIONS (orc, v2 against v1):')
    v1, v2, v8 = 'convmapb_s2_v1', 'convmapb_s2_v2', 'convmapb_s2_v8'
    falls = []
    for li in range(4):
        m, r = mean_over(d, 'err', 'full', li, 0, [v1, v2, v8], fields)
        if r:
            falls.append((LEVELS[li], m[v1] - m[v2], m[v2] - m[v8], len(r)))
    for lv, f12, f28, n in falls:
        print(f'  (1) 0-1 px error left at {lv} ({n} fields): falls {f12:+.4f} (needs at least +0.01); (6) 8 against 2 {f28:+.4f}')
    print(f'  (1) {"HOLDS" if falls and all(f >= 0.01 for _, f, _, _ in falls) else "MISSES"} at every level')
    ok2 = True
    for li in range(4):
        m, r = mean_over(d, 'err', 'full', li, 1, [v1, v2], fields)
        if r:
            f = m[v1] - m[v2]
            ok2 &= f >= -0.01
            print(f'  (2) 1-2 px error left at {LEVELS[li]} ({len(r)} fields): falls {f:+.4f}')
    print(f'  (2) {"HOLDS" if ok2 else "MISSES"}')
    kill3, ok3 = False, True
    for li in range(4):
        m, r = mean_over(d, 'detail', 'full', li, 1, [v1, v2], fields)
        if r:
            dd = m[v2] - m[v1]
            ok3 &= abs(dd) <= 0.005
            kill3 |= dd < -0.01
            print(f'  (3) 1-2 px detail kept at {LEVELS[li]} ({len(r)} fields): {m[v1]:.4f} to {m[v2]:.4f} ({dd:+.4f})')
    print(f'  (3) {"KILL" if kill3 else ("HOLDS" if ok3 else "MISSES (no kill)")}')
    s1 = [d['matched'][v1][(fl, 10)][0] for fl in fields if d['matched'][v1].get((fl, 10)) and d['matched'][v2].get((fl, 10))
          and d['matched'][v1][(fl, 10)][0] is not None and d['matched'][v2][(fl, 10)][0] is not None]
    s2 = [d['matched'][v2][(fl, 10)][0] for fl in fields if d['matched'][v1].get((fl, 10)) and d['matched'][v2].get((fl, 10))
          and d['matched'][v1][(fl, 10)][0] is not None and d['matched'][v2][(fl, 10)][0] is not None]
    if s1:
        ds = st.mean(s2) - st.mean(s1)
        print(f'  (4, amended) stars spent at 10% removed ({len(s1)} fields): {st.mean(s1):.2f} to {st.mean(s2):.2f} ({ds:+.2f}): '
              f'{"KILL" if ds > 2 else ("HOLDS" if abs(ds) <= 1 else "MISSES (no kill)")}')
    r1 = st.mean(d['full'][v1][fl] for fl in fields)
    r2 = st.mean(d['full'][v2][fl] for fl in fields)
    print(f'  (5) R {r1:.2f} to {r2:.2f} ({r2 - r1:+.2f}, needs at least +1): {"HOLDS" if r2 - r1 >= 1 else "MISSES"}')



for scope in ('D1 fields', 'all fields'):
    for cond in ('orc', 'est'):
        read(cond, scope)
