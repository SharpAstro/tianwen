"""The review of R5a: of the stars the TEACHER takes on a whole master, which does each other remover leave, by how
bright the nebula under the star is? One instrument for the scoring masters and the training masters, so the Lagoon can
be set beside them (the planted row and the 84 real stars are read on the Lagoon alone).

    python -I star_take_run.py        (the driver: the three scoring masters and the judge check's six)

A star the teacher takes: a local maximum (5 px) of the 3 px mean of (master less teacher's plate), luminance, off the
frame's 32 px border and off absent pixels, whose COMPACT height is 5 sky sigmas or more: the 3 px mean at the peak less
the median of the same difference in a ring of 4 to 8 px about it. The ring takes out whatever broad light a plate takes
under the star, which on bright nebula would otherwise count as taking the star (the first form of this script did that,
and its table is withdrawn). Another plate LEAVES the star when its own compact height there, measured the same way, is
under half the teacher's. Counted by the nebula's level under the star (neb_curve.py's map: sky sigmas over the sky,
8 px blocks) and by the star's compact height in sky sigmas. Reads only."""
import os, sys
import numpy as np
from scipy.ndimage import uniform_filter, maximum_filter

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.environ["TIANWEN_REPO"], "training", "denoise") if os.environ.get("TIANWEN_REPO") else os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "..", "denoise"))
from machine_paths import machine_path
sys.path.insert(0, HERE); sys.path.insert(0, machine_path("experiments") + "/explore/reg")
import nebula_rows as NR
import core_cover as CC

LEVELS = [(-1e9, 20, "under 20"), (20, 50, "20 to 50"), (50, 100, "50 to 100"), (100, 200, "100 to 200"), (200, 1e9, "200 and over")]
HEIGHTS = [(5, 20, "5 to 20"), (20, 150, "20 to 150"), (150, 1e9, "150 and over")]
R = 8
_yy, _xx = np.mgrid[-R:R + 1, -R:R + 1]
_rr = np.hypot(_yy, _xx)
RING = (_rr >= 4) & (_rr <= 8)
RDY, RDX = _yy[RING], _xx[RING]


def compact(diff, mean3, yy, xx):
    """The 3 px mean at each peak less the median of the difference in the ring about it."""
    out = np.empty(len(yy), np.float32)
    for a in range(0, len(yy), 20000):
        ys = yy[a:a + 20000, None] + RDY[None]; xs = xx[a:a + 20000, None] + RDX[None]
        out[a:a + 20000] = mean3[yy[a:a + 20000], xx[a:a + 20000]] - np.median(diff[ys, xs], axis=1)
    return out


def one(tag, master, teacher, others, say):
    inp = NR.luminance(master)
    live = np.isfinite(inp) & (inp != 0.0)
    level, valid = CC.level_map(inp)
    inp = np.nan_to_num(inp)
    rows_ = inp[::4]; both = live[::4][:, 1:] & live[::4][:, :-1]
    sig = 1.4826 * float(np.median(np.abs(np.diff(rows_, axis=1))[both])) / np.sqrt(2)
    dT = inp - np.nan_to_num(NR.luminance(teacher))
    T3 = uniform_filter(dT, 3)
    pk = (T3 == maximum_filter(T3, 5)) & (T3 >= 3 * sig) & valid
    yy, xx = np.nonzero(pk)
    hT = compact(dT, T3, yy, xx)
    keep = hT >= 5 * sig
    yy, xx, hT = yy[keep], xx[keep], hT[keep]
    h = hT / sig
    lv = level[yy, xx]
    say(f"\n== {tag}: {len(yy)} stars the teacher takes (compact height 5 sky sigma or more; sky sigma {sig:.4g}); the share each plate leaves, % (count)")
    shares = {}
    for label, plate in others:
        p = np.nan_to_num(NR.luminance(plate))
        if p.shape != inp.shape:
            say(f"   {label}: shape {p.shape} against {inp.shape}, skipped"); continue
        dX = inp - p
        shares[label] = compact(dX, uniform_filter(dX, 3), yy, xx) / hT
    for h0, h1, hn in HEIGHTS:
        say(f"   stars of {hn} sky sigma, by the nebula under them:" + "".join(n.rjust(16) for _, _, n in LEVELS))
        for label, s in shares.items():
            row = f"     {label:22s}"
            for l0, l1, _ in LEVELS:
                m = (h >= h0) & (h < h1) & (lv >= l0) & (lv < l1)
                c = int(m.sum())
                row += (f"{100 * float((s[m] < 0.5).mean()):6.1f} ({c})".rjust(16) if c >= 20 else f"- ({c})".rjust(16))
            say(row)
