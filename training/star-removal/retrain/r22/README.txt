R22 half's seed 0, the star remover that ships as src/TianWen.AI.Imaging/models/tianwen_starremover_r22h_s0.onnx, and how
it was made. The plan: docs/plans/star-remover-training.md, "Shipping R22 half's seed 0 as TianWen's own star remover";
the registrations and reads: R14 #2698, R18 #2743, R19 #2764, R21 #2767, R22 #2769.

What it is: R14's seed 0 (C:/temp/e2/r14/r14_s0.pt, made by ../r14/), fine-tuned for 6,000 steps with the catalogue as
input planes, on R21's synthetic cache with half of omega Cen 2026-02-20's draws and R18's teacher cache less omega Cen.

1. R14's seed 0, its start: R9c's seed 0 (../r9c/) trained on for 30,000 steps (cosine, lr 5e-5) by R14's frozen trainer
   (C:/temp/e2/r14-run, ../r14/trainer-FROZEN-AT.txt) with R9c's line word for word plus #2700's switches:
   --extra-loss-mask --extra-keep (C:/temp/tianwen-scratch/r14-teach-masks/teach1r11-r14.keep.u8),
   --undershoot-weight 3e-5 and --coarse-loss 3 (R9c's --ground-weight 3 --ground-sigma 5 kept). Its caches: the synthetic
   C:/temp/tianwen-scratch/r2-synth32r14 (exported by R14's frozen binary, ../r14/chain.ps1 and export-synth.ps1) and R11's
   teacher cache D:/temp/tianwen-scratch/r2-teach1r11 as the extra cache. The run: ../r14/run.ps1.
2. The trainer for R22: R16's frozen copy, D:/temp/tianwen-scratch/r16/test/trainer/denoise (trainer-FROZEN-AT.txt beside
   this file: main at PR #2716's catalogue trainer, training/denoise and teacher_masks.py copied 2026-12-12).
3. The synthetic cache, D:/temp/tianwen-scratch/r21/cache-half (757 cells): ../r21/chain.ps1 step 1, the trainer's
   --prepare --mono-as-rgb on R19's synthetic root (r19/root-tea) with ../r21/sessions-half.txt, --cells-per-session 40,
   --exclude-cells ../r21/exclude-half.tsv and --extra-cells r19/nucleus-cells-root-tea.tsv (../r19/). The lists are
   ../r21/make_lists.py's: omega Cen keeps 20 of its 40 cells (../r21/omega-half-kept.tsv, random.Random("r21-half")).
   ../r21/verify_caches.py checks every cell against R19's cache to the byte. R19's root (../r19/chain.ps1 step 2) is
   R17's synthetic root (R16's export folders, the Running Chicken from R17's spikes export) plus omega Cen 2026-02-20
   exported under R16's recipe by R18's frozen binary (D:/temp/tianwen-scratch/r18/bin).
4. The teacher cache and its mask: chain.ps1 step 1 beside this file. R18's teacher root (D:/temp/tianwen-scratch/r18/teach,
   made by ../r18/chain.ps1, whose header lists its steps and proofs) packed again by R16's frozen trainer with R18's
   prepare line on teacher-sessions.txt (R18's 15 less omega Cen: 14 sessions, 579 cells), and its mask by R18's frozen
   verb as mask.command.txt states. verify_teach.py checks the cache and the mask against R18's, cell for cell, to the
   byte. The training caches hold no real mono session; mono is taught by --grey-share 0.33 alone (a third of each
   synthetic batch shown as a mono frame is run).
5. The run: chain.ps1 step 3, seed 0 on cache-half (r22h_s0), about 40 minutes on the GTX 1070 through the GPU lock:
   R9c's and R14's line, then --steps 6000 --catalogue --catalogue-blank 0.2 --catalogue-lr 1e-3 --grey-share 0.33
   --extra-loss-mask, --cache r21/cache-half --extra-cache r22/cache-teach --extra-keep r22/teach.keep.u8, --seed 0
   --init-from C:/temp/e2/r14/r14_s0.pt. The weights that ship are the run's last step (r22h_s0.pt).
6. The export: R22's scorer (r22/score/r22-score.ps1, step 1), n2n_export.py in R16's frozen copy against the cache it
   trained on:
     python n2n_export.py --cache D:/temp/tianwen-scratch/r21/cache-half --ckpt r22h_s0.pt --eval D:/temp/tianwen-scratch/r21/cache-half --out <logs> --name r22h_s0.onnx
   Its record is r22h_s0_export.json beside this file: opset 17, a 256 px tile, 15,436,371 parameters, the ONNX against
   the checkpoint on eight cells to at most 4.8e-7, and the catalogue verified (the planes move the output by up to
   0.099, against a floor of 0.001). The shipped .onnx is that export byte for byte (SHA-256
   2e1aafa23b4968818cea07efebefeec5caaeb2e883dd23de65e1bc5cb7a3cf8b); its contract is the export's with the model's name
   changed to the shipped file's.

The copies are the scratch files as they ran, with one change: every waiting loop of the chains (WaitFor in r18, r19,
r21 and r22's chain.ps1, and r18's wait for an export chunk to end) now also gives up at 48 hours. None named the
checkout. The scripts were LF already; some command lines, lists and records were CRLF on scratch and are LF here, as
the repo stores every text file. The scoring scripts (r22/score/) are not copied: they read the weights, they did not
make them. Paths are this machine's scratch, as in ../r7/ and ../r9c/; restore-scratch.ps1 does not map these folders.
