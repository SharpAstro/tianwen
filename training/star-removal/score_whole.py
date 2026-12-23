"""Round 2's scorecard: a star remover on WHOLE masters (docs/plans/star-remover-training.md, "Round 2"), one row per model.
Round 1 read our models on 256 px tiles; on whole masters the judges (StarNet2, SXT) were far ahead, and ours dig a hole in
blue's shoulder under Andromeda's bright stars and leave light in the Tarantula's sharp cores. This reads exactly that:
  - Andromeda (the owner's master): bright dark-sky stars flat and dug (starless-check stars), and blue's residual at 1.5-3 and
    3-4.5 px over 2,160 bright isolated stars (profiles.py), in sigma;
  - the held-out Tarantula of 2026-10-17: bright dark-sky stars flat and left, the core residual R/G/B at 0-1.5 px, crowded
    stars flat, Gaia BP 17-19 removed and purity (starless-check stars, gaia_remover_check, profiles);
  - every master: the glow left around bright clipped stars (starless-check glow: median, p90 and the share above the config's
    glow_threshold, in the export's stretch and the master's noise sigma; Sagittarius is in score.json only);
  - the Sagittarius Triplet's crowded stars flat (mono, as three planes), and M31's nucleus taken (the guard, at most 5 %).
  - every master's bright extended light (nebula_rows.py, #2245): the share of it a fill made BRIGHTER than the input, the
    broad light taken, and the input's bright compact peaks left standing. The star rows above pass a flat patch, a star
    put back inside a protected core and nebula taken with the stars; these do not.
  - every master's faint catalogued stars on bright nebula (nebula_stars_row.py, 2026-11-22): the median share of each
    star's light the plate took and the share of stars it took under half of, beside the same on dark sky. It needs
    the config's "gaia" CSV per master (`tianwen solve <master> --export-gaia <csv>`).
  - every master's 9 to 41 px band against the JUDGE's own plate, cell by cell (judge_band_rows.py, #2404): the mottle the
    plate leaves on the cells the judge leaves flat, and its band over the judge's on the cells where the judge keeps
    structure. It needs the config's "judge" plate per master (StarXTerminator's starless plate of that master).
    Reported, no bar: it replaces R4f's added row (2), which read two cells picked by eye.
Plates are made at one view (how a model ships) into <out root>/<tag>/ and reused when present; a judge's existing
plates are linked in with --plates. Glue only: every number is parsed from the checks' own output.
    python score_whole.py <tag> --config scorecard.local.json --model a.onnx [b.onnx ...] [--views 1]
    python score_whole.py <tag> --config scorecard.local.json --plates andromeda=... tarantula=... sag=...
The machine's paths (the three masters, each one's Gaia CSV, the tianwen executables, the output root) come from a config
file, which `scorecard.example.json` shows and `scorecard.local.json` (ignored by git) holds; each can be given on the
command line instead (--master NAME=PATH, --gaia NAME=CSV, --judge NAME=PLATE, --cli, --check-cli, --out-root). Nothing in
this folder names a machine.

Two executables, on purpose: "cli" makes the plates (`image remove-stars`), and stays the build a round's plates were made
with; "check_cli" runs the measures that moved into our own code (#2693): `dataset starless-check stars` (dark-sky flat /
dug / left, crowded, field light, blotch; was remover_check2.py, and it writes the input's background, noise and source
table into check2-<master>/, which gaia_remover_check.py reads) and `dataset starless-check glow` (was glow_ring.py). They
print the Python's lines, so the parsers below are unchanged.
"""
import argparse
import json
import re
import shutil
import subprocess
import sys
from pathlib import Path

import numpy as np
from astropy.io import fits

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))        # the arm driver runs this with -I, which leaves the script's folder off sys.path
from nebula_stars_parse import parse_row
import judge_band_parse
sys.path.insert(0, str(HERE.parent / 'denoise'))
from pilot_progress import progress as pilot_progress, state as pilot_state

NAMES = ('andromeda', 'tarantula', 'sag')
p = argparse.ArgumentParser()
p.add_argument('tag')
p.add_argument('--config', help='JSON with "cli", "out_root", and "masters" and "gaia" {andromeda, tarantula, sag}; '
                                'default scorecard.local.json beside this script when present')
p.add_argument('--cli', help='the tianwen executable that makes the plates (overrides the config)')
p.add_argument('--check-cli', help="the tianwen executable with `dataset starless-check`, which runs the measures (overrides the "
                                   "config's 'check_cli')")
p.add_argument('--out-root', help='where <tag>/ is made (overrides the config)')
p.add_argument('--master', nargs='+', default=[], metavar='NAME=PATH', help='an input master (overrides the config)')
p.add_argument('--gaia', nargs='+', default=[], metavar='NAME=CSV', help="a master's Gaia CSV, `tianwen solve <master> --export-gaia <csv>` "
                                                                      "(overrides the config's 'gaia')")
