"""The export's stretch as the glow row defined it, kept for nebula_faint_stars.py only.

The glow measure itself (the excess round bright clipped stars, its median, p90 and share over the threshold, and
--derive-threshold) moved into our own code on 2026-12-09 (#2693): `tianwen dataset starless-check glow <master> <plate>
--threshold tR,tG,tB` (or `--derive-threshold`) prints the lines this script printed, from `GlowRing` in TianWen.Lib, whose
tests carry this script's (test_glow_ring.py). The frozen scorer's copy of the whole script is
retrain/frozen/r3g-src/glow_ring.py.

What is left is the stretch, which nebula_faint_stars.py imports: unit = master / peak, per channel the minimum and the median
of the shifted channel over COVERED pixels (finite, and not a zero or NaN canvas ring reachable from the border; an interior
zero counts, as `Image.AbsentPixels` has it), then PixInsight's MTF at the balance that takes that median to 0.25. It goes when
that measure is ported (#2693).
"""
import numpy as np

TARGET_MEDIAN = 0.25


def covered_mask(plane):
    """Pixels the stretch measures: finite and not a zero/NaN canvas ring reachable from the border
    (an interior zero is a pixel; C# `Image.AbsentPixels`)."""
    from scipy.ndimage import label
    absent = ~np.isfinite(plane) | (plane == 0)
    lab, _ = label(absent)
    edge = np.unique(np.concatenate([lab[0], lab[-1], lab[:, 0], lab[:, -1]]))
    return ~np.isin(lab, edge[edge > 0])


def mtf(beta, x):
    xc = np.clip(x, 0.0, 1.0)
    return (beta - 1.0) * xc / ((2.0 * beta - 1.0) * xc - beta)


def midtones_balance_for(median, target=TARGET_MEDIAN):
    return median * (target - 1.0) / (target * (2.0 * median - 1.0) - median)


def stretch_params(master):
    """(divisor, mins[C], betas[C], covered[C]) from the master: the C# rule, on covered pixels."""
    divisor = float(max(np.nanmax(np.where(np.isfinite(master), master, -np.inf)), np.finfo(np.float64).tiny))
    mins, betas, covered = [], [], []
    for plane in master:
        cov = covered_mask(plane)
        unit = plane / divisor
        mn = float(unit[cov].min()) if cov.any() else 0.0
        med = float(np.median(unit[cov] - mn)) if cov.any() else 0.0
        mins.append(mn)
        betas.append(midtones_balance_for(med) if med > 0 else 0.5)
        covered.append(cov)
    return divisor, np.array(mins), np.array(betas), covered


def stretch(img, divisor, mins, betas):
    out = np.empty_like(img)
    for c in range(img.shape[0]):
        out[c] = mtf(betas[c], np.clip(img[c] / divisor - mins[c], 0.0, None))
    return out
