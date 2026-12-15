"""The operator on a REAL seeing split: E2.10b's Statue pair, read the way the gate reads.

Every E3 number so far is on the synthetic cache (a master blurred by a drawn kernel). The plan named
E2.10a/b's real-blur pair as the check on the estimator's kernel before a seed is spent, and the C#
oracle took it in linear (`SeeingSplitPairProbe`: est-c rec/A 1.007 / 1.085 / 1.139 per channel at
B/A 1.06 / 1.21 / 1.33). This runs the torch operator, with and without a trained prior, on the
soft master's crop and reads it against the sharp master with the gate's own statistic (stretched
luminance, `n2n_deconv_gate.star_fwhm` on the truth's 12 MAD stars, stars kept, ring excess over
the input's null), so the real-frame reading is in the same units as every seed's row.

The soft master's own full-frame stretch parameters (unit divisor, per-channel minimum and balance)
are used for both masters, which is the exporter's rule for a pair and what inference does to a
frame it is handed. The kernel per channel is the pair probe's estimate (the difference width by
Moffat composition on each crop's own stars), at the synthetic convention's beta of 4; the operator
takes one kernel per tile, so each channel is deconvolved in its own pass and its plane kept.
Alignment is through the CANVASX0/CANVASY0 cards, both masters being on the same reference frame.

    python n2n_operator_real.py --cache <scratch>/n2n-p2-blur-clamped --checkpoint e31_s0.pt
"""
import argparse
import os
import time

import numpy as np
import torch
from astropy.io import fits

import n2n_deconv_gate as DG
import n2n_metrics as M
import n2n_operator as OP
import n2n_smoke as S


def read_master(path):
    with fits.open(path, memmap=False) as h:
        hdu = next(x for x in h if x.data is not None)
        data = np.asarray(hdu.data, dtype=np.float32)
        # A master stacked alone carries no canvas origin; it is its own frame, at 0, 0.
        return data, int(hdu.header.get("CANVASX0", 0)), int(hdu.header.get("CANVASY0", 0))


def synthetic_soft(sharp, fwhms, beta):
    """The sharp master blurred by the stated Moffat kernels (the graph's own `channel_kernels`), at its native scale.
    The convolution is normalised over the COVERED pixels, so the canvas ring stays NaN and its edge is not darkened."""
    import n2n_operator_export as EX
    from scipy.signal import fftconvolve
    kernels = EX.channel_kernels(fwhms, beta)
    out = np.empty_like(sharp)
    for c in range(sharp.shape[0]):
        plane = sharp[c].astype(np.float64)
        finite = np.isfinite(plane)
        num = fftconvolve(np.where(finite, plane, 0.0), kernels[c].astype(np.float64), mode="same")
        den = fftconvolve(finite.astype(np.float64), kernels[c].astype(np.float64), mode="same")
        blurred = num / np.maximum(den, 1e-12)
        blurred[~finite] = np.nan
        out[c] = blurred.astype(np.float32)
    return out


def stretch(unit_crop, mins, betas):
    out = np.empty_like(unit_crop)
    for c in range(unit_crop.shape[0]):
        shifted = np.clip(unit_crop[c] - mins[c], 0.0, None).astype(np.float64)
        out[c] = OP.mtf(betas[c], shifted).astype(np.float32)
    return out


