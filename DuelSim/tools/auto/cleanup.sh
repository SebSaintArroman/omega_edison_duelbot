#!/bin/bash
# After the loop: deletes every run log and handover file, previous runs included. Kept: DuelSim/out/SUMMARY-*.md
# (the user's report), DuelSim/dataset (the position dataset), BotTest/duel-logs (the live games and their replays).
# Also removes the loop's own builds and the leftover review builds of the 2026-12-01 runs.
# Usage: DuelSim/tools/auto/cleanup.sh            (refuses while an autoloop or a DuelSim run is going)
cd "$(dirname "$0")/../../.." || exit 1
if [ -f DuelSim/out/auto/LOCK ] && kill -0 "$(cat DuelSim/out/auto/LOCK)" 2>/dev/null && [ "$1" != "--from-loop" ]; then
  echo "autoloop still running; not cleaning"; exit 1; fi
if powershell -NoProfile -Command "Get-CimInstance Win32_Process -Filter \"Name='DuelSim.exe'\" | Select -First 1" | grep -q DuelSim; then
  echo "a DuelSim process is still running; not cleaning (try again when it ends)"; exit 1; fi
ls DuelSim/out/SUMMARY-*.md >/dev/null 2>&1 || { echo "no SUMMARY-*.md in DuelSim/out: refusing to delete the logs without one"; exit 1; }
n=0
for f in DuelSim/out/* DuelSim/out/.[!.]*; do
  [ -e "$f" ] || continue
  case "$(basename "$f")" in SUMMARY-*.md) continue;; esac
  rm -rf "$f" && n=$((n+1))
done
rm -rf DuelSim/bin/Auto DuelSim/bin/RR DuelSim/bin/Fix1201 DuelSim/bin/Fix1201b DuelSim/bin/Fix1201c 2>/dev/null
# Temp copies of round-robin dumps from older replay-recheck runs (it cleans up after itself now).
find "${TMPDIR:-/tmp}" -maxdepth 1 -type d -name "tmp.*" -newermt "2026-11-01" -exec sh -c 'ls "$1"/*BOTvBOT*.json >/dev/null 2>&1 && rm -rf "$1"' _ {} \; 2>/dev/null
echo "cleaned: $n item(s) in DuelSim/out; kept $(ls DuelSim/out)"