p.add_argument('--judge', nargs='+', default=[], metavar='NAME=PLATE', help="the judge's starless plate of a master, StarXTerminator's "
                                                                        "(overrides the config's 'judge')")
p.add_argument('--model', nargs='+')
p.add_argument('--views', default='1')
p.add_argument('--plates', nargs='+', default=[])
p.add_argument('--workers', default='8', help="threads for the stars check's 25 px median (at most 8 beside a training run)")
a = p.parse_args()
cfg_path = Path(a.config) if a.config else HERE / 'scorecard.local.json'
if a.config and not cfg_path.exists():
    raise SystemExit(f'config {cfg_path} does not exist')
cfg = json.loads(cfg_path.read_text(encoding='utf-8')) if cfg_path.exists() else {}
CLI = a.cli or cfg.get('cli')
CHECK_CLI = a.check_cli or cfg.get('check_cli')
OUT_ROOT = a.out_root or cfg.get('out_root')
MASTERS = {k: Path(v) for k, v in {**cfg.get('masters', {}), **dict(x.split('=', 1) for x in a.master)}.items()}
GAIA = {k: v for k, v in {**cfg.get('gaia', {}), **dict(x.split('=', 1) for x in a.gaia)}.items()}
JUDGE = {k: v for k, v in {**cfg.get('judge', {}), **dict(x.split('=', 1) for x in a.judge)}.items()}
missing = [what for what, v in (('cli', CLI), ('check_cli', CHECK_CLI), ('out_root', OUT_ROOT), *((f'masters.{n}', MASTERS.get(n)) for n in NAMES),
                                *((f'gaia.{n}', GAIA.get(n)) for n in NAMES), *((f'judge.{n}', JUDGE.get(n)) for n in NAMES)) if not v]
if missing:
    raise SystemExit(f'not set (config or command line): {", ".join(missing)}')
out = Path(OUT_ROOT) / a.tag
out.mkdir(parents=True, exist_ok=True)
log = open(out / 'score.log', 'a', encoding='utf-8')


given = dict(x.split('=', 1) for x in a.plates)
# Every run() below is one piece of work: a plate still to be made (`image remove-stars`, one per master with no plate yet) or one
# check of one master. Pilot reads "<finished>/<N> pieces" off stdout, so the total is counted up front: the plates to make plus
# the 19 checks, and a number is printed before a piece starts that counts only the pieces already finished (0/N first, N/N never
# before the last has ended). The row print stays the last line.
CHECKS = 19
PLATES_TO_MAKE = sum(1 for k in NAMES if k not in given and not (out / f'{k}_starless.fits').exists())
TOTAL = PLATES_TO_MAKE + CHECKS
pieces_finished = 0


def run(args, cwd=None):
    global pieces_finished
    words = [Path(str(x)).stem if str(x).endswith('.py') else str(x) for x in args[1:]]
    what = ' '.join(w for w in words if not w.startswith('-'))[:80]
    master = next((Path(str(x)).name for x in args[2:] if '=' not in str(x) and not str(x).startswith('-') and Path(str(x)).suffix), '')
    label = f'{what} on {master}' if master else what
    if pieces_finished < TOTAL:
        pilot_progress(pieces_finished, TOTAL, 'pieces', label)
    else:
        pilot_state(f'piece {pieces_finished + 1}: {label}')      # a piece added beyond TOTAL is named, never a done above the total
    r = subprocess.run([str(x) for x in args], cwd=cwd or out, capture_output=True, text=True)
    log.write(f'$ {" ".join(map(str, args))}\n{r.stdout}\n{r.stderr}\n'); log.flush()
    if r.returncode != 0:
        raise SystemExit(f'{args[0]} {args[1] if len(args) > 1 else ""} exited {r.returncode}; see {out / "score.log"}')
    pieces_finished += 1
    return r.stdout


plates = {}
for k in NAMES:
    src = MASTERS[k]
    dst = out / f'{k}_starless.fits'
    if k in given and not dst.exists():
        shutil.copyfile(given[k], dst)
    if not dst.exists():
        if not a.model:
            raise SystemExit(f'no plate for {k}: give --model or --plates {k}=...')
        mono = ['--mono-as-rgb'] if k == 'sag' else []
        # --no-protect-cores: the scorecard reads the remover alone (M31's nucleus guard), and protection is the default now.
        # --no-fill-digs: likewise, so a row stays the model's own output as past rows were (the dig-fill step is the default
        # since #2204; a plate with it is scored by handing it over with --plates).
        # --keep-overshoot: the plate is not held under its input (#2433), or the 'added' row would read 0 by construction.
        # --no-giant-step: likewise the model's own output (since 2026-12-22 a giant star is taken out by measurement before the
        # model sees the master), where this build has the step: a round's frozen build from before it knows no such option.
        verb_help = subprocess.run([str(CLI), 'image', 'remove-stars', '--help'], capture_output=True, text=True).stdout
        giants = ['--no-giant-step'] if '--no-giant-step' in verb_help else []
        run([CLI, 'image', 'remove-stars', src, '-o', dst, '--no-stars', *giants, '--no-protect-cores', '--no-fill-digs', '--keep-overshoot', '--views', a.views, *mono, '--model', *a.model])
    plates[k] = dst


