# training/

The Python side of the model-training programme (`docs/plans/model-training-roadmap.md`): the
scripts that prepare caches, train, gate, score, export and fixture the in-house models. Nothing here
is built or tested by `dotnet`; `run_tests.py` runs the Python tests. The .NET side consumes only an exported `.onnx` plus a parity fixture,
and the tiles these scripts train on come from the C# exporter (`DatasetTileExporter`), which is why
"trained on the bytes as stored" is the contract on both sides.

## Layout

| path | what |
|---|---|
| `requirements.txt` | the pinned environment; the cu126 index line is load-bearing, see the file |
| `EXPERIMENTS.md` | one line per run or measurement, with its verdict, negatives included |
| `denoise/` | the OSC Noise2Noise denoiser: `n2n_smoke.py` (prepare / train / eval, and the module every scorer imports for cache access), `n2n_gate.py`, `n2n_metrics.py`, the scorers, the ship set (`n2n_export.py`, `n2n_dial.py`, `n2n_fixture.py`, `SHIP-NOTES.md`, the export record and dial results), the arm lists under `arms/`, and `repro-v19d.ps1` |
| `denoise/n2n_paths.py`, `machine_paths.py`, `machine-paths.ps1`, `machine-paths.sh`, `machine-paths.example.json` | where this machine keeps things: one settings file, one reader per language; `n2n_paths.py` takes the scratch and datasets roots from it |
| `denoise/run-e1*.ps1`, `run-d1-*.ps1`, `run-e210*.ps1` | the pre-registered launchers of the deconvolver plan's E1b to E1g-2, D1 and E2.10a to E2.10c (`docs/plans/deconvolver-training.md`): `dotnet test` over an opt-in probe (`DeconvolutionOracleCeilingProbe`, `SeeingSplitPairProbe`, the D1 conditioning probe) or a `tianwen stack` of a seeing split, prediction and kill line in each header |
| `denoise/e1d_effective_width.py`, `moffat_discrete_kernel.py`, `moffat_quadrature.py`, `moffat_small_ratio.py`, `kernel_rows.py` | E1b and E1d's kernel arithmetic: what a point-sampled kernel is worth, how a quadrature of FWHMs reads a Moffat difference, and the estimator's kernel against the drawn one per cache row |
| `denoise/e210_xcorr_raw.py`, `e210_xcorr_warped.py` | E2.10a's phase correlations of the raw and the warped subs, independent of star centroids: how the refiner's halved shifts were found |
| `denoise/build_matrix.py`, `render_matrix_pngs.py` | the whole-master comparison page ("The whole master, looked at") |
| `denoise/run-e7-5.py`, `read-e7-5.py` | E7.5's 98-run crop grid through `n2n_operator_real.py`, and its read |
| `denoise/condprobe.py`, `condpool.py` | where a cache and every master of a bake sit on the conditioning plane (`docs/plans/denoiser-training.md`) |
| `denoise/faint_light.py` | how much of a faint star's light a denoiser keeps on whole stacks, beside what could be kept at best, and how much of what it shows is real; it reads two stacks of one night made of different photos (`docs/plans/denoiser-training.md`, "2026-12-30: does it dim faint stars?") |
| `denoise/run-x2r-export.ps1` | arm X2R's `dataset pair` export with the nights swapped |
| `star-removal/` | the star remover's whole-master scorecard (`score_whole.py`, one row per arm) and the checks it parses: `tianwen dataset starless-check stars` and `glow` (our own code since #2693; they were `remover_check2.py` and `glow_ring.py`), `gaia_remover_check.py`, `profiles.py`, `m31_nucleus.py`, `nebula_stars_row.py` (faint catalogued stars on bright nebula); three reads the plan quotes and no score runs (`nebula_faint_stars.py`: the same stars, StarXTerminator against ours, by magnitude and by the light the model sees; `grain_gaia.py` and `grain_gaia_whole.py`: the grain ours keeps over the judge against the Gaia stars the finder misses, on chosen cells and over a whole master); one read on the trainer's own forward pass, with no plate and no stretch (`heldout_cues.py`: what a set of weights takes from bright ground and leaves of the drawn stars on a cache's stored tiles, with the colour and without; R6's registration reads it from a seed's weights before any plate is scored); five reads of a rebuilt starless-plate store against the stored one (`plate_pairs_compare.py`: how much a training export's pairs change between the two stores; `plate_store_compare.py`: the two stores' own report lines side by side; `plate_refill_cores.py`: one master's refilled cores, their level and the sources a plain finder gains and loses at them, with 1:1 crops; `plate_leftover_scale.py`: whether a moved leftover count is the sources or the noise they are counted in, every master; `plate_kept_now.py`: the sources a rebuilt plate keeps that the stored one had subtracted); an arm's own scorer `score-arm.ps1` (with `real_star_check.py`, `ring_annulus.py`) and the resumable driver of an arm trained here, `arm-driver.ps1` (a pass over `arm-step.ps1`'s five steps, each also a pilot job; `test-arm-steps.ps1` checks them) and `register-arm-task.ps1`; no machine path in it, they come from a config (`scorecard.example.json`); see "Scoring an arm" below |
| `azure/` | training runs on an Azure spot T4 (`azure/README.md`): `launch-arm.ps1` launches an arm in one command and checks the trainer's own command line, `az-driver.ps1` babysits it and deletes everything it made once the weights are home, `upload-cache.ps1` and `blockupload.py` send a cache up resumably at a capped rate, and `vm/` holds the scripts that run on the VM. The subscription, group and storage account come from a user-only settings file outside this public repository |
| `planetary/r9_refiner.py`, `r9_score.py`, `r9_twin_pairs.py` | R9's learned refiner on the shipped planetary sharpening (`docs/plans/planetary-restoration.md`, "R9 revisited", #1056): train, apply, and refine one master; score a set against its truths through `tianwen planetary fidelity`; gather stacker-made twins into the pair layout. The synthetic pairs come from `tianwen planetary training-pairs` |
| `planetary/r9-rules.md`, `r9_*.sh`, `r9_gains_*.py`, `r9_*plan.json` | R9's run records, their machine paths read from the settings file (`rounds`, `datasets`) and no longer written into them: the rules and every dated amendment, set before each arm ran; the twin makers (2022-09-03 Red, the EdgeHD 11 Jupiter at its fitted air) and their drawn plans; the learned gains' steps (the truth's own gains through the sharpening, the ridge, the deploy point's comparators and the real master's G5 and G6) |

The roadmap's `common/`, `deconv/`, `gradient/` and `starless/` do not exist yet. The gate and the
metrics import the trainer module for cache access, so splitting them out is a refactor with its own
acceptance, to be done when a second trainer needs them and not before.

## Provenance

Ported 2026-09-02 from `D:\Astro-Dataset\n2n-smoke\` (E0 of `docs/plans/denoiser-training.md`),
which keeps the per-generation run records (`v2` to `v24` and `ship`) with their logs, checkpoints
and figures. What came across: the newest generation of every script the campaign plan names
(`v24/scripts` for the trainer, gate, metrics and the v22 to v24 scorers; `ship/` for export, dial
and fixture), three scorers that survive only in older generations because a later step needs them
(`n2n_frontier.py` from v19, `n2n_halfscore.py` from v16, `n2n_depth.py` from v9), and the six arm
lists. Left on D: deliberately: the bake audits and figure scripts of v9 and v16, one-off reports on
data that no longer changes.

The deconvolver campaign's probe launchers, kernel arithmetic, E7.5 sweep and conditioning-plane
probes came across on 2026-09-17 from `C:/temp/e2` and two session scratchpads, where the plans had
been citing them. Their folders (outputs under `experiments`, caches under `scratch`, bakes under `datasets`) are read from the
settings file since #2778 (`machine-paths.example.json`, "Converting a script" above); only `run-h7.ps1`'s
`D:\tianwen-scratch\degraded\h7` stays a literal, a root that no longer exists and that no key names (`tools/drive-path-proof/left.tsv`).
The per-run launch snapshots (`<experiments>/scripts-*`) were copies of this folder and stay where they are.

The port changed no behaviour: the acceptance test re-ran the shipped recipe from its prepared cache
and both checkpoints came back with every parameter bit-identical to the shipped ones
(`EXPERIMENTS.md`, row E0). **Compare checkpoints with `n2n_ckpt_equal.py`, never by file hash**:
`torch.save` names every archive member after the output file's stem and pickles the trainer's
metadata dict, which grows with its options, so identical weights under another name are a different
file by construction (that false DIFFERENT is how E0 was first read). Three things changed around
the code: every `C:\tianwen-scratch` literal became a cache NAME resolved by `n2n_paths.py`, since the
scratch root moved in August and the defaults still said it; `n2n_smoke.py --cache` is required, and
`--root` is required with `--prepare`, with no default for either, because a default that points at a
sibling dataset is how the v14 scoring once ran cross-bake and reported a plausible table for the
wrong tiles; and the ship scripts import their siblings directly instead of through `../v24/scripts`.
`n2n_fixture.py` now writes the parity fixture straight into `src/TianWen.Lib.Tests/Data/`.

## Running

Install once with `pip install -r requirements.txt`, then run the torch one-liner from that file.
An arch list without `sm_61` means the cu130 wheel got in and training would fall to the CPU.

**Test a change with `python training/run_tests.py`**, which CI also runs for every change under this folder; a part of a file's
name runs that file alone. They use the CPU, whatever the machine has. What they hold, and the rules for a new one:
`docs/architecture/testing.md`, "The trainer's tests".

**Where this machine keeps things is one settings file**, `machine-paths.json` in TianWen's data folder
(`%LOCALAPPDATA%/TianWen` on Windows, `~/.local/share/TianWen` on Linux, `~/Library/Application Support/TianWen` on
macOS, or the folder `TIANWEN_DATA_ROOT` names; the same folder the apps keep their data in), or the file
`TIANWEN_MACHINE_PATHS` names (no third place, so two worktrees read one file). `denoise/machine-paths.example.json`
is the tracked example: every key explained, made-up values. The keys are named by what a folder is for:
`scratch` (prepared caches and checkpoints), `datasets` (the bakes), `experiments` (the experiments' working
folder), `rounds` (the rounds' bulk data), `fast_scratch` (the fast disk the plates and held-out reads use),
`archive`, `captures`, `unsorted` and `reports` (the archive roots), `starnet` (StarNet's folder, where the Sagittarius and
Andromeda masters the scorers read are) and `bake_scratch` (the stacker's working folder for a bake). An environment variable, `TIANWEN_` plus the
key in upper snake case (`TIANWEN_SCRATCH`), wins over the file. **A script that needs a key nobody states stops at
its start**, naming the key, the file and the variable; there is no default. The readers sit in `denoise/` so a
frozen copy of that folder carries them. One line of use for each language:

```
python:      from machine_paths import machine_path; scratch = machine_path("scratch")
PowerShell:  param([string]$Scratch = (& "$PSScriptRoot/machine-paths.ps1" scratch))
bash:        source "$(dirname "${BASH_SOURCE[0]}")/machine-paths.sh"; machine_path SCRATCH scratch
```

`denoise/test_machine_paths.py` runs all three as processes against one made-up file.

### Converting a script

How a script that wrote a drive path as a literal (#2778) comes to read the settings file. Every later conversion follows
these rules, and `tools/drive-path-proof/proof.py` checks them: for each script changed against `origin/main` it puts
each key's value of today back where the new text uses the key, takes away only the added reader lines, and requires
the old file (Python by its syntax tree, PowerShell by its tokens, bash by its words). A changed option, number, input,
order or comment is an error with file and line; a path that differs only in slashes or letter case is listed, never hidden.

- **The reader is found from the script's own folder**, never from the working directory. `TIANWEN_REPO` names the repo
  where the script already honours it (a copy run from a scratch folder); it is not added to one that does not.
- **Python** puts `training/denoise` on `sys.path` itself, since `python -I` leaves the script's folder off:
  `sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "denoise"))`, then
  `from machine_paths import machine_path`, before the first line that uses it. A path is `machine_path("rounds") + "/i1056/bin"`.
- **PowerShell**: `$MachinePaths = "$PSScriptRoot/../denoise/machine-paths.ps1"` (or the path to it from the script's
  folder), then `(& $MachinePaths rounds)`, and inside a double-quoted string `"$(& $MachinePaths rounds)/i1056"`. A
  parameter default calls the reader in place, `[string]$Run = (& "$PSScriptRoot/../denoise/machine-paths.ps1" experiments)`,
  so a value given on the command line still wins and the reader runs only when none was given. `($env:TIANWEN_SCRATCH ?? 'literal')`
  becomes `(& $MachinePaths scratch)`: the reader honours that variable itself.
- **bash**: `source "$(dirname "${BASH_SOURCE[0]}")/../denoise/machine-paths.sh"`, then `machine_path ROUNDS rounds`, then `$ROUNDS`
  or `${ROUNDS}` (quoted where it is a word of its own).
- **Every suffix is kept exactly as written**, slashes included. A literal that used backslashes (or doubled ones) in the part a
  key now stands for comes out with the key's forward slashes; the proof lists that line as slashes only, and the PR says so. A
  single-quoted string that becomes a double-quoted one must hold no `$` and no backtick, or they come alive (the proof reports it).
- **In comments, docstrings and help text a path is written `<key>/rest`**, and the proof reads `<key>` as that key's value.
- **A made-up or vanished example folder** (a usage line whose folder no key names) becomes a placeholder such as `<folder>`, and the
  line goes in `tools/drive-path-proof/explained.tsv` (file, old line, new line, reason), which the proof prints as `by hand`;
  an entry that matches nothing fails.
- **Program Files and System32** come from the `ProgramFiles` and `SystemRoot` variables (`$env:SystemRoot\System32\tar.exe`).
- **A bare drive letter in code** (`Get-PSDrive D`, `Free 'D'`) is taken from the root it stands for, and the line goes in `explained.tsv`.
- **A folder that no longer exists and has no key keeps its literal**, and the script goes in `tools/drive-path-proof/left.tsv`
  (file, count, reason), as do the frozen copies. The guard test (`NoHomeFolderPathInTrackedFilesTests`) names every script line with a
  drive path that is not listed, and fails when an entry's number is not what the file holds. `proof.py --done <folder>` fails on a script in the folder
  that still holds a drive path `left.tsv` does not list.
- **No option, number, input or order changes, no script moves or is deleted, and no training script is run** to prove it.
  A frozen copy of a past round is not converted (it is what produced that round's numbers); `retrain/restore-scratch.ps1` still
  restores from the 2026-12-03 checkout, because it compares the files it maps by hash.

The prepared caches live under the `scratch` root (`TIANWEN_SCRATCH`), one directory
per arm; `n2n-d8` is the shipped arm and `n2n-eval4` the four-observer eval cache, the full list is
in `docs/plans/denoiser-training.md`. A cache is `tiles.f16` (a memmap, 4.33 MiB per cell, resident
in RAM while training), `meta.json` (the train and val sessions BY NAME), and the checkpoints the
trainer saves beside them. **`--out` is a file name inside the cache**, so a re-run of a recipe needs
its own name or it overwrites the reference it would be compared against.

The recipe that produced the shipped weights, from `denoise/`:

```pwsh
python n2n_smoke.py --prepare --root D:\Astro-Dataset\2025-2026-darkscaled --cache $env:TIANWEN_SCRATCH\n2n-d8 `
    --train-from-list arms\armD-8x45.txt --val-sessions 2 --cells-per-session 45 `
    --val-cells-per-session 120 --val-from-meta $env:TIANWEN_SCRATCH\n2n-ds\meta.json
