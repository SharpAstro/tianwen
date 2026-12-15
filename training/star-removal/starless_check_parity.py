"""The parity proof of the stars and glow checks in our own code (#2693): `tianwen dataset starless-check stars` and `glow`
against the lines the frozen remover_check2.py and glow_ring.py printed into a scored folder's score.log, line by line.

    python -I starless_check_parity.py --cli <tianwen with starless-check> --scored <out root>/w-<model> [...]
        --config <scorecard json> --work <a scratch folder> [--report parity.md]

For each scored folder it reruns both checks on the very masters and plates that folder was scored on (the Sagittarius
Triplet as the three-plane copies score_whole.py left there), into --work (never the scored folder), and compares every
printed line with the score.log's block for the same command: the same text, or the first differing line. The first line of
the stars check names the input and is compared too. Read-only on the scored folders. Glue only: every number is the two
programs' own output.

    python -I starless_check_parity.py planted --cli <tianwen> --reads planted-parity-reads.json --work <a scratch folder>
        [--report planted-parity.md]

The planted mode (#2742) reruns `starless-check planted` on every read the reads file lists (the planted, psf, donor and colour
question reads of the R16, R17 and plant-neb2 rounds) from a PlantSet JSON it writes per read into --work, and compares the
read block with the text plant_read.py printed, and the bins block with r16t_plant_bins.py's text where one exists, exact in
text and in count. Writes only into --work; exits non-zero on any difference.

    python -I starless_check_parity.py dig --cli <tianwen> --set dig-heldout-set.json --expected-read <dig_read.py's printout>
        --expected-rows <its dig-rows.json> --work <a scratch folder> [--report dig-parity.md]

The dig mode runs `starless-check dig` on a dig set (the held-out masters and the arms dig_read.py read; its frozen copy is
retrain/frozen/dig/) and compares its printed lines with the script's printout, blank lines included (the script's lines are
the verb's first; the verb goes on with the brightest tenth and the watched stars), and its rows with the script's
dig-rows.json: every arm's stars (master, ground, x, y) and peaks the same, the digs within 1e-9 and the colours the same.
"""
import argparse
import json
import re
import shutil
import os
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
from recorded_roots import load_record, swapped_set

ap = argparse.ArgumentParser()
ap.add_argument('mode', nargs='?', choices=['planted', 'dig'],
                help='planted: the planted-star reads; dig: the bright-star dig read; none: the stars and glow checks')
ap.add_argument('--cli', required=True)
ap.add_argument('--reads', help='planted mode: the reads file (training/star-removal/planted-parity-reads.json)')
ap.add_argument('--set', help='dig mode: the dig set (training/star-removal/dig-heldout-set.json)')
ap.add_argument('--expected-read', help="dig mode: dig_read.py's printout of that set")
ap.add_argument('--expected-rows', help="dig mode: the dig-rows.json it wrote")
ap.add_argument('--scored', nargs='*', default=[], help='scored folders (<out root>/w-<model>), each with its score.log')
ap.add_argument('--config', help="the scorecard config the folders were scored with (masters, glow_threshold)")
ap.add_argument('--work', required=True, help='scratch folder for the stars check\'s maps; emptied per master')
ap.add_argument('--workers', default='8')
ap.add_argument('--stars-min-lines', type=int, default=13,
                help='the stars check prints this many stdout lines (its block in score.log goes on with stderr); fewer is a failure')
ap.add_argument('--report')
a = ap.parse_args()
if a.mode == 'planted':
    if not a.reads:
        ap.error('planted needs --reads')
elif a.mode == 'dig':
    if not (a.set and a.expected_read and a.expected_rows):
        ap.error('dig needs --set, --expected-read and --expected-rows')
elif not a.scored or not a.config:
    ap.error('the stars and glow run needs --scored and --config')
cfg = json.loads(Path(a.config).read_text(encoding='utf-8')) if a.config else {}


def blocks(log):
    """The score.log's (command line, stdout) blocks, in order. score_whole.py wrote `$ <cmd>`, then stdout, then stderr."""
    out, cur, body = [], None, []
    for line in Path(log).read_text(encoding='utf-8', errors='replace').splitlines():
        if line.startswith('$ '):
            if cur is not None:
                out.append((cur, body))
            cur, body = line[2:], []
        elif cur is not None:
            body.append(line)
    if cur is not None:
        out.append((cur, body))
    return out


def python_lines(log, script, master_name):
    """The LAST block of `script` on a master whose file name ends the given way, its stdout lines (without stderr: the
    stars check's stderr was a warning or empty, and the glow's empty), trailing blank lines dropped."""
    found = None
    for cmd, body in blocks(log):
        if script in cmd and master_name in cmd:
            found = body
    if found is None:
        return None
    return found


