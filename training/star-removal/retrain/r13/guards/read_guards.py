"""R13's guard table (#2695): R12's copy of R11's reader (retrain/r12/guards/read_guards.py, #2687) with R13's two models as
the arm read and R12 beside it, the bars unchanged, as R13's registration says.

R12's header follows. R12's guard table (#2687): R11's reader (retrain/r11/guards/read_guards.py, #2684) with R12's two
models as the arm read and R11 arm b beside it, the bars unchanged, as R12's registration says ("Every guard of R11's
table, read by R11's reader").

Every value comes from a scoring output that already exists; nothing is scored, exported or trained here. Each row of
R10's posted guard table was traced to its source file and line (the R10 column re-reads R10's own files and must give
R10's posted numbers; `repro` says whether it does). The same reading is then applied to R12 and to R13. The
question's bar is R9c seed 0 as R13's own question logs read it (R11's logs' figure is printed beside it).

    python -I read_guards.py            -> <experiments>/r13/guards/guards.md (and the same table on stdout)

Read-only: it opens files under <experiments>/r10/score to <experiments>/r13/score, <experiments>/explore/<model>, <experiments>/h4
(R9c's plants), <scratch>/f2-logs-master/score-<model> (contracts) and
<scratch>/f2-whole-master/w-<model>-pcs+floor5/score.log (a cross-check of the field-light line), and
writes only guards.md beside this script.
"""
import json
import math
import os
import re

HERE = os.path.dirname(os.path.abspath(__file__))
import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "..", "denoise"))
from machine_paths import machine_path
E2 = machine_path("experiments")
EXPLORE = f"{E2}/explore"
SCORE = {"r10": f"{E2}/r10/score", "r11": f"{E2}/r11/score", "r12": f"{E2}/r12/score", "r13": f"{E2}/r13/score"}
R9C = ["r9c_w3f5_s0", "r9c_w3f5_s1"]
ARMS = {"R10": ["r10_s0", "r10_s1"], "R12": ["r12_s0", "r12_s1"], "R13": ["r13_s0", "r13_s1"]}
ALL = [m for ms in ARMS.values() for m in ms]
READ = ("R12", "R13")   # the arms with verdict columns; R10 is the reproduction check


def rnd(m):
    return "r10" if m.startswith("r10") else "r12" if m.startswith("r12") else "r13" if m.startswith("r13") else "r11"


def label(m):
    """The split-heldout.log label of a model: 'R10 s0', 'R11a s1'."""
    return "R" + m.split("_")[0][1:] + " " + m.split("_")[1]


class Src:
    """A value with the file and the 1-based line it was read from."""

    def __init__(self, value, path, line):
        self.value, self.path, self.line = value, path, line

    def where(self):
        return f"{os.path.basename(self.path)}:{self.line}"


def lines(path):
    with open(path, encoding="utf-8", errors="replace") as f:
        return f.read().splitlines()


def grab(path, regex, start=None, stop=None, nth=0):
    """The nth match of `regex` in `path`, searched after the first line matching `start` and before `stop`.
    Returns (match, 1-based line number); raises if there is none, so a missing source is never a silent blank."""
    ls = lines(path)
    i0 = 0
    if start:
        i0 = next(i for i, l in enumerate(ls) if re.search(start, l)) + 1
    k = 0
    for i in range(i0, len(ls)):
        if stop and re.search(stop, ls[i]):
            break
        mt = re.search(regex, ls[i])
        if mt:
            if k == nth:
                return mt, i + 1
            k += 1
    raise SystemExit(f"no match for {regex!r} in {path} (start {start!r}, nth {nth})")


# ---------------------------------------------------------------------------------------------------------------- sources
def step_log(m):
    return f"{SCORE[rnd(m)]}/step-{m}.log"


def scorecard_row(m, chain):
    """The scorecard row of a model as trained (`w-<m> |`) or through the chain (`w-<m>-pcs+floor5 |`)."""
    p = step_log(m)
    rx = rf"^w-{re.escape(m)}-pcs\+floor5 \|" if chain else rf"^\s*w-{re.escape(m)} \|"
    mt, ln = grab(p, rx)
    row = lines(p)[ln - 1]
    f = lambda r, g=1: float(re.search(r, row).group(g))
    return {
        "and_dark_flat": Src(f(r"And dark flat\s+([-\d.]+)"), p, ln),
        "and_dug": Src(f(r"And dark flat\s+[-\d.]+ dug\s+([-\d.]+)"), p, ln),
        "tar_dark_flat": Src(f(r"Tar dark flat\s+([-\d.]+)"), p, ln),
        "tar_crowded": Src(f(r"Tar crowded\s+([-\d.]+)"), p, ln),
        "purity": Src(f(r"purity ([-\d.]+)"), p, ln),
        "sag_crowded": Src(f(r"Sag crowded\s+([-\d.]+)"), p, ln),
        "and_glow_g": Src(f(r"And glow G ([-\d.]+)/"), p, ln),
        "tar_glow_g": Src(f(r"Tar glow G ([-\d.]+)/"), p, ln),
    }


