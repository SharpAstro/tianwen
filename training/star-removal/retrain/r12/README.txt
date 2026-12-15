R12 (#2687): R11 arm b's data with the M45 synthetic, a giant only inside the reflection nebula it lights, the truth keeping
the nebula (--giant-stars 0 --reflection-nebulae 0.1), and the nucleus cells at their own share again. Started on the
owner's word after R11's read ("Do what you have to", 2026-12-09). The plan: docs/plans/star-remover-training.md,
"Reflection nebulae".

The scripts here are the ones that ran, copied from C:/temp/e2/r12/, with one difference: score/r12-score.ps1's wait for
the two runs carries a 96-hour deadline here (PR #2696's review), which the copy that ran did not.

1. chain.ps1 builds the synthetic cache: the 138 sessions through ./export-synth.ps1 (R11's copy), R8's nine, one root and
   the prepare with the root's 75 nucleus cells, then the stretch keys in meta.json. The teacher's cache is R11's
   (D:/temp/tianwen-scratch/r2-teach1r11).
2. run.ps1 waits for the cache and trains R9c's line in R11's frozen trainer without --oversample-cells: r12_s0 and r12_s1
   from R9c's seeds 0 and 1, through C:/temp/e2/gpu-run.ps1.
3. score/r12-score.ps1 waits for both runs, then scores through R11's binary (D:/temp/tianwen-scratch/r11/bin, so R11's
   and R9c's rows stand beside R12's unchanged): per model r12-step.sh, the plants, the held-out masters and the split's,
   the question at one and two views, then the readers (r12_faults.py, r12_bright_read.py, r12_m45.py,
   r12_owner_sheets.py). Started outside the GPU lock; it takes it once the training is done.
4. guards/read_guards.py: R11's guard table re-read for R12 beside R11's arm b (it reproduces R10's posted figures first).
5. probe/: M31's nucleus and bulge through the chain (m31_chain.py, m31_rings.py), read after the registered rows, not
   registered.

The read is on #2687 and in the plan, "R12's read".

The binary: the star-remover-m45 branch's Release TianWen.Cli, frozen at D:/temp/tianwen-scratch/r12/bin with its commit
in HEAD.txt. Paths come from the settings file (training/README.md, "Converting a script"), as in ../r7/ to ../r11/.