def run(args):
    t0 = time.perf_counter()
    r = subprocess.run([str(x) for x in args], capture_output=True, text=True)
    if r.returncode != 0:
        raise SystemExit(f'{args[:4]} exited {r.returncode}: {r.stderr[-2000:]}')
    return [l for l in r.stdout.splitlines()], time.perf_counter() - t0


BANNER = re.compile(r'^tianwen \d+\.\d+\.\d+\+\S+ built ')


def compare(expected, got, exact, min_lines=1):
    """(same, detail). exact (the glow check, whose Python block has no stderr): ours equals the block, line for line and
    in count. Otherwise (the stars check, whose block goes on with stderr after stdout): ours is a prefix of the block and
    has at least min_lines lines, so a verb that stopped printing early, or dropped a line, is no longer reported as the
    same. The CLI's own banner (`tianwen <version> built <time>`, first on every command) is no line of the check's."""
    want = [l for l in expected if l.strip() != '']
    have = [l for l in got if l.strip() != '' and not BANNER.match(l)]
    for i, (w, h) in enumerate(zip(want, have)):
        if w != h:
            return False, f'line {i + 1}: python `{w}` / ours `{h}`'
    if exact and len(want) != len(have):
        return False, f'python {len(want)} lines, ours {len(have)}'
    if len(have) < max(1, min_lines) or len(have) > len(want):
        return False, f'python {len(want)} lines, ours {len(have)} (at least {max(1, min_lines)} expected)'
    return True, f'{len(have)} lines the same'


def split_read(lines):
    """(read block, bins block): the read block ends at its guard line, the first one starting `planted `."""
    for i, l in enumerate(lines):
        if l.startswith('planted '):
            return lines[:i + 1], lines[i + 1:]
    return lines, []


def read_block(text_file, label):
    """A read's expected text: the whole file, or (label given) the block of a combined file from its `<label>: N plants over
    seeds` line to its `planted <label> ` line."""
    lines = Path(text_file).read_text(encoding='utf-8', errors='replace').splitlines()
    if label is None:
        return lines
    start = next((i for i, l in enumerate(lines) if l.startswith(label + ': ') and 'plants over seeds' in l), None)
    end = next((i for i, l in enumerate(lines) if l.startswith('planted ' + label + ' ')), None)
    if start is None or end is None or end < start:
        return []
    return lines[start:end + 1]


def run_planted():
    work = Path(a.work)
    work.mkdir(parents=True, exist_ok=True)
    reads = load_record(a.reads)['reads']
    rows, times = [], []
    for n, r in enumerate(reads, 1):
        what = f"{r['group']}: {r['label']}"
        try:
            sets = work / f"set-{n:02d}.json"
            sets.write_text(json.dumps({
                'label': r['label'], 'master': r['master'], 'masterPlate': r['masterPlate'],
                'seeds': [{'seed': s, 'planted': f"{r['folder']}/planted-{s}.fits", 'plants': f"{r['folder']}/plants-{s}.tsv", 'plate': p}
                          for s, p in zip(r['seeds'], r['plates'])]}, indent=1), encoding='utf-8')
            got, secs = run([a.cli, 'dataset', 'starless-check', 'planted', '--set', sets])
        except SystemExit as e:
            rows.append((what, False, str(e)[:300], 0.0))
            print(f'{what}: FAILED {e}', flush=True)
            continue
        got = [l for l in got if l.strip() != '' and not BANNER.match(l)]
        got_read, got_bins = split_read(got)
        want = read_block(r['readFile'], r['readBlock'])
        if not want:
            rows.append((what, False, 'the expected read block was not found in ' + r['readFile'], secs))
            continue
        same, detail = compare(want, got_read, True)
        if same and r.get('binsFile'):
            same, bdetail = compare(read_block(r['binsFile'], None), got_bins, True)
            detail = f'read {detail}; bins {bdetail}'
        elif same:
            detail = f'read {detail}; no bins text on disk'
        rows.append((what, same, detail, secs))
        print(f'{what}: {same} ({detail}) {secs:.1f} s', flush=True)
    md = ['| read | the same | detail | seconds |', '|---|---|---|---|']
    md += [f'| {w} | {"yes" if s else "**no**"} | {d} | {t:.1f} |' for w, s, d, t in rows]
    text = '\n'.join(md) + '\n'
    print(text)
    if a.report:
        Path(a.report).write_text(text, encoding='utf-8')
    sys.exit(0 if all(s for _, s, _, _ in rows) else 1)


