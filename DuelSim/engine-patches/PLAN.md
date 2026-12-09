# Search from the decision, not from the turn's start

Decided 2026-12-01. The search used to rebuild the board at the start of the turn and play the turn out to the decision;
every gap in that play-through made the line miss (456 round-robin decisions: none replayed cleanly). From now on:

1. **Build the board at the decision directly.** The engine starts inside the turn, in the right phase, with the board placed.
2. **Replay only the current chain**, if there is one (and the attack in progress in the Damage Step).
3. **Correct hidden cards with insert and replace**, mid-chain, when it becomes apparent they're needed (a searcher with no
   target in the guessed deck, a card the real game reveals).
4. **Recreate the effects still applied from earlier in the turn.** Non-negotiable; the engine is modified as needed.

## Engine changes (ygopro-core 9cd0936 + `duelsim-mid-turn.patch`)

The engine source is `DuelSim/vendor/ygopro-core` (its own git clone, not tracked here): apply the patch there and build
`ocgcore.sln` target `ocgcoreshared`, Release x64 (VS 2022 Build Tools). The shipped `vendor/ocgcore-x64/ocgcore.dll` is
NOT replaced yet; `DuelSim/bin/MidTurn` holds a test build with the new DLL. `DuelSim engine-selftest` checks it.

Done (`DuelSim engine-selftest`: 39/39 checks pass):
1. `OCG_StartDuelAt(turn player, turn, phase, entry, Normal Summons used, Battle Phases done, phase after battle)`: every
   phase (Draw, Standby, Main 1, Battle start, Battle Step, Battle end, Main 2, End), entered at its start, open, or end
   (end-of-phase triggers first: Gladiator Beasts at the end of the Battle Phase).
2. `OCG_DuelMoveCardSilent`, `OCG_DuelRemoveCardSilent`: no event, trigger, message or shuffle. With `OCG_DuelNewCard`
   (adds a card mid-duel) that's insert / remove / replace / move.
3. `OCG_DuelSetCardTurnState` (the turn a card arrived, its attack declarations) and `OCG_DuelAddCardBattle` (attacked /
   battled / declared on, both sides). Statuses and flag effects come from Lua (`Card.SetStatus`,
   `Card.RegisterFlagEffect`); once-per-turn uses from Lua too (count limits spent at load: nothing recharges them now,
   since the duel no longer starts at a turn's beginning).

4. `OCG_DuelGhostResolve` (point 4): an effect resolves again with every game action suppressed (`field::emplace_process`
   drops the action processes and reports success: cards affected / amount); its chain link, targets and their relation
   to it are set up as in a real resolution; what it registers stays, with its resets. Tested: Rush Recklessly's +700
   lands and ends with the End Phase; MST destroys nothing.

Still to come in the engine:
1. The Damage Step: build at the Battle Step, then replay the attack in progress (point 2's rule for battles).

## Point 4: effects applied earlier in the turn

What the bot knows live: every chain link that resolved this turn (card, effect, targets, the choices made). What the board
can't show: the effects those resolutions registered ("+500 ATK until the End Phase", "can't be destroyed this turn",
"can't attack", ...).

Engine feature (built 2026-12-01), "ghost resolution": re-run each resolved effect's operation in a mode where only effect
registration happens. Moving, destroying, drawing, damage, summoning, LP changes are all suppressed (the board is already
built in its after-state); the operation's prompts are answered from the record; its targets are set from the record. What
the operation registers (with its resets) lands on the built board as in the real game. Generic: no per-card work.

Fallback where a ghost resolution can't run (an operation that depends on a card no longer there): the visible part is
reapplied generically (ATK/DEF as shown, through a final-value effect until the End Phase).

## C# side (after the engine)

1. Position builder: from the bot's view at the decision (both sides' zones, counters, equips, this-turn state) to a puzzle
   script + `StartAt`, instead of the turn-start snapshot + `SkipTurns` workarounds.
2. Chain replay: the chain's links activated again (targets from the record), with hidden-card correction when a link
   can't be activated (engine probe for what qualifies, then insert).
3. Checks: `replay-check` reports per decision how it was built and every correction made, so the corrections don't hide
   real bugs.

### Done (2026-12-02), DuelSim only (bin/MidTurn); BotTest compiles the same code but its shipped DLL keeps the old path

