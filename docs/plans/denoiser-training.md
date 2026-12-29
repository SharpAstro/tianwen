# Denoiser training: the campaign after v24

**Status (corrected 2026-10-11): run from E0 to E16, and the shipped model is `convmapb_s2`, since 2026-10-01 (D6,
PR #1118); [summary.md](summary.md) has the current state.** The paragraph below is the status as written on 2026-09-02,
kept as the record.

**Status: PLANNED (written 2026-09-02). Nothing below has run.** The shipped model is
`n2n_v19d_s2` (the GATE-SELECTED step-1500 checkpoint; task N4 shipped its step-4000 sibling until
2026-09-04, see section 9), an 0.81 M-parameter noise-conditioned U-Net trained by
Noise2Noise on eight OSC narrowband sessions, reachable then as `--ai-backend n2n` (renamed `tianwen` on 2026-10-09, with no alias). Everything measured
about it is in [osc-narrowband-denoiser.md](osc-narrowband-denoiser.md) (the v15 to v24 run log) and
[ai-denoise-deconv.md](ai-denoise-deconv.md) sections 2.1, 2.4, 3a and 3b. This document does not
repeat those results; it states what they leave open, as testable hypotheses with the arm, the
prediction and the kill criterion written down before any GPU time is spent. It is the P1 row of the
programme's phasing table, restated at the level of detail a run needs.

Companions: [model-training-roadmap.md](model-training-roadmap.md) (the order across all five
trainings and the shared tooling), [deconvolver-training.md](deconvolver-training.md),
[gradient-remover-training.md](gradient-remover-training.md).

## 0. Where it stands, with pointers

### The four facts that shape the next campaign

0. **The shipped C# path feeds the model a domain it never trained on (found 2026-09-02 while
   writing this plan).** `DatasetTileExporter` stores every tile AFTER `ChunkedNafnetRunner.ApplyInputStretch`
   (its own XML doc says so: "tile bytes are stored post-stretch"), and the trainer reads the bytes
   as stored. Measured on the `n2n-eval4` cache: master, sub and half-master tiles all have a
   per-channel median of 0.249 to 0.250 (the MTF target is 0.25), a sub's darkest-half sigma is
   0.0082 (the `SIGMA_SCALE` comment's "a single sub sits near 0.01") and a master's 0.00126. Yet
   `N2nLinearRunner` feeds a linear `[0,1]` image "verbatim", and its doc, `N2nDenoiser`'s doc, the
   ship README and section 1o of the run log all state the net trained on linear tiles. A real
   master in linear units has a median near 0.002 to 0.02 and a trainer-sigma of about 8e-5 (the
   seam probe measured exactly that), so at deployment the model sees pixels roughly 100x below the
   level and sigma it was trained on. This is the skew the programme's own "zero train/inference
   skew" rule exists to prevent, and it explains three measured oddities at once: the input-rescale
   probe peaking at the "honest" k = 124 (which happens to lift both sigma and median into the
   training band), the large per-chunk level offsets behind the PR #184 seams, and the modest
   master-depth gains on real frames against the far better numbers measured in Python on stretched
   tiles. **The Python-side conclusions (v8 to v24) are unaffected**: they were measured on the
   tiles, in distribution. What is wrong is the C# runner, and the fix is one call, not a retrain:
   stretch with the exporter's own `ApplyInputStretch`, run, invert. Hypothesis H0 below is the
   measurement that confirms it; it is also the cheapest thing in this document. **Done the same
   day (E0.5): H0 confirmed, the runner fixed, the table in section 9.** The skew's largest effect
   was not the noise shortfall but a flat 30 percent cut of every star's peak at every brightness,
   which nothing in the programme had measured because the tiles were in band.
1. **Sub pairs are the wrong teacher for the master regime.** A pair's gradient scales with the pair's
   noise, so at deployment depth (a master at 0.152x of a sub's noise, a half-master at 0.215x) the
   N2N family pays 21 to 32 percent of faint-star amplitude to remove 17 to 26 percent of the noise
   (`n2n_halfscore.py`, scored against the independent other half). Half-master pairs were the
   planned fix and are a **final negative** (three seeds, two conditioning shapes). Section 3b of the
   programme doc promotes supervised **synthetic noise injection** to co-primary for the deep end;
   no arm has yet been trained that way.
2. **The pool was OSC narrowband, and the deployment target says broadband.** The organized bake
   (`D:\Astro-Dataset\2025-2026-organized`) holds 40 sessions of Optolong L-Ultimate 3 nm and 11 of
   L-Quad Enhance, zero broadband. **Corrected 2026-09-25 (Probe BB, run log):** E9's WIDE pool, and so
   the shipped `e2_wide_s2`, already held eight broadband sessions, the 2024 Vela SNR mosaic on IDAS
   LPS-D3; `2026-09-25-full` holds 53 broadband colour sessions. The shipped model removes as much
   noise on broadband fields as on narrowband ones and spends the same on stars. The extended-structure
   cost it seemed to pay there was blended stars, and those fields hold almost no nebulosity the split
   can see (run log, "what went wrong in Probe BB and E10").
3. **There is no size recipe, and the variance exceeds every effect chased since v17.** Three disjoint
   eight-session draws scored 0.825 / 0.726 / 0.739 on the same observer; one arm's three seeds
   spanned 0.122 on the operator probe against a 0.084 group gap. Any claim below needs several seeds
   per arm and a second draw of whatever axis the conclusion rides on, or it is not a claim.

### Artifacts (verified 2026-09-02)

| What | Where |
|---|---|
| Trainer, newest generation | `D:\Astro-Dataset\n2n-smoke\v24\scripts\n2n_smoke.py` (identical to `v23`; 1,031 lines, 45 flags). The gate is `n2n_gate.py`, the metric suite `n2n_metrics.py`, beside it. |
| Shipping scripts | `D:\Astro-Dataset\n2n-smoke\ship\` (`n2n_export.py`, `n2n_dial.py`, `n2n_fixture.py`, `README.md`). They import `../v24/scripts` by relative path. |
| Run records | `D:\Astro-Dataset\n2n-smoke\v2 .. v24\README.md`, each with its `scripts/` snapshot and `run-vNN.ps1` carrying the pre-registered predictions. |
| Prepared caches + checkpoints | `C:\temp\tianwen-scratch\n2n-{ds,big,a52,b52,c21,d8,e8,f8,eval4}` (`tiles.f16` memmap + `meta.json` with train/val sessions BY NAME + `.pt`). `n2n-d8` is armD, the shipped arm; `n2n-eval4` is the four-observer eval cache. **`C:\tianwen-scratch` no longer exists**; every script default and hardcoded `EVAL` constant still says it. |
| Shipped weights | `src/TianWen.AI.Imaging/models/tianwen_denoise_osc_v19d.onnx` (3,268,149 bytes, plain git blob under a temporary `.gitattributes` LFS exemption with a 2026-09 revert note). Source `n2n_v19d_s2.pt`, the GATE-SELECTED step-1500 checkpoint, exported 2026-09-04; its step-4000 sibling shipped until then. Torch parity max abs 1.192e-7. |
| Parity fixture | `src/TianWen.Lib.Tests/Data/n2n-parity-fixture.json`, pinned by `N2nDenoiserTests.TheWholePipelineReproducesTorch` (5.07e-7 max abs). |
| Inference | `N2nDenoiser` + `N2nLinearRunner` (`src/TianWen.AI.Imaging/Onnx/`): fixed 256 px chunks, sigma computed in the graph, `RestoreLevel` per chunk, 16 px rim dropped, blend dial. **Feeds linear `[0,1]` pixels to a model trained on MTF-stretched tiles (fact 0 above); the runner's and the enhancer's XML docs assert the opposite and are wrong.** |
| Datasets | `2025-2026-organized` (51 sessions, 159,300 tiles, filters from headers, 7 pinned test sessions) is the pool. `2025-2026-darkscaled` (67 sessions, no filter) is what v15 to v24 trained on and is **not interchangeable** (different ids, different pool). Retained linear masters under each bake's `session-masters/`. |
| Stores | `<bake>/stats/psf-sessions.jsonl` (FWHM, per-channel profile, `MasterStrategy`), `skipped-sessions.jsonl`, `session-timings.jsonl`; `tiles-manifest.jsonl` (`NoiseMad` per tile, no FWHM column by design). |
| Environment | `torch==2.13.0+cu126` with `sm_61` in the arch list (re-verify with the one-liner in the roadmap before any run; the cu130 wheel cannot target the 1070). ONNX opset 17. **No `requirements.txt` exists anywhere**; the versions are recoverable only from the export JSON and the ONNX producer string. |

### The recipe that produced the shipped weights

```
python n2n_smoke.py --prepare --root D:\Astro-Dataset\2025-2026-darkscaled --cache <cache> \
    --train-from-list armD-8x45.txt --val-sessions 2 --cells-per-session 45 \
    --val-cells-per-session 120 --val-from-meta C:\temp\tianwen-scratch\n2n-ds\meta.json
python n2n_smoke.py --train --cache <cache> --loss l2 --upsample --mix-avg --cond \
    --band-loss 3 --band-scales "2,4 4,8" --base 32 --steps 4000 --gate-every 100 --seed <s> --out <name>.pt
```

Adam 2e-4, cosine to zero over 4,000 steps, batch 8, L2 on the tile minus a 16 px rim, DoG band loss
on 2-4 and 4-8 px at weight 3, one scalar conditioning plane (darkest-half MAD times 100), mixed
1v1/2v2/4v4 pairing, seed fixing init and draw, cuDNN deterministic. Gate every 100 steps: pass if
`spurious_over_floor <= 6`, `faint_amp >= 0.60`, `noise <= 0.82`, then minimise noise. About 11
minutes per seed on the GTX 1070 at 48 tiles/s.

## 1. Hypotheses

Each is stated with the arm that tests it, the prediction, and what result would close it. The
convention from v22 onward holds: predictions go into the run script header before the prepare, and
a result that needed a new explanation after the fact is a finding to record, not a conclusion to
draw.

**H0. Stretching the input the way the exporter did recovers most of the master-depth gap on real
frames, with no retraining.** The model trained on tiles at per-channel median 0.25 with a sub sigma
near 0.01; the runner hands it a linear master at median ~0.005 and sigma ~1e-4.
*Test, in C#, no GPU:* in `N2nLinearRunner`, apply `ChunkedNafnetRunner.ApplyInputStretch` to the
whole input before chunking (the same whole-frame per-channel MTF the exporter applied), run,
invert with the returned `OrigMin`/`Balances` exactly as `ChunkedNafnetRunner` does, then blend.
Re-run `N2nSeamProbe.ReportInputRescaleResponseOnARealMaster` (env `TIANWEN_N2N_SEAM_FITS`) on the
same seam-report master with the stretch in place of the k-rescale.
*Prediction:* MAD retention at full strength lands at or below the k = 124 peak (86 / 77 / 60 percent
R/G/B), the per-chunk `RestoreLevel` offsets shrink by an order of magnitude (the level prior is now
centred on the input's own level), no background pixel moves more than 10 MAD, and faint-star
amplitude on the master (not measured by the probe today; add it) sits above the k-rescale's.
*Kill:* retention no better than the verbatim path (90 / 91 / 83 percent, i.e. almost nothing
removed) or seams no quieter. Then the skew is real but harmless and the model is simply weak at
master depth, which H1 addresses.
*Consequences if it passes:* fix the runner (it becomes the stretched-domain sibling of
`ChunkedNafnetRunner` differing only in the fixed tile and the in-graph sigma), correct the four
places that say "linear" (`N2nLinearRunner`, `N2nDenoiser`, `ship/README.md`, run-log 1o), regenerate
the parity fixture through the new path, and re-read every "master-depth" verdict in 3b in that
light: the deployment gap measured in Python on stretched tiles stands, the extra loss measured in C#
was this.
*Result, E0.5, 2026-09-02: CONFIRMED.* Same master, one process, six arms (a probe-side stretch,
then k = 1, 8, 62, 124, 247 through the then-verbatim runner); the table is in section 9. MAD
retention through the stretch 87 / 77 / 64 percent (R/G/B) against the k = 124 peak's 86 / 77 / 60
and the verbatim path's 90 / 91 / 83: at the peak, not below it. Per-chunk level-restore |offset|
median 0.074 (max 0.117) in linear units on a sky of 0.0019 for the verbatim path, about 740 input
MADs; 0.0029 (max 0.046) on a level of 0.25 through the stretch. Background movers above 10 MAD: 0
per Mpx on every channel. Faint-star amplitude (the column added for this run; 3,396 stars):
stretch 0.732 / 0.854 / 0.927 / 0.933 by SNR bucket 8-15 / 15-30 / 30-100 / 100+ against k = 124's
0.656 / 0.843 / 0.947 / 0.983, so above the rescale at the faint end and below it at the bright end.
**Unpredicted:** the verbatim path kept 0.713 / 0.696 / 0.694 / 0.697, a flat 30 percent cut of every
star's peak at every brightness while removing a tenth of the noise, and k = 8 shows the same (0.67
to 0.70). That is the defect the skew shipped, and no metric in the programme had measured it. The
runner now stretches for itself (`N2nLinearRunner` step 0, `MtfUnstretch` in step 4, the blend in
the input's units after it); the probe's k = 1 row equals its probe-side stretch arm to 0.000, and
`N2nDenoiserTests.ALinearInputTakesTheExportersStretchAndComesBackInItsOwnUnits` pins the path.
After the fix k = 1, 8 and 62 all route through the stretch and agree on every column to within 0.01,
so the MTF removes the input scale as a variable; the rescale arms had shown it moving amplitude kept
by 0.3. **Open, carried to H1/E2:** the bright-end loss (0.93 kept at SNR 100+ against the rescale's
0.98) is inherent to inference in a stretched domain, where the inverse MTF steepens toward saturation
and magnifies a small stretched-domain error on a bright core; the AI4 NAFNets share it. Score every
later arm's star column in LINEAR units through the runner, never on the tiles alone.

**H1. Supervised synthetic injection beats N2N at deployment depth.** Train noise-to-clean with the
target a low-noise reference and the input that reference plus injected noise at a level drawn per
sample from a wide range. The target is always clean, so a quiet input still carries a full gradient,
and master depth is in-distribution because the range is synthesised.
*Arm S:* same net, same conditioning, same gate; targets are the retained session masters' tiles,
inputs those tiles plus electron-domain noise at sigma drawn log-uniform over [0.1x, 1.5x] of a
single sub's sigma for that session (read per tile from `NoiseMad` of that cell's sub tiles).
*Prediction:* on half-master inputs scored against the other half, faint amplitude kept at matched
0.85x noise rises from the N2N family's 0.68 to 0.79 band to at least 0.85, with fabrication on the
absolute bar unchanged (near the raw floor). On sub-depth inputs it may trail v19d slightly; that is
acceptable if the master-depth gain holds, since masters are what the enhancer is run on.
*Kill:* less than +0.03 over v19d at matched noise on half-master inputs across three seeds, or
fabrication on the absolute bar rising above the raw-sub floor.
*Caveat carried from 3b:* the reference is a master, so the "clean" target carries 0.152x of a sub's
noise and the model learns to leave that. Score against the OTHER half, never the master.

**H2. Noise SHAPE has to be injected, not only level.** Measured scene-free, every sub-derived regime
shares one band1/band0 power ratio (0.59 to 0.60) while a half-master reads 0.32: stacking through
the registration warp correlates the noise. White noise straight onto a master therefore has the
wrong shape for the deployed input.
*Arms:* S-white (noise added to the master tile) against S-warped (noise generated at sub resolution,
pushed through a resampling equivalent to the registrar's warp, then averaged as the master was).
*Prediction:* S-warped transfers to real half-master inputs with at least 0.02 more faint amplitude at
matched noise than S-white, and its residual band1/band0 on real inputs sits closer to 0.32.
*Kill:* the two arms overlap across three seeds. Then shape is not the lever and S-white is the
cheaper recipe. Note from 3b: R's residual is dominated by correlated stacking noise (adjacent-
difference MAD over MAD 0.51) while G and B sit near white (0.88, 1.05), so the shape story may hold
for red only; report the three channels separately.

**MEASURED 2026-09-03 (E1), and the arms are now calibrated rather than assumed.** The exporter's
`--measure-shape` computes band1/band0 scene-free (the difference of two frames of one scene) for the
injected draws AND for the bake's own real pairs with the SAME code, because 0.60 and 0.32 came from
another implementation on another domain and a number is only a target if it is measured the same
way. On `2025-2026-organized`, 64 pairs each:

| population | band1/band0 |
|---|---|
| real sub pairs | 0.786 |
| **real half-master pairs (the deployment regime)** | **0.463** |
| injected, S-white | 0.216 |
| injected, S-warped, bilinear alone | 0.328 |
| injected, S-warped, `--warp-sigma 0.5` | **0.460** |
| injected, S-warped, `--warp-sigma 0.8` | 0.765 |

Three things follow. **The ordering the hypothesis rests on replicates** (a master's noise is smoother
than a sub's) even though the absolute numbers differ from the Python probe's, so the phenomenon is
real and the two estimators simply disagree on scale. **White is nowhere near either regime** (0.216
against 0.463), which is the hypothesis' premise confirmed with a number. And **bilinear resampling
alone does not get there either** (0.328): the registrar's warp is not the only thing correlating a
real frame's noise, which on an OSC set is unsurprising once said out loud, since every frame has
been through a demosaic before anything else touches it. The `--warp-sigma` knob stands in for the
whole correlating chain, and at 0.5 px the injected shape lands on the deployment regime to within
one percent (0.460 against 0.463); 0.8 px reproduces a single sub (0.765 against 0.786).

*So the arms to run are S-white against S-warped AT `--warp-sigma 0.5`*, and the sigma is re-measured
per bake rather than carried as a constant: it is a property of that bake's demosaic and registration,
not of the code.

**H3. A wide level range weakens the per-channel level prior.** The shipped model drags an input
toward the sky level of its eight training sessions (median shift vs input level correlates at
-0.988), fixed at inference by `RestoreLevel`. A model that has seen many sky levels should learn
that the level is not a property to predict.
*Test:* re-run the 49-tile regression from `ship/README.md` on every new checkpoint.
*Prediction:* |correlation| below 0.5 for the synthetic arms. Whatever the outcome, `RestoreLevel`
stays: it is free (3.7e-9 on the per-channel std) and the guard belongs in the runner, not in a hope.

**H4. Narrowband training does not transfer to broadband.** A 3 nm frame has flux in one channel and
near-nothing in the others; a broadband frame has all three. The pool has never contained a
broadband session, so nothing measured so far says how v19d behaves on one.
*Status 2026-09-25:* step 1 ran as Probe BB (run log) on `2026-09-25-full`, whose QHY294C SMC
2026-08-01 is the SV545 folder's SMC night (the frames say `INSTRUME = QHY294PROC`), plus three more
broadband fields. Removal and the star trade transfer; the structure half cannot be read on those
fields, whose apparent extended gap was blended stars (run log, "what went wrong in Probe BB and E10"). The
premise above was also wrong for E9: WIDE's Vela mosaic is broadband. Step 2 is `run-bb-arm.ps1`
(E10), a broadband arm against its own control, not arm B; **KILLED 2026-09-26**, then found to rest on a metric artifact (run log, "what went wrong in Probe BB and E10"): its primary is unreadable, and its one standing finding, less range, is the step budget E11 tests.
*Data:* `C:\temp\astro\2026-08 SV545` (a working copy of the D: archive, two nights, SV545 camera,
`FILTER='IDAS LPS-D3'` on all 780 frames, 729 lights: 135 comet, 354 Lobster Nebula, 240 SMC; FLAT 51,
BIAS 200, DARK 60 at 60 s / -5 C / gain 1600 / offset 20, DARKFLAT 60). The comet night is a moving
target and must be excluded from any pair or reference (the armE lesson); the other two are ordinary
deep-sky sessions.
*Step 1, no training:* bake the two non-comet SV545 sessions with `tianwen dataset build`, then score
v19d and v17c on them as a fifth and sixth observer.
*Prediction:* faint amplitude at matched noise falls below the narrowband observers' 0.85 to 0.90 band
by more than the 0.04 seed spread, or the absolute-bar fabrication count rises above the raw floor.
Either is a transfer failure.
*Step 2, if step 1 fails:* arm B adds the two SV545 sessions to the training pool at the same cell
budget and is scored on a held-out SV545 session (the third night, or an interleaved half of one, is
the only option with two sessions; state that limit beside the number).
*Kill for the broadband programme:* step 1 passes. Then N3 resolves as "the model transfers", the
deployment target is restated as OSC (any filter), and no broadband acquisition is needed.

**H5. Capacity is still not the lever.** Base 48 (1.83 M) landed on base 32's (0.81 M) frontier on
N2N pairs. The programme doc's NAFNet-32 (29 M) has never been tried, and the reason to try it is
H1, not N2N: a supervised target with a full gradient is what a large net can use.
*Arm:* only if H1 passes. NAFNet-32 on the S recipe, one seed on a rented GPU first, three if the one
seed clears v19d by more than 0.04 at matched noise.
*Prediction:* at most +0.02 over the 0.81 M U-Net on the S recipe. A larger gain would be the first
evidence in this programme that capacity matters here.
*Kill:* the single-seed run lands within the U-Net's seed spread. Then the U-Net ships and the 29 M
plan is retired for OSC denoising.

**H6. The four-observer evaluation cannot resolve differences under about 0.04.** Task N11 asked
whether the eval is strong enough to select a model at all. The resolution is set by the number of
observers and seeds, not by more cells (the 64-cell slice ranks unstably; the 120-cell report
separates 3-seed arms cleanly; the session shift is systematic).
*Test:* bake older archive years (`docs/todo/imaging.md`, "Bake the older archive years") and the
SV545 set to reach at least eight observers, then re-score the existing checkpoints.
*Prediction:* the ranking of v19d / v17c / armF on the four current observers survives on the wider
set, but the margins shrink toward the seed spread.
*Consequence either way:* every shipping decision from this campaign states its observer count and
seed spread beside the number.

**H7 (deferred). Mono.** The two ASI1600MM sets are poor and excluded by `drop_foreign_channel_sessions`;
the user intends to shoot true narrowband mono later. Nothing to test until that data exists.
*Where it stands (2026-10-04).* The data now exists: the store holds 21 one-channel sessions (ASI294MM luminance 10,
QHY178M 4, ASI1600MM 2, QHY183M and its capture twin 2, ASI183MM 1), about 14 usable once the test nights, the three
plates the linearity test refuses and the flatless M42 are out, and LDN 1622 (a QSI 683ws CCD, R, G, B and H-alpha from a
dark site, 2015) joins with four once baked. Three gates, in order: (1) the injected noise's shape on a mono master
(#1243), **calibrated**: the exporter takes `--warp-sigma-mono`, 0 by default, measured on seven mono sessions' half pairs
(band1/band0 0.313 injected against 0.290, where the demosaiced 0.5 gave 0.435); (2) the trainer's channel count,
**done**: `--prepare --channels 1` writes a mono cache (the OSC sessions dropped as the mono ones are from a colour cache),
its count goes into `meta.json` and every checkpoint, and `open_tiles` / `load_model` set it for every script
(`n2n_smoke.use_channels`), a cache or checkpoint from before reading as 3 (a 3-channel smoke reproduced its held-out losses
to seven figures; a mono smoke on the R1 export's QHY178M sessions trained a one-channel net); (3) the product gate,
`N2nDenoiser` serving three channels alone, with one weights file. The risk is the pool: a mono model trained on 14 to 18 sessions of six
cameras, held out by camera, is the experiment; LDN 1622 alone (one CCD, one field) is not. That experiment is
pre-registered in the run log, "2026-10-05: H7, pre-registered" (#1260), and is held for E16c (#1160): its D2 found the
master's block estimator reading nebula-filled mono nights' structure as noise, up to 3.2 times the truth.

**H8. Cross-night pairs give N2N genuinely independent noise, and that lifts the shared-noise ceiling
both measured regimes sit under.** Every arm so far trains on a target whose noise its input also
carries: same-session N2N by construction (one calibration, one registration, common-mode residuals in
both halves), supervised injection because its target is the master its input was made from. The same
target on two nights shares the signal and nothing else: photon noise is independent, and the
fixed-pattern calibration residual lands on different sky pixels once the second night is registered
onto the first, so the registration IS the decorrelation. The `2026-09-full` bake holds the pairs, by
camera, filter and object, with per-night median sub FWHM from `stats/psf-sessions.jsonl`:

| rig / filter / object | nights (FWHM p50 px, subs) | pairable |
|---|---|---|
| ASI533MC / L-Ultimate / HD 74167 | 2026-01-05 (2.09, 169), 01-06 (2.10, 147) | yes, matched |
| ASI533MC / L-Ultimate / Rim Nebula | 2026-02-16 (2.12, 48), 02-18 (2.08, 103), 02-20 (2.12, 78); 2025-05-02 (2.14, 177) | yes, three nights matched, the fourth at 3 % |
| ASI533MC / L-Ultimate / Vela SNR | 2025-12-17 (2.18, 135), 2026-01-23 (2.05, 55) | after PSF matching (6 %) |
| ASI533MC / L-Ultimate / HD 71272 | 2026-01-20 (2.40, 34), 01-23 (2.08, 159) | after PSF matching (15 %), thin |
| SV605CC / L-Ultimate / Tarantula | 2025-10-14 (1.70, 57), 11-01 (2.18, 128) | no (28 %) |

*Design rules, each the way the naive version is wrong:*
1. **Match on PSF, or convolve the sharper night to the wider one.** N2N assumes identical signal and
   two nights differ in seeing, so a naive pair teaches the model to blur toward the worse night.
2. **Flatten both nights with `ClassicalBackgroundExtractor` and match levels before pairing.** Sky
   gradient and background differ between nights; the median gradient is 2.3 sigma (gradient report G1),
   larger than the noise being learned, and an unflattened pair teaches the model to move backgrounds.
3. **Register both nights to one grid with one resampler.** Registering the target alone puts the
   warp's blur on the target side, which teaches blur; its noise reshaping (band ratio 0.328 for a
   bilinear warp against 0.216 white) N2N tolerates, the blur it does not.
4. **Stretch both sides with the same MTF parameters** (the E1 rule), or the stretch difference is signal.
5. **Match global gain per pair** (transparency); N2N is symmetric, so both directions are augmentation.
6. **Sessions flagged with mis-scaled darks stay out**, and mono stays out as everywhere.
*Test:* arm X on the matched pairs, three seeds, against ctl (same-session N2N) and the best supervised
arm at matched noise, on eval4b and on a night held out of every pair.
*Prediction:* faint-structure amplitude spent at 10 percent removed falls below the supervised arm's
3.2 to 6.2 with no loss on stars, because the model can no longer learn to keep the common-mode part.
*Kill:* no better than ctl. Then the ceiling is not shared noise and the mechanism paragraph of
2026-09-04 ("the split revises E2") is wrong.
*Result 2026-09-05 (run log, "arm X, the cross-night pairs"):* **KILLED**, three seeds no better than
the pool-matched control at any operating point, pooled or per field. But the kill's inference does
not follow: X never learned the task (0.88 to 0.92x, faint amplitude falling one for one), because six
pairs of one sky at master depth cover a third of the conditioning plane's deployed range and the two
nights' signals disagree at the pixel scale (excess variance 1.09 to 1.87 against 0.98 to 1.02 for
same-session halves). The shared-noise ceiling is neither confirmed nor refuted; H8 is PARKED behind
the four preconditions listed there.
*Result 2026-09-06 (run log, "H8 unparked"):* **REFUTED, on the one axis it is about.** The
preconditions were cleared (three fully, the fourth measured, the pool one sky short of the plan's
list), and arm X2 holds the input distribution, the cells and the injected draws fixed while moving
only the target: night B, whose noise is independent of the input's, against night A, the night the
input was degraded from. Every control seed removes noise (0.94 / 0.92 / 0.88x on the gate, 5.3 to 9.5
percent on eval4b) and every independent-target seed ADDS it (1.07 / 1.04 / 1.07x, -6.2 to -9.5
percent), so no matched operating point exists to compare amplitudes at. A shared-noise target is not
the ceiling; it is what makes the regime work at all. What a cross-night target adds instead is a
night-specific smooth field -- 5.5 to 18.6 percent of a night's own deviation, measured before the
seeds ran -- and that term has a non-zero conditional mean given the input, so the net learns it rather
than averaging it away. The reversed-pair arm X2R excludes the one confound left: cutting the target
night's noise from 2.25x the input's to 1.19x makes the independent-target arm WORSE, not better (1.30
/ 1.25 / 1.25x, and -20.9 to -25.7 percent on eval4b with an extended column near -68, structure being
manufactured at nebulosity scale), so what costs is the independence and not the depth.

**H9. What limits the deployed denoiser is the POOL's coverage of the conditioning plane, not the
regime, the shape or the recipe.** Every arm through E2 trained on eight sessions whose masters sit at
0.21 to 0.39 on the plane, and the injected floor is half a session's own master depth, so the training
range cannot reach below the pool. Deployment runs 0.07 to 2.53 over the 76 colour sessions of
`2026-09-full`, and 15 of them sit under 0.23. Off the trained range a net amplifies rather than
removes, which is what arm X's autopsy found and what the per-field collapse looks like: warped removes
2.8 percent of the noise on Horsehead and Skull and 20 percent pooled on eval4b.
*Test:* the WIDE arm (E9) -- the same recipe, the same val, the same export seed, with nine low-plane
sessions added to the pool. Three seeds, scored against ALL of warped's seeds rather than three.
*Prediction:* at full strength on the low-plane fields wide removes at least 10 percent where warped_s2
removes 2.8, and at matched removal on eval4b it stays inside warped's seed spread.
*Kill:* under 5 percent there. Then coverage is not the lever and the next suspect is the recipe.
*Result 2026-09-05 (run log, "the conditioning range over the whole pool"):* **CONFIRMED**, and by more
than the prediction asked: 13.7 to 17.0 percent against a nine-seed warped range of 2.8 to 11.3, at no
cost on the faint-structure columns. Per field it is unambiguous on Skull and inside the spread on
Horsehead. The gate's noise criterion now rejects the arm that scores best where the gate lives, which
is the next thing to fix.

## 2. Data

### The pool

The organized bake is the pool: 51 sessions, every session id carrying its filter, 7 test sessions
pinned in `test-sessions.txt` by a stable hash bucket. Val is pinned BY NAME through
`--val-from-meta`; the proof the pin worked is the printed raw-sub floor matching the previous run to
the decimal, never the config. **The armD/armE/armF caches were built from the darkscaled bake and
cannot be reused against the organized one** (different ids, different pool); any arm that must be
compared against v19d is scored on the `n2n-eval4` observers, which are darkscaled sessions, or
v19d is re-scored on the new observers. Mixing the two bakes in one table is the cross-bake error
that produced a wrong fabrication win once (2.4, "my measurement error").

**A third bake exists since 2026-09-05: `D:/Astro-Dataset/2026-09-full`**, the organized archive plus
`D:/Astro-Unsorted` (never baked before), built in 13.4 hours with scratch on a second spindle: 79 of
80 discovered sessions (HIP 42861 on 2025-12-28 skipped, 49 of its 50 subs found no quad fit against
the reference), 7,975 registered subs, 239,689 tiles, 8 test sessions pinned in its own
`test-sessions.txt`, 0 failures. It is a third pool with its own ids, so the cross-bake rule above
applies to it unchanged. What it holds that the 51 could not supply is the same target on different
nights under the same camera and filter, which is what an independent-noise pair needs (run log,
2026-09-04, "the split revises E2"): Rim Nebula on four nights (2025-05-02, 2026-02-16, 02-18, 02-20),
HD 74167 on 2026-01-05 and 01-06, Vela SNR on 2025-12-17 and 2026-01-23, all ASI533MC / L-Ultimate, and
Tarantula on the SV605CC on 2025-10-14 and 11-01. Grouped by exact object under one rig; the pairing
experiment's first step is the proper enumeration with per-session FWHM from `stats/psf-sessions.jsonl`.
It also widens the eval pool, where only nine of 51 sessions had survived every exclusion.

### What the synthetic arms need that the tiles do not hold

The stored tiles are MTF-stretched (fact 0: per-channel median 0.25, the `ApplyInputStretch`
contract, per-frame statistics). Injecting photon noise is only correct in the LINEAR domain, and a
stretch is not invertible per tile (its parameters are whole-frame, per channel, and are not in the
manifest). So the injection exporter must work from the **retained linear masters**
(`<bake>/session-masters/`, 51 files in the organized bake) and apply the identical export path
afterwards: `ToUnitRange` then `ApplyInputStretch` on the whole degraded frame, then cut the cells.
This is the same shape the deconvolver exporter needs
([deconvolver-training.md](deconvolver-training.md) section 2), so build one exporter with two
degradation modes (noise injection; PSF blur plus noise) rather than two exporters.

Note the parity test cannot see a domain error. `n2n_fixture.py` generates its plate at a background
of 0.26 (a stretched level) and both languages run the same bytes through the same graph, so it pins
graph equivalence and stitching, not whether the runner hands the graph the domain it trained on.
H0 adds the measurement that does.

Noise model: electron domain, the `SyntheticPlanetRenderer` calibration (shot noise Poisson in
electrons, read noise in quadrature, `aduPerElectron = maxAdu / fullWell`), with per-camera gain and
full well from headers. The ASI585's per-channel ADU scale is unresolved
([filter-inference.md](filter-inference.md) section 8); keep it out of the injection arms until it is.

For H2 the noise is generated at sub scale, passed through a resampling that stands in for the
registrar's warp (a sub-pixel bilinear or the drizzle kernel, per `MasterStrategy`), and averaged over
N realisations, N drawn from the session's registered sub count. Measure the resulting band1/band0
against the 0.32 the real halves show before training on it; an injector that does not reproduce the
shape is not testing H2.

### Level range

**Both the cells AND the level anchor come from the P0 manifest, never the master.** A MAD taken on
a MASTER reads the cell's gradient as noise -- measured about 7x too high -- so the level anchor is
always a real SUB's `NoiseMad`, mapped through `Image.MidtonesTransferFunctionSlope` into the same
stretch domain both sides of a training pair share (the target's own unit divisor and MTF parameters,
`Image.MtfStretchWith`: `docs/plans/model-training-roadmap.md`).

Per tile, read the cell's sub `NoiseMad` values from the manifest, take their median as "one sub"
for that cell, and draw the injected sigma log-uniform over [0.1, 1.5] of it. The bottom of that range
is below master depth (0.152x) on purpose, so the deployed level is interior, not an edge.

**CORRECTED 2026-09-03: 0.1 is not below master depth on this pool, and a fixed bottom cannot be.**
Master depth is 1/sqrt(StackedFrames) and the organized bake runs from 15 frames to 257, so it spans
0.258 down to 0.062 with a median of 0.089: the 0.1 floor sits ABOVE the master depth of **34 of the
51 sessions**, and the conditioning plane at inference would read a level below everything the model
had seen. That is H0's domain skew one layer up, so the floor is now derived per session
(`MasterDepthFraction`, default half the session's own master depth, clamped by the old 0.1) and the
row records `MasterDepth` so a reader can check the range covered it. The 0.152x the paragraph above
quotes was reasoned on a 43-frame master, which is the darkscaled pool, not this one. Pinned by
`TheDeploymentDepthIsInteriorToTheInjectedRange` at 15, 64 and 257 frames. The
conditioning plane is computed from the noisy tile inside the graph exactly as today, so the model
still reads its own input's noise; the injected level is never handed to it as a label (the
tile-border asymmetry lesson in another form: never condition on a number inference cannot measure).

## 3. Metrics and gates

Settled by the campaign; restated so no run re-derives them.

- **Select on faint-star amplitude kept at MATCHED residual noise** (`n2n_bars.py`, blend curve
  interpolated at 0.90 / 0.85 / 0.80x), SNR 8-15 bucket, on observers no arm selected on. It transfers
  6:1 across sessions. Report the seed spread beside every mean.
- **Fabrication on the ABSOLUTE bar** (input's own MAD) is a safety check: anything above the raw-sub
  floor fails. The relative-bar count is a ranker only and is never reported as "invented sources".
- **Structure at matched noise**, 1.5-4 px and 4-16 px bands (`n2n_structfrontier.py`), so a star metric
  cannot be won by ironing nebulosity flat. Nebulosity has held at 0.97 to 1.00 for every arm so far.
- **Level bias per channel** (H3) before any checkpoint is exported.
- **Photometric integrity** (section 7 of the programme doc): signed flux bias under 0.5 percent per
  SNR band above 20 on held-out subs, measured with `PhotometricRepeatability.Compare`. Not yet run on
  any denoiser checkpoint; it becomes a release gate with this campaign.
- **Residual correlation is reported, never gated** (session shift twice the model spread). PSNR is
  never computed for selection.
- **Truth masks are depth-specific.** The master-at-8-MAD star mask is calibrated for sub-depth inputs
  and faked two results at half depth; re-derive or sweep it for any measurement on halves or masters.
- **The gate orders steps within one run on one session.** Its 6.0 fabrication constant is
  session-calibrated; `--gate-observe` (default on) prints the second session so the "probed session is
  the stricter one" assumption is checkable. Never gate on both.
- **Blend grid at 0.05 or finer** before calling a checkpoint unable to reach a noise level.

### Residual noise by scale

**A single-pixel noise figure cannot judge what a denoiser leaves** (measured 2026-10-24, #1805). Its residual is mostly
blotchy large-scale mottle: one NoiseXTerminator pass on the Sculptor master's starless plate took 70 % off at 1 px but only
37 % at 32 px in luminance (a trous B3 bands on the sky, `MultiScaleNoise`). The colour residual falls the same way (red
minus luminance: 0.31 of its input at 1 px, 0.42 at 32 px). So "matched residual noise" (above) must be matched per band,
or two denoisers that look matched can leave twice the blotches. Read N2N's starless plate the same way, beside NXT's,
before sizing a chroma step after it (#1804, planned for the in-house N2N path only).

**Read 2026-10-29, and it is twice the blotches** (#1912). The Sculptor master's starless plate (SXT on the linear master),
each denoiser on its own output, every plate read on the same 8.3 million sky pixels, each band as a share of the plate's
own (`PlateNoiseByScaleProbe`, `TIANWEN_PLATE_NOISE_DIR`):

| plate | 1 px | 2 px | 4 px | 8 px | 16 px | 32 px | coarse (16+32) |
|---|---|---|---|---|---|---|---|
| NXT x1 | 0.162 | 0.164 | 0.175 | 0.204 | 0.296 | 0.490 | 0.370 |
| NXT x2 | 0.033 | 0.035 | 0.045 | 0.082 | 0.205 | 0.445 | 0.296 |
| NXT x3 | 0.008 | 0.011 | 0.022 | 0.060 | 0.188 | 0.434 | 0.281 |
| N2N x1 | 0.034 | 0.083 | 0.192 | 0.321 | 0.569 | 0.886 | 0.689 |
| N2N x2 | 0.027 | 0.053 | 0.121 | 0.228 | 0.484 | 0.841 | 0.619 |

N2N x1 and NXT x2 are matched at 1 px and N2N leaves 2.3 times the coarse noise, so this campaign's matched-noise
comparisons, read on a single-pixel MAD, choose on the one scale where N2N looks best: #1912 puts the bands into the
gate and the frontier. Neither denoiser does much at 32 px, and on this unenhanced plate NXT's pass 2 took only 20 % off
the coarse noise (the enhanced master of 2026-10-24: 47 %), so the denoise passes' provisional 35 % depends on the input.
One master, luminance only, and N2N outside its training range (single-sub noise).

## 4. Experiments, in order

| Step | What | Cost | Decides |
|---|---|---|---|
| **E0** | **DONE 2026-09-02, PASSED.** Repo-ise the trainer (roadmap section 2): `training/denoise/` with `n2n_smoke.py`, `n2n_gate.py`, `n2n_metrics.py`, `n2n_bars.py`, `n2n_rotate.py`, `n2n_structfrontier.py`, `ship/*`; a pinned `requirements.txt`; every `C:\tianwen-scratch` default and `EVAL` constant becomes a required argument or reads `C:\temp\tianwen-scratch`. **Acceptance: re-run v19d seed 2 from the `n2n-d8` cache and reproduce `n2n_v19d_s2_final.pt` bit-identically** (the deterministic mode was verified to do this on the 1070). Anything else and the port changed the trainer. *Result: `repro-v19d.ps1` re-ran the recipe in 12.3 min; the log matches the 2026-08-16 run at every printed loss and gate figure (selected step 1500, score 0.709; the final gate row identical to the digit), and both checkpoints reproduce all 813,251 parameters bit for bit. The script's first verdict was DIFFERENT because it hashed the files: `torch.save` names every archive member after the output stem and pickles the trainer's metadata dict, which now carries `pair_time`, so identical weights under another name are a different file by construction; re-saving the reference with that key under the repro's name reproduced the repro's hash exactly. The comparison is tensor for tensor now (`n2n_ckpt_equal.py`) and `-CompareOnly` re-judges without retraining.* | done, 12 min GPU | Whether the campaign starts from a controlled instrument: it does |
| **E0.5** | **DONE 2026-09-02, H0 confirmed** (result under H0, table in section 9). Stretch-run-invert in `N2nLinearRunner`; the seam probe re-run on the seam-report master with a faint-star amplitude column; the four "linear" claims corrected (runner, enhancer, ship README, run-log 1o). The parity fixture was regenerated with one dead pixel in the plate so the auto-detect reads it as in band and torch and the runner see the same bytes (the stretch itself is pinned in C#, by equality with the by-hand route, not by a Python MTF). The 3b real-master table is superseded by section 9. Ran before E0 because it costs nothing E0 provides. | done, 3 h | H0 |
| **E1** | **DONE 2026-09-03.** `tianwen dataset degrade` (`DatasetDegradationExporter`, shared with the deconvolver's E2): retained linear masters, cells and level anchor taken from the P0 manifest, both sides stretched with the TARGET's parameters, tiles written P0-shaped so `--prepare` reads them unchanged (slot 0 clean, slots 1..8 draws). Shape measured against the bake's own real pairs and the warped arm calibrated to the deployment regime (see H2). `n2n_smoke.py --synthetic` completes it on the Python side: an injected draw against the clean target in slot 0, exclusive of the N2N regimes so the arm answers H1, and refused on a cache of real subs (`--prepare` records whether the sub slots hold `deg*` frames, read off the tiles rather than taken from a flag). Depth variety comes from the injection itself, since every draw carries its own log-uniform depth, so `--mix-avg` has nothing left to add | 1 to 2 days of code, minutes to bake | Whether H2 can be tested at all |
| **E2** | Arm S-white and S-warped, three seeds each, controls v19d s0-2 and v17c s0-2 re-scored on the same slices. Score on the four `eval4` observers at sub depth AND on half-master inputs against the other half. Post a labelled comparison image. | 6 x 11 min GPU, then scoring | H1, H2 |
| **E3** | Level-prior regression on every E2 checkpoint. | minutes | H3 |
| **E4** | Bake the two non-comet SV545 sessions (`run-dataset-bake.ps1`, per subtree, never the SV545 root); score every checkpoint on them. | 1 to 2 h bake | H4 step 1, adds observers for H6 |
| **E5** | If H4 fails: arm B (pool + SV545), three seeds. | 3 x 11 min | H4 step 2 |
| **E6** | If H1 passes: NAFNet-32 on the S recipe, one seed, rented GPU (RunPod 4090, per-second billing) or the internal T4 pool; AMP on there, off locally. | ~$15 to 50 | H5 |
| **E7** | Export the winner with `n2n_export.py` (baked sigma, fixed 256, opset 17), parity to torch under 2e-7, regenerate the parity fixture, replace the in-repo weights, **execute the LFS revert in `.gitattributes`**, re-measure the dial (blend stays unless measured otherwise). | half a day | Ships v2 |

| **E8** | Cross-night arm X (H8). **Exporter SHIPPED 2026-09-05**: `tianwen dataset pair` (`DatasetCrossNightExporter`) flattens, level-matches per channel, registers both nights onto the MIDPOINT grid, stretches both with the mean's MTF, and writes the two nights into the trainer's half slots with a `pairs.jsonl` sidecar; `n2n_pairstats.py` runs the same residual statistic on the bake's same-session halves as the control. Seven pairs exported from `2026-09-full` (HD 74167 x1, Rim Nebula x6), two refused for want of a quad fit (Vela SNR, HD 71272: partial overlap, a WCS-seeded registration is the fix). The pair statistics are in the run log (2026-09-05, "the paired cache"). **Arm X RUN and KILLED 2026-09-05** (`run-x.ps1`, pre-registration in its header; run log "arm X, the cross-night pairs"): the gate takes night A's half slot on a pair cache (`n2n_gate.Gate(input_slot=)`, chosen by `--half-only`), cache `n2n-x` is the six Rim pairs (60 cells each, 360 train) with the HD 74167 pair held out for the gate, and the pool-matched control `n2n-x-ctl` is same-session N2N (`--mix-avg`, real subs) on the SAME four Rim nights from the bake, 360 cells, val on the two HD 74167 nights. Three seeds each, the E2 recipe. No X seed passed a probe (0.88 to 0.92x, faint amplitude falling one for one); X removes noise on one eval field (eta Car, where at matched removal it costs more stars than xctl) and ADDS 7 to 25 percent on Horsehead and the Statue. Cause: one sky's master-depth halves span p5 0.22 to 0.54 of the conditioning plane against deployed 0.09 to 0.83, and the nights' signals disagree at the pixel scale. The kill fires against xctl; its pre-registered inference (the ceiling is not shared noise) does not follow from an arm that never learned the task. H8 PARKED. **UNPARKED and REFUTED 2026-09-06** (run log, "H8 unparked"): the exporter gained exported-side PSF matching, an escalating quad budget (Vela SNR joins at 400 stars a side; HD 71272 still refuses at the detection cap and needs a coordinate seed), injected draws in the sub slots and a third measurement night, and `n2n_smoke.py --synthetic-target` moves ONLY the target. Arm X2: every control seed removes noise (0.94 / 0.92 / 0.88x, 5.3 to 9.5 percent on eval4b), every independent-target seed adds it (1.07 / 1.04 / 1.07x, -6.2 to -9.5 percent). **X2R RUN 2026-09-06** with the nights swapped (target 1.19x the input's noise instead of 2.25x) EXCLUDES the depth confound: the independent-target arm gets worse (1.30 / 1.25 / 1.25x, -20.9 to -25.7 percent on eval4b, extended column near -68) while its control improves, so independence is what costs. | 12 x 11-14 min | H8 |

| **E9** | The WIDE arm (H9, the pool covers the deployed conditioning plane). `run-wide.ps1`: E2's eight sessions plus nine low-plane ones that are not eval nights (`arms/wide-train-17.txt`; Pleiades and eight 2024 Vela SNR panels, eight of the nine one mosaic on one rig, stated as the confound it is), 45 cells each, the E2 recipe byte for byte, val and export seed unchanged so the eight shared sessions carry the same cells and drawn depths as `warped`. `tianwen dataset degrade` gained a repeatable `--session` filter for it (nineteen sessions in 54 minutes against two and a half hours for the whole bake). **RUN and WON 2026-09-05** (run log, "the conditioning range over the whole pool"): 13.7 / 16.2 / 17.0 percent of the noise removed at full strength on the two low-plane eval4 fields, clear of all NINE warped seeds (2.8 to 11.3), inside warped's spread on the faint-structure columns, and the per-field collapse on HIP-85088 gone (6.9 and 7.6 percent become 18.0 to 26.8). Two of three seeds fail the gate's 0.82x noise criterion, which was calibrated on models trained off the low end of the plane. | 3 x 11 min | H9 |

| **E10** | Probe BB (H4 step 1 and 2 on `2026-09-25-full`). **Step 1 DONE 2026-09-25** (run log, "Probe BB"): `run-bb-probe.ps1` + `run-bb-perfield.ps1`, no training; the shipped model removes 18 to 34 percent on the four broadband fields of `arms/bb-eval-4.txt` and spends 1.5 to 3.9 percent of extended amplitude at 4 percent removed where eval4b's four fields spend 0.1 to 1.0, field for field. **Step 2** `run-bb-arm.ps1`: `arms/bb-ctl-14.txt` (WIDE minus this bake's test sessions) against it plus `arms/bb-add-10.txt` (ten ASI533MC broadband sessions inside WIDE's plane range), one export, seeds sized from the measured spread, final weights. **Step 2 KILLED 2026-09-26** (run log): six seeds each, the arm's broadband extended cost is +0.43 [-0.48, +1.35] against the control, and it removes about half the noise the control does. Then found to rest on blended stars and a failed Carina catalogue match (run log, "what went wrong in Probe BB and E10"). | 2 h export, 11.5 min per seed per arm | H4 |
| **E11** | SUPERSEDED by E12 (its one seed died at ~4800 steps; its partial curve is in the run log). The step budget (run log, "what went wrong in Probe BB and E10"). `run-steps.ps1`: the E10 control cache and recipe at 16000 steps instead of 4000 (the cosine then spans the whole run), four seeds, final weights, scored with the fixed split beside the six 4000-step controls. Primary R, full-strength removal over all eight fields (24.67 at 4000, seed sd 3.67): predicted gain >= 8; killed if the interval's upper bound is under 5. | superseded | steps |
| **E12** | Train to convergence (run log, "what went wrong in Probe BB and E10"). `run-converge.ps1`: E11's cache and recipe under `--schedule plateau` (held rate, held-out objective every 500 steps, halve after four flat windowed scores, stop after the fourth halving, 60000-step cap), four seeds, final weights, E11's primary and kill. Launched 2026-09-26. **DONE 14:27: not killed, and prediction 2 failed** (G +0.63, 95 percent interval -6.5 to +7.8; seed sd 5.00): the frontier is better on six of seven readable fields and worse on V1045 Ori's compact column (run log, "E12's result"). | ~1 to 3 h per seed | steps |
| **E13** | The varied pool (run log, E13): 78 sessions on 6 cameras (81 on 7 pre-registered; three refused at export, see the run log), the injected shape varied per draw (0.22 to 0.65), three converged arms from one cache: `pool` (the new recipe), `poolb` (band conditioning, more signal), `pool48` (base 48, more features), three seeds each, twelve fields. `run-pool.ps1` exports now and trains once E12 hands over the GPU. **DONE 2026-09-27: no prediction holds** (R: pool 21.7, poolb 18.6, pool48 15.0, against E12's 25.3; eleven fields, the unsolvable 24mm ASI585 excluded for good): the varied pool moves removal BETWEEN fields, far more on HIP-34710 and HIP-85088, far less on three bb-eval-4 fields and eta Car (run log, "E13's result"). | ~2.5 h export, then ~15 to 25 h GPU | data, signal, features |
| **E14** | The ring fix alone (run log, E14): E13's `pool` arm byte for byte on `n2n-pool-rf`, the same pool re-exported after the canvas-ring fix, three seeds; scored on the old eval caches AND on ring-fixed ones built from 2026-09-25-full. `run-poolrf.ps1` (training), `run-poolrf-score.ps1`, `run-poolrf-evalrf.ps1`. Trained 2026-09-27, ~54 min a seed. **DONE 2026-09-27: not killed** (run log, "E14 on the ring-fixed caches"). Ring-fixed, the primary read: R poolrf 22.52 (seed sd 4.91) against pool 23.75 (sd 0.89), -1.23 inside the 2.04 threshold; the frontier is worse on eta Car and the Skull, better on Horsehead. Old caches: 18.83 against 21.74 (prediction 2 holds). E13's redistribution survives the fix (prediction 3). E12's `conv` leads both domains (29.18 ring-fixed). | ~3 h GPU, ~2 h bake | stretch |
| **E15** | E12's recipe on data that matches inference (run log, E15): the E10 control cache re-exported after the ring fix (`n2n-bb-ctl-rf`, the same 16 sessions and cells, 9 of them with a stretch the fix moves), then `run-converge.ps1`'s training line exactly, four seeds; every model re-scored in one pass on E14's ring-fixed caches, the shipped `e2_wide_s2` as a reference. `run-e15.ps1`, pre-registered in its header. The ship candidate. **DONE 2026-09-28: not killed, four of five predictions hold** (run log, "E15's result"): R `convrf` 29.78 against `conv` 29.18, and its seed sd 0.58 against 4.53; the frontier against `conv` is worse on one field of ten readable, against the shipped model better on seven. Prediction 5 (the moves concentrate on broadband) fails. Every model, the shipped one included, smooths away real structure in a bright emission core. | 1 h 28 min export and prepare, 2 h 57 min for four seeds and the scoring | stretch, ship |
| **E16a** | The per-pixel noise plane alone (run log, "Detail kept" and E16a): E15's cells and recipe exactly, `--cond-map` in place of `--cond`, the tiles proved byte-identical to `n2n-bb-ctl-rf`'s so the plane is the only difference. Scored on the `-rfs` eval caches in two conditions: the half-A planes as estimated (`tianwen dataset noise-planes`) and with each field's anchor taken from its half pairs (`--plane-truth-anchor`, the primary). `run-e16a.ps1`, pre-registered in its header. **DONE 2026-09-28: predictions 1, 2 and 4 hold, 3 misses toward more removal, 5 holds for removal only** (run log, "E16a's result"). Brightest-level detail kept 0.995 against `convrf`'s 0.849, R 33.22 against 29.78. By the error left per level (added after the pre-registration), `convmap` is the first model that leaves less error than its input in the sky and the middle levels, and that leaves the bright levels at about the input's own error, where every earlier model is 1.3 to 34 times worse. It does not yet denoise a bright level, and under today's estimate it over-reads the noise on nine fields and spends stars (R 41.21, frontier worse on five). | 1 h 17 min export and prepare, 4 h 49 min for four seeds, 16 to 20 min per scoring pass | conditioning |
| **E16b** | PRE-REGISTERED 2026-09-29 and amended four times before any model existed (run log, "E16b, pre-registered" and its amendments); `run-e16b.ps1`. **DONE 2026-09-30: predictions 1, 2, 3 and 5 hold, 4 misses in the arm's favour, 6 holds on the mean** (run log, "E16b's result"). At 0.45-0.60 the finest-band error left falls 0.907 to 0.745, at 0.60 and up 0.968 to 0.849, detail kept 0.994 / 0.996; the crowded-field check finds nothing blown out, and the shipped model the one that smooths (0.79 of crowded stars' amplitude). Two arms on the recipe-3 store, seeds interleaved so a stop leaves matched pairs: `convmap3`, E16a's cells with the noise injected per channel on each master's own recorded calibration and shaped by its integration (the control), and `convmapb`, the same plus bright cells, from E16a's sessions and a widened pool. Bright eval cells are added so the bright levels read on more than two fields. E16a's error left says what it is for: above 0.45 `convmap` keeps a bright level exactly as it came (0.97 to 1.04), so the arm should LOWER that error, not just hold detail kept. | one export, eight seeds at about 70 min each, three scoring passes | data |

Every arm: pre-register predictions in the run script header; three seeds; one prepared cache per
arm, never edited between runs; launch multi-hour jobs detached (`Start-Process`), never through the
session's background shell, and never read a file a running job appends to.

## 5. Export and integration

Unchanged from N4 unless a hypothesis forces it: the baked graph with sigma computed per 256 px tile
inside it and `strength` pinned at 1.0; `N2nLinearRunner` chunking, rim drop and per-chunk
`RestoreLevel`; the blend as the only user dial via `EnhanceTuning.DenoiseStrength`; `AddTianWenAi()`'s
default local denoiser, reached by `--ai-backend tianwen` (`n2n` until 2026-10-09) and by Auto wherever
NoiseXTerminator does not serve (the SAS AI4 tier it once stood behind was removed on 2026-09-26). A `<model>.contract.json` (dataset manifest SHA, git commit, ONNX SHA, tensor
conventions) ships beside v2 and is asserted at load, the gate-and-refuse pattern from the roadmap.

**Shipped with #824 for `convmapb_s2`** (`tianwen_denoise_osc_convmapb_s2.contract.json`, loaded by `ModelContract`;
the mechanism is in the roadmap, section 2). It states the weights' SHA-256, the graph (`image` 3 x 256 x 256 and
`plane` 1 x 256 x 256 in, `output` out), the domain the graph is fed (MTF-stretched, per-channel median 0.25, which is
`AiNafnetInputs.TargetMedian` and what the tiles measured, fact 0 above) and the plane's units (67.45, which is
`StretchedNoise.PlaneScale` and the export JSON's `plane_scale`). `N2nDenoiser` states what it actually feeds from those
same constants and the first use refuses on any difference, so the H0 skew (a runner feeding linear pixels to a graph
trained on stretched ones) now stops the load instead of producing a plausible picture. The dataset manifest SHA and the
training commit are left out until the exporter records them. **`n2n_export.py` writes the contract with every `mapped`
export** (`write_contract`, from the trainer's own constants: `n2n_operator.TARGET_MEDIAN`, `PLANE_SCALE`, the tile),
and run on the shipped `.onnx` it reproduces the committed sidecar byte for byte, so a retrain ships its contract without
anyone typing one. A checkpoint compared through the seam probe's model directory override
(`TIANWEN_N2N_SEAM_MODEL_DIR`) needs its own contract beside it, with that file's SHA-256: `write_contract` on that file
writes it.

**The comparison nobody ran stays un-run in the automated loop.** Whether the in-house model should
become Auto's preferred OSC denoiser over the SAS AI4 model is a benchmark against a third-party
model's output, which the RC-Astro EULA forbids for RC and which the unverified SAS licence puts under
the same default. It can only be a human side-by-side outside the loop, on the user's own images,
and the decision to promote is the user's. Record it as such rather than as a pending metric.

## 6. Invariants carried from the campaign

- Seed init and draw, cuDNN deterministic; verify two runs of one seed produce identical tensors.
- Several seeds per arm; rotate the axis the conclusion rides on (training set, observer, seed) and
  measure the noise floor of the comparison before explaining a difference.
- Compare at matched noise, never at matched step; a shorter schedule is the same curve stopped early.
- Val by name; check the printed floor. Two runs share one prepared cache; the trainer is not edited
  while a chain is in flight (each run re-reads the file; snapshot scripts per run as before).
- A default that points at a sibling dataset is worse than a required argument.
- Mono sessions stay excluded. Moving targets (comets) stay out of every pair and reference.
- Never write to `D:\Astro-Pics`; `C:\temp\astro` is a working copy and may be amended in place.
- Post a labelled comparison image when an experiment concludes, not a path to one.

## 7. Phasing

Tracked by #846, #847.

| Phase | Deliverable | Exit |
|---|---|---|
| D0 | **DONE 2026-09-02.** Trainer in the repo with a requirements pin and no machine paths; both shipped v19d seed-2 checkpoints reproduce bit for bit, judged tensor for tensor | E0 passed |
| D1 | Injection exporter (white + warped) over retained masters; shape measured | E1 |
| D2 | H1/H2/H3 answered with three seeds per arm and a posted comparison | E2, E3 |
| D3 | Broadband transfer answered; N3 restated in the programme doc and in `N2nDenoiser`'s XML doc | E4, E5 |
| D4 | Capacity answered or retired | E6 |
| D5 | **SHIPPED 2026-09-06** (below): v2 exported, parity-pinned, LFS exemption reverted. The contract JSON asserted at load SHIPPED with #824 (below, section 5). Still open: the photometric gate | E7 |
| D6 | **SHIPPED 2026-10-01** (below): `convmapb_s2`, the first plane-conditioned graph; the runner computes the plane as the eval did, pinned by the parity fixture | E16b |

### D5, shipped 2026-09-06: `e2_wide_s2`

**Shipped as `src/TianWen.AI.Imaging/models/tianwen_denoise_osc_e2wide_s2.onnx`.** The name changed
with the weights, which is the rule `N2nDenoiser`'s doc states and the first time it was exercised: a
retrain gets a new file name, so no checkpoint can be replaced under a name someone else measured. The
v19d bytes remain one `git show` away and `TIANWEN_N2N_SEAM_MODEL_DIR` still compares two checkpoints
on one frame without touching the repo's copy.

Verified after the swap, against the COMMITTED file with no model-directory override: the seam probe
reproduces the table below exactly (cast spread 0.0188, stars 0.690 / 0.786 / 0.864 / 0.883, MAD
89 / 85 / 77 percent), the regenerated parity fixture reproduces torch to 3.87e-7 through the C# path,
and all 20 runnable `N2n*` tests pass. **The LFS exemption was reverted the same day**: the budget is
back, so `*.onnx` is an LFS object again, which is three edits and not one (the `.gitattributes` block,
`git rm --cached` + `git add`, and `*.onnx` back into `lfs-payload.list` in `dotnet.yml`, since the
publish matrix never pulls LFS and would otherwise ship a pointer stub as the model in every release
asset). `docs/todo/infra.md` carries the detail.

**One thing the regeneration exposed, about the fixture and not the model.** The parity plate
conditions the graph at sigma EXACTLY zero, on this checkpoint and on v19d alike: the runner fills a
16 px border with the channel median and the replicate pad then copies that constant across the strips
taking 192 to 256, leaving 61 percent of the tile at one value, so median minus p25 is 0. It remains a
valid parity fixture (same graph, same bytes, both languages, and the conditioning is computed inside
the graph) but it cannot exercise the sigma path, and the output/input std it prints is not a
denoising measurement. Do not repair it by adding noise to the border: median-fill is what
`N2nLinearRunner` does and pinning that is the fixture's job. Written up in `n2n_fixture.py`.

**The level prior weakened and did not vanish**, which is the H3 prediction meeting the wider pool:
cast spread 0.044 to 0.019 on the master, and on the synthetic plate the per-channel median deltas
tighten from a 0.00151 spread to 0.00072. So `RestoreLevel` stays unconditional, and its remarks now
carry both numbers.

**The evidence the decision was taken on**, exported to ONNX at parity 1.49e-7
(`C:/temp/e2/models-wide/`, the baked graph). It is not a close call on the observers that exist, and
every column below is measured on the SHIPPED path, not on tiles: the seam probe drives the real
`N2nDenoiser` over the eta Car 2026-02-20 master through the runner's own stretch, run and invert.

| through the shipped path | bright-decile cast spread | stars kept 8-15 / 15-30 / 30-100 / 100+ | noise kept R / G / B |
|---|---|---|---|
| gate1500 (v19d, shipped until 2026-09-06) | 0.044 | 0.649 / 0.700 / 0.753 / 0.724 | 90 / 89 / 78 % |
| shipped4000 (shipped until 2026-09-04) | 0.051 | 0.521 / 0.665 / 0.760 / 0.744 | 89 / 80 / 76 % |
| warped_s2 (E2's best) | 0.028 | 0.735 / 0.811 / 0.871 / 0.886 | 91 / 84 / 78 % |
| **wide_s2** (**shipped**) | **0.019** | 0.690 / 0.786 / 0.864 / 0.883 | 89 / 85 / 77 % |

Against what it replaced it is better on every axis measured and worse on none: the least colour
cast of the four, more of every star bucket kept, the same noise removed on that master, and on the
Gaia split it buys the same quiet far more cheaply -- at 10 percent removed on eval4b it spends 1.0 of
the extended column against gate1500's 6.3, and on the two low-plane fields it removes 17.0 percent at
a spend of 2.8 against gate1500's 18.3 at 16.6. Against warped_s2 it trades a little star amplitude
(0.690 against 0.735 in the faintest bucket) for the thing warped cannot do at all: 17.0 percent of the
noise on the low-plane fields where warped_s2 removes 2.8.

**Two caveats travel with it, and shipping does not retire either.** It is one seed of three, and the
arm's seed spread is real: shipping the gate pick is the established practice (gate1500 was one), and
s2 is the one seed the gate selected. What that does NOT mean is that the other two are worse models
-- see section 8, where reading the trajectories showed all three seeds met the structure criteria at
every probe and only s2 also cleared the absolute noise bar. And the cast and star numbers are ONE
frame; the eval columns are four observers.

**A third, raised by the pool change and NOT measured.** v19d trained on real SUB pairs, whose
conditioning plane runs far above a master's; every arm since E1 trains on injected draws capped at
3x a master's own noise, so the shipped model's training plane tops out around 2.5 where v19d's did
not. The deployed job is masters and that is what every column above measures, but if anyone points
this at a single sub it is out of range on the high side, exactly as v19d was on the low side. One
measurement would settle it and none has been taken.

### D6, shipped 2026-10-01: `convmapb_s2`

**Shipped as `src/TianWen.AI.Imaging/models/tianwen_denoise_osc_convmapb_s2.onnx`**, replacing
`e2_wide_s2` under a new name by the same rule. The owner's decision (2026-09-30), on E16b's result (run log,
"E16b's result"): the first model in the campaign that cleans a bright level, keeps a crowded field, and does
not smooth. **The seed is the one nearest the arm's mean on the two registered primary measures** (the
finest-band error left at 0.45-0.60 and at 0.60 and up: s2 0.743 / 0.862 against the mean 0.745 / 0.849), not
the best of four, so the arm's published numbers describe what ships; s0 was the near alternative (0.743 /
0.830, less sky error). The checkpoint is the scored one, `bb_e16barm_s2.pt`.

**It is the first plane-conditioned graph, so the runner computes the plane.** `n2n_export.py` exports a
`--cond-map` checkpoint as `mapped` (inputs `image` [N,3,256,256] and `plane` [N,1,256,256], the tile fixed
because the plane's low-passes see its edges; parity against torch 1.49e-7 on 16 eval tiles with their stored
planes, `training/denoise/tianwen_denoise_osc_convmapb_s2_export.json`). `N2nDenoiser` picks the path by the
graph's inputs (`OnnxIoNames.IsImagePlusPlane`), and `N2nLinearRunner` makes the plane as the eval's planes
were made: one calibration per channel from the frame itself (`FrameNoise`, through the runner's own stretch),
then each chunk's plane from the very tile the net is fed (`ChunkPlane`, `StretchedNoise.Plane` at depth 1).

Verified through the committed file:

- **The parity fixture pins the plane as well as the path.** `n2n_fixture.py` takes the plate's calibration
  from C# (`--plane-calibration`, what `ThePlatesNoiseIsTheFixtures` prints and pins to 1e-9; the estimator is
  never ported) and ports only the plane's formula, at the identity stretch the plate is fed with. The runner's
  chunk plane matches it to 7.0e-7 relative at every lattice point (`TheChunkPlaneIsTheFixtures`), and the whole
  C# path reproduces torch to 4.2e-7 on the sampled pixels (`TheWholePipelineReproducesTorch`).
- **A linear frame still takes the exporter's stretch** (the H0 pin), now on a starless plate: the runner and
  the by-hand stretch agree to 6.1e-8 mean and 1.2e-6 worst against a denoise that moves the sky 4.3e-5. The
  25-star plate it used before cannot pin that identity for a plane graph (below).
- **The seam probe on a real master** (eta Car 2026-02-20 from the full store, 3066 x 3108, 289 chunks, 33 s):
  the median seam step is 1.2x the local structure (1x is invisible), and the per-chunk level restore moves a
  chunk by a median 8.1e-4 on a level of 0.25 (the previous model's 0.0029 on the seam master).

**A pre-stretched input is outside what was measured.** The plane rests on the frame's noise model, which the
runner builds from the LINEAR frame through its own stretch. A frame the auto-detect finds already stretched
(an enhanced or GHS-stretched master) is fed as it came and gets the identity stretch, so its noise model grows
with the stretched level, which no training plane did. The two agree on a flat sky and part where a star or a
bright structure lifts the level (on a 25-star linear plate they differed by a third of what the denoise moves
the sky). The deployed job is linear masters, where this does not arise.

**The LFS object waited for the metering reset.** CI's test jobs pull the one new `.onnx` as an LFS delta (the
`.git/lfs` caches restore the rest, `restore-keys` on every step), and the month's LFS budget was not to be
spent on the last day of September, so the branch was prepared on 2026-09-30 and pushed and merged on
2026-10-01. The release payload needs no edit: `lfs-payload.list` is generated from `APP_LFS_INCLUDE`'s globs,
`*.onnx` among them.

## 8. Open questions

Tracked by #847.

- **ANSWERED 2026-09-06, and not the way it was asked. "N of 3 seeds failed the gate" is not a fact
  about an arm.** The question above proposed re-deriving 0.82x per plane bucket, on the theory that
  it had been calibrated on the wrong population. Reading the three arms' full trajectories off disk
  (`C:/temp/e2/wide.log`, `e2.log`; 40 probes per seed, so this cost no GPU) says the axis is the
  criteria's SHAPE, not the plane:

  | arm | probes meeting spurious + faint | probes meeting all three | min noise reached |
  |---|---|---|---|
  | wide s0 / s1 / s2 | 40/40, 40/40, 40/40 | 0, 0, 20 | 0.860 / 0.880 / 0.750 |
  | white s0 / s1 / s2 | 25/40, 11/40, 37/40 | 0, 0, 0 | 0.850 / 0.740 / 0.830 |

  **The WIDE seeds never fabricate and never flatten; they simply do not denoise this val hard
  enough to clear an absolute noise bar. The arm they were being compared against violates the
  structure criteria on most of its probes and reaches a lower noise where it does not.** Same gate,
  opposite failure. Pairing a floor on structure with an absolute ceiling on noise says "be at least
  this aggressive while never being too destructive", which systematically prefers the aggressive
  model and rejects the gentle-and-clean one. **The code already said not to read it as an arm-level
  bar** (the note beside the criteria: it "orders steps within one run on one session, which is its
  actual job, and never a portable claim about a checkpoint's purity"), and the D5 write-up leaned on
  it anyway. Do not re-tune the number on one field.

  What DID need fixing is narrower and is done: **the no-pass fallback discarded a strictly better
  checkpoint.** It saved the FINAL weights, so WIDE seed 1 shipped step 4000 when its step 2200 read
  the same 0.880x noise with faint amplitude 0.82 against 0.76 and 14.6 under the spurious floor
  against 23.8. `n2n_smoke.py` now tracks the best-by-noise probe among those meeting the STRUCTURE
  criteria, saves it as `<out>_bestprobe.pt` when nothing passes (for audit, never as the output, so
  "saving the final weights and saying so" still holds), and names which criterion blocked the run,
  because "only noise failed" and "structure failed" mean opposite things. Exercised on the wide
  cache before being written up.
- **How much of 3b's real-frame shortfall was the runner?** Answered by E0.5 (section 9): the
  whole of the gap between the verbatim path and the k = 124 peak, plus a 30 percent flat star
  suppression 3b never measured. The 3b k = 124 row stands as measured; its k = 1 row describes the
  retired path. What remains at master depth is the Python-side gap (H1).
- **What does the injector do about hot pixels and cosmic rays?** A rejecting integrator removes them
  from the master; a sub carries them. Injecting them (salt at the session's hot-pixel rate from the
  dark) is what makes the synthetic sub-depth input honest; omitting them is what makes the model
  ignore them. Decide after E2 shows whether sub-depth performance trails.
- **Reference sharpness for the S arms:** drizzled masters are sharper (red -22 percent) and the
  strategy is mixed 33 drizzle / 7 staged inside the 3 nm group; whether the model should see both or
  one is a confound to state per arm.
- **How many broadband nights are enough** to say anything about H4 step 2 with two SV545 sessions
  in hand? Probably none; step 2 is a pilot until a third broadband night exists.
- ~~**Does `RestoreLevel` really absorb the magenta cast, or only its background?**~~ Answered
  2026-09-05 (run log, "the conditioning range over the whole pool"): only its background. Through the
  shipped path on the eta Car master, the top brightness decile with star cores cut out comes out
  0.996 / 0.952 / 0.972 per channel for gate1500 (spread 0.044) and 1.027 / 0.976 / 0.985 for
  shipped4000 (0.051), a magenta-ward GAIN a per-chunk offset cannot touch; warped_s2 reads 0.028.
  With star cores left in the statistic read 0.195, four times the truth: star peaks are attenuated
  by a channel-dependent amount and that is not a colour.
- ~~**Is the "unreconciled" residual correlation the cast seen twice?**~~ Answered 2026-09-05, yes:
  on the 8 px high-passed removed component gate1500's 0.691 is 0.265, shipped4000's 0.354 is 0.216
  and warped_s2's 0.388 is 0.263. The 0.34 gap between the checkpoints is 0.05 without the smooth
  term; the column is printed beside the raw one now (`n2n_metrics.py`, "resid hp").
- ~~**Is Horsehead's unmatched 87 percent nebulosity or sub-BP16 stars?**~~ Answered 2026-09-05 (run
  log, "the depth of the catalogue was the depth of the pool, not of the field"): 50 points of it were
  stars between BP 16 and 21, 31 points nebulosity, and the same cut had been hiding two thirds of the
  Statue of Liberty's stars. The split now takes a per-session cap and reports extended peaks apart.
- **What range should the conditioning plane be trained over, and how is it covered?** Arm X (run
  log 2026-09-05) fell off the low edge of its range and amplified; the E2 injected inputs share a
  0.23 floor that Horsehead (0.09) and the Statue (0.17) sit under, and warped_s2 removes 2.8 percent
  there against 20 pooled. The E2 range was derived from each session's master depth and still misses
  these fields, so the deployed plane is a per-field measurement, not a function of depth. Options:
  draw the injected depth down to the pool's measured plane minimum rather than half the session's
  own depth; widen the pool until the range is covered, as v19d's happened to be (a Pleiades session's
  halves at 0.09 are why gate1500 acts there); condition on nothing and let the net read the noise
  from the tile; or accept the floor and state which fields the model is not for. Answer
  with `condprobe.py` over the next cache before its first seed, not after.

### Bright pixels on a starless plate are thrown to the ceiling

Found 2026-10-20 on the Tarantula master of 2026-10-17 (SV605CC), through the registered N2N exactly as the enhance
pipeline hands it a starless plate: three adjacent green pixels at 0.29 to 0.39, the remains of a core the star remover
left, came out at 1.007, on a plate whose brightest pixel is 0.585 (7 channel-pixels raised by more than 0.1, 4 above
the plate's peak; on the PixInsight-order plate of the same master 1 and 3; NoiseX on the same plate raises none).
Everywhere else `image denoise` and the pipeline agree to about 1e-8: the verb divides the set by its brightest value
first, which only moves where the ceiling lands (0.592 there). The likely mechanism is H0's bright-end note with the
other sign, a stretched-domain overshoot near 1 that the inverse MTF turns into a jump to the ceiling.
[#1708](https://github.com/SharpAstro/tianwen/issues/1708).

**Confirmed 2026-12-05, and bounded.** `N2nBrightPixelProbe` (opt-in, `TIANWEN_N2N_BRIGHT_FITS`) runs the shipped model on
a starless plate as the pipeline hands it over, lists the pixels it raises furthest with their value in the stretched
domain, the net's raw output there and the inverse stretch's slope, and counts every pixel's move in units of its own
noise (the runner's calibration at the pixel's input level). On four starless plates (StarXTerminator, no denoise):

- **The held-out eta Car master of 2026-02-20 reproduces it:** 13 channel-pixels raised by more than 0.1 and the output
  peaking at 1.0 on a plate whose peak is 0.347. The worst went from 0.132 to 1.0, 9,812 times its own noise: it sat at
  0.998 stretched, the net answered 0.9998 to 1.0017, and the inverse stretch, steep there (slope 57 to 162), sends
  anything at 1 to the ceiling. V1045 Ori raised 96 by more than 0.1; the Tarantula's plate rebuilt the same way (SPCC
  white balance 0.411 / 1.000 / 1.476 applied, peak 0.41) none by 0.1, but its furthest moves are the issue's pixels, (1460, 1504) and the green group near
  (1575, 820), at 0.975 to 0.995 stretched, 145 to 544 times their noise.
- **Where large moves sit:** 99.9 percent of moves are under 6 times a pixel's noise. Above 32 times, no pixel under 0.5
  stretched moved on eta Car, V1045 Ori or the Tarantula; every such move sat in the top tenth of the stretched range,
  plus 80 pixels in one frame corner of the Horsehead. Above 32 they number 1 to 5 in 100,000. (Read at one view on
  StarXTerminator's plates. At four views, 2026-12-07, its plates hold a few outside the top tenth too: on the Lagoon the
  one under 0.5 is a pixel on the image's left edge, (0, 234) at stretched 0.000, raised 47 sigma, whose coverage the
  autocropped master does not record, and 4 at 0.87 to 0.90 are lowered 48 to 64 sigma; on V1045 Ori 1 at 0.65 is
  lowered 34. The thin-covered border of eta Car's TianWen plates breaks it too, below.)

**The fix, `N2nLinearRunner.MaxMoveInSigmas`:** the output is held within 32 times each pixel's own noise, either way, in
linear units, before the blend. A denoiser that removes noise moves a pixel by about that noise, so the bound leaves the
sky alone and catches only the steep top of the stretch (and the corner). With it the eta Car plate's output peaks at
0.345 and V1045 Ori's at 1.392 against its input's 1.429, none raised by 0.1; the runner logs how many pixels it held.
Training the overshoot out stays open as #2652, since the bound treats the symptom at the one place it can do harm.

**What makes the move, measured 2026-12-07 (#2652): two things, and neither is the star remover's remains.** On the twelve
starless plates (StarXTerminator, R7 and R9c on eta Car 2026-02-20, V1045 Ori 2026-01-18, the Tarantula 2026-10-17 and the
L-Quad Lagoon 2026-07-06), four views and no bound, `N2nBrightPixelProbe.CompareTheLevelRestoresAtTheTop` counts 7,309
channel-pixels moved over 32 times their own noise, 7,096 of them at 0.97 stretched and up.

- **The runner's level restore makes four fifths of them.** `RestoreLevel` adds each chunk's median offset (0.4e-3 to
  2.2e-3 stretched on eta Car's and V1045 Ori's tiles) to every pixel of the chunk in the stretched domain, where at 0.997
  the inverse multiplies it 30 to 160 times. Put back as one linear pedestal instead (`N2nLevelRestore.Pedestal`, here in
  its first-order form: the offset times the stretch's slope at the pixel over its slope at the median) the count is 1,580, and with no
  restore at all 1,565; on V1045 Ori's large clipped region it falls from 1,522-2,282 to 141-253 per plate. The sky moves
  by 0.002 to 0.006 of a pixel's own noise against the shipped restore (no restore at all: 0.07 to 0.11). No training can
  remove this share: it is added after the net. (These pedestal counts are a first-order form that read the slope off the
  noisy source pixel; `Pedestal` is now the exact one, the medians' difference added in linear, and E18a measures it.
  Adopted as the default at the owner's word, 2026-12-07: E18a, "Adopted".)
- **The rest is the net's, and it is told the wrong noise there.** The plane states the noise at a LOW-PASSED level (2 px,
  then the plane at 4 px), so at a compact core it states the surroundings' stretched noise: at eta Car's core 219 to 374
  times the core's own, at the Lagoon's 128 to 224 times. The net moves the core by 1 to 7.5 of the sigmas it is told, which
  is ordinary denoising in its own units and up to 11,000 of the core's own. On E16b's eval tiles (`n2n-e2-eval4b-rfpcb`,
  the master fed as itself, CPU) no channel-pixel of 39.6 M moves over 32 plane sigma, while over 32 OWN sigma
  (`n2n_smoke.own_noise`) 3.5 percent of the pixels at 0.97 to 0.99 and 24 percent at 0.99 and up do (83 to 94 percent on
  the other eval caches), and under 0.9 at most 2 in 22 M. The whole eta Car master does it as the plate does: its blue
  core goes from 0.99756 to 0.99978 stretched on its own eval tile, two plane sigma and 11 times in linear. The stretched L2
  cannot see it: the pixels at 0.97 and up are 5.2e-4 of the eval's pixels and 3.3e-5 of its squared error.

What the four candidates came to: (1) **rare training pixels at the top**: they exist (a few in 10,000) and the net makes
the move on whole masters too, so rarity is part of why the loss ignores them, not a missing range; (2) **the stretched
loss**: confirmed, with the low-passed plane as its partner; (3) **outputs above 1**: 25 of the eval's 6,846 top pixels,
and eta Car's worst single-view answer is 0.99954 for an input of 0.99696, already four times its linear value, so the
ceiling decides only where the worst land; (4) **no headroom**: refuted. At the balances linear masters take, the stretch
is about s = x / (x + 3 median), so a core's place is set by its ratio to the sky (eta Car's 600 to 1 puts it at 0.9975)
and the ceiling enters only as a factor (1 - x), 12 percent of (1 - s) at eta Car's core: rescaling for headroom moves
nothing. One constraint for any training fix: the tiles are fp16, whose step at the top (4.9e-4) is 0.1 to 0.3 of the plane
but 100 to 300 of the core's own sigma, so a draw and its truth hold the same fp16 value there and a pair can teach "no
move", never "the right move under one step". E18 below is the training arm; the pedestal restore is the runner's half.

**The bound's noise from coverage (#2652 item 2).** `N2nLinearRunner.CoverageNoiseScales`: where the master's coverage
plane is handed in (`N2nDenoiser.EnhanceAsync(input, strength, coverage, ct)`), each pixel's noise is the frame's times
sqrt(reference / coverage), the reference the upper quartile of the covered pixels' coverage (the calibration reads the
quietest quarter of the blocks), never under 1. On eta Car 2026-02-20 (coverage 1 or 3 frames of 54 at the frame's edge,
scale up to 7.35), the moves under 0.5 stretched over 32 times the frame's noise, all raised and 1 to 4 px from the canvas
ring, fall from 54 to 0 on R9c's plate and 46 to 0 on R7's; over 8 times, from 17,194 to 26, 12,225 to 22 and
StarXTerminator's 25,666 to 0. Pinned by `N2nNoiseBoundTests` and, through the model, `TheBoundFollowsTheMastersCoverage`.
**The plumbing (2026-12-07):** `SharpenRequest.Coverage` carries the plane; both denoise steps hand it to every pass
(`NarrowbandCombination.DenoisePassesAsync`), which gives it to `IDenoiseEnhancer.EnhanceWithCoverageAsync` where it lies on
the plate's grid (a default method that ignores it, so NoiseXTerminator and every fake are unchanged; `DeferredEnhancer`
forwards it; the N2N denoiser reads it). Hosts: `image sharpen` reads the sidecar beside its input when it is on the input's
grid; `stack --enhance` hands the stacker's own plane (`IntegrationResult.Coverage`, the master's grid); the workbench's
enhance reads its input's plane (`OperationInput.ReadCoverage`: a file's sidecar, a crop step writing its cropped sidecars
beside its output, or a crop derived in memory cutting its source's plane by the same rectangle), and its `Version` is 4,
so no stored enhance is reused; the hosted enhance (`HostedImageEnhancer`) and the GUI's (`EnhanceActions`, cut by its
crop) read the sidecar beside the file. One rule for the file hosts: `SharpenCoverage.For` (the sidecar, cut as the input
was, only on the input's grid). The stand-alone denoise (`image denoise` and the Deep sky template's denoise step,
`DenoiseOperation`, `Version` 3) reads each member's plane the same way and hands each plane its own; a denoise after a
gradient or star-removal step finds no sidecar beside its input and runs without one. `image denoise --colour` and
`image combine` (`ColourComposition`) do not read one: their colour image is built from planes of several masters, which
need not share a grid or a coverage.

**Which remover's plate: mostly none of them is the cause (2026-12-07).** #2652 named "the star remover's leftovers on
real starless plates" as candidate training cells. To test it, the shipped denoiser (four views since E17) was run on
each remover's plate of four masters with the bound off (`TIANWEN_N2N_BRIGHT_BOUND=off`, added to the probe for this):
R9c's and R7's plates (`image sharpen --no-recombine --no-denoise --ai-backend tianwen`, one build each, the same
steps), and StarXTerminator's (the plates above, and the L-Quad Lagoon's made the same way). eta Car 2026-02-20 and
V1045 Ori 2026-01-18 are in both TianWen removers' training lists; the Tarantula of 2026-10-17 and the L-Quad Lagoon of
2026-07-06 are in neither. The two lines apply the same SPCC white balance where they apply one (the Tarantula and the
Lagoon); SCNR acts on the star layer only; what differs on the starless plate besides the remover is
BlurXTerminator's deblur, which runs before StarXTerminator and not on the TianWen line. Every count is of
channel-pixels.

| plate | raised by more than 0.1 | moves over 32 sigma, per 100,000 | of them at stretched input 0.97 or above |
|---|---|---|---|
| eta Car: StarXTerminator / R7 / R9c | 15 / 14 / 14 | 0.40 / 0.52 / 0.54 | 102 of 113 / 97 of 147 / 95 of 153 |
| V1045 Ori | 79 / 139 / 138 | 4.83 / 7.24 / 7.07 | 1,521 of 1,522 / all 2,282 / all 2,228 |
| Tarantula | 0 / 0 / 0 | 0.40 / 0.69 / 0.54 | 75 of 107 / 183 of 186 / 143 of 145 |
| L-Quad Lagoon | 8 / 0 / 0 | 0.51 / 0.57 / 0.53 | 80 of 135 / 149 of 150 / 141 of 141 |

The 15 and 79 raised by more than 0.1 on StarXTerminator's eta Car and V1045 Ori plates are the 13 and 96 above on the
same plates: the 2026-12-05 probe ran the net at one view, before E17's four views were adopted.

Where every over-32 move sits: the probe wrote each plate's moves as a map (`TIANWEN_N2N_BRIGHT_MAP`), and the moves
were grouped into objects (8-connected after growing each by 2 px) and matched across the three removers' plates of a
master (`maps_read.py`).

- **V1045 Ori: one core.** Every move on R7's and R9c's plates, and 1,508 of StarXTerminator's 1,522, sit in one
  object, the clipped core at about (1774, 2313), 47 by 50 px, stretched input 0.99.
- **eta Car: eta Carinae and the Keyhole's knots.** StarXTerminator's 110 of 113 sit in objects all three plates
  share: eta Carinae itself (about (1461, 1412); on R7's and R9c's plates the very same values, 0.09 to 0.12 thrown to
  1.0, because core protection puts the input back; 60 channel-pixels) and seven smaller groups round it at 0.97 to
  0.99 (14, 9, 8, 8, 7, 3 and 1). R7's other 46 and R9c's
  other 54 are the moves under 0.5 stretched (below).
- **The Tarantula: its core,** round (1461, 1510): all 186 of R7's, 141 of R9c's 145 (the other 4 on R7's plate too)
  and 73 of StarXTerminator's 107. StarXTerminator's plate adds objects of its own, 22 channel-pixels at (1575, 821),
  the green group the 2026-12-05 probe listed.
- **The L-Quad Lagoon: its core, and one spot on StarXTerminator's plate.** All of R7's 150 and R9c's 141 sit in
  objects all three plates share, round (1477, 1505) and (1485, 1534). StarXTerminator's plate holds 60 of its 135 in
  objects of its own, 32 at (1220, 2289), 0.41 thrown to 1.008 (5,260 sigma), the source of its 8 raised by more than
  0.1; no TianWen plate has it.

So on R7's and R9c's plates every over-32 move above 0.5 stretched sits on a bright clipped core that the other
removers' plates hold too, and R9c's counts are R7's within 6 % on three masters (eta Car +4 %, V1045 Ori -2 %, the
Lagoon -6 %) and 22 % under on the Tarantula (145 against 186). On StarXTerminator's plates the remover does add to
it, where it (after BlurXTerminator's deblur) leaves a bright compact spot: on the Lagoon and the Tarantula here. The
training cells #2652 needs are cores at the top of the range first, a compact bright spot second, a faint leftover not
at all.

- **The moves under 0.5 stretched, eta Car's R7 and R9c plates: the stack's thin border.** All 46 and 54 are raised,
  in green, at 0.1 to 0.4 of the plate's sky, 1 to 4 px from the canvas ring (3 to 7 px from the image's border), where
  the master's coverage plane reads 1 or 3 of its 54 frames: 1 for 21 channel-pixels on each plate, 3 for the other 25
  (R7) and 33 (R9c). The frame noise the bound uses under-reads the local noise there by sqrt(54 / coverage), 7.3 at 1
  and 4.2 at 3, so these lifts toward the sky of 32 to 53 frame sigma are about 4 to 13 local sigma (4.4 to 5.9 at
  coverage 1, 7.6 to 12.6 at coverage 3; `border_check.py`), which the bound now holds back. That breaks the premise above ("above 32 times, no pixel under 0.5 stretched moved"), which was read on
  StarXTerminator's plates only, at the thin-covered border of the plates the TianWen line hands the denoiser (what a
  host without RC-Astro gets); away from the border it holds on these plates too. It is the Horsehead corner's case and
  #2652's second item, the bound's noise from coverage, which the investigator below takes on.
- The plates, the probe's output, the maps and their readings (`probe_read.py`, `maps_read.py`, `border_check.py`) are
  scratch, `C:/temp/e2/n2n-r9c/`.
- **What follows.** The owner, the same day, asked for the known faults to be taught out rather than checked after: an
  investigator worked on #2652's training change (what the training tiles show of the top of the range, a loss in linear
  units there, headroom in the stretch) and on its second item, the bound's noise from coverage. The training arm, E18,
  was registered and launched the same day as #2673, and read that evening: killed ("E18's result" below).

## 9. Run log

### E0.5, 2026-09-02: H0 on the seam-report master

`N2nSeamProbe.ReportInputRescaleResponseOnARealMaster` on
`163x150s Bubble Nebula SV220.fit.fz` (3840 x 2160 x 3, input
medians 0.0019 / 0.0019 / 0.0020, MADs 1.9e-4 / 9.5e-5 / 9.7e-5, trainer sigma 8.09e-5, honest
k = 123.6), one process, the verbatim runner, overlap 64. The stretch arm is the exporter's
`ApplyInputStretch` around the runner (stretched medians 0.2500 on every channel) followed by
`MtfUnstretch`; every arm is scored on a linear-units plane. Stars: 3,396 input-luminance peaks at
or above 8 darkest-half MADs over a 21 x 21 ring, 1,355 / 872 / 714 / 455 in the SNR buckets 8-15 /
15-30 / 30-100 / 100+. The level-restore column is the median and max |offset| over the 756
(channel, chunk) pairs in the units the net saw; the k rows are in k-scaled units.

| arm | MAD kept R/G/B | adjacent-diff MAD kept | seams median (loud/38) | bg movers >10 MAD /Mpx | level-restore median / max | amp kept 8-15 / 15-30 / 30-100 / 100+ | detect 8-15 |
|---|---|---|---|---|---|---|---|
| **stretch** (ships now) | **87 / 77 / 64 %** | 61 / 81 / 73 % | 0.9 / 0.9 / 1.0 (3 / 7 / 2) | 0 / 0 / 0 | **0.0029 / 0.046** on a level of 0.25 | **0.732 / 0.854 / 0.927 / 0.933** | 98 % |
| k = 1, verbatim (retired) | 90 / 91 / 83 % | 82 / 92 / 90 % | 0.8 / 1.0 / 1.2 (6 / 6 / 6) | 0 / 0 / 1 | **0.074 / 0.117** on a sky of 0.0019 | **0.713 / 0.696 / 0.694 / 0.697** | 100 % |
| k = 8 | 91 / 91 / 83 % | 81 / 91 / 89 % | 0.8 / 1.1 / 1.0 (4 / 8 / 9) | 0 / 0 / 2 | 0.076 / 0.111 | 0.699 / 0.685 / 0.683 / 0.672 | 100 % |
| k = 62 | 89 / 88 / 69 % | 69 / 87 / 78 % | 0.9 / 0.8 / 1.0 (1 / 3 / 3) | 0 / 0 / 0 | 0.060 / 0.081 | 0.531 / 0.510 / 0.472 / 0.887 | 82 % |
| k = 124 (3b's peak) | 86 / 77 / 60 % | 61 / 81 / 71 % | 1.0 / 0.7 / 0.9 (1 / 3 / 3) | 0 / 0 / 0 | 0.0043 / 0.058 | 0.656 / 0.843 / 0.947 / 0.983 | 94 % |
| k = 247 | 93 / 91 / 84 % | 80 / 90 / 85 % | 1.0 / 0.8 / 1.0 (1 / 3 / 3) | 0 / 0 / 0 | 0.022 / 0.087 | 0.944 / 0.975 / 0.990 / 0.991 | 100 % |

Readings, in order of weight:

1. **The stretch lands on the rescale's peak for noise and beats it where it matters for stars.**
   Same MAD removal as k = 124 within 4 points, 0.08 more faint-star amplitude kept at SNR 8-15,
   equal at 15-30, and 0.02 / 0.05 less at 30-100 / 100+. The bright-end loss is the inverse MTF
   steepening toward saturation, which the AI4 NAFNets share; it is a property of stretched-domain
   inference, not of this net, and every later arm's star column has to be read in linear units.
2. **The verbatim path's defect was photometric, not a weak denoise.** It cut every star's peak by
   30 percent at every SNR while removing a tenth of the noise, and its per-chunk level drag was 39
   times the sky. Neither number existed before this run: the probe had no star column and the runner
   did not report its offsets. Both do now (`N2nRunResult.LevelOffsetMedianAbs` / `MaxAbs` are in the
   denoiser's log line).
3. **The k rows are one family.** Amplitude kept walks from 0.70 (k = 1, 8) through 0.47 to 0.53
   (k = 62) to the 0.66 / 0.84 / 0.95 / 0.98 profile at k = 124 and 0.94 to 0.99 at k = 247, where
   the net barely acts. The conditioning plane interpolates along the level axis, as 3b read it, and
   the honest k is the one place the rescale is competitive; the stretch reaches the same place
   without a hand-picked scale.
4. **After the fix the scale is gone as a variable.** Re-run with the runner stretching for itself:
   k = 1 equals the probe-side stretch arm to 0.000; k = 8 and k = 62 (medians 0.015 and 0.118, both
   under the 0.125 auto-detect) route through the stretch too and agree with k = 1 on every column
   to within 0.01; k = 124 and 247 (medians above the threshold) are fed as they are and reproduce
   their rows above exactly.
5. **Cost.** The stretch adds 1.2 s and the inverse plus blend 0.34 s to a 4.3 s run on this frame
   (CPU), 5.9 s total at 4.2 Mp/s.

Artifacts: `scratchpad/h0/before.log`, `before-telemetry.log`, `after.log`, crops under
`h0/before/` and `h0/after/` (`rescale-stretch.png`, `rescale-k*.png`, `rescale-input.png`, channel 1,
896 x 384 at y = 1200, ticks at every seam). The crops are session scratch, not committed.

### E2, 2026-09-03: H1 and H3 on the injection arms, against a matched control

Six checkpoints of this campaign (S-white s0-2, and a matched N2N control s0-2) plus the three v19d
controls, all scored in ONE run of `n2n_halfscore.py` on the `eval4` cache: 192 val cells carrying a
half-master pair, 56,216 master-detected stars, four held-out observers. Scoring the old numbers
again rather than quoting them is deliberate; a table assembled from two runs of two versions of a
script is not a comparison.

**The matched control is new and it earned its keep immediately.** The v19d controls were trained on
the DARKSCALED pool and these arms on ORGANIZED, so any difference between them confounds the regime
under test with the pool draw, and v24 had already measured that draw carrying more variance than
most effects chased here. The control arm is N2N on the SAME pool, the SAME eight sessions, the SAME
cells and the SAME recipe, differing only in `--mix-avg` where the arms have `--synthetic`. It landed
a WORSE trade than v19d at every strength, so comparing the arms against v19d alone would have
flattered them.

#### The reading that was about to be wrong

Exchange rate (amplitude spent per unit of noise removed) put white at 1.54 to 1.75 and the controls
at 1.39 to 1.93: overlap, which reads as H1's kill. The conclusion was right and the reason was not.
The arms were not doing the same amount of work (white removes 6 to 13 percent of the noise, the
controls 18 to 35), and within BOTH control families the rate gets BETTER the harder the model
denoises (control 1.93 to 1.57, v19d 1.67 to 0.90). A rate that varies with intensity ranks the
intensities. `--blend` fixes it: blending an output back toward its input walks each model down its
own curve, which is verbatim what the shipped runner's strength dial does, so every model has a value
at the same noise removed.

#### At matched noise removed

Amplitude spent / colour cast, both at that strength. Lower is better on each.

| model | at 4 % removed | at 6 % | at 10 % | max reach |
|---|---|---|---|---|
| white s0 / s1 / s2 | 6.3 / 1.0 · 5.7 / 0.5 · 5.5 / 1.9 | - · 8.9 / 0.8 · 8.5 / 2.9 | - · 15.4 / 1.5 · 15.3 / 5.3 | 5.9 / 12.8 / 10.1 % |
| control s0 / s1 / s2 | 6.3 / 1.0 · 5.5 / 1.0 · 4.9 / 1.1 | 9.7 / 1.6 · 8.2 / 1.5 · 7.4 / 1.7 | 16.8 / 2.7 · 14.1 / 2.6 · 12.5 / 2.9 | 21.8 / 31.8 / 35.2 % |
| v19d s0 / s1 / s2 | 5.4 / 1.4 · 4.4 / 2.1 · 3.2 / 1.5 | 8.3 / 2.1 · 6.8 / 3.2 · 4.9 / 2.3 | 14.7 / 3.7 · 11.9 / 5.5 · 8.4 / 3.9 | 18.0 / 21.9 / 25.8 % |

#### One more confound: the controls were CHOSEN and the arms were not

The table above is not like for like. All three v19d checkpoints are gate-selected mid-schedule
(steps 2200, 900, 1500) and control s0 at step 3100, while every white checkpoint is final weights
because no probe passed every gate. A selected checkpoint is picked to be good; an unselected one is
wherever the schedule ended. Re-scored with every family at FINAL weights, at 10 percent removed:

| family | s0 | s1 | s2 |
|---|---|---|---|
| white (final, as before) | - | 15.4 | 15.3 |
| control, final | 17.5 | 14.1 | 12.5 |
| v19d, final | 13.7 | 14.2 | 13.9 |
| v19d, gate-selected (the row above's source) | 14.7 | 11.9 | **8.4** |

**The gate is doing real work, and it is not the regime.** v19d's three finals converge to 13.7 to
14.2 where its gate-selected checkpoints span 8.4 to 14.7: the 8.4 that made v19d look dominant is
selection, not training. This is incidental evidence that the gate earns its keep, and it is exactly
the kind of difference that a table assembled without asking how each checkpoint was chosen reports
as a regime effect.

**H1: KILLED for S-white, on the "do not separate" clause rather than by trailing.** Like for like at
final weights, white (15.3 to 15.4 at 10 percent removed) sits inside the matched control's band
(12.5 to 17.5) and just above v19d's tight one (13.7 to 14.2). That is well short of the predicted
+0.03 improvement and is the pre-registered kill. **One asymmetry survives selection and is not a
tie:** white cannot reach past 12.8 percent noise removal even at full strength, where the control
families reach 21 to 35. The supervised arm is not trading worse so much as it is weaker, which is a
different failure and points at a different suspect.

**H3: NOT SUPPORTED, and the way it failed is the finding.** Per-channel level bias at each model's
own full strength separated the arms cleanly and with no overlap across three seeds each: cast (the
max-minus-min differential across R, G and B, in units of the raw half's noise) read 1.67 / 1.98 /
5.37 for white against 6.78 to 12.24 for the control and 7.41 to 13.86 for v19d, with every N2N model
pushing blue up by 5.5 to 12.9. It is the same confound. Matched at 10 percent removed the same nine
models overlap (white 1.5 and 5.3, control 2.6 to 2.9, v19d 3.7 to 5.5) and the worst of all nine is a
white seed. At final weights it goes mildly the other way: v19d reads 1.8 to 2.4 at 10 percent removed
against white's 1.5 and 5.3. The level prior is a property of the strength, not of the training regime,
and the direction that remains is not the predicted one. The bias table
stays in the script because the per-channel breakdown shows the direction, but it now says on its face
that it is not a ranking.

#### What the 1:1 comparison showed that no column did

`compare-e2-h1.png` (raw half A, white s1, control s2, v19d s2, half B, master; one stretch per row
taken from the raw column; 1:1, no resample). White s1 is nearly indistinguishable from its input.
Both N2N models visibly quiet the background and thin the faint stars, and in the green-cast cell both
pull the sky toward neutral grey while white keeps the cast. That last observation is what prompted
measuring level bias at all, and then measuring it at matched strength, which is what turned it from a
finding into an artefact. The image is what raised the question; it is not what answered it.

#### H2, with the warped arm in

The two arms are a clean one-variable contrast, verified rather than assumed: identical export seed, so
48,960 rows each with identical keys, **zero** rows differing in drawn depth or in seed, and `Shape`
the only field that differs; then identical prepared caches (600 cells, same keys, same splits). All
three warped seeds failed the gate exactly as all three white seeds did, so both arms are final
weights and there is no selection asymmetry between them either.

| amplitude spent at | 4 % | 6 % | 10 % | max reach |
|---|---|---|---|---|
| white s0 / s1 / s2 | 6.3 / 5.7 / 5.5 | - / 8.9 / 8.6 | - / 15.5 / 15.3 | 5.9 / 12.8 / 10.1 % |
| warped s0 / s1 / s2 | 6.2 / 5.8 / 4.4 | 9.5 / 8.9 / 6.7 | 16.6 / 14.9 / 11.5 | 10.3 / 19.7 / 15.8 % |
| control, final | 6.6 / 5.5 / 4.9 | 10.1 / 8.3 / 7.4 | 17.5 / 14.2 / 12.5 | 21.0 / 31.8 / 35.2 % |
| v19d, final | 5.3 / 5.5 / 5.4 | 7.9 / 8.3 / 8.1 | 13.7 / 14.3 / 13.9 | 24.5 / 28.7 / 26.6 % |

**H2: KILLED.** Warped beats white by about 1.1 points of amplitude at 10 percent removed against a
predicted 2 or more, and `warped_s0` is worse than both white seeds. The arms overlap across three
seeds, which is the pre-registered kill.

**H2's second clause was mis-specified, and the direction is the finding.** It predicted warped's
residual band1/band0 would sit CLOSER to the real 0.463. At matched strength it sits further: white
leaves 0.339 to 0.370, warped 0.215 to 0.258, the controls 0.240 to 0.264. That is mechanically right
and the proxy was wrong -- a model that correctly recognises correlated noise REMOVES it, so it leaves
a whiter residual. "Residual still looks like the input's noise" measures how little was done, not how
well. Warped's residual being indistinguishable from the controls' is the honest sign it learned what
they learned. Do not re-use this clause; if a future run wants a shape claim, it needs a target derived
from what a correct denoiser should leave, not from the input.

#### The finding that outranks all three hypotheses

Twelve checkpoints, four training regimes, three pools, two injected noise shapes. Decomposed at each
matched point, over the four regimes' three seeds each:

| at | grand mean | between-regime sd | within-regime (seed) sd | ratio |
|---|---|---|---|---|
| 4 % | 5.59 | 0.20 | 0.58 | 0.34 |
| 6 % | 8.43 | 0.28 | 0.82 | 0.35 |
| 10 % | 14.54 | 0.61 | 1.40 | 0.44 |

**The seed moves the matched trade two to three times as much as the training regime does**, and the
best three models at every matched point are `warped_s2`, `control_s2` and `v19d_s0`: one from each of
three different regimes. The ranking is by seed, not by recipe.

**Two claims in the sections above are therefore weaker than they were written, and both are corrected
here rather than edited away.** "Shape bought about 60 percent more reach" (9.6 to 15.3 percent mean)
is t = 1.7, p about 0.16 against a within-arm sd of 4.1 at n = 3: suggestive, not established. Warped's
1.1-point trade edge over white is the same story. Neither is a result at this sample size.

**The design was underpowered for every question it asked.** At sd 1.4, detecting a 1-point regime
effect at 80 percent power needs about **31 seeds per arm** (~6 h GPU each); three seeds can only
resolve about 3 points, and nothing in play is that large. Any future arm on this axis needs seeds
rather than variations, and the first thing worth trying is anything that COLLAPSES the seed spread,
because that is what makes every later experiment readable.

**E2b, pre-registered as triggering on exactly this overlap, is NOT run as designed.** Not because the
result disappointed, but because it is another three-seed arm and three seeds cannot read a one-point
effect. The pre-registration's own fear -- that an overlap could not separate "shape does not matter"
from "this architecture cannot express shape" -- is answered by other means: shape moved reach and
moved the residual, so the architecture expresses it. Shape changes what the model DOES and not the
trade it OFFERS. If E2b is ever run, it runs at the power the question needs, on reach, not the trade.

### 2026-09-04: the metric's "faint stars" are largely NOT stars on a nebula field

Raised as a question -- might some of the faint stars be detail we misread as stars? -- and it is the
most consequential thing this campaign has measured, because it changes what every number in it means.

**`star_table` has no star test.** It accepts any 5x5 local maximum above median + 8 MAD. No PSF check,
no roundness, no catalogue. On a pool that is 100 percent OSC narrowband emission nebulae that also
admits knots, filament crests and dust-lane edges.

**A shape proxy could not settle it.** Classifying peaks by second-moment FWHM and ellipticity against
the population's OWN median said 96.9 percent were "PSF-like", which is close to worthless: the test
is self-referential, and had the population been mostly knots the median would be a knot and knots
would pass. It does establish one useful negative -- the gate1500-vs-shipped ranking is identical on
every subset -- but it cannot answer the question asked.

**An external catalogue can.** Plate-solve the master (`tianwen solve --update-fits`), project every
detected peak, and ask Gaia DR3 whether a star is there. Two fields, both directions, coincidence floor
quoted because a crowded field matches by chance:

| field | peaks | matched | coincidence | expected star-peaks |
|---|---|---|---|---|
| M33 (galactic lat -31, sparse) | 1,754 | **99.6 %** | 10.3 % | ~100 % |
| Great Orion (emission nebula) | 11,406 | **30.0 %** | 8.1 % | 33 % |

**So on a nebula field about two thirds of the metric's "faint stars" have no star there**, while on a
sparse field essentially all of them do. It is not noise (an 8-MAD peak over 9.3 Mpx is statistically
impossible from Gaussian noise) and it is not catalogue truncation: the offline ASTAP D50 extract gave
68 percent and untruncated Vizier, 21 percent deeper, gives 67 percent.

**What it does and does not invalidate.** Every model was scored on the SAME peaks, so every ranking
stands, `gate1500` over `shipped4000` included. What changes is the reading: "the shipped model spends
32 percent of faint-star amplitude" is mostly "it flattens a third of the faint nebular structure",
which for an image enhancer is the more serious charge, not a lesser one. It also explains the
metric's oddest behaviour, flagged in `n2n_halfscore.py`'s own caveat as the direction flipping a third
time: a model that reveals real nebulosity below the 8-MAD truth bar is scored as FABRICATING it.

**Tooling, in `training/denoise/`.** `gaia_vizier.py` (TAP/ADQL, disk-cached per field),
`gaia_d50.py` (offline ASTAP extract), `peak_audit.py` (both directions plus the coincidence floor).
Three traps found while building it, each of which produced a plausible wrong answer first:

- **ADQL `BOX` width is COORDINATE degrees of RA at CDS, not true angle.** Passing true angle narrows
  the box by 1/cos(dec) and drops peaks near the RA edges: M33 read 90.0 percent instead of 99.6. The
  tell was that a DEEPER catalogue matched FEWER, which is impossible; at Orion's -5.4 deg it would
  have been invisible, and it would have been silently wrong on every northern field.
- **A match rate is unreadable without its coincidence floor.** At Orion's peak density, 8.1 percent of
  peaks match something by chance; the faint buckets of the reverse direction sit at exactly that.
- **D50 is not a substitute where the image is deep.** It caps at 5000 stars/sqr(degree), and its
  bright-end retention against Vizier (23 to 40 percent at BP 13 to 15) is not what a brightest-first
  cut produces. Unexplained; the decode is validated against the format's own Sirius vector, the
  traversal is not. Offline fallback only.

**Next, and it is a change to the metric rather than to a model:** report amplitude on Gaia-CONFIRMED
stars separately from amplitude on unmatched compact detail. Both matter and a denoiser should scrub
neither, but conflating them is what made this unreadable. It needs one WCS per eval session, which is
a one-off solve of six masters.

### 2026-09-04: the shipped weights were the checkpoint the gate REJECTED

`n2n_v19d_s2_final.pt` (step 4000) shipped from 2026-08-17. The gate had selected step 1500 of that
same run, and `n2n_v19d_s2.pt` sat beside it on disk the whole time.

**It was not a blunder, it was an audit that never ran in one direction.** The seed was picked on a
four-observer frontier table rather than on the gate, for the good reason that the gate is
single-observer -- but that table compared the three seeds' FINAL checkpoints, and the gate-selected
one was never entered into it. The trainer's own comment asks for exactly this: *"The FINAL weights are
kept beside the selected ones rather than discarded, so the choice stays auditable: if the last step
also passes, 'selection helped' has to be demonstrated against it, not assumed."*

At matched noise (0.75x against 0.76x, so no strength confound), on two clean evals:

| | gate-selected, step 1500 | shipped, step 4000 |
|---|---|---|
| Gaia-confirmed faint-star amplitude spent, at 10 % removed | **10.3** | 15.1 |
| unmatched-detail amplitude spent, at 10 % removed | **7.2** | 9.2 |
| the ship table's own criterion (faint amp, SNR 8-15) | **0.79** | 0.68 |
| SNR 15-30 / 30-100 / 100+ | **0.80 / 0.83** / 0.88 | 0.74 / 0.81 / **0.90** |
| fabricated point sources per tile (raw sub floor 13.2) | **19.0** | 34.5 |
| dots landing on a real star | **85.1 %** | 75.8 % |
| residual correlation (0 = clean) | 0.691 | **0.354** |
| fine-structure ratio 1-2 px | 0.88 | **0.96** |

**Re-exported 2026-09-04**, same `n2n_export.py`, same opset and in-graph sigma: torch parity max abs
**1.192e-7** (the old graph's was 1.49e-7), sigma fixture exact. The cross-language fixture was
regenerated, and it earned its keep -- swapping the model with the OLD fixture in place fails
`N2nDenoiserTests.TheWholePipelineReproducesTorch` and nothing else, which is what a fixture pinning
weights is supposed to do. 23 tests green after regenerating.

**Two columns favour the old checkpoint** and are recorded rather than buried: residual correlation
and fine-structure ratio. The gate-selected model removes more that correlates with signal, which sits
oddly beside its better amplitude retention and is not fully reconciled here. Four measurements against
two, and the four include both populations of the split metric, is what decided it.

**What this says beyond one file.** More training was not buying anything: between step 1500 and 4000
noise removal is flat (0.75x to 0.76x) while faint amplitude falls and fabrication doubles. That is the
signature of a model fitting something that does not generalise, and the mechanism `n2n_paircorr.py`
already names is common-mode noise shared between input and target -- which N2N pairs have by
construction (same session, same calibration, same registration) and which the SUPERVISED arms have
too, since their input is a master plus noise and their target is that same master. Four regimes
landing within a seed's noise of each other is what one shared broken assumption looks like.

### 2026-09-04: warped_s2 on a fourth eval -- a reproducible TRADE, not a better model

`arms/e2-eval4b-4.txt`: four sessions, four distinct nights, chosen by a script that rejects any
session OR night already used by `e2-train-8`, `e2-val-2`, `e2-eval3-4` or `armD`. The night check
earned its keep on the first pass by rejecting a hand-picked candidate. Only NINE sessions of the
bake's 51 survive every exclusion, which is worth knowing before another independent eval is planned.
All four are ZWO ASI533MC Pro / L-Ultimate, because every SVBONY candidate shared a target with an
existing eval: this tests scene independence, not rig independence.

**`warped_s2` leads its arm for the fourth time** (8.4 at 10 percent removed, of nine seeds), on the
only eval it was never selected across. Its ranks are 2nd, 1st, 1st, 1st at a mean pairwise rank
correlation of just +0.32. **But s1 reads 8.6**, so the honest statement is that the warped arm has TWO
seeds that lead it, not that s2 is singular.

**The split says it is a trade.** Amplitude spent at 10 percent removed, stars / detail:

| | eval4 | eval4b |
|---|---|---|
| warped_s2 | 10.2 / **2.6** | 10.4 / **3.2** |
| gate1500 | 10.3 / 7.2 | **9.3** / 7.6 |
| shipped4000 | 15.1 / 9.2 | 13.1 / 8.5 |

Consistent on both: `warped_s2` preserves structure about 2.4x better, `gate1500` preserves stars as
well or better. **Caveat on the detail column:** the catalogue is cut at BP 16, so real stars fainter
than that fall into "unmatched detail" -- on these deep frames that population is nebulosity PLUS
sub-BP16 stars, and eval4b is only 16.9 percent detail to begin with.

**Not switching, and the reason is reach.** `gate1500` removes up to 33.0 percent of the noise against
`warped_s2`'s 20.4, and that asymmetry runs one way: the blend dial turns a strong model down and can
never turn a weak one up. At matched strength they are within 0.4 points. Add that `gate1500` was
selected by a criterion independent of all four evals while `warped_s2` was selected across three of
them, and one day's evidence does not justify a second swap.

**One thing the tables missed and the 1:1 caught.** On bright eta Carinae nebulosity both v19d
checkpoints shift the colour -- `gate1500` toward magenta, `shipped4000` to a washed pink -- where the
raw half, the independent half and the master are all warm orange and `warped_s2` stays warm. It
survives blending to matched strength, so it is the model and not the amount of work done.
**It is measured in the RAW MODEL OUTPUT and the shipped path does not run that way**: `N2nLinearRunner`
applies `RestoreLevel` per (channel, chunk), which exists to remove exactly this, so the production
effect is probably much smaller. Verifying that needs the C# runner on a real frame, not this harness.
The ordering `warped_s2` > `gate1500` > `shipped4000` still means today's re-export moved the right way.

### 2026-09-04: the re-export verified through the SHIPPED path, and the colour cast does not survive it

The 1:1 comparison showed `gate1500` shifting bright nebulosity toward magenta, and it survived
blending to matched strength -- but it was measured on RAW MODEL OUTPUT in the stretched tile domain,
and the shipped path does not run that way. `N2nSeamProbe.ReportInputRescaleResponseOnARealMaster` on
a real eta Carinae master (3065x3109, ZWO ASI533MC / L-Ultimate), both checkpoints, same frame:

| | gate1500 (now shipped) | shipped4000 (until today) |
|---|---|---|
| level-restore \|offset\| median / max | 3.94e-3 / 8.42e-2 | 2.37e-3 / 4.47e-2 |
| per-channel median drag, in that channel's own MAD | 0.024 / 0.049 / 0.016 | -0.011 / 0.028 / 0.002 |
| **cast differential (max minus min)** | **0.033 MAD** | 0.039 MAD |
| faint-star amplitude kept, SNR 8-15 | **0.649** | 0.547 |
| faint stars DETECTED, SNR 8-15 | **94 %** | 70 % |
| SNR 15-30 / 30-100 | **0.704** / 0.759 | 0.685 / **0.775** |
| background movers >10 MAD, per Mpx | 0 / 0 / 677 | 0 / 1158 / 921 |
| noise MAD kept R/G/B | 91 / 89 / 78 % | 90 / 80 / 77 % |
| loud seams (of 30) | 6 / 7 / 6 | 2 / 7 / 6 |

**`RestoreLevel` absorbs the cast.** The Python-domain shift was 1.5 to 5 noise units; through the
runner the per-channel differential is **0.033 MAD**, and marginally SMALLER than the old weights'.
The per-(channel, chunk) level correction exists for exactly this, and this is what it looks like
working. A cast measured on raw model output is not a claim about what a user sees.

**The re-export looks better here than the tile metrics suggested.** The old weights were not merely
dimming faint stars, they were losing 30 percent of them outright (detected 70 percent against 94),
and they moved twice as many background pixels on two channels. Against that the old weights remove
slightly more noise on G and have fewer loud seams on R; recorded, not decisive.

The model file was restored after the swap and `git status` came back clean, so what is committed is
byte-identical to what was measured.

### 2026-09-04: the split revises E2 -- the REGIME is a lever, the SHAPE is not

Fifteen checkpoints on eval4b (the eval none of them was selected across), split into Gaia-confirmed
stars and unmatched detail. Amplitude spent at 10 percent noise removed, lower better:

| family | stars | detail |
|---|---|---|
| warped, 9 seeds | 10.2 - 14.1 | **3.2 - 6.2** |
| white, 3 seeds | 10.3 - 12.5 | **4.7 - 5.5** |
| N2N final weights (ctl s1, s2; v19d s0) | 14.6 - 14.9 | 10.2 - 12.4 |
| gate1500 (gate-SELECTED, for reference) | **9.3** | 7.6 |

**Shape calibration is not a lever.** White and warped overlap on both axes, and `warped_s2`'s 3.2 sits
at the good end of its OWN arm's 3.2 to 6.2 spread. H2 is dead on this axis as well as on the blended
one, and **E2b is closed**: there is nothing for a per-draw `--warp-sigma` to tune.

**The regime is a lever, and it is a big one.** All twelve supervised checkpoints spend 3.2 to 6.2 of
the faint STRUCTURE amplitude where the three N2N finals spend 10.2 to 12.4, with no overlap on either
population and like for like on selection (no supervised probe passed a gate, and these N2N rows are
finals too). Supervised injection preserves nebulosity two to three times better AND preserves stars
better.

**This revises H1 without contradicting it.** H1 was measured on the blended metric and its kill stands
as arithmetic; what the blend did was average a large structure win against a smaller star loss into
a wash. "Supervised injection does not beat N2N at deployment depth" is too coarse: it does not beat it
on a metric that averages stars with nebulosity, and it beats it decisively on structure. The pool is
100 percent emission nebulae, so which half of that average matters is not a neutral choice.

**And gate-selection is a THIRD axis, orthogonal to both.** `gate1500` is the best star preserver
measured (9.3) while sitting mid-pack on detail. So: gate-selection buys stars, supervised injection
buys structure, and noise shape buys nothing.

**Consequence for what comes next.** The supervised regime is the better one for this pool's subject
matter, and its ceiling is the shared-noise defect: its target is a master whose noise its INPUT also
carries, so the model is trained to leave exactly that. Fixing it is a data-design question --
same-target-different-night pairs have genuinely independent noise, and the bake holds several (HD
74167 on 2026-01-05 and 01-06, Vela SNR on 2025-12-17 and 2026-01-23, eta Car on 2025-12-17 and
2026-02-20, plus Orion and Tarantula repeats). The trap to design around is that N2N assumes the
SIGNAL is identical and only the noise differs: two nights have different seeing, so a naive pair
teaches the model to blur toward the worse PSF. `stats/psf-sessions.jsonl` carries per-session FWHM,
so pairs must be matched on it or convolved to a common PSF. That is the next experiment, and its
first step is a query rather than a training run.

### 2026-09-05: the Gaia match was one pixel off, and the split re-read on the sharper instrument

Raised in review as "why do we need a tolerance fix?", and the answer was that we did not: the 2.5 px
tolerance was hiding an offset. For every peak, the distance to the nearest projected Gaia star against
the same distance to a catalogue shifted by (11, 7) px, the pure-chance reference; the excess is where
real matches sit. A peak is an integer pixel and a Gaia position is not, so quantisation puts a real
match inside 0.71 px. On eval4b's four fields the excess sat at 1.6 percent inside 0.5 px, 16.5 percent
in 0.5 to 1.0, **80.9 percent in 1.0 to 2.0**, and nothing beyond 2.25. The median offset vector was
(+0.95, +0.91) px in (x, y), identical on all four sessions, for stars above SNR 100, and in every
quarter of the frame: a convention, not a fit.

**The cause was in TianWen, not the tooling.** The in-memory `WCS` is 0-based (the "never subtract 1
from `SkyToPixel`" rule) and `WriteToHeader` wrote those numbers unchanged under a "1-based" comment, so
astropy placed every star a pixel low. Fixed at the FITS boundary in #226, "the FITS boundary converts CRPIX; in memory a WCS stays 0-based" (`PIXORIG` marker, plus
one on write, minus one on read, legacy TianWen masters read verbatim); the consequence outside this
campaign is that every file TianWen ever solved was one pixel off in every external tool, and every
third-party WCS one pixel off inside TianWen. `gaia_starmask` now refuses a solved file without the
marker, and the twelve eval masters were re-solved with the fixed CLI.

**With the pixel put back, a 1 px tolerance keeps 96.7 percent of real matches** (18 percent before the
shift) **and the floor falls 6.25 times.** eval4b, per session, 2.5 px unshifted against 1 px shifted:

| session | floor | confirmed | share of all "detail" |
|---|---|---|---|
| HIP 34710 | 13.6 % to 2.2 % | 84.9 % to 84.1 % | 28 % to 26 % |
| HIP 85088 | 12.2 % to 1.9 % | 76.6 % to 71.6 % | 42 % to 44 % |
| V1045 Ori | 3.9 % to 0.6 % | 53.2 % to 50.5 % | 26 % to 23 % |
| eta Car | **40.4 % to 8.0 %** | 97.6 % to 95.1 % | 4 % to 7.5 % |

The 19.8 percent floor the 2026-09-04 entry quoted was a mean over densities that differ thirteenfold;
eta Car alone sat at 40, and `n2n_starsplit.py` now prints the table above instead of the mean.
**eta Car's 95 percent is not knots called stars:** at an 8 percent floor its 8-MAD peaks are stars,
because Carina is that dense. Which settles what eval4b's detail column is made of: 93 percent of it
comes from three star fields, where an unmatched peak is most plausibly a star fainter than BP 16
(completeness on this pool is 15 percent at BP 16 to 17). So eval4b supports "supervised injection
preserves faint UNCATALOGUED POINT SOURCES two to three times better"; nebulosity it does not test.
eval4 is the opposite kind of eval: Horsehead confirms 13.3 percent at a 0.1 percent floor (its WCS is
sound, 95.5 percent of its real matches inside 0.75 px) and the Statue of Liberty 36.0 percent at 1.1,
and those two supply 93 percent of its detail. Whether Horsehead's unmatched 87 percent is nebulosity or
sub-BP16 stars is answerable there and nowhere else: at its density a BP 18 catalogue at 1 px would
still have a floor under 1 percent.

**The E2 revision, re-read at 1 px on eval4b** (amplitude spent at 10 percent removed, stars / detail):

| family | stars | detail |
|---|---|---|
| warped, 9 seeds | 10.3 - 14.3 | **3.8 - 6.6** |
| white, 3 seeds | 10.5 - 12.7 | **5.1 - 5.9** |
| N2N finals: ctl s1, s2; v19d s0; **shipped4000** | **13.2** - 15.0 | 8.9 - 12.7 |
| gate1500 | **9.4** | 7.7 |

Three readings change. **Structure stands**: supervised 3.8 to 6.6 against N2N 8.9 to 12.7 with no
overlap, and this time the row holds all four N2N finals; the 2026-09-04 row listed three and left out
the shipped one, which was in the same log. **"And preserves stars better" is withdrawn**: shipped4000's
13.2 sits inside the supervised range, and warped s0, s3 and s4 (14.3, 13.9, 13.6) are worse than it.
Gate-selection stays the star lever (9.4). **Shape stays dead**: white sits inside warped on both axes.

**eval4 at 1 px** (three sessions, see below): warped_s2 10.3 / 2.7, warped_s1 11.4 / 7.3, gate1500
10.3 / 7.3, shipped4000 15.2 / 9.4, within 0.2 of the 2.5 px figures (10.2 / 2.6, gate1500 10.3 / 7.2,
shipped 15.1 / 9.2). The E2 conclusions did not depend on the offset, because at 2.5 px the real stars
were still inside the disc; what the offset cost was the floor, and with it the ability to read eta
Car at all. One thing eval4 adds: on the nebula-heavy fields `warped_s2` (2.7) is NOT matched by
`warped_s1` (7.3), so the "two seeds lead the arm" reading was eval4b's; on structure s2 is singular
among the two run here, the seed lottery the nine-seed arms exist to average out.

**The 24 mm ASI585 session of 2025-03-19 does not plate-solve** (catalog solver, no solution), so eval4
scores 144 of 192 cells over three sessions, not four. Recorded so nobody reads it as four observers.

### 2026-09-05: the depth of the catalogue was the depth of the pool, not of the field

The open question was whether Horsehead's unmatched 87 percent was nebulosity or stars fainter than the
BP 16 cut. `gaia_depth.py` re-matched the same peaks at BP 16, 18 and 21, ran the reverse direction
(of the Gaia stars inside the scored cells, how many have a peak within 1 px, per magnitude bin, chance
corrected), and classified every peak still unmatched by SHAPE against the session's own Gaia-confirmed
stars: the ring-to-peak ratio at 2 px, with "extended" meaning broader than the confirmed 95th
percentile. That reference is external, which is what the 2026-09-04 self-referential shape proxy
lacked. Horsehead, 5,190 peaks over 48 cells:

| BP cap | Gaia stars in cells | confirmed | floor | chance-corrected stars |
|---|---|---|---|---|
| 16 | 770 | 13.3 % | 0.10 % | 13.2 % |
| 18 | 2,438 | 40.0 % | 0.32 % | 39.8 % |
| 21 | 11,438 | 63.2 % | 1.49 % | 62.6 % |

The reverse direction agrees to half a point (62.2 percent): this master detects 88 to 93 percent of
Gaia's stars at every magnitude to BP 17, 80 percent at 17-18, 52 at 18-19, 10 at 19-20, and the shells
16-18 and 18-21 add 1,379 and 1,171 real stars over 10 and 31 expected by chance. **Of the 38 percent
left at BP 21, 82 percent is broader than any confirmed star** (unmatched median ring ratio 0.73 against
the confirmed 0.19; local background a median 6.9 MADs above the tile against the stars' 0.75), 17
percent is star-shaped (about a third of that is the 3 percent of real matches the 1 px tolerance loses),
and the half-master asymmetry test, judged per SNR bucket, flags 4.9 percent against the 5 percent it
flags by construction, so noise is not a population here. The 105 unmatched peaks above SNR 100 sit on a
median local background of 644 MADs: saturated plateaus of stars too bright for Gaia, not nebulosity.
So the answer is **50 points stars, 31 points nebulosity, 2 points saturated cores, the rest tolerance**,
and the BP 16 cut was hiding three quarters of the field's real stars.

**The same cut was wrong on four of seven solvable fields**, because 16 was the POOL's average detection
depth (75 percent completeness at 15-16, 15 at 16-17) and a deep master on a sparse field goes far past
it, while a 135 mm field at 5.7"/px cannot go deeper at all (the floor is catalogue density times the
matching disc):

| field | at BP 16 | at BP 18 (floor) | at BP 21 (floor) | of the unmatched remainder, extended |
|---|---|---|---|---|
| Horsehead | 13.3 % | 40.0 % (0.3 %) | 63.2 % (1.5 %) | 82 % |
| Statue of Liberty | 36.0 % | 93.8 % (3.8 %) | 99.7 % (14.6 %) | 33 % of 0.3 % |
| HIP 85088 | 71.6 % | 86.9 % (6.4 %) | unreadable (47.6 %) | 47 % |
| HIP 34710 | 84.1 % | 94.2 % (7.8 %) | unreadable (36.1 %) | 57 % |
| V1045 Ori | 50.5 % | 53.5 % (1.5 %) | 55.9 % (6.2 %) | 46 % |
| eta Car | 67.6 % | 68.8 % (23.2 %) | unreadable | 11 % (83 % compact: blends) |
| Rim Nebula (135 mm) | 89.9 % | 93.9 % (18.8 %) | unreadable (123 %) | 6 % |

The Statue of Liberty's "36 percent confirmed, 93 percent of eval4's detail" was two thirds stars
between BP 16 and 18 (11,268 excess matches in that shell); eta Car and the Rim are complete at 16 and
their remainders are star-shaped, which at 5.7"/px is blends below the 1 px match radius.

**The metric changed.** `n2n_starsplit.py --mag-max auto` (the default now) takes, per session, the
deepest cap from 16 to 21 whose analytic floor stays under 5 percent, prints the cap and the floor
beside the number, and splits the unmatched peaks by the ring-ratio band of the session's own confirmed
stars into COMPACT (uncatalogued or blended stars, knots) and EXTENDED. Only the extended column
supports a structure claim. The E2 checkpoints re-read, amplitude spent at 10 percent removed:

| model | eval4b stars / compact / extended | eval4 stars / compact / extended |
|---|---|---|
| shipped4000 | 13.0 / 14.0 / 4.2 | 13.2 / 12.7 / 4.4 |
| gate1500 | **9.2** / **9.9** / 6.3 | 9.2 / 8.8 / 6.2 |
| warped_s2 | **9.2** / 12.9 / **1.1** | **7.4** / **5.6** / **2.2** |
| warped_s1 | 9.6 / 12.0 / **1.3** | 10.2 / 9.9 / 3.3 |

Caps: HIP 34710 17, HIP 85088 17, V1045 Ori 20, eta Car 16 (eval4b, 79.5 percent stars, 14.0 compact,
6.4 extended); Rim 16, Horsehead 21, Statue 18 (eval4, 88.4 / 6.6 / 4.9). Three readings. **Structure
stands, and is now measured on nebulosity**: supervised 1.1 to 1.3 against N2N 4.2 to 6.3 on eval4b,
2.2 to 3.3 against 4.4 to 6.2 on eval4, with 76 percent of eval4's extended peaks coming from
Horsehead. **The star column moved toward the supervised arm** once the faint real stars were counted as
stars: warped_s2 ties gate1500 at 9.2 on eval4b and beats it on eval4 (7.4), and both beat the shipped
weights. **The compact column is where gate-selection still wins** (9.9 against 12.0 to 12.9), and it
is a quarter of eta Car's and V1045's peaks: blends and uncatalogued stars that the supervised arm treats
more like structure than like stars. The 2026-09-04 sentence "supervised injection preserves stars
better" is neither restored nor refuted; it depends on which of two star-like populations is meant,
and the split now names them.

### 2026-09-05: the paired cache

`tianwen dataset pair` (`DatasetCrossNightExporter`, the E8 exporter) is shipped and ran on the
`2026-09-full` bake. Per pair: both retained masters read, the exact-zero canvas ring masked to NaN,
stars found on the green channel of each, PSF compared on THOSE stars, the sharper night convolved when
asked, both flattened with the classical extractor, the B-to-A transform fitted through the stacking
pipeline's own quad matcher, both nights resampled onto the MIDPOINT grid (A by the inverse half
transform, B by `M * H^-1`, so both carry the same interpolation and the registration stays exact),
night B fitted to A per channel as gain times A plus offset over the covered pixels, the mean of the two
stretched with `ApplyInputStretch` and both nights with those parameters, cells sampled on the common
footprint with the P0 structure bias, and three tiles per cell written into the trainer's `master`,
`halfmaster_a` and `halfmaster_b` slots so `--half-pairs` trains on it unchanged. `pairs.jsonl` carries
the geometry, gains, PSF and the statistic below per pair. Nine tests pin it, including a synthetic
two-night sky whose rotation (0.6 degrees), gain (1.25) and independent noise are known, a half-shared
noise control, the PSF refusal and convolution, resume, and the half-transform algebra.

| pair (ASI533MC / L-Ultimate) | FWHM masters, px | convolved | FWHM exported, px | rotation | gain R/G/B | overlap |
|---|---|---|---|---|---|---|
| HD 74167 01-05 + 01-06 | 1.80 / 1.98 | A by 0.83 | 2.13 / 2.26 | -0.12 deg | 0.69 / 0.70 / 0.45 | 91.6 % |
| Rim 2025-05-02 + 02-16 | 1.85 / 1.89 | no | 2.15 / 2.19 | 178.0 deg | 7983 / 3024 / 3369 | 90.0 % |
| Rim 05-02 + 02-18 | 1.85 / 1.78 | B by 0.51 | 2.16 / 2.06 | 178.0 deg | 0.120 / 0.084 / 0.065 | 91.0 % |
| Rim 05-02 + 02-20 | 1.85 / 1.82 | no | 2.15 / 2.11 | -179.1 deg | 0.089 / 0.083 / 0.076 | 91.1 % |
| Rim 02-16 + 02-18 | 1.89 / 1.78 | B by 0.62 | 2.20 / 2.10 | 0.04 deg | 1.4e-5 / 1.0e-5 / 7.4e-6 | 97.4 % |
| Rim 02-16 + 02-20 | 1.89 / 1.82 | B by 0.50 | 2.19 / 2.12 | 2.95 deg | 1.0e-5 / 8.5e-6 / 6.5e-6 | 97.3 % |
| Rim 02-18 + 02-20 | 1.78 / 1.82 | no | 2.10 / 2.13 | 2.91 deg | 0.68 / 0.63 / 0.48 | 97.6 % |

Registration RMS 0.02 to 0.16 px on every pair. Vela SNR (2025-12-17 + 2026-01-23) and HD 71272
(01-20 + 01-23) found no quad fit: the two nights of each are different pointings with partial overlap,
and a WCS-seeded registration (both masters plate-solve) is the fix, not a looser quad tolerance.
Four things the run taught before any training:

- **The PSF decision belongs on the masters, not the sub table.** H8's table called HD 74167's nights
  matched within 1 percent on sub FWHM; the masters differ by 9 (one drizzled, one staged), and five
  of seven pairs needed a convolution at the 3 percent tolerance. After a quadrature-Gaussian
  convolution the exported sides still differ by 3 to 6 percent (Moffat wings are not Gaussian);
  `FwhmAfterA/B` is on the row so the arm can select on it.
- **Both sides pay the midpoint resampling equally**, 1.85 to 2.15 px, 16 percent softer than a deployed
  master. That is the price of rule 3; the alternative (resampling one side) teaches blur.
- **The level match must be per channel, and the units differ by 8,000 between a staged and a drizzled
  master of the same rig.** Gains of 0.68 / 0.63 / 0.48 between two Rim nights are a colour-balance
  difference the fit absorbs; a single scalar would have encoded it as signal.
- **The residual correlation cannot see shared noise on a real field.** The statistic (pixel minus its
  5x5 mean, faintest half of the scene, five-MAD clip, Pearson between the two sides) reads, through
  `n2n_pairstats.py` on tiles with one implementation for both kinds of pair: same-session halves Rim
  05-02 0.20 / 0.27 / 0.24, Rim 02-16 0.21 / 0.19 / 0.12, HD 74167 0.09 to 0.12; cross-night pairs
  HD 74167 0.12 / 0.12 / 0.06, Rim 0.19 to 0.34. Shared faint SIGNAL leaks through any high-pass on a
  field with 6,800 peaks per megapixel, and the halves at 1.41x the noise dilute their leakage more,
  so the comparison is not like for like and the shared-noise component H8 posits is below what this
  can resolve. Its first version was also wrong: the "faintest half" mask was the combined pixel,
  (A + B) / 2, and selecting on the two noises SUMMING low anticorrelates them; synthetic independent
  noise read -0.23 and a half-shared control 0.49 where 0.71 was the truth. A 15x15 box mean as the
  scene reads 0.00 and 0.70. The exporter's number is an upper bound, not a verdict; **H8 is decided
  by the arm** (kill: no better than ctl), and a registered half-master per night in the retained
  store would give the three-frame, matched-noise comparison that could measure the component directly.

The cache is at `C:/temp/tianwen-scratch/n2n-pairs` (2,100 tiles, 7 rows in `pairs.jsonl`); prepare
it with the trainer's `--prepare --require-halves` and train it `--half-only`, the flag added today for
a cache whose sub slots are empty (`prepare` records `has_subs` so the sub regimes refuse it). The gate
reads night A's half slot on such a cache (`n2n_gate.Gate(input_slot=)`, chosen by `--half-only`; an
all-zero slot is refused), which is what let arm X run the same evening (next entry).

### 2026-09-05: arm X, the cross-night pairs -- KILLED, and not by the route the kill was written for

Pre-registered in `run-x.ps1` before the first seed: six Rim Nebula pairs (every combination of four
nights, 60 cells each, 360 train cells) with the HD 74167 pair held out for the gate; against `xctl`,
same-session N2N (`--mix-avg`, real subs) on the SAME four nights from the bake, 360 cells, val on the
two HD 74167 nights; the E2 recipe; three seeds each. Prediction: at matched noise removed on eval4b,
X spends less faint-structure amplitude than xctl and lands at or below the supervised arms' 1.1 to 1.3
on the extended column, with no loss on stars. Kill: X no better than xctl across three seeds. Scored
on eval4b and on eval4's Horsehead and Statue of Liberty cells only (Rim 2025-05-02 is a pair member
and eval4's Rim observer; the "Statue" cells are the Skull and Crossbones pointing by `OBJECT`, in the
Statue's folder). X trained `--half-only` (night A's half in, night B's out, the direction swapped per
sample), the gate reading night A's half; xctl's gate reads a sub, so the two arms' trajectories below
are on different inputs (floors 71.6 and 19.2 spurious per tile) and only the eval scores compare them.
The first launch ran X alone: the script built the control's cache path as `n2n-xctl` and its
"prepare it, then re-run" skip fired as designed; fixed, the control ran at 21:11.

| gate probe | 500 | 1000 | 1500 | 2000 | 2500 | 3000 | 3500 | 4000 | selected |
|---|---|---|---|---|---|---|---|---|---|
| x s0, noise / faint amp | 1.00 / 1.00 | 1.01 / 0.99 | 0.97 / 0.96 | 0.96 / 0.94 | 0.94 / 0.92 | 0.89 / 0.88 | 0.91 / 0.91 | 0.91 / 0.91 | none, final kept |
| x s1 | 0.99 / 0.98 | 0.95 / 0.94 | 0.90 / 0.91 | 0.90 / 0.90 | 0.88 / 0.89 | 0.90 / 0.93 | 0.87 / 0.92 | 0.88 / 0.93 | none, final kept |
| x s2 | 0.99 / 0.99 | 0.98 / 0.98 | 0.98 / 0.96 | 0.96 / 0.94 | 0.94 / 0.91 | 0.91 / 0.89 | 0.92 / 0.90 | 0.92 / 0.89 | none, final kept |
| xctl s0 | 0.96 / 0.95 | 0.88 / 0.84 | 0.85 / 0.78 | 0.81 / 0.75 | 0.80 / 0.73 | 0.79 / 0.72 | 0.78 / 0.72 | 0.78 / 0.72 | 2000 |
| xctl s1 | 0.92 / 0.87 | 0.83 / 0.79 | 0.78 / 0.75 | 0.74 / 0.70 | 0.73 / 0.70 | 0.71 / 0.68 | 0.70 / 0.66 | 0.70 / 0.66 | 1100 |
| xctl s2 | 0.91 / 0.90 | 0.82 / 0.81 | 0.75 / 0.73 | 0.76 / 0.76 | 0.76 / 0.75 | 0.75 / 0.74 | 0.75 / 0.74 | 0.75 / 0.74 | 1500 |

No X seed passed a probe, and in every seed the faint amplitude fell one for one with the noise
(0.91 / 0.91, 0.88 / 0.93, 0.92 / 0.89 at 4000): an attenuation, not a denoise. The only failing gate
was the noise one; X's spurious count sat 8 to 14 UNDER its floor throughout, the number a model that
does nothing posts. xctl walks the same-session path v19d walked, 0.82x by step 1100 to 2000 and then
the fabrication climb (spurious +48 to +67 over floor by 3000), so its gate picks early and its final
is the one the gate rejected.

**Scores.** Per-session-cap split; each cell is stars / compact / extended amplitude spent, lower is
better; "full" is blend 1.0, the noise the model removes when asked for everything it has, with the
cost at that point. X seeds are given as a range over three, xctl likewise (gate-selected checkpoints;
the finals in their own row).

| eval4b, 240 cells of four fields | 4 % removed | 6 % | 10 % | full |
|---|---|---|---|---|
| x s0 to s2 | 3.6-5.0 / 5.9-6.8 / -1.7-0.1 | 5.5-7.7 / 9.4-11.2 / -2.2 to -0.6 | not reached | 7.3-9.9 %: 7.5-10.0 / 14.3-16.7 / -4.0 to -1.2 |
| xctl s0 to s2 | 4.7-5.0 / 5.3-5.7 / 1.6-2.0 | 7.2-7.8 / 8.0-8.9 / 2.4-3.0 | 12.5-13.8 / 13.7-15.5 / 4.0-5.3 | 18.7-22.6 %: 26.5-33.4 / 31.8-37.1 / 8.1-12.1 |
| xctl finals | 3.4-4.9 / 4.0-5.9 / 1.0-1.8 | 5.1-7.5 / 5.9-9.0 / 1.5-2.6 | 8.8-13.0 / 10.3-15.6 / 2.5-4.3 | 21.5-31.8 %: 30.9-39.2 / 38.0-42.8 / 8.7-14.7 |
| warped_s2 | 3.4 / 4.8 / 0.5 | 5.3 / 7.4 / 0.7 | 9.2 / 12.9 / 1.1 | 20.4 %: 20.4 / 29.3 / 2.4 |
| e2ctl_s2 | 6.1 / 6.1 / 2.2 | 9.1 / 9.2 / 3.2 | 15.6 / 15.8 / 5.4 | 30.9 %: 62.3 / 64.6 / 21.4 |
| gate1500 | 3.6 / 3.8 / 2.4 | 5.4 / 5.7 / 3.6 | 9.2 / 9.9 / 6.3 | 33.0 %: 33.9 / 39.0 / 26.2 |
| shipped4000 | 5.0 / 5.3 / 1.7 | 7.6 / 8.0 / 2.5 | 13.0 / 14.0 / 4.2 | 30.6 %: 47.5 / 52.8 / 16.5 |

Per field at full strength, noise removed (negative is ADDED): x s0 to s2 HIP-34710 +0.1 to +5.3,
HIP-85088 -8.0 to -0.1, V1045 Ori -0.3 to +8.2, eta Car +14.2 to +20.4; xctl +14 to +32 on every
field; warped_s2 +31.5 / +7.6 / +23.0 / +34.4; gate1500 +21.7 to +38.7.

| eta Car alone, 60 cells (the one field X acts on) | 8 % removed | 12 % | full |
|---|---|---|---|
| x s0 to s2 | 12.1-14.5 / 12.5-13.2 / 0.2-6.2 | 19.0-22.3 / 19.5-20.8 / 0.3-8.9 | 12.6-14.5 %: 23.4-24.4 / 22.0-24.6 / 0.3-9.3 |
| xctl s0 to s2 | 9.9-12.5 / 12.1-14.2 / 3.3-5.2 | 15.4-20.4 / 18.8-23.3 / 5.3-7.1 | 17.3-20.5 %: 28.2-34.1 / 34.8-39.4 / 10.0-10.9 |
| xctl s2 final | 7.1 / 8.6 / 2.3 | 11.2 / 13.4 / 3.5 | 33.3 %: 37.2 / 45.7 / 11.0 |
| warped_s2 | 10.7 / 13.4 / 0.6 | 17.6 / 23.0 / 1.0 | 19.9 %: 35.0 / 48.1 / 1.9 |
| gate1500 | 8.6 / 8.4 / 2.9 | 13.3 / 13.1 / 4.6 | 34.1 %: 43.0 / 46.5 / 18.3 |
| shipped4000 | 13.1 / 14.1 / 2.9 | 20.5 / 22.4 / 4.5 | 26.6 %: 57.1 / 67.6 / 13.1 |

| eval4, Horsehead + Statue, 96 cells | 2 % removed | 4 % | full |
|---|---|---|---|
| x s0 to s2 | not reached | not reached | -24.5 to -8.0 %: -10.7 to -2.5 / -10.9 to -2.4 / -39.3 to -14.8 |
| xctl s0 to s2 | 2.2-3.2 / 2.3-3.7 / 1.1-1.5 | 4.4-6.5 / 4.6-7.2 / 2.2-3.0 | 14.4-19.5 %: 23.0-25.7 / 24.0-26.4 / 7.9-17.3 |
| warped_s2 | 2.0 / 2.1 / 1.7 | not reached | 2.8 %: 2.8 / 3.0 / 2.7 |
| e2ctl_s2 | 2.3 / 2.3 / 1.2 | 4.6 / 4.7 / 2.5 | 43.4 %: 60.1 / 61.8 / 32.0 |
| gate1500 | 2.1 / 2.4 / 1.8 | 4.2 / 4.8 / 3.6 | 18.3 %: 19.3 / 20.7 / 16.6 |
| shipped4000 | 2.7 / 2.9 / 1.1 | 5.3 / 5.8 / 2.2 | 18.4 %: 26.0 / 26.0 / 9.8 |

Five readings, in the order they were reached:

- **X is not a denoiser, and its pooled numbers say so only once they are read per field.** At the
  pooled 4 percent on eval4b X's extended column is the lowest in the table (-1.7 to 0.1 against
  xctl's 1.6 to 2.0), which is the prediction's headline and is false: the pooled 4 percent is eta Car
  denoised by 14 to 20 with HIP-34710 and V1045 Ori untouched and HIP-85088 made NOISIER, and a model
  that leaves a field alone spends nothing on its structure. On eta Car, the one field where X does
  something, at matched 8 and 12 percent it spends MORE on stars than xctl (12.1 to 14.5 against 9.9
  to 12.5), the same on compact peaks, and its extended column scatters across seeds from 0.2 to 6.2
  around xctl's 3.3 to 5.2, which is the seed spread E2 measured, not an effect. On Horsehead and the
  Statue X adds 7 to 25 percent of noise while brightening the extended peaks 15 to 39 percent and the
  stars 2 to 11. **A pooled matched operating point is not matched per field when a model's action is
  field-dependent; the comparison has to be made field by field.** The kill fires: X is no better than
  xctl at any point X reaches, on three seeds, pooled and per field.
- **The field dependence is the conditioning plane, and it is the level trap of E2's aborted launch in
  a second coordinate.** The plane is the input's background sigma (median minus the 25th percentile of
  the luminance, times 100). X's training inputs, master-depth halves of one sky, span p5 0.22 to 0.54
  and medians 0.30 to 0.74 per pair; xctl's sub inputs span 1.0 to 2.0 and its halves 0.32 to 0.81,
  and `--mix-avg` trains across both. On the evals: eta Car 0.83 (inside, the field X denoises),
  HIP-34710 0.42 and V1045 Ori 0.36 (inside but low, near zero action), HIP-85088 0.24 (the bottom
  edge, noisier), the Statue 0.17 and Horsehead 0.09 (below anything X saw, amplified). Every level is
  0.25 by construction of the MTF, so the level check of 2026-09-03 would have passed this cache; the
  range that has to cover deployment, per session, is EVERY coordinate the model is conditioned on. A
  cache of one sky's master-depth pairs cannot cover it, and that is a property of the pool, not of
  the regime. The same probe on the E2 caches says the supervised arms share the edge: S-warped's
  injected inputs have a p5 floor of 0.23 across eight sessions, which is why warped_s2 removes 2.8
  percent on Horsehead and the Statue and 20 pooled on eval4b; the v19d cache reached 0.09 through a
  Pleiades session's halves, and gate1500 removes 18 there. The E2 injection range was derived from
  the session's master depth (the fix of 2026-09-03) and still does not reach these two fields, so the
  plane a session deploys at is not a function of its depth alone; it is a per-field measurement, and
  the range should be checked against it, not derived past it.
- **The kill fires, and the inference written on it does not follow.** "Then the ceiling is not shared
  noise" needs an arm that learned the task under independent noise and found no gain; an arm that
  trained to near-identity says nothing about the ceiling either way. What the run does say is what
  the pair statistics said before it started: the faint-half excess var(a - b) / (sa^2 + sb^2) is 1.09
  to 1.87 on the cross-night pairs (mostly 1.15 to 1.35) against 0.98 to 1.02 on the same-session
  HD 74167 halves, 1.2 to 3.5 over all pixels, with a smooth share of 2 to 5 percent against 1; the two
  nights' SIGNALS disagree at the pixel scale (registration residual, a 3 to 6 percent PSF mismatch
  left after the quadrature convolution, two resamplings), not in level. A target whose signal differs
  from the input's in a way the input does not predict is a target N2N cannot use, and 360 cells of
  one sky with such a target converge on E[b | a] near the identity. Whether same-session halves carry
  shared noise at all is still unmeasured (Rim 05-02's halves read 0.84 to 0.90, the sign of it;
  Rim 02-16's 1.06 to 1.34, the opposite; HD 74167's 0.98 to 1.02).
- **The pool-matched control is a same-session N2N like every other, and its finals beat its gate
  picks at matched noise.** xctl at the pooled 10 percent (12.5 to 13.8 / 13.7 to 15.5 / 4.0 to 5.3)
  lands beside shipped4000 (13.0 / 14.0 / 4.2) and e2ctl (15.6 / 15.8 / 5.4) on 360 cells of four
  nights, so the pool is not what separates the same-session arms from the supervised ones. Its
  finals, the checkpoints the gate rejected for fabricating (+54 to +67 spurious over floor), read
  8.8 to 13.0 / 10.3 to 15.6 / 2.5 to 4.3 at 10 percent, better on every column than the gate picks;
  the opposite of v19d, where the gate pick (gate1500) beats its final (shipped4000) on stars 9.2 to
  13.0. The amplitude columns do not see fabrication, which is the gate's whole job, so this is not
  an argument against the gate; it is a reminder that "better at matched noise" and "passes the
  fabrication gate" are two axes and a model can win one while losing the other.
- **What H8 would need before another seed, so it is parked rather than pursued:** the PSF matched to
  equality on the EXPORTED tiles (iterate the convolution on the exported FWHM, or a Moffat kernel;
  3 to 6 percent apart today), the WCS-seeded registration so Vela SNR and HD 71272 join and the pool
  is more than one sky, a conditioning range that covers deployment (mix each pair's halves with its
  nights' own subs as xctl does, or drop the plane), and the three-frame matched-noise measurement
  that could say whether the shared-noise component exists before an arm is spent on it. Against E2's
  verdict (supervised injection wins on structure) and H8's LOW confidence, the campaign's next arm is
  not this one.

One side finding, worth its own line because it changes how every score in this log is read: **the
noise a model removes at full strength is a per-field number, and the pooled figure hides a field
where the deployed model does nothing.** warped_s2 removes 20 percent pooled on eval4b and 7.6 to 34
per field, and 2.8 percent on Horsehead and the Statue; gate1500 removes 18 percent there; e2ctl_s2
43 percent at 60 percent of the star amplitude. The 10 percent matched point this log compares at is
a pooled operating point that some models never reach on some fields, which the "not reached" cells
above show for the first time. `n2n_starsplit.py` now prints a full-strength column and, with
`--per-session`, the removal per session under each model, and `--only` restricts the scored cells
to named sessions; the per-field matched comparison is `--only <field>`.

Artefacts: `C:/temp/e2/x.log` (both launches), `C:/temp/e2/scripts-x/` (the scripts as run),
`C:/temp/e2/gaia/starsplit-x-final-{eval4b,eval4,etacar}.txt` and `starsplit-x-preview-*.txt` (the
scores), `training/denoise/condprobe.py` with `C:/temp/e2/gaia/condprobe-out.txt` and `condprobe-e2.txt` (the
conditioning ranges per cache and session), `C:/temp/tianwen-scratch/n2n-x/x_s{0,1,2}.pt`,
`n2n-x-ctl/xctl_s{0,1,2}.pt` (gate-selected) and `_final.pt`.

### 2026-09-05/06: the conditioning range over the whole pool, the WIDE arm, and three questions closed

Arm X's autopsy said the supervised arms share its blind spot: their injected inputs never go below
0.23 on the conditioning plane. Before another arm, the plane was measured everywhere it matters
(`training/denoise/condpool.py`, output `C:/temp/e2/gaia/condpool-out.txt`).

**Inside the E2 S-warped cache, the range covers each session's own master by construction.** Per
training session, the injected input's p5 sits at 0.94 to 1.09 of the clean master's median plane
(the floor is half the master depth, so the noisiest injected draws land just above the master's own
noise), so the 2026-09-03 fix did what it was written to do. What it cannot do is reach BELOW a
session's master, and the eight masters sit at 0.21 to 0.39: the pool sets the floor, not the formula.

**Over the 76 colour sessions of `2026-09-full`** (60 master tiles each), the master's median plane
runs min 0.07, p25 0.25, median 0.30, p75 0.42, max 2.53, and **15 of 76 sit under 0.23**: Pleiades
0.07, the eight 2024 Vela SNR panels 0.08 to 0.15, Horsehead 0.11, Skull and Crossbones 0.14, then
Lobster 0.19 (in E2), the eta Car 24 mm frame 0.22 and HD 76358 0.23 at the edge. The plane is not a
function of depth: `1/sqrt(StackedFrames)` is what the E2 range was derived from, and these sessions
are smooth for other reasons (sky level, a quad-band or no filter, 120 s subs in 2024). At the other
end eta Car 2026-02-20 reads 1.98 and the 2025-12-17 one 2.53 (bright nebulosity inflates a
darkest-half MAD), inside the injected p95s of 1.2 to 3.4.

**The WIDE arm** (`run-wide.ps1`, pre-registered in its header, launched 22:37): S-warped, the E2
recipe byte for byte, on E2's eight sessions plus the nine low-plane sessions that are not eval nights
(`arms/wide-low-9.txt`: Pleiades and eight Vela panels; eight of nine are one 2024 mosaic on one rig,
stated as the confound it is), 45 cells each, val unchanged (Triangulum at 0.10 is the gate). Export
seed 1 and `--warp-sigma 0.5` as E2, so the eight shared sessions carry the same cells and drawn
depths as `warped`. Prediction: at full strength on eval4's Horsehead and Skull cells wide removes at
least 10 percent where warped_s2 removes 2.8, and at matched removal on eval4b it sits within
warped's seed spread. Kill: under 5 percent there. `tianwen dataset degrade` gained a repeatable
`--session` substring filter for it (the E2 export of the whole organized bake ran two and a half
hours; nineteen sessions of the full bake ran in 54 minutes).

**The result: the pool was the lever, and the prediction holds.** On the two low-plane eval4 fields at
full strength the three wide seeds remove **13.7 / 16.2 / 17.0 percent** of the noise, against
warped_s2's 2.8. **All NINE warped seeds were scored on the same cells, not the three the comparison
started with**, and they span 2.8 to 11.3 (2.8 / 3.0 / 4.5 / 5.0 / 6.4 / 9.2 / 9.5 / 11.1 / 11.3):
wide's WORST seed beats warped's BEST of nine, which three seeds a side could not have established.
Per field the answer splits. On Skull and Crossbones (plane 0.17) wide reads 18.2 / 22.6 / 22.3 against
a warped range of 3.0 to 13.1, clear of all nine again. On Horsehead (0.09) wide reads 6.6 / 8.4 / 10.4
against 2.7 to 12.3 -- above warped's median of 5.4, inside its spread, and not above its best. So the
pre-registered ten percent is met pooled and on Skull, and on Horsehead only by the gate-passing seed
and only inside the noise. The kill line, under five percent, is nowhere near.

And it is not bought with structure. At matched removal on eval4b the extended column reads 0.1 / 1.3 /
1.0 at 10 percent removed against warped's 1.1 / 1.3 / 1.1, inside the seed spread as predicted, and on
the low-plane fields wide spends 0.0 to 0.4 at 1 to 4 percent where gate1500 spends 0.9 to 3.6. The
per-field collapse that the 2026-09-05 side finding named is gone as well: on eval4b's HIP-85088,
warped removes 6.9 and 7.6 percent at full strength and wide removes 18.0 / 19.2 / 26.8.

**Two of the three seeds did not pass the gate at all** ("NO probe passed every gate"), so s0 and s1 are
FINAL weights and only s2 is a gate pick -- a mixed comparison, stated because it is not a detail: the
two that failed are also the two that remove least, and s2, the passer, is the best seed on every
column. What they failed is the noise criterion (0.82x) on the Triangulum val, itself a plane-0.10
field. That criterion was calibrated on models trained OFF the low end of the plane, where they
removed noise indiscriminately; a model that has SEEN plane-0.10 training data and removes less there
now fails a threshold set by models that had not. The gate is measuring the right thing on the wrong
scale, and the arm it just rejected twice is the one that scores best where the gate lives. The
gate-picked and final weights of s2 are identical to 0.1 on every column, so nothing hangs on which one
ships for that seed.

**Three open questions closed on the way.**

- **The eval4 "Statue" cells are not the v19d training night.** The full bake holds two 2026-02-14
  sessions in the Statue folder: the Skull and Crossbones pointing (by `OBJECT`; plane 0.14, the
  half-master 0.17 the eval reads) and the Statue of Liberty pointing (0.66, half 0.68), and d8's
  training key is the Statue one. Different object header, a fivefold plane apart: different frames.
  The E2 session lists already excluded the Skull night; nothing else needed excluding.
- **The residual-correlation anomaly was the cast seen twice.** `n2n_metrics.py` now prints the same
  statistic on the 8 px high-passed removed component beside the raw one, on eval4's 192 cells:
  gate1500 0.691 raw becomes 0.265, shipped4000 0.354 becomes 0.216, warped_s2 0.388 becomes 0.263.
  The gap between the two v19d checkpoints (0.34) is 0.05 once the smooth term is out, and the three
  models sit within 0.05 of each other. What correlated the removed component with the output was a
  smooth, brightness-proportional term, which is what a per-channel gain on bright regions puts there.
- **`RestoreLevel` absorbs the background and not the cast, so the 2026-09-04 conclusion that the cast
  "does not survive the shipped path" was a statement about the background.** The seam probe gained a
  per-channel gain statistic (output over input summed on the top decile of the input luminance, star
  cores cut out, `TIANWEN_N2N_SEAM_MODEL_DIR` to run a second checkpoint on the same frame); on the
  eta Car 2026-02-20 master through the runner's own stretch, run, invert:

  | eta Car master, shipped path, top decile of luminance minus star cores (319k px) | out/in R / G / B | spread | stars kept 8-15 / 15-30 / 30-100 / 100+ | noise R / G / B |
  |---|---|---|---|---|
  | gate1500 (shipped) | 0.996 / 0.952 / 0.972 | **0.044** | 0.649 / 0.700 / 0.753 / 0.724 | 90 / 89 / 78 % |
  | shipped4000 (until 2026-09-04) | 1.027 / 0.976 / 0.985 | **0.051** | 0.521 / 0.665 / 0.760 / 0.744 | 89 / 80 / 76 % |
  | warped_s2 (exported to ONNX for this, parity 1.49e-7) | 1.022 / 1.003 / 0.994 | **0.028** | 0.735 / 0.811 / 0.871 / 0.886 | 91 / 84 / 78 % |

  The median drag stays at 1e-6 on every checkpoint (the offset restore works); a per-channel GAIN on
  bright nebulosity passes straight through it, because a per-chunk offset cannot correct a
  multiplicative error. On both v19d checkpoints it is magenta-ward (red held, green cut 2.4 to 4.8
  percent), and at the top decile's brightness a 4 percent gain is about one MAD of the frame, which
  is what the eye saw in the 1:1. **The first version of this statistic read 0.195 and 0.273**: the
  top decile of luminance is one third star cores, star peaks are attenuated by a channel-dependent
  amount (the red PSF is wider), and that read as a cast four times the size of the real one. Cut the
  cores out before calling a ratio a colour. warped_s2 is the least cast of the three (0.028, centred on
  1.0) and keeps 0.74 of the faint-star amplitude where gate1500 keeps 0.65, on this one frame through
  the path that ships.

Artefacts: `training/denoise/condpool.py`, `C:/temp/e2/gaia/condpool-out.txt`, `metrics-hp-eval4.txt`,
`C:/temp/e2/starsplit-wide-eval4.txt` and `starsplit-warped9-eval4.txt` (the low-plane scores, three
wide seeds and all nine warped ones),
`seamprobe-{gate1500,shipped4000}[-nostars].txt`, `C:/temp/e2/models-old/` (the previous ONNX from
git f5be9f14), `C:/temp/e2/wide.log`, `C:/temp/e2/scripts-wide/`, `D:/Astro-Dataset/degraded/wide`,
`C:/temp/tianwen-scratch/n2n-e2-wide/e2_wide_s{0,1,2}.pt`.

### 2026-09-06: H8 unparked -- the four preconditions, and the question asked on one axis

Arm X was killed for the wrong reason to learn anything from: it differed from every supervised arm
in the target AND in the input distribution, and it never learned the task. The plan parked H8 behind
four preconditions. All four were worked tonight; three are cleared, one is half cleared, and the
measurement that was supposed to predict the arm did.

**1. The PSF is matched on the EXPORTED sides now, not on the masters.** The master-side step
convolves the sharper night by the quadrature difference, and then the midpoint warp widens the two
sides by different amounts, which is how arm X's pairs shipped 3 to 6 percent apart while the exporter
believed them matched. `--psf-tolerance` (default 1 percent) iterates on the tiles themselves: measure
both exported sides, convolve the sharper, measure again, up to `--psf-iterations` passes. On the
seven pairs the exported mismatch is **0.56 to 1.41 percent**, and four pairs spend all four passes
oscillating around one percent, which is the FWHM estimator's own repeatability rather than a failure
to converge.

**A point-sampled Gaussian narrower than a pixel is a silent no-op, and the first version of this loop
was exactly that.** A PSF match asks for kernels well under a pixel: at sigma 0.27 px the pixel-centre
samples are [0.001, 1, 0.001], whose second moment is 0.002 px^2 where the kernel it stands for has
0.073. The loop ran its four passes, every stage reported success, and the measured widths did not
move. The fix is to AREA sample (sixteen sub-samples per tap), and the test that found it was the one
that asserted the mismatch FELL rather than that the passes happened.

**2. The pool is two skies, not one, and the low end of the conditioning plane is in it.** Vela SNR
and HD 71272 were refused by the quad matcher, which the arm-X log recorded as "no quad fit". That was
a STARVED matcher, not an unregistrable pair: the budget takes the brightest hundred stars of each
night, and where two nights share a fifth of a field two lists of a hundred hold no quad in common.
The budget escalates (100, 200, 400) and Vela SNR joins at 400, on 19.2 percent overlap at 0.28 px
rms. HD 71272 refuses at 400 and again at the 500-star detection cap, where the matcher is exhausted
rather than starved; the fix there is the coordinate seed the plan named, which needs a plate solve
first because a retained master carries `STACK_N`, `OBJECT` and `DATE-OBS` and no WCS at all. So seven
pairs over two skies, and the deviation is recorded in `arms/x2-train-7.txt` and the arm's header.

**3. The conditioning range is no longer one sky's master depth.** The pair export writes injected
draws of night A into the sub slots (`--inject-draws 8`), at 0.5 to 3 times that night's own measured
noise, log-uniform. The anchor is the pair's OWN difference statistic rather than a MAD over a master,
which reads a gradient as noise. The plane now spans a range instead of a point, and the input
distribution becomes the supervised arm's own, which is what makes the arm below a one-axis test
instead of a two-axis one.

**Measured on the prepared cache, though, this precondition is only PARTLY met**: the injected inputs
run p5 0.33, median 0.76, p95 1.94, against a deployed 0.09 to 0.83 and the WIDE cache's p5 0.10. A
draw can only ADD noise, so a pair's floor is its own quieter night plus a little, and warping,
PSF-matching and level-matching move that further up. Everything the arm says is therefore said at
plane 0.33 and above. It does not touch the CONTRAST -- both arms train on identical inputs -- but it
does mean neither arm is a deployable model, and it is why the numbers below are read as a comparison
and never as a score.

**4. The three-frame measurement, run BEFORE the seeds and reported whatever it said.** Two frames of
one sky cannot say what a night's deviation is made of: their difference drops what they share and
keeps what they do not, and there is no second equation. Three give one, because
`cov(A - B, A - C) = var(a)` drops every term carrying another night. `tianwen dataset pair` takes a
third night (`--pair "A::B::C"`) onto the pair's own grid, in one set of units under one MTF, PSF
matched one-sidedly to the pair's width; `n2n_threeframe.py` splits each night's own deviation by
spatial scale. On 120 cells of the Rim triple (2026-02-16 / 02-18 / 02-20):

| night | own deviation (sigma) | pixel-scale | structured | structured share of variance |
|---|---|---|---|---|
| 2026-02-16 | 0.01201 | 0.01084 | 0.00517 | 18.6 % |
| 2026-02-18 | 0.01271 | 0.01207 | 0.00397 | 9.7 % |
| 2026-02-20 | 0.02059 | 0.02002 | 0.00483 | 5.5 % |

**Five and a half to nineteen percent** of what a cross-night target adds is not pixel-scale. Two
things it cannot see, both stated before the number was read: a component shared by all three nights
(one master dark calibrating every one of them) cancels in every difference, and a fixed-pattern
residual is pixel-scale and lands in the same bin as photon noise, so this is a LOWER bound on the
non-photon part. The pre-registration named a third as the level at which the tax would outweigh what
independence buys, so the measurement RAISED the arm's confidence from low to medium before it ran.

**The arm itself is one axis.** `x2` and `x2ctl` train on the same cache, the same cells and the same
injected draws of night A, and differ in which frame the loss regresses onto: night B, whose noise is
independent of the input's, or night A, the night the input was degraded from, which is the supervised
regime. `n2n_smoke.py --synthetic-target {master,half-a,half-b}` is the whole of the difference.

**The result: the independent target is not better, it is worse, and by a lot.** Same cache, same
cells, same injected draws, same recipe, three seeds each, and the only difference is which frame the
loss regresses onto.

| final gate (val = the held-out HD 74167 pair) | seed 0 | seed 1 | seed 2 |
|---|---|---|---|
| x2, target night B (independent noise) | 1.07x noise, faint amp 1.08 | 1.04x, 1.17 | 1.07x, 1.06 |
| x2ctl, target night A (the input's own night) | 0.94x, 0.94 | 0.92x, 0.91 | 0.88x, 0.90 |

Every control seed removes noise; every x2 seed ADDS it. On eval4b it is the same story with an
observer that never trained: x2ctl removes 5.3 / 6.8 / 9.5 percent at full strength, spending 0.2 to
1.7 of the extended column at 2 to 6 percent removed, while **x2 removes -9.5 / -6.2 / -6.2 percent**,
so no matched operating point exists to compare at and the amplitude columns read as dashes. The
pre-registered kill ("x2 is no better than x2ctl across three seeds") fires, and this time the
inference the arm-X kill could not license does follow: the two arms differ in exactly one thing.

**Why it fails is visible in HOW it fails.** A noisier target costs gradient variance, which slows
learning; it does not make a model amplify. Amplifying, with faint amplitude ABOVE one and the residual
correlation pinned near -0.85 for most of training, is what learning a systematic looks like. The
target is another night, and a night carries a smooth field of its own -- the structured 5.5 to 18.6
percent the three-frame measurement put a number on before the seeds ran. That term is not zero-mean
given the input: it is a deterministic function of position, so the net can learn it and does, while
the photon noise it was meant to average away is the part that stays. N2N's unbiasedness needs the
target's deviation to be independent of the input AND to have zero conditional mean; a per-night
gradient satisfies the first and fails the second.

**One axis is not quite one axis, and the check is running.** A cross-night target brings its night
with it, and measuring the prepared cache says the target night is 1.2 to 4.7 times noisier than the
input's in every pair (median 2.25x). So X2R, pre-registered in `run-x2r.ps1` and committed before
x2ctl had finished, is the same seven pairs with the nights SWAPPED, which takes that ratio to 1.19.
**It answers cleanly, and it answers against the depth explanation.** With the asymmetry cut from
2.25x to 1.19x, the independent-target arm gets WORSE, not better, and the control gets better:

| gate at 4000 steps | independent target (night B) | shared target (the input's own night) |
|---|---|---|
| X2, target 2.25x noisier | 1.07 / 1.04 / 1.07x | 0.94 / 0.92 / 0.88x |
| X2R, target 1.19x noisier | 1.30 / 1.25 / 1.25x | 0.92 / 0.85 / 0.86x |

On eval4b at full strength X2R removes **-20.9 / -21.7 / -25.7 percent** against its control's +3.2 /
+8.3 / +9.1, and its EXTENDED column reads -67.6 / -67.6 / -71.4: it is not merely failing to denoise,
it is manufacturing structure at nebulosity scale. That is the smooth-field signature the three-frame
measurement predicted, seen directly. An independent target loses at both signs of the depth
asymmetry, so the depth asymmetry is not what decided it, and H8 is refuted rather than parked.

**What H8 got right and what it got backwards.** It was right that a same-session target shares noise
with its input; every arm here confirms that a model trained against one learns to keep that noise.
It was backwards about the consequence. Removing the sharing does not lift a ceiling, because the only
target available without it is another night, and a night is not the same scene plus independent noise:
it is the same scene plus independent noise plus a smooth field of its own. N2N needs both halves of
its premise, and that field keeps the first (independent of the input) while failing the second (zero
conditional mean). The place left to look for the master-depth gap is not the target's noise; it is the
pool, which is what E9 found the same night.

Artefacts: `D:/Astro-Dataset/pairs-x2` (seven pairs plus the held-out one, 45 and 120 cells, eight
injected draws each), `D:/Astro-Dataset/pairs-triple`, `C:/temp/e2/x2.log`, `C:/temp/e2/threeframe.json`,
`C:/temp/e2/scripts-x2/`, `C:/temp/e2/starsplit-x2-eval4b.txt`,
`C:/temp/tianwen-scratch/n2n-x2/x2_s{0,1,2}.pt` and `x2ctl_s{0,1,2}.pt`, `D:/Astro-Dataset/pairs-x2r`
and `C:/temp/tianwen-scratch/n2n-x2r/` (the reversed arm).

### 2026-09-25: Probe BB, the shipped model on broadband fields, and what the pool already held

*Corrected 2026-09-26 ("what went wrong in Probe BB and E10"): the extended gap below is blended stars on the SMC fields and a failed catalogue match on Carina.*

`2026-09-25-full` is the first bake with broadband colour sessions in number (53 of 121: IDAS LPS-D3,
UV/IR cut, Baader Semi-APO, two unidentified broadband filters). Probe BB asked, with no training,
whether the shipped `e2_wide_s2` denoises them or whether broadband is the pool's gap
(`run-bb-probe.ps1`, pre-registered in its header). Of the 14 broadband sessions the bake holds out as
test, four can be scored (a drizzled session needs 120 subs for halves): `arms/bb-eval-4.txt`, four
fields on three rigs, 60 cells each, scored beside eval4b in the same run.

**Removal transfers.** At full strength wide_s2 removes 18.5 / 34.2 / 29.4 / 31.3 percent of the noise
on the four broadband fields against 20.9 to 33.5 on eval4b's four, and adds noise on none. Neither of
the rule's first two clauses (under half the eval4b median on two fields, noise added on any) fires.
Lagoon sits at plane 0.98, above everything WIDE trained on (0.07 to 0.62), and is the best-removed
field, so an input above the trained plane range costs nothing here.

**The structure economy does not.** The third clause fired on the pooled table: at 4 / 10 percent
removed, extended peaks cost 2.7 / 7.1 on broadband against 0.4 / 1.0 on eval4b, stars and compact no
worse. A pooled matched point is a mixture of operating points (arm X), so it was re-read per field
(`run-bb-perfield.ps1`, `--only`), wide_s2, amplitude spent at 4 and 10 percent removed:

| field | removed at full | stars 4 / 10 | compact 4 / 10 | extended 4 / 10 | extended peaks |
|---|---|---|---|---|---|
| bb: QHY294C SMC 2026-08-01 | 18.5 | 2.1 / 5.7 | 3.3 / 9.1 | 1.5 / 5.4 | 294 |
| bb: Uranus-C Lagoon 2023-08-03 | 34.2 | 4.3 / 11.0 | 4.7 / 12.0 | 1.6 / 4.6 | 327 |
| bb: Uranus-C SMC 2023-07-29 | 29.4 | 1.6 / 4.3 | 2.7 / 6.9 | 1.6 / 4.1 | 526 |
| bb: ASI585MC Carina 24 mm 2025-03-19 | 31.3 | 3.9 / 9.8 | 3.7 / 9.5 | 3.9 / 9.9 | 591 |
| e4b: HIP-34710 | 33.5 | 3.2 / 8.2 | 4.3 / 10.7 | 0.5 / 1.5 | 589 |
| e4b: HIP-85088 | 25.1 | 3.0 / 7.7 | 3.3 / 8.4 | 1.0 / 2.1 | 1030 |
| e4b: V1045 Ori | 28.6 | 2.8 / 6.6 | 3.1 / 7.9 | 0.1 / 0.4 | 1234 |
| e4b: eta Car | 20.9 | 4.9 / 13.9 | 5.7 / 15.3 | 0.2 / 0.6 | 924 |

No broadband field spends as little on extended structure as any narrowband one, Lagoon's real
nebulosity included, while stars and compact detail sit in one range across both. v19d, the model
before E2, spends 3 to 4 at 4 percent on EVERY field of both sets; warped and wide keep the
narrowband advantage (0.1 to 1.0) and lose it on broadband. So what E2's recipe bought on structure is
a narrowband property. On the 24 mm Carina the extended column costs exactly what a star costs (9.9
against 9.8 at 10 percent), the signature of blended stars rather than nebulosity: the column may be
reading a different population on a dense broadband field, which step 2's kill names as the next
suspect.

**Two corrections the probe forced.**
- *The pool was not 100 percent narrowband* (fact 2, H4). Eight of WIDE's 17 sessions, and so of the
  shipped model's, are the 2024 Vela SNR mosaic, IDAS LPS-D3 on the ASI533MC: P4, P5, p7 and p9 are
  curated under that filter now, and P1 to P3 and P6 are the same mosaic, rig and settings under their
  unsorted names. The shipped model saw one broadband mosaic from one rig and still spends on broadband
  extended peaks like on stars. H4's "SV545" SMC night is this bake's QHY294C SMC 2026-08-01 (the
  frames say `INSTRUME = QHY294PROC`), so H4's step 1 is this probe.
- *E2 and WIDE trained on two sessions their own bake held out as test.* HD-71526 2026-02-10 and
  Lobster Nebula 2025-05-09 are in `2026-09-full/test-sessions.txt` and in `arms/e2-train-8.txt`. Neither
  is in eval4, eval4b or bb-eval-4, so no reported number is contaminated, but the shipped model has
  seen them and a future test on that split must drop them. `2026-09-25-full` also holds out Vela SNR p7;
  step 2 excludes all three.

**Step 2 is running** (`run-bb-arm.ps1`, E10, pre-registered in its header and committed before the
export): WIDE on this bake's ids minus the three test sessions (`arms/bb-ctl-14.txt`) against it plus
ten ASI533MC broadband sessions inside WIDE's plane range (`arms/bb-add-10.txt`), from one export, the
E2 recipe, seeds interleaved and compared at final weights. Primary: M, the mean over the four
broadband fields of extended spent at 10 percent removed (4 percent on a field where any seed never
reaches 10, which puts SMC 2026-08-01 at 4 for everyone); prediction, the arm lowers M by at least
2.4 points (half the gap), with stars, compact, full-strength removal and eval4b's extended column
inside the control's seed spread. **Seeds from the spread, not a default:** over the twelve
final-weight seeds on disk (wide s0 / s1 / s2 final, warped s0..s8), M's pooled within-recipe sd is
0.62 (10 dof; wide 0.99 on three, warped 0.48 on nine), which at d = 2.4 asks for two seeds per arm, so
the pre-registered floor of six holds. The shipped gate-selected s2 and its final weights read within
0.1 of each other on every field. **The gap is not wide_s2's seed draw:** over the same twelve seeds,
M on the broadband fields runs 4.67 to 6.77 and the same quantity on eval4b's four runs -0.20 to 4.38,
no overlap. Narrowband M is the noisier of the two (seed sd 1.39, warped 0.15 to 4.38), so step 2's
guardrail (c), eval4b's extended column inside the control's spread, is a loose check by construction.

Artefacts: `C:/temp/e2/bb-condpool.txt`, `bb-starsplit-n2n-bb-eval4.txt`,
`bb-starsplit-n2n-e2-eval4b.txt`, `bb-perfield-*.txt`, `bb-seeds-*.txt`, `scripts-bb-probe/`;
`C:/temp/tianwen-scratch/n2n-bb-eval4` (250 cells, 1.01 GiB); the broadband masters solved into
`C:/temp/e2/gaia/solved-2026-09-25-full`; step 2's export `D:/Astro-Dataset/degraded/bb-arm`.

### 2026-09-26: Probe BB step 2, the broadband arm, KILLED

*Read the next entry first: this primary rests on a column that was blended stars on these fields.*

`run-bb-arm.ps1` ran as pre-registered: one export of `2026-09-25-full`, the control
(`arms/bb-ctl-14.txt`) and the arm (the control plus `arms/bb-add-10.txt`), six seeds each,
interleaved, scored at final weights on the four broadband and four eval4b fields per field. It took
2 h 04 for the export (32 sessions: the named 26 plus the pier-side views of sessions that flipped,
which the prepare's exact names leave unused) and 11.5 min per seed.

**The primary does not move, and not toward the prediction.** Every broadband field is read at 4
percent removed for every seed, because on each at least one seed never reaches 10. M, arm minus
control, is **+0.43, 95 percent interval [-0.48, +1.35]** (Welch, df 6.9): the ten broadband sessions
did not lower the extended cost on broadband fields, and the point estimate is the wrong side of zero.

| field (extended spent at 4 percent removed) | control, six seeds | arm, six seeds |
|---|---|---|
| ASI585MC Carina 24 mm | 3.98 (3.50 to 4.80) | 4.45 (3.20 to 6.40) |
| Uranus-C Lagoon | 1.67 (0.90 to 2.60) | 2.37 (1.40 to 3.70) |
| Uranus-C SMC 2023 | 2.13 (1.70 to 2.60) | 2.35 (1.40 to 3.50) |
| QHY294C SMC 2026 | 2.53 (1.90 to 3.10) | 2.88 (1.50 to 4.00) |
| **M** | **2.58, sd 0.37** | **3.01, sd 0.83** |

**The kill's threshold was set at the wrong operating point, and the verdict survives correcting it.**
d = 2.4 was half the shipped model's gap at 10 percent removed; the header's own fallback moved the
read to 4 percent, where the WHOLE gap is about that size (these controls: 2.58 on broadband against
0.23 on eval4b). Rescaled to half the gap where it was read, 1.18, the interval's lower bound (-0.48)
still excludes it. A pre-registered d must be stated at the operating point the read will actually be
made at, or with its fallback rescaled alongside it.

**Guardrails.** (a) holds: stars and compact at matched removal sit inside the control's spread on
all four broadband fields. (b) FAILS on every field: at full strength the arm removes 8.4 / 17.1 /
12.3 / 16.7 percent of the noise on the broadband fields against the control's 15.6 / 32.5 / 24.5 /
36.9, and about half the control's on eval4b as well (10.2 to 15.5 against 16.6 to 27.5). Five of six
arm seeds fail the gate's noise criterion against one of six controls, which is the same fact seen
from the val. (c): V1045 Ori's extended column sits just above the control's range; eta Car is
unreadable because arm s3 never reaches 4 percent removed there.

**So the arm is a gentler denoiser that is no cheaper on structure at the point both can reach.** What
made it gentler cannot be separated here: the ten sessions' content (a star cloud, a globular, 35 mm
fields dense with stars, which reward leaving small things alone) or the second stated difference, 1080
cells against 630 under the same 4000 steps. Either way broadband diversity on a known sensor is not
the lever for H4 step 2, and the header's next suspect stands: what the extended column IS on a dense
broadband field, where on the 24 mm Carina it costs exactly what a star costs. That is a metric
question to settle before any further broadband training.

**A per-bake fact the export surfaced, not predicted:** on this bake the real half-master pairs
measure band1/band0 = 0.257 and real sub pairs 0.270, against 0.619 and 0.818 on `2026-09-full`,
while the injected draws stay at 0.444. The injector's `--warp-sigma 0.5` was calibrated on bilinear
bakes; this bake's masters are Lanczos-3 (the default since 7.1), which leaves noise nearly white,
so the likely reading is that the injected noise is now MORE correlated than the real noise it stands
for. Both arms share it, so the comparison stands, but a model meant for Lanczos masters should be
trained against a shape re-measured on them (`reference_injected_noise_shape_calibration`).

Artefacts: `D:/Astro-Dataset/degraded/bb-arm`, `C:/temp/tianwen-scratch/n2n-bb-{ctl,arm}/`
(`bb_{ctl,arm}_s{0..5}.pt`, `_final.pt` where the gate passed, `_bestprobe.pt` where it did not),
`C:/temp/e2/bb-arm.log`, `C:/temp/e2/bb-arm-score-*.txt`, `C:/temp/e2/scripts-bb-arm/`.

### 2026-09-26: what went wrong in Probe BB and E10, and E11

Both reads above rest on a column that, on these broadband fields, was not measuring nebulosity. Four
mistakes, the costliest first.

**1. The arm was built to close a gap the metric made.** `n2n_starsplit.py --audit-extended` (added for
this) asks how often each population sits within 2.5 px of a catalogued star (BP under the session's
match cap + 1), against random positions in the same cells:

| field | extended peaks beside a catalogued star | chance | reading |
|---|---|---|---|
| bb: QHY294C SMC 2026 | 87 percent (53 with two or more) | 31 | blended stars |
| bb: Uranus-C SMC 2023 | 84 (48) | 24 | blended stars |
| bb: Uranus-C Lagoon | 71 (40) | 59 | mostly structure |
| bb: ASI585MC Carina 24 mm | 3.9; 3.8 percent of ALL peaks match, under the 5.3 floor | 9.2 | no catalogue match at all |
| e4b: the four narrowband fields | 19 to 35 | 31 to 41 | structure, at or below chance |

So the probe compared nebulosity on the narrowband side with blended stars on the broadband side, and a
denoiser that spends on a blend what it spends on a star is right to. Carina's match failed because its
master was solved by ASTAP and carries a TAN-only WCS over a 25 x 15 degree lens field (#399 is taking
SIP terms from the solver's output), so catalogue positions drift off the stars away from the centre.
**The probe printed the warning that should have stopped this** ("a confirmed fraction near a session's
floor is luck, not stars") beside Carina's 3.8 against 5.3, and Carina carried the largest weight in M;
and three of four fields read an extended cost equal to their star cost. The step-2 header named the
metric as the kill's "next suspect", which put the check after the arm instead of before it.

The split is fixed (commit "fix(training): starsplit drops a plate its catalogue cannot match, and never
calls a blend extended"; `--legacy-split` reproduces every older table exactly): a plate whose confirmed
fraction does not clear twice its floor leaves the split as an unsolved one does, and a broad unmatched
peak beside a catalogued star is a blend, filed as compact. On bb-eval-4 that leaves **37 / 94 / 84
extended peaks** on the SMC 2026, Lagoon and SMC 2023 fields where there were 294 / 327 / 526, and
Carina out: these four broadband fields hold almost no nebulosity the metric can see, so **no structure
claim can be made on them either way**. eval4b keeps 458 to 953 per field.

**2. Nothing was trained to convergence, and the arm got 1.7x the data in the same budget.** The trainer
anneals a cosine to zero at `--steps`, so every curve flattens at step 4000 by construction. Val noise
was still falling when it did: E10's controls 0.01 to 0.02 in their last 1000 steps, the shipped WIDE
run's s0 and s1 0.87 / 0.89 at 3000 against 0.86 / 0.88 at 4000, and the three WIDE seeds ended 0.75 /
0.86 / 0.88, a seed spread no recipe difference here has matched. The one step study on record
(`ai-denoise-deconv.md`, "s1600 / s2400") ran shorter, never longer, and found that steps buy RANGE
while the trade at matched noise stays put. E10's arm lost exactly range.

**3. The injected shape did not match the bake** (0.444 against 0.26; the E10 entry). Shared by both
arms, and E2 found shape wins nothing on the old bake, so it cannot explain the difference; it does
mean every model trained on `2026-09-25-full` learned noise more correlated than its masters carry.

**4. The effect size was stated at 10 percent removed while the read fell to 4** (the E10 entry).

**What survives.** Probe BB step 1 PASSES on what can be measured: the shipped model removes as much
noise on the broadband fields as on eval4b and spends the same on stars and compact detail. The
structure half is untestable on these fields, so H4 cannot be killed or confirmed on structure until a
broadband eval field holds real nebulosity at a scale the split can see. E10's primary is unreadable
under the fixed split; its range finding stands and is what item 2 predicts, which E11 tests.

**E11** (`run-steps.ps1`, pre-registered before any checkpoint): the E10 control cache and recipe at
16000 steps instead of 4000, four seeds, final weights, scored with the fixed split beside the six
4000-step controls. Primary: R, full-strength removal averaged over all eight fields (24.67 at 4000
steps, seed sd 3.67); prediction G >= +8 with stars and compact at matched removal no worse and a
smaller seed spread; kill if the interval's upper bound is under +5.

**E11 was superseded before its first checkpoint, and E12 replaces it.** Its only seed died at step
~4800 when the running script was stopped to end the run after that seed: the script owned the
trainer's output pipe, so the trainer died on its next print (run scripts now stop between seeds through
a stop file, never by stopping the process). The partial log still answered the question it was asking.
The same seed on the same cache read **0.72x** val noise at step 4000 under the 16000-step cosine
against **0.85x** under the 4000-step one, and passed the gate there, below every 4000-step control's
final value (0.76 to 0.85). 16000 would have been a number chosen in advance too, so **E12**
(`run-converge.ps1`) trains to convergence instead. `n2n_smoke.py --schedule plateau` holds the rate,
scores the training objective on 240 fixed val cells and two fixed draws every 500 steps, judges the
mean of the last three scores (one score moves 38 percent between evaluations from weight jitter alone),
halves the rate after four scores without a 0.1 percent gain, and stops at the plateau after the fourth
halving; `--steps` (60000) is only a cap. Four seeds, final weights, scored with the fixed split beside
the six 4000-step controls, with E11's primary and kill.

**E12's result (2026-09-26 14:27): not killed, and the predicted gain did not appear; what convergence
buys is cheaper quiet, not more of it.** All four seeds ran well past 12000 steps before the rule
stopped them (37500, 43000, 26000, 28000; prediction 1 holds), and the held-out objective kept falling
long after step 4000 (seed 0: 1.89e-5 at step 11000, 1.25e-5 at its best, step 33500). But R, the
full-strength removal averaged over the eight fields, is 25.30 against 24.67 for the six 4000-step
controls re-scored in the same pass: G = +0.63, 95 percent interval -6.5 to +7.8, so prediction 2 (at
least +8) fails, and the seed sd is 5.00 against 3.67, so prediction 4 fails. Neither kill fires: the
interval's upper bound is above +5, and the matched-removal check fails on ONE field, V1045 Ori, where
every converged seed spends more compact amplitude than every control at 4 and 10 percent. On the other
six fields the split can read (Carina-Wide 2025-03-19 drops out of it), the converged models spend LESS
to buy the same quiet, most clearly on eta Car (stars at 10 percent removed: 6.4 to 8.5 against 14.0
to 31.6), both SMCs and Lagoon-and-Trifid. So a converged run keeps more of the frame at a given
removal without removing more at full strength, and its full-strength removal varies more between
seeds (HIP-85088: 8.0, 7.6, 14.0 and 38.8). A reading, not a measurement: the training objective (L2
against injected noise) and R reward different things, and convergence optimised the one R does not
see; the frontier is where it shows. This also sets the sizing E13's pre-registration defers to: 2.8 x
5.00 x sqrt(2/3) = 11.4 points of R, which three seeds an arm cannot resolve, so E13's readable claims
are its frontier ones.

**E13, the varied pool** (`run-pool.ps1`, pre-registered 2026-09-26 before its export): what a model meant
for any sensor needs once runs converge, raised by the user ("more variety needs more signal and more
features"). Two past negatives about exactly those levers were read at the broken budget: band
conditioning was rejected because it "converges far more slowly" and its planes were "nearly
redundant, because level dominates shape" on a pool whose injected shape never varied, and capacity was
only ever tested on N2N pairs. The pool is 81 train-split colour sessions on 7 cameras
(`arms/pool-train.txt`); it holds out every session sharing a night and a camera with an eval session,
and five eval sessions (HIP-34710, HIP-85088, V1045 Ori, eta Car 2026-02-20, Rim 2025-05-02) are
themselves in this bake's train split, so a whole-bake pool would have trained on the eval. The export
varies the injected shape per draw (`tianwen dataset degrade --white-fraction 0.25 --warp-sigma 0
--warp-sigma-max 0.7`), measured on this bake with `--measure-shape`:

| injected | band1/band0 |
|---|---|
| white | 0.218 |
| warped, sigma 0 / 0.5 / 0.7 / 0.8 / 1.0 / 1.5 | 0.314 / 0.433 / 0.653 / 0.756 / 0.952 / 1.411 |
| real masters | 0.26 (this Lanczos bake) to 0.62 (the bilinear one) |

so the range stops at 0.7, and every export before this (0.5) sat at 0.43 whatever the bake. Three
converged arms from one cache, seeds interleaved: `pool` (base 32, one level plane), `poolb` (band
conditioning), `pool48` (base 48), scored on twelve fields beside E12's converged controls.

**Deviation, before any training (2026-09-26 11:27): 78 sessions on 6 cameras.** The export refused three
sessions as "not linear" and prepare stopped on the list naming them. None of the three is stretched:
each retained master carries an exact-zero canvas ring (0.3 to 3.5 percent of its pixels), and the
linearity test the exporter shares with the runner (`ChunkedNafnetRunner.NeedsStretch`, the median of
channel 0 minus its MINIMUM) takes that ring as the floor, so a bright sky reads 0.20 to 0.26 against
the 0.125 threshold. Ringless masters of the same camera and night read 0.06 with skies as bright
relative to their peaks (0.26 to 0.29). Dropped: the ASI462MC Helix of 2024-08-18, that camera's only
session, so the ASI462MC is now a camera the pool never saw; the ASI585MC Helix of 2024-09-03; the
ASI585MC SMC of 2024-10-02. Kept that way on the user's call (2026-09-26), rather than a ring fix and a
re-export. The predictions stand as written. The export also measured its own mix: the
varied shape averages band1/band0 0.332 over its draws, against 0.270 for real sub pairs and 0.257 for
real half-master pairs of this bake, so the pool's injection is on average more correlated than the
bake's real noise, as intended at the range's upper end. **The ring blindness is not E13's alone**: the
same test gates the N2N runner at inference and the tile exporter, so a master with a ring and a bright
sky is handed to a net unstretched, and a ringed master that passes is stretched from a floor of 0
(`MtfStretch` subtracts the channel minimum) rather than from its own darkest sky. **Fixed the same day**
(`docs/known-limitations.md`): the pre-stretch measures covered pixels only. Every export before the fix,
E13's included, stretched a ringed master from the wrong floor (108 of the bake's 190 floors move) and
exported the Carina-Wide 2025-03-19 eval field unstretched; scores on one cache stay comparable with
each other, and a re-exported eval cache will move Carina's absolute numbers.

**E13's result (2026-09-27 07:48): no prediction holds, and the varied pool moves removal between fields
rather than adding to it.** Scored on ELEVEN fields: eval4's 24mm ASI585 session does not plate-solve
(recorded 2026-09-05 above), so the split cannot score it, and it is excluded for good (the user,
2026-09-27; `run-pool.ps1`'s second deviation, the thresholds keep their count of 8). Its solve also
stalled the scoring at 9 of 12 on a wedged WSL service (#977), and the last four were re-run by hand
(`run-pool-rescore.ps1`). Every scored model is its FINAL weights, as pre-registered: `n2n_smoke.py`
writes the final weights to `<out>.pt` when no probe passes its gates (all three `poolb` seeds and
`pool48` s0, gentle models that never reached the noise threshold) and to `<out>_final.pt` otherwise,
and the scoring picks the right one either way.

| arm | R, mean full-strength removal over 11 fields | seed sd |
|---|---|---|
| `pool` (78 sessions, varied shape, level plane) | 21.74 | 1.26 |
| `poolb` (band planes) | 18.56 | 0.17 |
| `pool48` (base 48) | 14.95 | 5.99 |
| E12's converged `conv` | 25.30 | 4.11 |
| E10's 4000-step controls | 21.74 | 3.24 |

No difference clears the 11.4-point sizing, so there is no R claim either way. Prediction by prediction:
- **pool vs E12 fails.** Predicted R at least E12's on the four bb-eval-4 fields; it is far below on
  three: Lagoon-and-Trifid 2023-08-03 4.0 against 28.5, Carina-Wide 2025-03-19 13.3 against 30.7, SMC
  2023-07-29 15.7 against 26.4 (SMC 2026-08-01 15.3 against 13.2). The frontier is better on three
  fields (SMC 2023-07-29, HIP-85088, eta Car), worse on one (Statue of Liberty), inside or mixed on
  five, and unreadable on two, because `pool` never reaches 4 percent removal on Lagoon or Carina-Wide.
- **poolb vs pool: short of 8, and the kill does not fire either.** A better frontier on four fields
  (HIP-85088, eta Car, Rim 135 mm, Statue of Liberty), worse on Horsehead, R 3.2 lower: band
  conditioning buys a gentler model that spends less on some fields, not a better one on most.
- **pool48 vs pool is not a verdict on capacity.** Worse frontier on 8 of 11, better on none, but two of
  its three seeds never trained: they stopped at steps 14000 and 16000 with their best held-out
  objective at steps 4000 and 6000, about twice `pool`'s (2.05e-5 and 2.18e-5 against 1.12e-5 to
  1.17e-5). Base 48 does not train at this recipe's rate; the one seed that converged (1.11e-5) sits
  inside `pool`'s range on R.

**The finding is the redistribution.** Per field, `pool` removes far MORE than E12's models on HIP-34710
(44.9 against 25.3), HIP-85088 (35.4 against 17.1), Horsehead (24.0 against 17.9) and Rim 135 mm (13.7
against 8.4), and far LESS on three bb-eval-4 fields, eta Car (8.2 against 20.4) and the Statue of
Liberty (34.4 against 49.6), all well outside the seed spreads. The leading explanation is untested:
with the injected shape varied, the model leans on its level plane to decide how much to remove, and
reads the Lanczos-bake fields as quiet. **Next, before any model trains on the post-fix pool
(`n2n-pool-rf`, prepared 2026-09-26):** score `pool` on Lagoon with the level plane raised, and see
whether its removal returns. (Never run, and no longer needed: E14 trained on the post-fix pool without it and found the
redistribution is not the ring, and E15 kept E12's recipe to ship. Noted 2026-10-11.) Carina-Wide's numbers are suspect for every arm (exported unstretched,
above). For shipping, E12's recipe remains the best by R.

**E14, the ring fix alone** (`run-poolrf.ps1`, pre-registered 2026-09-27 before any checkpoint): E13's
`pool` arm again, flag for flag, on `n2n-pool-rf`, which holds the same 78 sessions, val pair, degrade
flags and seed as `n2n-pool`; only a ringed master's stretch differs. So `poolrf` against `pool`, seed for
seed, is what the fix buys in training. Its predictions: on ring-fixed eval caches, R no lower than
`pool`'s beyond 2.8 x pool's seed sd x sqrt(2/3) and the frontier no worse on 8 of 11 fields (KILL: lower
by more, and the fixed stretch itself costs removal); on the old caches, no better; and E13's
redistribution is not the ring. The three seeds converged in 54 minutes each (seed 2 stopped at step
20500). **A deviation before any ring-fixed score:** the ring-fixed caches come from 2026-09-25-full
for all eleven fields, because the eval4b and eval4 tiles came from bakes of older code
(2025-2026-organized, 2025-2026-darkscaled) that cannot be re-exported ring-only without porting the
stretch out of the product; for those seven fields old against ring-fixed also changes the bake. A ring
census picked the six eval sessions whose stretch moves (Carina-Wide, which the old export left
unstretched; HIP-85088; V1045 Ori; eta Car 2026-02-20; Horsehead; the Skull session that is eval4's
"Statue of Liberty" field) for a restack; the other five keep their tiles.

**On the old caches** (all 16 models re-scored in one pass; `pool`, `conv` and `ctl4k` reproduce E13's
numbers exactly): `poolrf` R 18.83 (seed sd 4.29) against `pool` 21.74 (sd 1.26), paired by seed -6.15,
-2.70 and +0.13, 2.91 points down against a 2.88 threshold, so prediction 2 holds. The frontier is inside
`pool`'s range on seven readable fields, better on V1045 Ori and worse on eta Car. The seed spread is the
new thing: 3.4 times `pool`'s.

**E14 on the ring-fixed caches**, the primary read (all 16 models in one pass, `run-poolrf-score.ps1 -Domain
rf`, 2026-09-27): **not killed.** `poolrf` R 22.52 (seed sd 4.91) against `pool` 23.75 (sd 0.89), paired by
seed -5.75, -0.26 and +2.34, so 1.23 points down against a 2.04 threshold (2.8 x 0.89 x sqrt(2/3)): the
fixed stretch does not cost the pool recipe removal. The frontier clause is met only by counting what
cannot be read: `poolrf` is worse than `pool`'s seed range on eta Car and the Skull, better on Horsehead,
inside on six, and two fields are unreadable (no model reaches matched removal on Carina-Wide, one `pool`
seed misses it on Lagoon), so 9 of 11 are "no worse" as written and 7 of the 9 readable ones are. The
redistribution is not the ring (prediction 3): against E12's `conv`, `poolrf` still removes far more on
HIP-34710 (39.8 against 22.1) and far less on eta Car (12.9 against 22.5) and the Skull (25.6 against
64.4); HIP-85088 narrows to 28.2 against 24.2, inside `conv`'s spread. The seed spread grew again, to 5.5
times `pool`'s, most of it seed 0 (R 17.0). **E12's `conv` leads in this domain too, at 29.18 (sd 4.53)
against `ctl4k` 23.22**, having never trained on the fixed stretch, which is what E15 is for.

**E15, E12's recipe on data that matches inference** (`run-e15.ps1`, pre-registered 2026-09-27 before the
export): the E10 control cache re-exported after the fix as `n2n-bb-ctl-rf` (the same 16 sessions, bake,
degrade flags and seed, so the same cells, which the script proves against `n2n-bb-ctl`'s cell keys before
training), then `run-converge.ps1`'s line exactly, four seeds, final weights. The ring census moves 9 of
the 16: eight of the fourteen training sessions (the seven 2024 Vela SNR panels on IDAS LPS-D3 and the
Pleiades, all broadband) and Triangulum, the observed val session; the gate session and the six narrowband
training sessions keep their floor. Scored in one pass on E14's eleven ring-fixed fields beside every
earlier model and the shipped `e2_wide_s2` (a reference, no prediction). Threshold 2.8 x 4.53 x sqrt(2/4)
= 8.97 points of R, so four seeds settle nothing smaller. Predictions: (1) `convrf` no lower than `conv`
beyond it (KILL: lower by more, and no post-fix model of this recipe ships until that is understood); (2)
the frontier no worse than `conv`'s on all but at most two of the fields both can read; (3) `convrf` above
`poolrf` on R, so the recipe to ship stays E12's; (4) its seed sd under 6.8, 1.5 times `conv`'s; (5) what
moves, moves most on the four bb-eval-4 fields, because the moved training sessions are the broadband ones.
Whether `convrf` replaces the shipped model is decided after the read, on the frontier against
`e2_wide_s2` and a look at 1:1. (Settled since: `convrf` did not ship; `convmapb_s2` replaced `e2_wide_s2` on
2026-10-01.)

**E15's result** (2026-09-28; 21 models in one pass, and `conv`, `poolrf`, `pool` and `ctl4k` reproduce
E14's ring-fixed values to the digit, so the CLI rebuilt at this HEAD moved nothing). The export matched
16 sessions plus the pier-flip variants of three of them (22 in its count); the prepared cache holds
exactly `n2n-bb-ctl`'s 870 cells. **Not killed; predictions 1 to 4 hold, 5 fails.**

| | R | seed sd | vs `conv` |
|---|---|---|---|
| `convrf` (E15) | **29.78** | **0.58** | +0.60 (paired +3.98, +5.75, -3.22, -4.13) |
| `conv` (E12) | 29.18 | 4.53 | |
| shipped `e2_wide_s2` | 27.51 | | -1.67 |
| `ctl4k` (E10) | 23.22 | 3.37 | |
| `pool` (E13) | 23.75 | 0.89 | |
| `poolrf` (E14) | 22.52 | 4.91 | |

- (1) +0.60 against the 8.98 threshold (conv's sd in this pass): holds, and says nothing finer.
- (2) The frontier against `conv`: worse on eta Car, better on V1045 Ori and Horsehead, inside on seven,
  Carina-Wide unreadable (no model reaches 4 percent there). Worse on one of ten readable: holds.
- (3) 7.26 above `poolrf`: holds, so the recipe to ship stays E12's.
- (4) **The seed sd fell from 4.53 to 0.58**, the finding of the run. `conv`'s seeds disagree most on
  HIP-34710 (13.8 to 31.4), HIP-85088 (13.1 to 39.1) and Horsehead (24.9 to 49.3), where `convrf`'s span
  2 to 8 points; its seed range is narrower on nine of the eleven fields (not V1045 Ori or the Skull).
  The field pattern moved too: `conv` removes 62 to 67 percent on the Skull and 4 to 12 on Rim, `convrf`
  28 to 33 and 19 to 22. Trained on the stretch inference uses, the recipe's seeds agree.
- (5) Fails: the largest moves are HIP-34710 (+18.6), the Skull (-32.6), Rim (+11.8) and Horsehead
  (-9.3), not the bb-eval-4 fields (+0.3 to +9.4).

Against the shipped model (a reference, not a prediction): R +2.27, and at matched removal `convrf` spends
fewer stars and less compact detail on seven fields, is inside its value on two, spends more on the
Skull, with Carina unreadable. **Every seed stopped earlier than E12's** (steps 11500 to 18500 against 26000 to 43000;
seed 0's best held-out objective came at step 1500), and the objective sits about five times higher
than on `n2n-bb-ctl`, as it did for E14's ring-fixed pool: the stretch of the val tiles changed, so the
plateau rule reads a flatter curve. All four seeds passed the gate (steps 4000 to 9000).

**What the 1:1 sheets show** (`n2n_compare.py`, shipped / `conv_s0` / `convrf_s1`, each arm's seed nearest
its mean R, on the three ring-fixed eval caches): on star fields the three are hard to tell apart. **On a
bright emission core (eval4b's V1045 Ori field, the Orion Nebula) every model smooths away filaments and
dark bays that the independent half B shows**, the shipped one also turning the nebula olive, `convrf`
tinting its core highlight a pale green-white. None of the scored columns measures bright extended
structure, so no table above can see it; it is the open question before a ship.

**Detail kept** (2026-09-28, the user: "removing the filaments is not acceptable"). The star, compact and
extended columns score LOCAL MAXIMA, and a filament is a ridge, which is how every model's smoothing of the
Orion core passed every table. `n2n_starsplit.py` now reports detail kept against the independent half,
sum(Y*B)/sum(A*B), in the H2 bands (0-1, 1-2, 2-4 px) and four brightness levels (B's own low-pass), star-like
peaks masked, at full strength and at a matched 15 percent removal, with a 1 px Gaussian of the input as a
reference row. B's noise is independent of the input and the output, so 1.0 keeps the signal, below 1
smooths it, and removing noise cannot move it. `run-detail-score.ps1` ran every model on the eleven
ring-fixed fields.

- **The eval set barely holds bright structure either.** The brightest level (>= 0.60) is readable on two
  fields of eleven (V1045 Ori's Orion core and eta Car), the next (0.45 to 0.60) on four; eval cells are
  placed like training cells. And training holds none: of `n2n-bb-ctl-rf`'s 630 cells not one has a tenth
  of its pixels above 0.60 (its brightest cell's median is 0.317), and of the 78-session pool's 3510
  cells, 16 (0.5 percent). The Orion cell has 35 percent.
- **At full strength** (the operating point) the brightest level's 1-2 px band keeps 0.85 for `convrf` and
  the shipped model, 0.78 for `conv`, 0.91 for `pool`; on the Orion field `conv` and `convrf` keep 0.63 to
  0.65, less than the 1 px Gaussian (0.79). **At matched 15 percent removal the recipes are close**
  (shipped 0.93, `convrf` 0.93, `conv` 0.91, `ctl4k` 0.91, `poolrf` 0.94): the recipes share one
  detail-for-noise frontier, and a model that removes more loses more. No recipe tried so far moves it.

**Why, and the probe** (`n2n_sigmamap_probe.py`, no retraining). Every model conditions on ONE number per
tile (`with_sigma`: the MAD of the tile's darkest half, broadcast over the plane). Measured from each
field's half pairs, the stretched noise FALLS with brightness: relative to the 0.25 level, 0.79 at 0.45,
0.49 to 0.52 at 0.65, 0.22 to 0.41 at 0.85, so a bright core is told the sky's noise. Given a plane that
follows that curve (anchored to the tile's own value, continuous, low-passed at 8 px), the same
checkpoints keep far more bright detail at no cost in removal:

| brightest level, 0-1 / 1-2 / 2-4 px | tile value | per-pixel plane | removed |
|---|---|---|---|
| `convrf_s1`, Orion | 0.43 / 0.58 / 0.82 | 0.75 / 0.88 / 0.97 | 37.4 to 39.0 percent |
| `convrf_s1`, eta Car | 0.39 / 0.62 / 0.78 | 0.62 / 0.83 / 0.92 | 26.0 to 26.4 |
| shipped, Orion | 0.71 / 0.77 / 0.92 | 0.89 / 0.93 / 0.99 | 30.7 to 33.6 |

Three things the 1:1 sheets showed that the numbers did not. **A stepped plane draws contour lines**: the
first version binned the curve at 0.05, and every model painted the bins' edges into the image, which the
score counted as detail kept. **The shipped model grows magenta fringes** on the bright edges under a
smooth plane; `convrf` shows none. **On eta Car `convrf` stays blurred** with or without the plane, and
the reason is the second finding: the tile estimate there is TWICE the true noise (0.894 against 0.446 in
plane units, where Orion's is 0.448 against 0.423), because a nebula-filled tile's darkest half is
texture. Given the true noise instead (`--absolute`), the checkpoints keep all the detail and halve their
removal (eta Car 26.0 to 12.7 percent): they were trained on the same inflated estimate, so an honest one
reads to them as "barely noisy". Two defects, one cause: the conditioning plane is a texture statistic
of the tile, not the noise at the pixel.

**E16's machinery** (2026-09-28, all on stage 6). `StretchedNoise` (TianWen.Lib) is the one function for the
plane: the exporter's shot-noise model at the stretch's inverse of a low-passed level, times the stretch's slope,
the channels combined as the trainer's luminance, low-passed; pinned against injected-and-stretched noise within
1 percent from the sky to a level of 0.8. `tianwen dataset degrade` writes each draw's plane (`.sigma.f16`, the
draw's own noise, known) and the clean master's, pinned against the draws' own noise within 2 percent at shallow
depths; deeper draws measure short of the plane because the stretch clips at the master's minimum, so **every
export so far has clipped the dark-sky noise of its deep draws** (a 1.26-sub draw on the fixture lost 17 percent
of its measured noise), a property of all earlier training data. `--prepare` packs the planes (`sigma.f16`),
`--train --cond-map` conditions on them, the gate and the held-out objective too. For real frames
`StretchedNoise.EstimateCalibration` estimates a frame's noise from the frame (blocks through a 4 px high-pass,
each divided by the model's level dependence, the quiet quantile), and `tianwen dataset noise-planes` writes the
estimated planes beside a bake's master and half tiles. **Against the half pairs' own noise the estimated half
planes keep their shape across levels (V1045 Ori 0.97 to 0.98, eta Car 1.21 to 1.26) but their anchor is off by a
factor per field**, median 1.31 over eleven fields, 0.78 (Horsehead) to 2.54 (Lagoon, the uncooled Uranus-C):
a half's own stretch is not retained, so the master's stands in, and pattern noise both halves share cancels in the
truth but not in a one-frame estimate. The estimator is therefore not ready to ship behind a `--cond-map` model,
and E16a is read under an oracle anchor as well as the estimate.

**E16a, pre-registered** (`run-e16a.ps1`): E15's cells and recipe, the plane the only difference. Predictions
under the oracle anchor: (1) brightest-level 1-2 px detail kept at full strength, mean of V1045 Ori and eta Car,
at least 0.92 against convrf's 0.85 (KILL below 0.88, which an untrained convrf given the plane reaches); (2) at
0.45-0.60, convrf + 0.03; (3) R within 3 points of 29.78 (KILL: lower by more than 5); (4) the frontier no worse on
all but two readable fields; (5) under the estimate, higher R and lower bright detail than the oracle on each field
whose estimate reads high.

**E16a's result** (2026-09-28). The export and prepare took 1 h 17 min, and the cache held exactly
`n2n-bb-ctl-rf`'s cells, its tiles equal byte for byte, with a plane on all 7830 cell slots. The four seeds ran
23000 to 32000 steps (61 to 85 minutes each), against `convrf`'s 11500 to 18500. The first scoring pass lost the
oracle condition to a PowerShell splat, which passed the flag one character at a time ("E16a's oracle condition
reaches the scorer as one flag"), and was re-run. Every model that reads no plane reproduced E15's value to the
digit (`convrf` R 29.78, sd 0.58). **Under the oracle anchor, predictions 1, 2 and 4 hold, 3 misses its tolerance
in the direction of more removal, and 5 holds for removal only.**

- (1) Brightest level (>= 0.60), 1-2 px, full strength, mean of V1045 Ori and eta Car: **`convmap` 0.995**,
  against `convrf` 0.849, the shipped model 0.855 and `conv` 0.780. Holds; the kill was 0.88.
- (2) At 0.45-0.60 over its four readable fields: 0.996 against `convrf` 0.889 (needed 0.919). Holds.
- (3) R 33.22 (seed sd 2.61) against 29.78: +3.44, outside the 3.0 tolerance, and the miss is in the direction
  of more removal (the kill was lower by 5). The seeds disagree more than `convrf`'s: seed 0 reads 29.6, the other
  three 33.6 to 35.7.
- (4) The frontier against `convrf`'s seed range is better on Lagoon, eta Car and Rim, worse on V1045 Ori and
  Horsehead, and inside on five, with Carina unreadable. Two worse is the limit, so it holds.
- (5) The anchors, truth over estimate per field: Lagoon 0.39, Rim 0.53, HIP-85088 0.62, HIP-34710 0.65, SMC
  2023 0.71, the Skull 0.76, SMC 2026 0.77, eta Car 0.79, Carina 0.80, V1045 Ori 1.02, Horsehead 1.28. On each of
  the nine whose estimate reads high, the estimate removes more than the oracle (Rim 34.3 against 15.6 percent,
  Lagoon 25.8 against 14.7), and on Horsehead, which reads low, less (31.4 against 46.8), as the reasoning says.
  Bright detail does not move: 0.99 at the brightest level in both conditions.

**Under the estimate** (what the product would compute today), R is 41.21, 11.4 points above `convrf`, and the
frontier is worse on five fields and better on one. An over-read plane buys removal with faint stars: on HIP-85088
it spends 78.7 percent of the stars' amplitude at full strength against the oracle's 34.6.

**The training gate passed no probe in any seed.** Its structure criteria held only at steps 2500 to 3500, where
the gate's noise ratio was still 0.95 to 0.99 (threshold 0.82), so each seed's `.pt` is its final weights. That is
what was scored, the same rule as `convrf`'s `_final.pt`. Why the gate's one session disagrees with the eleven
fields is not yet known.

**Detail kept cannot say whether a bright level was DENOISED.** `convmap` keeps 0.99 even in the 0-1 px band above
0.45, which is also what an identity would score. So the scorer now reports the **error left** per band and level
("the scorer reports the error left per band and brightness level", added after the pre-registration and not part
of it). It is [sum (Y-B)^2 - sum (A-B)^2 / 2] / [sum (A-B)^2 / 2]: 1.0 is the input, 0 the truth, and lost signal
and noise left both count. In the oracle condition, at full strength, bands 0-1 / 1-2 / 2-4 px, arm means over the
fields every arm can read:

| level | `convmap` | `convrf` | `conv` | shipped | 1 px Gaussian |
|---|---|---|---|---|---|
| < 0.30, 11 fields | **0.32 / 0.43 / 0.59** | 0.45 / 1.01 / 1.39 | 0.46 / 0.87 / 1.20 | 0.63 / 1.08 / 1.61 | 0.39 / 1.12 / 1.52 |
| 0.30-0.45, 11 | **0.78 / 0.89 / 0.98** | 0.83 / 1.64 / 2.15 | 0.75 / 1.52 / 2.06 | 1.01 / 1.92 / 2.21 | 11.2 / 37.5 / 18.7 |
| 0.45-0.60, 4 | **0.97 / 1.00 / 0.98** | 1.39 / 4.72 / 9.92 | 1.49 / 5.32 / 11.7 | 1.27 / 4.62 / 8.21 | 10.8 / 40.9 / 15.1 |
| >= 0.60, 2 | **0.97 / 0.98 / 1.04** | 2.39 / 9.03 / 23.4 | 3.13 / 13.7 / 34.5 | 1.47 / 5.30 / 9.89 | 4.85 / 11.3 / 10.5 |

Every model before this one leaves the image WORSE than its input from 1 px up at every level above the sky, and
at the two bright levels 1.3 to 3.1 times worse in the finest band and 4.6 to 34 times in the other two: that is
the smoothing the 1:1 sheets showed, now measured. `convmap` is the first to leave less error than the input in
the sky and at 0.30-0.45, and it leaves the two bright levels as they came, neither cleaned nor damaged. Per
field, the 1-2 px band at 0.30-0.45 is lower than `convrf`'s on eight of eleven fields, higher on SMC 2026 (1.17
against 1.12), Rim (0.89 against 0.71) and Horsehead (0.91 against 0.90). At a matched 15 percent removal the sky is close for every model (`convmap` 0.60 / 0.65 / 0.72
against `convrf` 0.62 / 0.70 / 0.78), so the sky gain at full strength comes from removing more. The bright
levels stay near 1.0 against `convrf`'s 1.07 / 2.54 / 5.43. Under the estimate the over-read plane costs the
middle level on the fields it over-reads: Lagoon's 1-2 px band at 0.30-0.45 goes from 0.86 to 1.54, SMC's from
0.94 and 1.17 to 1.28 and 1.26.

**The 1:1 sheets** (`n2n_compare.py --pick bright`, the three cells of each field with the most of half B at
0.45 or above): on the Orion core and eta Car, `convmap_s0` keeps the filaments, the dark bays and the colour of
half B. `convrf_s0` turns the Orion core yellow-white and smears the eta Car lanes under a yellow cast, and the
shipped model turns both olive.

**So the plane does what E16a asked of it**: bright structure survives, and the sky is cleaner than under any
earlier recipe. It does not yet denoise a bright level at all, which the training data explains: no training cell
holds structure above 0.60. And it cannot ship behind today's estimator, which over-reads the noise on nine
fields of eleven and turns that into spent stars.

**Next, E16b and the estimator, in either order.** E16b adds bright-cell sampling, so that above 0.45 the model
learns to clean a bright level and not only to keep it, and bright eval cells, so those levels read on more than
two fields. The estimator must land each field's anchor near its half pairs' truth (today 0.39 to 1.28 truth over
estimate) before any `--cond-map` model ships. Then the ONNX graph takes the plane as an input, which the runner
computes from the linear frame and the stretch it applied (`StretchedNoise.EstimateCalibration` and `Plane`).

**The other models share the budget.** Every deconvolver run (`run-e3-*.ps1`, including E3.4d's prior
that met the star clauses) trained the same fixed 4000-step cosine; `--schedule plateau` does not yet
cover the psf01 / operator path (it refuses rather than guess), which is the next thing to extend
before any further deconvolver arm.

### 2026-09-28: the noise estimator against the half pairs

E16a's estimated planes missed their fields' truth by a factor, and "E16's machinery" named two suspects: a half's
own stretch was not retained, and pattern noise both halves share cancels in the truth but not in a one-frame
estimate. This entry takes them in order. The factor throughout is truth over estimate on each field's sky
(`n2n_starsplit.py --anchor-only`), so below 1 is an over-read.

**Each frame's own stretch and plane** ("every tile carries its own frame's stretch and noise plane"). The tile
exporter now stretches every frame (master, both halves, each sub) as the runner will, estimates that frame's noise
from its own pixels, writes each tile's plane beside it and records the stretch and calibration in the manifest
row. The master's stretch is far steeper than a half's (synthetic fixture: balance 0.046 against 0.074), so
borrowing it was wrong in stretched units, not approximately right. The eleven eval fields were re-baked with
it (`2026-09-28-evalplanes`, `tianwen dataset build --session`, 2 h 40 min; `run-ownplanes.ps1`). Every scored cell
is the cell `-rf` held. Six fields' tiles are identical byte for byte. The other five (SMC 2026, Lagoon, SMC 2023,
HIP 34710, Rim) had been built by the 2026-09-24 binary where the six were rebuilt on 2026-09-27, with the same
subs, gates and geometry, and their half-pair noise moved by 0.97 to 1.09.

| | E16a (master's stretch, depth sqrt 2) | each frame's own |
|---|---|---|
| typical error, exp(mean abs ln) | x1.45 | **x1.22** |
| bias, geometric mean | 0.725 | **0.848** |
| spread, sd of ln | 0.31 | **0.21** |
| range | 0.39 (Lagoon) to 1.28 (Horsehead) | 0.52 (Lagoon) to 1.18 (Horsehead) |

Half the error was the stand-in stretch. Nine fields still over-read, by 1.08 to 1.94. `convmap` (four seeds,
per-field full-strength removal and error left in the 1-2 px band, mean of the eleven fields) moves about half way
to the oracle, whose condition reproduces E16a's on every field:

| | E16a, estimate | each frame's own, estimate | oracle (E16a / own) |
|---|---|---|---|
| removal at full strength | 47.6 percent | **43.9** | 39.0 / 38.6 |
| error left, sky | 0.65 | **0.55** | 0.43 / 0.44 |
| error left, 0.30-0.45 | 0.99 | **0.92** | 0.89 / 0.89 |

Lagoon still leaves 2.33 in the sky against the oracle's 0.88, and Horsehead, the one field that reads low, removes
40.9 percent against 52.4.

**What the rest is, per channel.** On each field's sky (half B's low-passed luminance in 0.15-0.30, peaks masked,
the 16 px rim out; this mask reproduces every field's anchor to within 0.03), against T, the half-pair truth per
channel:

- **The model misreads the other channels.** The estimator anchored every channel on channel 0, carrying red's
  noise-per-level to green and blue at their own levels. The shot-noise ramp holds within a channel, not across
  them: a Bayer drizzle builds green from twice the photosites, and the channels' skies differ (SMC 2026: 0.012,
  0.047, 0.032). Green's truth over model is below red's on ten fields of eleven (0.43 to 1.25 against red's 0.55
  to 1.07), lowest relative to red on Rim (0.62) and SMC 2023 (0.71), above it only on Horsehead. The ratio is not
  a clean sqrt 2 on every field, so a per-channel anchor, not a constant, is the fix.
- **Red's own anchor reads high too, by content both halves share.** Through the estimator's 4 px high-pass, a half
  reads 1.03 to 2.0 times what the same filter reads on (A - B) / sqrt 2 over the same sky, and the 25th-percentile
  block does not escape it: Lagoon's plate holds about one Gaia star per pixel, and no block of it is clean sky.
- **The filter is not a cause.** The high-pass on pure half-pair noise reads 0.85 to 0.99 of it, low and not high.

**Variants, re-run on the val tiles of half A** (32 px blocks inside each tile's rim, a sample of the frame; the
shipped variant reproduces the recorded channel-0 anchor to within 4 percent and every field's factor):

| variant | bias | typical error | sd ln | worst |
|---|---|---|---|---|
| shipped | 0.850 | x1.218 | 0.218 | 0.51 |
| **each channel its own anchor and background** | **0.929** | **x1.127** | **0.160** | 0.64 |
| per channel, 2 px high-pass | 1.025 | x1.116 | 0.145 | 0.73 |
| per channel, 1 px high-pass | 1.336 | x1.336 | 0.140 | 1.02 (reads LOW: drizzle correlates the noise over a pixel) |
| per channel, quantile 0.10 | 0.989 | x1.105 | 0.133 | 0.73 |

The per-channel anchor is a correction of the model and is adopted ("the noise estimator anchors each channel on
its own noise", recipe version 3, the manifest's background and sigma now one per channel). The high-pass and
quantile variants gain another 1 to 2 percent of typical error, but they are knobs chosen on the same eleven
fields they would be scored on, so they are not adopted. `EachChannelIsAnchoredOnItsOwnNoise` pins it on a frame
with SMC's three skies and green at half the variance per unit signal: each channel's estimate within 2 percent,
its plane within 5 percent of the injected noise, where channel 0's calibration carried to green reads 1.37x.

**Pre-registered, the per-channel re-bake** of the same twelve sessions, scored with `--anchor-only` as above:
(1) typical error x1.10 to x1.16; (2) bias 0.90 to 0.96; (3) Lagoon the lowest field, 0.58 to 0.70; (4) each
field within 0.05 of its `perch` value above on at least nine of eleven. KILL: typical error no better than
x1.20, which would say the tile sample misjudged the whole-frame estimator.

**The per-channel re-bake's result** (2026-09-29, `2026-09-28-evalplanes-pc`, the same twelve sessions and 54778
tiles, parity OK; `run-ownplanes.ps1 -Tag perch`): **all four hold.** (1) Typical error x1.126; (2) bias 0.926;
(3) Lagoon the lowest at 0.647; (4) all eleven fields within 0.05 of the tile prediction, the largest miss 0.021
(eta Car). The whole-frame estimator is what the tile sample said it would be.

| field | E16a | own stretch | per channel |
|---|---|---|---|
| SMC 2026 | 0.767 | 0.898 | **0.987** |
| Lagoon | 0.394 | 0.516 | **0.647** |
| SMC 2023 | 0.711 | 0.826 | **0.944** |
| Carina | 0.795 | 0.909 | **0.960** |
| HIP 34710 | 0.650 | 0.862 | **0.945** |
| HIP 85088 | 0.624 | 0.925 | **1.036** |
| V1045 Ori | 1.018 | 1.028 | **1.065** |
| eta Car | 0.794 | 0.873 | **0.914** |
| Rim | 0.527 | 0.693 | **0.837** |
| Horsehead | 1.283 | 1.183 | **1.143** |
| Skull | 0.764 | 0.799 | **0.816** |
| typical error | x1.45 | x1.22 | **x1.13** |

What is left over-reads where a field is dense in structure both halves share (Lagoon, the Skull, Rim), which the
paragraph below says no one-frame estimate will separate. The full store is re-baked at recipe 3 on this code
(`2026-09-29-full`, a fresh store beside `2026-09-25-full`), the data E16b is built from.

**What no one-frame estimator will fix.** Content both halves share looks like noise to any statistic of one
frame, and in a star field as dense as Lagoon's there is nothing else to read. For TianWen's own masters the
stacker has the answer already in hand: the scatter of the frames at each pixel is the independent noise, the
thing the half pairs measure, and a per-pixel standard-error sidecar written at integration would make the plane
a measurement instead of an estimate. The degrade export's master-slot plane (`WriteMasterSigmaTile`) still
carries channel 0's calibration to every channel, consistently with the noise it injects, which is one
calibration; whether the injection itself should become per channel is a training question for E16b.

### 2026-09-29: E16b, pre-registered

Written while the recipe-3 store (`2026-09-29-full`) was still baking, before any cell of it was looked at. The
run script copies this block into its header when it is written, and the plan's own copy is the record.

**What E16b asks.** At full strength `convmap` leaves the two bright levels (0.45-0.60 and 0.60 up) with an error
of 0.97 to 1.04 in every band, which is what an identity scores: it neither cleans them nor damages them. No
training cell held structure above 0.60, so the model has never been shown a bright level being cleaned. E16b
shows it one, and asks whether it then cleans a bright level without smoothing it again.

**Why a control arm.** The bright cells cannot be injected the way E16a's cells were. E16a calibrates each cell
from a MAD of its own subs' tiles (`FromStretchedSubNoise`), which on a bright cell reads the structure as noise,
and it carries channel 0's calibration to every channel, which the estimator entry above found wrong by up to
1.6x on green. Changing the injection changes E16a's own cells too, which makes it a second difference, so it gets
an arm of its own:

- **`convmap3`, the control:** E16a's sessions, cells and recipe (`bb-ctl-14`, `bb-val-2`, degrade `--cells 120
  --seed 1`, prepare 45 per session, `--cond-map`, `run-e16a.ps1`'s training line, seeds 0 to 3), exported from the
  recipe-3 store with the noise injected **per channel, from each session's quiet-block calibration**. For each
  channel that is the median, over the cell's subs, of the calibration the recipe-3 manifest records for each sub
  (`StretchedNoise.TryEstimateCalibration` on the sub's own frame: its quiet 32 px blocks, not the cell), carried
  to the master's linear scale. Every plane (each draw's and the master slot's, `WriteMasterSigmaTile`) is written
  from the same per-channel calibrations, so the plane and the injection stay one noise model, and it is the model
  the runner will measure at deploy.
- **`convmapb`, the arm:** `convmap3`'s data plus bright cells, injected the same way. The bright cells are added,
  not substituted, so every control cell is in the arm; the arm is larger by them, a stated difference.

The seeds run interleaved (control 0, arm 0, control 1, ...), so a stop between seeds leaves matched pairs. Every
prediction below is `convmapb` against `convmap3` scored in the same pass, never against E16a's published numbers,
since the eval caches change as well.

**The bright cells.** A P0 cell of the store is bright if at least 10 percent of its pixels have a low-passed
stretched luminance of 0.45 or more (the low-pass the scorer's levels use), counting no pixel at 0.95 or above, so
a saturated core, whose noise the clip has removed, qualifies nothing. From each training session up to 45 bright
cells are drawn, seeded and uniformly among those that qualify, none of them among the session's 120 exported
cells. If E16a's fourteen sessions give fewer than 150 bright cells, or fewer than three of them give any, the pool
widens, before any model is trained, to the store's other sessions ranked by their count of bright cells, taking
only their bright cells, until both hold. Each added session is named in the log, and it is a stated confound:
bright structure from other nights and rigs. No test session is eligible, nor any session whose plate overlaps an
eval field's (Carina-Wide holds the eta Car nebula).

**The eval caches.** The eleven fields keep their per-channel caches (`-rfpc`, from `2026-09-28-evalplanes-pc`),
provided the full store's copies of those sessions match that bake byte for byte, which is the first check once
the bake ends; otherwise they are prepared again from the full store with `run-ownplanes.ps1`'s lists and cell
counts. Each field gains up to 20 bright cells by the same rule, from its own P0 cells, beside the val cells it
has, so every earlier number is re-read on a superset. They are scored in E16a's two conditions: `orc`
(`--plane-truth-anchor`, the primary) and `est` (each tile's own recorded plane, per channel). Scored beside the
two arms: `convmap_s0..3` (E16a), `convrf_s0..3` and the shipped model.

**Checks on the data, before any training.** A failure stops the run and is reported, never worked around.

- D1. The control's clean master tiles for E16a's cells equal `n2n-bb-ctl-rfm`'s byte for byte. If they do not, the
  masters changed between the stores, and what changed is named before anything is trained.
- D2. The injection against an external truth, per channel: a one-sub draw's noise against the difference of two
  real subs of the same cell over sqrt 2, on quiet cells and on bright cells separately. The new calibration is
  within 10 percent on the quiet cells and 15 percent on the bright ones. For the old calibration, direction only:
  on the bright cells it reads higher than the real subs.
- D3. The bright eval cells make the level at 0.60 and up readable (the scorer's 2000 px and z of 10) on at least
  four fields, against two now, and 0.45-0.60 on at least six, against four.

**Predictions** (`orc`, full strength, `convmapb` against `convmap3`, arm means over the fields a level is readable
on for both; bands 0-1 / 1-2 / 2-4 px):

1. At 0.45-0.60 the 0-1 px error left falls by at least 0.10. Confidence: moderate. E16a's seeds spread it by
   about 0.015 (eta Car, 0.94 to 0.97).
2. At 0.60 and up, the same fall of at least 0.10. Confidence: low to moderate: fewer fields, and the brightest
   structure is the scarcest in any pool.
3. Detail kept at both bright levels in the 1-2 px band is at least 0.97: cleaned, not smoothed again. **KILL**
   below 0.92, the level E16a was pre-registered to clear, which would say bright cells re-teach the smoothing the
   plane prevented.
4. The sky and the middle level are unharmed: error left within 0.05 of the control's in every band below 0.45,
   and R within 4 points of the control's (E16a's seed sd of R was 2.61).
5. The frontier (stars and compact spent at matched removal) is no worse than the control's on all but two of the
   fields both can read.
6. `est` against `orc`, for `convmapb`: full-strength removal within 4 points on the mean of the eleven fields,
   the largest excess on Lagoon, whose estimate still over-reads (0.647). `convmap`'s gap on the per-channel planes
   was 40.4 against 38.6 percent.

**KILL for the arm:** prediction 1 misses with a fall under 0.03, twice the seed spread, which would say bright
cells taught nothing a bright level can use; or prediction 3's kill.

**The control's own reading** (`convmap3` against `convmap`), predicted no further than this: within 0.05 of error
left at every level and band, and within 4 points of R. Confidence: low. Where the plane is true, the injection's
model should matter little, since E16a's model was always told the noise it was given; a larger move is a finding
about the noise model, and it is read before `convmapb`'s gain is attributed to the bright cells. The scorer reads
luminance only, so any colour effect of the per-channel injection is looked for in the 1:1 sheets
(`n2n_compare.py --pick bright`) and reported, not predicted.

**What it cannot settle.** Whether the estimator is good enough to ship behind a `--cond-map` model (x1.13 typical
over the eleven fields, over-reading where both halves share structure); the model through ONNX, which comes
after; fields other than these eleven; colour, beyond what the sheets show.

**What ASTRA-SR (arXiv 2609.26731) changes for E16b: nothing in the design.** It was read on 2026-09-29 against
this plan; `planetary-restoration.md` R9 summarises the paper. Its network is blind to the noise, with a local-std
gate inside it, and its noise is Gaussian at 2 DN, where E16a measured what blindness costs on our data (bright
detail kept 0.85 for `convrf` against 0.995 for `convmap`). Its Fourier diagnosis finds magnitude and phase
restoration worth the same under noise alone, so it makes no case for a Fourier branch in a denoiser; its case is
for the deconvolver, where the magnitude is 3.7 dB of 4. The per-band transfer the planetary plan's R3 asks for is
already in the scorer: detail kept is that transfer against half B, and error left is the other half. One lead to
read before the injection model is revised again is its reference [29], "Denoising the deep sky: physics-based
CCD noise formation for astronomical imaging" (ECCV 2026, arXiv 2601.23276).

#### E16b, amended before any export, cache or model of it existed (2026-09-29, evening)

Building what the entry above describes found four things it had wrong or left open. Each change was made before any
E16b data was produced, and none touches a prediction or a kill line.

- **The anchor is the session's HALF PAIRS, not its subs' recorded calibrations** ("the injected noise is anchored per
  channel on the half pairs"). A sub's calibration is in the sub's own units, and the stacker normalises every sub
  before integrating it without the manifest recording by how much, so there is no known way onto the master's scale.
  The two half-masters are on it by construction (the master's own unit division), their difference holds no
  structure, and it is the truth the whole estimator campaign was scored against. `HalfPairNoise` takes each stored
  half tile back to linear through its own recorded stretch, differences the two over the quiet pixels of every cell
  the bake has (master level in [0.15, 0.30), the 16 px rim out, the mask the per-channel anchor was validated on) and
  gives one calibration per channel for the session: sigma of a half is 1.4826 MAD(A - B) / sqrt 2, one sub's is that
  times sqrt(N / 2), so at the master's own depth the plane reads the master's own noise whatever N is. On a synthetic
  bake with green at half red's noise it recovers every channel within 1 percent, and each channel's injected noise
  matches its own prediction at 1.000 (`TheHalfPairAnchorCalibratesAndInjectsEachChannelOnItsOwnNoise`).
- **D2 is read against the half pairs, pixel by pixel** (`tianwen dataset noise-check`): per channel, the robust spread
  of (A - B) / sqrt 2 divided by the sigma the anchor predicts for a half at the master's level, on the cells the
  export writes. On quiet cells it tests the implementation, since the anchor was calibrated on the same sky; on
  bright cells it tests the shot-noise ramp, which is the part that is extrapolated. A quiet cell is one with under
  1 percent of its level at 0.45 or more: star cores alone reach that after the low-pass, so "none" would have left
  almost no real cell quiet. On the synthetic bake the half-pair anchor reads 0.99 to 1.01 and the old sub-MAD anchor
  0.76 / 0.38 / 0.56, green's the worst because channel 0's noise was carried to it.
- **The eval cells' level is read off half B, the training cells' off the master.** The scorer bins every pixel by
  half B's level and the model sees a training draw at the master's stretch, so each list reads the frame its consumer
  reads; the rule itself is the one `DatasetBrightCells` rule.
- **D3's "readable"** is the scorer's own test on the two bands the predictions read: numbers, not dashes, in the 0-1 px
  and 1-2 px bands of the field's reference line.
- **D1 as written would have failed on rounding, so it now says what equality the stores allow.** Compared before the
  export, the recipe-3 store and `2026-09-25-full` hold the same 300 P0 cells in fourteen of the sixteen control
  sessions, but not one master tile is the same byte for byte: they differ by at most two fp16 steps (4.9e-4 stretched,
  mean 0). COO-71's retained master is itself a different file (re-stacked), while the Pleiades' is byte-identical and its
  tiles still differ in the last bit, so both the stack and the tile stretch moved at rounding level. In the Pleiades
  (train) and Triangulum (val) 2 of 300 P0 cells moved, which reshuffles their seeded pick. D1 is therefore: E16a's cells
  in every session but those two, and on every shared cell a clean tile within 2 fp16 steps of E16a's, mean under 1e-5
  (`e16b_d1.py`). Its purpose, attributing the control's difference from E16a to the noise model, holds on the fourteen.

**The widening ran and fell short, so the arm waits on the owner and the control runs alone.** E16a's fourteen sessions
hold 4 bright cells, all on the Tarantula (`tianwen dataset bright-cells`, the export's 120-cell sample left out), under
the rule's 150 over three sessions. Ranked over the whole store (190 session ids, `bright-all.log`) the bright cells are
where the eval fields are: eta Car (39, 31, 16, 11 cells on four nights besides the eval one), the Lagoon (31, 24, 16,
10), Orion (26, 17, 9), whose plate overlaps V1045 Ori and the Horsehead. The rule's exclusions (the test split, the eval
fields, plates overlapping an eval field's, each taken as a circle of its half-diagonal, masters with no position, and
flip halves as the same sky twice; `training/denoise/e16b_widen_select.py` over `e16b_master_fields.py`'s plates) leave
six sessions: Omega Cen twice (22 and 6, a globular core,
which is bright starlight rather than nebulosity), the Tarantula three more times (5, 4, 2) and the LMC (2), 41 cells
(`arms/e16b-widen.txt`). With E16a's 4 that is 45 over seven sessions, a third of the 150 the design registered. The
rule cannot be met, and changing it (a lower level, cells beyond P0's 300 per session, or other nights of an eval
target) is a decision for the owner, not for the run. The control depends on none of it and is launched with
`run-e16b.ps1 -Arms control`: the export, D1 to D3 and the eval caches as registered, the control's four seeds, and a
control-only scoring pass under its own file names (`e16b-ctl-score-*`), so a full pass once the arm exists is never
skipped as done.

#### E16b, amended again after its first export failed, before any cache or model existed (2026-09-30)

**The first bullet above was wrong, and the anchor is back to the pre-registered one.** The dataset bake integrates the
session master UNNORMALISED, on the subs' own scale (the tile exporter's own documentation says so), so a sub's
recorded calibration is the master's too; the "stacker normalises every sub" reason given above was the deep-sky
stacker's, not this bake's, and was not checked. And the half-pair anchor cannot serve E16b: the bake writes half-masters
only for some sessions, and the first export (`--noise-anchor half-pairs`) failed on 15 of the control's 22 session ids
("0 quiet half-pair pixels"), every Vela SNR panel, HD 77566, the fourteen's Tarantula and Triangulum among them. So
each cell is anchored, as the entry first registered, on the median over its subs of each sub's recorded per-channel
calibration (`--noise-anchor sub-calibrations`, "the injected noise is anchored per channel on each cell's subs"), which
every recipe-3 session has. The half pairs become D2's truth for it wherever the bake halved a session (nine of the
twenty-two E16b sessions, two Tarantula nights with bright cells among them): `noise-check --anchor sub-calibrations`
gates the sub anchor and prints the half-pair and sub-MAD anchors beside it. On the synthetic bake the sub anchor reads
1.02 / 1.01 / 1.00 against the half pairs and recovers each channel's own noise, green at half red's
(`TheSubCalibrationAnchorInjectsEachChannelOnItsSubsOwnNoise`); the half-pair anchor stays, for a bake that halves
every session. The failed export's output was deleted before the re-export.

**The eval caches stand as registered.** The full store's copies of the eleven eval sessions and the Pleiades filler
session match `2026-09-28-evalplanes-pc` byte for byte, every tile, plane and manifest row (`compare_identity.py`; the
Carina-Wide session by its exact id, since three more sessions share its prefix), so the `-rfpc` caches are the
recipe-3 store's own and the bright eval cells are added to them from that bake.

**The owner's decision on the bright pool** (2026-09-30): the arm runs on the 45 bright cells the store holds, labelled a
third of the registered dose, predictions and kill lines unchanged (`run-e16b.ps1 -MinArmCells 45`). If it moves the
bright error at all, a redesign that brings more bright structure in is justified; if it does not, a small dose cannot
be told from a failed idea, and the read will say so.

**How it is run** (`training/denoise/run-e16b.ps1`, this entry in its header). One export into
`degraded/e16b`: the control's sessions with their 120-cell sample and the fourteen's bright cells, then each
widened session's bright cells alone (`--listed-only`). Both caches are cut from it: the control leaves every listed
cell out of the seeded pick (`--exclude-cells`), so it picks exactly E16a's cells, and the arm leaves them out and then
adds them (`--extra-cells`). D1 to D3 run before the first seed, and the run stops on a failure.

#### E16b, amended a third time after D2 failed the sub anchor, with caches but before any model (2026-09-30)

**D2 failed, which is what it was for.** Against the half pairs of the ten sessions the bake halved, 1,156 quiet cells
read the sub anchor at 1.942 / 1.376 / 1.971 (measured over predicted, red / green / blue; the gate is 10 percent) and 11
bright cells at 1.890 / 1.353 / 1.976, with three narrowband ASI533 nights at 3.3 to 4.9. The half-pair anchor read
1.000 / 1.001 / 1.002 (it is calibrated on those pixels) and E16a's sub-MAD anchor 1.706 / 1.142 / 1.640. The run stopped
before D3; D1 had passed exactly (the control's clean tiles E16a's to 0, only the Pleiades and Triangulum differing).

**The second amendment's reason was wrong in its conclusion.** Each manifest row records its own frame's calibration,
and the subs, halves and master of one session put side by side (`e16b_depth_ladder.py`) show two causes, each measured. Every frame of the bake
is unit-scaled by its OWN divisor (`Image.ModelInputDivisor`, #2736), so a sub's calibration is on the sub's scale: the
master's background over the subs' median is 1.08 on the Pleiades and 8.33 on HD 77683. And 12 of the export's 22
sessions are Bayer-drizzled (60 frames or more), whose red and blue integrate a quarter of the photosites and green half,
so sqrt(N) is not their depth. Corrected for both, the sub anchor comes to 1.03 to 1.24 of the master's own estimate on
every drizzled session, and to 0.92 to 0.96 on the demosaiced Pleiades by the scale alone. The halves and the master agree
with each other (half over master 1.35 to 1.40, against sqrt 2) and with the pairs. **E16a's anchor missed the same
way**: it injected about 0.6 of the pairs' noise in red and blue and 0.9 in green at each labelled depth. Its plane came
from the same calibration, so it was self-consistent, but its depth axis was not a physical one.

**The anchor is each master's own recorded calibration** (`--noise-anchor master-calibration`, "the injected noise is
anchored on each master's own calibration and shaped by its integration"): the per-channel calibration the tile export
records on the master's rows, which is the block estimator a runner calls at inference, read as the master's own noise, so
one sub is its sigma times sqrt(N). It is on the master's scale and at its depth by construction, and the plane's master
term is exactly what the runner computes. D2 on the real bake: quiet cells 0.913 / 0.915 / 0.964, within 10 percent;
bright cells 0.725 / 0.677 / 0.865 pooled, outside 15 percent, because 6 of the 11 come from LMC (0.57 / 0.48 / 0.65) and
Tarantula on the ASI585 (0.72 / 0.66 / 0.85). Those are dense broadband fields whose master estimate reads unresolved
stars as noise, which their half-over-master ratio (1.14 to 1.26) shows independently of the pairs. Within every session
with both, bright and quiet cells agree to 0.02, and eight of the ten sessions read 0.88 to 1.20.

**D2 amended, by the owner's decision** (2026-09-30): quiet cells as registered; bright cells within 15 percent of the
same session's quiet cells (`noise-check --anchor master-calibration --bright-gate relative`), which tests the level model
apart from how well the anchor reads a session's sky. Two caveats go with the read: on LMC and Tarantula (ASI585) the
injected noise and its plane run 1.5 to 2 times the pairs', and 28 of the arm's 45 bright cells are Omega Cen, which has
no half pairs to check it and is the same kind of dense field.

**What ASTRA-SR and its ref [29] changed** (the owner asked for both to be considered, 2026-09-30). ASTRA-SR itself
injects one Gaussian sigma after the blur (`y = [b + n]+`) and supervises a denoised, blur-retaining intermediate, the
order and target our pairs already have. Its ref [29] (Liu et al., "Denoising the deep sky: Physics-based CCD noise
formation for astronomical imaging", ECCV 2026, arXiv:2601.23276) models a raw CCD frame and ranks shot noise (9.0 dB
lost without it) and read noise (9.5 dB) far above PRNU (5.7), dark current (2.9) and hot pixels (0.3). A calibrated,
rejected, registered master has lost the fixed pattern, the PRNU and the impulses, and keeps the two dominant terms plus
the correlation its integration adds. Both were measured on the half pairs in linear, each half through its own stretch (`e16b_noise_physics.py`):

- **Shape, corrected here.** Every drizzled master's pairs read band1/band0 0.31 to 0.33 in all three channels, the
  demosaiced Pleiades 0.45 in red and blue and 0.36 in green, and the injected draws at `--warp-sigma 0.5` 0.44
  everywhere. The 0.5 was matched on 2026-09-03 to a bake whose half-masters read 0.463; this one drizzles 12 of its 22
  sessions. A replica of `NoiseField.Warped` (`e16b_warp_shape.py`) gives 0.314 at sigma 0 and 0.434 at 0.5 (the export itself: 0.44). So each
  session's noise now takes its master's integration, by its `STRATEGY` card: `--warp-sigma 0.5` for a demosaiced master
  and `--warp-sigma-drizzle 0` for a drizzled one (`ADrizzledMastersDrawsTakeTheDrizzleShape`). A demosaiced master's
  green (0.36, one session) keeps the shared 0.44, since a draw has one shape across its channels.
- **Level, recorded and not changed here.** Our model is all shot noise: variance = sigma_bg^2 * clamp(L / bg, 0.25,
  1000). On the four narrowband nights with diffuse signal (Helix, COO 71, HD 76360, HD 77683), a two-term fit
  `var = a * L / bg + b` puts the signal-independent share at the background at 0.26 to 0.65. At four times the
  background the pairs read sigma 1.39 to 1.74 times sigma_bg, against the model's 1.97, so bright narrowband structure
  is over-injected by up to 30 percent in sigma, with its plane saying so. In the star fields the bright bins are star
  cores, where the halves' different seeing adds structure (the fits go negative), and nothing can be read. The two-term
  model needs its read share from a single frame, since the runner's plane uses the same model at inference and only
  nine sessions have halves. That estimator, validated on the half pairs, is its own experiment (E16c). E16b's control
  and arm carry the same model, so their contrast is unaffected. D2's bright gate is weak on exactly this: a bright cell
  is mostly background, so its spread barely sees the level model, and the binned fit is the check.

The control against E16a now reads the whole correction (per-channel noise, the anchor's level and the shape), not the
per-channel injection alone. The failed export and its caches were moved aside, not deleted (`degraded/e16b-subcal`,
`n2n-e16b-ctl-subcal`, `n2n-e16b-arm-subcal`, D2's output as `e16b-d2-subcal.txt`), and the export re-runs.

#### E16b, amended a fourth time after D3 failed, before any model existed (2026-09-30)

**The re-export passed D1 and D2 and failed D3.** D1 as before (the control's clean tiles E16a's to 0); D2 amended,
quiet 0.913 / 0.915 / 0.964 and bright over quiet at worst 1.024 in each of three sessions. D3 needs the bright levels
readable on enough fields, and the rule finds bright cells, read off half B, on only 3 of the 17 eval sessions (eta Car
20, V1045 Ori 6, Lagoon 2): 0.45-0.60 reads on 4 fields (Carina-Wide, Lagoon, V1045 Ori, eta Car; needs 6) and 0.60 and
up on 2 (V1045 Ori, eta Car; needs 4). The run stopped before training.

**The owner's decision: train now and widen the eval alongside.** Three fields join from the full store as
`n2n-e16b-evalb` (`arms/e16b-eval-bright.txt`): Lagoon SV605CC 2026-08-01, eta Car ASI533 2025-01-31 and Lagoon ASI585
2025-05-25, with 32, 31 and 16 bright cells under the training frame's rule. They are held out of training (the
widening kept eval skies out) and out of the test split; they have half-masters and a recorded position, and their plates
are 9 to 17 degrees clear of every training plate. Orion ASI294MC 2021-11-28 (10 cells) is left out, since its master
records no position. They were chosen by count under the one rule before any E16b model existed. The eval caches and D3
now run after training and before scoring, so the GPU trains while the eval is widened; D3's bars are unchanged, and a
failure still stops the run before any model is scored. The added fields sit on the skies of two existing ones (eta Car,
Lagoon), on other nights and cameras, so they add readable fields more than independent ones.

#### E16b, a crowded-field check and the reading of a null, registered before any model was scored (2026-09-30, 18:15)

**Why.** 28 of the arm's 45 bright cells are Omega Cen, a crowded bright core of unresolved stars, and the registered
predictions read only nebula: the scorer masks star-like peaks before it bins detail, and no eval field has a crowded core
in its bright bins. So most of the arm's dose went unmeasured, and a model could blow a crowded core out (smooth its
unresolved grain into a blob, or lift it toward clipping) and pass every column. The owner's concern (2026-09-30): what we
really do not want is bright unresolved stars blown out. The block estimator already reads unresolved stars as noise
(D2: LMC 0.57, Tarantula on the ASI585 0.72), so at inference the plane over-states the noise exactly there.

**The check** (`e16b_crowded.py`, run after the registered scoring, the scorer untouched). Cache `n2n-e16b-crowded`
from the full store: val sessions Sgr Star Cloud ASI533 2022-07-29 (held out of training and the test split, half-masters,
its plate 4.8 degrees clear of every training plate) and SMC QHY294C 2026-08-01 (an eval field), 300 val cells each;
train list `arms/eval-rf-train-1.txt`, 5 cells. Two populations, fixed before any model runs:

- **CROWDED:** the 40 Sgr cells with the most half-B peaks (`n2n_metrics.star_table` on half B's luminance inside the
  16 px rim), every pixel inside the rim, no star mask. At 31"/px this is the densest unresolved star field we hold.
- **CORES:** M22 and M28 (Sgr frame, half-light radius 7 and 2 px) and NGC 362 (SMC frame, 10 px): the pixels within
  3 half-light radii of each catalogue centre by its master's own WCS, over every cell that holds them. Spot checks,
  reported per core and never pooled: a few hundred pixels each, against Omega Cen's roughly 60 px half-light radius
  in training.

Input is half A with its planes: `est` as estimated, `orc` with the scorer's truth anchor per session (sky is B's
low-pass in 0.15 to 0.30 with every detected peak masked, since no Gaia split is made). Full strength. Measured against
half B over each population's pixels:

- **grain kept**, 0-1 and 1-2 px: sum(Y_b B_b) / sum(A_b B_b), the scorer's detail kept without its star mask;
- **error left** in the same bands, the scorer's formula;
- **level**: mean(Y) / mean(B) per channel;
- **clip share**: the share of pixels whose luminance is 0.95 or more (stretched), the output's minus half B's;
- **stars kept**: at half B's peaks in the population (`star_table` on B), the peak's amplitude above the tile median,
  Y's over A's.

References printed beside the models: the input A itself and a Gaussian sigma 1 of A (the scorer's `gauss1` reference,
what smoothing looks like on these measures). Models: `convmap3_s0..3`, `convmapb_s0..3`, `convmap_s0..3` (E16a),
`convrf_s0..3` and the shipped model; seed means and ranges.

**Expectations**, a diagnostic with no kill line; it cannot change the reading of predictions 1 to 6:

- **C1** (`orc`, CROWDED): `convmapb`'s grain kept in the 1-2 px band is at least `convmap3`'s minus 0.02, seed means.
  Moderate confidence that it is higher, if the Omega Cen cells teach a crowded core.
- **C2**: every E16b model's level within 0.98 to 1.02 in every channel on CROWDED, and its clip share within 0.1
  points of half B's.
- **C3**: `est` keeps less grain than `orc` on CROWDED, because the estimator over-reads unresolved stars; the size is
  reported, not predicted.

**The reading of a null** (the owner's decision, 2026-09-30). If prediction 1 misses with a fall under 0.03, the arm
reads **inconclusive at this dose**, not killed: at 45 bright cells (a third of the 150 registered, 28 of them a star
crowd rather than nebula) and with the all-shot noise model over-injecting bright narrowband structure, a small fall
cannot tell a wrong idea from too little of the right data. Prediction 3's kill stands (bright detail kept below 0.92),
since smoothing is a harm that no dose excuses.

**Before any E16b model was scored, the check's dry run on reference models** (E16a's `convmap_s0` and the shipped model,
`est`; the cache `n2n-e16b-crowded`, 605 cells, every one half-paired and planed) settled three things about the
populations, none of which a model under test could have moved:

- CROWDED is 40 cells of 453 to 500 half-B peaks (the field's median cell 355), at a mean level of 0.244: the star cloud
  fills the frame and the stretch puts a frame's median at 0.25, so it tests crowded grain at mid level, not a bright
  core. NGC 362 (2,430 pixels, level 0.42) is the one bright crowded core.
- M22 and M28 are UNREADABLE: the sampled cells reach 20 and 101 of their pixels. A population under the scorer's own
  2,000-pixel floor (`DETAIL_MIN_PIXELS`) is printed and marked, never read.
- The measures move as they should: a Gaussian sigma 1 of A keeps grain 0.31 / 0.67 and stars 0.47 on CROWDED; E16a keeps
  0.96 / 0.98 and 0.965; the shipped model 0.89 / 0.88 and **0.79**. The shipped model already spends a fifth of the
  unresolved stars' amplitude on a crowded field, which bears on whether to ship `convrf` (the backlog decision, settled on
2026-10-01 for `convmapb_s2`, which keeps 0.999 of them).

### 2026-09-30: E16b's result: bright cells teach the model to clean a bright level, and nothing is blown out

`run-e16b.ps1` checked, trained and scored in both conditions (20:15); `run-e16b-crowded.ps1` scored the crowded check
(20:17). Read by `training/denoise/e16b_read.py` (`C:\temp\e2\e16b-read.txt`). D1, D2 (amended) and D3 (widened) passed
before any model was scored: D3 read 0.45-0.60 on 7 fields and 0.60 and up on 5. Full strength, `orc`, `convmapb`
against `convmap3`, arm means over four seeds, then over the fields both arms read:

| prediction | registered | measured | verdict |
|---|---|---|---|
| (1) 0.45-0.60, 0-1 px error left | falls by at least 0.10 | 0.907 to 0.745, **fall +0.163** (7 fields) | **holds** |
| (2) 0.60 and up, 0-1 px error left | falls by at least 0.10 | 0.968 to 0.849, **fall +0.119** (5 fields) | **holds** |
| (3) bright detail kept, 1-2 px | at least 0.97; KILL below 0.92 | 0.994 and 0.996 (control 0.992, 0.995) | **holds** |
| (4) below 0.45: error left within 0.05, R within 4 | unharmed | every band within 0.05 but 0.30-0.45 0-1 px, where the arm is **0.09 BETTER** (0.642 against 0.732); R 23.85 against 23.02 | misses as written, in the arm's favour |
| (5) frontier no worse on all but two fields | | worse on none of 12 readable fields, better on one (Lagoon ASI585 at 10 percent) | **holds** |
| (6) `est` against `orc`: within 4 points, largest on Lagoon | | mean +1.20 points; largest on Skull and Crossbones (+10.9), Lagoon second (+5.9) | holds on the mean, not on where |
| the control against E16a: error left within 0.05, R within 4 | low confidence | worst error difference 0.053 (sky, 1-2 px); R 23.02 against 27.28 (-4.26) | misses, narrowly |

Neither kill fires, and the null reading registered at 18:15 is not needed: at a third of the registered dose the arm
clears prediction 1 by more than half again. **The seeds separate on every field that carries the effect**: on V1045 Ori
the arm's four seeds read 0.60 to 0.72 against the control's 0.88 to 0.97, on the SV605CC Lagoon 0.60 to 0.66 against 0.82
to 0.98, on the ASI585 Lagoon 0.49 to 0.55 against 0.66 to 0.81. Removal is not what moved: R rose 0.8 points. The arm
removes the noise at a bright level while keeping its detail (0.994), which E16a (`convmap`, 0.947 and 0.970 at the two
bright levels) and every earlier model did not.

What qualifies it:

- **The effect is carried by five of the seven fields.** On Carina-Wide and the 2023 Lagoon (the two original fields that
  read 0.45-0.60 without bright cells of their own) the fall is +0.015 and +0.013; on V1045 Ori, eta Car and the three
  added fields it is +0.12 to +0.27. Those five are exactly the fields with bright nebular cells, so the gain is on bright
  nebula, where the rule found structure, not on a bright level reached by a little nebulosity at the edge of a bin.
- **The added fields share two skies** (eta Car, Lagoon) with existing ones, on other nights and cameras. They were
  chosen by count under the one rule before any model existed, and no training cell comes from either sky.
- **At the coarsest band the brightest level got slightly worse**: error left 2-4 px at 0.60 and up is 1.115 against the
  control's 1.075, both above the input's 1.0. Both models alter large-scale bright structure a little and the arm a
  little more; prediction 3 reads 1-2 px only. A watch item for the next run, not a verdict.
- **The dose is 45 cells, 28 of them Omega Cen.** Which cells taught it is not separable here. The crowded check says the
  Omega Cen cells did not hurt a crowded field (below); whether the 17 nebular cells alone would do as much is open.
- **The control's correction (the master anchor and the shape) costs E16a's removal**: R 23.0 against 27.3, sky error
  left 0.484 against 0.430 in the 1-2 px band, while the middle and bright levels leave less error (0.30-0.45 0-1 px
  0.732 against 0.759). E16a's anchor under-injected (the third amendment), so its planes told the model the input was
  quieter than the injected noise it had seen; the control's are calibrated, and it removes less at full strength.

**The crowded-field check** (`C:\temp\e2\e16b-crowded-{orc,est}.txt`), `orc`, seed means (ranges):

| model | CROWDED grain 0-1 / 1-2 | CROWDED stars kept | CROWDED level R/G/B | NGC 362 grain | NGC 362 stars | NGC 362 level R |
|---|---|---|---|---|---|---|
| input A | 1.000 / 1.000 | 1.000 | 0.992 / 0.998 / 0.991 | 1.000 / 1.000 | 1.000 | 0.998 |
| Gaussian sigma 1 of A | 0.310 / 0.669 | 0.472 | | 0.446 / 0.703 | 0.813 | |
| `convmapb` | 0.986 / 0.992 (0.989-0.995) | 0.996 (0.989-1.001) | 0.993 / 0.999 / 0.992 | 0.998 / 0.999 | 1.000 | 0.998 |
| `convmap3` | 0.980 / 0.990 (0.987-0.993) | 0.986 (0.978-0.995) | 0.994 / 1.000 / 0.991 | 0.996 / 0.997 | 1.000 | 0.999 |
| `convmap` (E16a) | 0.966 / 0.982 | 0.968 | 0.995 / 0.999 / 0.990 | 0.999 / 0.997 | 1.000 | 0.998 |
| `convrf` | 0.952 / 0.974 | 0.930 | 0.995 / 0.998 / 0.992 | 1.000 / 1.002 | 0.999 | 0.997 |
| shipped | 0.886 / 0.875 | **0.790** | 1.002 / 1.010 / 1.004 | 0.986 / 0.998 | 1.000 | **1.012** |

- **C1 holds**: the arm keeps crowded grain at 0.992 against the control's 0.990 (1-2 px) and stars at 0.996 against
  0.986, the seed ranges overlapping. The Omega Cen cells did not teach a crowded field anything measurable here, and did
  not cost one.
- **C2 holds**: every E16b model's level is within 1 percent of half B in every channel, and none changes the share of
  near-clipped pixels (NGC 362's stays at the input's -0.16 points).
- **C3 holds in direction only**: `est` keeps 0.001 to 0.002 less grain than `orc` (the Sgr anchor was x0.944, a 6 percent
  over-read), negligible on this field.
- **Nothing E16 blows a crowded field or core out.** The ordering is the finding: every step of the campaign kept more of
  the crowded field (shipped 0.79 of the stars' amplitude, `convrf` 0.93, E16a 0.97, E16b 0.99), and the **shipped model
  is the one that smooths**: grain 0.89, a fifth of the stars' amplitude spent, and in the NGC 362 core red lifted 1.2
  percent and 0.24 points more pixels pushed toward clipping than its input. M22 and M28 stayed unreadable.

**What it means.** The arm is the first model in the campaign that cleans a bright level (0.45 and up) rather than leaving
it as it came, and it does so without smoothing it, without costing the sky or the stars, and without blowing out a
crowded field. At a third of the registered dose, with the all-shot noise model over-injecting bright narrowband structure
by up to 30 percent, the effect is large enough that more bright nebular cells (the sky split the plan names) and the
two-term noise model (E16c) are now clearly worth their cost. `convmapb` is the candidate to compare against the shipped
model; that decision is the owner's.

### E16c: a two-term (shot plus read) noise model with a single-frame read share

Tracked by #1160. Not started.

**Why.** The degrade export and the runner's conditioning plane share one noise model, all shot noise
(`StretchedNoise.Plane`: variance = sigma_bg^2 * clamp(L / bg, 0.25, 1000)), and E16b measured what it costs (the
"Level" bullet of the E16b amendment above): on the four narrowband nights with diffuse signal, a two-term fit
`var = a * L / bg + b` on the half pairs puts the read share at the background at 0.26 to 0.65, so bright narrowband
structure is over-injected by up to 30 percent in sigma, and the plane tells the model so.

**What it takes.** The read share has to come from a SINGLE frame, since the runner computes the plane for any input
and only nine sessions have halves. So, in order: an estimator from one retained master; its validation against the
half-pair fit on those nine sessions, per channel, with the tolerance written down first; then the two-term model
through both halves of the one model at once (`StretchedNoise.Plane` at export and in the runner), never one side
alone; then E16c trained against E16b's arm. Star fields cannot be read this way (their bright bins are star cores,
where the halves' different seeing adds structure and the fits go negative), so the estimator must answer "no
estimate" there rather than guess.

**It must also not read structure as noise** (added 2026-10-05, from H7's D2 below). The master's block estimator, which
is both the export's master anchor and the runner's plane at inference, read the half pairs' truth at 0.31 on a
nebula-filled H-alpha frame (ASI1600MM, eta Car) and at 0.55 on the ASI294MM's Lagoon. So whatever single-frame estimator
E16c builds is validated on those nights' half pairs too, within D2's 10 percent. H7 (#1260) waits on it.

#### E16c step 1, the level estimator, pre-registered (2026-10-05)

Written before any reading of the candidate on a real master. The read share (the two-term model) is step 2 and is not
touched here: this step is the noise LEVEL a single frame gives, since that is what failed H7's D2.

**The baseline is worse than E16b's D2 said, and on colour as much as mono.** E16b's D2 read ten sessions. `noise-check`
over every halved session of the full store (82 with the flip sides; colour read on its first channel only, the check's
channel bug, fixed in this step) puts the recorded master anchor (the shipped block estimator) within 10 percent of the
half pairs on 30 of 82, under 0.80 on 28, a typical error of x1.30 (`C:\temp\e2\e16c-baseline-master.txt`). The worst are
nebula and dense star fields of every kind: the ASI1600MM's eta Car at 0.25 to 0.37, the ASI294MC's at 0.32, the Statue of
Liberty 0.41 to 0.46, the Uranus-C Lagoon 0.46, LMC 0.46 and 0.58, the Prawn 0.53. So the shipped denoiser's plane over-reads
those fields at deploy.

**A first candidate, dropped on synthetic evidence before any real reading.** A multiresolution support (the four finest
B3 starlet scales at 3 sigma, the shipped blocks read over what it leaves, iterated) was built and failed its own test
first. On a mono frame filled edge to edge with thin filaments of 1.5 to 4.5 sigma, which reads the shipped estimator at
1.55 to 1.57 times the truth at the sky, the support called 89 percent of the pixels structure and left 4 to 7 of 256
blocks: at coarse scales the noise is so small that any texture is significant everywhere. It cannot read a frame that
is all structure, which is the case that matters.

**The candidate: the noise in the finest starlet scale** (`StretchedNoise.NoiseEstimator.FineScale`). Every pixel's
finest B3 coefficient of the stretched frame, divided by the noise the model gives at its 2 px level, then 1.4826 times
the MAD over the frame, divided by `k`, the finest scale's sigma over the pixel sigma OF THIS NOISE. Texture puts least
of itself there. On the filament frame it reads 1.05 (white) and 1.09 (warped) times at the sky, against the blocks'
1.55 to 1.57; without filaments it reads 1.00 (`TheFineScaleFindsTheNoiseUnderFilamentsThatFillTheFrame`). The price is
`k`. A registered master's noise is correlated over a pixel or two, and `k` moves with it: 0.89 for white noise, 0.70 for
the warped field at 0.5. So `k` comes from how the master was integrated, one constant per kind and channel. The kinds
are mono, demosaiced and drizzled (the `STRATEGY` card); the channels are R, G and B for colour.

**`k` is fixed from a tuning split, never from the sessions it is read on.**
- `noise-check --table` reports, per session and channel, `pairFineScaleRatio`: the finest scale's spread of the half
  pairs' normalised difference over that difference's own. That is `k` measured on pure noise, cell by cell, quiet cells'
  median.
- It also reports `fineScaleRaw`: the candidate read at `k` = 1, so its reading at any `k` is `fineScaleRaw` times `k`.
- A session is in the TUNING split if its base id (without `|flip=`) is not a pinned test session and the first byte of
  the SHA-256 of that id in UTF-8 is even. Every other session, the test ones included, is the VALIDATION split, and a
  flip side goes with its base id.
- Each (kind, channel) `k` is the median of the tuning split's `pairFineScaleRatio`. `training/denoise/e16c_read.py`
  implements the rule and is committed with this entry.

**The parity check, first:** `blocks` (the shipped estimator re-run on the whole retained master) equals the recorded
master anchor within 1 percent on every session. If it does not, the recorded anchors are not what the code gives, and
nothing below is read.

**Predictions** are on the validation split, the per-session quiet-cell median per channel, measured over predicted (1 is
a match, under 1 an over-read):
1. `k` holds within a kind: the tuning split's `pairFineScaleRatio` has a spread (sd of ln) of at most 0.05 in every
   (kind, channel). Moderate confidence. Larger would say one constant per kind is not enough, a finding in itself.
2. The candidate is within 10 percent on at least 75 percent of validation session-channels, against the baseline's
   share on the same ones. Moderate confidence.
3. Its typical error, exp(mean |ln ratio|), is at most x1.12, against the baseline's on the same ones (about x1.30).
   Moderate.
4. The two hard mono nights, the ASI1600MM's Ha 2025-02-06 and the ASI294MM's Lagoon 2022-06-28, each read within 15
   percent, whichever split they fall in. They were at 0.31 and 0.55. Low to moderate confidence.
5. Dense star fields improve and may stay outside 10 percent: the Uranus-C Lagoon, both LMC sessions, the Sagittarius
   star cloud and the Prawn each read at least 0.80. Low confidence. The 2026-09-28 entry's limit applies here: content
   both halves share is noise to any one frame, and a star field that dense has no clean pixel.

**KILL:** the candidate's typical error is no better than the baseline's on the validation split, or it reads under 0.90
on more validation session-channels than the baseline does. Either would say the finest scale trades one bias for
another.

**What it cannot settle.** A foreign master's integration, where `k` is unknown; whether training on the candidate's
plane helps a model, which is E16c's training step and H7's re-run; and the read share.

#### E16c step 1's result: the finest scale is KILLED (2026-10-05)

`noise-check --table` over the 82 halved sessions (`C:\temp\e2\e16c-table.tsv`), read by `e16c_read.py` as committed
(`C:\temp\e2\e16c-read.txt`; the per-row header's two columns were labelled in the wrong order and were relabelled
afterwards, the rule untouched).

- **Parity holds exactly.** The shipped estimator re-run on each whole master equals the recorded anchor to 0.00 percent,
  so the baseline is what the code gives.
- **The kill fires.** On the validation split (135 session-channels over 51 sessions), the candidate's typical error is
  x1.233 against the baseline's x1.250, and it reads under 0.90 on 83 against 65.
- **Predictions 2 to 5 miss.**
  - (2) Within 10 percent on 43 of 135 (31.9 percent), against the baseline's 57.
  - (3) x1.233.
  - (4) The two hard mono nights rise only from 0.31 to 0.45 (ASI1600MM Ha) and from 0.55 to 0.61 (ASI294MM Lagoon).
  - (5) The dense star fields rise by 0.03 to 0.15 and stay at 0.46 to 0.79, but for two of the Sagittarius star
    cloud's channels.
- **(1) holds where it can be read, and it is the step's one lasting finding: `k` is a constant of the integration.**
  - Drizzled: 0.806 in all three channels over 22 tuning sessions, sd of ln 0.004.
  - Demosaiced: 0.695 / 0.769 / 0.691 (R / G / B) over 8 sessions, sd 0.025 to 0.050. Green is its own, as the shape
    measurement said.
  - Mono: one tuning session (0.860), so it cannot be read.

**What it says.** The candidate gains a little on the structured fields (68 of 135 readings move nearer the truth). But
it reads the ordinary drizzled narrowband fields, where the blocks were at 0.91 to 0.95, about 5 percent lower (0.86 to
0.90), so the bias moves to where the baseline was nearly right. On a real master the finest scale is not the clean band
the synthetic filaments made it look. Star cores and sharp structure put several percent of themselves there on every
field, and the structured fields keep most of their excess: their structure is fine too. The 2026-09-28 entry's limit
holds for a second, quite different single-frame statistic. **No one-frame statistic tried so far separates shared fine
structure from noise on these masters.**

What remains, in the order the evidence points:
- **The stacker's per-pixel standard error** (the 2026-09-28 entry's last paragraph): a measurement of the scatter the
  half pairs measure. It is exact for TianWen's own masters and does nothing for a foreign one.
- **For H7's training, a true anchor for the injection.** The sub-calibration anchor reads the mono half pairs at 0.96 to
  1.12. It leaves the deploy plane's over-read in place, which `est` measures.

Both are the owner's choice: H7 waits on E16c by the owner's decision of 2026-10-05.

#### E16c step 2: the stacker's per-pixel standard error (the owner's choice, 2026-10-05)

The owner chose the measurement over another estimator: the stacker writes each master's standard error per channel
and pixel, and the plane is read from it wherever it exists. The estimator stays only as the fallback for a master
TianWen did not stack. Phases:

| phase | what | status |
|---|---|---|
| S1 | the plane in both per-pixel loops (`Integrator`, `StreamingIntegrator`; so InRamAllFrames, TilePipelined, Float16Staged, FootprintStaged), `IntegrationResult.StandardError`; the sidecar's writer and reader (`.stderr.fits.gz`, ln-coded), carried through `MasterPostProcessor`'s unit scale and crop | DONE 2026-10-05 |
| S2 | the drizzle strategies (`DrizzleScatter`: the kept deposits' area squared and centred squared deviation, in both layouts) and ChunkedTwoPass (per-channel kept counts and centred squares; its one shared kept count, channel 0's, had divided every channel's sum) | DONE 2026-10-05: drizzle 1.002 to 1.010, two-pass 1.001 to 1.024, RMS over RMS |
| S3 | the bake: master and half-master planes on `RegisteredSession`, the store's sidecar, MEASURED tile planes (`PlaneMeasured` on the row), recipe version 4; `MasterPostProcessor` scales and crops it with the master; `noise-check --anchor stderr` reads the sidecar | DONE 2026-10-05: at the sky each half's error reads its pair's spread at 0.96 to 1.04, the master's 1.01 to 1.06 |
| S4 | the validation against the half pairs, pre-registered ("E16c S4" below), on a re-bake of the halved sessions | READ 2026-10-06: not killed (72.6 percent within 10 percent, x1.087); drizzled right, demosaiced 11 percent under the pairs (result below) |
| S5 | the runner reads the sidecar beside a master, the estimator its fallback | the star remover's runner, on by default in `remove-stars` and its workbench step (#2831, the owner's word of 2026-12-18; `--no-measured-noise` turns it off; star-remover-training.md, "The runner's noise plane, read from the stack's measurement"); each pixel's measurement is held at or under the estimate's there (a star's own scatter over the frames, and #2833's wrong sidecar, are not the grain). The denoiser's runner not yet |

**What the plane is, measured before it was fixed (`StandardErrorPlaneTests`).** The rule is one frame's noise, read
robustly from every finite sample (1.4826 times the MAD about their median), over the square root of the kept count.
It was not the first rule.

The first rule was the survivors' own scatter over their count. It failed its test, frames of known noise with 3 percent
hot outliers under the sigma clip: the master's error over that plane spread 1.164 per pixel, with tails to 7.6. An
iterated clip tightens on some columns until the survivors cluster, and their scatter then says the mean is far better
known than it is.

The robust rule reads the master's error, RMS over the plane's RMS over the frame (what a low-passed plane uses), at
0.974 to 1.003 in every channel, clipped or not (0.993 to 1.024 before the finite-sample correction below: a plane
unbiased in the mean has an RMS a little above the truth). Per pixel it reads 0.97 to 1.07, a MAD of 40 frames reading one pixel's
noise to about 18 percent.

**A MAD of few samples reads low, so the rule carries the finite-sample correction** (`StandardErrorPlane.MadBiasCorrection`,
found by S3's fixture). The fixture's halves have four subs each. Their standard error read 0.72 of the pair's spread at the
sky, the mean of 1.4826 times the MAD of four Gaussian samples being 0.735 of the truth: 0.887 at 8, 0.949 at 16, 0.975
at 32. The plane is linear in this value and is blurred before a model sees it, so its local mean is what must be right,
and a half of 10 to 30 subs would read 4 to 9 percent low, the size of E16c's whole question. The factors to 20 samples
are simulated for this median convention, four million columns each, and are within a percent of Croux and Rousseeuw's
table. Past 20 the rule uses their `n / (n - 0.8)`. Corrected, every count from 2 to 40 reads the truth to 0.1 percent.

**The measurement also reports where the halves really differ, and a robust spread does not.** On the fixture (four
subs a half, so no clip), 0.5 percent of the sky pixels read ten times their sky's error or more. There the two halves
differ by 53 to 117 times the pair's MAD spread, hundreds of ADU over a sky noise of 0.7, worst in red and blue: the
demosaic's errors around stars, each sub its own. A tile's plane carries them, so the halves' plane reads its pair's
noise at 1.14 by the median and 1.78 by the mean, where the model's plane read 1.02 by the mean. Whether a model should
be told that error is there is S4's and the training read's question, not the measurement's: it is the error N2N's other
half really has there. A real half has 20 subs or more and a clip (`MinFramesPerRejectedHalfMaster`; a drizzled one
`DrizzleStrategy.AutoSelectMinFrameCount`), so its tail should be far thinner than the fixture's; S4 measures it.

**The sidecar's storage.** A map's usual quantisation spans `[0, max]` linearly and reads a non-finite pixel back as 0.
Under bright star cores that loses a sky-level standard error, and it reads an uncovered pixel as noise known exactly.
The standard error is therefore stored as its logarithm in 16 bits, with the bottom code reserved for "absent".

#### E16c S4, the measured standard error against the half pairs, pre-registered (2026-10-05)

Written before any real master carried a measured standard error, and before the pilot below returned a number.

**The store** is `D:\Astro-Dataset\2026-10-05-stderr`. It holds the 73 halved sessions of the full store (82 readings
with their pier sides), baked at recipe 4 with the full store's roots and arguments and two subs a cell: the owner's
choice of 2026-10-05, all 82 readings, lean, after R2a.

**A pilot runs first** (`C:\temp\e2\run-s4-pilot.ps1`): three of the 73 into a store of their own, each where the shipped
estimator over-read most and each quick to bake. They are the ASI294MM's Lagoon 2022-06-28 (mono), the ASI533MC's Prawn
2022-05-29 (demosaiced) and the Uranus-C's Lagoon 2023-08-03 (drizzled). Its question is one the fixture cannot ask. The
bake integrates without normalising, so a pixel's scatter over a real night's subs holds the sky's drift and the
transparency's too. The interleaved halves cancel both, so the measurement would over-read the pairs, most where the
signal is bright. The pilot's three readings count in S4 as well; nothing is tuned on them.

**The measure** is step 1's: `noise-check --cells 120 --seed 1 --anchor stderr --bright-gate relative --table`. It is
read per reading and channel, as the quiet cells' median of the half pairs' difference over the prediction. The
prediction is the master's measured error, smoothed at the plane's scale, times root of N (1/N_A + 1/N_B) / 2. Under 1
is an over-read.

The baseline is the shipped estimator (`blocks`) on the same masters and cells in the same run. In step 1 it was within
10 percent on 102 of 226 session-channels (45.1 percent), with a typical error of x1.231 and 58 readings under 0.80. Its
median was 0.559 on mono, 0.942 demosaiced and 0.913 drizzled.

**Parity first.** The masters must be the same pixels as the full store's: `blocks` equals step 1's table within 1
percent on every reading present in both. If it does not, the bake changed the masters and nothing below is read.

**Predictions.** Nothing is fitted, so every session-channel counts and there is no tuning split.
1. Within 10 percent on at least 85 percent of session-channels. Moderate confidence.
2. A typical error, exp(mean |ln ratio|), of at most x1.06. Moderate.
3. No dependence on structure: over the readings where `blocks` is under 0.80, the median is within 0.92 to 1.08.
   Moderate. These are the nebula and dense star fields every single-frame statistic over-read.
4. Each kind's median, mono, demosaiced and drizzled, is within 0.95 to 1.05. Moderate.
5. The two hard mono nights, the ASI1600MM's Ha 2025-02-06 and the ASI294MM's Lagoon 2022-06-28, read within 10
   percent. They were at 0.31 and 0.55. Moderate.
6. Bright cells against the same session's quiet cells (the relative gate) are within 15 percent in at least 80
   percent of the sessions that have them. Low to moderate: a bright pixel's scatter also carries the transparency.

**KILL:** fewer than 70 percent of session-channels within 10 percent, or a typical error above x1.10. Either says the
measurement is not the pairs' noise on real nights, and no plane is cut from it until the cause is found; frame-to-frame
drift is the pilot's suspect.

**What it cannot settle.** Whether a model trained on the measured plane does better, which is E16c's training step and
H7's re-run. A foreign master, which keeps the estimator. And a star's core, where the scatter also holds the seeing,
which the quiet cells leave out.

**Amended after the pilot (2026-10-05), the predictions and the kill untouched.** The pilot found what it was run for,
so the measurement S4 reads changed before the 82 were baked.
- **What the pilot read, as built.** The measured error beat the shipped estimator on all three nights and still
  over-read their pairs:
  - the Uranus-C Lagoon (drizzled) at 0.88 / 0.90 / 0.95, where the estimator read 0.46;
  - the ASI294MM Lagoon (mono) at 0.75, against 0.55;
  - the Prawn (demosaiced) at 0.85 / 0.77 / 0.88, against 0.53.
- **Why: the frames drift.** Over the night, a sub's sky level spread 0.7 to 2.1 times one sub's noise (the full
  store's sub rows). A staged integration takes no offset off its frames, so a pixel's scatter over them holds that drift
  and the drift's turning gradient. A drizzle shifts each frame's whole sky and kept the local remainder. Interleaved
  halves average the same drift and cancel it.
- **The fix: the error is read about each frame's drift** (`FrameDrift`). Each frame's 32 px block medians, against
  their median over the frames, are taken out of the scatter, never out of the master. A staged frame's blocks are
  taken as it is warped. A drizzle's are taken on the raw mosaic per colour and carried to the canvas through the
  frame's transform.
- **And what the composition does to it.** A clip over a drifting column keeps a frame at one pixel and drops it at the
  next. A Bayer drizzle builds each cell from the frames whose photosites of that colour land there. Either way, the
  drift a pixel averages varies from pixel to pixel as noise the halves do not share. It is added to the variance:
  `StandardErrorPlane.OfDrifting`, and `DrizzleScatter`'s kept-drift plane.
- **Measured on fixtures:** the plane reads a drifting master's noise at 0.98 to 1.03 staged and 0.96 to 0.98
  drizzled. Read raw it was 0.45 to 0.53 staged, and 1.19 drizzled without the composition term.
- **On the pilot's two staged nights it reads 1.09 (mono Lagoon) and 1.01 / 1.04 / 1.04 (Prawn).** The pair check
  scales the master's error by root 2 to a half's. A half's composition noise goes as one over its frame count, so the
  check under-predicts a pair a little where the clip works hard. Each half's own tiles carry the half's own error.
- **On the drizzled night it moves nothing:** 0.88 / 0.91 / 0.95. The error moved per pixel by up to 4 percent, but its
  median moved by 0.1, so once each frame's whole sky is shifted the drizzle's local drift is negligible. Nor is it the
  unit scale: the master's and the halves' recorded skies agree to 0.05 percent. Within the night every quiet cell
  reads 0.88 to 0.91, whatever its structure (`noise-check --cell-table`).
- **Two quieter drizzled nights read 0.99 / 0.99 / 0.99** (ASI533MC Orion 2025-12-17) **and 0.97 / 0.96 / 0.97**
  (RCW 27 2026-01-23); the shipped estimator read them at 0.96 to 0.99 and 0.92. So the drizzle path is sound, and the
  Uranus-C Lagoon's over-read belongs to that field, the densest of the five (the shipped estimator read it at 0.46).
  Over the five pilot nights, 12 of 13 channels are within 10 percent, against the shipped estimator's 3.
- **Since #2815 the drift comes off the frames themselves**, before the clip and before a drizzle's deposit, because it does reach the
  master: as a stripe from one pixel row to the next. A staged frame's is read off its difference from the first frame, no longer off its
  own medians, which took a giant star's glow for sky. So a master's drift no longer varies from pixel to pixel, both composition terms
  are gone (`StandardErrorPlane.OfDrifting`, the kept-drift plane), and the drizzled night's "negligible" above holds for that night only.
  [How a stack is levelled](../architecture/stacking-render-pipeline.md).
- **Since the pilots informed the method, their five nights are reported apart** from the other 77 readings in S4's
  read, as well as in the total.

#### E16c S4's result: not killed, four predictions of six missed; the demosaiced masters under-predict (2026-10-06)

Read as registered from `noise-check`'s table and text output (`C:\temp\e2\s4-table.tsv`, `s4-noise-check.txt`), the
standard error against the shipped estimator (`blocks`) on the same masters and cells:

| | measured error | shipped estimator | registered |
|---|---|---|---|
| within 10 percent (1) | 164 of 226 (72.6 percent) | 102 of 226 (45.1) | at least 85; the kill under 70 |
| typical error (2) | x1.087 | x1.231 | at most x1.06; the kill above x1.10 |
| where `blocks` reads under 0.80 (3) | median 0.968 over 58 | | 0.92 to 1.08 |
| each kind's median (4) | demosaiced 1.110, drizzled 0.974, mono 1.048 | | 0.95 to 1.05 |
| the two hard mono nights (5) | 0.968 (ASI1600MM Ha), 1.089 (ASI294MM Lagoon) | 0.31, 0.55 | within 10 percent |
| bright against quiet (6) | 11 of 18 sessions | | at least 80 percent |

- **The kill is not met, by little on both counts.** (3) and (5) hold; (1), (2), (4) and (6) miss.
- **The pilot nights apart:** 12 of 13 channels within 10 percent, x1.044. **The other 77 readings:** 152 of 213
  (71.4 percent), x1.090.
- **Parity misses on three channels of 226, and neither cause is the bake.**
  - The ASI585MC's BlueCut Lagoon 2025-05-25 (`blocks` 1.011 and 1.022): its master is bit-identical in the two stores.
    Its quiet cells moved (98 against 100), and nine other readings' counts moved too, all within 1 percent.
  - The ASI533MC's Rim Nebula SII night of 2024-07-06 (green 0.959): its master's green IS different, 0.39 ADU lower
    over 91 percent of the pixels (2.3 percent of its sky) with more pixels rejected. Its red and blue are bit-identical
    and so are its calibration masters. A single-line filter in front of a colour camera is not a use case (the owner,
    2026-10-06), so the cause is not chased. Without that reading: 164 of 223 (73.5 percent) within 10 percent, x1.086,
    the same verdict.
- **Where it misses, by kind.**
  - Drizzled (141 channels): 127 within 10 percent, x1.041. The plane is right.
  - Demosaiced (75): 32 within 10 percent, x1.161, a median of 1.110. The pairs differ about 11 percent more than the
    plane predicts, on most demosaiced nights alike (Vela 2022-12-03 1.22 to 1.25, Horsehead 1.16 to 1.28, Pleiades
    1.15 to 1.19, V1045 Ori 1.14 to 1.16, M83 1.13 to 1.17). The pilot's Prawn read 1.01 to 1.04 and is the exception,
    not the rule.
  - Mono (10): 5 within 10 percent. The ASI1600MM luminance eta Car 2025-02-20 reads 1.18 to 1.27 on all three pier
    sides.
- **Three nights read the other way, the plane two to three times too large:** the QHY178M's Running Chicken
  2023-03-17 (0.33), the ASI585MC's SMC 2024-10-02 (0.60, 0.42, 0.92) and its BlueCut Lagoon 2025-05-25 (0.43, 0.43,
  1.26). The shipped estimator read the first two low as well.
- **(6) misses in both directions**: the BlueCut Lagoon's bright cells at 1.74 and 1.37 of its quiet ones, the ASI1600MM
  luminance at 1.35 and 1.50 on two of its three sides, the ASI533MC's eta Car 2026-02-20 at 1.16 in red; and the other
  way the Uranus-C eta Car, the ASI294MC eta Car and the ASI533MC LMC, three drizzled nights at 0.75 to 0.88.

**What it decides.** No plane is cut from a demosaiced master's measured error until its 11 percent is explained; the
drizzled masters' plane is ready. The training proposal (E16c's step 3) and S5 wait on the owner, as do the two leads:
why a demosaiced pair differs more than its frames' scatter says, and what the three over-reading nights share.

### 2026-10-05: H7, pre-registered

Tracked by #1260. Written before any H7 export, cache or model existed; `training/denoise/run-h7.ps1` copies it into
its header, and this entry is the record.

**What H7 asks.** Two things. Does a denoiser trained on mono masters alone, by E16b's arm recipe, denoise a mono
master from a camera it never saw, without smoothing it? And does it beat the shipped colour model given the mono
plane as three equal channels? If not, mono could be served with no new weights. The second answer decides gate 3
(H7's "Where it stands" above): a second weights file, or none.

**The pool** is the full store, `2026-09-29-full`: 23 one-channel nights over six cameras. 18 remain once two kinds
are taken out:
- the pinned test nights: LDN 1622 Green, ASI1600MM luminance eta Car 2025-02-20, and Leo Triplet;
- the two ASI294MM Rosette plates the Stars mode's linearity test refuses (2021-12-31 and 2022-01-09). A plate the
  runner's auto-detect reads as already stretched gets a stretch at export that the product would never apply.

The 18 are split four ways:

- **Held out by camera: the QHY178M, all four nights** (`E-cam`).
  - Primary eval: Helix 2024-08-12 and Running Chicken 2023-03-17. Both have half pairs, and no other mono session
    holds either sky.
  - Scored and read apart: Vela SNR 2022-12-03. It has halves, but the ASI294MM's Vela night trains on that sky.
  - Not used: M42 2022-12-03, which has no halves and no calibration.
- **Held out by night: the ASI1600MM luminance 2025-02-20** (`E-night`). It is the pinned test night and has halves.
  Its camera and its eta Car sky both reach training, through the ASI1600MM's Ha night of 2025-02-06 and the
  QHY183M's SII. It is the within-camera reference; its flip halves are the same sky and are left out.
- **The trainer's val**, used only for the plateau schedule's held-out loss: ASI294MM LMC 2021-12-29, and the QHY183M's
  night of 2024-03-02 (filed under its capture software's name). Each is the second night of a sky the pool trains on.
- **Train: 12 nights from five cameras.** These are ASI294MM luminance ×6 (Cen A, M42, Lagoon, LMC 2021-12-11, Rim
  Nebula, Vela SNR), ASI1600MM Ha, QHY183M SII 2024-03-07, ASI183MM Ha (Rosette), and the QSI 683ws's Blue, Red and
  H-alpha nights (LDN 1622). Half the twelve come from one camera and a quarter from one field. That is stated here,
  not balanced.

**The arm, `mono`, is E16b's arm recipe on that pool:**
- the export: `dataset degrade --mode noise --shape warped --cells 120 --draws 8 --seed 1 --noise-anchor
  master-calibration`, with the mono shape at its calibrated default (`--warp-sigma-mono 0`, #1243);
- bright cells by E16b's rule: `dataset bright-cells`, up to 45 per training night, the export's sample left out,
  no widening;
- prepare `--channels 1`, 45 cells per training night and 120 per val night;
- E16b's training line: `--cond-map`, L2 with the DoG bands, the plateau schedule, a 60,000-step cap;
- seeds 0 to 3.

The CPU stages run now. Training starts only after R2a's runner has exited (the owner, 2026-10-05).

**The eval** is one cache cut from the store's own tiles: master, half A, half B, and half A's planes, at
`--channels 1`. Each eval night contributes 60 cells, plus up to 20 bright cells read off half B by the rule. Scoring
is `n2n_starsplit.py --per-session` in E16b's two conditions, `orc` (primary) and `est`. Two kinds of model are scored:
- `mono_s0` to `mono_s3`;
- `rgb`: `convmapb_s2`, the shipped checkpoint (`bb_e16barm_s2.pt`). Each mono tile goes in as three equal channels,
  and the output is averaged back to one. This needs `--replicate-mono`, new for this run; without it, a channel
  mismatch is refused.

**Checks.** A failure stops the run and is never worked around. D1 and D2 run before training, D3 before scoring.
- D1. Every one of the 14 export nights exported, with 0 failed, and the training cache's `meta.json` says one channel.
- D2. `dataset noise-check --anchor master-calibration --bright-gate relative` runs on the export's nights with half
  pairs: ASI294MM Cen A, M42 and Lagoon, and ASI1600MM Ha. It passes if the anchor is within 10 percent on quiet cells
  and bright cells are within 15 percent of quiet. Gate 1 (#1243) calibrated the injected noise's SHAPE on mono; this
  checks its LEVEL.
- D3. Each eval night solves, and its sky level (under 0.15) is readable in the 0-1 and 1-2 px bands. A night that is
  not readable is reported as unreadable, not predicted.

**Predictions.** All are read in `orc` at full strength, as seed means. `E-cam` is read per field (Helix, Running
Chicken). The bands are 0-1, 1-2 and 2-4 px.

1. `mono` removes at least 15 percent of the noise on each E-cam field (the full-strength figure per session).
   Moderate confidence: E16b's arm removed 23.9 on colour fields.
2. Detail kept in the 1-2 px band is at least 0.97 at every readable level of each E-cam field. **KILL below 0.92**:
   a mono model that smooths an unseen camera is not a candidate, whatever it removes.
3. On both E-cam fields, `mono`'s 0-1 px error left at the sky level is at least 0.05 below `rgb`'s. Low confidence.
   Three equal channels carry noise perfectly correlated across colour, which no colour training tile had. A model
   that reads correlation across channels as signal should leave it in.
4. The camera's cost: `mono`'s sky 0-1 px error left on each E-cam field is within 0.10 of its E-night value. Low
   confidence, because the fields differ as much as the cameras do.
5. `mono`'s full-strength removal under `est` is within 4 points of `orc`, averaged over the four eval nights.

**KILL for the arm:** prediction 2's kill, or prediction 1 under 5 percent on both E-cam fields.

**What follows.** Prediction 3 decides gate 3's shape:
- if it holds, a second weights file, with `N2nDenoiser` choosing by channel count;
- if `rgb` is as good (within 0.02 of `mono`'s sky error left and of its detail kept), mono is served by replication
  with no new file.

Either way, the choice is the owner's.

**What it cannot settle.** Other mono cameras than these six; narrowband mono beyond the one SII and three H-alpha nights that train;
how much the result leans on the camera that supplies half the pool; and a seed spread wider than four seeds can show.

#### H7, held after D2 failed, before any model (2026-10-05)

**D2 failed, which is what it was there for.** D1 had passed (14 nights, 0 failed, the cache one channel), and the run
stopped before the eval cache, D3 and any training (`C:\temp\e2\h7-d2.txt`, `h7-d2-subcal.txt`). D2 read the four
training nights that have half pairs: 457 quiet cells, and 12 bright cells on M42 and the ASI1600MM Ha. Measured over
predicted, the gate being 10 percent:

| night | master-calibration | sub-calibrations |
|---|---|---|
| ASI1600MM Ha, eta Car 2025-02-06 | **0.31** | 1.01 |
| ASI294MM Lagoon 2022-06-28 | **0.55** | 0.96 |
| ASI294MM Cen A 2022-03-12 | 0.86 | 1.08 |
| ASI294MM M42 2021-11-28 | 0.93 | 1.12 |
| pooled | 0.819 (fails) | 1.031 (passes) |

The half-pair anchor read 0.991 and the sub-MAD anchor 2.251. Under the sub anchor, bright cells were within 0.996 of
quiet ones.

**What it says.** The master anchor is the block estimator the runner calls on the frame at inference. On the two
nebula-filled nights its "quiet" blocks are not sky, so it reads structure as noise: 1.8 and 3.2 times the truth.
E16b met the same over-read on two dense broadband fields (LMC and Tarantula, 0.5 to 0.7). Mono nights are more often
nebula-filled narrowband frames. Training on the master anchor would over-inject on those nights. Worse, the plane at
deploy would tell any mono model the same inflated noise on such a frame.

The sub anchor is true on mono at training time: neither of the reasons it failed on colour (drizzle depth, per-frame
scale) reaches a mono master. But it exists only at export, since the runner has no subs.

**The owner's decision (2026-10-05): H7 waits for E16c** (#1160). Re-anchoring the export would leave the deploy
plane's over-read in place, and a relaxed gate would accept it. So H7 resumes once a single-frame estimator reads a
nebula-filled frame's noise within the gate, validated on these half pairs; the ASI1600MM Ha and the Lagoon are its
hardest cases. That requirement is added to E16c's own (the read share), since both concern the one estimator the
export and the runner share.

What happens to the material:
- The export (`D:\tianwen-scratch\degraded\h7`), the training cache (`n2n-h7`) and the bright-cell list are kept. They
  carry the master anchor, so H7 re-exports when it resumes.
- The bright-cell dose was 7 cells over 2 nights (M42 5, the ASI1600MM Ha 2), against E16b's 45. That is the pool as
  registered, with no widening.
- The pre-registration is otherwise unchanged. D2 re-runs against whichever estimator E16c provides.

#### 2026-10-24: an unseen mono camera, held out from the next bake on

Astro Pixel Processor's free SMC sample is the store's first true mono CCD night and its first night from someone
else's rig: iTelescope T08 (Siding Spring, 106 mm f/5, an FLI camera with 9 um pixels, 3.5 arcsec/px), NGC 292 through
L, R, G and B, 14 x 300 s each on 2019-08-23, raw, with its own 19 bias, 28 darks at 300 s and 10 flats per filter. It is
copied to `D:/Astro-Unsorted/SMC iTelescope T08 APP sample` and its four sessions are in `dataset-parameters.json`'s
`heldOutSessions` (the owner, 2026-10-24): scored, never trained on. `dataset coverage` over `D:/Astro-Unsorted` resolves
all four with a same-filter flat, a dark and a bias, and none below the 10-sub floor.

What it is for, when H7 resumes:
- **An `E-cam` night of a seventh camera**, a CCD where every training camera is CMOS, so prediction 2's detail-kept
  kill reads on a sensor no mono model has seen.
- **A broadband star field, not a nebula-filled frame.** It is the case D2's master anchor got right, so it can tell an
  E16c estimator's error on nebulae apart from one it makes everywhere.

What it is not: part of the pre-registration above. It enters H7 only when the owner adds it on resuming, and it is in no
store until the next bake (the `2026-09-29-full` store predates it). Its limits are stated now rather than found later:
one night and one field for four sessions, half masters of 6 or 7 subs after the gate (which drops five subs in the
night's elongated stretch, 14:02 to 15:30 UT), and 3.5 arcsec/px sampling, which leaves it no use to the deconvolver.
The quality gate's hot-pixel pass also flags about 0.6 % of the sensor at sigma 8, over its budget, which the noise check
should read before any score is believed.

### E17: the shipped model averaged over views of each tile (2026-12-05)

Tracked by [#2647](https://github.com/SharpAstro/tianwen/issues/2647), where it was pre-registered before any score
existed, with an amendment posted before scoring. The star remover averages each tile over its views at inference
(#2633), and the denoiser ran once. E17 scored the SHIPPED weights at 1, 2, 4 and 8 views on E16b's eval, through
onnxruntime on the CPU in the scorers (`n2n_smoke.denoise_onnx`; a model is named `path#vN`). It took the views in the
star remover's order: 2 is the tile and its mirror, 4 the quarter turns. No training. `training/denoise/run-e17.ps1`
ran it and `e17_read.py` reads it (`C:\temp\e2\e17-read.txt`).

**Rebuilding the eval.** E16b's eval caches were deleted on 2026-10-11, so they were rebuilt from the same bakes with
`run-e16b.ps1`'s prepare lines. Three things in the stores had moved since:
- **The re-key.** The full store was re-keyed on 2026-10-02: two of the three added fields' session ids gained their
  filter (`e17_rekey_lists.py` maps E16b's lists onto them). Their re-solved plates also missed the Gaia cache, so the
  September solves were linked under the new names.
- **The crowded check.** It could not be rebuilt: the re-key dropped the Sgr Star Cloud's half pairs, and their tiles
  are gone. Prediction 4 was replaced, before scoring, by the star column at matched removal.
- **Stale rows.** The store still holds 2,700 manifest rows of an older Orion H-alpha bake whose tiles were replaced.
  The prepare now skips such a session and says so, instead of stopping on it.

**D1.** The one-view row reproduced `convmapb_s2`'s published rows to the printed digit on 12 of the 14 fields, 1,384
numbers across both conditions. The two re-keyed fields (eta Car ASI533MC 2025-01-31, Lagoon ASI585MC 2025-05-25)
differ by up to a point of R: their tiles in the store are not the cells E16b scored. As registered, the read stops for
those two; the verdicts below are the twelve's, and the fourteen are printed beside them in the read for the record
(same direction everywhere).

`orc`, full strength, means over the twelve fields (bins readable on 12, 12, 5 and 3 fields):

| error left, 0-1 / 1-2 / 2-4 px | 1 view | 2 views | 4 views | 8 views |
|---|---|---|---|---|
| level under 0.30 | 0.357 / 0.497 / 0.706 | 0.352 / 0.492 / 0.694 | 0.347 / 0.482 / 0.677 | 0.347 / 0.482 / 0.677 |
| 0.30-0.45 | 0.677 / 0.841 / 0.999 | 0.672 / 0.835 / 0.993 | 0.663 / 0.824 / 0.967 | 0.663 / 0.821 / 0.967 |
| 0.45-0.60 | 0.776 / 0.904 / 1.062 | 0.766 / 0.882 / 1.038 | 0.758 / 0.864 / 1.000 | 0.758 / 0.864 / 1.000 |
| 0.60 and up | 0.857 / 0.953 / 1.080 | 0.850 / 0.943 / 1.063 | 0.847 / 0.930 / 1.007 | 0.847 / 0.927 / 1.007 |

Detail kept is the same to the third decimal at every view count, level and band (1-2 px: 0.963, 0.994, 0.990, 1.000).
The Gaia stars' amplitude spent at 10 percent removed is 4.36, 4.38, 4.37 and 4.37. R is 23.62, 23.76, 23.93 and 23.93.
`est` reads the same way, at the same sizes.

**Against the registration (2 views against 1):**
- (1), the 0-1 px error left falling by at least 0.01 at every level: **misses**, at 0.005 to 0.010.
- (2) **holds**: the 1-2 px band falls 0.006 to 0.022.
- (3) **holds**: detail kept is unchanged.
- (4), amended: **holds**, star spend +0.02.
- (5), R up a point: **misses**, at +0.13.
- (6) is mixed: 8 views gain no more than 4.

By the registered rule, two views are not adopted.

**What the registration did not ask, and what was adopted.** Four views, the quarter turns, do much more than the
mirror. Against one view they take 0.010 to 0.018 off the 0-1 px error left at every level, 0.015 to 0.040 off the 1-2
px band, and 0.03 to 0.07 off the 2-4 px band, which lands on bright nebula at the input's own level (1.000 and 1.007
against 1.062 and 1.080). Detail and stars are unchanged, and 8 views add nothing to 4. The quarter turns are what
the mirror lacks: a turn swaps rows and columns, which the mirror leaves in place.

The owner chose to apply it ("apply fixes as identified, both with star extraction and denoise", 2026-12-05). This is
the owner's call on an unregistered reading, not E17's rule. `N2nDenoiser.DefaultViews` is 4, and `N2nLinearRunner`
averages each chunk over its views, the plane made once from the chunk and turned with it, as the star remover does;
one view is the old path to the bit. It costs about four times the denoise's inference (a 3,000 px plate: about 18 s
against 5 s on the 1070, measured while it also trained). The denoiser's name carries the views and #1708's bound, so a
stored step from before is not reused.

`TheViewsAverageCommutesWithItsOwnSymmetry` pins the C# runner. Two views commute with mirroring the frame and four
with turning it, to 6e-4 on DirectML against one view's 2e-2 to 3e-2. The plane itself is mirror-symmetric to 1.5e-7,
so the rest is the GPU graph's own rounding of a turned tile; the CPU run the scorers made is exact.

### E18: the runner's bound taught to the net (#2652), pre-registered 2026-12-07

Tracked by [#2652](https://github.com/SharpAstro/tianwen/issues/2652), item 1; registered and launched as
[#2673](https://github.com/SharpAstro/tianwen/issues/2673) at the owner's word ("Launch both", 2026-12-07), beside R10.
Written by an investigator; `training/denoise/run-e18.ps1` carries it as its header. The trainer is a frozen copy of this
branch's `training/denoise`.

**Starts.** The first (15:22) trained nothing: the shared GPU lock's wrapper had a parameter block, and PowerShell bound
the trainer's `--out` as its own `-OutVariable`. The second (15:39) died at step 1000, at the first held-out probe after a
gate: the gate wrote its verdict into `score`, the name of the held-out objective's function in the same scope, and the
probe called a number. The objective became a function of that name on 2026-10-21 ("the synthetic clusters as training
tiles"); E16b (2026-09-30) asked for the gate and the plateau schedule together before it existed. The fix renames the verdict (`test_n2n_gate_and_plateau` fails without it), the frozen trainer was copied again
with that file alone changed, and the third start (17:23) runs the registered line unchanged.

**What it asks.** Whether the net can be taught not to make the move at the top of the stretch ("Bright pixels on a starless
plate are thrown to the ceiling" above: the plane tells a compact core its surroundings' noise, and the stretched L2 cannot
see a move of a plane sigma there), so the bound (`MaxMoveInSigmas`) stops binding on the net's own moves. The runner's
share (the level restore) is not this arm's: it is measured with the restore off.

**The recipe.** `--top-hinge W`: W times the squared excess of |output - truth| over 32 times each channel-pixel's own
noise, a mean over the channel-pixels inside the rim, in the tile's stretched units, in the training and the held-out
objective. The own noise is the stored plane carried from the level it was read at (the truth low-passed at 4.5 px, the
plane's two low-passes composed) to the pixel's own through the shot model and the stretch's slope in the small-balance
limit (`n2n_smoke.own_noise`; never over the exact noise at balances 2.3e-4 to 3e-2, within 6 percent to 0.97 at eta
Car's). No fp16 floor: at the top a draw and its truth hold the same fp16 value, so the term asks for the draw's own value.
Off, the trainer is its parent to the bit (`check-top-hinge.ps1`: 40 steps of E16b's line from the shipped weights on a
small cut of E16b's export, CPU, parent and off end on one weight hash, on another).

- **Init** `convmapb_s2`, rebuilt from the shipped ONNX (`n2n_from_onnx.py`: the export's initializers under the state
  dict's names; torch against onnxruntime 1.6e-7 on 16 eval tiles), since `bb_e16barm_s2.pt` went with E16b's caches.
- **Data** E16b's arm cache prepared again from the surviving export (`D:/temp/tianwen-scratch/degraded/e16b`) with E16b's
  prepare line and lists: 675 training cells (45 bright) and 240 val, as E16b logged.
- **Arms** `e18ctl` (no hinge) and `e18arm` (`--top-hinge 1e4 --top-sigmas 32`), each E16b's line with `--init-from`,
  `--lr 5e-5 --steps 20000 --max-decays 2 --clip-grad 8`, seeds 0 and 1 interleaved, final weights. The control separates
  the hinge from fine-tuning itself. **W = 1e4** puts the weighted term at about 3.5 percent of the pixel term on the first
  steps (the check's cache: 4.5e-10 against 1.3e-4 unweighted); it concentrates on the few channel-pixels over the bound
  (about 6 in a million per batch), each then pulled about 1e4 times harder than a sky pixel.

**Checks before training** (a failure stops the run): D1 the rebuilt weights match onnxruntime to 1e-6; D2 the cache holds
675 and 240 cells; D3 over the arm's first 500 steps the weighted term is 1 to 100 percent of the pixel term (its log's
`top` against `loss`).

**Baseline** (the shipped weights, four views, no bound, restore None, `CompareTheLevelRestoresAtTheTop`): 1,392 of the
net's own moves over 32 own sigma at 0.97 and up over the twelve plates, 173 under it (90 of them under 0.5 at the
thin-covered border of eta Car's frame on the two TianWen plates: item 2's).

**Predictions** (arm against control, seed means, the control expected near the baseline):

1. On the twelve plates, the net's own moves over 32 own sigma at 0.97 and up fall to at most 10 percent of the control's.
   Confidence moderate: the pairs ask for identity there and the term reaches every such pixel, but a core in a plate
   is not a core in a training cell (a few in 10,000 of the training pixels).
2. Under 0.97 they do not rise: at most the control's plus 10 percent.
3. E17's eval (`run-e17.ps1 -Tag e18 -Models convmapb_s2_v4=<onnx>#v4 e18ctl_s0=<pt>#v4 ...`, both conditions, read as
   `e17_read.py` reads): error left within 0.02 of the control's at every level and band, detail kept 1-2 px at the two
   bright levels at least 0.97, the Gaia stars' spend at 10 percent removed within 0.3, R within 2 points. The scorer's
   top bin starts at 0.60, so the hinge's pixels are a sliver of it.

**KILL**: detail kept under 0.97 at a bright level, or any error left 0.05 over the control's (the hinge smooths); or
prediction 1 above 50 percent (the term does not teach the move away). **What it cannot settle**: a plate whose cores the
training cells never resemble (a core with no star around it); the runner's restore, which only `Pedestal` removes; the
coverage border (item 2).

**It composes with the well-covered stretch, and is kept apart from it.** The owner asked (2026-12-07) that models be fed
only well-covered pixels in training and at inference: on the 18 eval masters the stretch's black point comes from a thinly
covered border pixel in 53 of 54 channels, and on eta Car 2026-02-20 a border pixel is up to 8 times the well-covered peak
that the training unit range divides by. The controller adds that as one option of its own (stretch statistics, unit range
and tile placement from the well-covered area, with a contract flag). E18 is the shipped stretch and touches none of it:
`--top-hinge` reads each pixel's noise from the stored plane and the truth's own stretched level, whatever stretch wrote
them, so an arm with both is the two switches set together, and its control is the well-covered option alone.

**How it is scored (E18).** The plates: `TIANWEN_N2N_BRIGHT_MODEL=<export>.onnx` (n2n_export.py, its contract beside it) and
`TIANWEN_N2N_BRIGHT_FITS=<plate>` through the GPU lock, `N2nBrightPixelProbe.CompareTheLevelRestoresAtTheTop`, read by the
"None" rows (`C:/temp/e2/fix-denoise-top/restore_read.py`). The eval: `run-e17.ps1 -Tag e18 -Models ...` (four views),
`n2n_starsplit.py` underneath, on E17's rebuilt caches.

#### E18's result (2026-12-07): KILLED by prediction 1's line

Read by `training/denoise/e18_probe_read.py` (the plates' "None" rows at k 32, as `restore_read.py` reads them) and
`e18_eval_read.py` (the eval, as `e17_read.py` reads E17), the arm and the control each the mean of its two seeds. All
four runs stopped at step 8,500 of 20,000 on the plateau schedule (`--max-decays 2`; the held-out objective's best at
step 2,500 in each) and their final weights were scored, as registered. The eval's shipped rows reproduce E17's
`convmapb_s2_v4` rows to the printed digit (350 numbers per condition).

| the net's own moves over 32 own sigma on the twelve plates, restore None | shipped | control s0 / s1 | arm s0 / s1 |
|---|---|---|---|
| at 0.97 stretched and up | 1,392 | 2,983 / 2,690 | 3,718 / 972 |
| under 0.97 | 173 | 240 / 215 | 135 / 152 |
| of the first row, on V1045's three plates | 644 | 2,174 / 1,840 | 3,114 / 400 |

- **Prediction 1 misses and the kill fires.** The arm keeps 82.7 percent of the control's moves at the top (2,345 against
  2,837); at most 10 percent was predicted and the kill is above 50. The seeds split: seed 0 has 125 percent of its
  control's, seed 1 36 percent.
- **Prediction 2 holds**: under 0.97 the arm has 143.5 against the control's 227.5 (250 allowed).
- **Prediction 3 misses on one line, under its kill.** Error left rises over the control's by up to 0.043 (orc) and 0.044
  (est), at 0.60 and up in the 0-1 px band (0.877 against 0.834 under orc); 0.02 was predicted and the kill is 0.05.
  Detail kept 1-2 px at the two bright levels holds (0.991 and 1.001 under orc), the stars' spend at 10 percent removed
  moves -0.13 (orc) and -0.10 (est), R +0.15 and +0.18.

**Outside the registration, for the record** (none changes the verdict):
- **Fine-tuning alone doubled the moves at the top.** The control was expected near the baseline and has 2,837 against the
  shipped weights' 1,392; 2,007 of them are on V1045's plates (644 shipped). E16b's line from the shipped weights moves
  the net at a core by itself.
- **The seeds differ by more than the arm moves.** V1045's plates read 3,114 and 400 for the arm's two seeds. Without them
  the arm has 588 against the control's 830 (71 percent); that cut was chosen after seeing the table, so it is a pointer,
  not a test.
- **What the term did on its own cells is not separated from fine-tuning.** In the arm's logs the hinge (the log's `top`, before
  the weight) falls from 1.4e-10 and 1.7e-10 at step 200 to 4.1e-12 and 5.7e-12 at step 8,500, and the share of channel-pixels over the
  bound from 4.8e-5 to 1.9e-5, both seeds alike. The control's log prints neither, so how much of that fall is the
  hinge's and how much is fine-tuning's cannot be read.

**What follows.** Nothing ships from E18: the runner's bound (`MaxMoveInSigmas`) stays the guard on the net's moves at the
top, and the pedestal restore (E18a) stays adopted. `--top-hinge` stays in the trainer, off by default, its parity check
standing. Whether training cells with plate-like cores (a clipped core with no star field around it) would teach the move
away is the registration's "what it cannot settle"; nothing is registered for it.

### E18a: is the pedestal restore safe to adopt? Pre-registered 2026-12-07, before any score

No training. The shipped weights at four views on E17's eval, the level restored three ways per tile: not at all (`none`,
what every scorer did until now, so E17's own rows), as shipped (`stretched`) and as one linear pedestal (`pedestal`, the
chunk's two medians' difference in linear added to each output pixel and stretched back). Adoption is the owner's call;
this says whether the pedestal costs anything the eval reads.

**The scorer's restore is the runner's.** `n2n_smoke.restore_level` (a model spec's `@stretched` / `@pedestal`) takes each
tile's median offset over the whole tile, as the runner takes it over the whole chunk, and each half-A tile's stretch
balance from the export's manifest (`StretchBalance`). On eta Car 2026-02-20's core tile through the shipped graph, the
runner's `RestoreLevel` and the scorer's agree on all 196,608 channel-pixels to the bit in both modes
(`N2nLevelRestoreTests.TheScorersRestoreIsTheRunners`, fixture by `n2n_restore_parity.py`).

**How.** `run-e17.ps1 -Tag e18a -Models none=<shipped onnx>#v4 stretched=<...>#v4@stretched pedestal=<...>#v4@pedestal`
(the net runs once per field; the three restores are applied to its output), both conditions, read over E17's twelve
readable fields as `e17_read.py` reads them (`e18a_read.py`).

**Predictions.**

- D1: `none` reproduces E17's `convmapb_s2_v4` rows to the printed digit on the twelve fields, both conditions.
- P1: `stretched` equals `none` to the printed digit on every error left, detail kept, star spend and R row. A constant per
  tile and channel moves no band (each is a difference of Gaussians), no MAD and no peak over its tile's median. Confidence
  high; it checks the instrument, and says the eval cannot see the shipped restore at all.
- P2: `pedestal` against `stretched`: every error left and detail kept row within 0.005, at every level, band and in both
  conditions; the largest differences at 0.60 and up and 0.45-0.60, where the stretch is flattest and the two restores part
  most. Star spend at 4 and 10 percent within 0.1, R within 0.1 points. Confidence moderate: the pedestal is the shipped
  constant times the stretch's slope ratio, which follows the output's structure and residual noise at a level of about
  1e-3 of the image.
- **Safe** if P2 holds and no bright detail kept row (1-2 px, 0.45 and up) falls by more than 0.002. **Not safe** if any
  error left row worsens by more than 0.01 or a bright detail kept row falls by more than 0.005.
- The plates (four views, the exact pedestal): bound off, the moves over 32 own sigma over the twelve plates at most 1,700
  (the first-order form gave 1,580, the net alone 1,565), and the sky within 0.01 of a pixel's own noise of the shipped
  restore on average; bound on, the bound holds exactly those pixels (its count equals the bound-off count, one plate run
  with the bound to show it).

#### E18a's result (2026-12-07): between the registered lines, every move toward less error

Read by `e18a_read.py` (`C:\temp\e2\e18a-read.txt`), twelve fields, both conditions.

- **D1 holds**: `none` reproduces E17's four-view rows on all 408 numbers per condition, none beyond one printed place.
- **P1 holds**: `stretched` equals `none` to the printed digit (408 numbers, both conditions). The eval cannot see the
  shipped restore at all.
- **P2 misses as written, toward less error.** The largest mean move is 0.010, not under 0.005, and it is a fall of the
  error left at the bright levels: at 0.60 and up 0.847 to 0.840, 0.930 to 0.920 and 1.007 to 1.000 (`orc`, 3 fields;
  `est` 0.843 to 0.833 and 1.010 to 1.000), at 0.45-0.60 the 2-4 px band 1.000 to 0.992 (5 fields). No error left row
  worsens by more than 0.0017 (`est`, 0.30-0.45, 1-2 px). Detail kept moves by at most 0.002 except `est`'s 1-2 px at
  0.45-0.60, 0.990 to 0.986 (5 fields, one field moving by a printed unit). The Gaia stars' spend rises 0.02 to 0.10, R
  falls 0.02 to 0.05 points.
- **Verdict by the registered lines: neither.** Not "safe" (P2's size, and `est`'s bright detail kept at -0.004 against
  the 0.002 bar), not "not safe" (no error left worse by 0.01, no bright detail kept down by 0.005).
- **The plates hold their prediction**: the exact pedestal leaves 1,576 moves over 32 own sigma on the twelve plates
  (1,392 at 0.97 and up, the net's own, as with no restore) against the shipped restore's 7,309; the sky moves 0.0015 to
  0.0055 of a pixel's own noise on average; with the bound on it holds exactly those counts on every plate (7,309 shipped,
  1,576 pedestal).

So the pedestal removes the runner's share of the top-of-stretch moves, lowers the bright levels' error left by up to
0.01, and costs at most 0.004 of bright detail kept and 0.1 of star spend on the eval. Adoption is the owner's call.

**Adopted** (2026-12-07). Asked after this read whether the shipped denoiser should switch to the linear level restore,
the owner answered "Adopt it". `N2nLevelRestore.Pedestal`, the exact form measured here, is now the default of
`N2nLinearRunner.Run` and so of `N2nDenoiser`; `Stretched` stays selectable for a probe (`N2nBrightPixelProbe`, the
scorer's `@stretched`). The denoiser's name says the restore (`... x4, bound 32x, linear level`, 64 characters, inside the
`ENHDENOI` card's 68), and the name is in every enhance step's key (`ServedBy`), so every stored enhance step that ran
the denoiser keys anew and none is reused across the change.

### The well-covered stretch: one option, in the contract (2026-12-07)

The owner asked that models be fed only well-covered pixels, in training and at inference. **Built** as one option shared
by the star remover and the denoiser, off by default and stated in the model contract (`ModelContract.StretchWellCovered`,
checked both ways, absent in every shipped contract, so the shipped models keep their behaviour exactly):
`WellCoveredStretch` measures the stretch's statistics (black point, median and, in training, the unit range's peak) over
the well-covered area alone, the coverage plane's crop where the frame comes with one (`Image.CoverageCropRectangle`) and
the autocrop estimate otherwise; `ChunkedNafnetRunner.InputStretchParameters(..., wellCovered, coverage)` is the one place
it enters the stretch, and both runners take it from the contract (`N2nDenoiser`, `OnnxTianWenStarRemover.Open`, which
also takes an override for measurement). In training, `tianwen dataset degrade --stretch-well-covered` (every mode,
the star remover's stars export too) reads each master's unit range and statistics over its area and keeps only cells
inside it, recorded per row (`StretchWellCovered`, not written when off); `n2n_smoke.py --prepare` carries it to
`meta.json` and `n2n_export.py` into the contract. Not yet: the P0 bake (`DatasetTileExporter`), whose tiles already sit
inside the all-frames rectangle but whose statistics read the whole frame. Pinned by `WellCoveredStretchTests` and
`ModelContractTests`.

**The stars export, measured** (2026-12-07, R8's M83 2025-03-07 session, CPU). With the option off a stars export is
byte for byte what it was (R8's line at `--cells 8 --draws 2`: 52 files, identical). With it on and
`--black-point-sigma 40`, the master's stretch (`StarsStretch`, `WellCoveredStretchProbe.ReportWhetherTheBorderSetsTheStarsStretch`)
equals the stretch of the master and plate CROPPED to the area: black points and balances agree to 0.13 % (the sky
noise's block grid falls differently), so the border no longer has any part in it. On the whole frame at 40 sigma the
unit range's peak lies in the border (93,943 against 85,356 inside), so the sky sits 10 % lower in the unit range and
every balance is 10 % smaller than the area's.

**It composes with the sky-noise black point (#2309), and the scan says which removes what.** Over the 201 masters of
`2026-10-12-full` with a coverage plane (`edge_rules.py`, 408 channels readable under both rules), the share by which the
thin border moves (median - black point), from which each channel's balance is set:

| black point | median | p90 | p99 | max | channels over 5 % |
|---|---|---|---|---|---|
| each channel's minimum (shipped) | 245 % | 567 % | 977 % | 1,877 % | 374 |
| 40 sky sigma under the median | 0.4 % | 3.2 % | 17 % | 30 % | 21 |

The sky-noise black point removes nearly all of it: what is left is the border's pull on the median (0.03 sky sigma
median) and on the sky noise's 20 % quantile. Only the area removes the unit range's: the frame's peak lies in the border
on 99 of 408 channels by more than 1 %, 6 by more than 2 times, up to 9.2 times. With both, the border has no part in the
stretch. The comet frame's green cast (C/2025 R3) comes from a negative pixel in a saturated star's pit 656 px from the
edge, inside the well-covered area, so the area alone leaves it and the sky-noise black point removes it (the clipped-core
investigator's R/G 1.02 to 1.09).

**What it does to the shipped models, forced on** (`WellCoveredStretchProbe`, no training; R9c on the master, the denoiser
on its R9c starless plate, moves in each pixel's own noise):

| master | outside the area | balances, off to on | R9c inside: mean / p99.9 | denoiser inside: mean / p99.9 | denoiser's bound held, off / on |
|---|---|---|---|---|---|
| eta Car 2026-02-20 (coverage plane) | 10 % | 2.5 to 3.7 times smaller | 0.11 / 1.3 | 0.32 / 2.3 | 99 / 153 |
| V1045 Ori 2026-01-18 (coverage plane) | 29 % | 3.8 to 4.6 times smaller | 0.07 / 1.4 | 0.31 / 4.3 | 2,228 / 6,407 |
| Tarantula 2026-10-17 (estimate) | 5 % | 2 to 3 % smaller | 0.01 / 0.15 | 0.00 / 0.00 | 145 / 145 |
| L-Quad Lagoon 2026-07-06, autocropped (estimate) | 5 % | 1 to 4 % smaller | 0.02 / 0.15 | 0.00 / 0.00 | 141 / 141 |

Where a thin border sets the black point (the two eval-bake masters), the option stretches the frame three to four times
harder, which the shipped weights never saw: the denoiser moves the sky a third of a sigma and its bound holds 1.5 to 3
times as many pixels. So the option is a training switch, as the contract makes it: forced on the shipped models it is
another domain. An autocropped frame barely moves.

### 2026-12-30: does it dim faint stars?

Every trial of a network that stacks (December 2026) left the faintest stars with about two thirds of their light. That read like a fault which the
denoiser we ship might share: it had only ever been scored on peaks of eight times the noise and more. A low number is no fault by itself, though. Where a
star stands little over the noise, whoever shows what is likely shows less than the star has, for some of such places hold none. So the question is whether
the shipped model dims faint stars **more than it has to**.

**How it is read** (`training/denoise/faint_light.py`; no training, no truth needed). A night is stacked twice from different photos, every second one each,
so the two stacks A and B have no noise in common. A goes through the program as a user's stack does (`tianwen image sharpen A --ai-backend tianwen
--no-gradient --no-deconv --no-recombine`: the stars are taken out, the rest is denoised, the stars go back). B is never denoised and is the judge:

- **kept**: the light in A of the stars that B shows, after the denoiser over before it, by how far a star stands over B's noise;
- **the best guess**: what B has on average where A shows so much light, taken for every star's own light in A. Whoever knows no more of a star than how
  bright A shows its place cannot keep more and be right on average;
- **real**: of the light that a picture shows as stars, how much B has there.

| night | read | 3 to 4 | 4 to 6 | 6 to 9 | 9 to 14 | 14 to 25 | 25 to 60 |
|---|---|---|---|---|---|---|---|
| Christmas Tree Cluster 2025-12-27, narrowband, demosaiced (56 and 54 photos) | best guess | 0.886 | 0.958 | 0.986 | 0.998 | 1.002 | 0.999 |
| | **kept** | **0.906** | **0.958** | **0.986** | **0.999** | **1.002** | **1.003** |
| | real, stack / denoised | 0.87 / 0.97 | 0.93 / 0.98 | 0.96 / 0.98 | 0.98 / 0.99 | 0.99 / 0.99 | 0.99 / 0.99 |
| Running Chicken Nebula 2026-01-18, narrowband, drizzled (44 and 43) | best guess | 0.982 | 0.991 | 0.996 | 0.998 | 1.000 | 1.000 |
| | **kept** | **0.973** | **0.988** | **0.996** | **0.999** | **0.999** | **0.999** |
| | real, stack / denoised | 0.97 / 1.00 | 0.98 / 1.00 | 0.99 / 0.99 | 0.99 / 1.00 | 1.00 / 1.00 | 1.00 / 1.00 |
| Small Magellanic Cloud 2023-07-29, broadband, drizzled (41 and 41) | best guess | 0.964 | 0.984 | 0.994 | 0.999 | 1.001 | 1.002 |
| | **kept** | **0.945** | **0.963** | **0.982** | **0.993** | **0.998** | **1.000** |
| | real, stack / denoised | 0.94 / 1.01 | 0.97 / 1.02 | 0.99 / 1.01 | 0.99 / 1.00 | 1.00 / 1.00 | 1.00 / 1.00 |

The errors are 0.003 and less (a block of the sky left out at a time), 0.005 for "real" in the faintest class. The best guess of the faintest class is good
to about 0.03, by made-up skies whose stars are known. From pixel to pixel 0.08, 0.09 and 0.15 of the grain is left. A plain blur of 1 px leaves more
(0.19 to 0.21) and keeps 0.62 to 0.76 of every star; one that leaves as little keeps less still.

**Read: hardly.** On the two narrowband nights the program keeps what can be kept, to a hundredth. On the crowded broadband one it stays 0.01 to 0.02 under
it up to nine times the noise, and above that it keeps nearly all. Nothing comes near the third that the stacking networks lost. What it still shows as faint
stars is truer than in the stack: there up to 13 % of the faintest class's light was noise. The table is for the three colours together. By single
colours the worst are, below six times the noise, the blue of the Christmas Tree Cluster (0.860 at 3 to 4, 0.930 at 4 to 6), and above it the red of the
Magellanic Cloud (0.970 at 6 to 9, 0.980 at 9 to 14, 0.988 at 14 to 25).

**Why:** the star remover takes even these stars out before the denoiser runs, and they go back as they were. The plate that the denoiser is given holds
3 to 10 % of the light of the faintest class and 1 to 6 % of the next. Of that it leaves next to nothing on the first two nights and four tenths on the third,
and what it takes there is the whole loss. Close-ups of the faintest stars show the same: in the picture of what changed there is noise, and no mark where a
star is.

**What follows:** nothing worth a training is to be won by making the denoiser keep more faint light, as long as the program takes the stars out first. Not
read here: a picture denoised with its stars in, the faint light of nebulae, and a stack of a handful of photos.

**A trap for the next one who measures:** the enhance multiplies a broadband stack's white balance into its planes before it denoises, so held against the
stack itself every star of the third night had lost a third of its light, bright ones too. The picture to hold a denoiser against is the one it was given
(the program's own plates put back together).
