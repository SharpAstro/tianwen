#!/bin/bash
# R10 (#2674): C:/temp/e2/explore/r4h1-step.sh with three changes and nothing else (2026-12-08):
#   1. CLI is bin-fix (D:/temp/tianwen-scratch/r11/bin, the binary R10's data was made with), because R10's contract
#      says stretchWellCovered and bh-bin14 predates the field. bin-fix reproduces bh-bin14 on R9c s0's contract (no
#      field): the three scorecard plates within 3.3e-6, every scorecard row the same to the printed digit
#      (D:/temp/tianwen-scratch/r10/repro, f2-whole-master/w-r9c_w3f5_s0bf);
#   2. the ONNX is exported beforehand by main's n2n_export.py (C:/temp/e2/r11/export-run, R10's own cache, so the
#      contract carries the black point and the well-covered stretch); a missing ONNX stops here, nothing is exported;
#   3. the contract check also asks stretchWellCovered true.
# pcs-run.sh and floor5-chain.sh keep their own binary (bin-floor5), as R9c's chain did: they run no model.
# R4h's and R4i's registered scoring (plan: "R4h and R4i, pre-registered 2026-11-21", PR #2387), one model per call:
#   bash r4hi-step.sh <name> <cache dir> <depth: 40 or none> [<weights file, default <cache>/<name>.pt>]
# 1. the ONNX exported with the arms' frozen trainer copy (C:/temp/e2/r4hi-run, never R4f's) and the CONTRACT CHECK the
#    registration asks before any score: stretchBlackPointSigma 40 for R4i, none for R4h; a mismatch stops here;
# 2. the three scoring masters as they are through the model AS TRAINED, with bh-bin12 (the arms' frozen build, which reads
#    the contract's black point; bin-floor5 does not), then the rows of the 40 sigma read's table by the same scripts as
#    that read (blackpoint-step.sh): score_whole (r3g-src), nebula rows, the faint-star audit, the chain (pcs-run.sh's
#    protect-cores verb and floor5, whose binary runs no model), the level set aside, the looks;
# 3. the stars of bright_star_list.tsv on their own masters, as trained, beside StarXTerminator and R4d (the rings and the
#    sheets of the question's two halves);
# 4. the faint catalogued stars on bright nebula (nebula_stars_row.py, reported, no bar).
# Nothing decides anything here: the looks are looked at first, then the rows are read by hand against the registration.
set -u
TW=${TIANWEN_REPO:-$(cd "$(dirname "${BASH_SOURCE[0]}")/../../../../.." && { pwd -W 2>/dev/null || pwd; })}   # the repo: TIANWEN_REPO, else found from this script's folder
[ -f "$TW/training/star-removal/bright_star_list.tsv" ] || { echo "not found under $TW: training/star-removal/bright_star_list.tsv (set TIANWEN_REPO to the tianwen folder)"; exit 1; }
M=$1; CACHE=$2; DEPTH=$3; WTS=${4:-$2/$1.pt}
B=r4d_synth29_s0
CLI=D:/temp/tianwen-scratch/r11/bin/tianwen.exe
RUN=C:/temp/e2/r4hi-run
LOGS=C:/temp/tianwen-scratch/f2-logs-master/score-$M; X=$LOGS/$M.onnx
W=C:/temp/tianwen-scratch/f2-whole-master; O=C:/temp/e2/explore/$M; R=C:/temp/e2/explore/reg
CFG=C:/temp/tianwen-scratch/whole-blend3-scorecard.json
REPO=C:/temp/e2/explore/frozen/star-removal
# A scored model writes about 6.7 GB of plates in its three folders; f2-whole-master is on C:, which this filled twice
# (2026-11-25 and 2026-11-27). So each new folder is made on D: and linked into place, and the scripts keep their paths.
for s in "" "-pcs" "-pcs+floor5"; do
  if [ ! -e "$W/w-$M$s" ]; then
    mkdir -p "D:/temp/tianwen-scratch/f2-whole-master-d/w-$M$s"
    pwsh -NoProfile -Command "New-Item -ItemType Junction -Path '$W/w-$M$s' -Target 'D:/temp/tianwen-scratch/f2-whole-master-d/w-$M$s' | Out-Null" \
      || { echo "FAILED: could not link w-$M$s to D:"; exit 1; }
  fi