def short_lines(m, chain):
    """The three `short:` nebula lines (andromeda, tarantula, sag) as trained or through the chain."""
    p = step_log(m)
    start, stop = (r"^--- through the chain:", r"field light taken") if chain else (r"^--- as trained:", r"^--- faint")
    out = {}
    for k in range(3):
        mt, ln = grab(p, r"short: (\w+) neb added ([-\d.]+)% broad ([-\d.]+) peaks standing", start, stop, nth=k)
        out[mt.group(1)] = {"added": Src(float(mt.group(2)), p, ln), "broad": Src(float(mt.group(3)), p, ln)}
    return out


def faint_left(m, where):
    """The faint 3-10 share left on a bright core, as trained (`=== REAL the Lagoon core` / `=== REAL 30 Doradus`)."""
    p = step_log(m)
    mt, ln = grab(p, rf"{re.escape(m)} as trained leaves \(over half the peak\): faint 3-10 (\d+) % of", rf"^=== REAL {where}")
    return Src(float(mt.group(1)), p, ln)


def field_light(m):
    """The Tarantula's field light through the chain: the SECOND `field light taken` line of the step log (the order is
    andromeda, tarantula, sag), cross-checked against the tarantula block of the chain plate's own score.log."""
    p = step_log(m)
    mt, ln = grab(p, r"field light taken .*densest tenth of cells ([-\d.]+) %, sparsest half (\S+) %, whole frame ([-\d.]+) %", nth=1)
    dense, whole = float(mt.group(1)), float(mt.group(3))
    sl = f"{machine_path('scratch')}/f2-whole-master/w-{m}-pcs+floor5/score.log"
    if os.path.exists(sl):
        m2, _ = grab(sl, r"field light taken .*densest tenth of cells ([-\d.]+) %, sparsest half (\S+) %, whole frame ([-\d.]+) %",
                     start=r"^tarantula\.fits:", stop=r"rgb-Sag")
        assert (float(m2.group(1)), float(m2.group(3))) == (dense, whole), f"{m}: field light line is not the Tarantula's"
    return Src(dense, p, ln), Src(whole, p, ln)


def level_aside(m):
    """Gaia BP 17-19 with the level set aside, through the chain (gaia-compact.txt, echoed in the step log)."""
    p = f"{EXPLORE}/{m}/gaia-compact.txt"
    mt, ln = grab(p, rf"^{re.escape(m)} chain\s+17-19\s+\d+\s+([\d.]+) /\s+([\d.]+)")
    return Src(float(mt.group(2)), p, ln)


def peaks_top(m):
    """The brightest tenth of the Tarantula's compact peaks standing, as trained, as a COUNT: nebula_rows.py prints the
    share of the top tenth (amp >= the 90th percentile, which for n distinct peaks is n - ceil(0.9 (n - 1)) of them)."""
    p = f"{EXPLORE}/{m}/nebula-trained.txt"
    mt, ln = grab(p, r"^neb tarantula: .* of (\d+) compact peaks .* of the brightest tenth ([\d.]+) %")
    n = int(mt.group(1))
    ntop = n - math.ceil(0.9 * (n - 1))
    count = round(float(mt.group(2)) * ntop / 100)
    return Src(count, p, ln), ntop, float(mt.group(2))


def plant(m, kind):
    """Planted rows: `scorecard` (r1x-plant.sh.log, 205 Lagoon plants), `dark` (its dark half), `psf` and `donor`
    (r1x-plant-stamps.sh.log)."""
    r9c = m in R9C
    if kind in ("scorecard", "dark"):
        p = (f"{E2}/h4/r4j-plant.sh-{m}.log" if m == R9C[0] else f"{E2}/h4/r4j-plant.sh-{m}+r9c_ctl_s1.log") if r9c \
            else f"{SCORE[rnd(m)]}/{rnd(m)}-plant.sh.log"
        mt, ln = grab(p, rf"^\S+ planted {re.escape(m)} bright n \d+ left ([\d.]+) % \| dark n \d+ left ([\d.]+) %")
        return Src(float(mt.group(1 if kind == "scorecard" else 2)), p, ln)
    p = (f"{E2}/h4/r4j-plant-stamps.sh-{m}.log" if m == R9C[0] else f"{E2}/h4/r4j-plant-stamps.sh-{m}+r9c_ctl_s1.log") if r9c \
        else f"{SCORE[rnd(m)]}/{rnd(m)}-plant-stamps.sh.log"
    mt, ln = grab(p, rf"^\S+ {kind} planted {re.escape(m)} bright n \d+ left ([\d.]+) %")
    return Src(float(mt.group(1)), p, ln)


