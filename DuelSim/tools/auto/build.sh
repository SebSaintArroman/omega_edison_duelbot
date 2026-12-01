#!/bin/bash
# Builds DuelSim into a fresh folder (bin/Auto/<stamp>: never locked by a running exe) and records its exe in
# DuelSim/out/auto/EXE. Prints only errors and the exe path. Old Auto builds beyond the last 3 are removed.
cd "$(dirname "$0")/../../.." || exit 1
OUT=DuelSim/bin/Auto/$(date +%m%d_%H%M%S)
mkdir -p DuelSim/out/auto
if dotnet build DuelSim/DuelSim.csproj -c Release -o "$OUT" 2>&1 | grep -E " error |Build succeeded" | sort -u | tee /dev/stderr | grep -q "Build succeeded"; then
  echo "$OUT/DuelSim.exe" > DuelSim/out/auto/EXE
  echo "exe: $OUT/DuelSim.exe"
  # Keep the newest 3 builds (an older one may still be running a recheck: removal failures are ignored).
  ls -d DuelSim/bin/Auto/*/ 2>/dev/null | sort | head -n -3 | while read -r d; do rm -rf "$d" 2>/dev/null; done
  exit 0
fi
exit 1