def three(path):
    """The stars check reads three channels: a mono plate goes in as three copies of its plane (and its first line names
    the copy, as it always has)."""
    d = fits.getdata(path)
    if d.ndim == 3:
        return path
    t = out / f'rgb-{path.name}'
    if not t.exists():
        fits.PrimaryHDU(np.repeat(d[None], 3, 0)).writeto(t)
    return t


def check2_rows(text, name):
    r, cur = {}, None
    for line in text.splitlines():
        if re.match(r'^  [A-Za-z0-9_]+\s*$', line):
            cur = line.strip()
        elif cur == name:
            m = re.search(r'dark sky\s+SNR\s+100-1000.*?flat\s+([\d.]+) %, dug\s+([\d.]+) %, left\s+([\d.]+) %', line)
            if m:
                r['dark_flat'], r['dark_dug'], r['dark_left'] = map(float, m.groups())
            m = re.search(r'crowded \(3\+ within 15 px\)\s+n\s+\d+: flat\s+([\d.]+) %', line)
            if m:
                r['crowded_flat'] = float(m[1])
            m = re.search(r'BP 17-19:.*removed \(over half\) ([\d.]+) %', line)
            if m:
                r['bp1719'] = float(m[1])
            m = re.search(r'purity, whole frame: ([\d.]+) %', line)
            if m:
                r['purity'] = float(m[1])
    return r


def profile_rows(text, name):
    r = {}
    for line in text.splitlines():
        m = re.match(rf'^\s+{re.escape(name)} ([RGB]) residual:\s+(.*)$', line)
        if m:
            r[m[1]] = [float(x) for x in m[2].split()]
    return r


score = {}
py = sys.executable


def stars_check(master, work, plate):
    """`dataset starless-check stars` (was remover_check2.py): the same lines, and the input's maps written into work."""
    return run([CHECK_CLI, 'dataset', 'starless-check', 'stars', master, work, f'm={plate}', '--workers', a.workers])


a_txt = stars_check(three(MASTERS['andromeda']), out / 'check2-andromeda', three(plates['andromeda']))
score['andromeda'] = check2_rows(a_txt, 'm')
pa = run([py, HERE / 'profiles.py', MASTERS['andromeda'], f'm={plates["andromeda"]}'])
score['andromeda']['profile'] = profile_rows(pa, 'm')
t_txt = stars_check(MASTERS['tarantula'], out / 'check2-tarantula', plates['tarantula'])
g_txt = run([py, '-I', HERE / 'gaia_remover_check.py', MASTERS['tarantula'], out / 'check2-tarantula', f'm={plates["tarantula"]}'])
score['tarantula'] = {**check2_rows(t_txt, 'm'), **check2_rows(g_txt, 'm')}
pt = run([py, HERE / 'profiles.py', MASTERS['tarantula'], f'm={plates["tarantula"]}'])
score['tarantula']['profile'] = profile_rows(pt, 'm')
s_txt = stars_check(three(MASTERS['sag']), out / 'check2-sag', three(plates['sag']))
score['sag'] = check2_rows(s_txt, 'm')
glow_cfg = cfg.get('glow_threshold', {})
for k, master, plate in (('andromeda', MASTERS['andromeda'], plates['andromeda']), ('tarantula', MASTERS['tarantula'], plates['tarantula']),
                         ('sag', three(MASTERS['sag']), three(plates['sag']))):
    thr = ','.join(str(float(v)) for v in glow_cfg[k])      # a master with no threshold in the config is a KeyError, never a guess
    g_txt = run([CHECK_CLI, 'dataset', 'starless-check', 'glow', master, plate, '--threshold', thr])
    score[k]['glow'] = {}
    for m in re.finditer(r'^glow ([RGB]) n (\d+) median ([-\d.]+) p90 ([-\d.]+) above ([\d.]+) %', g_txt, re.M):
        score[k]['glow'][m[1]] = {'n': int(m[2]), 'median': float(m[3]), 'p90': float(m[4]), 'above': float(m[5])}
    if sorted(score[k]['glow']) != ['B', 'G', 'R']:
        raise KeyError(f'starless-check glow printed no glow line for every channel of {k}; see {out / "score.log"}')
