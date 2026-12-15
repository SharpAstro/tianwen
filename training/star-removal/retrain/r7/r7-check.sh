#!/bin/bash
# R7's frozen trainer copy (<experiments>/r7-run = R6's copy <experiments>/r6-run plus only PR #2612's n2n_smoke.py hunks, as
# merged in "Trainer: --prepare --mono-as-rgb ...", <experiments>/r7/mono-as-rgb.patch) against R6's copy, with R6's command
# line (sixty steps; no weights kept anywhere but <rounds>/r7-check, never in a cache):
#   1. on R6's own cache (r2-synth32, no mono cell) the new copy ends on R6's copy's weights to the bit, last and best;
#   2. on R7's cache (r2-synth32m) it trains, prints the teacher cache's share (17.4 % expected, 18.9 % on R6's) and the
#      mono held-out line, and ends on other weights;
#   3. the model it exports there has R6's contract but for the name and the hash.
# Run only with the GPU free (about 5 GB).
source "$(f="$(dirname "${BASH_SOURCE[0]}")/../../../denoise/machine-paths.sh"; [ -f "$f" ] || f="${TIANWEN_REPO:-}/training/denoise/machine-paths.sh"; echo "$f")"
machine_path ROUNDS rounds
machine_path EXPERIMENTS experiments
W=$ROUNDS/r7-check
OLD=$EXPERIMENTS/r6-run
NEW=$EXPERIMENTS/r7-run
R6C=$ROUNDS/r2-synth32
R7C=$ROUNDS/r2-synth32m
EXTRA=$ROUNDS/r2-teach1
mkdir -p "$W"
train() {  # <run dir> <cache> <name> <log>
  local run=$1 cache=$2 name=$3 log=$4
  [ -f "$W/$name.pt" ] && return 0
  (cd "$run" && python n2n_smoke.py --train --cache "$cache" --synthetic --loss l2 --upsample --cond-map --band-loss 3 --band-scales "2,4 4,8" \
     --base 32 --schedule plateau --steps 60 --val-every 20 --patience 24 --max-decays 4 --min-improve 0.001 --gate-every 0 --seed 0 \
     --out "$W/$name.pt" --checkpoint-every 2000 --resume --extra-cache "$EXTRA" --levels 4 --max-ch 384 --base 48 --clip-grad 8 --save-best \
     --schedule-on main --grey-share 0.33 > "$log" 2>&1) || { echo "FAILED train: $log"; tail -5 "$log"; exit 1; }
}
echo "== 1. sixty steps of R6's line on R6's cache: R6's copy against R7's copy"
train "$OLD" "$R6C" r6copy "$W/train-r6copy.log"
train "$NEW" "$R6C" r7copy_r6cache "$W/train-r7copy-r6cache.log"
python -I $EXPERIMENTS/explore/savebest_check.py "$W" r6copy final 2>&1 | grep -v -i warn | sed 's/^/  R6 copy, R6 cache:   /'
python -I $EXPERIMENTS/explore/savebest_check.py "$W" r7copy_r6cache final 2>&1 | grep -v -i warn | sed 's/^/  R7 copy, R6 cache:   /'
echo "  the two logs' validation lines differ in: $(diff <(grep -E '^\s+val ' "$W/train-r6copy.log") <(grep -E '^\s+val ' "$W/train-r7copy-r6cache.log") | grep -c '^[<>]') lines"
echo "== 2. the same sixty steps on R7's cache"
train "$NEW" "$R7C" r7copy_r7cache "$W/train-r7copy-r7cache.log"
python -I $EXPERIMENTS/explore/savebest_check.py "$W" r7copy_r7cache final 2>&1 | grep -v -i warn | sed 's/^/  R7 copy, R7 cache:   /'
grep -E "extra cache ON|grey-share|cells|held-out as mono" "$W/train-r7copy-r7cache.log" | head -6 | sed 's/^/  /' | cut -c1-200
grep -E "extra cache ON" "$W/train-r6copy.log" | head -1 | sed 's/^/  (R6 cache) /' | cut -c1-200
echo "== 3. the contracts R7's copy exports, on R6's cache and on R7's"
for pair in "r7copy_r6cache:$R6C" "r7copy_r7cache:$R7C"; do
  n=${pair%%:*}; c=${pair#*:}
  mkdir -p "$W/onnx-$n"
  cp "$W/$n.pt" "$c/r7chk_$n.pt"
  (cd "$NEW" && python n2n_export.py --cache "$c" --ckpt "r7chk_$n.pt" --eval "$c" --out "$W/onnx-$n" --name "$n.onnx" > "$W/export-$n.log" 2>&1) \
    || { echo "FAILED export $n"; tail -5 "$W/export-$n.log"; }
  rm -f "$c/r7chk_$n.pt"
done
c1=$(ls "$W"/onnx-r7copy_r6cache/*contract*.json 2>/dev/null | head -1); c2=$(ls "$W"/onnx-r7copy_r7cache/*contract*.json 2>/dev/null | head -1)
if [ -n "$c1" ] && [ -n "$c2" ]; then
  python -I - "$c1" "$c2" <<'EOF'
import json, sys
a, b = (json.load(open(p, encoding="utf-8")) for p in sys.argv[1:3])
drop = lambda d: {k: v for k, v in d.items() if k not in ("name", "file", "sha256", "created", "modelFile")}
da, db = drop(a), drop(b)
diff = sorted(k for k in set(da) | set(db) if da.get(k) != db.get(k))
print("  contracts: the same but for", diff if diff else "nothing", "| keys:", sorted(a))
EOF
fi
echo "check done $(date +%H:%M)"
