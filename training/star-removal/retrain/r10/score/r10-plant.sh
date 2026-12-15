#!/bin/bash
# R4j's planted-star rows (the question of its registration: of the 205 plants of 20 to 150 sky sigma on the Lagoon's bright
# nebula, at most 45.0 % left on both training seeds; dark plants at most 12.0 %; R4h, the parent, reads 67.8 and 6.8).
#   bash r4j-plant.sh <model name> [<model name> ...]      a model's ONNX is the one r4j-step.sh exported
# Every remover as it is, on main's frozen build with --keep-overshoot (bh-bin14), which gives R4h's plate of bh-bin12
# bit for bit (checked 2026-11-23). Plants: the layer stamp, seeds 1, 2, 3 (plant-neb2/layer). Reads and scratch writes only.
set -u
TW=${TIANWEN_REPO:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../../.." && { pwd -W 2>/dev/null || pwd; })}   # the repo: TIANWEN_REPO, else found from this script's folder
[ -f "$TW/training/star-removal/retrain/frozen/r16-score/plant_read.py" ] && [ -f "$TW/training/star-removal/judge_band_rows.py" ] || { echo "not found under $TW: training/star-removal/retrain/frozen/r16-score/plant_read.py training/star-removal/judge_band_rows.py (set TIANWEN_REPO to the tianwen folder)"; exit 1; }
source "$TW/training/denoise/machine-paths.sh"
machine_path EXPERIMENTS experiments
machine_path SCRATCH scratch
machine_path ROUNDS rounds
machine_path STARNET starnet
CLI=$ROUNDS/r10/bin-fix/tianwen.exe   # R10 (#2674): r4j-plant.sh with bin-fix, as r10-step.sh says why
L=$SCRATCH/f2-logs-master
M=$STARNET/Sag_Triplet_OIII-RGB-session_1.fits
P=$ROUNDS/plant-neb2
READ=$TW/training/star-removal/retrain/frozen/r16-score/plant_read.py
ours() {   # ours <model> <src> <out>
  [ -f "$3" ] || "$CLI" image remove-stars "$2" --model "$L/score-$1/$1.onnx" --views 1 --no-stars --no-protect-cores --no-fill-digs \
      --keep-overshoot --mono-as-rgb -o "$3" > "${3%.fits}.log" 2>&1 < /dev/null || echo "FAILED $1 $2"
}
for m in "$@"; do
  [ -f "$L/score-$m/$m.onnx" ] || { echo "FAILED: no ONNX for $m (r4j-step.sh exports it)"; continue; }
  ours $m "$M" "$P/$m-0.fits"
  for s in 1 2 3; do ours $m "$P/layer/planted-$s.fits" "$P/layer/$m-$s.fits"; done
  python -I $READ $M $P/$m-0.fits $P/layer $m 1=$P/layer/$m-1.fits 2=$P/layer/$m-2.fits 3=$P/layer/$m-3.fits > $P/layer/read-$m.txt 2>&1 \
    || echo "FAILED the plant read of $m"
  echo "$(date +%H:%M:%S) $(grep -h '^planted ' $P/layer/read-$m.txt)"
done
echo "--- beside them:"
grep -h "^planted " $P/layer/read-r4h_synth32_s0.txt $P/layer/read-r4d_synth29_s0.txt $P/layer/read-sxt.txt
# The two-sided crowded row against StarXTerminator's plate (#2404; reported, no bar): flat cells and structure cells.
W=$SCRATCH/f2-whole-master
JB=$TW/training/star-removal/judge_band_rows.py
for m in "$@"; do
  out=$EXPERIMENTS/explore/$m/judge-band.txt; : > "$out"
  for k in tarantula sag andromeda; do
    echo "=== $k" >> "$out"
    python -I -W ignore $JB $W/w-sxt/${k}_starless.fits "r4h chain=$W/w-r4h_synth32_s0-pcs+floor5/${k}_starless.post.fits" \
      "$m trained=$W/w-$m/${k}_starless.fits" "$m chain=$W/w-$m-pcs+floor5/${k}_starless.post.fits" >> "$out" 2>&1 || echo "FAILED judge band $m $k"
  done
  echo "$(date +%H:%M:%S) two-sided crowded row of $m: $out"
done
