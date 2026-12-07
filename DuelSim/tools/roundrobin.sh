#!/bin/bash
# Round robin: every deck against every other, N duels per pairing, P pairings at a time.
# Usage: DuelSim/tools/roundrobin.sh OUTDIR [DUELS=2] [PARALLEL=1] [EXE=DuelSim/bin/Release/DuelSim.exe] [DECKS...]
# RR_TIMEOUT_MIN overrides the default 20-minute timeout for each duel.
# Prints one line per finished pairing (also in OUTDIR/progress.txt). Small output on purpose: read the duels with
# miss-summary.sh / replay-recheck.sh, not by dumping logs.
# Live status: one self-overwriting line (pairings done + duel/turn of each running pairing) on fd 3 when the caller
# opens it (autoloop.sh points it at the terminal), else on stderr.
cd "$(dirname "$0")/../.."
OUT=$1; DUELS=${2:-2}; PAR=${3:-1}; EXE=${4:-DuelSim/bin/Release/DuelSim.exe}; shift 4 2>/dev/null
DECKS=("$@"); [ ${#DECKS[@]} -eq 0 ] && DECKS=(Vayu MachinaControl HeroFrog Blackwing BlackwingHybrid GladiatorControl MachinaJinzo)
mkdir -p "$OUT"
{ true >&3; } 2>/dev/null || exec 3>&2
CLR=$'\r\033[K'
run() { "$EXE" run "$1" "$2" --duels "$DUELS" --timeout-min "${RR_TIMEOUT_MIN:-20}" --out "$OUT/$1-vs-$2" > "$OUT/$1-vs-$2.console.txt" 2>&1
  local exit_code=$?
  r=$(grep -E "^duel [0-9]+:" $OUT/$1-vs-$2.console.txt | sed -E 's/ \| warnings.*//' | tr '\n' ';')
  printf '%s' "$CLR" >&3
  echo "done $1-vs-$2 $(date +%H:%M) $r" | tee -a $OUT/progress.txt
  [ -n "$RR_LOG" ] && human "$1" "$2"
  return "$exit_code"; }
human() { # plain-English result line for the loop's log and terminal: "[Tue 15:28]   Vayu vs HeroFrog (3/21): Vayu 2 wins"
  local f=$OUT/$1-vs-$2.console.txt res errs line
  res=$(grep -E "^duel [0-9]+:" "$f" | sed -E 's/.*-> ([^ |]+).*/\1/' | sort | uniq -c | sort -rn |
        awk '{ w = ($2 == "draw") ? ($1 == 1 ? "1 draw" : $1 " draws") : $2 " " $1 ($1 == 1 ? " win" : " wins");
               printf "%s%s", sep, w; sep = ", " }')
  errs=$(grep -c "stalled\|ERROR\|simulator error" "$f")
  line="[$(date '+%a %H:%M')]   $1 vs $2 ($(( $(ndone) - START ))/$TOTAL): ${res:-no result}"
  [ "$errs" -gt 0 ] && line="$line, $errs error(s)"
  echo "$line" >> "$RR_LOG"; echo "$line" >&3; }
ndone() { local c; c=$(grep -c "^done" $OUT/progress.txt 2>/dev/null); echo ${c:-0}; }
TOTAL=$(( ${#DECKS[@]} * (${#DECKS[@]} - 1) / 2 ))
START=$(ndone)
status() { # every 5 s: "[rr 3/21 | 12m] | Vayu-vs-HeroFrog d1/2 t9 | ..." on one line, cut to the terminal width
  local t0=$SECONDS cols=${COLUMNS:-$(tput cols 2>/dev/null || echo 120)}
  while sleep 5; do
    local line="" f p s
    for f in $OUT/*.console.txt; do
      [ -f "$f" ] || continue; p=$(basename "$f" .console.txt)
      grep -q "^done $p " $OUT/progress.txt 2>/dev/null && continue
      s=$(tr '\r' '\n' < "$f" | grep -oE "duel [0-9]+/[0-9]+ \| turn [0-9]+" | tail -1 | sed -E 's/duel ([0-9/]+) \| turn /d\1 t/')
      line="$line | $p ${s:-starting}"
    done
    line="[rr $(( $(ndone) - START ))/$TOTAL | $(( (SECONDS - t0) / 60 ))m]$line"
    printf '%s%s' "$CLR" "${line:0:$((cols - 1))}" >&3
  done; }
status & STATUS=$!
trap 'kill $STATUS 2>/dev/null' EXIT
PAIR_PIDS=()
FAILED=0
wait_for_pairs() {
  local pair_pid
  for pair_pid in "${PAIR_PIDS[@]}"; do
    wait "$pair_pid" || FAILED=1
  done
  PAIR_PIDS=()
}
for ((i=0;i<${#DECKS[@]};i++)); do for ((j=i+1;j<${#DECKS[@]};j++)); do
  run ${DECKS[$i]} ${DECKS[$j]} &
  PAIR_PIDS+=("$!")
  (( ${#PAIR_PIDS[@]} >= PAR )) && wait_for_pairs
done; done
wait_for_pairs
kill "$STATUS" 2>/dev/null
printf '%s' "$CLR" >&3
echo "ALL DONE $(date +%H:%M)" | tee -a $OUT/progress.txt
exit "$FAILED"
