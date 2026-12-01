#!/bin/bash
# Re-run saved replay dumps and print only: the pass rate and the miss causes grouped (most frequent first).
# Usage: DuelSim/tools/replay-recheck.sh SRC_DIR [OUT_FILE] [TOP=15] [EXE=DuelSim/bin/Release/DuelSim.exe]
# SRC_DIR: a folder of dumps (BotTest/duel-logs/replays) or a DuelSim out folder (its */replays/*.json are collected).
# The full output stays in OUT_FILE; read single dumps from it (or `replay-check FILE --trace`) only when needed.
cd "$(dirname "$0")/../.."
SRC=$1; OUT=${2:-DuelSim/out/replay-recheck.txt}; TOP=${3:-15}; EXE=${4:-DuelSim/bin/Release/DuelSim.exe}
if ls "$SRC"/*.json >/dev/null 2>&1; then D=$SRC; else
  D=$(mktemp -d); find "$SRC" -path "*replays*" -name "*.json" ! -name "*_audit.json" -exec cp {} $D/ \; ; fi
$EXE replay-check $D --lines 60 --stale-every 1 > "$OUT" 2>&1
[ "$D" != "$SRC" ] && rm -rf "$D"
python DuelSim/tools/group-misses.py "$OUT" $TOP
