# Self-play tuning

`BrainParams.cs` maps tunable values onto brains. `Evolver.cs` runs self-play to evaluate parameter changes. Use the `tuning` and `evolve` CLI commands to inspect or exercise this subsystem.

New `evolve` runs start from the base deck's columns in `BotTest/scoring-table.csv` and save the champion and challenger as single-deck scoring tables in `DuelSim/tuning/`. Each strategic state's cells can evolve independently. Reusing the run name resumes from its saved champion. Existing JSON runs can still resume in their original format.

```text
DuelSim evolve --base Vayu --name vayu-test --generations 1
DuelSim params vayu-test-challenger
DuelSim run Vayu vayu-test-challenger
```

Use `--tuning-a FILE.csv` and `--tuning-b FILE.csv` to try scoring tables from other paths. DuelSim selects each side's deck columns from the file supplied for that side.

The fixed-opponent schedule uses the same duel seeds and starting seats for the champion and every challenger. Each build plays three replays. A higher score promotes the challenger, with two points for a win and one for a draw. After the configured number of challenger trials, the trainer compares the champion and original deck across four fresh paired seeds before advancing. After three stages per opponent by default, it switches decks.

```text
DuelSim evolve --base GladiatorControl --name glad-seed-100 --opponents Vayu,MachinaControl,Blackwing --seeds-per-opponent 3 --stage-trials 100 --seed 1 --duels 1 --workers 1
```

Use the same command to resume. With one duel per replay, the trainer always gives Gladiator Beasts the first turn on that seed. The fresh-seed check covers both starting seats. The search is always on: `--search MS` sets its per-decision budget and must be positive (left out, the brain's default). Fixed-opponent workers skip the diagnostic turn replay audit. The source scoring table and starting champion are copied into a timestamped folder under DuelSim/tuning/glad-seed-100-backups/ before each session. Check glad-seed-100-evolve.log in DuelSim/tuning/ for progress.

## Texel fit (no duels)

`texel` fits the evaluation to game results from `DuelSim/dataset/positions.db`, which every `run` fills at each turn start. It plays no duels and takes about a second.

```text
DuelSim texel
DuelSim texel --deck Vayu,GladiatorControl --since 2026-12-01
```

Stage 1 fits K, the card units that move a position to a 73% win chance, using today's weights. Stage 2 fits one multiplier per scoring term at that K, with 1 meaning the term stays as it is. The L2 pull towards 1 is chosen by cross-validation over whole duels. A 95% range comes from a bootstrap over duels. Terms whose range leaves out 1 are starred. The report is saved as `DuelSim/tuning/texel-<time>.txt`. It is a proposal only and changes no weights.

Cancelled and errored duels are skipped. Seats that played with a tuning file are skipped unless `--include-tuned` is given. Live games are added with `--live`. The per-term multipliers need about 100 or more duels before they mean anything. Fewer duels give a usable K only.
