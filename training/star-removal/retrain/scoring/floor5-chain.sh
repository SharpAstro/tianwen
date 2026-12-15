#!/bin/bash
# #2252: the product's chain on R4c with floor5: protection without the stars (the plates of w-<model>-pcs), then floor5,
# scored on the whole-master scorecard and the nebula rows. bash floor5-chain.sh <model>
source "${TIANWEN_REPO:?set TIANWEN_REPO to the tianwen checkout}/training/denoise/machine-paths.sh"
machine_path SCRATCH scratch
machine_path EXPERIMENTS experiments
M=$1
R=${TIANWEN_REPO:?set TIANWEN_REPO to the tianwen checkout}/training/star-removal
W=$SCRATCH/f2-whole-master; O=$EXPERIMENTS/explore/floor5; mkdir -p $O
D="$W/w-$M-pcs+floor5"
python -I $R/whole_floor.py "w-$M-pcs" floor5 > "$O/$M-pcs-floor5-plates.log" 2>&1 || { echo "FAILED plates"; exit 1; }
( cd $SCRATCH/r3g-src/training/star-removal && python -I score_whole.py "w-$M-pcs+floor5" --config $SCRATCH/whole-blend3-scorecard.json --views 1 \
    --plates andromeda=$D/andromeda_starless.post.fits tarantula=$D/tarantula_starless.post.fits sag=$D/sag_starless.post.fits > "$O/$M-pcs-floor5-score.log" 2>&1 ) || echo "FAILED score"
python -I $EXPERIMENTS/explore/reg/nebula_rows.py --dir "$D" --config $SCRATCH/whole-blend3-scorecard.json > "$O/$M-pcs-floor5-nebula.txt" 2> "$O/$M-pcs-floor5-nebula.err" || echo "FAILED nebula"
date +%H:%M:%S; cat "$W/w-$M-pcs+floor4/row.txt"; echo; cat "$D/row.txt"; echo
grep -h short "$W/w-$M-pcs+floor4/nebula.txt" "$O/$M-pcs-floor5-nebula.txt"
echo "all done"
