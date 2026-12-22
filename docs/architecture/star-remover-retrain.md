# What a retrain and a re-score of the star remover need

**In plain words.** A star remover arm (R7 is the worked case here) is trained from a chain of derived data that starts
at the capture archive: session masters, starless plates, a synthetic export, a teacher's plates, two training caches.
It is then scored by a set of drivers against a fixed set of masters and the judge's plates. Most of that chain lived
outside the repo in scratch folders (`C:/temp/e2`, `C:/temp/tianwen-scratch`, `D:/temp/tianwen-scratch`) with no
backup. This page says, stage by stage, what each step reads, where it lives, how it is rebuilt and with which build,
and where no command was recorded. The scripts themselves are in the repo since 2026-12-03, in
[`training/star-removal/retrain/`](../../training/star-removal/retrain/README.md), with a script that puts them back at
their scratch paths. The registrations, reads and rows are in
[`docs/plans/star-remover-training.md`](../plans/star-remover-training.md).

Inventory of 2026-12-03, read-only. "Recorded" means a script, log or recipe beside the output holds the command line.

## The builds

Every binary is a Release publish of `tianwen` (the CLI) at one commit. A build's commit is a provenance fact: check the
commit out and publish it again to rebuild the binary. The publish command itself is not recorded beside any of them.

