#!/bin/bash
# Round robin: every deck against every other, N duels per pairing, P pairings at a time.
# Usage: DuelSim/tools/roundrobin.sh OUTDIR [DUELS=2] [PARALLEL=3] [EXE=DuelSim/bin/Release/DuelSim.exe] [DECKS...]
# Prints one line per finished pairing (also in OUTDIR/progress.txt). Small output on purpose: read the duels with
# miss-summary.sh / replay-recheck.sh, not by dumping logs.
cd "$(dirname "$0")/../.."
OUT=$1; DUELS=${2:-2}; PAR=${3:-3}; EXE=${4:-DuelSim/bin/Release/DuelSim.exe}; shift 4 2>/dev/null
DECKS=("$@"); [ ${#DECKS[@]} -eq 0 ] && DECKS=(Vayu MachinaControl HeroFrog Blackwing BlackwingHybrid GladiatorControl MachinaJinzo)
mkdir -p "$OUT"
run() { $EXE run $1 $2 --duels $DUELS --out $OUT/$1-vs-$2 > $OUT/$1-vs-$2.console.txt 2>&1
  r=$(grep -E "^duel [0-9]+:" $OUT/$1-vs-$2.console.txt | sed -E 's/ \| warnings.*//' | tr '\n' ';')
  echo "done $1-vs-$2 $(date +%H:%M) $r" | tee -a $OUT/progress.txt; }
n=0
for ((i=0;i<${#DECKS[@]};i++)); do for ((j=i+1;j<${#DECKS[@]};j++)); do
  run ${DECKS[$i]} ${DECKS[$j]} &
  n=$((n+1)); (( n % PAR == 0 )) && wait
done; done
wait; echo "ALL DONE $(date +%H:%M)" | tee -a $OUT/progress.txt