python n2n_smoke.py --train --cache $env:TIANWEN_SCRATCH\n2n-d8 --loss l2 --upsample --mix-avg --cond `
    --band-loss 3 --band-scales "2,4 4,8" --base 32 --steps 4000 --gate-every 100 --seed 2 --out n2n_v19d_s2.pt
```

### A machine that can be taken away mid-run (a spot VM)

`--checkpoint-every N` writes everything the loop carries to `<out>.resume.pt` beside `--out` every N steps,
through a rename so an eviction mid-write leaves the previous one whole: the weights, the optimizer's moments, every
rng stream, the plateau's history and counters, the star weight and any `--snapshot-at` weights. `--resume` continues
from it, and refuses one whose recipe or cache differs (`resume_fingerprint`); the step cap may be raised on resume
under `--schedule plateau`, which it only bounds. The file is removed once the run's outputs are written. It continues
the SAME run: on 2026-10-15 a 40-step run of the R2j recipe killed after its step-20 checkpoint and resumed matched an
unbroken one in every one of its 30 tensors, to the bit (on the CPU; a GPU's kernels may not repeat to the bit).

### Training on injected pairs

The C# side exports a degraded cache that `--prepare` reads with **no change**: its manifest is
P0-shaped, so the clean target lands in slot 0 and the draws in the sub slots, exactly where subs
would be. Export it first (from the repo root, Release):

```pwsh
tianwen dataset degrade --bake D:\Astro-Dataset\2025-2026-organized --out $env:TIANWEN_SCRATCH\deg-warped `
    --mode noise --shape warped --warp-sigma 0.5 --draws 8 --cells 300 --measure-shape
python n2n_smoke.py --prepare --root $env:TIANWEN_SCRATCH\deg-warped --cache $env:TIANWEN_SCRATCH\n2n-inj1 ...
```

Two things to know before using one. **A pair of draws is an N2N pair and a draw against slot 0 is a
SUPERVISED pair**, which is the point of the arm: the trainer's existing regimes give the first for
free, and `--synthetic` gives the second (exclusive of the N2N regimes, and refused on a cache of real
subs, where slot 0 is an integration the subs are noisy views OF). And **`--warp-sigma` is a
measurement, not a constant**: run with `--measure-shape` and match the injected band1/band0 to the
bake's own real half-master pairs (0.5 px landed on 0.460 against 0.463 for `2025-2026-organized`).
Injecting at the wrong shape trains for a noise distribution no frame has.

Four rules, each of which cost a wrong conclusion once (the roadmap's section 4 has the list):

- **Pre-register.** Predictions go into the run script's header before the prepare, the way
  `D:\Astro-Dataset\n2n-smoke\v24\scripts\run-v24.ps1` does it; a result that needs a new explanation
  afterwards is a finding to record, not a conclusion to draw.
- **Several seeds per arm, and a second draw of whatever axis the conclusion rides on.** Three
  disjoint eight-session draws scored 0.825 / 0.726 / 0.739 on the same observer.
- **One prepared cache per arm, never edited between runs.** The row in `EXPERIMENTS.md` names the
  cache and the commit the scripts ran from.
- **Launch long jobs detached** (`Start-Process`, as the header of `repro-v19d.ps1` shows) and never
  read a file a running job is appending to; read its status file. `Start-Process pwsh -File` wants a
  Windows path, not a Git Bash one, and a launcher that snapshots the scripts cannot `Copy-Item` the
  snapshot onto itself, so a relaunch runs from a copy of the snapshot directory.
- **The GPU runs one thing; the CPU runs several.** Never share the card between a training run and a
  probe. The Richardson-Lucy oracle and `PsfKernel.Convolve` are single-threaded, so CPU arms run side
  by side on the 16 cores.

The C# parity fixture is what `n2n_fixture.py` writes; regenerate it whenever the checkpoint or the
plate changes, then run `N2nDenoiserTests`.

## Scoring an arm

A star remover is scored on WHOLE real masters, never on tiles (round 2 of `docs/plans/star-remover-training.md`;
round 1's tile score put the models level with the judges while whole masters showed them far behind). One command
makes the starless plates of the three masters and writes one row:

```pwsh
cd training\star-removal
python score_whole.py r2t --config scorecard.local.json --model path\to\arm.onnx [more.onnx ...] [--views 1]
```

`<out root>\<tag>\` then holds `andromeda_starless.fits`, `tarantula_starless.fits`, `sag_starless.fits`, each
check's working folder (`check2-*`, with the background and noise maps `tianwen image sources` wrote), `score.log`
(every command and its output), `score.json` (the parsed numbers) and **`row.txt`**, the one line the plan's tables
quote. A plate already in the folder is reused, so a re-run only re-reads it. A judge's plates (StarNet2, SXT, a
tag made earlier) are scored without a model by linking them in: `--plates andromeda=... tarantula=... sag=...`
(copied into the folder once, never over a plate that is there).

**The paths are the machine's and are not in the repository.** `scorecard.example.json` shows the shape: the
`tianwen` executable that runs `image remove-stars` and `image sources` (`cli`), the folder the tags are made under
(`out_root`) and the three input masters (`masters`: the owner's M31 RGB master, the held-out Tarantula of 2026-10-17
with `PIXORIG = 1`, and the Sagittarius Triplet, mono or RGB). Copy it to `scorecard.local.json` (ignored by git) and
fill it in, or give `--cli`, `--out-root`, `--master NAME=PATH`, `--gaia NAME=CSV` and `--judge NAME=PLATE` on the command line, which win over the file.
The config's `gaia` object names each master's Gaia stars as a CSV (`x, y, ra_deg, dec_deg, mag`, BP), made once per master with
`tianwen solve <master> --export-gaia <csv>`; `nebula_stars_row.py` reads it. A config without the three `gaia` paths (and
every `scorecard.local.json` older than 2026-11-22 is one) stops in the first second with `not set ...: gaia.<name>`, before any
plate is made; add the three CSVs before the next whole step.
The config's `judge` object names each master's judge plate (StarXTerminator's starless plate of that same master, made
once and kept), read by `judge_band_rows.py` for the two-sided crowded row. A config without the three `judge` paths (every
`scorecard.local.json` older than 2026-11-24 is one) stops with `not set (config or command line): judge.<name>`, and so does
every unattended arm chain's whole step (`arm-step.ps1`); add the three plates before the next whole step.
The Gaia stars for the Tarantula come from Vizier through `denoise/gaia_vizier.py`, cached under `TIANWEN_GAIA_CACHE`
(default `gaia-cache` in TianWen's data folder), so the first run needs the network and later ones do not.
The default was `~/.tianwen/gaia-cache` before #2777 and that folder is no longer read: move an existing cache to the new
place or name it in `TIANWEN_GAIA_CACHE`, or the first run after the change fetches it again.

What a row says, and the scripts that read it (each also runs alone, `--help` or its docstring first):

| row field | read by | meaning |
|---|---|---|
| `And dark flat / dug` | `starless-check stars` | Andromeda's bright (SNR 100 to 1000) dark-sky stars: the share whose starless plate is flat to within half a sigma of the INPUT's own background inside 6 px, and the share dug below it |
| `blue 1.5-3 / 3-4.5` | `profiles.py` | blue's residual (starless less local sky) in sigma at those radii, median over the bright isolated stars; negative is a hole |
| `Tar dark flat / left` | `starless-check stars` | the same on the Tarantula; `left` is light still above the background |
| `core R/G/B` | `profiles.py` | the residual at 0 to 1.5 px, per channel: the light a sharp core leaves |
| `Tar crowded`, `Sag crowded` | `starless-check stars` | stars with three or more neighbours within 15 px that come out flat (the Triplet is mono, scored as three copies of its plane) |
| `BP17-19`, `purity` | `gaia_remover_check.py` | Gaia stars of that magnitude the starless plate no longer holds, and the share of the removed light that lies away from every Gaia star |
| `And glow` / `Tar glow` | `starless-check glow` | the glow left around bright clipped stars (#1871), green: the median and p90 over stars of the starless plate's excess over its own 45-60 px ring, summed over the 10-30 px annulus in the export's stretch (the input's `ApplyInputStretch` parameters, covered pixels) and the master's noise sigma, then the share of stars above the master's threshold. Red and blue, and Sagittarius, are in `score.json` (`glow`). **Threshold rule:** fixed ONCE per master from the INPUT's own stars, `tianwen dataset starless-check glow <master> --derive-threshold` (a tenth of the input's median annulus excess, per channel), written into the config's `glow_threshold`, never re-derived from an arm's plate. Every arm's history, the thresholds used and the seed-spread bar: `docs/plans/star-remover-training.md`, "The glow row's history and its bar" (#1871) |
| `nucleus` | `m31_nucleus.py` | the share of M31's nucleus light (0 to 6 px) the remover took as a star, R/G/B; the guard is at most 5 % |
| `And neb` / `Tar neb` / `Sag neb` (`added`, `broad`, `peaks standing a/b (k of n)`) | `nebula_rows.py` | what the star rows cannot see on a master's bright extended light (its large-scale map 20 sigma over the sky), read against the INPUT: `added`, the share of it where the starless plate stands over the input by 3 sigma of a 3 px mean (a fill that put light in); `broad`, the 9 px median of input less starless over a third of a sigma, averaged in sigma (a hole or halo taken; the skirts of bright stars rightly taken give it a floor, so it is read beside a judge's figure); `peaks standing`, of the input's compact peaks over 14 pixel sigmas in the 1 px less 4 px band, the share that keeps over half its height, all of them and the brightest tenth with its counts (18 peaks on the Lagoon, 77 on the Tarantula). Faint catalogued stars left on nebula are read by the row below. `test_nebula_rows.py` pins the definitions; the plan section is "The scorecard's blind side" in `docs/plans/star-remover-training.md` |
| `And / Tar / Sag stars on nebula taken X left Y%` | `nebula_stars_row.py` | catalogued stars (Gaia BP, no brighter one within 6 px) whose light in a 2 px disc over the 5 to 9 px annulus is 20 to 150 sky sigma, on bright nebula (a 32 px block 20 sigma over the sky): `taken`, the median share of each star's light the plate took (the stars layer's disc less its own annulus median, so a broad level taken does not count); `left`, the share of stars it took under half of, which is the figure to quote (a star is taken whole or not at all, so the median flips where `left` passes one half). A star counts only when its measured light is within a factor 2 of what its magnitude gives on that master (`--match`, since 2026-11-23; the zero point is fitted on the master's own dark-sky stars): on bright nebula a bump of the nebula at the place of a far fainter catalogued star read as a star, 96 of the Lagoon's 180. `--match 0` is the row as it read before. The same on dark sky is in `score.json` (`nebula_stars`) as the control. With fewer than 5 stars the script prints `taken - left -` and the row carries `-`. Reported, no bar. Parsed by `nebula_stars_parse.py`, pinned by `test_nebula_stars_parse.py` and `test_nebula_stars_row.py` |
| `And / Tar / Sag judge band flat X (N% under) structure Y (M% within, K% over)` | `judge_band_rows.py` | the band between 9 and 41 px (through a 7 px median, the 9 px box mean less the 41 px one) on every 300 px cell away from the border, in the JUDGE's pixel noise of that cell (noise alone reads 0.85), sorted by the judge's own plate (the config's `judge`: StarXTerminator's starless plate of that master): `flat`, the plate's median band on the cells where the judge's is under 1.5, with the share of them the plate leaves under 1.5 (the mottle a remover should take); `structure`, the median of the plate's band over the judge's on the cells where the judge's is 3 or over, with the share within 0.8 to 1.25 and the share over (the detail it should keep; a plate that leaves its mottle there reads over). A side with no cell prints `-`. Reported, no bar: it replaces R4f's added row (2), which read two cells picked by eye, one of them structure the judge keeps (#2404). Parsed by `judge_band_parse.py`, pinned by `test_judge_band_parse.py` |

Beside the row, and not run by `score_whole.py`: **the planted-star test** (`plant_stars.py`, then `tianwen dataset starless-check planted --set <file>`, which replaced `plant_read.py` in #2742, the set file listing the master, its plate and each seed's planted frame, plant table and plate; "Faint stars on
bright nebula" in `docs/plans/star-remover-training.md`, #2484). It adds the same real star's light to a one-plane master once on
bright nebula and once on dark sky, runs a remover on the master and on the planted copies, and reads how many plants each left:
a count with an exact truth, which sixteen real stars on one nebula are not. Its last line is `planted <label> bright n N left X %
| dark n N left Y %` (plants of 20 to 150 sky sigma). Run every remover as it is (`--no-giant-step --no-protect-cores --no-fill-digs --keep-overshoot`): inside a
protected core the input comes back with the plant in it, and the clamp to the input is not invariant to the plant (the plate of
the master is clamped where the planted one is not). `judge_floor_check.py` is the check of whether a judge's smooth plate of
a crowded field holds structure consistent with the data (the plan section has the figures).

**What the eye still sees** (`tianwen dataset starless-check residue <photo> <label>=<starless> [...] [--rows <csv>]`, `VisibleResidue`, #2245)
belongs beside every read, and is run on a picture before anybody is shown it: which stars of the photo still show in brightness or in
colour, beside how often a place without a star reads so, and how many of the galaxies and knots of nebula, which are no stars, were lost.
`--rows` names every place with its size, its brightness and its hue. It takes a plate-solved photo; the plan's "What the eye still sees, and what
is lost" has how it reads and the twelve held-out photos.

The guards are round 1's: the nucleus at most 5 % in every channel and purity at most 1.0 %. A row is read against
the judges' rows (the ceiling), R2i seed 0's (the small-model baseline) and R2t's (the round 1 base). Two things the
scripts do not hide: **every number is parsed from the checks' own printed output**, so a check that changes its
wording changes `score_whole.py`'s regexes with it (a missing match is a `KeyError`, never a zero); and the NaN
canvas ring of a TianWen master is handled in the stars check (its fine-scale filters fill the ring first and
skip every cell it reaches), which the first copy of the Tarantula's check did not do and which moves only its
cell-level lines, none of them in the row. **The stars and glow checks are our own code** (`tianwen dataset
starless-check`, `StarlessStarCheck` and `GlowRing` in TianWen.Lib, #2693): they print the lines `remover_check2.py` and
`glow_ring.py` printed, to the digit on the scored plates (the plan's "The scorecard's measures in our own code"), and
`score_whole.py` runs them through the config's `check_cli`, while `cli` stays the build that makes the plates. Run any torch the scorer calls for on the CPU with
`CUDA_VISIBLE_DEVICES=-1` while a training arm owns the card; the scorer itself needs no GPU.

**The glow threshold is fixed once per master**, from the INPUT's own stars: `tianwen dataset starless-check glow <master>
--derive-threshold` prints `glow threshold tR tG tB` (a tenth of the input halo's per-channel median, so a star glows when
its plate keeps a tenth of a typical halo before removal); paste the numbers into `glow_threshold` in `scorecard.local.json`
(`scorecard.example.json` shows the key). A master with no threshold there is a `KeyError`, never a zero. Pinned on synthetic
stars by `StarlessCheckTests` (the tests `test_glow_ring.py` held, moved with the measure).

### Scoring an arm's weights, and driving a local arm

`star-removal/score-arm.ps1 -Name <arm> -Weights <cache>/<arm>.pt` is the scorer an arm gets once its weights are home (the
Azure driver's `-AfterScript`, below): A's draws and the twins at one view through the arm's own `r2_infer.py`, the
real tiles' check beside earlier arms (`real_star_check.py`), the ring around bright stars (`ring_annulus.py`), and M31's
nucleus over 8 views (`m31_nucleus.py`). Its paths are the `arm` object of `scorecard.local.json`
(`scorecard.example.json` lists the keys). **Resumable: a step whose output exists is skipped**, so a second call over a
scored arm runs no inference and exits 0. `arm-driver.ps1` is the same idea for an arm trained on this machine: one step per
pass, run by a scheduled task (`register-arm-task.ps1`: every 10 minutes, `conhost --headless`, priority 4, `IgnoreNew`),
a stop file, and a failing step stops the chain rather than retrying all night (any exception does, not only a named
failure, #1787).

**The real-star read is per session as well as pooled.** `real_star_check.py` prints its pooled table first, unchanged,
then three small tables for the bright band (100 to 1,000 sigma): `% flat`, `% left` and `% dug`, one row per validation
session as the plan's "R2w's read" names them (Lobster, M42 (ASI294MC), HIP 80609, SMC), then `all`. A session's views (the
night and its `flip=a` / `flip=b` halves) share a row, their stars and percentages joined by ` / `, and every listed model
is a column. `score-arm.ps1` copies the whole log into `real-star-read-<name>.txt`, so the tables land there; the whole
masters' `row.txt` (`score_whole.py`) reads no real tiles and carries none.
`test_real_star_sessions.py` pins the split on a stub export (no GPU, no owner data).

**Scoring on a second set of A's draws and twins** (F2's master-stretched ones) is one more config, never a flag:
`score-arm.ps1 -Name <arm> -Weights <cache>/<arm>.pt -Config scorecard.master-stretch.json`, where the copy names NEW folders
for `arm.random_export`, `arm.twins_root`, `arm.eval_root`, `arm.reports` and `arm.logs_root`. The skip tests key on
`<eval_root>/<name>/on-*/` and `<reports>/*-<name>.txt`, so with those five apart the second run reads and writes nothing of
the first set's (the scores already made stay as they are); with `eval_root` or `reports` shared it would take the first set's
outputs for its own and skip, silently. `real_export`, `val_list`, `plates_root`, `m31_master` and `m31_out` may stay shared:
they do not depend on the set (the real tiles are scored again under the new `eval_root`, a cheap inference).
`arm-step.ps1 -Step score` and `arm-driver.ps1` take the same `-Config`.

The work of a pass is `star-removal/arm-step.ps1 -Step export|train|onnx|score|whole`, one step per call with the driver's
parameters, so each runs alone as a pilot job and the task and a job run the same code. A step whose output exists
(ExportDone, `<Name>.pt`, `<Name>.onnx` with its contract, the three reports, `row.txt`) prints `skipped` and exits 0
without starting a child; a failure exits non-zero and writes `<tag>-chain.stop`, which a step also refuses to run past; exit
3 (train only) is "another trainer holds the GPU", nothing done, nothing failed; exit 4 (train only) is "resumable", below.

**Progress lines for pilot jobs.** `denoise/pilot_progress.py` (torch-free) is the one place a pilot line is worded in
Python: `progress(done, total, unit, state)` prints `pilot: progress <done>/<total> <unit>: <state>` and `state(words)` prints
`pilot: state <words>`, flushed, so a GPU job reads as moving while its CPU idles (#2875). `n2n_smoke.py --train` prints one
at each log line (`steps`, `training <out>`) and a state when the plateau stops the run; `--prepare` prints `cells`
(`preparing <cache>`); `star-removal/score_whole.py` counts its total up front (the plates still to be made plus the 19 checks) and prints `<finished>/<N> pieces` before each piece starts, so `0/N` comes first and `N/N` only once the last has ended, and its row stays the last
line. The grammar is pilot's: its README, "A job progress" (Jobs), and `ReportedProgress` in `JobProgressReaders.cs`;
`denoise/test_pilot_progress.py` holds a copy of its three patterns.

The pwsh half is `denoise/pilot-progress.ps1`, dot-sourced beside `machine-paths.ps1`: `Write-PilotProgress <done> <total> <unit> <state>`
and `Write-PilotState <words>` word the same lines (invariant numbers, a one-word unit, a one-line state) and `Invoke-PilotLogged -Log
<file> { & python ... }` is the pass-through: it appends every stdout and stderr line of the command to the log, in order, as `*>>`
did, and also writes the pilot lines to the host, leaving `$LASTEXITCODE` as the command set it. `denoise/test-pilot-progress.ps1`
checks the grammar and the pass-through. `tianwen stack` words the same lines in C# (`src/TianWen.Cli/PilotJobProgress.cs`): when its standard output is redirected it writes a progress line (frames or strips of a total) or a state line per phase, at most one per whole percent. `star-removal/arm-step.ps1` states each step (`<step>: <what>`) and says `pilot: state
waiting: another trainer holds the GPU` before its exit 3; the trainer and export children it starts inherit the job's stdout, so their
lines reach the job unredirected (a step that did work prints no line with the word "skipped", which `arm-driver.ps1` reads as a skip).
`denoise/run-r2.ps1` states its waits (a pid, an export), `prepare <arm>` and `train <name>` and passes the trainer's lines from its
log through to the job (state lines only, so the trainer's step count is the one reading). `export-synth.ps1` reports `<k>/<chunks>
chunks`, `f2-export.ps1` `<k>/3 sets`, and `score-arm.ps1` `<k>/<N> measurements` over those it will run in the call.

**An arm as pilot jobs, one line per step.** `<common>` is the arm's own `-Tag r3a -Name r3a_s0 -TrainDir <the training
cache> -Cache <the scoring cache> -Config <scorecard.local.json> -Runs <the runs folder>`, the same for every step. Every
line carries `--timeout 8h`, because pilot run's default is 2 h and ends a job at it. A job killed at its timeout loses
nothing: every step skips what exists and the export resumes, so **run the same line again**.

```
pilot run --timeout 8h -- pwsh -NoProfile -File training/star-removal/arm-step.ps1 -Step export <common> -ExportScript <export.ps1> -ExportDone <its done file>
pilot run --timeout 8h -- pwsh -NoProfile -File training/star-removal/arm-step.ps1 -Step train <common> -TrainScript training/denoise/run-r2.ps1 -TrainArgs <run-r2's switches, comma-separated>
pilot run --timeout 8h -- pwsh -NoProfile -File training/star-removal/arm-step.ps1 -Step onnx <common>
pilot run --timeout 8h -- pwsh -NoProfile -File training/star-removal/arm-step.ps1 -Step score <common>
pilot run --timeout 8h -- pwsh -NoProfile -File training/star-removal/arm-step.ps1 -Step whole <common>
```

**The train step finishes across two jobs.** `-TrainArgs` must make `run-r2.ps1` train exactly `<Name>` in `<TrainDir>`:
its `-Tag`, ONE value in `-Arms`, `-FirstSeed` and `-SeedCount 1` (its defaults train three arms x three seeds, nine
models, and a budget stop would land in the middle of one of them). The step passes `-CheckpointEvery N` (default 500; `run-r2.ps1` forwards it as
`--checkpoint-every` and `--resume`) and waits on the trainer for at most `-Budget` (a timespan, default 7h30m, under
pilot's 8 h cap). At the budget it stops the trainer's whole process tree itself; the trainer replaces
`<TrainDir>/<Name>.resume.pt` by an atomic rename, so the last checkpoint is whole whenever the process dies. It then says
`resumable: run the train step again` and exits 4, without a stop file: **run the same train line again** and the trainer
continues from the checkpoint (the second job's budget is its own, a full 7h30m). A budget stop after the trainer had written
`<Name>.pt` (it removes its resume file right after the final save) is done: exit 0, no stop file. A trainer that ends
without `<Name>.pt`, or a budget stop that left no resume file (`-CheckpointEvery 0`), is a failure and writes the stop file. Under the driver
a pass that hits the budget just ends, and the next pass resumes.

The onnx step runs the frozen run's `n2n_export.py` (the config's `arm.run`) over `<Cache>/<Name>.pt`, writing `<Name>.onnx`
and `<Name>.contract.json` into the score folder (`<arm.logs_root>/score-<Name>`); `score-arm.ps1` and the whole step reuse
that ONNX. `star-removal/test-arm-steps.ps1` checks all of it on a stub arm in a temp folder (no GPU, no build, no data;
its stub trainer writes a resume file and sleeps, to show the budget stop and the resume).

### The synthetics' domain gap: `star-removal/domain/`

The synthetics review's two instruments (`docs/plans/star-remover-training.md`, "Synthetics S1" and "Round 3"), kept here so a new
export is read by the scripts that read the last one. Both are pure numpy/scipy (the classifier also torch, on the CPU), read tile
roots through `tiles-manifest.jsonl` and take **every path as an argument**: a tile root is the exporter's folder, whose manifest
lines carry `SessionId`, `Frame` and `Tile`. The real root's `master` frames set the 8 validation sessions, and a synthetic
root is read for those sessions only (frame `deg000` unless `NAME=ROOT,FRAME` names another).

```
python star-removal/domain/domain_stats.py --real <real root> --synthetic synth4=<root> --synthetic draws=<root> --out stats.json
python star-removal/domain/domain_classifier.py --real <real root> --synthetic synth4=<root> --out cls-synth4-stars.json \
    --variants stars,noise --seeds 0,1,2
```

- `domain_stats.py` writes one record per tile (noise sigma, lag-1, kurtosis, channel coupling, starlet texture by scale, and each
  isolated star's brightness, width, wing share and colour), every statistic in the tile's own noise sigma.
- `domain_classifier.py` trains a small CNN to tell real from synthetic crops and reads it on **a camera it never saw** (leave one
  camera out), so its AUC is how far the synthetic is from real (0.5: none). `--variants` picks the crop kind: `stars` (24 px,
  centred on a 20 to 500 sigma star), `noise` (16 px sky crops, high-passed), `full`, `high`, `low`, `sky`. **`--seeds` is the
  classifier's own spread**: each fold's net is trained at each seed on the same crops, and the JSON reports each variant's AUC as
  the mean and sample standard deviation over seeds (`auc_mean`, `auc_std`), per seed and per camera. Read a change to an export
  against that spread, never a single seed: three seeds at least. `--threads` bounds torch's CPU threads (default 4).
- The JSON holds only counts and AUCs, no tile data. The tiles themselves are the owner's and never committed.
- `halo_census.py --store <bake> --synth <synth root> --out census.json` finds the clipped stars (stretched peak at least 0.95) in the
  training masters and the synthetic tiles; `halo_profile.py profile --census census.json --store <bake> --out halo-profiles.json`
  measures each one's azimuthal excess over the 45 to 60 px sky ring at r = 0..40 px, per rig, clipped-core group and channel, in
  linear and stretched units (`table <json> [--rig NAME]` prints it, `check <json>` validates the schema and exits non-zero on a
  problem). The committed `halo-profiles.json` is the table the injector's outer halo is fitted to (#1870).
