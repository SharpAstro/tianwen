"""E18's eval read as registered (docs/plans/denoiser-training.md, E18, prediction 3 and the kill's first two lines), the
way e17_read.py reads E17: the e18-score-{orc,est}-* files in <experiments>, full strength, means over the fields a bin is
readable on for every run, the arm and the control each the mean of its two seeds. READ-ONLY.
    python e18_eval_read.py
First a reproduction check: the shipped rows here against E17's convmapb_s2_v4 rows (the same weights, four views).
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
RUNS = ['e18ctl_s0', 'e18ctl_s1', 'e18arm_s0', 'e18arm_s1']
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
                    d['matched'].setdefault(cur, {})[(fl, 10)] = vals[3:6]
    return d


def table_of(d, key, model, fl):
    return d[key].get(fl, {}).get((model, 'full'))


def repro(cond):
    new, old = parse('e18-score', cond), parse('e17-score', cond)
    worst, n, off = 0.0, 0, []
    for fl in sorted(new['full'].get('shipped', {})):
        if fl not in old['full'].get('convmapb_s2_v4', {}):
            off.append(f'{fl}: no E17 row'); continue
        a, b = new['full']['shipped'][fl], old['full']['convmapb_s2_v4'][fl]
        n += 1; worst = max(worst, abs(a - b) / 0.1)
        for key in ('err', 'detail'):
            ta, tb = table_of(new, key, 'shipped', fl), table_of(old, key, 'convmapb_s2_v4', fl)
            if ta is None or tb is None:
                continue
            for ra, rb in zip(ta, tb):
                for x, y in zip(ra, rb):
                    n += 1
                    if (x is None) != (y is None):
                        off.append(f'{fl} {key}: {x} against {y}')
                    elif x is not None:
                        worst = max(worst, abs(x - y) / 0.01)
    print(f'reproduction ({cond}): shipped against E17 convmapb_s2_v4, {n} numbers, largest difference {worst:.2f} units of '
          f'the last place; {len(off)} unmatched')
    for o in off[:10]:
        print('   ', o)


def readable(d, key, li, bi, models, fields):
    return [fl for fl in fields if all(table_of(d, key, m, fl) is not None and table_of(d, key, m, fl)[li][bi] is not None
                                       for m in models)]


def arm_means(values):
    """Per run means -> shipped, control (seed mean), arm (seed mean)."""
    ctl = (values['e18ctl_s0'] + values['e18ctl_s1']) / 2
    arm = (values['e18arm_s0'] + values['e18arm_s1']) / 2
    return values['shipped'], ctl, arm


def read(cond):
    d = parse('e18-score', cond)
    models = ['shipped'] + RUNS
    missing = [m for m in models if m not in d['full']]
    if missing:
        raise SystemExit(f'{cond}: no rows for {missing}')
    fields = sorted(set.intersection(*(set(d['full'][m]) for m in models)))
    print(f'\n=== {cond}: {len(fields)} fields; columns shipped / control (seed mean) / arm (seed mean), arm seeds s0 s1')
    R = {m: st.mean(d['full'][m][fl] for fl in fields) for m in models}
    sh, c, a = arm_means(R)
    print(f'R full-strength removal: {sh:.2f} / {c:.2f} / {a:.2f}   (s0 {R["e18arm_s0"]:.2f}, s1 {R["e18arm_s1"]:.2f}; '
          f'ctl s0 {R["e18ctl_s0"]:.2f}, s1 {R["e18ctl_s1"]:.2f})')
    sf = [fl for fl in fields if all(d['matched'][m].get((fl, 10)) and d['matched'][m][(fl, 10)][0] is not None for m in models)]
    S = {m: st.mean(d['matched'][m][(fl, 10)][0] for fl in sf) for m in models}
    ssh, sc, sa = arm_means(S)
    print(f'stars spent at 10% removed ({len(sf)} fields): {ssh:.2f} / {sc:.2f} / {sa:.2f}')
    verdict = dict(err=True, detail=True, kill_err=False, kill_detail=False)
    worst_err = (0.0, '')
    for key, what in (('err', 'ERROR LEFT'), ('detail', 'DETAIL KEPT')):
        print(f'{what} at full strength, bands {" / ".join(BANDS)} px:')
        for li in range(4):
            parts = []
            for bi in range(3):
                r = readable(d, key, li, bi, models, fields)
                if not r:
                    parts.append(None); continue
                M = {m: st.mean(table_of(d, key, m, fl)[li][bi] for fl in r) for m in models}
                sh_, c_, a_ = arm_means(M)
                parts.append((sh_, c_, a_, len(r)))
                if key == 'err':
                    if abs(a_ - c_) > 0.02:
                        verdict['err'] = False
                    if a_ - c_ > 0.05:
                        verdict['kill_err'] = True
                    if a_ - c_ > worst_err[0]:
                        worst_err = (a_ - c_, f'{LEVELS[li]} {BANDS[bi]} px')
                elif bi == 1 and li >= 2:
                    if a_ < 0.97:
                        verdict['detail'] = False
                        verdict['kill_detail'] = True
            print(f'  {LEVELS[li]:>9s} ' + '   '.join(
                ('    -    ' if p is None else f'{p[0]:.3f}/{p[1]:.3f}/{p[2]:.3f} ({p[3]:2d})') for p in parts))
    print(f'PREDICTION 3 ({cond}):')
    print(f'  error left within 0.02 of the control at every level and band: {"HOLDS" if verdict["err"] else "MISSES"}'
          f' (largest rise {worst_err[0]:+.4f} at {worst_err[1] or "-"})')
    print(f'  detail kept 1-2 px at the two bright levels at least 0.97: {"HOLDS" if verdict["detail"] else "MISSES"}')
    print(f'  stars spent at 10% within 0.3 of the control: {sa - sc:+.2f} -> {"HOLDS" if abs(sa - sc) <= 0.3 else "MISSES"}')
    print(f'  R within 2 points of the control: {a - c:+.2f} -> {"HOLDS" if abs(a - c) <= 2 else "MISSES"}')
    print(f'  KILL lines: detail kept under 0.97 at a bright level: {"FIRES" if verdict["kill_detail"] else "no"}; '
          f'error left 0.05 over the control: {"FIRES" if verdict["kill_err"] else "no"}')


for cond in ('orc', 'est'):
    repro(cond)
for cond in ('orc', 'est'):
    read(cond)