def gate_read(truth_lum, input_lum, output_lum, masks=None):
    import n2n_star_shape as SH
    med = float(np.median(truth_lum))
    _, mad = M.bg_stats(truth_lum)
    ys, xs = DG.detect(truth_lum, med, mad)
    truth_w = DG.star_fwhm(truth_lum, ys, xs, med)
    n_truth = len(ys)
    ring_null = DG.ring_excess(input_lum, ys, xs, truth_w, med, mad)
    # E7.4: the same ring statistic with NOTHING from the truth: the input's own detections, width,
    # median and MAD, so it is what a frame can measure about its own output at inference. Reported
    # beside the truth-referred column so the two can be read against each other.
    med_in = float(np.median(input_lum))
    _, mad_in = M.bg_stats(input_lum)
    ys_in, xs_in = DG.detect(input_lum, med_in, mad_in)
    w_in = DG.star_fwhm(input_lum, ys_in, xs_in, med_in)
    ring_null_self = DG.ring_excess(input_lum, ys_in, xs_in, w_in, med_in, mad_in)
    # The library's masks (tianwen image sources --maps on the SHARP master): the detail statistic
    # read on the structure pixels alone, stars and their margin out, so a nebula's own band can be
    # told from the star-free sky's. None when no sidecars were given; the column then reads nan.
    struct_keep = (masks[1] & ~masks[0]) if masks is not None else None

    def row(lum):
        w = DG.star_fwhm(lum, ys, xs, med)
        oy, _ = DG.detect(lum, med, mad)
        e = DG.ring_excess(lum, ys, xs, truth_w, med, mad)
        # The skirt ratio (n2n_star_shape): the profile at 1 to 1.5 truth-FWHM against the truth's.
        # On the synthetic cache every prior reads about 1.0 here, since the cache's truth IS the
        # pool's own star profile; against a real sharp half it is where the block shows.
        sk = SH.skirt_ratio(lum, truth_lum, ys, xs, truth_w, float(np.median(lum)), med)
        # Non-stellar detail: band-passed RMS over the truth's away from every star, and the band
        # residual to the truth (in stretched units), so "more visible" can be told from "more energy".
        dr, dres = SH.detail_ratio(lum, truth_lum, ys, xs, truth_w)
        ds, dsres = (SH.detail_ratio(lum, truth_lum, ys, xs, truth_w, keep=struct_keep)
                     if struct_keep is not None else (float("nan"), float("nan")))
        ring_self = DG.ring_excess(lum, ys_in, xs_in, w_in, med_in, mad_in) - ring_null_self
        return w / truth_w, len(oy) / n_truth, e - ring_null, sk, dr, dres, ds, dsres, ring_self

    # E7.5: the field as the INPUT describes itself, the only coordinates a per-window rule can key a
    # ring target on at inference. `ring_null` is the input's own absolute ring statistic before any
    # subtraction, which is the candidate normaliser the offset is read against.
    self_stats = dict(n=len(ys_in), width=w_in, median=med_in, mad=mad_in, ring_null=ring_null_self)
    return (truth_w, n_truth, row(input_lum), row(output_lum) if output_lum is not None else None,
            row, self_stats)