def question(m, views, which, rnd_of=None):
    """The question on the L-Quad Lagoon of 2026-07-06: `colour` or `mono` (the channels' mean), 1 view
    (question/r1x_question.log) or 2 views (question-v2/r1x_question_v2.log). R9c's rows are read from the round's log."""
    r = rnd_of or rnd(m)
    p = f"{SCORE[r]}/question/{r}_question.log" if views == 1 else f"{SCORE[r]}/question-v2/{r}_question_v2.log"
    mt, ln = grab(p, rf"^planted {re.escape(m)} {which} bright n \d+ left ([\d.]+) %", start=r"^lagoon-lq-2026-07-06:",
                  stop=r"^lagoon-trifid")
    return Src(float(mt.group(1)), p, ln)


def comet_box(m, chain):
    """C/2025 R3's frame, the Orion core's 400 px box taken (split-heldout.log, `R1x s0 trained` / `chain`)."""
    p = f"{SCORE[rnd(m)]}/split-heldout.log"
    mt, ln = grab(p, r"^C/2025 R3 at")
    row = lines(p)[ln - 1]
    v = re.search(rf"{re.escape(label(m))} {'chain' if chain else 'trained'} ([\d.]+)", row)
    return Src(float(v.group(1)), p, ln)


def contract(m):
    p = f"{machine_path('scratch')}/f2-logs-master/score-{m}/{m}.contract.json"
    d = json.load(open(p, encoding="utf-8"))
    return d, p


# ------------------------------------------------------------------------------------------------------- bright stars
TOPS = {'antares-2026-04-21': 13.8, 'sigma-sco-2026-04-21': 6.0, 'antares-2024-05-28': 12.2, 'antares-2023-05-15': 10.9,
        'sigma-sco-2023-05-15': 5.4, 'taygeta-2022-01-05': 18.7, 'asterope-2022-01-05': 14.8, '22-tau-2022-01-05': 13.3,
        'maia-2022-01-05': 20.3, 'merope-2022-01-05': 19.0, 'alcyone-2022-01-05': 24.2, 'electra-2022-01-05': 21.0,
        'atlas-2022-01-05': 20.2, 'taygeta-2022-01-04': 18.7, 'asterope-2022-01-04': 14.9, '22-tau-2022-01-04': 13.5,
        'maia-2022-01-04': 19.9, 'merope-2022-01-04': 18.6, 'alcyone-2022-01-04': 22.9, 'electra-2022-01-04': 20.7,
        'atlas-2022-01-04': 18.8, 'alnitak-2025-10-28': 13.9, 'iota-ori-2025-10-15': 12.3, 'lambda-cen-2026-02-20': 12.2,
        'south-of-merope-2022-01-04': 8.8, 'south-of-merope-2022-01-05': 9.7}   # r10_bright_read.py's, unchanged
SMALL = sorted((s for s, t in TOPS.items() if t < 15.0), key=lambda q: TOPS[q])
CLIP_RINGS = (0, 8, 22)
NEB_RINGS = (40, 60, 80, 100, 120, 140)
M45 = ["merope-2022-01-05", "maia-2022-01-05", "electra-2022-01-05"]


def rings(model):
    """explore/<model>/bright-stars.txt as r10_bright_read.py / r11_m45.py parse it: star -> block -> ring start ->
    the channels' mean of the ring median (master's pixel sigma, less the plate's sky)."""
    out, star, blk = {}, None, None
    for line in lines(f"{EXPLORE}/{model}/bright-stars.txt"):
        mt = re.match(r"=== (\S+) ", line)
        if mt:
            star = mt.group(1); out[star] = {}; continue
        mt = re.match(r"(.+?): ring medians", line)
        if mt:
            blk = "model" if mt.group(1).endswith("as trained") and model in mt.group(1) else mt.group(1)
            out[star][blk] = {}; continue
        mt = re.match(r"\s+(\d+) to\s+(\d+)\s+([-\d.]+) /\s+([-\d.]+) /\s+([-\d.]+)", line)
        if mt and star and blk:
            out[star][blk][int(mt.group(1))] = sum(float(mt.group(i)) for i in (3, 4, 5)) / 3
    return out


RING = {m: rings(m) for m in R9C + ALL}


