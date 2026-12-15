#!/bin/bash
# R5a's rows that its registration lists as "Reported, no bar" and that explore/r4h1-step.sh does not print
# (plan: "R5a and R5b, pre-registered 2026-11-28"): Gaia BP 17-19 by level and crowding through the chain, the Lagoon's
# real faint stars on bright nebula as trained (the repo's nebula_stars_row.py), the Tarantula's peaks against the judge
# peak by peak, the compact clusters' kept share, and route A's four scenes. Reads plates that the scoring wrote; the
# only model runs are the two seeds on route A's four old composites, as R4l's and R4m's ran there (routea-models.sh).
#   bash r5a-reported.sh <model> <model>        writes <experiments>/h4/reported-<first model's arm>/*.txt
set -u
source "${TIANWEN_REPO:?set TIANWEN_REPO to the tianwen checkout}/training/denoise/machine-paths.sh"
machine_path SCRATCH scratch
machine_path STARNET starnet
machine_path ROUNDS rounds
machine_path EXPERIMENTS experiments
A=$1; B=$2
REPO=${TIANWEN_REPO:?set TIANWEN_REPO to the tianwen checkout}/training/star-removal
W=$SCRATCH/f2-whole-master
T=$SCRATCH/synthetic-clusters/tarantula.fits
SAG=$STARNET/Sag_Triplet_OIII-RGB-session_1.fits
GAIA=$ROUNDS/astapdb/sag-gaia.csv
CLI=$ROUNDS/bh-bin14/tianwen.exe
N=$ROUNDS/nograin
L=$SCRATCH/f2-logs-master
O=$EXPERIMENTS/h4/reported-${A%_s*}; mkdir -p "$O"
date "+%H:%M:%S start $A $B"
python -I -W ignore $REPO/gaia_bp_by_level.py $T "$W/w-sxt/check2-tarantula" "sxt=$W/w-sxt/tarantula_starless.fits" \
  "$A chain=$W/w-$A-pcs+floor5/tarantula_starless.post.fits" "$B chain=$W/w-$B-pcs+floor5/tarantula_starless.post.fits" \
  > "$O/gaia-bp-by-level.txt" 2>&1 || echo "FAILED gaia by level"
: > "$O/nebstars-repo.txt"
for m in sxt r4h_synth32_s0 r4h_synth32_s1 T6 $A $B; do
  python -I $REPO/nebula_stars_row.py $SAG $GAIA "$W/w-$m/sag_starless.fits" --name $m >> "$O/nebstars-repo.txt" 2>&1 || echo "FAILED nebstars $m"
done
python -I $EXPERIMENTS/union/knots.py $T "$W/w-sxt/tarantula_starless.fits" "T6=$W/w-T6/tarantula_starless.fits" \
  "r4h_s0=$W/w-r4h_synth32_s0/tarantula_starless.fits" "r4h_s1=$W/w-r4h_synth32_s1/tarantula_starless.fits" \
  "$A=$W/w-$A/tarantula_starless.fits" "$B=$W/w-$B/tarantula_starless.fits" > "$O/knots.txt" 2>&1 || echo "FAILED knots"
python -I -W ignore $REPO/sxt_compact_clusters.py $REPO/lmc-clusters.csv $T \
  "builder=$W/w-builder/tarantula_starless.fits" "judge=$W/w-sxt/tarantula_starless.fits" \
  "R4h0=$W/w-r4h_synth32_s0/tarantula_starless.fits" "s0=$W/w-$A/tarantula_starless.fits" "s1=$W/w-$B/tarantula_starless.fits" \
  "s0chain=$W/w-$A-pcs+floor5/tarantula_starless.post.fits" "s1chain=$W/w-$B-pcs+floor5/tarantula_starless.post.fits" \
  > "$O/compact-clusters.txt" 2>&1 || echo "FAILED compact clusters"
date "+%H:%M:%S plates read; route A's scenes"
run() {  # run <model> <scene fits> <out fits>
  [ -f "$3" ] || "$CLI" image remove-stars "$2" --model "$L/score-$1/$1.onnx" --views 1 --no-stars --no-protect-cores --no-fill-digs \
      --keep-overshoot -o "$3" > "${3%.fits}.log" 2>&1 < /dev/null || echo "FAILED $1 on $2"
}
: > "$O/routea.txt"
for s in 7 11; do
  for neb in 0 1; do
    sc=$N/old-s$s/cluster_s${s}_measured_neb${neb}_rot0
    for m in $A $B; do run $m $sc.fits ${sc}_$m.fits; done
    echo "=== seed $s, nebula $neb" >> "$O/routea.txt"
    python -I $REPO/cluster_models_band.py $sc $N/new-s$s "r4h_synth32_s0=${sc}_r4h_synth32_s0.fits" "$A=${sc}_$A.fits" "$B=${sc}_$B.fits" \
      >> "$O/routea.txt" 2>&1 || echo "FAILED band seed $s nebula $neb"
  done
done
date "+%H:%M:%S done: $O"