1. **Mid-turn start in the search duel.** `DuelHost.MidTurn` (`src/Engine/MidTurnStart.cs`): after the puzzle loads, the
   ghost resolutions run to the end (their prompts answered: `DuelHost.GhostAnswer`, else the engine's first safe answer),
   then the after-ghosts fix-up (current ATK/DEF against the rebuilt card: the visible-part fallback of point 4), each card's
   turn state (`SetCardTurnState`: arrived this turn, attacks declared) and battles (`AddCardBattle`), then `StartAt`. Only
   when the loaded DLL has the new exports (`OcgDuel.SupportsMidTurn`); otherwise nothing changes.
2. **Position builder.** `SearchView.MidTurnPhase/MidTurnPlayer/Ghosts` -> `SearchPosition` (`BuildMidTurnStart`). In a
   mid-turn position `ToLua` drops what `StartAt` now does natively: no skipped turns, the Normal Summon passed to the
   engine, used once-per-turn effects spent at load (no turn start recharges them), ATK/DEF fixed after the ghosts. The
   engine turn numbers stay as before (ours 3, or 1 on the duel's first turn; theirs 2). Their monsters that attacked are
   marked too (their turn isn't replayed any more).
3. **Built at the decision, replaying only what opened its window.** `TurnReplay.AtDecision(turn, from, ...)`: the board is
   the view at checkpoint `from` as it is (this turn's state kept, no draw to come), started open in that checkpoint's phase
   (Omega's Battle Phase as the Battle Step); the checkpoints from there on are replayed with the existing cursor (our
   answers, their moves guided). `StartCandidates`: the root itself first, then earlier checkpoints, skipping any board with
   a chain open on it (their link reported, or a Normal/Quick-Play Spell or Normal/Counter Trap face-up in a spell/trap
   zone). The latest start whose probe lines reach the root is used; an attack under way at the start is replayed (its
   attacker may attack). Our Normal Summon counts as used once an answer of ours summoned or set (the view's flag lags).
4. **Ghost links (point 4), ours only.** Every chain answer / Main Phase activation of ours before the start: card, effect
   (the answer's description; the same index under the card's other ids; 0 = its only effect with an operation), targets
   (the field cards our picks right after it took). Their links: Omega doesn't say which card a link of theirs is or its
   effect, so they aren't ghosted yet (their visible ATK/DEF changes still come back through the fix-up).
5. **replay-check** (modified engine loaded, default): per decision, which start was used ("built at the decision" or "n
   checkpoint(s) before"), the ghosts, the lines that reached the root, the misses; "NO START reached the decision" with
   each start's first miss; "FELL BACK to the turn's start" when only the old replay reached it. `--turn-start` runs the old
   replay; `--max-back N`, `--probe N` set the ladder.

6. **Fixes the batches showed (generic):** the turn's used once-per-turn effects come from our activation answers too (the
   view's mask lags); our monsters the root's battle command offers to attack can attack (a multi-attacker's extra attacks
   come from its summon), as many as offered; our attack in progress at the start is replayed from the battle command that
   declared it; Omega's extra same-board chain windows (more than the engine gives in one attack) collapse into the root
   when all that's left before it are passes on its board (old replay path too).

7. **Hidden-card correction (point 3, 2026-12-02).** `TurnReplay.CorrectHiddenCards`: each spell/trap of theirs dealt into their
   hand that the replayed checkpoints show them activating is probed on the built board with the engine's own check
   (`Effect.IsActivatable`, hand rule neglected); when it fails, the cards of their possible lists (`OpponentDeckPredictor.
   MainDeckPool`, most played first, up to 300) go into their deck one at a time (`OCG_DuelNewCard`, then
   `OCG_DuelRemoveCardSilent` if it didn't help) until it passes, and that card is kept in their deck. The card's own script
   decides what qualifies (Reinforcement of the Army found D.D. Warrior Lady; E - Emergency Call, Elemental HERO Neos Alius).
   Reported per decision. (Calling a target function raw crashed the engine: MST's reads the activating effect.)
8. **Undoing the event that opened the window (2026-12-02).** Start variants, probed after the plain start:
   - their attack in progress undone (`AttackUndo`): the defender's monster that was on the field as the turn began, now in the
     graveyard, back in its zone as the target; or as a direct attack, only its damage back (Omega names no target once it has
     left, so both are tried). The guide declares that attack again first. (Gorz: four decisions reach now.)
   - their summon undone (`SummonUndos`, their turn's chain windows): a face-up monster of theirs that wasn't there as the turn
     began back to their hand (Extra Deck), their Normal Summon free; the guide summons it again. (Their Torrential window.)
9. **Ghost resolution replays the whole activation (engine, 2026-12-02).** Cost and target run too (actions suppressed, prompts
   answered), the recorded targets then put back in place of what the target function picked, and the effect's once-per-turn
   count spent: a union's once-per-turn flag is registered in its target function, so Gearframe's equip was offered again.
   `engine-selftest` 39/39.
10. **Mid-chain replan dumps** written from now on carry the turn's checkpoints (TurnLog.SaveMidChainDump), and replay-check builds
   them at the decision like any other; the 11 saved ones have none and stay on the old anchor replay.

11. **Their trigger as chain link 1 (2026-12-02; replaces a wrong first version).** The round-robin dumps are DuelSim duels: same
   engine, so "Omega asks it differently" was wrong. Dupe Frog was link 2 on Shura's trigger; the line had Shura decline, and the
   search accepted the lone yes / no as the root (removed). Now their optional trigger is used when the board is already our next
   window's and that window hasn't come (TurnReplay: opensWindow).
12. **replay-check gives the search no brain answer.** A dump doesn't record it; the first option stood in, and as the brain's
   answer it took the first LineValueVisits (30) lines, so "don't chain" got 29 of 30 lines in every chain window. Without one,
   lines split by score (Dupe Frog 30 / 30; Torrential 58 / 2 at -9.9 vs +10.0 card units). Live searches weren't affected.

13. **Already attacked.** A built board now tells DuelHost which monsters attacked earlier (`_attackedThisTurn`); without it GorzWaits
   saw a bigger attacker still to come and Gorz got 0 lines.
14. **Build problems are printed** (`BUILD PROBLEM`): failed ghosts and script errors were collected but never shown before.

**Result 2026-12-02, corrected** (report: `DuelSim/out/replay-check-2026-12-02.md`): 418 of 456 reach the decision in every line,
but 52 of those have a build problem (an earlier effect not recreated), so 366 are clean with nothing missing. A match compares the
board and the options, not what is on the chain, so a wrong chain can still pass as clean (that is how the Dupe Frog error got in).

### Open (next)

0. Point 4 is not met yet: failed ghosts in 54 decisions (Card Trooper 17, Dark Grepher 10, Dimensional Prison and others by script
   error). And compare the chain itself at the root (the DuelSim transcripts have it).
1. Windows in their turn opened by moves we can't see (no board change: a monster's ignition effect, an activation that left
   nothing): their earlier plays from the earliest start tried still miss (8).
2. Ghost prompts answered from the record (now: the engine's first safe answer; the choice mostly feeds suppressed actions).
3. Live wiring (every live search): same ladder, once the shipped DLL is the modified engine.
4. Their chain links aren't ghosted (Omega doesn't name them).
5. Cleanup when done: delete the 2026-12-01 baseline run and everything in out/_superseded (user, 2026-12-02).

## Saved boards and best-line scoring (2026-12-02: the defaults, live and DuelSim; the shipped DLL is the modified engine)

(The `DUELSIM_SNAP` / `DUELSIM_BEST` / `DUELSIM_RANK` switches below are gone; `replay-check --no-saved` turns saved boards off.)

1. **Saved boards** (`DUELSIM_SNAP=1`). Everything a duel allocates (C++ and Lua) lives in one block (`duelsim_arena.cpp`; add it to
   `build/ocgcoreshared.vcxproj`). Per decision: `OCG_DuelsimPool` makes the cards ahead (initial_effect run; most copies any of 24 sample
   deals has), `OCG_DuelsimSave` keeps the block; each line `OCG_DuelsimRestore` copies it back (2.7 MB, ~0.25 ms) and reseeds, then
   `Debug.AddCard` deals from the pool, so hidden cards are still dealt afresh. Checked with `DUELSIM_RESEED=1` (message hash, `--timings`):
   83 of 88 decisions searched; 82 identical to the reused engine message for message; the other (MiracleVayu/Machina, hsel 26: their two
   End Phase discards in another order) is identical to a fresh engine per line (`DUELSIM_FRESH=1`), i.e. the reused engine leaks state
   between lines there. Failed lines no longer rebuild the engine (26 ms).
2. **Scoring** (`DUELSIM_BEST=1`, `MctsNode.Backed`): our decisions their best answer (kept by score less a standard error, 4+ lines),
   theirs / whether they respond at all ("@" sub-nodes) the average by edge lines, an answer not always on offer by its share.
   `DUELSIM_RANK=1`: root lines shared by rank (1, 1/2, 1/3...). `replay-check --verify N`: the finished plan on fresh deals;
   `--focus N`: N lines per root answer. Not reached yet: splitting by what a draw shows; chain decisions (boards not trusted).
3. **Old scoring fault**: an answer needed 90% of all lines through its node, "@" lines included, so a node with over ~10% response lines
   was read as a plain average.

### Ghosts and the chain check (2026-12-02)

1. Effect numbers: the engine's are id * 2^20 + index, the answers' id * 16 + index, so every multi-effect card's ghost failed. Both tried
   now; a card off the board resolves from a stand-in copy; a Spell/Trap answer without a number means its activation. "No such card /
   effect" and "not on the board" failures: 51 -> 0. Left: 14 script errors (Dimensional Prison 9, War Chariot 3, Goyo 2: no target).
2. DuelSim dumps record the real chain (`ReplayDump.File.RealChain`); replay-check prints REAL CHAIN right / WRONG. New duels
   (`out/rr-2026-12-02-chains`): 82 of 85 reached, 81 chains right, 1 wrong (_126: Gale's effect used a second time; their used
   once-per-turn effects aren't known). `tools/chain-check.py` compares old dumps with transcripts (mostly undecided).
3. A window whose real chain had reported targets needs a link of theirs with them: 3 false cleans (D.D. Crow / set card answering a link
   targeting Sirocco) now count as not reached (the Vayu activation needs a fitting hidden Extra Deck card).
4. All 456 old decisions: 417 reached cleanly. 4 stale boards: all Gearframe's "negated" status changing in an attack without a message.

### Live wiring (2026-12-02): the board is built at the decision in every live search

1. `Planning/DecisionStart.cs`: chain windows, picks, yes/no, the rule gate's check and mid-chain replans use `TurnReplay.FindStart`
   (shared with replay-check); main and battle decisions the decision's own board. None reaches it: the old replay / plain rebuild, logged.
2. Their used once-per-turn effects (`TurnReplay.UsedIgnitions`): a window of ours in their Main Phase on an unchanged board, when one
   face-up card of theirs alone has such an effect. 82 of 82 chains right.
3. Stale boards 4 -> 0: Cyber Phoenix negating the Gearframe equipped to it; the engine checks placed cards again at StartAt.
4. Tree mismatches (DESYNC): battle decisions were filed under the rule-filtered moves; now under all the engine offers.
5. Saved decisions: 422 of 456 clean. Live, three duels (`out/rr-2026-12-02-live`, against the same pairings in `-chains`):
   searches no line reached 34 -> 3, DESYNC 30 -> 5. The position change left over (Blackwing Armed Wing after a
   replay) was DuelSim breaking the rule, not a board fault: with DUEL_STORE_ATTACK_REPLAYS the core doesn't count an attack that ends in
   a replay, so it offered a second attack and a position change. On Omega the attack counts as made (user; OcgApi.cs): the engine counts
   it now. Saved decisions from before with such a replay (rr-2026-12-02-live ..._029) show options the real game doesn't give.

6. What the real decision offers is allowed on its built board (user, 2026-12-02; `TurnReplay.AllowOffered`): position changes, Normal
   Summons / Sets and field effects clear the mark that blocks them, as attacks already did. Hand, graveyard, chain and ghost-spent effects: item 8.
7. The reverse (user, same day): a main or battle decision whose rebuilt board offers moves the real game doesn't is still the decision;
   they're never root answers (`Mcts.OnlyLive`), and off the board for the turn (`TurnReplay.Forbid`: no summon on offer = Normal Summon
   used, else an engine ban on that move), then probed again. Logged as "not possible in the real game, taken out".
8. Both ways for every activation (`TurnReplay.ProbeAndAdjust`): effects the real decision offers and the board lacks get their uses back
   (ghosts spend them) and their condition taken as met this phase (`SearchPosition.Allow`); a set card that can be activated wasn't set
   this turn. Chain windows: only when no start reaches them exactly, then adjusted, and they must end with every real answer. Extras at a
   chain window are only kept from the decision itself. Not possible: an effect with no legal target or cost on the board.

### Speed of our own code (2026-12-02)

1. Measured on the Dupe Frog decision, warmed up (one process searching it five times, 800 lines each): engine 1.6-1.9 ms, our code
   about 2.4 ms, load 0.65 ms, messages 0.26 ms per line. The old "5.5 ms ours" was mostly .NET warm-up: the first 800 lines cost about
   5.5 ms each in our code, later ones 2.4. The laptop's speed swings about 2x, so compare with the engine's time in the same run.
2. Done, message hashes identical: engine board lists read once per board version (`DuelHost.BoardList`); no waiting layer or extra lock on
   stored board reads (`GameField`, `DuelBotWrapper`); `SearchActions.LooseKey` remembered; `AttackerFor` without copies. Our code about
   4% faster once warm.
3. Done, DuelSim only: `System.Runtime.TieredCompilation.CallCountingDelayMs` = 0 (DuelSim.csproj). Our code in the first 800 lines about
   45% faster with item 2 (5.5 -> 2.9 ms), later lines unchanged. Set for BotTest too (BotTest.csproj, user 2026-12-02; not tested live yet).
4. Ruled out: garbage collection (about 0.15 ms of a line; 1.2 MB allocated per line), a bigger young generation, TieredPGO off (slower once warm).
5. `--timings` also prints the memory allocated and garbage collection pauses per line.
6. Second round, about 9% off a whole line (4.9 -> 4.4 ms; compare with the engine's time in the same run): `Debug.AddCards` (all cards in one
   text: loading 0.71 -> 0.59 ms), `OCG_DuelsimCodes` (a pile's codes), one monster-zone read per board version, the decision key built in
   one go, plain loops in `MainMoves.Allowed`, protection texts and deck counts remembered. The engine is built with
   `-p:WholeProgramOptimization=true` (link-time optimisation, roughly 5% of the engine): pass it to MSBuild every time.
7. **Memory order**: two engine results depended on where things lay in memory, so any change could flip them. Fixed: the ghost's choice among
   several effects (`OCG_DuelGhostResolve`: Call of the Haunted was sometimes not found) and the order phase / chain resets end effects
   (`duelsim_in_order` in field.cpp: the End Phase notices; same kind as the hsel 26 case above). Then also: card resets and replaced
   effects, disable checks, hand-shuffle hints, oath effects, forced quick effects and delayed quick effects. Checked with an engine that
   scrambles its memory addresses (a throwaway change to `bump` in duelsim_arena.cpp): all output identical. Left, order can't matter or
   isn't used by these decks: `rechargeable`, `spsummon_count_eff`, `uncopy`, `core.unique_cards` (check_unique_onfield).
8. Checked: all 520 hashes and all output equal to the same engine without the speed-ups (with the fixes of item 7 in both). Against
   the original engine only the order fix shows: 20 lines in one folder (Vayu-vs-MachinaControl); clean and chain counts unchanged.
9. Third round, about 4-5% off a line: cards read as fixed blocks (`OCG_DuelsimCards`; a card with targets, overlays or counters still uses the
   query), both field zones read once per board version with every field, no LINQ for empty lists in `ToDynamic`, the tree's own counters
   (`ConcurrentDictionary.Count` locks the whole dictionary, at every decision of every thread), the field cache read without its lock,
   fewer copies of `DynamicCard` (`in` parameters, id lists). All 520 hashes and all output equal to the engine after item 7.
10. Single further edits are now about 1% or less, below what one timing run can show.
11. Speed work stopped here (user, 2026-12-03). Next: a live session, which also tests the .NET setting in BotTest and the tree counters with several threads.

### Windows x64 engine build (2026-12-07)

The effect containers keep their ordered entries and use a bit mask to skip lookups for effect codes that cannot be present.
`Debug.AddCards` reads the common numeric input directly and uses stack storage for the usual small set of registered effects.

The x64 DLL was built with the VS 2022 `ocgcoreshared` Release target and `-p:WholeProgramOptimization=true`.
To rebuild with profile-guided optimisation, link an instrumented DLL with `/LTCG /GENPROFILE:PGD=<path>` and put it in an
isolated DuelSim build with the MSVC profiling runtime. Run `search-bench` on several of `DuelSim/scenarios` with
`--lines 180 --threads 1` to collect profiles from Main Phase, Battle Phase and chain prompts. Merge the collected profiles
with `pgomgr /merge`, then link with `/LTCG /USEPROFILE:PGD=<path>`. Run `engine-selftest` and repeat fixed-line searches
with `DUELSIM_RESEED=1` before copying the DLL into `vendor/ocgcore-x64`.