def r9c_ring(s, r):
    return sum(RING[m][s]["model"][r] for m in R9C) / 2


def clipped(models):
    """The 14 listed stars under 15 px: the model (or the seeds' mean) within R9c's seed-mean ring plus 10 sigma in every
    ring to 40 px. Returns the failing (star, ring, value, R9c) list."""
    bad = []
    for s in SMALL:
        for r in CLIP_RINGS:
            v = sum(RING[m][s]["model"][r] for m in models) / len(models)
            if v > r9c_ring(s, r) + 10:
                bad.append((s, r, v, r9c_ring(s, r)))
    return bad


def m45_share(m, s):
    judge = sum(RING[R9C[0]][s]["sxt"][r] for r in NEB_RINGS)
    return sum(RING[m][s]["model"][r] for r in NEB_RINGS) / judge


# ------------------------------------------------------------------------------------------------------------- the rows
def mean(xs):
    return sum(xs) / len(xs)


R9C_PLANT = {k: mean([plant(m, k).value for m in R9C]) for k in ("scorecard", "psf", "donor")}
R9C_Q = {(v, w): question(R9C[0], v, w, rnd_of="r13") for v in (1, 2) for w in ("colour", "mono")}
R9C_Q11 = {(v, w): question(R9C[0], v, w, rnd_of="r11") for v in (1, 2) for w in ("colour", "mono")}
R9C_Q10 = {(v, w): question(R9C[0], v, w, rnd_of="r10") for v in (1, 2) for w in ("colour", "mono")}