import sys
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))
from machine_paths import machine_path
def main():
    p = argparse.ArgumentParser()
    p.add_argument("--cache", default="", help="the training cache holding --checkpoint; empty reads no checkpoint arm")
    p.add_argument("--checkpoint", default="e31_s0.pt")
    p.add_argument("--sharp", default=machine_path("experiments") + "/e210b-statue/sharp/master_StatueofLibertyNebula_light_60s_-5C_g120.fits")
    p.add_argument("--soft", default=machine_path("experiments") + "/e210b-statue/soft/master_StatueofLibertyNebula_light_60s_-5C_g120.fits")
    p.add_argument("--crop", default="0,1024,1024", help="x,y,size in SHARP-master pixels (the pair probe's channel-1 crop)")
    p.add_argument("--kernels", default="0.77,0.91,0.98", help="per-channel kernel FWHM px (the pair probe's est-c)")
    p.add_argument("--beta", type=float, default=4.0)
    p.add_argument("--rl-k", type=int, default=20)
    p.add_argument("--device", default="cpu", help="cpu by default: the GPU belongs to the training run")
    p.add_argument("--zoom", type=float, default=1.0,
                   help="resample both crops by this factor (bicubic) and scale the kernels with it, so the same "
                        "field is read with its stars at a different pixel width: the test of whether a prior "
                        "trained on 2.1 to 2.6 px truths treats a 1.8 px truth as noise")
    p.add_argument("--noise-sigma", type=float, default=0.0,
                   help="Gaussian noise added to the INPUT after the stretch, in stretched units, seeded. With "
                        "--zoom it puts back the per-pixel noise the resampling smoothed away, so the star width "
                        "and the noise can be moved one at a time (E3.2's second coordinate)")
    p.add_argument("--source-maps", default=None,
                   help="directory holding the SHARP master's <stem>.starmask.fits and .structmask.fits from "
                        "'tianwen image sources --maps'; adds the detail read on the structure pixels alone")
    p.add_argument("--roundtrip", action="store_true",
                   help="with --zoom: bring each arm's output back to the native crop (bicubic, the exact inverse "
                        "factor) and read it against the UNZOOMED truth, i.e. the runtime path of deconvolving a "
                        "frame at a scale inside the prior's width band")
    p.add_argument("--synthetic", action="store_true",
                   help="#1374: no soft master; the input is the sharp master blurred by --kernels at its native scale "
                        "(covered pixels only, the canvas ring kept NaN), so the truth is the master itself")
    p.add_argument("--min-rule", choices=("covered", "zero"), default="covered",
                   help="#1374: the stretch minimum on a master with a canvas ring. 'covered' skips NaN (the darkest "
                        "covered pixel: n2n_operator_real's rule, the published row's and every C# runner's); 'zero' "
                        "turns NaN into 0 first, n2n_operator_master's rule. A frame with no ring reads the same")
    p.add_argument("--read-rule", choices=("covered", "zero"), default=None,
                   help="#1374: READ every row in this rule's stretch, whatever --min-rule fed the operator: each output "
                        "is unstretched with the parameters it was made with and restretched with these, and the truth "
                        "and the input are stretched with these, so two --min-rule runs can be read in common units")
    p.add_argument("--onnx", default=None,
                   help="E7: an operator graph written by n2n_operator_export.py, read as one more arm through ONNX "
                        "Runtime on the CPU with the same per-channel kernels, and its output's distance from each "
                        "checkpoint arm's printed before and after the round trip")
    args = p.parse_args()
    if args.roundtrip and args.zoom == 1.0:
        raise SystemExit("--roundtrip needs --zoom")

    dev = torch.device(args.device)
    sharp, sx0, sy0 = read_master(args.sharp)
    if args.synthetic:
        soft, fx0, fy0 = synthetic_soft(sharp, [float(v) for v in args.kernels.split(",")], args.beta), sx0, sy0
        print(f"synthetic pair: the input is {os.path.basename(args.sharp)} blurred by {args.kernels} px at beta {args.beta}")
    else:
        soft, fx0, fy0 = read_master(args.soft)
    cx, cy, size = (int(v) for v in args.crop.split(","))
    dx, dy = sx0 - fx0, sy0 - fy0          # sharp pixel -> soft pixel
    sharp_crop = sharp[:, cy:cy + size, cx:cx + size]
    soft_crop = soft[:, cy + dy:cy + dy + size, cx + dx:cx + dx + size]
    if sharp_crop.shape != soft_crop.shape or sharp_crop.shape[1] != size:
        raise SystemExit(f"crop does not fit both masters: sharp {sharp_crop.shape}, soft {soft_crop.shape}")
    sharp_native, soft_native = sharp_crop, soft_crop
    zoom_eff, side = 1.0, size
    if args.zoom != 1.0:
        from scipy.ndimage import zoom as ndzoom
        # The zoomed side is a multiple of 16 (the prior's two poolings) and the factor is EXACTLY
        # side / size, so a round trip lands the output on the native crop pixel for pixel.
        side = int(round(size * args.zoom / 16)) * 16
        zoom_eff = side / size
        sharp_crop = np.stack([ndzoom(sharp_crop[c], zoom_eff, order=3) for c in range(3)]).astype(np.float32)
        soft_crop = np.stack([ndzoom(soft_crop[c], zoom_eff, order=3) for c in range(3)]).astype(np.float32)
        if sharp_crop.shape[1] != side or soft_crop.shape[1] != side:
            raise SystemExit(f"zoom landed on {sharp_crop.shape}, wanted {side}")
        print(f"zoom {args.zoom} -> {zoom_eff:.5f}: crops resampled to {side} px, kernels scaled by {zoom_eff:.5f}"
              + (", read at NATIVE scale after the round trip" if args.roundtrip else ""))

    # The soft master's own stretch, from its whole frame, applied to both crops. The minimum follows --min-rule on a
    # master with a canvas ring (#1374); session_stretch_params skips NaN, so 'zero' hands it the ring as 0.
    data_max = float(np.nanmax(soft))
    divisor = data_max if data_max > 1.0 else 1.0
    mins, betas = OP.session_stretch_params(soft if args.min_rule == "covered" else np.nan_to_num(soft, nan=0.0), divisor)
    ring = float(np.mean(~np.isfinite(soft)))
    print(f"stretch minimum rule '{args.min_rule}' over a canvas ring of {ring:.4%} of the frame: "
          f"min ({mins[0]:.5f}, {mins[1]:.5f}, {mins[2]:.5f})")
    inv = np.float32(1.0 / divisor) if divisor != 1.0 else np.float32(1.0)
    soft_s = stretch(soft_crop * inv, mins, betas)
    sharp_s = stretch(sharp_crop * inv, mins, betas)
    if args.noise_sigma > 0.0:
        soft_s = (soft_s + np.random.default_rng(0).normal(0.0, args.noise_sigma, soft_s.shape)).astype(np.float32)
        print(f"noise sigma {args.noise_sigma:.5f} added to the input in stretched units")
    print(f"crop {size} px at sharp ({cx}, {cy}) / soft ({cx + dx}, {cy + dy}); soft stretch divisor {divisor:.4g} "
          f"beta ({betas[0]:.4f}, {betas[1]:.4f}, {betas[2]:.4f}); kernels {args.kernels} px at beta {args.beta}, K={args.rl_k}")

    kernels = [float(v) * zoom_eff for v in args.kernels.split(",")]
    labels = np.zeros((1, OP.LABEL_COUNT), dtype=np.float32)
    labels[0, OP.LABEL_MIN] = mins
    labels[0, OP.LABEL_BETA] = betas
    labels[0, OP.LABEL_PSF01] = 0.5
    x = torch.from_numpy(soft_s[None]).to(dev)

    arms = {"E3.0 (no prior)": OP.RLOperator(args.rl_k).to(dev).eval()}
    for name in (args.checkpoint, args.checkpoint.replace(".pt", "_final.pt")):
        if args.cache and os.path.exists(os.path.join(args.cache, name)):
            model, _ = S.load_plain_model(args.cache, name, dev)
            arms[f"E3.1 {name}"] = model.eval()

    outputs = {}
    for arm, model in arms.items():
        out = np.empty_like(soft_s)
        t0 = time.perf_counter()
        with torch.no_grad():
            for c, fwhm in enumerate(kernels):
                lab = labels.copy()
                lab[0, OP.LABEL_KERNEL_FWHM] = fwhm
                lab[0, OP.LABEL_KERNEL_BETA] = args.beta
                out[c] = model(DG.with_psf01(x, lab))[0, c].cpu().numpy()
        outputs[arm] = out
        print(f"  {arm}: {time.perf_counter() - t0:.0f} s")

    def onnx_distance(stage):
        # The graph against every checkpoint arm with a prior, in the stretched units the rows are read in.
        for arm, out in outputs.items():
            if arm.startswith("E3.1 ") and onnx_arm in outputs:
                d = np.abs(outputs[onnx_arm].astype(np.float64) - out.astype(np.float64))
                print(f"  {onnx_arm} against {arm} {stage}: max |diff| {d.max():.3e}, mean {d.mean():.3e}")

    onnx_arm = None
    if args.onnx:
        import n2n_operator_export as EX
        onnx_arm = f"ONNX {os.path.basename(args.onnx)}"
        t0 = time.perf_counter()
        outputs[onnx_arm] = EX.run_graph(EX.session(args.onnx), soft_s[None], EX.channel_kernels(kernels, args.beta),
                                         mins, betas)[0]
        print(f"  {onnx_arm}: {time.perf_counter() - t0:.0f} s")
        onnx_distance("as computed" + (f" at {zoom_eff:.5f}" if args.zoom != 1.0 else ""))

    if args.roundtrip:
        from scipy.ndimage import zoom as ndzoom
        back = size / side
        outputs = {arm: np.stack([ndzoom(out[c], back, order=3) for c in range(3)]).astype(np.float32)
                   for arm, out in outputs.items()}
        soft_s = stretch(soft_native * inv, mins, betas)
        sharp_s = stretch(sharp_native * inv, mins, betas)
        for arm, out in outputs.items():
            if out.shape != soft_s.shape:
                raise SystemExit(f"round trip of {arm} landed on {out.shape}, wanted {soft_s.shape}")
        if onnx_arm:
            onnx_distance("after the round trip")

    if args.read_rule and args.read_rule != args.min_rule:
        # Back to linear through the stretch each output was made in (MTF(1 - beta) is MTF's inverse), then into the
        # read rule's stretch, with the truth and the input stretched the same way.
        read_src = soft if args.read_rule == "covered" else np.nan_to_num(soft, nan=0.0)
        rmins, rbetas = OP.session_stretch_params(read_src, divisor)

        def restretched(out):
            lin = np.stack([OP.mtf(1.0 - betas[c], out[c].astype(np.float64)) + mins[c] for c in range(out.shape[0])])
            return stretch(lin.astype(np.float32), rmins, rbetas)

        outputs = {arm: restretched(out) for arm, out in outputs.items()}
        native = args.roundtrip or args.zoom == 1.0
        soft_s = stretch((soft_native if native else soft_crop) * inv, rmins, rbetas)
        sharp_s = stretch((sharp_native if native else sharp_crop) * inv, rmins, rbetas)
        print(f"read in the '{args.read_rule}' rule's stretch: min ({rmins[0]:.5f}, {rmins[1]:.5f}, {rmins[2]:.5f}) "
              f"beta ({rbetas[0]:.4f}, {rbetas[1]:.4f}, {rbetas[2]:.4f})")

    masks = None
    if args.source_maps:
        import n2n_star_shape as SH
        read_side = size if (args.roundtrip or args.zoom == 1.0) else side
        masks = SH.load_source_masks(args.sharp, args.source_maps, cx, cy, size, read_side)
        if masks is None:
            raise SystemExit(f"no star / structure mask sidecars for the sharp master in {args.source_maps}")
        star_f, struct_f = masks[0].mean(), (masks[1] & ~masks[0]).mean()
        print(f"source masks from {args.source_maps}: star {star_f:.3f} of the crop, structure (stars out) {struct_f:.3f} "
              f"({int((masks[1] & ~masks[0]).sum())} px at the read scale)")

    truth_lum = sharp_s.mean(axis=0)
    input_lum = soft_s.mean(axis=0)
    truth_w, n_truth, inp, _, row, self_stats = gate_read(truth_lum, input_lum, None, masks)
    print(f"\ntruth (sharp) {n_truth} stars at 12 MAD, width {truth_w:.3f} px on the stretched luminance; "
          f"noise MAD of the stretched luminance: truth {M.bg_stats(truth_lum)[1]:.5f}, input {M.bg_stats(input_lum)[1]:.5f}")
    read_px = soft_s.shape[-1]
    print(f"field (the INPUT's own, nothing from the truth): {self_stats['n']} detections at 12 MAD over "
          f"{read_px} px square ({self_stats['n'] * 1e5 / read_px ** 2:.1f} per 1e5 px), width "
          f"{self_stats['width']:.3f} px, median {self_stats['median']:.5f}, MAD {self_stats['mad']:.5f}, "
          f"ring null {self_stats['ring_null']:.3f} MAD")
    struct_cols = masks is not None
    head = f"{'arm':28s} {'out/truth':>9} {'stars':>6} {'ring excess':>11} {'skirt':>6} {'detail':>6} {'d.resid':>8}"
    if struct_cols:
        head += f" {'d.struct':>8} {'ds.resid':>8}"
    head += f" {'ring.self':>9}"
    print(head + "   per channel out/truth")

    def fmt(r):
        s = f"{r[0]:9.3f} {r[1]:6.2f} {r[2]:+11.2f} {r[3]:6.2f} {r[4]:6.2f} {r[5] * 1e3:8.3f}"
        if struct_cols:
            s += f" {r[6]:8.2f} {r[7] * 1e3:8.3f}"
        s += f" {r[8]:+9.2f}"
        return s

    print(f"{'input (soft)':28s} {fmt(inp)}   "
          + " ".join(f"{gate_read(sharp_s[c], soft_s[c], None)[2][0]:.3f}" for c in range(3)))
    for arm, out in outputs.items():
        r = row(out.mean(axis=0))
        per = " ".join(f"{gate_read(sharp_s[c], soft_s[c], out[c])[3][0]:.3f}" for c in range(3))
        print(f"{arm:28s} {fmt(r)}   {per}")
    print("\nread: out/truth toward 1.0 from the input's; stars near 1.0 (over 1.10 with a narrower width is fabrication); "
          "ring excess against the input's null; skirt 1.0 is the truth's profile at 1 to 1.5 FWHM, under 0.9 the "
          "skirt is gone (a block and a moat); detail is the star-masked band-passed CORRELATION with the truth (read "
          "against the input's: higher is true detail brought out, lower is noise or ringing added) and d.resid the band "
          "residual to the truth in 1e-3 stretched units (smaller is closer)"
          + ("; d.struct / ds.resid are the same two on the library's STRUCTURE pixels alone (stars and their "
             "margin out), where a nebula's own band lives" if struct_cols else "")
          + "; ring.self is the ring excess with nothing from the truth (the INPUT's own detections, width and "
          "MAD), what a frame can read about its own output at inference (E7.4). The C# oracle in linear read "
          "rec/A 1.007 / 1.085 / 1.139 per channel on this pair.")


if __name__ == "__main__":
    main()
