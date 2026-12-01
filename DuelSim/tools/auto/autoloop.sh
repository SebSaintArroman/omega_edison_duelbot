#!/bin/bash
# Fully automated replay-miss loop. Each cycle:
#   build DuelSim (fresh folder, no locks) -> supersede old runs -> round robin -> recheck round-robin + live dumps
#   -> up to MAX_STAGES fresh headless Claude sessions, each fixing ONE miss cause group (recheck between them, done by
#      this script, no tokens) -> one review session that writes the cycle report and the items for the user -> next cycle.
# Sessions hand over through DuelSim/out/auto/STATE.md (short, rewritten each stage), never through chat history.
#
# Usage (from anywhere):  DuelSim/tools/auto/autoloop.sh [CYCLES=3] [MAX_STAGES=6] [DUELS=2] [PARALLEL=3]
# Stop gracefully:        touch DuelSim/out/auto/STOP   (checked between steps; the running step finishes first; the summary
#                         and the cleanup still run)
# At the end: DuelSim/out/SUMMARY-<date>.md is all that is left (cleanup.sh deletes the run logs and handover files).
# Skip the round robin of the first cycle (reuse an existing run folder): RR_DIR=DuelSim/out/rr-2026-12-01 DuelSim/tools/auto/autoloop.sh
# Env: PERM_MODE (default auto), MODEL (default: Claude Code's), BUDGET_USD (per session, optional),
#      SMALL (a cycle's fixing stops when the biggest cause group has fewer dumps than this; default 3).
cd "$(dirname "$0")/../../.." || exit 1
ROOT=$(pwd)
CYCLES=${1:-3}; MAX_STAGES=${2:-6}; DUELS=${3:-2}; PARALLEL=${4:-3}
PERM_MODE=${PERM_MODE:-auto}; SMALL=${SMALL:-3}
AUTO=DuelSim/out/auto; TOOLS=DuelSim/tools; HERE=$TOOLS/auto
mkdir -p "$AUTO"
LOG=$AUTO/autoloop.log
say() { if [ -d "$AUTO" ]; then echo "[$(date '+%m-%d %H:%M')] $*" | tee -a "$LOG"; else echo "[$(date '+%m-%d %H:%M')] $*"; fi; }

# A long-lived login for the unattended sessions (a normal login can expire mid-run). First run: `claude setup-token`
# opens the browser once; paste the token it prints and it's kept in ~/.claude/autoloop-token (outside the repo, owner
# only). Later runs load it without asking. A token already in CLAUDE_CODE_OAUTH_TOKEN is used as it is.
TOKEN_FILE=${TOKEN_FILE:-$HOME/.claude/autoloop-token}
if [ -z "$CLAUDE_CODE_OAUTH_TOKEN" ]; then
  if [ ! -s "$TOKEN_FILE" ]; then
    echo "No saved login token for the unattended sessions: running 'claude setup-token' (approve it in the browser)."
    claude setup-token
    read -r -s -p "Paste the token it printed (input hidden), then Enter: " token; echo
    [ -z "$token" ] && { echo "no token given; exiting"; exit 1; }
    mkdir -p "$(dirname "$TOKEN_FILE")"; (umask 077; printf '%s' "$token" > "$TOKEN_FILE")
    echo "saved to $TOKEN_FILE"
  fi
  export CLAUDE_CODE_OAUTH_TOKEN=$(cat "$TOKEN_FILE")
fi
# The login works before anything long starts (a bad token would otherwise only show hours later, after the round robin).
if ! claude -p "Reply with exactly: OK" --output-format text 2>/dev/null | grep -q "OK"; then
  echo "the sessions can't log in with the saved token: delete $TOKEN_FILE and start again to make a new one"; exit 1
fi

# One loop at a time (2026-12-01: two copies of the round robin wrote into the same folders).
if [ -f "$AUTO/LOCK" ] && kill -0 "$(cat "$AUTO/LOCK")" 2>/dev/null; then say "another autoloop is running (pid $(cat $AUTO/LOCK)); exiting"; exit 1; fi
echo $$ > "$AUTO/LOCK"
rm -f "$AUTO/STOP"