done
mkdir -p "$O" "$LOGS" "$W/w-$M"
date "+%H:%M:%S start $M"
# 1. export and contract check
[ -f "$X" ] || { echo "FAILED: no ONNX $X (R10's are exported beforehand by C:/temp/e2/r11/export-run)"; exit 1; }
C=$(ls "$LOGS"/*contract*.json 2>/dev/null | head -1)
[ -n "$C" ] || { echo "FAILED: no contract beside $X"; exit 1; }
got=$(python -I -c "import json,sys;d=json.load(open(sys.argv[1],encoding='utf-8'));v=d.get('stretchBlackPointSigma');print('none' if v is None else ('%g'%v))" "$C")
wc=$(python -I -c "import json,sys;d=json.load(open(sys.argv[1],encoding='utf-8'));print(d.get('stretchWellCovered') is True and d.get('stretchBlackPointQuantile') == 1e-5)" "$C")
echo "contract $C: stretchBlackPointSigma $got (registered: $DEPTH), stretchWellCovered and the 1e-5 quantile $wc (registered: True)"
[ "$got" = "$DEPTH" ] || { echo "FAILED: the contract says $got, the registration $DEPTH; nothing is scored"; exit 1; }
[ "$wc" = "True" ] || { echo "FAILED: the contract does not say stretchWellCovered and the 1e-5 quantile; nothing is scored"; exit 1; }
# 2. the scoring masters as trained, and the 40 sigma read's rows
for n in andromeda tarantula sag; do
  src=$(python -I -c "import json;print(json.load(open('$CFG',encoding='utf-8'))['masters']['$n'])")
  mono=""; [ $n = sag ] && mono="--mono-as-rgb"
  [ -f "$W/w-$M/${n}_starless.fits" ] || "$CLI" image remove-stars "$src" --model "$X" --views 1 --no-stars --no-protect-cores --no-fill-digs --keep-overshoot $mono \
      -o "$W/w-$M/${n}_starless.fits" > "$O/plate-$n.log" 2>&1 < /dev/null || { echo "FAILED plate $n (see $O/plate-$n.log)"; exit 1; }
done
grep -h -i "black point\|stretch" "$O"/plate-*.log | sort -u | head -6
[ -f "$W/w-$M/row.txt" ] || ( cd C:/temp/tianwen-scratch/r3g-src/training/star-removal && python -I score_whole.py "w-$M" --config $CFG --views 1 \
    --plates andromeda=$W/w-$M/andromeda_starless.fits tarantula=$W/w-$M/tarantula_starless.fits sag=$W/w-$M/sag_starless.fits > "$O/score-trained.log" 2>&1 ) || echo "FAILED score as trained"
python -I $R/nebula_rows.py --dir "$W/w-$M" --config $CFG > $O/nebula-trained.txt 2> $O/nebula-trained.err || echo "FAILED nebula rows as trained"
python -I -W ignore C:/temp/e2/explore/audit_bp.py real $O "w-$M=$M" "w-$B=R4d" > $O/audit-real.log 2>&1 || echo "FAILED audit"
bash C:/temp/e2/explore/pcs-run.sh $M > $O/pcs.log 2>&1 || echo "FAILED pcs"
bash C:/temp/e2/explore/floor5-chain.sh $M > $O/floor5-chain.log 2>&1 || echo "FAILED floor5 chain"
python -I -W ignore C:/temp/e2/explore/frozen/star-removal/gaia_compact.py C:/temp/tianwen-scratch/synthetic-clusters/tarantula.fits "$W/w-sxt/check2-tarantula" \
  "sxt=$W/w-sxt/tarantula_starless.fits" "r4d chain=$W/w-$B-pcs+floor5/tarantula_starless.post.fits" \
  "$M trained=$W/w-$M/tarantula_starless.fits" "$M chain=$W/w-$M-pcs+floor5/tarantula_starless.post.fits" > $O/gaia-compact.txt 2>&1 || echo "FAILED gaia compact"
python -I -W ignore C:/temp/e2/explore/arm_look.py $M "$M" cores tarantula 1516 1456 "30 Doradus core" sag 1337 1929 "Lagoon core" andromeda 1487 2071 "M31 nucleus" > $O/look.log 2>&1 || echo "FAILED look cores"
python -I -W ignore C:/temp/e2/explore/arm_look.py $M "$M" fields tarantula 1435 320 "Tarantula crowded field" tarantula 705 1585 "Tarantula knots" andromeda 2178 2173 "Andromeda bright star" >> $O/look.log 2>&1 || echo "FAILED look fields"
# 4. faint stars on bright nebula, as trained (reported)
for n in sag:Sag tarantula:Tar andromeda:And; do
  k=${n%%:*}; lab=${n#*:}
  src=$(python -I -c "import json;print(json.load(open('$CFG',encoding='utf-8'))['masters']['$k'])")
  g=$(python -I -c "import json;print(json.load(open('$CFG',encoding='utf-8'))['gaia']['$k'])")
  python -I $REPO/nebula_stars_row.py "$src" "$g" "$W/w-$M/${k}_starless.fits" --name $lab >> $O/nebstars.txt 2>&1 || echo "FAILED nebstars $k"
done
# 3. the bright stars of the list, as trained
S="D:/Astro-Dataset/2026-10-12-full/session-masters"; ROOT=D:/temp/tianwen-scratch/r4g
LIST=$TW/training/star-removal/bright_star_list.tsv
SHEET=C:/temp/e2/explore/frozen/star-removal/bright_star_sheet.py
RINGS=$O/bright-stars.txt; : > "$RINGS"
while IFS=$'\t' read -r star master x y split rest; do
  case "$star" in ''|'#'*|star) continue;; esac
  case "$master" in
    *HIP-80609*) dir=hip80609;; *Antares_2023-05-15*) dir=antares;; *Pleiades_2022-01-05*) dir=pleiades;;
    *Pleiades_2022-01-04*) dir=pleiades-0104;; *Horsehead-Nebula_2025-10-28*) dir=alnitak;;
    *Great-Orion-Nebula_2025-10-15*) dir=orion-south;; *Ophiuchus-Molecular-Cloud_2024-05-28*) dir=ophiuchus;;
    *) dir="$(echo "$master" | tr -c 'A-Za-z0-9' '-' | cut -c1-60)";;
  esac
  tag="$(echo "$star" | tr 'A-Z' 'a-z' | tr -c 'a-z0-9\n' '-' | tr -s '-' | sed 's/^-//; s/-$//')"
  H="$ROOT/$dir"; F="$S/$master.fits"
  [ -f "$F" ] && [ -f "$H/sxt_starless.fits" ] && [ -f "$H/r4d_trained_starless.fits" ] || { echo "FAILED: no master or baselines for $dir"; continue; }
  P="$H/$M-trained_starless.fits"
  [ -f "$P" ] || "$CLI" image remove-stars "$F" --model "$X" --views 1 --no-stars --no-protect-cores --no-fill-digs --keep-overshoot -o "$P" > "$O/star-$dir.log" 2>&1 < /dev/null \
    || { echo "FAILED $M on $dir"; continue; }
  echo "=== $tag ($star; $dir, x $x, y $y, $split)" >> "$RINGS"
  python -I -W ignore "$SHEET" "$F" $x $y 512 "D:/temp/tianwen-scratch/r4-look/$M-star-$tag.png" \
    "sxt=$H/sxt_starless.fits" "r4d as trained=$H/r4d_trained_starless.fits" "$M as trained=$P" >> "$RINGS" 2>&1 < /dev/null || echo "FAILED the sheet of $tag"
done < "$LIST"
date "+%H:%M:%S done $M"
echo "LOOK FIRST: $O/look.log and D:/temp/tianwen-scratch/r4-look/$M-star-*.png"
echo "--- as trained:"; cat "$W/w-$M/row.txt"; echo; grep short $O/nebula-trained.txt
echo "--- faint stars left on bright background, as trained:"; grep "=== REAL\|as trained leaves" $O/audit-real.log
echo "--- through the chain:"; cat "$W/w-$M-pcs+floor5/row.txt"; echo; grep -h short C:/temp/e2/explore/floor5/$M-pcs-floor5-nebula.txt
grep "field light taken\|blotch-scale" "$W/w-$M-pcs+floor5/score.log"
echo "--- level set aside:"; cat $O/gaia-compact.txt
echo "--- faint stars on bright nebula (reported):"; cat $O/nebstars.txt
touch $O/done
