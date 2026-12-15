# R7's scratch drivers and frozen code, kept in the repo

What a retrain and a re-score of the star remover need, stage by stage, is in
[`docs/architecture/star-remover-retrain.md`](../../../docs/architecture/star-remover-retrain.md). This folder holds the
code side of it: every script R7's training data, training, scoring and read ran from scratch folders outside the repo
(`C:/temp/e2`, `C:/temp/tianwen-scratch`), copied here on 2026-12-03 so that losing those folders loses no code.

**The copies are the scratch files as they ran, with five changes and nothing else** (R8's and R9c's, added
2026-12-07, too: `r8/chain.ps1` is the one of them that named the checkout or waited):
- **The checkout's path is a variable.** Where a script named the tianwen checkout by its home-directory path, it now
  reads `TIANWEN_REPO` (bash `${TIANWEN_REPO:?...}`, Python `os.environ["TIANWEN_REPO"]`, PowerShell
  `$env:TIANWEN_REPO`). Set it to the checkout's root before running any of them.
- **`r7/r7_heldout.py` writes its sheets to `R7_SHEETS`.** It defaults to `C:/temp/e2/r7/r7-heldout`; the run of
  2026-12-03 wrote them to the session's scratchpad.
- **Every waiting loop has a deadline.** `scoring/plant-run.sh` (3 hours), `data-chain/night-synth32-train.ps1`,
  `teacher/r5-export.ps1` and `r5-prepare.ps1` (48 hours each), `scoring/r7-score.ps1` (72 hours) and
  `teacher/restart-generator8.ps1` (6 hours), and `r8/chain.ps1`'s wait for its bake (48 hours, added 2026-12-07),
  used to end only on their marker, a stop file or the watched pid dying;
  each now also gives up (logging or throwing) at its deadline. `data-chain/night-synth32-train.ps1` reads
  `training/azure/upload-cache.ps1` from `$env:TIANWEN_REPO` (it called a scratch git worktree), and
  `data-chain/r4haz-launch.ps1` calls `training/azure/launch-batch.ps1` from it likewise.
