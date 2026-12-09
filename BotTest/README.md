# Live duel bot

`Program.cs` starts the AI Room and connects its controls to the live bot. Start the bot with `Launch-DuelBot.ps1` from the repository root. See the [architecture guide](../docs/architecture.md) for rule and scoring ownership.

Set `DUELBOT_DECISION_TIMINGS=1` before launching to log the time from polling Omega through sending each answer. The terminal's `decision-timing` entries show board and prompt reads, the decision, logging and the response request separately. Search worker timings are in the duel log.

## Scoring table

Edit [scoring-table.csv](scoring-table.csv) in a spreadsheet or text editor and restart the bot. Each row is a named value. Each deck/state column is a complete scoring set. For example, editing `LineRules.LineScoring.DustshootBonus` under `MachinaJinzo@Desperate` affects only that combination. Keep every cell populated and save as comma-separated CSV with a period for decimal values.

The table covers rule holds and probabilities, line and board scoring, card effect weights, scoring curves and the default action scorer. Rule conditions and game legality live in code. Repo builds read the source table and standalone builds use the copy beside the executable. The columns are loaded once and static scoring reads use indexed numeric values.

The second segment of each key names what the number feeds. A deck brain's numbers declare it (`[Tunable(..., Group = TableGroups.X)]`): `CardEvaluation` (what cards, picks and positions are worth), `OpponentModeling` (reads of their side), `StrategicState` (risk tolerance, push or save), `Search`, `LineScoring` (costs the search charges a whole line for its shape) and `RuleParams` (a rule's own thresholds, chances, costs and bonuses). For example, `BlackwingBotBrain.RuleParams.HandToGraveWithOutletChance`.

Rule rows put the kind last, so a rule's rows sit together: `DeckBotBrain.deck.ryko-for-big-play.FireChance` and `...FollowBonus`. `FireChance` is a rule's chance of firing (1 always, 0 off) and `HardRule` a hard rule's on/off switch (the search filters its moves, so it has no weight). `BreakCost` is what a search line pays for making a move the rule forbids, and `FollowBonus` what a line pays for not making the move the rule wants (a bonus for following it). A rule that only picks the brain's own move (the move the search compares its best against, kept on close calls) registers no hold, so the search charges nothing for ignoring it: it has a single `BrainPick` row, its chance of firing, and no weight row. `PlayCost` marks a cost the turn planner uses to rank plays.

To import an archived set of legacy files, point `DUELBOT_TUNING` at its base file and run `DuelSim scoring-table <new-file.csv>`. The command refuses to overwrite an existing table. Explicit DuelSim experiments can still use their own key-value profile files.

`DuelSim search-bench --scenario <file.json> --state Desperate` selects a search scoring state for testing. A search uses its root strategic state for static scoring. The brain playing each simulated decision selects its own state for instance parameters and rule holds.
