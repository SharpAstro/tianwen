#!/bin/bash
# The planted-star test's final runs (2026-11-23), from the script meant for the repo (plant_stars.py --stamp ...):
# R4d as trained and StarXTerminator on all three stamp sets, then twelve more of our models on the layer set.
# Every remover as it is: no core protection, no dig fill, one view. Waits for the first sweep to leave the GPU.
set -u
source "${TIANWEN_REPO:?set TIANWEN_REPO to the tianwen checkout}/training/denoise/machine-paths.sh"
machine_path ROUNDS rounds
machine_path SCRATCH scratch
machine_path STARNET starnet
CLI=$ROUNDS/bh-bin12/tianwen.exe
L=$SCRATCH/f2-logs-master
M=$STARNET/Sag_Triplet_OIII-RGB-session_1.fits
P=$ROUNDS/plant-neb2
READ=${TIANWEN_REPO:?set TIANWEN_REPO to the tianwen checkout}/training/star-removal/retrain/frozen/r16-score/plant_read.py
LOG=$P/run.log
: > $LOG
for _ in $(seq 1 1080); do   # at most three hours of 10 s passes, then give up
  grep -q "r4i_synth33_s0 done" $ROUNDS/plant-neb/psf/models.log 2>/dev/null && break
  sleep 10
done
grep -q "r4i_synth33_s0 done" $ROUNDS/plant-neb/psf/models.log 2>/dev/null || { echo "the first sweep never finished; see models.log" >> $LOG; exit 1; }
echo "$(date +%H:%M:%S) start" >> $LOG

ours() {   # ours <model> <src> <out>
  [ -f "$3" ] || "$CLI" image remove-stars "$2" --model "$L/score-$1/$1.onnx" --views 1 --no-stars --no-protect-cores --no-fill-digs --mono-as-rgb \
      -o "$3" > "${3%.fits}.log" 2>&1 < /dev/null || echo "FAILED $1 $2" >> $LOG
}
sxt() {    # sxt <src> <out>
  [ -f "$2" ] || "$CLI" image remove-stars "$1" --no-stars --no-protect-cores --mono-as-rgb -o "$2" > "${2%.fits}.log" 2>&1 < /dev/null || echo "FAILED sxt $1" >> $LOG
}

for set in layer psf donor; do
  for s in 1 2 3; do
    ours r4d_synth29_s0 "$P/$set/planted-$s.fits" "$P/$set/r4d_synth29_s0-$s.fits"
    sxt "$P/$set/planted-$s.fits" "$P/$set/sxt-$s.fits"
  done
  python -I $READ $M $P/r4d-0.fits $P/$set r4d_synth29_s0 1=$P/$set/r4d_synth29_s0-1.fits 2=$P/$set/r4d_synth29_s0-2.fits 3=$P/$set/r4d_synth29_s0-3.fits > $P/$set/read-r4d_synth29_s0.txt 2>&1
  python -I $READ $M $P/sxt-0.fits $P/$set sxt 1=$P/$set/sxt-1.fits 2=$P/$set/sxt-2.fits 3=$P/$set/sxt-3.fits > $P/$set/read-sxt.txt 2>&1
  echo "$(date +%H:%M:%S) $set: r4d and sxt read" >> $LOG
done

for m in r3v_synth22_s0 r3v_synth22_s1 r3s_synth22_s0 r3s_synth22_s1 r4a_synth25c_s0 r4a_synth25c_s1 r3z_synth25_s0 r4b_synth27_s0 r4c_synth28_s0 r4e_synth30_s0 r4f_synth31_s1 r4g_synth29b1_s0 r4i_synth33_s0; do
  [ -f "$L/score-$m/$m.onnx" ] || { echo "no onnx $m" >> $LOG; continue; }
  ours $m "$M" "$P/$m-0.fits"
  for s in 1 2 3; do ours $m "$P/layer/planted-$s.fits" "$P/layer/$m-$s.fits"; done
  python -I $READ $M $P/$m-0.fits $P/layer $m 1=$P/layer/$m-1.fits 2=$P/layer/$m-2.fits 3=$P/layer/$m-3.fits > $P/layer/read-$m.txt 2>&1
  echo "$(date +%H:%M:%S) $m read" >> $LOG
done
echo "$(date +%H:%M:%S) done" >> $LOG
