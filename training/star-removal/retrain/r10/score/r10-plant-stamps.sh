#!/bin/bash
# R4j's registered "reported, no bar" rows the scoring left out: the planted test on the psf and donor stamp sets.
#   bash r4j-plant-stamps.sh <model name> [<model name> ...]
# As r4j-plant.sh: main's frozen build with --keep-overshoot (bh-bin14), no core protection, no dig fill, one view.
# A model's plate of the unplanted master ($P/<model>-0.fits) is the one r4j-plant.sh made. Scratch writes only.
set -u
TW=${TIANWEN_REPO:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../../.." && { pwd -W 2>/dev/null || pwd; })}   # the repo: TIANWEN_REPO, else found from this script's folder
[ -f "$TW/training/star-removal/retrain/frozen/r16-score/plant_read.py" ] || { echo "not found under $TW: training/star-removal/retrain/frozen/r16-score/plant_read.py (set TIANWEN_REPO to the tianwen folder)"; exit 1; }
source "$TW/training/denoise/machine-paths.sh"
machine_path SCRATCH scratch
machine_path ROUNDS rounds
machine_path STARNET starnet
CLI=$ROUNDS/r10/bin-fix/tianwen.exe   # R10 (#2674): r4j-plant-stamps.sh with bin-fix, as r10-step.sh says why
L=$SCRATCH/f2-logs-master
M=$STARNET/Sag_Triplet_OIII-RGB-session_1.fits
P=$ROUNDS/plant-neb2
READ=$TW/training/star-removal/retrain/frozen/r16-score/plant_read.py
ours() {   # ours <model> <src> <out>
  [ -f "$3" ] || "$CLI" image remove-stars "$2" --model "$L/score-$1/$1.onnx" --views 1 --no-stars --no-protect-cores --no-fill-digs \
      --keep-overshoot --mono-as-rgb -o "$3" > "${3%.fits}.log" 2>&1 < /dev/null || echo "FAILED $1 $2"
}
for set in psf donor; do
  for m in "$@"; do
    [ -f "$P/$m-0.fits" ] || { echo "FAILED: no plate of the master for $m"; continue; }
    for s in 1 2 3; do ours $m "$P/$set/planted-$s.fits" "$P/$set/$m-$s.fits"; done
    python -I $READ $M $P/$m-0.fits $P/$set $m 1=$P/$set/$m-1.fits 2=$P/$set/$m-2.fits 3=$P/$set/$m-3.fits > $P/$set/read-$m.txt 2>&1 \
      || echo "FAILED the plant read of $m on $set"
    echo "$(date +%H:%M:%S) $set $(grep -h '^planted ' $P/$set/read-$m.txt)"
  done
done
echo "$(date +%H:%M:%S) done"