# (guard, bar text, comparator, bar, source text, reader(m) -> Src, R10 posted mean, tolerance of the posted figure)
ROWS = [
    ("Planted, scorecard Lagoon (bright left %, as trained)", f"<= R9c mean + 2 = {R9C_PLANT['scorecard'] + 2:.2f}", "<=",
     R9C_PLANT["scorecard"] + 2, "r1x-plant.sh.log: `HH:MM:SS planted <m> bright n 205 left X %`",
     lambda m: plant(m, "scorecard"), 47.05, 0.005),
    ("Planted, psf stamps (bright left %)", f"<= R9c mean + 2 = {R9C_PLANT['psf'] + 2:.2f}", "<=", R9C_PLANT["psf"] + 2,
     "r1x-plant-stamps.sh.log: `psf planted <m> bright n 180 left X %`", lambda m: plant(m, "psf"), 41.95, 0.005),
    ("Planted, donor stamps (bright left %)", f"<= R9c mean + 2 = {R9C_PLANT['donor'] + 2:.2f}", "<=", R9C_PLANT["donor"] + 2,
     "r1x-plant-stamps.sh.log: `donor planted <m> bright n 182 left X %`", lambda m: plant(m, "donor"), 38.5, 0.005),
    ("Tarantula crowded flat (chain)", ">= 94.0", ">=", 94.0,
     "step-<m>.log chain row `w-<m>-pcs+floor5 | ... Tar crowded X`", lambda m: scorecard_row(m, True)["tar_crowded"], 94.35, 0.005),
    ("Gaia BP 17-19, level set aside (chain)", ">= 94.3", ">=", 94.3,
     "explore/<m>/gaia-compact.txt (echoed under `--- level set aside:`): `<m> chain 17-19 ... a / X`", level_aside, 94.6, 0.005),
    ("Sagittarius crowded flat (chain)", ">= 96.3", ">=", 96.3,
     "step-<m>.log chain row `Sag crowded X`", lambda m: scorecard_row(m, True)["sag_crowded"], 98.3, 0.005),
    ("Andromeda dark flat (chain)", ">= 95", ">=", 95.0,
     "step-<m>.log chain row `And dark flat X`", lambda m: scorecard_row(m, True)["and_dark_flat"], 98.4, 0.005),
    ("Andromeda dug (chain), %", "<= 3", "<=", 3.0,
     "step-<m>.log chain row `And dark flat .. dug X`", lambda m: scorecard_row(m, True)["and_dug"], 0.95, 0.005),
    ("Tarantula dark flat (chain)", ">= 91", ">=", 91.0,
     "step-<m>.log chain row `Tar dark flat X`", lambda m: scorecard_row(m, True)["tar_dark_flat"], 96.95, 0.005),
    ("Glow green median, Andromeda (chain)", "within 450 (|x| <= 450)", "abs<=", 450.0,
     "step-<m>.log chain row `And glow G X/p90` (glow_ring.py's G median)", lambda m: scorecard_row(m, True)["and_glow_g"], -20, 0.5),
    ("Glow green median, Tarantula (chain)", "within 500 (|x| <= 500)", "abs<=", 500.0,
     "step-<m>.log chain row `Tar glow G X/p90`", lambda m: scorecard_row(m, True)["tar_glow_g"], 185, 0.51),
    ("Purity, Tarantula (chain), %", "<= 3.1", "<=", 3.1,
     "step-<m>.log chain row `purity X`", lambda m: scorecard_row(m, True)["purity"], 1.05, 0.005),
    ("Field light, Tarantula densest tenth (chain), %", "<= 98", "<=", 98.0,
     "step-<m>.log 2nd `field light taken ... densest tenth of cells X %` (= tarantula block of w-<m>-pcs+floor5/score.log)",
     lambda m: field_light(m)[0], 82.5, 0.005),
    ("Field light, Tarantula whole frame (chain), %", "<= 106", "<=", 106.0,
     "same line, `whole frame X %`", lambda m: field_light(m)[1], 87, 0.5),
    ("Light added over the input (as trained), %, worst master", "<= 1.0", "<=", 1.0,
     "step-<m>.log `short: <master> neb added X%` under `--- as trained:` (max of the three)",
     lambda m: max((d["added"] for d in short_lines(m, False).values()), key=lambda s: s.value), 0.0, 0.05),
    ("Lagoon's broad light (as trained)", "<= 2.67", "<=", 2.67,
     "step-<m>.log `short: sag neb ... broad X` under `--- as trained:`", lambda m: short_lines(m, False)["sag"]["broad"], 0.95, 0.005),
    ("Faint stars left, Lagoon core (as trained), %", "<= 37", "<=", 37.0,
     "step-<m>.log under `=== REAL the Lagoon core`: `<m> as trained leaves ... faint 3-10 X % of 142`",
     lambda m: faint_left(m, "the Lagoon core"), 5.5, 0.005),
    ("Faint stars left, 30 Doradus (as trained), %", "<= 27", "<=", 27.0,
     "step-<m>.log under `=== REAL 30 Doradus`: `faint 3-10 X % of 321`", lambda m: faint_left(m, "30 Doradus"), 16.5, 0.005),
    ("Dark plants left (as trained), %", "<= 12.0", "<=", 12.0,
     "r1x-plant.sh.log: `planted <m> ... | dark n 205 left X %`", lambda m: plant(m, "dark"), 4.4, 0.005),
    ("Brightest tenth of the Tarantula's peaks standing (as trained), of 77", ">= 11", ">=", 11,
     "explore/<m>/nebula-trained.txt `neb tarantula: ... of 768 compact peaks ... of the brightest tenth X %`; count = X % of 77",
     lambda m: peaks_top(m)[0], None, None),
    ("Question, L-Quad Lagoon 07-06, colour, 1 view", f"<= R9c s0 + 2.4 = {R9C_Q[(1, 'colour')].value + 2.4:.1f}", "<=",
     R9C_Q[(1, "colour")].value + 2.4, "question/r1x_question.log, lagoon-lq-2026-07-06 section: `planted <m> colour bright n 270 left X %`",
     lambda m: question(m, 1, "colour"), 19.8, 0.005),
    ("Question, channels' mean (mono), 1 view", f"<= R9c s0 + 2.4 = {R9C_Q[(1, 'mono')].value + 2.4:.1f}", "<=",
     R9C_Q[(1, "mono")].value + 2.4, "same section: `planted <m> mono bright n 270 left X %`", lambda m: question(m, 1, "mono"), 26.1, 0.005),
    ("Question, colour, 2 views", f"<= R9c s0 + 2.4 = {R9C_Q[(2, 'colour')].value + 2.4:.1f}", "<=",
     R9C_Q[(2, "colour")].value + 2.4, "question-v2/r1x_question_v2.log, same section and pattern", lambda m: question(m, 2, "colour"), 18.4, 0.051),
    ("Question, channels' mean (mono), 2 views", f"<= R9c s0 + 2.4 = {R9C_Q[(2, 'mono')].value + 2.4:.1f}", "<=",
     R9C_Q[(2, "mono")].value + 2.4, "question-v2/r1x_question_v2.log, same section, `mono`", lambda m: question(m, 2, "mono"), 23.9, 0.005),
    ("P3: comet frame's Orion core box taken, as trained", "<= 0.25", "<=", 0.25,
     "split-heldout.log `C/2025 R3 at (1362,2679): ... R1x s0 trained X`", lambda m: comet_box(m, False), None, None),
    ("P3: comet frame's Orion core box taken, through the chain", "<= 0.22", "<=", 0.22,
     "split-heldout.log same line, `R1x s0 chain X`", lambda m: comet_box(m, True), None, None),
]
R10_POSTED_SEEDS = {  # R10's posted per-seed figures where the read gave them (for the repro check of rows without a mean)
    "Brightest tenth of the Tarantula's peaks standing (as trained), of 77": (9, 4),
    "P3: comet frame's Orion core box taken, as trained": (0.110, 0.124),
    "P3: comet frame's Orion core box taken, through the chain": (0.105, 0.116),
}


