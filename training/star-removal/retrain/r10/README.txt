R10, R9c fine-tuned on training data that teaches the known faults out (#2674, registered and launched 2026-12-07 at
the owner's word). The plan: docs/plans/star-remover-training.md, "R10: the known faults taught in the training truth".

The four scripts here are the ones that run, copied from C:/temp/e2/r10/ (data.ps1 and run.ps1 as launched; chain.ps1 and
cells_in_root.py are the 21:09 versions made after the launch, which the first run's refusal called for):

1. data.ps1 runs chain.ps1 for the arm and then the control, one after the other so the two exports never share the CPU.
2. chain.ps1 builds one variant's two caches: synth32's 138 sessions by ../../export-synth.ps1 (byte for byte the copy it
   ran as C:/temp/e2/r10/export-synth.ps1, over ../../synth-sessions.txt), R8's nine by R8's export line, one synthetic
   root as ../r8/chain.ps1's step 3 joins them, the teacher's 113 real pairs, and the two prepares by R9c's lines with
   the nucleus cells added (--exclude-cells / --extra-cells). The nucleus lists it reads from C:/temp/e2/r10/nuclei are
   ../nuclei/*.tsv byte for byte. Each prepare gets the listed cells its own root holds (cells_in_root.py, the count
   pinned: 75 synthetic, 26 teacher). The first run handed both the joined store and R8 lists and the synthetic prepare
   refused it: the store list also covers sessions no export holds (M33 2021-12-29, Leo Triplet 2022-03-26), and one 10P
   and one Centaurus A edge tile are in neither root (the kept-nuclei investigator's chain, ../nuclei/chain.ps1, counted
   77 and 28 cells; less those two, 75 and 26 are kept). cells_in_root.py is the fourth script, called by chain.ps1.
   The prepares predate the well-covered key, so the chain writes
   "stretch_well_covered": true into each cache's meta.json after checking the black point (40) is there.
     arm: --giant-stars 0.1 --burnt-cores 0.35 --keep-nuclei <list> --extra-cells <cells> --stretch-well-covered
          --black-point-sigma 40 (the giants and burnt cores on the synthetic exports only)
     ctl: the same build and cells, only --extra-cells <cells> --stretch-well-covered --black-point-sigma 40
3. run.ps1 waits for each variant's caches and trains R9c's line (../r9c/run.ps1) through the shared GPU lock, in R9c's
   frozen trainer (../frozen/r9a-run), with the caches and the starting weights changed:
     r10_s0 from R9c's seed 0 and r10_s1 from R9c's seed 1 on the arm's caches; r10ctl_s0 from R9c's seed 0 on the
     control's. R10's line has --gate-every 0, so the trainer's gate and plateau name clash (#2677) cannot reach it.

The binaries: the star-remover-r10-compose branch's Release TianWen.Cli, frozen at D:/temp/tianwen-scratch/r10/bin with
its commit in HEAD.txt (the merge "Merge the denoiser branch (#2652) into R10"), exported the arm's 138 synthetic
sessions. Every later step (R8's nine, the teacher, both prepares, the whole control) runs bin-fix, the denoiser branch
with the nucleus-disc fix, at the owner's choice of the same evening (#2674's amendment): the arm's chain was stopped at a
step boundary and resumed by resume-with-fix.ps1. review-compare.ps1 and review_compare.py measured what the switch
changes: the synthetic data not at all, the teacher's nucleus-cell masks in 13 of 26 cells.

Paths come from the settings file (training/README.md, "Converting a script"), as in ../r7/ and ../r9c/.