def run_dig():
    work = Path(a.work)
    work.mkdir(parents=True, exist_ok=True)
    rows_file = work / 'dig-rows.json'
    got, secs = run([a.cli, 'dataset', 'starless-check', 'dig', '--set', swapped_set(a.set, work), '--rows', rows_file])
    have = [l for l in got if not BANNER.match(l)]
    want = [l for l in Path(a.expected_read).read_text(encoding='utf-8').splitlines() if l != 'dig_read.py done']
    first = next((i for i, (w, h) in enumerate(zip(want, have)) if w != h), None)
    if first is None and len(have) >= len(want):
        lines = (True, f'{len(want)} of the script\'s lines the same, then {len(have) - len(want)} of the verb\'s own')
    elif first is None:
        lines = (False, f'the script printed {len(want)} lines, the verb {len(have)}')
    else:
        lines = (False, f'line {first + 1}: python `{want[first]}` / ours `{have[first]}`')
    ours = json.loads(rows_file.read_text(encoding='utf-8'))
    theirs = json.loads(Path(a.expected_rows).read_text(encoding='utf-8'))
    problems, count, worst = [], 0, 0.0
    for arm, rows in ours.items():
        ref = theirs.get(arm, [])
        if [r[:5] for r in rows] != [r[:5] for r in ref]:
            problems.append(f'{arm}: stars or peaks differ ({len(rows)} rows against {len(ref)})')
            continue
        for x, y in zip(rows, ref):
            count += 1
            if x[6] != y[6]:
                problems.append(f'{arm} {x[:4]}: colour {x[6]!r} against {y[6]!r}')
            for p, q in zip(x[5], y[5]):
                p, q = (None if v is None or v != v else v for v in (p, q))  # our null is the script's NaN
                if (p is None) != (q is None) or (p is not None and abs(p - q) > 1e-9):
                    problems.append(f'{arm} {x[:4]}: dig {p!r} against {q!r}')
                elif p is not None:
                    worst = max(worst, abs(p - q))
    rows_same = (not problems, f'{count} rows in {len(ours)} arms, the largest dig difference {worst:.2g}' if not problems else '; '.join(problems[:5]))
    text = '\n'.join(['| check | the same | detail |', '|---|---|---|',
                      f'| printed lines | {"yes" if lines[0] else "**no**"} | {lines[1]} |',
                      f'| rows | {"yes" if rows_same[0] else "**no**"} | {rows_same[1]} |',
                      f'| time | | {secs:.1f} s |']) + '\n'
    print(text)
    if a.report:
        Path(a.report).write_text(text, encoding='utf-8')
    sys.exit(0 if lines[0] and rows_same[0] else 1)


if a.mode == 'planted':
    run_planted()
if a.mode == 'dig':
    run_dig()

rows, times = [], []
work = Path(a.work)
for folder in map(Path, a.scored):
    log = folder / 'score.log'
    model = folder.name
    sag_master = folder / f'rgb-{Path(cfg["masters"]["sag"]).name}'
    sag_plate = folder / 'rgb-sag_starless.fits'
    cases = [('andromeda', Path(cfg['masters']['andromeda']), folder / 'andromeda_starless.fits'),
             ('tarantula', Path(cfg['masters']['tarantula']), folder / 'tarantula_starless.fits'),
             ('sag', sag_master, sag_plate)]
    for name, master, plate in cases:
        if work.exists():
            shutil.rmtree(work)
        expected = python_lines(log, 'remover_check2.py', master.name)
        got, secs = run([a.cli, 'dataset', 'starless-check', 'stars', master, work, f'm={plate}', '--workers', a.workers])
        same, detail = compare(expected or [], got, False, a.stars_min_lines)
        rows.append((model, f'stars {name}', same, detail))
        times.append((model, f'stars {name}', secs))
        glow_plate = plate
        thr = ','.join(str(float(v)) for v in cfg['glow_threshold'][name])
        expected = python_lines(log, 'glow_ring.py', master.name)
        got, secs = run([a.cli, 'dataset', 'starless-check', 'glow', master, glow_plate, '--threshold', thr])
        same, detail = compare(expected or [], got, True)
        rows.append((model, f'glow {name}', same, detail))
        times.append((model, f'glow {name}', secs))
        print(f'{model} {name}: stars {rows[-2][2]} ({rows[-2][3]}), glow {rows[-1][2]} ({rows[-1][3]})', flush=True)
if work.exists():
    shutil.rmtree(work)

md = ['| model | check | the same | detail |', '|---|---|---|---|']
md += [f'| {m} | {c} | {"yes" if s else "**no**"} | {d} |' for m, c, s, d in rows]
md += ['', '| model | check | seconds |', '|---|---|---|']
md += [f'| {m} | {c} | {t:.1f} |' for m, c, t in times]
text = '\n'.join(md) + '\n'
print(text)
if a.report:
    Path(a.report).write_text(text, encoding='utf-8')
sys.exit(0 if all(s for _, _, s, _ in rows) else 1)