def passes(cmp, v, bar):
    return {"<=": v <= bar + 1e-9, ">=": v >= bar - 1e-9, "abs<=": abs(v) <= bar + 1e-9}[cmp]


def fmt(v):
    if isinstance(v, int):
        return str(v)
    a = abs(v)
    return f"{v:.3f}" if a < 1 and v != 0 and round(v, 3) != round(v, 1) else (f"{v:.2f}".rstrip("0").rstrip(".") if v != int(v) else f"{v:.1f}")


def verdict(ok):
    return "held" if ok else "**FAILED**"


md, appendix = [], []
md.append("# R13's guard table (#2695), read by R11's reader the way R10's (#2674) was read\n")
md.append("Generated by `" + machine_path("experiments") + "/r13/guards/read_guards.py` from the existing scoring outputs; nothing was re-scored. "
          "Each row: the R10 column re-reads R10's own files and is checked against R10's posted figure (`repro`). "
          "Verdicts: on the mean of the arm's two seeds, and on each seed alone (the registration: \"on the average of the seeds "
          "and on the shipped seed alone\").\n")
md.append(f"R9c reference values read from their files: planted scorecard / psf / donor mean "
          f"{R9C_PLANT['scorecard']:.2f} / {R9C_PLANT['psf']:.2f} / {R9C_PLANT['donor']:.2f} ({machine_path('experiments')}/h4/r4j-plant*.sh-r9c_w3f5_s*.log); "
          f"question R9c s0 1 view {R9C_Q[(1, 'colour')].value} / {R9C_Q[(1, 'mono')].value}, 2 views "
          f"{R9C_Q[(2, 'colour')].value} / {R9C_Q[(2, 'mono')].value} in R13's logs (R11's logs: "
          f"{R9C_Q11[(1, 'colour')].value} / {R9C_Q11[(1, 'mono')].value}, {R9C_Q11[(2, 'colour')].value} / {R9C_Q11[(2, 'mono')].value}; R10's logs: "
          f"{R9C_Q10[(1, 'colour')].value} / {R9C_Q10[(1, 'mono')].value}, {R9C_Q10[(2, 'colour')].value} / {R9C_Q10[(2, 'mono')].value}); "
          f"Tarantula's brightest tenth R9c s0 / s1 {peaks_top(R9C[0])[0].value} / {peaks_top(R9C[1])[0].value} of {peaks_top(R9C[0])[1]}.\n")
md.append("Reading notes. (1) \"Within 2 points of R9c's average\" (planted) and \"within 2.4 points of R9c seed 0\" (question) "
          "are read one-sided, at most R9c plus the margin, as R10's read did (R10's psf 41.95 against R9c's 50.3 was read held). "
          "(2) \"Glow green median within 450 / 500\" is read as |median| at most 450 (Andromeda) and 500 (Tarantula). (3) The Tarantula's brightest-tenth count is the printed share times 77 (768 peaks, the "
          "top tenth by nebula_rows.py's 90th percentile is 77 of them; 11.7 % = 9, 5.2 % = 4, 13.0 % = 10, 10.4 % = 8, 22.1 % = 17). "
          "(4) R10's posted read was on the seed mean only; the R10 per-seed figures are shown for reference, its verdict column is "
          "the mean's.\n")
md.append("| guard | bar | source (file: line pattern) | R10 s0 / s1 / mean (repro) | R12 s0 / s1 / mean | R13 s0 / s1 / mean | "
          "R12: mean; s0; s1 | R13: mean; s0; s1 |")
