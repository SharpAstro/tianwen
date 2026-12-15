#!/bin/bash
# R5's 1:1 sheets, cut as R5a's were (explore/seeds_look.py; the registration's "Read first": the Tarantula's crowded
# field and its knots first, then 30 Doradus's core and the Lagoon's core):
#   bash r5-look.sh <tag> "<label>=<model>" ["<label>=<model>" ...]
# writes <rounds>/r4-look/r5/<tag>-{chain,trained}.png (the input, StarXTerminator, R4h's two seeds, the
# teacher's plate w-T6 = the --off med form, then each named model), and beside them <tag>-two-{chain,trained}-r{0..3}.png:
# the teacher's column and the models' alone, one spot a file, small enough to look at 1:1. Reads plates only.
set -u
source "$(f="$(dirname "${BASH_SOURCE[0]}")/../../../denoise/machine-paths.sh"; [ -f "$f" ] || f="${TIANWEN_REPO:-}/training/denoise/machine-paths.sh"; echo "$f")"
machine_path SCRATCH scratch
machine_path ROUNDS rounds
machine_path EXPERIMENTS experiments
TAG=$1; shift
W=$SCRATCH/f2-whole-master
OUT=$ROUNDS/r4-look/r5
SP='tarantula 1435 320 Tarantula-crowded-field tarantula 705 1585 Tarantula-knots tarantula 1516 1456 30-Doradus-core sag 1337 1929 Lagoon-core'
mkdir -p "$OUT"
chain=(); trained=()
for spec in "$@"; do
  lab=${spec%%=*}; m=${spec#*=}
  [ -f "$W/w-$m/tarantula_starless.fits" ] && [ -f "$W/w-$m-pcs+floor5/tarantula_starless.post.fits" ] || { echo "FAILED: no plates of $m"; exit 1; }
  chain+=("$lab chain=$W/w-$m-pcs+floor5/{n}_starless.post.fits"); trained+=("$lab trained=$W/w-$m/{n}_starless.fits")
done
cd $EXPERIMENTS/explore || exit 1
python -I seeds_look.py "$OUT/$TAG-chain.png" "input=input" "StarXTerminator=$W/w-sxt/{n}_starless.fits" \
  "R4h s0 chain=$W/w-r4h_synth32_s0-pcs+floor5/{n}_starless.post.fits" "R4h s1 chain=$W/w-r4h_synth32_s1-pcs+floor5/{n}_starless.post.fits" \
  "teacher chain=$W/w-T6-pcs+floor5/{n}_starless.post.fits" "${chain[@]}" -- $SP 2>&1 | tail -1
python -I seeds_look.py "$OUT/$TAG-trained.png" "input=input" "StarXTerminator=$W/w-sxt/{n}_starless.fits" \
  "R4h s0 trained=$W/w-r4h_synth32_s0/{n}_starless.fits" "R4h s1 trained=$W/w-r4h_synth32_s1/{n}_starless.fits" \
  "teacher trained=$W/w-T6/{n}_starless.fits" "${trained[@]}" -- $SP 2>&1 | tail -1
python -I - "$OUT" "$TAG" $# <<'EOF'
import sys
from PIL import Image
out, tag, n = sys.argv[1], sys.argv[2], int(sys.argv[3])
S = 600  # seeds_look.py: 300 px crops at 2x; a column is S + 6 wide from x = 6, a row S + 26 high from y = 0
for kind in ("chain", "trained"):
    sheet = Image.open(f"{out}/{tag}-{kind}.png")
    cols = sheet.width // (S + 6)
    first = cols - n - 1  # the teacher's column, then the models'
    for r in range(4):
        box = (first * (S + 6), r * (S + 26), sheet.width, (r + 1) * (S + 26) + 6)
        sheet.crop(box).save(f"{out}/{tag}-two-{kind}-r{r}.png")
print("cut", tag)
EOF