nuc = run([py, HERE / 'm31_nucleus.py', MASTERS['andromeda'], plates['andromeda']]).strip().splitlines()[-1]
m = re.search(r'nucleus 0-6 px\s+([+-][\d.]+)% /\s+([+-][\d.]+)% /\s+([+-][\d.]+)%', nuc)
score['nucleus'] = [float(x) for x in m.groups()]
# What the star rows cannot see on bright extended light (#2245): light a fill ADDED over the input, broad light taken, the
# input's bright peaks left standing. Read on EVERY score, and carried in the row, since the owner found by eye on 2026-11-19
# flat patches, stars put back in cores and nebula taken that every star row had passed.
nebula = {}
for k, label in (('andromeda', 'And'), ('tarantula', 'Tar'), ('sag', 'Sag')):
    lines = run([py, '-I', HERE / 'nebula_rows.py', MASTERS[k], plates[k], '--name', label]).splitlines()
    score[k]['nebula'] = lines[0]
    nebula[k] = next(x for x in lines if x.startswith('short: '))[len('short: '):]
# Faint catalogued stars on bright nebula (the owner, 2026-11-22: the Lagoon's "+" stars). The catalogue of each master is
# the config's "gaia" CSV (checked up front with the other settings), never a skipped row.
nebstars = {}
for k, label in (('andromeda', 'And'), ('tarantula', 'Tar'), ('sag', 'Sag')):
    line = run([py, '-I', HERE / 'nebula_stars_row.py', MASTERS[k], GAIA[k], plates[k], '--name', label]).strip().splitlines()[-1]
    m = parse_row(line, label)
    if m is None:
        raise KeyError(f'nebula_stars_row.py printed no row for {k} ("{line}"); see {out / "score.log"}')
    score[k]['nebula_stars'] = m
    nebstars[k] = f"{label} stars on nebula taken {m['bright_taken']} left {m['bright_left']}{'' if m['bright_left'] == '-' else '%'}"
# The 9 to 41 px band against the judge's own plate (#2404): on the cells the judge leaves flat the plate's mottle, on the
# cells where the judge keeps structure the plate's band over the judge's. A row that asks for less band than the judge
# keeps rewards smoothing structure away (R4f's row (2) did, in one of its two cells), so both sides are read.
judged = {}
for k, label in (('andromeda', 'And'), ('tarantula', 'Tar'), ('sag', 'Sag')):
    text = run([py, '-I', HERE / 'judge_band_rows.py', JUDGE[k], f'plate={plates[k]}'])
    m = next((r for r in map(judge_band_parse.parse_row, text.splitlines()) if r is not None), None)
    if m is None:
        raise KeyError(f'judge_band_rows.py printed no plate line for {k}; see {out / "score.log"}')
    score[k]['judge_band'] = m
    judged[k] = judge_band_parse.short(label, m)
(out / 'score.json').write_text(json.dumps(score, indent=1))

def glow_field(d):
    """median / p90 / share of stars above the threshold, green (the luminance channel), in sigma-pixels and %."""
    g = d['glow']['G']
    return f"G {g['median']:.1f}/{g['p90']:.1f} above {g['above']:.0f}%"


A, T, S = score['andromeda'], score['tarantula'], score['sag']
row = (f"{a.tag:>10} | And dark flat {A['dark_flat']:5.1f} dug {A['dark_dug']:5.1f} | blue 1.5-3 {A['profile']['B'][1]:+.2f} "
       f"3-4.5 {A['profile']['B'][2]:+.2f} | Tar dark flat {T['dark_flat']:5.1f} left {T['dark_left']:5.1f} core "
       f"{T['profile']['R'][0]:+.2f}/{T['profile']['G'][0]:+.2f}/{T['profile']['B'][0]:+.2f} | Tar crowded {T['crowded_flat']:5.1f} "
       f"BP17-19 {T['bp1719']:5.1f} purity {T['purity']:.1f} | Sag crowded {S['crowded_flat']:5.1f} | nucleus "
       f"{'/'.join(f'{x:.1f}' for x in score['nucleus'])} % | And glow {glow_field(A)} | Tar glow {glow_field(T)}"
       f" | {nebula['andromeda']} | {nebula['tarantula']} | {nebula['sag']} | {nebstars['sag']} | {nebstars['tarantula']}"
       f" | {nebstars['andromeda']} | {judged['sag']} | {judged['tarantula']} | {judged['andromeda']}")
(out / 'row.txt').write_text(row + '\n')
pilot_progress(min(pieces_finished, TOTAL), TOTAL, 'pieces', 'scored')
print(row)
