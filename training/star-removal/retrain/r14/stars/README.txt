R14's bright stars as they look (docs/plans/star-remover-training.md, "R14: bright stars as they look"): the measurements the
options were sized from, and the smoke that checked them. Paths are this machine's scratch, as in ../../r7/ to ../../r13/.

chroma.py          the chromatic aureole's shifts, from the master rings of the two listed saturated stars on TRAINING
                   sessions (Antares 2024-05-28, lambda Cen 2026-02-20); no held-out star, no StarXTerminator plate.
spike_probe.py     a master's brightest stars' ring residual at 2-, 4- and 6-fold symmetry (what the spikes are).
spike_cat.py       StarSpikeDraw.Measure's reading again in Python on a session's catalogued saturated stars, with a minimum
                   top and (fifth argument) the distance under which a row is a star already read: on Running Chicken
                   2026-02-20 the first 25 by amplitude agree 0.65, the 4 px tops 0.82 at 0.6 degrees with lambda Cen read
                   three times, and 0.74 with each star read once (the C# build: 23 stars at 0.59, so none drawn).
                   python spike_cat.py <master.fits> <plate.stars.csv> 4 400 32
r14-stars-export.ps1  one session (Running Chicken 2026-02-20) with R13's recipe through the worktree's own Release build (or
                   -Bin, main's build for the identity check), at below-normal priority; -More adds R14's options,
                   -GiantShare and -ReflectionShare the look's shares.
same_as_r13.py     an export of one session against a reference export of it, every tile and every row of its three
                   manifests: with the R14 options off, 400 of 400 tiles and every row identical to R13's own export, and
                   after the merge of main (the synthetic galaxies, #2697) to main's own build's.
sheet.py           the smoke's 1:1 sheet: draws with a giant or spiked stars, input | truth | taken, and the rings round each
                   giant.
