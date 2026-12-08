R12 (#2687): R11 arm b's data with the M45 synthetic, a giant only inside the reflection nebula it lights, the truth keeping
the nebula (--giant-stars 0 --reflection-nebulae 0.1), and the nucleus cells at their own share again. Started on the
owner's word after R11's read ("Do what you have to", 2026-12-09). The plan: docs/plans/star-remover-training.md,
"Reflection nebulae".

The scripts here are the ones that run, copied from C:/temp/e2/r12/:

1. chain.ps1 builds the synthetic cache: the 138 sessions through ./export-synth.ps1 (R11's copy), R8's nine, one root and
   the prepare with the root's 75 nucleus cells, then the stretch keys in meta.json. The teacher's cache is R11's
   (D:/temp/tianwen-scratch/r2-teach1r11).
2. run.ps1 waits for the cache and trains R9c's line in R11's frozen trainer without --oversample-cells: r12_s0 and r12_s1
   from R9c's seeds 0 and 1, through C:/temp/e2/gpu-run.ps1.
3. score/: R11's scoring through R12's binary (to come with the read).

The binary: the star-remover-m45 branch's Release TianWen.Cli, frozen at D:/temp/tianwen-scratch/r12/bin with its commit
in HEAD.txt. Paths are this machine's scratch, as in ../r7/ to ../r11/.
