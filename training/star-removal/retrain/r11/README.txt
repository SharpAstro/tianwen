R11, the last round of the owner's goal of 2026-12-08 (the star remover's known faults fixed in a model that ships): R9c
fine-tuned on training data that keeps R10's two fixes that held and changes one thing for each fault that failed. The
registration is its issue; the plan: docs/plans/star-remover-training.md, "R11".

The scripts here are the ones that run, copied from C:/temp/e2/r11/:

1. proof.ps1 and proof_read.py: the composed export (arm a's switches, the giants and burnt cores at full share) on R10's
   three proof sessions, read before registration: every row at the 1e-5 quantile over the well-covered area, the giants'
   tops and where they stand, a sheet of the giants on the most nebula.
2. data.ps1 runs chain.ps1 for arm a and then arm b, one after the other so the two exports never share the CPU.
3. chain.ps1 builds one arm's caches, R10's chain (../r10/chain.ps1) with:
     both arms: --stretch-well-covered --black-point-quantile 1e-5 (R10's --black-point-sigma 40 took the Tarantula's
                peaks), --burnt-cores 0.35 and --keep-nuclei with their cells on the synthetic side, --keep-nuclei on the
                teacher's real pairs, as R10;
     arm a:     also --giant-stars 0.1 --giant-aureole 1.0,1.8,0.001,0.02 --giant-on-nebula;
     arm b:     no giants; its teacher cache is arm a's (real pairs draw no giant).
   The frozen prepares predate the quantile and the well-covered key, so the chain writes both into each cache's meta
   after checking every export row says them and none a depth. The 138 go through ./export-synth.ps1: the script R10 ran
   (../../export-synth.ps1, run from C:/temp/e2/r10) with one parameter more, -GiantAureole, because -Extra splits a value
   on its commas (R11's first start refused for that). It reuses R10's cells_in_root.py (../r10/) and
   C:/temp/e2/r10/nuclei (../nuclei/*.tsv byte for byte).
4. run.ps1 waits for each arm's caches and trains R9c's line (../r9c/run.ps1) in R11's frozen trainer (../frozen/r11-run:
   R9c's plus --oversample-cells and nothing else), from R9c's seeds 0 and 1, the caches and the starting weights changed,
   and --oversample-cells <the root's nucleus cells> --oversample-factor 4: r11a_s0, r11a_s1, r11b_s0, r11b_s1.
5. score/: the registered scoring, R10's chain (../r10/score/) through R11's binary, waiting for the four runs first.

The binary: the star-remover-r11 branch's Release TianWen.Cli, frozen at D:/temp/tianwen-scratch/r11/bin with its commit
in HEAD.txt. Paths come from the settings file (training/README.md, "Converting a script"), as in ../r7/ to ../r10/. The first data start (11:31 on 2026-12-08) ran an
earlier binary whose giant fell back to its first valid try and kept off the burnt core only; it was stopped after its
first sessions, they were deleted, and the data exported again with the branch's rule (the review of PR #2685).

6. guards/read_guards.py: the guard table of R11's read (#2684), read from the rows R10's table was; it re-reads R10's own
   files first, and every figure R10 posted comes back, so each row's source is checked.
