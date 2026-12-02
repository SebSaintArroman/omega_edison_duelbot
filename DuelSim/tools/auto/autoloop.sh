#!/bin/bash
# Fully automated replay-miss loop. Each cycle:
#   build DuelSim (fresh folder, no locks) -> supersede old runs -> round robin -> recheck round-robin + live dumps
#   -> up to MAX_STAGES fresh headless Claude sessions, each fixing ONE miss cause group (recheck between them, done by
#      this script, no tokens) -> one review session that writes the cycle report and the items for the user -> next cycle.
# Sessions hand over through DuelSim/out/auto/STATE.md (short, rewritten each stage), never through chat history.
#
# Usage (from anywhere):  DuelSim/tools/auto/autoloop.sh [CYCLES=3] [MAX_STAGES=6] [DUELS=2] [PARALLEL=1]
# PARALLEL stays 1: each duel's search uses all cores but two and thinks on the clock, so duels side by side starve each
# other's search and the bot plays worse than live (2026-12-01).
# Stop gracefully:        touch DuelSim/out/auto/STOP   (checked between steps; the running step finishes first; the summary
#                         and the cleanup still run)
# At the end: DuelSim/out/SUMMARY-<date>.md is all that is left (cleanup.sh deletes the run logs and handover files).
# Skip the round robin of the first cycle (reuse an existing run folder): RR_DIR=DuelSim/out/rr-2026-12-01 DuelSim/tools/auto/autoloop.sh
# Env: PERM_MODE (default auto), MODEL (default: Claude Code's), BUDGET_USD (per session, optional),
#      SMALL (a cycle's fixing stops when the biggest cause group has fewer dumps than this; default 3).
#
# Logs (2026-12-01, user: "log into something useful and human readable"):
#   DuelSim/out/auto/autoloop.log  plain English for the user: what the loop is doing, duel results, check results,
#                                  each fix session's proposed changes (written by the sessions before they test them).
#   DuelSim/out/auto/details.log   the technical side: folders, exe paths, raw status lines.
# NEVER edit this file in place while a loop runs (bash reads the script as it goes): write a new file and mv it over.
cd "$(dirname "$0")/../../.." || exit 1
ROOT=$(pwd)
CYCLES=${1:-3}; MAX_STAGES=${2:-6}; DUELS=${3:-2}; PARALLEL=${4:-1}
PERM_MODE=${PERM_MODE:-auto}; SMALL=${SMALL:-3}
AUTO=DuelSim/out/auto; TOOLS=DuelSim/tools; HERE=$TOOLS/auto
mkdir -p "$AUTO"
LOG=$AUTO/autoloop.log; DETAILS=$AUTO/details.log
stamp() { date '+%a %H:%M'; }
say() { local l="[$(stamp)] $*"; echo "$l"; [ -d "$AUTO" ] && echo "$l" >> "$LOG"; }
detail() { [ -d "$AUTO" ] && echo "[$(date '+%m-%d %H:%M')] $*" >> "$DETAILS"; }
took() { local m=$(( ($(date +%s) - $1) / 60 )); [ $m -ge 60 ] && echo "$((m / 60))h $((m % 60))m" || echo "${m}m"; }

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
if [ -f "$AUTO/LOCK" ] && kill -0 "$(cat "$AUTO/LOCK")" 2>/dev/null; then say "Another loop is already running, so this one isn't starting."; exit 1; fi
echo $$ > "$AUTO/LOCK"
rm -f "$AUTO/STOP"
say "Loop started: $CYCLES cycle(s), up to $MAX_STAGES fixes per cycle, $DUELS duels per pairing."

