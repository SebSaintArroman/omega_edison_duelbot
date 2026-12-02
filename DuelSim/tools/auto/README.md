# Automated replay-miss loop

Runs round robins, finds replay misses and duel errors, fixes them in fresh headless Claude sessions, writes one
summary for you, then deletes the run logs. Nothing to do in between.

## Start (one command)

Paste into any PowerShell window (it moves to the repo and allows the script for this run only):

```
cd C:\Users\Seb\Documents\GitHub\omega_edison_duelbot; powershell -ExecutionPolicy Bypass -File .\Start-AutoLoop.ps1
```

(add options at the end, e.g. `... .\Start-AutoLoop.ps1 -Cycles 3 -Stages 6 -Duels 2 -Parallel 1`; from Git Bash: `DuelSim/tools/auto/autoloop.sh 3 6 2 1`).

That's all. It handles:

1. **Login:** the first time, it runs `claude setup-token` (approve it in the browser once) and asks you to paste the
   token it prints. It's saved in `~/.claude/autoloop-token` (outside the repo, owner only) and loaded on every later run
   without asking. To make a new one, delete that file. A login check runs before anything long starts.
2. **Builds:** DuelSim before each cycle and after each fix; BotTest's Release build at the end, for the live bot. If the
   bot is running then, it isn't stopped: the summary tells you to run `.\Launch-DuelBot.ps1 -Build`.
3. **Permissions:** sessions run with `--permission-mode auto`. If the summary says sessions got stuck on blocked
   commands, run with `PERM_MODE=acceptEdits` (plus allow rules) or `PERM_MODE=bypassPermissions` (your risk), from Git Bash.

Arguments, all optional: cycles (default 3), fix sessions per cycle (6), duels per pairing (2), pairings at a time (1: keep it there, parallel duels starve each other's search and the bot plays worse than live).

Optional settings (Git Bash), put in front of the command:

1. `PERM_MODE=...` permission mode for the sessions (default `auto`).
2. `MODEL=...` model for the sessions (default: Claude Code's).
3. `BUDGET_USD=...` spending cap per session.
4. `SMALL=3` a cycle stops fixing when every cause group has fewer dumps than this.
5. `RR_DIR=DuelSim/out/rr-...` (or `-RrDir ...` in PowerShell) reuse an existing round-robin folder for the first cycle instead of running a new one.

## Watching it

1. The terminal shows what the loop is doing in plain English, plus a live line during round robins (pairings done,
   and the duel and turn each one is on).
2. The same lines go to `DuelSim/out/auto/autoloop.log`: duel results, check results, and each fix's plan (the problem,
   why it happens, the change) written before the fix is tested. Nothing waits for you; it's there to follow along.
   To watch it from another window: `Get-Content DuelSim\out\auto\autoloop.log -Wait -Tail 20`.
3. The technical side (folders, exe paths, raw status lines) goes to `DuelSim/out/auto/details.log`.

## Stop

`New-Item DuelSim\out\auto\STOP` (PowerShell) or `touch DuelSim/out/auto/STOP` (Git Bash) stops the loop gently: the current step finishes, then the summary and the cleanup still run.
Only one loop can run at a time (a lock file).

## What each cycle does

1. Builds DuelSim into a fresh `DuelSim/bin/Auto/<stamp>` folder (never locked by a running exe).
2. Runs a fresh round robin, keeping the PC awake.
3. Rechecks the round-robin and live replays and groups the misses by cause (no tokens used).
4. Up to `MAX_STAGES` fresh Claude sessions, each fixing the biggest cause group (stalls and simulator errors first):
   fix, rebuild, verify on example dumps, hand over through `DuelSim/out/auto/STATE.md`. The script saves a diff and
   rechecks between sessions. A broken build gets its own fix session.
5. A review session writes the cycle's report.

The sessions follow your standing rules: narrow fixes only; no scoring, card-value or weight changes (those become
numbered proposals); close calls, stale boards, missing cards and bad plays are collected for you; no BotTest builds,
no commits, never killing processes.

## At the end

You get one file: `DuelSim/out/SUMMARY-<date>.md`, with:

1. Replay pass rates at the start and at the end.
2. Every fix and change (including those made before the loop, from `DuelSim/out/auto/SEED.md`).
3. What's still open.
4. Items for you to decide.

Then `cleanup.sh` deletes everything else in `DuelSim/out` (old handoffs and previous runs included) and the loop's
builds. It keeps `DuelSim/dataset/positions.db` and `BotTest/duel-logs`, and refuses to delete anything without a summary.
You can also run it by hand: `DuelSim/tools/auto/cleanup.sh` (it refuses while a loop or a DuelSim process is running).

## Files

1. `Start-AutoLoop.ps1` (repo root) the one-command starter; `autoloop.sh` the driver.
2. `build.sh` builds DuelSim into a fresh folder and records the exe in `DuelSim/out/auto/EXE`.
3. `fix-stage.md`, `fix-build.md`, `review-stage.md`, `final-summary.md` the session prompts: edit these to change
   what the sessions do.
4. `cleanup.sh` the end-of-run cleanup.

While it runs: `DuelSim/out/auto/autoloop.log` shows progress, one line per step.
