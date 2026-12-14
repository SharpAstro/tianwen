R9c, the star remover that shipped from 2026-12-07 to 2026-12-15 as src/TianWen.AI.Imaging/models/tianwen_starremover_r9c_s0.onnx (its seed 0, then R22 half's seed 0 in its place, ../r22/), and
how it was made. The plan: docs/plans/star-remover-training.md, "R9c's read", "R9c's second seed" and "Shipping R9c as
TianWen's own star remover"; issues #2658 and #2664.

What it is: R7's seed 0 (r7b_synth32twgm_s0.pt, made by ../r7/), fine-tuned for 30,000 steps on R8's cache with the
drawn stars' pixels on bright truth ground weighed three times.

1. The trainer: ../frozen/r9a-run/n2n_smoke.py, R7's frozen trainer plus --ground-weight and --init-from (its
   FROZEN-AT.txt and CHECK-2026-12-05.txt).
2. The caches: C:/temp/tianwen-scratch/r2-synth32n, R8's, made by ../r8/chain.ps1 (R7's trainer copy and R7's prepare
   line on ../r8/r8-train.txt: R7's 125 sessions less the Rosette's H-alpha, plus the nine newer one-shot-colour
   sessions; eleven of the 133 are real mono sessions held as three equal channels); and D:/temp/tianwen-scratch/
   r2-teach1 as the extra cache (the teacher's real tiles, ../teacher/).
3. The run: run.ps1 (seed 0, the one that ships, 187 minutes on the GTX 1070) and run-s1.ps1 (seed 1 from R7's seed 1,
   with its control, the same run without the weight). R7's line word for word, then, last so they win:
   --schedule cosine --steps 30000 --lr 5e-5 --init-from <R7 seed>, and --ground-weight 3 --ground-sigma 5.
   The weights that ship are the run's last step (r9c_w3f5_s0.pt), not its best step.
4. The export: ../scoring/r4h1-step.sh's first step, n2n_export.py in R4h's frozen copy (../frozen/r4hi-run; its
   n2n_export.py is the same bytes as training/denoise/n2n_export.py):
     python n2n_export.py --cache D:/temp/tianwen-scratch/r2-synth32 --ckpt r9c_w3f5_s0.pt --eval D:/temp/tianwen-scratch/r2-synth32 --out <logs> --name r9c_w3f5_s0.onnx
   Its record is r9c_w3f5_s0_export.json beside this file: opset 17, a 256 px tile, 15,434,595 parameters, and the
   ONNX against the checkpoint on eight cells to at most 1.2e-7 (parity_max_abs). The shipped .onnx is that export
   byte for byte (SHA-256 c95a6bf66613dcfdb47bce55fdacea223627705587a4ee17b807c0aa621bb076); its contract is the
   export's with the model's name changed to the shipped file's.
5. The scoring: ../scoring/r7-score.ps1's chain (r4h1-step.sh, r4j-plant.sh, r4j-plant-stamps.sh) and the question's
   planting and reading scripts (../review/), as the plan's R9c entries say.

Paths are this machine's scratch, as in ../r7/. restore-scratch.ps1 rebuilds R7's and R4h's frozen trainer folders;
r9a-run is ../frozen/r9a-run/n2n_smoke.py put in a copy of C:/temp/e2/r7-run as C:/temp/e2/r9a-run.