# Keep the PC awake while the loop runs (the 2026-12-01 run slept for 3 h mid-duel and its bots timed out).
# It watches this bash's Windows pid and quits when the loop is gone (bash's kill doesn't reach the PowerShell process).
powershell -NoProfile -ExecutionPolicy Bypass -File "$(cygpath -w "$ROOT/$HERE/keep-awake.ps1")" -ParentPid "$(cat /proc/$$/winpid)" &
AWAKE=$!
cleanup() { taskkill //F //PID "$(cat /proc/$AWAKE/winpid 2>/dev/null)" >/dev/null 2>&1; rm -f "$AUTO/LOCK"; say "Loop finished."; }
trap cleanup EXIT

stopped() { [ -f "$AUTO/STOP" ] && { say "Stop requested: wrapping up (summary and cleanup still run)."; return 0; }; return 1; }

# A headless Claude session on a prompt file; its last message goes to the cycle folder. While it runs, the log's new
# lines (the session's proposals) are echoed to the terminal. Leaves its STATUS line in $STATUS_TEXT.
session() { # $1 prompt file, $2 output name, $3.. extra text
  local prompt=$1 out=$2; shift 2
  local text; text="$(cat "$prompt")"$'\n\n'"$*"
  local args=(-p "$text" --permission-mode "$PERM_MODE" --output-format text)
  [ -n "$MODEL" ] && args+=(--model "$MODEL")
  [ -n "$BUDGET_USD" ] && args+=(--max-budget-usd "$BUDGET_USD")
  rm -f "$AUTO/STATUS"
  detail "session $out started (output: $CYCLE/$out.txt)"
  tail -n0 -f "$LOG" 2>/dev/null & local tailer=$!
  claude "${args[@]}" > "$CYCLE/$out.txt" 2>&1
  kill $tailer 2>/dev/null; wait $tailer 2>/dev/null
  STATUS_TEXT=$(head -1 "$AUTO/STATUS" 2>/dev/null | sed -E 's/^STATUS: *//' | head -c 300)
  detail "session $out ended: ${STATUS_TEXT:-no STATUS written}"
}

check_result() { # one plain line from a groups file: "X of Y saved decisions replay correctly; N different causes, biggest B"
  local first total ok causes big
  first=$(grep -m1 "replay with no miss" "$1")
  [ -z "$first" ] && { echo "nothing to check"; return; }
  ok=$(echo "$first" | sed -E 's|^([0-9]+)/.*|\1|'); total=$(echo "$first" | sed -E 's|^[0-9]+/([0-9]+).*|\1|')
  causes=$(grep -oE "^\(([0-9]+) distinct" "$1" | grep -oE "[0-9]+"); big=$(biggest_group "$1")
  if [ "$ok" = "$total" ]; then echo "all $total saved decisions replay correctly"
  else echo "$ok of $total saved decisions replay correctly; the misses have ${causes:-?} different cause(s), the biggest covers $big"; fi
}

recheck() { # $1 tag: rechecks the cycle's round-robin dumps and the live dumps with the current exe
  local exe t0; exe=$(cat "$AUTO/EXE"); t0=$(date +%s)
  [ "$1" = 0 ] && say "Checking whether the search can replay every saved decision (can take an hour)..." \
               || say "Rechecking every saved decision with fix $1 in (can take an hour)..."
  $TOOLS/replay-recheck.sh "$RR" "$CYCLE/rr-$1.txt" 20 "$exe" > "$CYCLE/rr-$1.groups.txt"
  $TOOLS/replay-recheck.sh BotTest/duel-logs/replays "$CYCLE/live-$1.txt" 20 "$exe" > "$CYCLE/live-$1.groups.txt"
  say "  Simulator duels: $(check_result "$CYCLE/rr-$1.groups.txt") ($(took $t0))."
  say "  Live games: $(check_result "$CYCLE/live-$1.groups.txt")."
  detail "recheck $1: rr $(head -1 "$CYCLE/rr-$1.groups.txt"); live $(head -1 "$CYCLE/live-$1.groups.txt")"
}

biggest_group() { # dumps in the biggest cause group of a groups file (0 when none)
  awk 'NR>1 && $1 ~ /^[0-9]+$/ {print $1; exit}' "$1" | grep . || echo 0
}

build() { # $1 short name (files), $2 label for messages; on failure one fix-build session, then one more try
  $HERE/build.sh >> "$CYCLE/build.txt" 2>&1 && { detail "built $(cat $AUTO/EXE)"; return 0; }
  say "The simulator didn't build ($2); a session is fixing the build..."
  session $HERE/fix-build.md "fix-build-$1" "Build output: $CYCLE/build.txt"
  $HERE/build.sh >> "$CYCLE/build.txt" 2>&1 && { say "  Build fixed."; detail "built $(cat $AUTO/EXE)"; return 0; }
  say "  The build still fails, so the loop stops here (errors in the cycle's build.txt)."; return 1
}

for ((c=1; c<=CYCLES; c++)); do
  stopped && break
  STAMP=$(date +%Y-%m-%d_%H%M)
  CYCLE=$AUTO/cycle-$STAMP; mkdir -p "$CYCLE"
  say ""
  say "=== Cycle $c of $CYCLES ==="
  detail "cycle $c folder: $CYCLE"
  build start "start of cycle $c" || break
  if [ $c -eq 1 ] && [ -n "$RR_DIR" ]; then
    RR=$RR_DIR
    grep -h "stalled\|ERROR\|simulator error" "$RR"/*.console.txt 2>/dev/null | sed -E 's/.*(duel [0-9]+:)/\1/' | sort -u > "$CYCLE/duel-errors.txt"
    say "Reusing the earlier round robin ($(grep -c "^done" "$RR/progress.txt" 2>/dev/null) pairings finished, $(grep -c . "$CYCLE/duel-errors.txt") duel error(s))."
    detail "round robin reused: $RR"
  else
    # Old runs are superseded by the changed bot (memory: supersede-old-duels).
    mkdir -p DuelSim/out/_superseded
    for d in DuelSim/out/rr-*; do [ -d "$d" ] && mv "$d" DuelSim/out/_superseded/; done
    RR=DuelSim/out/rr-$STAMP
    t0=$(date +%s)
    say "Round robin started: every deck against every other, $DUELS duels each, $PARALLEL pairing(s) at a time."
    detail "round robin folder: $RR"
    RR_LOG=$LOG $TOOLS/roundrobin.sh "$RR" "$DUELS" "$PARALLEL" "$(cat $AUTO/EXE)" 3>&1 > "$CYCLE/roundrobin.txt" 2>&1
    grep -h "stalled\|ERROR\|simulator error" "$RR"/*.console.txt 2>/dev/null | sed -E 's/.*(duel [0-9]+:)/\1/' | sort -u > "$CYCLE/duel-errors.txt"
    say "Round robin finished after $(took $t0): $(grep -c . "$CYCLE/duel-errors.txt") duel error(s) (stalls or simulator errors)."
  fi
  echo "$RR" > "$AUTO/RR"; echo "$CYCLE" > "$AUTO/CYCLE"
  stopped && break
  recheck 0
  for ((s=1; s<=MAX_STAGES; s++)); do
    stopped && break
    big=$(biggest_group "$CYCLE/rr-$((s-1)).groups.txt"); live=$(biggest_group "$CYCLE/live-$((s-1)).groups.txt")
    if [ "$big" -lt "$SMALL" ] && [ "$live" -lt "$SMALL" ] && [ ! -s "$CYCLE/duel-errors.txt" -o $s -gt 1 ]; then
      say "What's left is small (no cause covers $SMALL or more decisions), so no more fixes this cycle."; break; fi
    git diff > "$CYCLE/before-stage-$s.diff"
    say "Fix $s: a session is looking into the biggest remaining problem..."
    session $HERE/fix-stage.md "stage-$s" "Stage $s of this cycle (you are Fix $s in the log). Cycle folder: $CYCLE. Round-robin run: $RR. Groups: $CYCLE/rr-$((s-1)).groups.txt (full output $CYCLE/rr-$((s-1)).txt) and $CYCLE/live-$((s-1)).groups.txt (full $CYCLE/live-$((s-1)).txt). Duel errors (stalls, simulator errors): $CYCLE/duel-errors.txt."
    case "$STATUS_TEXT" in
      fixed*)     say "  Fix $s done: ${STATUS_TEXT#fixed }";;
      "not fixed"*) say "  Fix $s didn't work out: ${STATUS_TEXT#not fixed }";;
      blocked*)   say "  Fix $s is stuck and needs you: ${STATUS_TEXT#blocked}"; break;;
      *)          say "  Fix $s ended without saying how it went (see the cycle's stage-$s.txt).";;
    esac
    build "$s" "after fix $s" || break 2
    recheck $s
  done
  say "Writing the report for cycle $c..."
  session $HERE/review-stage.md review "Cycle folder: $CYCLE. Round-robin run: $RR. Last recheck: the highest-numbered rr-*.groups.txt / live-*.groups.txt in the cycle folder."
  say "  Cycle $c report written."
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
say ""
say "$(head -1 "$AUTO/BOTTEST-BUILD.txt")"
say "Writing your summary..."
session $HERE/final-summary.md final-summary
if ls DuelSim/out/SUMMARY-*.md >/dev/null 2>&1; then
  say "Summary ready: $(ls -t DuelSim/out/SUMMARY-*.md | head -1). Cleaning up the run logs."
  $HERE/cleanup.sh --from-loop
else
  say "No summary was written; the logs are kept in $AUTO."
fi