| folder | build | how known | used for |
|---|---|---|---|
| `D:/temp/tianwen-scratch/bh-bin12` | 10.1.0 built from main at "Black point tests: the re-run is shown to skip its sessions, and the comment points at the tests that pin where the two rules part (#2350)" (#2377) | `HEAD.txt` beside it holds the commit's subject; the hash is in the build's version string, which the export logs print | the synth32 export |
| `D:/temp/tianwen-scratch/bh-bin14` | 10.1.0 built from main at "Stacking workbench W1: eight colour steps as operations, their verbs calling them" (#2472) | the plan names it; no file beside it | every plate as trained, the planted rows, the teacher's plates, the held-out stacks and plates |
| `D:/temp/tianwen-scratch/bh-bin15` | 10.1.0 built from main at "Star remover: real pairs, an export of a master's own cells against its starless plate, each with its loss mask" (#2509) | `BUILD.txt` beside it holds the commit | the teacher's real-tile export (teach1) |
| `D:/temp/tianwen-scratch/bin-floor5` | 10.1.0 from "Merge remote-tracking branch 'origin/main' into fix/dig-fill-level-gate" of 2026-11-19, on the branch of #2263 (not its squash on main; the hash is in the build's version string) | the build's version string; on GitHub (checked 2026-12-03), no note beside it | protect-cores in the chain rows |
| `C:/temp/e2/sr-cli` | 9.0.0 from "feat(training): R2n pre-registered, a U-Net four levels deep (`--levels`, `--max-ch`)", on the branch of #1660 (not its squash on main; the hash is in the build's version string), built 2026-10-18 | the build's version string; on GitHub (checked 2026-12-03), no note beside it | `image sources` inside `score_whole.py`'s source check |

**A build newer than these does more around the model.** For a plate as trained, `image remove-stars` needs `--no-giant-step` (since
2026-12-22 the giant stars are taken out by measurement first), `--no-protect-cores`, `--no-fill-digs` and `--keep-overshoot`.

The trainer, the exporter and the scorers are Python. Locally they run in the environment of
`training/requirements.txt`; on Azure Batch `training/azure/batch/task.sh` pins torch 2.5.1 with CUDA 12.4 and leaves
numpy and scipy unpinned.

## 1. The archive

- **Roots read by the bake** (`bake-provenance.json`): `D:/Astro-Organized/{lights,flats,calibration}` and
  `D:/Astro-Unsorted`. `D:/Astro-Pics` is no bake root. Curation into Organized is `.claude/skills/curate-session`.
- **The training's sessions** are `training/star-removal/synth-sessions.txt` (138; `export-synth.ps1` refuses any other
  count). R7's training list is its own (below).
- **What keeps it:** a removable disk, F:, holds disaster copies of D:'s masters under the same paths, made from
  2026-11-23. It was not attached on 2026-12-03, so which of this chain's folders it holds was not checked.
- **Hazard for a re-bake:** four of the 138 sessions (Vela SNR P1, P2, P3 of 2024-02-03 and P6 of 2024-02-10) were
  baked from `D:/Astro-Unsorted`, which was pruned after 2026-11-04, and are not in Organized. A re-bake drops them unless
  they are filed first from `D:/Astro-Pics/2024/Vela SNR 2024`.

## 2. The bake (`D:/Astro-Dataset/2026-10-12-full`)

- **What it holds:** `session-masters/` (201 masters, 34 GB), `tiles/` with `tiles-manifest.jsonl`, `masters/`,
  `stats/`, `test-sessions.txt`. Its `--split-from` was the bake of 2026-09-29.
- **Build:** `bake-provenance.json` names the commit of "docs(training): R2g's read, every prediction holds; the length past the cap went to the bright stars" (#1338, on main), Lanczos3Clamped, `--site` and
  `--split-from`.
- **Not recorded any more:** the `parameters` file the provenance names (a `dataset-parameters.json` outside the repo)
  no longer exists, and the bake's own stdout and stderr logs are gone. The repo's `dataset-parameters.json` changed
  twice after this bake, so HEAD's is not the bake's. **The bake folder itself is the record to keep.**

## 3. The starless plates (`D:/Astro-Dataset/2026-10-12-full/starless`, 43 GB)

- **What reads it:** synth32's export (its `export.recipe` names this root). Built 2026-10-13 and 14 by the classical
  builder (`tianwen dataset starless-plates`).
- **Not recorded:** the builder's build and options; there is no provenance file in this root.
- **Not rebuildable to the byte:** today's builder differs (the guard of #1867, the refill of #2449), so a rebuild gives
  other plates and synth32 could not be re-exported to the byte.
- **The other roots beside it** are not R7's: `starless-1867` (43 GB) and `starless-2449` (30 GB, with a
  `provenance.jsonl`).

## 4. The synthetic export (`D:/temp/tianwen-scratch/r3-train-synth32`, 22 GB)

- **Recorded:** made 2026-11-22 by `retrain/data-chain/night-synth32.ps1`, which runs the repo's `export-synth.ps1`
  (byte-identical to the frozen copy that ran) with bh-bin12, the 138 sessions and the starless root above. The
  recipe, as `export.recipe` records it:

  ```
  -BetaDraw 0.3,1.3,6,3 -FaintStars 3,1
  -Extra --saturated-own-share,--saturated-measured,--halo-over-plate,--noise-as-recorded
  ```

  The chunk logs (`export-synth32-*.log`) are beside it.
- **Missing beside it:** the `RECIPE.md` and `MANIFEST.sha256.tsv` that the synth13 to synth20 exports carry.

## 5. The teacher chain (the extra cache's answers)

1. **The ten members' ONNX** under `C:/temp/tianwen-scratch/f2-logs-master/score-<model>/`: R4h's, R4j's, R4m's and R4l's
   two seeds each, R3v's seed 1 and R3s's seed 1. Each is the output of its own arm's chain.
2. **The teacher's plates**, in `E:/tianwen-scratch/h4/teacher-med/plates` (14 GB, 113 sessions):
   - made by `retrain/teacher/teacher-plates8.sh` through `restart-generator8.ps1` with bh-bin14;
   - each member as trained on the bake's session masters, combined by `teacher_combine.py` with `rules4.txt`
     (`med --off med`), then `image fill-digs`;
   - **E: is removable**;
   - the members' own plates were deleted once combined;
   - how the side files (`_plate.profile.json`, `.stars.csv`, `.subtracted.fits.gz`) were copied beside the plates is
     not recorded;
   - the combiner that ran (`retrain/teacher/teacher_combine.py`) differs from the repo's, which later added
     absent-ring handling.
3. **The real-tile export teach1** (`D:/temp/tianwen-scratch/r3-train-teach1/teach1`, 5.0 GB):
   - recorded: `retrain/teacher/r5-export.ps1`, with bh-bin15;
   - the line: `dataset degrade --mode stars --background real --cells 40 --draws 1 --seed 1`, plates the teacher's.
4. **The cache r2-teach1** (`D:/temp/tianwen-scratch/r2-teach1`, 25 GB):
   - recorded: `retrain/teacher/r5-prepare.ps1`, with R4h's frozen trainer;
   - session lists: `teacher/train.txt` (105) and `val.txt` (8);
   - the log is `C:/temp/e2/h4/prepare-cache.log`.

## 6. The training caches

- **r2-synth32** (`D:/temp/tianwen-scratch/r2-synth32`, 28 GB):
  - recorded in `retrain/data-chain/night-synth32-train.ps1`, run in R4h's frozen trainer:

    ```
    python n2n_smoke.py --prepare --root D:/temp/tianwen-scratch/r3-train-synth32/synth32 --cache D:/temp/tianwen-scratch/r2-synth32 --train-from-list arms/r2-train.txt --val-from-list arms/r2-val.txt --cells-per-session 40 --val-cells-per-session 40
    ```

  - the script then uploaded it to the blob folder `r2-synth32/cache`;
  - the scoring reads this cache too (the ONNX export and the take without colour).
- **r2-synth32m, R7's main cache** (`D:/temp/tianwen-scratch/r2-synth32m`, 29 GB), prepared 2026-12-01:
  - **its command line was not recorded** (`C:/temp/e2/r7/prepare.log` holds the output only);
  - the line below is R6's with R7's two changes. It is inferred, and confirmed against every field the cache's
    `meta.json` records: 5,000 training and 320 validation cells (40 a session), the 125 training and 8 validation
    sessions equal to `r7-train.txt` and `arms/r2-val.txt`, 12 mono sessions, 4 injected draws, and no black-point key.

    ```
    python n2n_smoke.py --prepare --mono-as-rgb --root D:/temp/tianwen-scratch/r3-train-synth32/synth32 --cache D:/temp/tianwen-scratch/r2-synth32m --train-from-list r7-train.txt --val-from-list arms/r2-val.txt --cells-per-session 40 --val-cells-per-session 40
    ```

  - it was run in R7's trainer (`C:/temp/e2/r7-run`);
  - its training list is `retrain/r7/r7-train.txt`: R6's 113 sessions plus 12 mono ones, with the three left out named
    in `r7-train.README.txt`;
  - a copy is in the blob folder `r2-synth32m/cache`.

## 7. Training on Azure Batch

- **Launch:** `retrain/r7/r7az-launch.ps1 -Seed 0|1` calls the repo's `training/azure/launch-batch.ps1`. It refuses to
  run without the two upload markers and the registration and go files it names.
  - **The account:** the user-only file that `training/azure/common.ps1` names. It never goes into the repo, a plan or
    a PR.
  - **The trainer:** `C:/temp/e2/r7-run`, R6's frozen copy with #2612's `n2n_smoke.py` hunks.
    - No commit holds that `n2n_smoke.py`; its copy is `retrain/frozen/r7-run/n2n_smoke.py`.
    - The rest of the folder is the repo's `training/denoise` as of 2026-12-03 with these differences: it never held
      eight files the repo has (the frozen copies were built from a branch plus patches) (`crowd_weight_share.py`, `test_n2n_black_point.py`, `test_n2n_crowd_weight.py`,
      `test_n2n_flux.py`, `test_n2n_grey_share.py`, `test_n2n_init_from.py`, `test_n2n_mono_as_rgb.py`,
      `test_n2n_save_best.py`); its `test_n2n_extra_cache.py` is the older one (no `ExtraRowsMaskAlone`); and it holds
      `FROZEN-AT.txt`, `CHECK-*.txt` (the evidence for the frozen copy) and `low-beta-sessions.txt`.
    - `restore-scratch.ps1` rebuilds the folder: it skips those eight files and takes the other differing files from
      `retrain/frozen/r7-run/`.
- **The trainer's command line**, from each run's own log (the cache and extra-cache paths are the Batch node's):

  ```
  n2n_smoke.py --train --cache <main cache> --synthetic --loss l2 --upsample --cond-map --band-loss 3 --band-scales 2,4 4,8 --base 32 --schedule plateau --steps 480000 --val-every 500 --patience 24 --max-decays 4 --min-improve 0.001 --gate-every 0 --seed <s> --out r7b_synth32twgm_s<s>.pt --checkpoint-every 2000 --resume --extra-cache <teach1 cache> --levels 4 --max-ch 384 --base 48 --clip-grad 8 --save-best --schedule-on main --grey-share 0.33
  ```

- **The weights:** `C:/temp/e2/r7/batch-peek/r7b_synth32twgm_s{0,1}{,.best}.pt` (4 x 62 MB); copies in
  `D:/temp/tianwen-scratch/r2-synth32/`. The logs: `C:/temp/e2/r7baz{0,1}-batch/r7baz*.log`.
- **The stall rule** (`retrain/r7/stall_rule.py`) reads the log's **window** column, not the held-out column:
  - the medians are taken from step 30,000 to the first halving, and over the next 60,000 steps;
  - "trained" when their ratio is under 0.60, with the new bests after the halving counted;
  - read this way it reproduces R6's recorded figures on both R6 seeds exactly; the held-out column gives other
    medians.

## 8. The ONNX export

- **Where it runs:** step 1 of `retrain/scoring/r4h1-step.sh`, in R4h's frozen trainer (`C:/temp/e2/r4hi-run`).
  - Its `n2n_export.py` is the repo's.
  - It imports that folder's `n2n_smoke.py`, which no commit holds; its copy is
    `retrain/frozen/r4hi-run/n2n_smoke.py`.
- **The command:**

  ```
  python n2n_export.py --cache D:/temp/tianwen-scratch/r2-synth32 --ckpt <model>.pt --eval D:/temp/tianwen-scratch/r2-synth32 --out <logs> --name <model>.onnx
  ```

  It writes into `C:/temp/tianwen-scratch/f2-logs-master/score-<model>/` (the ONNX, the contract and the export's
  JSON). The contract check expects `stretchBlackPointSigma` none.

## 9. Scoring

- **The drivers:** `retrain/scoring/r7-score.ps1` runs `r4h1-step.sh` for each model, then `r4j-plant.sh` and
  `r4j-plant-stamps.sh`. They use:
  - bh-bin14 for the plates;
  - bin-floor5 for protect-cores (`pcs-run.sh`, `pcs_check.py`) and floor5's rows (`floor5-chain.sh`);
  - `score_whole.py` (the copy frozen at R3f's registration, `retrain/frozen/r3g-src`), which calls sr-cli;
  - `nebula_rows.py` (frozen, `retrain/frozen/explore-reg`) and the frozen `nebula_stars_row.py`.
- **The scorecard config:** `C:/temp/tianwen-scratch/whole-blend3-scorecard.json`. It is the tracked
  `training/star-removal/f2-scorecard.master-stretch.json` plus the `gaia` and `judge` paths and `glow_threshold` values.
  The thresholds came from `glow_ring.py --derive-threshold`, whose run was not recorded.
- **The scoring masters:**
  - `C:/temp/startnet2/Andromeda_Galaxy-RGB-session_1.fits` and `Sag_Triplet_OIII-RGB-session_1.fits`: their origin
    outside the bake was not traced;
  - `C:/temp/tianwen-scratch/synthetic-clusters/tarantula.fits`: despite the folder's name, a real master, whose
    stacking was not recorded.
- **Inputs with no recorded command:**
  - `D:/temp/tianwen-scratch/pcg-masters` (the solved copies protect-cores reads);
  - `D:/temp/tianwen-scratch/astapdb/*-gaia.csv` (from `tianwen solve --export-gaia` on ASTAP's D50; the method is in
    the plan);
  - `D:/temp/tianwen-scratch/plant-neb2` (16 GB, the planted frames). The repo's `plant_stars.py --stamp`, seeds 1 to
    3, made them on the Sag master with the judge's plate; the method is in the plan.
- **The judge's plates:**
  - `C:/temp/tianwen-scratch/f2-whole-master/w-sxt`, and the `sxt` files in plant-neb2, `h4-review` and the held-out
    plate folders;
  - made by StarXTerminator, which needs RC-Astro's licensed install;
  - its version is not recorded beside them.
- **Older baselines read beside each model:** `w-r4d_synth29_s0`, `w-r4h_synth32_s{0,1}`, `w-T6` (the teacher) and
  `w-builder`.
- **Plate folders:** `r4h1-step.sh` links each new plate folder in `C:/temp/tianwen-scratch/f2-whole-master` to
  `D:/temp/tianwen-scratch/f2-whole-master-d` by a junction (about 8 GB a scored model). Copying the C: folder does not
  copy the plates.
- **Live repo scripts the drivers call:** `whole_floor.py`, `judge_band_rows.py`,
  `bright_star_list.tsv`, `gaia_bp_by_level.py`, `nebula_stars_row.py` (in the reported rows), `sxt_compact_clusters.py`,
  `lmc-clusters.csv`, `cluster_models_band.py`, `heldout_cues.py`. A later edit to one of them changes the score. The planted-star read is no script: it is `tianwen dataset starless-check planted --set <file>` (#2742; the set file names a master, its plate and each seed's planted frame, plant table and plate; `PlantSet`), and `plant_read.py` is frozen under `retrain/frozen/r16-score/`. The bright-star dig read is no script either: it is `tianwen dataset starless-check dig --set <file>` (the set names the masters, each arm's plates and the watched stars; `DigSet`; `training/star-removal/dig-heldout-set.json` is the held-out one), and `dig_read.py` is frozen under `retrain/frozen/dig/`.

## 10. The reported rows

- **The reported list:** `retrain/scoring/r5a-reported.sh`.
  - Its route A scenes are in `D:/temp/tianwen-scratch/nograin` (1.3 GB). They came from the build 10.1.0 at
    main at "Star remover: R4k's mask count inside the trainer's 16 px rim, counted (41,700 stars)" (#2540); the build's folder and the command were not recorded.
- **The three more Lagoon masters:** `retrain/r7/r7_other_lagoons.py`, rebuilt from R6's log, with the review
  scripts in `retrain/review/`. Its frames and plates are in `D:/temp/tianwen-scratch/h4-review` (32 GB).
- **The take without colour:** the repo's `heldout_cues.py`, on the cache r2-synth32.
- **Where the outputs are:** `C:/temp/e2/r7/read-r7.md`. The plan's R7 read holds the rows themselves.

## 11. The held-out masters

- **Stacked with bh-bin14** from the owner's E: nights, which are read only. The copies made for stacking were deleted.
  - **NGC 1365, the Helix and the LMC:** by `retrain/heldout/stack-night.ps1`, into `D:/temp/tianwen-scratch/
    stack-ngc1365-1017` and `stack-helix-lmc-0910-0912`.
  - **The Sculptor** (`D:/temp/tianwen-scratch/sculptor-2026-10-17-dark`): its command is in `command.txt` beside the
    master. Where its input folder `sculptor-1017-src` was copied from is not recorded.
- **Plates:** in `D:/temp/tianwen-scratch/sculptor-plates` and `newmasters-plates/<master>/`, the judge's
  `sxt.fits` included. R7's read of them is `retrain/r7/r7_heldout.py`.

## At risk, worst first

| item | why | what keeps it |
|---|---|---|
| The starless root (43 GB) | Builder build and options unrecorded; today's builder differs, so synth32 cannot be re-exported to the byte | D: only; no other copy known |
| The judge's plates | Need the licensed StarXTerminator; its version is unrecorded | D: and C: only; no other copy known |
| plant-neb2's planted frames (16 GB) | Exact command lines unrecorded (the method is in the plan) | D: only; no other copy known |
| The teacher's plates (14 GB) | On removable E:; the side-file copy is unrecorded; the members' plates are deleted; the combiner that ran differs from the repo's | The cache r2-teach1 on D: and in the blob folder `r2-teach1/cache` is the thing to keep |
| Scorecard inputs | pcg-masters, the Gaia CSVs, the glow thresholds, the Tarantula master's stacking and the startnet2 masters' origin: no recorded command | C: and D: only |
| The bake's own record | Its parameters file and logs are gone; the repo's `dataset-parameters.json` changed after it | The bake folder on D:; F:'s copies of masters, not checked (F: not attached on 2026-12-03) |
| The Vela SNR sessions | Four of the 138 live only in the pruned `D:/Astro-Unsorted` | File them from `D:/Astro-Pics/2024/Vela SNR 2024` before a re-bake |
| r2-synth32m (29 GB) | Prepare command not recorded (inferred and confirmed above) | D: and the blob folder `r2-synth32m/cache` |
| bin-floor5 and sr-cli | No note beside them | Their commits are on GitHub; rebuild by publishing the commit |
| The frozen trainers | No commit holds their `n2n_smoke.py` | Copied into `retrain/frozen/` (2026-12-03) |
| Smaller | `r7-run/FROZEN-AT.txt` was not updated for R7 (the plan and `r7-check.sh` record the step); numpy and scipy unpinned on Batch | |
