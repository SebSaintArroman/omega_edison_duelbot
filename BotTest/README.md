# Live duel bot

`Program.cs` starts the AI Room and connects its controls to the live bot. Start the bot with `Launch-DuelBot.ps1` from the repository root. See the [architecture guide](../docs/architecture.md) for rule and scoring ownership.

## Scoring table

Edit [scoring-table.csv](scoring-table.csv) in a spreadsheet or text editor and restart the bot. Each row is a named value. Each deck/state column is a complete scoring set. For example, editing `LineRules.LineScoring.DustshootBonus` under `MachinaJinzo@Desperate` affects only that combination. Keep every cell populated and save as comma-separated CSV with a period for decimal values.

The table covers rule holds and probabilities, line and board scoring, card effect weights, scoring curves and the default action scorer. Rule conditions and game legality live in code. Repo builds read the source table and standalone builds use the copy beside the executable. The columns are loaded once and static scoring reads use indexed numeric values.

The second segment of each key identifies its category. For example, `BlackwingBotBrain.Strategy.HandToGraveWithOutletChance` is a strategy parameter. `Rule` marks a rule switch, `HoldCost` marks a search penalty for taking a held option, and `PlayCost` marks a cost the turn planner uses to rank plays.

To import an archived set of legacy files, point `DUELBOT_TUNING` at its base file and run `DuelSim scoring-table <new-file.csv>`. The command refuses to overwrite an existing table. Explicit DuelSim experiments can still use their own key-value profile files.

`DuelSim search-bench --scenario <file.json> --state Desperate` selects a search scoring state for testing. A search uses its root strategic state for static scoring. The brain playing each simulated decision selects its own state for instance parameters and rule holds.
