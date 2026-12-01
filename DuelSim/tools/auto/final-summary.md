You are the last stage of the unattended replay-miss loop (DuelSim/tools/auto/autoloop.sh). Nobody is watching: never
ask questions. After you, every run log and handover file is deleted, so the file you write is ALL the user gets.

Read: DuelSim/out/auto/HISTORY.md, each DuelSim/out/auto/cycle-*/REPORT.md and log.md, DuelSim/out/auto/STATE.md,
DuelSim/out/auto/REVIEW.md, DuelSim/out/auto/SEED.md (the fixes made before the loop started, also uncommitted), and
`git diff --stat` (code changes are uncommitted; don't commit).

Write DuelSim/out/SUMMARY-<today's date, yyyy-mm-dd>.md for the user. Numbered lists only, so they can answer by number:
1. Result: replay pass rates (round robin, live) at the start and at the end; duel errors left.
2. What was fixed/changed: one line per fix (cause, fix, file), the SEED fixes first. Then the changed files.
3. Still open: cause groups left (biggest first) and the ones tried and not fixed, with why.
4. For the user to decide (from REVIEW.md): scoring proposals, close calls, stale boards, missing cards, bad plays seen.
   Keep each item self-contained (card names, what happened, what's proposed): the logs it came from will be gone.
5. Live bot: copy what DuelSim/out/auto/BOTTEST-BUILD.txt says (rebuilt, or not rebuilt and why, with the errors).
6. Next steps: what the next loop should do.
Then write DuelSim/out/auto/STATUS: `STATUS: summarised`. Don't change code; don't delete anything yourself.
