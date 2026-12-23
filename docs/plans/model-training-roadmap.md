# Model-training roadmap: the five trainings, in order

**Written 2026-09-02.** TianWen trains, or plans to train, five models. Four are imaging enhancers
trained offline in PyTorch and shipped as ONNX (denoiser, deconvolver, star remover, gradient
remover); one is the neural guider, trained in process in C#. Each has its own plan with hypotheses,
arms and kill criteria; this document holds what they share, the order they should run in, and the
facts that gate all of them. It supersedes nothing: [ai-denoise-deconv.md](ai-denoise-deconv.md)
stays the programme's history and measurement record, [osc-narrowband-denoiser.md](osc-narrowband-denoiser.md)
the run log of the first campaign.

| Training | Plan | State (each row carries its own dates; re-checked against the code 2026-11-11) | Next concrete step |
|---|---|---|---|
| OSC denoiser (P1) | [denoiser-training.md](denoiser-training.md) | **D6 SHIPPED 2026-10-01: `convmapb_s2`, plane-conditioned, replacing `e2_wide_s2` (E16b)**; v19d shipped opt-in; pool 100 percent narrowband; master-depth gap open; **E0.5 + E0 done 2026-09-02** (runner domain fixed, trainer in the repo, v19d reproduced bit for bit); **E1 done 2026-09-03**: `tianwen dataset degrade` exports injected pairs, and the warped arm is calibrated to the deployment regime by measurement (band1/band0 0.460 against a real half-master's 0.463; white reads 0.216); **E2 done 2026-09-03, re-read 2026-09-04/05**: supervised injection wins on STRUCTURE, shape wins nothing, gate-selection buys stars, judged on a Gaia split that caps per session (BP 16 was the pool's depth, not the field's); **E8 exporter shipped and arm X KILLED 2026-09-05**: cross-night pairs (`tianwen dataset pair`, seven real pairs) trained to near-identity because one sky's master-depth halves cover a third of the CONDITIONING plane's deployed range, so H8 was parked; **UNPARKED and REFUTED 2026-09-06** by arm X2, which moves ONLY the target on identical inputs and cells: every control seed removes noise (0.94 / 0.92 / 0.88x) and every independent-target seed adds it (1.07 / 1.04 / 1.07x), so a shared-noise target is what makes the supervised regime work, and what a cross-night target adds is a night's own smooth field (5.5 to 18.6 percent of its deviation, measured first) whose conditional mean is not zero; the reversed-pair arm excludes the depth confound by getting WORSE when the target night is made as quiet as the input's. **E9 (WIDE) done and WON 2026-09-06**: the plane was measured over all 76 colour sessions (15 of them deploy under the 0.23 floor E2's eight bottom out at, and a session's injected floor is half its OWN master, so the POOL is the lever), and adding nine low-plane sessions removes 13.7 to 17.0 percent of the noise on eval4's low-plane fields against a NINE-seed warped range of 2.8 to 11.3, with the faint-structure columns inside warped's spread; **D5 SHIPPED 2026-09-06**: `e2_wide_s2` replaced v19d as `tianwen_denoise_osc_e2wide_s2.onnx` (the name carries the checkpoint, so a retrain never lands under a name someone else measured), verified against the COMMITTED file rather than a staging copy (seam probe reproduced exactly, parity fixture regenerated at 3.87e-7 through the C# path), and the `.gitattributes` LFS exemption was reverted the same day now the budget is back, which is three edits and not one because the publish matrix takes an artifact rather than pulling LFS. The gate question that came out of E9 is also **ANSWERED, and not as asked**: reading all three arms' trajectories off disk says the axis is the criteria's SHAPE rather than the plane (all 120 WIDE probes meet the structure criteria and 20 meet the noise one; the arm it was compared against violates structure on most probes and reaches a lower noise where it does not), so "N of 3 seeds failed the gate" is not a fact about an arm and 0.82 must not be re-tuned on one field. The real defect was the no-pass fallback discarding a strictly better checkpoint, now fixed | P2: E0 (`dataset build --force-psf`), then E1 |
| Non-stellar deconvolver (P2) | [deconvolver-training.md](deconvolver-training.md) | **TRAINED, and in the runtime as an option since 2026-10-09 (E7, #844): `tianwen_deconv_operator_e34d_s0.onnx` with its contract, served only for `--ai-backend tianwen` with a stated kernel (`--deconv-kernel`); E3.4d met the goal's star clauses on the real pair, two seeds (2026-09-14), and the nebula clause is open.** What follows is the record up to 2026-09-06, which began "not started as training": PSF family measured per (train, filter, channel); no ladder captured; **E2's exporter shipped 2026-09-03** (`--mode blur`, shared with the denoiser) with byte-parity against the bake's own tiles; **E0 DONE 2026-09-06 and it needed no re-measure**: the denoiser's `2026-09-full` bake is already current-detector (probe reads 1.000 count ratio and 0.000 px where `2025-2026-organized` reproduces its documented 1.038 / +0.033 px staleness), so calibration moves to the 79-session bake. Its fit says the plan's "beta correlates with FWHM, sample jointly" was an all-channels POOLED statistic: within channel it is +0.508 / -0.238 / -0.104, so the joint draw holds on blue and red and not on green, and 11 of 163 fits rail at `PsfProfileFit`'s beta<=25 grid edge, 9 of them cases where a Gaussian fits better and all 9 on ch0, which must be EXCLUDED rather than clipped. **E1's H5 half DONE the same day and it refutes both the diagnosis and the fix**: over all 79 masters through the DEPLOYED estimator the shipped `[1, 8]` encoding spreads psf01 by 0.293 with only 6 clamped (the "no lever" claim was true of the 51-session bake, whose masters are all near 2 px; the full bake runs 0.88 to 3.03 px radius), and lowering the floor to `[0.5, 8]` REDUCES the spread to 0.247 because psf01 is a ratio of logs. The SPAN sets the resolution and the window POSITION decides what clamps (corrected hours later by the unit test that pins the arithmetic, a first write-up having said "the ceiling is the lever"): `[0.5, 4.0]` and `[1, 8]` are both 8:1 and resolve identically, so its 0.330 against 0.293 is entirely unclamping, and buying resolution means narrowing the span at the price of clamping. `[0.5, 4.0]` is the pick on position, and is wired as `HfdPsfEstimator.TianWen{Min,Max}RadiusPx` with the SHIPPED default left on SAS's range, since the range belongs to the model and the deployed graph is SAS AI4. **E1's H1 half DONE too**: `RichardsonLucy` (new, in `TianWen.Lib/Imaging/Deconvolution/`, validated against known answers before being used to judge anything) driven by `DeconvolutionOracleCeilingProbe` over 180 rows gives the ceiling, at the 60 iterations the sweep picked, as full recovery to 1.3x blur, within 10 percent to 2.0x and about 1.6x the truth width beyond that; nothing recovers below the truth. H1's prediction HOLDS, a first pass at 30 iterations having refuted it only because it was under-converged, which is why the iteration count is now swept (residual still improving at 120; ringing nearly blind to the axis; what iterations really spend is STARS, and only under noise). **E2's per-channel arm SHIPPED 2026-09-06** behind `--per-channel-kernels`, off by default so the shared draw stays H3's control: measured over the 23 sessions with all three channels unrailed, blue runs 1.32x green and red 1.00x, and a shared kernel drives that ratio 1.372 to 1.072 by a 4 px blur where the per-channel draw holds 1.329 | The nebula clause, and a blur found in the frame itself (#741): until something finds the kernel or declines a frame with none, it cannot be a default |
| Gradient remover (P5) | [gradient-remover-training.md](gradient-remover-training.md) | Not started as training (still so on 2026-11-11); **G1b and G2's master export done 2026-10-02 on the re-baked store (`tianwen dataset gradient-export`), the owner's first golden-set verdicts in (#1164)**; **G0 done 2026-09-02** (`ClassicalBackgroundExtractor`, the `AddTianWenAi()` fallback when GraXpert is absent); **G1 done 2026-09-03**: `tianwen dataset gradient-report` over both bakes, 118 masters. H1 answered: p-p p50 2.32 sigma / p95 13.66, amplitude driven by FIELD OF VIEW, a dome is the plurality shape (so the injection needs the quadratic), direction tracks the horizon (58 to 61 percent within 45 degrees), **the Moon is refuted** (7 percent, both bakes). Both of G0's reasoned thresholds now measured | G3, the airmass control (#700), then G4, the first training |
| Star remover (P4) | [star-remover-training.md](star-remover-training.md) | R0 built 2026-10-03 (the classical plate builder; holes below their null on all ten held-out masters), R1's injector the same day; first in priority since 2026-10-02. **Since then (state 2026-11-11): rounds 1 to 3, the arms from R2a to R3s, and NO model ships.** R2p was chosen on 2026-10-20 (#1702, still open) and held before shipping by the dig it leaves under bright stars on a smooth background; every arm since is read on whole held-out masters and on real bright stars, each against a pre-registration, and none has been adopted as a model (the master's stretch, #1776, became the export's default). `image remove-stars --model` runs weights a caller names; RC-Astro stays the registered remover | R3s's read against its pre-registration (#2088) |
| Neural guider | [neural-guider-training.md](neural-guider-training.md) | Shipped, opt-in. Corrected 2026-11-11 (#2106): only the offline pre-training imitates P; the online learner trains on the hindsight target and the worm-phase inputs exist, fed by the SkyWatcher driver alone | N1 and N2: the online learner measured against P; N2b: a worm period fitted from the guiding for mounts that report no phase |

## 1. The order, and why

1. **Denoiser E0.5 first, because it is a shipped defect and costs hours** (done 2026-09-02). The
   training tiles are MTF-stretched to median 0.25; the runner fed linear pixels near 0.005. Every
   real-frame verdict in the programme was measured through that skew. Fixing it moved the
   real-frame result onto the best rescale arm and removed a 30 percent flat star suppression no
   metric had seen; every later arm is judged through the fixed runner, in linear units.
2. **Background-extraction Phases 1 and 2 (G0) next** (done 2026-09-02), because it is three things at once: the
   classical `IGradientCorrector` fallback the product needs anyway, the baseline P5 must beat, and
   the flatten step P4 and P5 both consume. It is pure math in `TianWen.Lib`, fully synthetic-testable,
   and its design is complete after the reference review.
3. **The shared degradation exporter (denoiser E1 = deconvolver E2 = star remover R1)** over the
   retained LINEAR masters, with three modes: noise injection, PSF blur plus noise, star injection.
   One exporter, because all three need the same thing the P0 tiles cannot give (a linear frame to
   degrade before the exporter's own stretch) and the same parity pin against `Image.MtfStretch`.
   **Done 2026-09-03 for the first two modes (section 2).**
4. **Denoiser E1 to E5** (synthetic injection, shape, broadband) and **deconvolver E0 to E4** in
   parallel; both are 11-minute local runs on the 0.81 M U-Net and share the eval tooling.
5. **Neural guider N1 to N5** whenever the imaging GPU is busy: it needs no GPU at all.
6. **Gradient remover G1 onward** once G0 exists; **star remover** once P2.0 has re-measured the PSF
   store.
7. **Rented GPU only for a capacity question the local smoke has already made worth asking**
   (denoiser H5), never for an ablation sweep.

## 2. Shared infrastructure (what exists now, and what does not)

Tracked by #824, #870.

**The warp kernel is shared too: every bake resamples its subs with clamped Lanczos-3**
(`WarpInterpolation.Lanczos3Clamped`, the default of `tianwen stack` and of `tianwen dataset build` since
2026-09-12; chosen in [deconvolver-training.md](deconvolver-training.md), R1, and its clamping rule is credited in
`NOTICE`, #2441). Whether a different anti-ringing rule gives better frames is #2444, an investigation and not a
decision: a kernel that changes is a new store for every training here. That rule's licence forbids the use of its
code for "training machine learning systems"; the owner reads that (2026-11-22, #2441) as aimed at training models on
PCL's source, not at resampling frames with a rule taken from it, so the bakes are unchanged.

**The trainer IS in the repo since 2026-09-02 (`training/denoise/`, E0 passed; see `training/README.md`
for what came across and what stayed on D:). The rest of this section is the state it was written
against, kept because the layout below is still the target: only `denoise/` exists, and `common/` is
deliberately deferred until a second trainer needs it. (2026-11-11: `azure/`, `planetary/` and `star-removal/`
have joined `denoise/`, under their own names and not the layout's; there is still no `common/`.)** Before that day the trainer was not in the
repo: every Python file that trained, gated, scored, exported or fixtured a model lived under
`D:\Astro-Dataset\n2n-smoke\` (newest generation `v24/scripts/`, deployment set
`ship/`), snapshotted per run and referenced from the plan docs by absolute path. Losing that disk
loses the ability to retrain or re-export. There is no `requirements.txt`, `pyproject.toml` or
environment file anywhere; the versions are recoverable only from `ship/n2n_v19d_s2_final_export.json`
(`opset 17`) and the ONNX producer string (`pytorch 2.13.0`). Three hardcoded paths still point at
the dead `C:\tianwen-scratch` (`--cache` default, `EVAL` in five scripts, `CACHES` in one).

Bring it in as `training/` at the repo root, the layout the programme doc planned:

```
training/
  requirements.txt          torch==2.13.0+cu126 (cu126 index, NOT cu130), onnx, onnxruntime, numpy, scipy, matplotlib
  common/                   n2n_gate.py, n2n_metrics.py, n2n_bars.py, n2n_rotate.py, n2n_structfrontier.py, n2n_frontier.py
  denoise/                  n2n_smoke.py (renamed train_denoise.py once stable), export, dial, fixture
  deconv/                   the degradation exporter driver + train_deconv.py
  gradient/                 whole-frame exporter driver + train_gradient.py
  starless/                 plate builder driver + train_starless.py
  EXPERIMENTS.md            one line per run: arm, seeds, cache, commit, verdict (negatives included)
```

Rules for the port: no behaviour change (acceptance is a bit-identical reproduction of
`n2n_v19d_s2_final.pt` from `C:\temp\tianwen-scratch\n2n-d8`, met 2026-09-02 and judged tensor for
tensor by `n2n_ckpt_equal.py`, never by file hash, since `torch.save` writes the output name into
the archive and the metadata dict grows with the trainer's options); every machine path becomes a
required argument; a run still snapshots its scripts and pre-registers its predictions in its run script header;
`.py` files under `training/` are not built or tested by `dotnet`, and `dotnet.yml` ignores them.

**Torch environment (verified 2026-09-02):** `torch 2.13.0+cu126`, CUDA available, arch list
`sm_50 sm_60 sm_61 sm_70 sm_75 sm_80 sm_86 sm_90`, device `NVIDIA GeForce GTX 1070`; numpy 2.5.2,
scipy 1.18.0; the Python `onnxruntime` is 1.28.0 CPU-only (Azure + CPU providers), which is fine for
parity checks and unrelated to the .NET DirectML path. Re-run the one-liner before any campaign; a
`pip install torch` without the cu126 index installs cu130, which cannot target Pascal.

**Provenance contract.** Each exported model ships a `<model>.contract.json` (dataset manifest
SHA-256, git commit, ONNX SHA-256, tensor conventions incl. domain and stretch constants, psf01
encoding where relevant, timestamp) asserted at load by the C# enhancer: mismatch means refuse, log,
fall back to the next backend.

**The loader exists since #824 (`ModelContract`, `src/TianWen.AI.Imaging/Onnx/`), and `N2nDenoiser` is the
first model on it.** The sidecar `<model stem>.contract.json` sits beside the resolved `.onnx` (never in
another search directory) and is checked when the session is built, against three things: the WEIGHTS (the
file's SHA-256), the GRAPH (every input by name and role with its channel count and tile, and the output) and
the RUNNER (`ModelFeed`, which the runner states from its own constants: the domain it feeds, the stretch
median it stretches to, the units of a conditioning plane). **An absent sidecar is a refusal, never an
unchecked pass**, and so is a field the runner relies on that the contract does not state, an unknown or
misspelt property, and a contract version this build does not read; the refusal names the model and every
mismatch at once (`ModelContractException`). The first fields are the ones the C# side can check on its own:
the dataset manifest SHA-256 and the training git commit are NOT in it yet, since nothing in the repo records
them for a shipped checkpoint (the export JSON names the checkpoint and the cache folder only), and they
belong to the exporter. **`n2n_export.py` writes the sidecar with every `mapped` export** (`write_contract`,
the SHA and the stretch constants from the trainer's own code), and on the shipped `.onnx` it reproduces the
committed file byte for byte, so a re-export cannot forget one; the provenance fields join it once the exporter
records them. A retrain gets a new file name AND a new contract. **A model with no contract does not SERVE**
(`N2nDenoiser.CanServe` probes the sidecar beside the resolved weights, a file test, never a hash), so the
canonical program leaves its step out rather than failing the whole enhance, which is the roadmap's "fall back"
for the in-house tier; a contract that is present and WRONG still refuses at first use, loudly, since that is a
broken install rather than a capability the host lacks. The deconvolver (E7) and the star remover state their
own `ModelFeed` and reuse the rest.

**One shared degradation exporter: SHIPPED 2026-09-03** as `DatasetDegradationExporter`
(`tianwen dataset degrade`), in C# beside `DatasetTileExporter` and reusing its `ToUnitRange`,
`ApplyInputStretch` and tile writer. Two of the three modes are in (noise injection for the denoiser's
E1, blur-then-noise for the deconvolver's E2); star injection followed on 2026-10-03
(`--mode stars`, #870). Four decisions it settled, each of which is a way the naive version is wrong:

- **Both sides of a pair take the TARGET's unit divisor and MTF parameters** (`Image.MtfStretchWith`).
  Each side taking its own would encode the stretch difference as signal, and injected noise moves a
  frame's maximum, so the unit divisor alone would rescale the input side. It also makes the transform
  pointwise, which is what lets a draw be applied to one CELL instead of the whole canvas per draw.
- **Cells and the level anchor come from the P0 manifest**, so a degraded tile covers exactly the
  pixels its P0 counterpart does and the injected level is anchored on a REAL sub's measured noise.
- **The manifest is P0-shaped**, so the trainer's `--prepare` reads a degraded cache with no Python
  change: `Frame` = `master` for the clean target lands in slot 0 and `deg000..` in the sub slots.
  Verified by running the trainer's own `load_cells` over an exported cache rather than by reading its
  source (36 cells, master resolved, four draws in the sub slots). Degradation parameters live in their
  own `degradations.jsonl` rather than as extra columns, so one fact keeps one authority.
- **The parity gate is against the bake itself**: the clean tile derived from the retained master is
  byte-identical to the P0 tile of the same cell (0.0 measured on every session). A self-parity check
  compares a path against itself and cannot see a drift between the two paths; this one can.

### The training board (#2853)

**First version built (2026-12-19), #2853.** Watching a run, looking at its tiles and comparing arms took reading logs by
hand or a Python contact sheet: a run's progress exists only as the trainer's stdout lines, the tiles are fp16 files no
C# code rendered, and the arms' results are files in score folders. The owner asked for a UI (2026-12-19), in .NET as a
small web server. It was built on the training machine, DE1, where the data is, and run against the real roots there.

**What it is:** `tools/training-board`, an ASP.NET Core app with one page on the machine that holds the data. It reads
the roots and writes the reviewers' verdicts on an export's truths (into the data tree) and nothing under the roots. Its
first version has three views:

- **Runs:** every trainer log under the `experiments` and `rounds` roots, found by its step lines and not by its name;
  per run its state (live or ended), step of total, loss, best held-out, tiles/s and time left, and loss and held-out
  against step, updating while it trains. A run's page also shows its scores: the Arms entries of its model's name (the
  log `<arm>.train.log` or `<arm>.log`, the one rule the goal filter joins them by), each with its `row.txt` readings and
  a link to its page, asked for again while the page is open since a scoring step writes them after the training ends
  (#2865).
- **Tiles:** every prepared cache (`meta.json` with `tiles.f16`) and every tile export (`tiles-manifest.jsonl`): a grid
  of cells, and one cell's master, subs or draws, half-masters, teacher and masks side by side, zoom linked between
  them, an A/B flip and a difference view with a gain.
- **Arms:** every arm's `row.txt` and `score.json` as one sortable table, with its reports and its eval sets.

**Rules it keeps:**

- **The roots are `machine-paths.json`'s**, read by the rules of `training/denoise/machine_paths.py` (the environment
  variable first, then the file, never a guessed default), through a C# reader in TianWen.Lib beside the Python, shell
  and PowerShell ones.
- **It never walks a root whole.** A plain `find` over DE1's `rounds` root did not finish in three minutes; the index
  goes a few levels deep through `FileEnumeration`, never enters a `tiles` folder, re-reads only what changed (size
  and time) and refreshes in the background.
- **The parsing lives in TianWen.Lib with tests**: the trainer's step and held-out lines (`n2n_smoke.py`'s print
  statements are the format), the cache through `TeacherCache`, the export manifest by the fields the exporter writes
  (a test reads what `DatasetTileExporter` wrote). The host only serves.
- **It writes nothing** under any root, and it binds loopback unless started with `--lan` (refused under local-only
  mode); with `--lan` it should run from a fixed published folder so Windows Firewall asks once.

**What was built:**

- In TianWen.Lib, `Imaging/Dataset/Training/`: `MachinePaths` (the settings file and its variables, by
  `machine_paths.py`'s rules), `TrainerLog` (step and held-out lines read as the file grows, the runs one log holds,
  live or ended), `TileExportIndex` (an export's manifest by cell, compact enough for the 568 MB manifest of
  `2026-09-29-full`: 592,505 rows in 60,675 cells read in 7.5 s) and `ArmScores` (`row.txt` split into labels and
  numbers, `score.json` flattened). Beside `TeacherCache`, which now also reads `sigma.f16` and `keep.u8` and opens every
  file with every share so it never blocks a trainer: `PackedKeepMasks` (masks packed apart, matched by the cache's
  keys) and `TeacherOutputs` (`teacher.f16`, matched by the SHA-256 of the cache's `meta.json`). `FileEnumeration`
  gained `EnumerateEntries`, one folder's files and folders. Tests for each read real lines and real exporter output.
- `tools/training-board`: the host (an index walked three levels deep and again every minute, the JSON routes, tiles
  as raw float32, 64 px thumbnails as PNG) and one page with no framework (`wwwroot/index.html`, `app.js`, `app.css`),
  light and dark. Like every `tools` project it is not in `TianWen.slnx`.
- Started with `dotnet build tools/training-board -c Release`, then
  `tools/training-board/bin/Release/net10.0/training-board.exe` (`--port`, default 5180; `--lan`), and read at
  `http://127.0.0.1:5180/`. On DE1 it found 360 trainer logs holding 324 runs of their own, 361 tile sources and 399
  arms; the first walk after a restart takes about three minutes on a cold disk (12,226 folders), the next ones
  about three seconds.

**What the real files showed, against the first design:**

- **Logs are CRLF** with no bare CR in any step log looked at, and a log often holds several runs: a chain's log copies
  each run's lines behind a prefix, and a summary log keeps only each run's last step line. The board shows each run
  in a log on its own, and shows a run once: a step line is known by its text from `step` to `min`, and a run whose
  every line is held by a fuller run (more lines, or as many written by the trainer itself) is a copy, named on that
  run's page (`TrainerLog.FindCopies`). A summary line whose run's own log is gone stays a run. An Azure run moved to
  a new node resumes from its checkpoint (`resumed from ... after step N`); that is the same run, and what it logged
  past step N is replaced. Group rates sit in brackets after the trunk's rate on a held-out line, and the held-out and
  best values can be `inf` or `nan`.
- **The arms' rows are not in the `score-<arm>` folders.** `score_whole.py` writes `row.txt` and `score.json` into its
  tag folders (`w-<arm>` under `f2-whole-master`, `e2/whole`, `r25-whole` and others); the `score-<arm>` folders hold
  reports (text and PNG sheets). The board recognises both by what they hold and joins them by the arm's name.
- **Keep masks mostly live apart from the cache**, packed beside it (`teach-nostars.keep.u8` and its sidecar) and
  matched by the cache's keys; a teacher's `teacher.f16` lives in a folder of its own. No teacher folder was found on
  DE1, so the teacher view is tested only on a synthetic cache.
- **A cold walk of the `rounds` root takes minutes** (its drive is a spindle), so the index publishes what it has every two
  seconds while the first walk runs, and skips a folder holding a `.git` entry (a worktree under a root).
- **No file states a goal, so the board reads it from what each item's files hold** (`TrainingGoals`; a filter on Runs,
  Tiles and Arms: star removal, denoise, deconvolution, unknown; each item's reason is its goal's hover text). A cache's
  `meta.json` has no mode field. It settles 26 of DE1's 46 caches: `catalogue_version` (22, all star removers),
  `psf01_labels` or `kernel_labels` above zero (a blur export's; none on DE1), or `injected` false (4, real subs, the
  noise-to-noise denoiser's). The other 20 (15 star removers, 5 denoisers) are decided by draw minus truth on eight cells,
  two draws each: the share of pixels more than 5 robust sigma above its median, and below. With a zero MAD (a noise-free star cache, or a draw clipped at black) the mean absolute
  deviation, which includes the stars themselves, is the scale, so the reach grows with star coverage: the faint wings
  drop out of the above share while the cores stay in it. Stars put at least 0.5 %
  above and four times the share below (DE1's star caches: 1.7 % to 33 % above, 12 to 280,000 times below); noise alone
  leaves under 0.1 % either way
  (the five injected denoiser caches: at most 0.0009 % above, 0.017 % below); anything else, a blur among it, is not
  called. An export says it in `degradations.jsonl`'s `Mode` (246 `Stars`, 23 `Noise`, 4 `Blur`; a bake has no such
  file and stays unknown), and an eval set takes its inputs' export's. A run takes the goal of the cache it names: the
  trainer's `rows of <cache>` line, a printed command line's `--cache`, `cached N cells -> <cache>`, or a launcher's
  `.command.json` beside the log; then the export its noise planes came from, then its own statement that its draws carry
  stars (`catalogue ON`, `objective: drawn stars' pixels`), then its extra cache. That settles 170 of DE1's 327 runs; most
  of the rest are Azure runs whose cache was a node path. An arm is a star remover's when its `score.json` is
  score_whole.py's scorecard, else its eval sets' goal, else the run of its name's: 344 of 399 arms.
- **Still open, tracked in #2860 (Training board: the open ends left after #2853):** the wider context tiles (`.ctx.f16`) are not shown,
  a live run has not been watched end to end (none trained while it was built), `--lan` has not been run and there is no fixed
  publish folder, and the teacher view is tested only on a synthetic cache.

#### Reviewing the truths (#2870)

**Every truth is open until a reviewer has looked at it on the board** (the owner, 2026-12-20, after finding
star residue, black pits, painted texture and drawn galaxies in R26's truths; his first wording, that a truth is unclean
until marked clean and only the clean ones train, was superseded on 2026-12-21: every tile trains, and the review is for
finding faults to fix). An export's page has **Review the truths**:
one cell at a time, its truth as stored, the same truth with its contrast raised (its 1st to 99.7th percentile over every
channel, gamma 0.8), its first draw and, where the export was made with `--photo-tiles`, the photo: the stacked master
itself at the cell, stars and all, through the same stretch (`x<X>_y<Y>_master.photo.f16`, a sidecar of the truth the
trainer never reads), so the drawn stars are judged against the real ones (the owner, 2026-12-21: "we really need to put
this next to our stacked and stretched input plates"). All are at one size so the verdict's buttons stay put from cell to cell. **C** marks
it as looking clean, **U** to fix with the faults chosen (keys 1 to 6: star residue, black speckles, odd colour, drawn galaxy,
painted texture, other) and a note; either moves to the next cell. It shows the cells to review, the to fix, the clean
or all of them.

- **A verdict is kept against the truth's bytes** (`TileReviews.Digest`, the first 16 hex of the SHA-256 of the tile
  file): a re-export that changes a truth makes its cell unclean again ("changed since it was marked") until it is looked
  at. The verdicts are one JSON document per export under the TianWen data tree (`TrainingBoard/reviews/`, written
  through `SharedFile.UpdateJsonAsync`), never beside the export: the board still writes nothing under the roots it
  reads. Only a page of this board on this machine writes one (a loopback address, the page's own origin, a JSON body);
  under `--lan` other machines read.
  **A verdict is on what the reviewer was shown**: the cell's page carries the truth's digest, and the verdict sends it
  back with the cell's session, x and y; the board answers 409 (and the page loads the cell again) when the truth was
  exported again or the cell at that index moved in between. A verdicts file that cannot be read is kept beside the new one
  (`<name>.json.unreadable`) before the next verdict replaces it, and the page says so. A verdict updates the page's list
  in place: on the 60,675-cell bake `2026-09-29-full` the whole list is 0.4 s and 11.6 MB, one cell 8 ms (0.26 s the
  first time, for its truth's digest) and a verdict 30 to 46 ms.
- **The clean list is there for a run that asks for it; every tile trains.** The owner, 2026-12-21: "we always use all
  the tiles for training, the review system is more for us to identify issues". The review finds faults to fix at their
  source; a run does not leave tiles out by their verdicts unless it is an experiment that says so. The page's
  **Download the clean list** (`/api/review/<id>/clean.tsv`)
  is a cell list (`x TAB y TAB session id`, as `DatasetCellList` reads it) of the cells marked clean whose truth is still
  the one marked, and the trainer's `--only-cells <list>` leaves every cell off it out of the pick and the extra cells. An
  empty list trains on nothing, and `prepare` stops with a message naming the train split, or a val split that chose
  sessions, when the list leaves it with no cell, after saying per split how many cells and sessions it left. A prepare
  with `--val-sessions 0` has no val sessions chosen, so a train-only cache of the confirmed cells passes (sessions named
  by `--val-from-list` or `--val-from-meta` are chosen: a named session with no confirmed cell still stops the run).
- **A vision screen orders the review and decides nothing.** `tools/training-board/screen_tiles.py <export>` shows Claude
  (`claude-opus-5-5`) each truth both ways and asks for a 0 to 1 score per fault with where it saw it, through the
  Message Batches API (half the price; a stopped run resumes its batches; `--max-wait` hours ends the wait the way the
  stop file does, and the stop file is removed when the next run starts), and appends `tile-screen.jsonl` beside the
  export, each line against the tile's digest. The board orders the review by it (most suspect first, likely clean
  first, or the export's order) and shows its scores, its words and whether the truth changed since. On the 36 truths of
  rp/look whose faults were known by eye it separated M83's black pits (0.90 against 0.05), flagged every drawn galaxy
  (0.55 to 0.95) and Cen A's green one, and found two faint real blobs nobody had noticed; it flags a burnt-out core's
  white ball as residue. About 2,850 tokens in and 350 out a tile, about $0.018 at the list price and half that batched.
  A TypeSafe probe of the same tiles could not tell them apart (pits 0.62 against 0.57, grey sky called odd-coloured).
  Claude is no star finder: on six draws it found about 85 % of the stars 20 times the grain or more, a quarter of those
  10 to 20 times, none fainter, and its widths ran against the drawn ones. A small catalogued galaxy is its worst false alarm: at 135 mm a
  galaxy of an arcminute or two is a point with a soft halo, and on the M83 truths of #2288's rep4c export 7 of its 12
  residue flags were NGC 5292, IC 4251, NGC 5150 and NGC 5153, each on its catalogued centre. `--galaxies` (the file
  `tianwen dataset galaxy-nuclei --ellipses-out` writes) tells each truth the galaxies whose ellipse (axes and angle) meets it, where and
  how big, and still asks for the galaxy score; a truth screened before is screened again when the galaxies it would be told of differ from the ones on its line; on those 16 truths it took the clean share from 8 to 15, the one left flagged for a point it said was not the
  galaxy, and left the residue scores of truths with no galaxy where they were.

#### Dates, a review queue, real or synthetic, and the photo beside every cell (#2883)

The owner, 2026-12-21, looking at an old cache cell whose truth had M4's core dug into dark pits: "there's no age
ordering/created date/ and i cant see a dedicated review queue", "its hard to tell which tiles are synthetic and which
are not", and "hence I asked you to always show the original input, where possible". The wider review flow is the
design TIA-DSN2 (#2882); these are the four asks it starts from.

- **Made, newest first.** Every source carries the time its dating file was last written (a cache's `meta.json`, an
  export's manifest, an eval's outputs); the Tiles list shows it and sorts by it newest first, or by source or cells.
- **Real or synthetic, in words.** `TrainingTruths.FromDegradeCommandLine` reads the newest line of an export's
  `degrade-commands.jsonl` (the index reads the file's tail when its manifest's stamp moves): `--mode noise` or `blur` (any case, as
  the CLI reads it) train against the photo itself; `--mode stars` against our starless plate of the photo (`--background plate`, the
  default, `repaired`, or `real`, whose draw is the photo's own stars) or a synthetic sky (`synthetic`). A bake (a
  manifest and no degradations) is the photo and its real subs. An export made before it kept its commands is named by its degradation rows'
  `Mode` (noise and blur: the photo; stars: drawn stars, on a sky its rows do not name). A cache records no background; its draws are what its
  goal says (`TrainingTruths.FromCache`: a cache's slots are `deg*` draws in every mode, so star removal reads as drawn
  stars, denoise as drawn noise, deconvolution as drawn blur, real subs when it was not injected). The Tiles list has a Truth column (a REAL or SYNTHETIC badge, as TIA-DSN2 draws them, and which real) and a filter, the cell view names the
  truth under its session, and every frame says what it is made of: "truth: starless plate of the photo [master]",
  "draw 1: drawn stars on the truth (synthetic) [deg000]", "photo (stacked master)". The frame labels are one place in
  the board (`FrameLabels`); the session file-name rule is one place in Lib (`TrainingTruths.SessionStem`), which the
  exporter's `Sanitize` and the master store now call.
- **The photo beside every cell where the board can find it.** A cell whose source wrote no photo (a cache, an export
  made without `--photo-tiles`) is shown the session's stacked master, cut at the cell (`SessionPhotos`). It comes from the
  bake the source was cut from (`SourceEntry.Bake`: the `--bake` of an export's newest degrade command, a cache's `bake` in its
  `meta.json`), because a cell's origin is in that bake's pixels and another bake of the session may be registered
  differently. Where the source names no bake, or that bake holds no such master, it is the newest bake the index found
  whose `session-masters/` holds one, and the label says that it may not line up with the cell. It is stretched by the
  board, over the whole master: each channel's black point at the source's recorded quantile (a cache's
  `stretch_black_point_quantile`, else 1e-5) and its median to 0.25, and its label says so ("the board's own stretch; from
  <bake>"). A cache that records a depth beside its quantile (`stretch_black_point_sigma`, the rule of #2870) gets its truth's
  whole rule instead: the depth bounded by the quantile (`Image.TryBoundedSkyNoiseBlackPoint`), measured over the
  well-covered area where the cache says so (`stretch_well_covered`, `WellCoveredStretch`), the two routines the exporter and
  the runner use. By the quantile alone, on the two such caches of 2026-12-22 (`cache-short-cc` and `cache-teach` of round
  27b, 1,326 cells), the photo had 0.3 to 2.1 times the contrast its truth's own stretch gives it (over 1.5 times on 401
  cells), and 13 cells held more of their pixels at zero than their truth did (by over 0.1 % of the cell; 1.6 % against 0.2 %
  in the worst). The middle cell of `cache-teach` lay 2.3 grey levels of 255 from its truth, and lies 0.35 from it by the
  whole rule; the same rule over the whole frame, without the area, left 1.4, because the thin border's darker pixels set its
  black point. A master is read whole, so one read also cuts the source's nearby cells of the same session; the cuts are kept
  within 96 MB and the master released, and at most two masters are read at once (`SessionPhotos.MastersAtOnce`).
  The photo is the first frame, so a cell opens as photo against truth. The review page's photo panel takes the same
  cut when the export wrote none, and its caption says which stretch it is.
- **A review queue.** The Review tab lists every export whose degrade command names a truth, whose rows name drawn
  stars (an export made before the command file existed), or on which a review or a vision screen has begun, newest first, with its cells and, once begun, its clean, unclean, changed-since and
  not-reviewed counts and how many truths the screen scored; a row opens that export's review. An export nobody has
  started is not opened (a bake's manifest is half a gigabyte), and says "not started".

#### The review that works: a queue of tiles (#2886)

The build of design TIA-DSN2 v1 (#2882). The owner approved its screens; this is what the board does with them.

- **The Review view is a queue of tiles.** One list across every export the review queue above walks, newest export
  first (or oldest, or by place on the plate), each export in its screen's most suspect order, filtered by goal, folder
  and Show (Open, To fix, Looks clean), 40 tiles a page with more read as the reviewer nears the end. An export is opened only
  when a page reaches it; the open count covers the exports nobody has started by counting their manifests' master rows
  in the background, one at a time (`TileExportIndex.CountMasterRows`), and says "+" until every one is counted. The
  tile in hand is shown three ways, each one tile pixel to one screen pixel: the photo, draw 1 and the truth as one
  half-and-half with a line the reviewer drags (or moves with the arrow keys), and the cell's place on its plate: the
  session's whole master, 480 pixels on its longer side, stretched as the photo is and made by the same read
  (`SessionPhotos.PlateAsync`), with the cell's square and a link to all the source's tiles.
- **What a verdict means (the owner, 2026-12-21).** "Looks clean" is that the reviewer saw no fault at the board's
  stretch, not that none is there ("clean most likely means i couldn't see it not that its not there"), so a measured
  fault (faint stars left, dug cores) still counts against a tile that looks clean. "To fix" is work, not a filter:
  "mark things unclean means we try to fix the unclean bits not to not use it". The fault is fixed at its source (the
  stack, the plate builder or the exporter) and the tile re-made and judged again; the board never words it as rejected.
  And no verdict decides what trains: "we always use all the tiles for training, the review system is more for us to
  identify issues", so the board never says a tile is out of training.
- **One key per verdict, through the store that was there.** C looks clean; S, R and X to fix, for speckles, residue
  and other; Space skips; each moves on to the next tile still to judge, and J, K or the arrows move without marking. A
  verdict is the export's `TileReviews` record with the digest of the truth it was given on, as on the per-export page.
  The design's "Halo or ring" (H) is the store's residue, which already covers a ring or a halo, so H gives the same
  verdict as R and the fault's words say "Star residue or ring". A marked row keeps its place and says what it was
  marked, so nothing moves under the pointer.
- **A verdict is on a truth that was seen.** It is refused, with the reason, until the tile's truth is drawn, and one
  press is one verdict (a held key's repeats are ignored); both review pages ask the one rule, `whyNotJudged` in `app.js`. A
  tile with no first draw, or one that cannot be read, shows its truth whole and can be judged.
- **"Nothing left to judge" is said only at the true end.** The end of the list waits for a page being read, and says when one
  could not be. While the queue's first page is being read, Space says it is still reading; after a failed read it asks
  again. A page goes on by `TileQueuePlace` (the export, when it was made, the position in its order), so an
  export that leaves the list between two pages does not send the reviewer back to the top.
- **A tile in the queue has an address** (the owner, 2026-12-21: "we need deep linking"). The page's address follows the
  tile shown (`#/review?tile=<export>/<cell>`, with `show=` when the Show is not open), so it can be copied, bookmarked or
  reloaded. A first page asked for with `at=<export>:<cell>` puts that tile first whatever its state and goes on after it
  in its export's order; at the end of the list it goes on from the top, for the tiles before that one (a reload is a link
  to the tile in hand, so the tiles skipped before it come round again). Changing the Show or a filter starts at the top
  again, and "From the top" leads there. A link to a tile the board no longer has is said and ignored.
- **Every picture says what it is, from one source.** The badges are `TruthFinding.SkyBadge` and `DrawBadge`: the photo
  is real, our starless plate of the photo is "real sky" (the design's first draft called every truth synthetic; a
  plate is the photo with its stars taken out), a sky the exporter made is synthetic, and so are the draws.
- **The tiles to fix, by fault** (the design's home screen, from the queue's To fix chip): per goal how many were
  marked and for which faults, then each tile with its photo, its draw 1 | truth thumbnail, its faults and when, and
  Reopen, which takes a mistaken verdict back (`TileReviews.ReopenAsync`) so the tile is open again.
- **The Tiles list's review bar and input plates.** Each export with verdicts shows a bar of look-clean and to-fix over
  its cells and "N open, N look clean, N to fix"; one without says how many are open. Each source says how many plates it was
  cut from and their objects (an export's session folders, a cache's `train_sessions` and `val_sessions`), read in the
  background because listing 353 exports' folders took 16 s on DE1's D: (80 s while the board walked it). A banner
  over the list counts the open tiles and leads to the queue. The per-export review stays under the queue's "By
  export", with each export's clean list.

## 3. Compute, measured

- **GTX 1070, 8 GB, Pascal `sm_61`.** fp32 4.91 TFLOPS; fp16 SLOWER (4.35), so AMP is gated OFF on
  this device and ON on a rented card. The 0.81 M U-Net at 256 px runs ~48 tiles/s at batch 8: 4,000
  steps is 11 minutes, three seeds 35 minutes. A 4.33 M base-48 net runs ~40 tiles/s. A NAFNet-32
  (29 M) at 256 px does not fit a useful batch in 8 GB and is a rented-GPU job (RunPod 4090 at
  $0.35 to 0.69 per hour, or the internal T4 pool; state batch and accumulation, since results are not
  comparable across cards otherwise).
- **RAM bounds the cache, not disk:** a prepared cache is resident (4.33 MiB per cell); 2,940 cells
  is 11.8 GiB of 31.8. Trade cells per session for session count.
- **Disk (as measured 2026-09-02; the drives have filled and emptied since):** `C:\temp\tianwen-scratch` is 76 GB with 132 GB free on C:; `bpm-probe` (19 GB of FITS)
  and six 11 to 13 GB caches are the bulk. **`drizzle-root` inside it is a live junction into
  `D:\Astro-Pics\2025\2025-05-20 - Lobster Nebula`; a recursive delete of the scratch reaches the
  archive.** D: has 1.5 TB free; `D:\Astro-Dataset` measures **419 GB over 944,722 files** (about 371 GB of it
  the 393,216-byte tiles), enumerated in a second with `robocopy /L /S /E /BYTES`; msys `du` is
  unusable there (35 minutes, no output, one stat per file on a spindle).
- **Wall-clock jobs run detached** (`Start-Process`; the bake launcher is `tools/run-dataset-bake.ps1`
  with its staleness gate), never through the session's background shell, and nothing reads a file a
  running job appends to.

## 4. Data, one table

**This table is the state of 2026-09-02.** On 2026-11-11 `D:\Astro-Dataset` holds none of its four `2025-2026-*`
bakes; the bakes there are `2026-09-25-full`, `2026-09-29-full` and `2026-10-12-full`, beside the eval planes.
Which arm trained on which is in each plan's run log.

| Set | Sessions / tiles | Filter known | Retained linear masters | Trained on it | Use |
|---|---|---|---|---|---|
| `D:\Astro-Dataset\2025-2026-organized` | 51 / 159,300 | yes (40 L-Ultimate 3 nm, 11 L-Quad) | 51 | nothing yet | the pool for every new arm |
| `2025-2026-darkscaled` | 67 / 207,900 | no | 67 | v15 to v24 (armD = v19d) | controls only; not interchangeable with organized |
| `2025-2026-drizzle` | 64 / 197,400 | no | 64 | nothing | drizzle-only PSF calibration |
| `2025-2026-calgated` | 50 / 135,000 | no | 50 | v2 to v14 | history |
| `C:\temp\astro\2026-08 SV545` | 2 non-comet nights, 594 lights | yes (`IDAS LPS-D3`, broadband LP) | none (unbaked) | nothing | the only broadband-class data; denoiser H4 |
| `C:\temp\tianwen-scratch\n2n-eval4` | 193 cells, 4 observers | mixed | n/a | eval only | the four-observer eval cache |
| Older archive years (2021 to 2024) | unbaked | no | none | nothing | more observers (denoiser H6), behind `CALSTAT` read guards |

Stores: `<bake>/stats/psf-sessions.jsonl` (per-session PSF, per-channel profiles, `MasterStrategy`;
the drizzle and darkscaled stores hold two records per session, last wins), `skipped-sessions.jsonl`,
`session-timings.jsonl`, `tiles-manifest.jsonl` (`NoiseMad` per tile; no FWHM column by design).
Every store predates the 2026-08-27/28 deblender; `--force-psf` before fitting anything.

**Held-out split is by session, pinned by a stable hash bucket** (`test-sessions.txt`), and val is
pinned BY NAME inside each cache's `meta.json`. Adding sessions never reshuffles it.

## 5. Discipline every plan inherits

Written down once here because each item cost a wrong conclusion in the first campaign.

- **Pre-register.** Predictions in the run script header before the prepare; a result that needs a new
  explanation afterwards is recorded as a finding, not drawn as a conclusion. Name a REFUSAL rate as
  well as an accuracy (an estimator's usual failure is availability, E1b) and the session a result must
  TRANSFER to, not only the one it was selected on; check the frame count and exposure against the
  folder before launching (E2.10b's first stack took thirteen 120 s frames of a 288-frame 60 s night
  and looked finished).
- **A refusal count counts the FIRST check that failed.** Clearing one exposes the one behind it, so
  predict per mechanism (E1g-2 went 30 to 25 against a prediction of under 10, the fit's own refusals
  9 to 1 and the rest a star budget).
- **Read a kill line against its premise before calling it.** A kill can rest on something the data
  refute (E7.4's "the two crops share a kernel"); say so in the plan rather than killing or passing on
  the letter. Equally, **a pass from two cancelling errors is not a pass** (E1d: a quadrature over-read
  of 1.3x cancelled a kernel delivering 0.7x of its label).
- **Make a null say why.** A probe that answers "refused" without the reason costs a day; one
  diagnostics overload turned "half refused" into "28 of 30 PoorFit on rich fields" in eleven minutes.
- **Seed everything and prove it.** Init and draw seeded, cuDNN deterministic; two runs of one seed
  must produce identical tensors (compare checkpoints, not logs).
- **Several seeds per arm, and rotate the axis the conclusion rides on.** One training set, one
  observer or one seed cannot support a claim whatever it returns. Measure the noise floor of the
  comparison (a second draw of the SAME condition) before the first mechanism experiment.
- **Compare at matched operating point** (matched residual noise for a denoiser, matched FWHM
  reduction for a deconvolver), never at matched step count.
- **Select on transfer-tested metrics; audit each threshold against its distribution** (a threshold
  nothing reaches vetoes; a ratio maximised by the identity selects nothing). PSNR never.
- **A detection count whose threshold derives from the array being counted measures the threshold.**
  Use an absolute bar for safety and a relative one for ranking, and say which.
- **Truth masks are depth-specific**; re-derive before measuring at a new depth.
- **Check level bias per channel before shipping any learned operator**; the selection metrics are
  DC-invariant and cannot see it.
- **Zero train/inference skew is a measurement, not a statement**: verify the domain the runner hands
  the graph against the domain the tiles are in (the denoiser's fact 0 is what happens otherwise).
- **Post a labelled comparison image** when an experiment concludes.
- **Third-party model outputs never enter the loop**: RC-Astro by EULA section 10, SAS AI4 by its
  own licence (published 2026-09-24: no distillation, no derivative models, no use outside SASpro;
  TianWen dropped the tier on 2026-09-26, section 8), GraXpert by licence (CC-BY-NC-SA weights).
  Comparisons against them are human side-by-sides outside the automated loop, at the user's
  discretion.
- **Never write to `D:\Astro-Pics`.** `C:\temp\astro` is a working copy.

## 6. What is NOT planned, and why

- **Mining the archive for deblur pairs.** Measured: intra-session FWHM p90/p10 median 1.04, zero
  auto-focus frames in 245,213 files. Ladders are captured going forward instead.
- **Half-master N2N pairs.** Final negative, three seeds, two conditioning shapes.
- **The conditioning-plane strength dial.** Measured and rejected; the blend ships.
- **Pair-time selection.** Closed by v23.
- **A size recipe for the training set.** Three disjoint eights gave 0.825 / 0.726 / 0.739; ship
  measured checkpoints, re-measure retrains.
- **Mono models.** Until mono data worth training on exists.

## 7. Bookkeeping this roadmap owes

Tracked by #871.

- `docs/plans/summary.md` rows for the five plans (added 2026-09-02).
- `ai-denoise-deconv.md` phasing rows P1, P2, P4, P5 point here.
- `.gitattributes` line 67: the temporary LFS exemption for the in-repo N2N weights, revert due when
  the replacement model lands (denoiser E7).
- `N2nLinearRunner`, `N2nDenoiser`, `ship/README.md`, run-log 1o: the four "trained on linear" claims
  to correct once E0.5 confirms the fix.
- `docs/todo/hardware-validation.md`: three nights with `SaveIntermediates` on, on both main rigs.

## 8. What SAS Pro's source teaches about USING a model (read 2026-09-26)

TianWen dropped the SAS AI4 tier (2026-09-26, the user's call, after SETI Astro's model licence of
2026-09-24). Its Python source is GPL-3.0, so HOW it drives its models is ours to learn from; the
weights are not, and nothing below comes from a model file. Read from a clone at
`source/repos/other/setiastrosuitepro` (paths below are under `src/setiastro/saspro/`); three of the
claims were checked line by line. **The repo holds no training or dataset code at all**, so nothing
here says how their models were trained, only how they are fed.

**What their models consume.**
- The denoisers take ONE image input and no conditioning (`cosmicclarity_engines/denoise_engine.py`
  158-177). Our N2N's per-tile sigma plane already goes further.
- The one conditioned model, the non-stellar deconvolver, gets a PSF radius **measured per tile on the
  model's own input plane** (SEP sources, sigma = sqrt(ab), clipped to [1, 8] px, log2-encoded;
  `sharpen_engine.py` 266-286 and 1590-1601), and its "strength" slider is that same input declared
  by hand when auto is off (1599-1600). AI4 replaced AI3.5's four fixed-radius models (1, 2, 4, 8 px)
  with this one (`resources.py` 566-580): continuous conditioning over a family of models.
- That model is fed a SINGLE plane (luminance, or one channel at a time) expanded to three identical
  channels (`sharpen_engine.py` 1042, 1462-1473), never distinct R, G, B.
- Colour denoising by default runs luminance through the MONO model and keeps only the chroma of the
  colour model, with its own strength (`denoise_engine.py` 1413-1467); star removal scales the colour
  result to the mono result's luminance (`darkstar_engine.py` 418-429).
- "Walking noise" (drift streaks from an unguided, undithered run) is a separate set of weights with
  no recipe in the code (`cosmicclarity.py` 714-719).

**What that changes for our own models.**
1. **One estimator per conditioning input, in the domain the model sees, per tile, for labels and
   inference alike.** Our deconvolver labels with the inference estimator already
   (`HfdPsfEstimator`); make its per-tile path the default (deconvolver-training.md D1) once measured.
2. **A model judged outside its intended usage has not been judged.** Our wrapper fed SAS's deconvolver
   RGB and a whole-image linear-domain PSF, where SAS feeds it one expanded plane and a per-tile
   estimate of that plane; so D1's "the conditioning input is inert" describes our usage, not
   PSF conditioning. Our own models' runtime must hand the graph exactly what training did (the
   denoiser's fact 0 is the other instance).
3. **Strength stays a blend**, never a false value handed to a conditioning input; N2N's own
   measurements already show a false value makes a model invent structure.
4. **Luminance-first colour is an A/B worth running** for the OSC denoiser and the deconvolver: detail
   through the model on luminance, chroma with its own strength.
5. **Walking noise is a DATA problem**: a drift-streak degradation in `tianwen dataset degrade`,
   mixed into the pool or as a variant, is how our denoiser learns it.
6. **Continuous conditioning, broadcast as a plane**, beats a family of models; candidates are a
   field-position plane (frame coordinates, for PSFs that vary across the field) for the deconvolver
   and a level plane for a future star reducer.
7. **The star remover** (star-remover-training.md): the third-party architectures in their tree
   (SyQon) separate a positive subtractive star layer from a gated inpaint branch, inpaint leftover
   holes with the hole mask as an input, and write the stars-only plate as the "unscreen"
   (orig - starless) / (1 - starless).
8. **A correct-only (aberration) model before deconvolution** is a separate model in SAS (the AI4
   Correct weights, fed real RGB); our injection family would need coma and astigmatism for it
   (camera-collimation.md's harmonics are the measurable version).
9. **Runtime guards worth having**: re-run a non-finite tile in fp32 and fall back to its input, cap
   the tile size on DirectML to stay under the TDR watchdog.
