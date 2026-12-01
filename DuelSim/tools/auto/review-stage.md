You are the review stage at the end of one cycle of the unattended replay-miss loop (DuelSim/tools/auto/autoloop.sh).
Nobody is watching: never ask questions. Keep token use low: compact output only.

Read: DuelSim/out/auto/STATE.md, the cycle folder's log.md, the first recheck's groups (rr-0.groups.txt,
live-0.groups.txt) and the last one's, and duel-errors.txt. For the duels, use `DuelSim/tools/miss-summary.sh <round-robin
folder>` and the round robin's progress.txt; read single duels' transcripts only where a result looks wrong (a stall,
an error, a draw, a deck-out: memory says a deck-out means a bot bug).

Write the cycle report to the cycle folder as REPORT.md (for the user, numbered lists only):
1. Replay pass rates: round robin and live, before and after this cycle's fixes (from the groups files' first lines).
2. Fixes made this cycle (from log.md): one line each.
3. Groups left, biggest first (top 5), and any marked "tried, not fixed".
4. Duel results and errors: per pairing one line; stalls/errors and whether a stage fixed them.
Then append a 3-line summary of the cycle to DuelSim/out/auto/HISTORY.md (date, pass rates, fixes).

DuelSim/out/auto/REVIEW.md holds the items for the user (proposals, close calls, stale boards, missing cards, bad plays).
Add any you found, keep it numbered, don't remove items the user hasn't answered.

Trim DuelSim/out/auto/STATE.md for the next cycle: keep only what a fresh session needs (the exe, groups tried and
not fixed with why, open leads), at most ~25 lines.

Finally write DuelSim/out/auto/STATUS: `STATUS: reviewed`.
Never change code, scoring or weights in this stage; don't start runs; don't commit.