md.append("|---|---|---|---|---|---|---|---|")
summary = {a: [] for a in READ}
for name, bartext, cmp, bar, src, read, posted, tol in ROWS:
    cells, verdicts = {}, {}
    for arm, ms in ARMS.items():
        vals = [read(m) for m in ms]
        mv = mean([v.value for v in vals])
        cells[arm] = (vals, mv)
        verdicts[arm] = (passes(cmp, mv, bar), passes(cmp, vals[0].value, bar), passes(cmp, vals[1].value, bar))
        appendix.append(f"- {name} / {arm}: " + ", ".join(f"{m} {fmt(v.value)} at {v.path}:{v.line}" for m, v in zip(ms, vals)))
    r10v, r10m = cells["R10"]
    if posted is not None:
        rep = abs(r10m - posted) <= tol
        reptext = f"posted {fmt(posted)}: {'reproduced' if rep else 'NOT REPRODUCED'}"
    else:
        ps = R10_POSTED_SEEDS[name]
        rep = all(abs(v.value - p) < 1e-6 for v, p in zip(r10v, ps))
        reptext = f"posted {fmt(ps[0])} / {fmt(ps[1])}: {'reproduced' if rep else 'NOT REPRODUCED'}"
    r10cell = f"{fmt(r10v[0].value)} / {fmt(r10v[1].value)} / {fmt(round(r10m, 3))} ({reptext}; R10 {'held' if verdicts['R10'][0] else 'failed'} on the mean)"
    arms = []
    for arm in READ:
        v, mv = cells[arm]
        arms.append(f"{fmt(v[0].value)} / {fmt(v[1].value)} / {fmt(round(mv, 3))}")
    vtext = []
    for arm in READ:
        a, s0, s1 = verdicts[arm]
        vtext.append(f"{verdict(a)}; {verdict(s0)}; {verdict(s1)}")
        if not (a and s0 and s1):
            summary[arm].append((name, a, s0, s1))
    md.append(f"| {name} | {bartext} | {src} | {r10cell} | {arms[0]} | {arms[1]} | {vtext[0]} | {vtext[1]} |")

# The clipped-star guard (14 listed stars under 15 px within R9c's rings plus 10 sigma, rings 0-8, 8-22, 22-40).
def clip_text(bad):
    return "none" if not bad else "; ".join(f"{s} {r}-px ring {v:.0f} vs R9c {b:.0f}+10" for s, r, v, b in bad)


def clip_stars(bad):
    return sorted({s for s, *_ in bad})


r10_bad = clipped(ARMS["R10"])
ant = {s: RING["r10_s0"][s]["model"][0] / RING[R9C[0]][s]["master"][0] for s in ("antares-2023-05-15", "antares-2024-05-28")}
r10_rep = clip_stars(r10_bad) == ["antares-2023-05-15", "antares-2024-05-28", "lambda-cen-2026-02-20"] and \
    round(100 * ant["antares-2023-05-15"]) == 59 and round(100 * ant["antares-2024-05-28"]) == 68
cl = {}
for arm in READ:
    ms = ARMS[arm]
    cl[arm] = (clipped(ms), clipped([ms[0]]), clipped([ms[1]]))
    a, s0, s1 = (not cl[arm][0], not cl[arm][1], not cl[arm][2])
    if not (a and s0 and s1):
        summary[arm].append(("The 14 stars under 15 px within R9c's rings + 10 sigma", a, s0, s1))
md.append(f"| The 14 listed stars under 15 px within R9c's rings plus 10 sigma (as trained, rings 0-8 / 8-22 / 22-40 px) | "
          f"every ring <= R9c seed mean + 10 sigma | explore/<m>/bright-stars.txt, `<m> as trained: ring medians` blocks (channels' mean), "
          f"read as r10_bright_read.py / r11_bright_read.py | failing stars on the mean: {', '.join(clip_stars(r10_bad))}; r10_s0 leaves "
          f"{100 * ant['antares-2023-05-15']:.0f} % / {100 * ant['antares-2024-05-28']:.0f} % of Antares 2023 / 2024's 0-8 px ring "
          f"(posted Antares 2023 and 2024, lambda Cen; 59 % and 68 %: {'reproduced' if r10_rep else 'NOT REPRODUCED'}) | "
          + " | ".join(f"mean fails on {len(clip_stars(cl[a][0]))} of 14 ({', '.join(clip_stars(cl[a][0])) or 'none'}); "
                       f"s0 on {len(clip_stars(cl[a][1]))} ({', '.join(clip_stars(cl[a][1])) or 'none'}); "
                       f"s1 on {len(clip_stars(cl[a][2]))} ({', '.join(clip_stars(cl[a][2])) or 'none'})" for a in READ) + " | "
          + " | ".join(f"{verdict(not cl[a][0])}; {verdict(not cl[a][1])}; {verdict(not cl[a][2])}" for a in READ) + " |")
for arm in ARMS:
    ms = ARMS[arm]
    for k, models in (("mean", ms), (ms[0], [ms[0]]), (ms[1], [ms[1]])):
        appendix.append(f"- clipped stars / {arm} {k}: {clip_text(clipped(models))}")

# M45's reflection nebula (new in R11): light left 40-170 px from Merope, Maia, Electra >= 0.8 of the judge's on each.
m45 = {m: [m45_share(m, s) for s in M45] for m in ALL + R9C}
r10_m45_posted = {"r10_s0": (0.00, 0.03, 0.01), "r10_s1": (-0.01, 0.13, -0.05)}
m45_rep = all(all(f"{a:.2f}" == f"{b:.2f}" for a, b in zip(m45[m], r10_m45_posted[m])) for m in r10_m45_posted)


