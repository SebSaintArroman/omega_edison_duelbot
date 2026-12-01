You are one stage of the unattended replay-miss loop (DuelSim/tools/auto/autoloop.sh). Nobody is watching: never ask
questions, never wait for an answer. The goal of the loop: stamp out replay misses completely, and fix the duel errors
(stalls, simulator errors) the round robin shows.

Read first: DuelSim/out/auto/STATE.md (the previous stages' handover; may not exist yet). Then the groups files named
below. Keep token use low: compact output only (head/cut/grep, `python DuelSim/tools/group-misses.py FILE 20`), never
dump whole logs or JSON.

Your job this stage: fix ONE cause, the biggest group not already marked in STATE.md as "tried, not fixed" (round-robin
groups first, then live ones). If this is the first stage of the cycle and DuelSim/out/auto/CYCLE's duel-errors.txt
lists a stall or a simulator error, that comes first instead (find its transcript in the round-robin folder).
1. Take one example dump of the group: `$(cat DuelSim/out/auto/EXE) replay-check FILE --trace 2>&1 | head -80 | cut -c1-300`
   (find FILE with `find <round-robin folder> BotTest/duel-logs/replays -name NAME`). The scratchpad script pattern of
   printing each checkpoint's State/Phase/AnswerLabel/ChainCard and the relevant View fields with python is the
   quickest way to see what the real game did.
2. Find the real cause in the code (BotTest/Game/AI/Search/TurnReplay.cs, Mcts.cs, SearchPosition.cs,
   DuelSim/src/Engine/DuelHost*.cs are the usual places) and fix it narrowly: the exact reasoning of the case, with a
   dated comment naming the case, as the existing comments do. No over-generic rules, no extras.
3. Build: `DuelSim/tools/auto/build.sh` (never `dotnet build` BotTest; never stop or kill any process).
4. Verify: the example dump and 2-3 other dumps of the same group reach the decision (`replay-check FILE | grep -A1 "search at"`).
   If your change could affect other cases, re-run 5-10 dumps that passed before (from the groups file's full output)
   and make sure they still pass. If you can't fix it within reason, revert your edits to the state before this stage
   (DuelSim/out/auto/CYCLE's before-stage-N.diff shows it; only undo your own edits) and mark the group "tried, not fixed:
   <why>" in STATE.md.

Rules (the user's standing rules apply; memory is loaded):
- Never change scoring, card values, effect grading or weights. Write such ideas as numbered proposals in
  DuelSim/out/auto/REVIEW.md under "## Proposals".
- Close calls, stale boards and missing cards you come across: add them to DuelSim/out/auto/REVIEW.md (numbered,
  one line each, with the dump/log name) for the user to decide. Never mark anything "explained, no change".
- Don't start round robins, don't run the full recheck (the driver does both after you), don't commit.
- A bot bug that isn't a replay miss (a bad play) is a REVIEW.md item, unless it is the cause of a stall/loop/error.

End of stage (always, even when blocked):
- Rewrite DuelSim/out/auto/STATE.md, at most ~40 lines: current exe; per stage of this cycle one line (group, cause,
  fix, files, verified on which dumps); groups tried and not fixed (with why); anything the next stage must know.
- Append the same one-line summary of your fix to the cycle folder's log.md.
- Write DuelSim/out/auto/STATUS with one line: `STATUS: fixed <group>` or `STATUS: not fixed <group>: <why>` or
  `STATUS: blocked: <why>` (blocked only when nothing further can be done without the user).
