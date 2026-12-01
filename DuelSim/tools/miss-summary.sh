#!/bin/bash
# One line per run folder under DIR: replay misses, unchecked rule gates, gate passes, duel results.
# Usage: DuelSim/tools/miss-summary.sh DIR
for d in $(find "$1" -mindepth 1 -maxdepth 2 -type d -name "20*" | sort); do
  m=$(grep -rh "REPLAY MISS" "$d" --include=*.log 2>/dev/null | wc -l)
  u=$(grep -rh "RULE GATE UNCHECKED" "$d" --include=*.log 2>/dev/null | wc -l)
  p=$(grep -rhE "rule gate: .* passes" "$d" --include=*.log 2>/dev/null | wc -l)
  s=$(grep -rh "STALE BOARD" "$d" --include=*.log 2>/dev/null | wc -l)
  echo "$(basename $d) miss=$m unchecked=$u gate-pass=$p stale=$s"
done