def m45cell(ms):
    mean3 = [mean([m45[m][i] for m in ms]) for i in range(3)]
    return mean3, " / ".join(",".join(f"{x:.2f}" for x in row) for row in (m45[ms[0]], m45[ms[1]], mean3))


m45v = {}
cellsm45 = {}
for arm in ARMS:
    ms = ARMS[arm]
    mean3, cellsm45[arm] = m45cell(ms)
    m45v[arm] = (min(mean3) >= 0.8, min(m45[ms[0]]) >= 0.8, min(m45[ms[1]]) >= 0.8)
    if arm in READ and not all(m45v[arm]):
        summary[arm].append(("M45's reflection nebula", *m45v[arm]))
md.append(f"| M45's reflection nebula (a guard since R11): light left 40-170 px from Merope, Maia, Electra (2022-01-05), share of the judge's "
          f"| >= 0.8 on each of the three | explore/<m>/bright-stars.txt rings 40-60 ... 140-170 (channels' mean) over the `sxt` block of "
          f"explore/r9c_w3f5_s0's, as r11_m45.py (score/m45.txt) | {cellsm45['R10']} (posted 0.00,0.03,0.01 / -0.01,0.13,-0.05: "
          f"{'reproduced' if m45_rep else 'NOT REPRODUCED'}; not a guard in R10) | "
          + " | ".join(cellsm45[a] for a in READ) + " | "
          + " | ".join(f"{verdict(m45v[a][0])}; {verdict(m45v[a][1])}; {verdict(m45v[a][2])}" for a in READ) + " |")
md.append(f"| (R9c for reference, not a bar) | | | | R9c s0 / s1: {','.join(f'{x:.2f}' for x in m45[R9C[0]])} / "
          f"{','.join(f'{x:.2f}' for x in m45[R9C[1]])} | | | |")

# #2309: the contract states the quantile; the channels' black points on the comet frame.
ctext = {}
cok = {}
for arm, ms in ARMS.items():
    parts, oks = [], []
    for m in ms:
        d, p = contract(m)
        q, sig, wc = d.get("stretchBlackPointQuantile"), d.get("stretchBlackPointSigma"), d.get("stretchWellCovered")
        oks.append(q == 1e-5 and sig is None)
        parts.append(f"{m}: quantile {q}, sigma {sig}, well-covered {wc}")
        appendix.append(f"- contract / {m}: {p}: stretchBlackPointQuantile {q}, stretchBlackPointSigma {sig}, stretchWellCovered {wc}")
    ctext[arm], cok[arm] = "; ".join(parts), oks
md.append(f"| #2309: the contract states the quantile | stretchBlackPointQuantile 1e-5, no depth | "
          f"{machine_path('scratch')}/f2-logs-master/score-<m>/<m>.contract.json (the step log's `contract ...` line checks it too) | "
          f"{ctext['R10']} (R10 was a 40-sigma depth: not this rule) | "
          + " | ".join(ctext[a] for a in READ) + " | "
          + " | ".join(f"{verdict(all(cok[a]))}; {verdict(cok[a][0])}; {verdict(cok[a][1])}" for a in READ) + " |")
for a in READ:
    if not all(cok[a]):
        summary[a].append(("#2309 contract quantile", all(cok[a]), cok[a][0], cok[a][1]))
md.append("| #2309: no channel's black point on the comet frame more than 10 % further under its median (sky sigma) than another's | "
          "max/min of the three <= 1.10 | NOT in any scoring output (no step, held-out, fault or reader log prints it). The only "
          "figures are R11's registration's (#2684, and docs/plans/star-remover-training.md \"R11\"): 25.0 / 24.6 / 24.8 sky sigma, "
          "measured on the input before training. The black point is computed from the input and the contract alone, so it is the "
          "same for every model with the same contract | n/a | 25.0 / 24.6 / 24.8 (ratio 1.016), from the registration, not re-measured | same | "
          "held by construction (registration's figure, not re-read) | same |")

out = "\n".join(md)
out += "\n\n## Where each number was read (file:line per model)\n\n" + "\n".join(appendix) + "\n"
with open(os.path.join(HERE, "guards.md"), "w", encoding="utf-8", newline="\n") as f:
    f.write(out)
print(out)
print("\n== failing guards per arm (name, mean ok, s0 ok, s1 ok)")
for arm, rows in summary.items():
    print(arm)
    for r in rows:
        print("  ", r)