# Keep the PC awake while the loop runs (the 2026-12-01 run slept for 3 h mid-duel and its bots timed out).
# It watches this bash's Windows pid and quits when the loop is gone (bash's kill doesn't reach the PowerShell process).
powershell -NoProfile -ExecutionPolicy Bypass -File "$(cygpath -w "$ROOT/$HERE/keep-awake.ps1")" -ParentPid "$(cat /proc/$$/winpid)" &
AWAKE=$!
cleanup() { taskkill //F //PID "$(cat /proc/$AWAKE/winpid 2>/dev/null)" >/dev/null 2>&1; rm -f "$AUTO/LOCK"; say "autoloop ended"; }
trap cleanup EXIT

stopped() { [ -f "$AUTO/STOP" ] && { say "STOP file found"; return 0; }; return 1; }

# A headless Claude session on a prompt file; its last message goes to the cycle folder. Returns its STATUS line.
session() { # $1 prompt file, $2 output name, $3.. extra text
  local prompt=$1 out=$2; shift 2
  local text; text="$(cat "$prompt")"$'\n\n'"$*"
  local args=(-p "$text" --permission-mode "$PERM_MODE" --output-format text)
  [ -n "$MODEL" ] && args+=(--model "$MODEL")
  [ -n "$BUDGET_USD" ] && args+=(--max-budget-usd "$BUDGET_USD")
  rm -f "$AUTO/STATUS"
  say "session $out started"
  claude "${args[@]}" > "$CYCLE/$out.txt" 2>&1
  say "session $out ended: $(head -c 300 "$AUTO/STATUS" 2>/dev/null || echo 'no STATUS written')"
}

recheck() { # $1 tag: rechecks the cycle's round-robin dumps and the live dumps with the current exe
  local exe; exe=$(cat "$AUTO/EXE")
  $TOOLS/replay-recheck.sh "$RR" "$CYCLE/rr-$1.txt" 20 "$exe" > "$CYCLE/rr-$1.groups.txt"
  $TOOLS/replay-recheck.sh BotTest/duel-logs/replays "$CYCLE/live-$1.txt" 20 "$exe" > "$CYCLE/live-$1.groups.txt"
  say "recheck $1: rr $(head -1 "$CYCLE/rr-$1.groups.txt"); live $(head -1 "$CYCLE/live-$1.groups.txt")"
}

biggest_group() { # dumps in the biggest cause group of a groups file (0 when none)
  awk 'NR>1 && $1 ~ /^[0-9]+$/ {print $1; exit}' "$1" | grep . || echo 0
}

for ((c=1; c<=CYCLES; c++)); do
  stopped && break
  STAMP=$(date +%Y-%m-%d_%H%M)
  CYCLE=$AUTO/cycle-$STAMP; mkdir -p "$CYCLE"
  say "=== cycle $c/$CYCLES ($CYCLE)"
  $HERE/build.sh > "$CYCLE/build.txt" 2>&1 || { say "build failed: see $CYCLE/build.txt"; session $HERE/fix-build.md fix-build "Build output: $CYCLE/build.txt"; $HERE/build.sh > "$CYCLE/build.txt" 2>&1 || { say "build still failing; stopping"; break; }; }
  if [ $c -eq 1 ] && [ -n "$RR_DIR" ]; then
    RR=$RR_DIR
  else
    # Old runs are superseded by the changed bot (memory: supersede-old-duels).
    mkdir -p DuelSim/out/_superseded
    for d in DuelSim/out/rr-*; do [ -d "$d" ] && mv "$d" DuelSim/out/_superseded/; done
    RR=DuelSim/out/rr-$STAMP
    say "round robin -> $RR ($DUELS duels/pairing, $PARALLEL at a time)"
    $TOOLS/roundrobin.sh "$RR" "$DUELS" "$PARALLEL" "$(cat $AUTO/EXE)" 3>&1 > "$CYCLE/roundrobin.txt" 2>&1
    grep -h "stalled\|ERROR\|simulator error" "$RR"/*.console.txt 2>/dev/null | sed -E 's/.*(duel [0-9]+:)/\1/' | sort -u > "$CYCLE/duel-errors.txt"
    say "round robin done: $(grep -c . "$CYCLE/duel-errors.txt") duel error line(s)"
  fi
  echo "$RR" > "$AUTO/RR"; echo "$CYCLE" > "$AUTO/CYCLE"
  stopped && break
  recheck 0
  for ((s=1; s<=MAX_STAGES; s++)); do
    stopped && break
    big=$(biggest_group "$CYCLE/rr-$((s-1)).groups.txt"); live=$(biggest_group "$CYCLE/live-$((s-1)).groups.txt")
    if [ "$big" -lt "$SMALL" ] && [ "$live" -lt "$SMALL" ] && [ ! -s "$CYCLE/duel-errors.txt" -o $s -gt 1 ]; then say "groups small (rr $big, live $live): fixing done"; break; fi
    git diff > "$CYCLE/before-stage-$s.diff"
    session $HERE/fix-stage.md "stage-$s" "Stage $s of this cycle. Cycle folder: $CYCLE. Round-robin run: $RR. Groups: $CYCLE/rr-$((s-1)).groups.txt (full output $CYCLE/rr-$((s-1)).txt) and $CYCLE/live-$((s-1)).groups.txt (full $CYCLE/live-$((s-1)).txt). Duel errors (stalls, simulator errors): $CYCLE/duel-errors.txt."
    grep -q "^STATUS: blocked" "$AUTO/STATUS" 2>/dev/null && { say "stage blocked; see STATE.md"; break; }
    $HERE/build.sh >> "$CYCLE/build.txt" 2>&1 || { say "build failed after stage $s"; session $HERE/fix-build.md "fix-build-$s" "Build output: $CYCLE/build.txt"; $HERE/build.sh >> "$CYCLE/build.txt" 2>&1 || { say "build still failing; stopping"; break 2; }; }
    recheck $s
  done
  session $HERE/review-stage.md review "Cycle folder: $CYCLE. Round-robin run: $RR. Last recheck: the highest-numbered rr-*.groups.txt / live-*.groups.txt in the cycle folder."
done

# The end: one summary for the user (DuelSim/out/SUMMARY-<date>.md), then every log and handover file goes, previous runs
# included (user, 2026-12-01: "just communicate to me what has been fixed/changed and then delete the logs and handover files").
CYCLE=$AUTO
# The live bot gets the fixes too: BotTest's Release build (the one Launch-DuelBot.ps1 starts). Never while the bot runs
# (its exe is locked, and stopping the user's bot isn't ours to do): then the summary says to rebuild.
if powershell -NoProfile -Command "Get-Process -Name BotTest -ErrorAction SilentlyContinue" | grep -q BotTest; then
  echo "BotTest NOT rebuilt: the bot was running. Rebuild with: .\\Launch-DuelBot.ps1 -Build" > "$AUTO/BOTTEST-BUILD.txt"
elif dotnet build BotTest/BotTest.csproj -c Release 2>&1 | grep -E " error |Build succeeded" | sort -u > "$AUTO/bottest-build.log" && grep -q "Build succeeded" "$AUTO/bottest-build.log"; then
  echo "BotTest rebuilt (Release) at $(date '+%Y-%m-%d %H:%M'): the next Launch-DuelBot.ps1 start uses the fixes." > "$AUTO/BOTTEST-BUILD.txt"
else
  { echo "BotTest build FAILED; errors:"; grep " error " "$AUTO/bottest-build.log" | head -10; } > "$AUTO/BOTTEST-BUILD.txt"
fi
say "$(head -1 "$AUTO/BOTTEST-BUILD.txt")"
session $HERE/final-summary.md final-summary
if ls DuelSim/out/SUMMARY-*.md >/dev/null 2>&1; then
  say "summary: $(ls -t DuelSim/out/SUMMARY-*.md | head -1); cleaning up"
  $HERE/cleanup.sh --from-loop
else
  say "no summary written: logs kept in $AUTO"
fi
