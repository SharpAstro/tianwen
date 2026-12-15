#!/bin/bash
# #2242: the product's protect-cores verb (catalogued stars left removed) on a model's as-trained plates, then the checks:
# against the old protection plates, the scorecard, the nebula rows, the 6x sheet. bash pcs-run.sh <model>...
# The frozen CLI of 2026-11-20 (floor5's build), not the checkout's Release folder: a build in the repo while a read runs
# must not change the chain. Checked that day: it writes R4d's protection plates byte for byte (Tarantula, Andromeda).
source "$(f="$(dirname "${BASH_SOURCE[0]}")/../../../denoise/machine-paths.sh"; [ -f "$f" ] || f="${TIANWEN_REPO:-}/training/denoise/machine-paths.sh"; echo "$f")"
machine_path ROUNDS rounds
machine_path SCRATCH scratch
machine_path EXPERIMENTS experiments
CLI="$ROUNDS/bin-floor5/tianwen.exe"
D=$ROUNDS/pcg-masters; W=$SCRATCH/f2-whole-master; O=$EXPERIMENTS/explore/pcs; mkdir -p $O
for M in "$@"; do
  T="$W/w-$M-pcs"; mkdir -p "$T"
  for n in andromeda tarantula sag; do
    "$CLI" image protect-cores --input $D/$n.fits --starless "$W/w-$M/${n}_starless.fits" -o "$T/${n}_starless.fits" 2>&1 | grep -v "^tianwen " | cut -c1-330
  done > "$O/$M-verb.log"
  cat "$O/$M-verb.log" | grep "compact peaks"
  python -I $EXPERIMENTS/explore/pcs_check.py $M "$CLI" > "$O/$M-check.txt" 2>&1; cat "$O/$M-check.txt"
  python -I $EXPERIMENTS/explore/pc_zoom.py $M -pcs > /dev/null 2>&1
  ( cd $SCRATCH/r3g-src/training/star-removal && python -I score_whole.py "w-$M-pcs" --config $SCRATCH/whole-blend3-scorecard.json --views 1 \
      --plates andromeda=$T/andromeda_starless.fits tarantula=$T/tarantula_starless.fits sag=$T/sag_starless.fits > "$O/$M-score.log" 2>&1 ) || echo "FAILED score $M"
  python -I $EXPERIMENTS/explore/reg/nebula_rows.py --dir "$T" --config $SCRATCH/whole-blend3-scorecard.json > "$O/$M-nebula.txt" 2> "$O/$M-nebula.err" || echo "FAILED nebula $M"
  date +%H:%M:%S; cat "$W/w-$M-pc/row.txt"; echo; cat "$T/row.txt"; echo; grep short "$W/w-$M-pc/nebula.txt" "$O/$M-nebula.txt" | sed 's/.*txt:/  /'
done
echo "all done"