- **Line endings are LF.** `teacher/train.txt` and `teacher/val.txt` were CRLF.
- **Their folders come from the settings file** (#2778, `training/denoise/machine-paths.example.json`). Every drive path in the
  copies of `r7/`, `r8/`, `r9c/`, `r10/` to `r14/`, `r18/`, `r19/`, `r21/`, `r22/`, `scoring/`, `review/`, `teacher/`, `data-chain/`, `heldout/`, `m45syn/` and `nuclei/` is now a key:
  `C:/temp/e2` is `experiments`, `C:/temp/tianwen-scratch` is `scratch`, `D:/temp/tianwen-scratch` is `rounds`,
  `E:/tianwen-scratch` is `fast_scratch`, `D:/Astro-Dataset` is `datasets`, `D:/Astro-Organized` is `archive`, the StarNet masters are
  `starnet`. The suffix of every path is as it was, and a script that calls another at its scratch path still calls it there,
  under the key's folder. The reader is found from the script's own folder; a copy run from a scratch folder finds it through
  `TIANWEN_REPO` (bash and Python try the script's folder first and then `TIANWEN_REPO`; the PowerShell drivers use
  `TIANWEN_REPO` when it is set; the scripts that already needed `TIANWEN_REPO` use it alone; the PowerShell and Python scripts of `r10/` to `r14/`, `r18/`, `r19/`, `r21/` and `r22/` that did not honour it look
  from their own folder alone, and their bash scripts go through `$TW` as they always did). A parameter default of
  `heldout/stack-night.ps1` (`-Dark`, `-Bias`) can only look from the script's folder: give both in a copy run elsewhere.
  The free-space guards name the drive of the root they guard (`(Get-PSDrive ((& $MachinePaths rounds).Substring(0, 1)))`, and
  `${FAST_SCRATCH%%/*}` in `teacher/teacher-plates8.sh`) and say it in their messages. `tools/drive-path-proof/proof.py` checks
  each script against `origin/main`: with the keys' values of 2026-12-15 every path is its old literal.

**The scripts still call each other at their scratch paths** (for example `r7-score.ps1` runs
`C:/temp/e2/explore/r4h1-step.sh`), and they read and write the scratch data roots (`D:/temp/tianwen-scratch`,
`C:/temp/tianwen-scratch`) as documented defaults. To run them, put them back first:

```
pwsh -NoProfile -File training/star-removal/retrain/restore-scratch.ps1            # dry run: what would be copied
pwsh -NoProfile -File training/star-removal/retrain/restore-scratch.ps1 -Apply     # copy; a file that differs is kept
```

`restore-scratch.ps1` puts back the files of 2026-12-03 only: R8's and R9c's (`r8/`, `r9c/`, `frozen/r9a-run/`, added
2026-12-07) and R14's to R22's (`r14/`'s run files, `r18/`, `r19/`, `r21/`, `r22/`, added 2026-12-15, whose chains'
waits got a 48-hour deadline) are records it does not map; copy them to the scratch paths the table gives to run them.
`restore-scratch.ps1` also rebuilds the two frozen trainer folders (`C:/temp/e2/r7-run`, `C:/temp/e2/r4hi-run`) from
the repo's `training/denoise` with the frozen files (`n2n_smoke.py`, the older `test_n2n_extra_cache.py`, `FROZEN-AT.txt`,
`CHECK-*.txt`, `low-beta-sessions.txt`) over it, and puts back the files of the frozen scorer
folders that were the repo's own on 2026-12-03. It compares by hash, so a file that differs from its scratch twin only
in line endings shows as "kept".
Since the fifth change (the folders come from the settings file) the scripts the restore maps are no longer the bytes of
2026-12-03, so on a machine that restored them before, the hash compare shows every converted one as `DIFFERS, kept`
(`-Overwrite` replaces them, and a first restore on a clean machine is unaffected. The restore's own folders (`$e2`, the three `r3g-src`
folders) come from the `experiments` and `scratch` keys, so it restores to wherever the file says, which may not be `C:/temp/e2`. The
frozen trainer folders it rebuilds from `training/denoise` now hold the converted `training/denoise` scripts as well: that
is what the repo holds, and `frozen/` is not changed.

**Run the restore from a checkout of main at this folder's merge (2026-12-03).** It takes the repo-side files (the
trainer folders' `training/denoise`, the scorer folders' unchanged files) from whatever checkout it runs in, and only
the eight-name exclusion pins the trainer folders; a later edit to one of those repo files, or a new file there, would
be copied into the "frozen" folders. `git log --diff-filter=A -- training/star-removal/retrain/README.md` names the
merge to check out.

## Where each file came from

