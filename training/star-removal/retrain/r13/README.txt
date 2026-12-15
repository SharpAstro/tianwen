R13 (#2695): R12's recipe with kept galaxy cores (--kept-cores: a galaxy-like core 2.5 to 6 PSF widths across on a
bulge in 15 % of the synthetic cells, kept in the truth), and a kept-core cell drawing no burnt core. Started on the
owner's word after R12's read ("R13: add galaxy cores", 2026-12-09). The plan: docs/plans/star-remover-training.md, "R13".

The scripts here are the ones that run, copied from C:/temp/e2/r13/, with one difference: score/r13-score.ps1's wait for
the two runs carries a 96-hour deadline here (PR #2696's review), which the copy already running did not.

1. chain.ps1 builds the synthetic cache as R12's did, with --kept-cores on both exports: the 138 sessions through
   ./export-synth.ps1 (R11's copy), R8's nine, one root and the prepare with the root's 75 nucleus cells, then the stretch
   keys in meta.json. The teacher's cache is R11's (D:/temp/tianwen-scratch/r2-teach1r11).
2. run.ps1 waits for the cache and trains R9c's line in R11's frozen trainer: r13_s0 and r13_s1 from R9c's seeds 0 and 1,
   through C:/temp/e2/gpu-run.ps1.
3. score/r13-score.ps1 waits for both runs, then scores as R12's did through R11's binary, R12's plates reused beside
   R13's in the held-out masters and the split's; the readers r13_faults.py, r13_bright_read.py, r13_m45.py and
   r13_owner_sheets.py put R12 beside R13.
4. guards/read_guards.py: R11's guard table re-read for R13 beside R12 (it reproduces R10's posted figures first; checked
   before R13's scoring with R12's models standing in for R13's, where it gives R12's four failed guards).

The binary: the star-remover-r13 branch's Release TianWen.Cli, frozen at D:/temp/tianwen-scratch/r13/bin with its commit
in HEAD.txt; its export makes a session's cells at once (#2689). Paths come from the settings file (training/README.md, "Converting a script"), as in ../r7/ to ../r12/.
