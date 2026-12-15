#!/bin/bash
# The teacher's plates of the training masters (the consolidation arm, the plan's H4): each of the ten members as it
# is on a session's retained master (the frozen build, no core protection, no dig fill, --keep-overshoot, one view),
# then, for every rule in <experiments>/h4/rules4.txt (a line is "<name> <teacher_combine.py arguments>", for example
# "T8 --off med2"), their combination and the product's own dig fill on it (image fill-digs, held at or under the
# input), written as teacher-<name>/plates/<slug>_plate.fits where the real-pairs export reads a plate.
# NO core protection: on a master with no plate solution it puts the stars back inside a protected core (seen on the
# eta Carinae session of 2023-02-24 on 2026-11-28), and with one it puts back the stars the catalogue lacks; the
# rule's median plate already keeps a core that only a minority of the members take.
# A session's member plates are deleted once every rule's teacher plate exists (about 1.1 GB a session otherwise).
# No StarXTerminator output is read.
#   bash teacher-plates7.sh [<sessions file>]      resumable; a session whose teacher plates all exist is skipped
# While rules4.txt does not exist the members' plates are made and kept, and a later pass combines them.
set -u
source "$(f="$(dirname "${BASH_SOURCE[0]}")/../../../denoise/machine-paths.sh"; [ -f "$f" ] || f="${TIANWEN_REPO:-}/training/denoise/machine-paths.sh"; echo "$f")"
machine_path ROUNDS rounds
machine_path SCRATCH scratch
machine_path DATASETS datasets
machine_path FAST_SCRATCH fast_scratch
machine_path EXPERIMENTS experiments
CLI=$ROUNDS/bh-bin14/tianwen.exe
LOGS=$SCRATCH/f2-logs-master
S="$DATASETS/2026-10-12-full/session-masters"
T=$FAST_SCRATCH/h4; TMP=$T/members; OUTROOT=$FAST_SCRATCH/h4
LIST=${1:-$EXPERIMENTS/h4/sessions.txt}
RULES=$EXPERIMENTS/h4/rules4.txt
COMBINE=$EXPERIMENTS/h4/teacher_combine.py
A="r4h_synth32_s0 r4h_synth32_s1 r4j_synth32b2_s0 r4j_synth32b2_s1 r4m_synth32d_s0 r4m_synth32d_s1"
L="r4l_synth32w_s0 r4l_synth32w_s1"; O="r3v_synth22_s1 r3s_synth22_s1"
mkdir -p "$TMP"
for m in $A $L $O; do [ -f "$LOGS/score-$m/$m.onnx" ] || { echo "FAILED: no ONNX for $m"; exit 1; }; done
all_written() {   # all_written <slug>: every rule's teacher plate of the session exists
  [ -f "$RULES" ] || return 1
  local name rest
  while read -r name rest; do
    [ -n "$name" ] || continue
    [ -f "$OUTROOT/teacher-$name/plates/$1_plate.fits" ] || return 1
  done < "$RULES"
  return 0
}
done_n=0; left_n=0
while IFS= read -r id <&3; do
  [ -n "$id" ] || continue
  [ -f $EXPERIMENTS/h4/teacher.stop ] && { echo "$(date +%H:%M:%S) stopped by teacher.stop"; exit 0; }
  slug=$(printf '%s' "$id" | tr '/|' '__')
  if all_written "$slug"; then done_n=$((done_n+1)); continue; fi
  master="$S/$slug.fits"
  [ -f "$master" ] || { echo "FAILED: no master for $id"; continue; }
  free=$(python -I -c "import shutil;print(int(shutil.disk_usage('$FAST_SCRATCH').free/2**30))")
  [ "$free" -ge 3 ] || { echo "STOPPED: ${FAST_SCRATCH%%/*} has $free GB free"; exit 1; }
  d="$TMP/$slug"; mkdir -p "$d"
  ok=1
  for m in $A $L $O; do
    [ -f "$d/$m.fits" ] && continue
    rm -f "$d/$m.part.fits"
    "$CLI" image remove-stars "$master" --model "$LOGS/score-$m/$m.onnx" --views 1 --no-stars --no-protect-cores --no-fill-digs --keep-overshoot \
        -o "$d/$m.part.fits" > "$d/$m.log" 2>&1 < /dev/null && mv "$d/$m.part.fits" "$d/$m.fits" || { echo "FAILED $m on $slug (see $d/$m.log)"; ok=0; break; }
  done
  [ $ok = 1 ] || continue
  if [ ! -f "$RULES" ]; then echo "$(date +%H:%M:%S) $slug: members made, no rules yet"; left_n=$((left_n+1)); continue; fi
  a=(); l=(); o=()
  for m in $A; do a+=("$d/$m.fits"); done
  for m in $L; do l+=("$d/$m.fits"); done
  for m in $O; do o+=("$d/$m.fits"); done
  while read -r name rest; do
    [ -n "$name" ] || continue
    out="$OUTROOT/teacher-$name/plates/${slug}_plate.fits"; mkdir -p "$OUTROOT/teacher-$name/plates"
    [ -f "$out" ] && continue
    read -r -a rule <<< "$rest"
    python -I "$COMBINE" "$d/combined-$name.fits" "$master" "${rule[@]}" --any "${a[@]}" --pair "${l[@]}" --trusted "${o[@]}" > "$d/combine-$name.log" 2>&1 \
      || { echo "FAILED combine $name on $slug (see $d/combine-$name.log)"; ok=0; break; }
    "$CLI" image fill-digs --input "$master" --starless "$d/combined-$name.fits" -o "$d/teacher-$name.part.fits" > "$d/fill-$name.log" 2>&1 < /dev/null \
      || { echo "FAILED fill-digs $name on $slug (see $d/fill-$name.log)"; ok=0; break; }
    mv "$d/teacher-$name.part.fits" "$out" || { ok=0; break; }
    rm -f "$d/combined-$name.fits"
  done < "$RULES"
  [ $ok = 1 ] || continue
  if all_written "$slug"; then
    rm -f "$d"/*.fits
    done_n=$((done_n+1))
    echo "$(date +%H:%M:%S) $slug: teacher plates written ($(cut -d' ' -f1 "$RULES" | tr '\n' ' '))"
  fi
done 3< "$LIST"
echo "$(date +%H:%M:%S) pass ended: $done_n sessions with every teacher plate, $left_n waiting for rules"
[ $left_n = 0 ] && [ $done_n -ge "$(grep -c . "$LIST")" ] && touch $EXPERIMENTS/h4/teacher.done