| repo copy | scratch path | what it is |
|---|---|---|
| `scoring/r7-score.ps1` | `C:/temp/e2/r7/r7-score.ps1` | R7's registered scoring: each model through `r4h1-step.sh`, then the planted rows |
| `scoring/r4h1-step.sh` | `C:/temp/e2/explore/r4h1-step.sh` | One model: ONNX export with the frozen R4h trainer, the contract check, the scoring masters as trained, the rows, the chain, the bright stars, the faint stars on nebula |
| `scoring/pcs-run.sh`, `pcs_check.py`, `pc_zoom.py` | `C:/temp/e2/explore/` | The chain's protect-cores step (bin-floor5) and its look |
| `scoring/floor5-chain.sh` | `C:/temp/e2/explore/floor5-chain.sh` | The chain's floor5 dig fill and its rows (the registered chain rows) |
| `scoring/audit_bp.py` | `C:/temp/e2/explore/audit_bp.py` | The faint-star audit on the real masters |
| `scoring/arm_look.py`, `seeds_look.py` | `C:/temp/e2/explore/` | The 1:1 sheets read before any row |
| `scoring/r4j-plant.sh`, `r4j-plant-stamps.sh` | `C:/temp/e2/explore/` | The planted rows on the Lagoon master's three stamp sets, and the two-sided crowded row |
| `scoring/plant-run.sh` | `C:/temp/e2/explore/plant-run.sh` | The planted-star test's runs of 2026-11-23 (the judge and older models on the planted frames) |
| `scoring/r5a-reported.sh` | `C:/temp/e2/h4/r5a-reported.sh` | The reported rows (Gaia BP 17-19 by level, the Lagoon's real faint stars, the Tarantula's peaks, compact clusters, route A) |
| `scoring/r5-look.sh` | `C:/temp/e2/h4/r5-look.sh` | The two-seed sheets |
| `scoring/knots.py` | `C:/temp/e2/union/knots.py` | The Tarantula's peaks against the judge's, peak by peak |
| `review/mono_test2.py`, `mono_plant.py`, `true_mono_plant.py`, `neb_curve.py`, `star_take.py`, `core_cover.py` | `C:/temp/e2/h4/review/` | The three more Lagoon masters (planted stars, broad light by level) and the level curve |
| `r7/r7_other_lagoons.py` | `C:/temp/e2/r7/` | The three more Lagoon masters for R7, rebuilt from R6's log (R6's command lines were not recorded) |
| `r7/r7_heldout.py` | `C:/temp/e2/r7/` | The held-out masters (Sculptor, NGC 1365, Helix, LMC), rebuilt from the first look's own commands |
| `r7/stall_rule.py` | `C:/temp/e2/r7/` | The stall rule on a trainer log (it reads the log's WINDOW column) |
| `r7/crop_cols.py` | `C:/temp/e2/r7/` | 1:1 cuts of a sheet's columns |
| `r7/r7-train.txt`, `r7-train.README.txt` | `C:/temp/e2/r7/` | R7's training session list (R6's 113 plus 12 mono sessions) and why three were left out |
| `r7/r7az-launch.ps1`, `r7-upload.ps1`, `r7-check.sh`, `watch-r7-seeds.ps1` | `C:/temp/e2/r7/` | R7's launch on Azure Batch, the cache upload, the pre-launch check, the watcher |
| `r8/chain.ps1`, `r8/r8-train.txt` | `C:/temp/e2/r8/chain.ps1`, `C:/temp/tianwen-scratch/r8/r8-train.txt` | R8's data chain (the nine newer sessions' plates and export, one export root, the list, the r2-synth32n cache by R7's prepare line) and its 133-session list, the cache R9c was fine-tuned on |
| `r9c/README.txt`, `run.ps1`, `run-s1.ps1`, `r9c_w3f5_s0_export.json` | `C:/temp/e2/r9c/`, `C:/temp/e2/r9c-s1/run.ps1`, the export's record | How the star remover that shipped from 2026-12-07 to 2026-12-15 (R9c's seed 0) was made: its two seeds' runs (seed 1's with its control) and the export record behind the shipped .onnx. The reads the runs go on to call (`r9c_stars.py`, `r9c_where.py`, `r9cs1_*`, `r9cs1-score.ps1`, the question's drivers) are not copied: they read the weights, they did not make them |
| `r14/run.ps1`, `chain.ps1`, `export-synth.ps1`, `trainer-FROZEN-AT.txt` | `C:/temp/e2/r14/`, `C:/temp/e2/r14-run/FROZEN-AT.txt` | R14's two seeds' runs from R9c's seeds, its synthetic data chain and export, and its frozen trainer's record; R14's seed 0 is the start R22 half's seed 0 was fine-tuned from |
| `r18/` | `D:/temp/tianwen-scratch/r18/` | R18's chain (its exports through R18's frozen binary, the census, the big-star cells, the teacher root `r18/teach` and its mask), its lists and its command lines; the teacher root R22's teacher cache was packed from |
| `r19/` | `D:/temp/tianwen-scratch/r19/` | R19's chain and lists; its step 2 made the synthetic root `r19/root-tea` R21's caches were prepared from |
| `r21/` | `D:/temp/tianwen-scratch/r21/` | R21's chain, `make_lists.py`, `verify_caches.py` and its lists; its step 1 made `cache-half`, the synthetic cache R22 half trained on |
| `r22/README.txt`, `chain.ps1`, `verify_teach.py`, `teacher-sessions.txt`, `mask.command.txt`, `teach.keep.u8.json`, `trainer-FROZEN-AT.txt`, `r22h_s0_export.json` | `D:/temp/tianwen-scratch/r22/`, R16's frozen trainer's record, the export's record | How the star remover that ships (R22 half's seed 0) was made: the teacher cache less omega Cen and its mask, both checked to the byte, the four arms' runs, and the export record behind the shipped .onnx. R22's scoring scripts are not copied: they read the weights, they did not make them |
| `heldout/stack-night.ps1` | `C:/temp/e2/stack-e-nights/stack-night.ps1` | Stacked the held-out NGC 1365, Helix and LMC masters from E: nights (the Sculptor master's command is in `command.txt` beside it) |
| `data-chain/night-synth32.ps1` | `C:/temp/e2/night-synth32.ps1` | synth32's export (the repo's `export-synth.ps1` with bh-bin12) |
| `data-chain/night-synth32-train.ps1` | `C:/temp/e2/night-synth32-train.ps1` | The r2-synth32 cache's prepare and its checks; it then launches `r4haz-launch.ps1` |
| `data-chain/r4haz-launch.ps1` | `C:/temp/e2/r4haz-launch.ps1` | The Batch launch `night-synth32-train.ps1` ends with (R4h's control) |
| `teacher/teacher-plates8.sh`, `restart-generator8.ps1`, `rules4.txt`, `sessions.txt` | `C:/temp/e2/h4/` | The teacher's plates: ten member nets on the bake's masters, combined, then the dig fill |
| `teacher/teacher_combine.py` | `C:/temp/e2/h4/teacher_combine.py` | The combiner as it ran; the repo's `training/star-removal/teacher_combine.py` later added absent-ring handling |
| `teacher/r5-export.ps1`, `r5-prepare.ps1`, `train.txt`, `val.txt` | `C:/temp/e2/h4/` | The teacher's real-tile export (teach1) and its cache r2-teach1 |
| `frozen/r3g-src/score_whole.py` | `C:/temp/tianwen-scratch/r3g-src/training/star-removal/` | The scorer frozen at R3f's registration; differs from the repo's |
| `frozen/r3g-src/remover_check2.py`, `glow_ring.py` | `C:/temp/tianwen-scratch/r3g-src/training/star-removal/` | The frozen scorer's star and glow checks, the repo's own until their measures moved into our own code (#2693, `tianwen dataset starless-check stars` and `glow`, the same lines) |
| `frozen/explore-reg/nebula_rows.py` | `C:/temp/e2/explore/reg/` | The nebula rows as scored; differs from the repo's |
| `frozen/explore-frozen/nebula_stars_row.py` | `C:/temp/e2/explore/frozen/star-removal/` | The faint stars on nebula as `r4h1-step.sh` reads them; differs from the repo's (`r5a-reported.sh` uses the repo's) |
| `frozen/explore/plant_stars.py` | `C:/temp/e2/explore/plant_stars.py` | An older planter with no `--stamp`. NOT what made the planted frames in plant-neb2: the repo's `plant_stars.py --stamp` did (command lines not recorded) |
| `frozen/r7-run/` (`n2n_smoke.py`, `test_n2n_extra_cache.py`, `FROZEN-AT.txt`, `CHECK-*.txt`, `low-beta-sessions.txt`) | `C:/temp/e2/r7-run/` | R7's trainer: R6's frozen copy with #2612's hunks. No commit holds this file |
| `frozen/r4hi-run/` (`n2n_smoke.py`, `FROZEN-AT.txt`, `CHECK-2026-11-21.txt`, `low-beta-sessions.txt`) | `C:/temp/e2/r4hi-run/` | The trainer the ONNX export imports (R4h's frozen copy). No commit holds this file |
| `frozen/r9a-run/` (`n2n_smoke.py`, `FROZEN-AT.txt`, `check.ps1`, `CHECK-2026-12-05.txt`) | `C:/temp/e2/r9a-run/n2n_smoke.py`, `C:/temp/e2/r9a/check.ps1` | R9a to R9c's trainer: R7's frozen copy plus `--ground-weight` and `--init-from` (60 lines), checked against R7's to the bit with the switches off |
| `frozen/r16-score/plant_read.py` | `D:/temp/tianwen-scratch/r16/test/score/tools/plant_read.py` | The planted-star read as R16 to R17 ran it (byte for byte the R16 round's copy), the repo's own until #2742: its read is now `tianwen dataset starless-check planted --set <file>`, which printed every line of 43 reads on disk to the digit |
| `frozen/r16-score/r16t_plant_bins.py` | `D:/temp/tianwen-scratch/r16/test/score/r16t_plant_bins.py` | The ground and texture bins printed after the planted read, the repo's own until #2742: the verb prints them after its read block |

The R10 to R13 round copies under `retrain/r1{0,1,2,3}/score/` read `plant_read.py` from
`frozen/r16-score/plant_read.py` (the same bytes the rounds ran from `training/star-removal/plant_read.py` before #2742).
They find the repo from their own folder; `TIANWEN_REPO` names it instead, and a copy run elsewhere stops at its start
naming the file it lacks.

**Not copied, and why.**
- **The scratch files that were already the repo's own** on 2026-12-03 (`r3g-src`'s `m31_nucleus.py`,
  `profiles.py`, `gaia_remover_check.py`, and `remover_check2.py` and `glow_ring.py` until #2693, now under `frozen/`; the frozen `gaia_compact.py`, `bright_star_sheet.py` and
  `gaia_vizier.py`; `export-synth.ps1` and `synth-sessions.txt`). The restore script takes them from the repo.
- **The rest of the frozen trainer folders.** They are the repo's `training/denoise` of 2026-12-03 minus eight files the
  folders never held, since they were built from a branch plus patches (`crowd_weight_share.py`, `test_n2n_black_point.py`, `test_n2n_crowd_weight.py`, `test_n2n_flux.py`,
  `test_n2n_grey_share.py`, `test_n2n_init_from.py`, `test_n2n_mono_as_rgb.py`, `test_n2n_save_best.py`; the restore
  skips them), with the differing files kept under `frozen/`.
- **Azure's job records** (`job.json`, `task.shown.json`). They name account resources, which stay out of this public
  repo; the trainer's command line is in the plan and in each run's log.
- **Data.** Caches, plates, masters and weights stay where they are; the doc says where each lives and what keeps it.

**The checks in our own code (#2693; before it, #2688's faster Python).** The star and glow checks are `tianwen dataset
starless-check stars` and `glow`, which print the frozen scripts' lines to the digit on the scored plates (the plan's "The
scorecard's measures in our own code" has the table and the timings). A round that adopts them scores with the repo's
`score_whole.py` and a config that names `check_cli` (a build with the verb) beside `cli` (the build its plates are made
with); `--workers` caps the stars check's 25 px median (8 at most beside a training run). The Python they replace, and
#2688's source cache and strip median for it, are gone; the frozen copies stay under `frozen/r3g-src/`.
`scoring/pcs_check.py` asks protect-cores for `--core-catalogue none`, the option the scoring's binary has, and reads the
old `-pc` plates only where they exist, so the check runs; the round's own copy of it (`C:/temp/e2/explore`) is the old one
until it is copied again.

## The question drivers' text edits

`review/mono_test2.py` is copied by the R10 to R13 question drivers (`r10/score/question/r10_question.py` and its siblings under
`r11/`, `r12/`, `r13/`, including the `question-v2` ones), which replace its `OUT` and `CLI` lines with regular expressions.
Those lines are no longer one quoted literal (`OUT = machine_path("rounds") + "/h4-review"`,
`CLI = machine_path("rounds") + "/bh-bin14/tianwen.exe"`), so the drivers' expressions are `^OUT = .*$` and `^CLI = .*$` (they were
`^OUT = ".*"$` and `^CLI = ".*"$`, which match only the old quoted line). Checked in memory, writing nothing, against both the old text in
the experiments folder and this folder's converted `review/mono_test2.py`: every driver's expressions (these two, the MASTERS one
`^MASTERS = \[.*?\]\n(?=MODELS)` and the `sys.path.insert(0, HERE)` one) match exactly once in each, as before. The line a driver writes
is unchanged: a plain quoted literal with the folder of today. The copies of `mono_test2.py`, `mono_plant.py` and `true_mono_plant.py`
tracked under `r12/score/` and `r13/score/` (`question`, `question-v2`) are converted like any other script.
