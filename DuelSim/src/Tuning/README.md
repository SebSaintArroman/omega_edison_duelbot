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
DuelSim evolve --base GladiatorControl --name glad-seed-100 --opponents Vayu,MachinaControl,Blackwing --seeds-per-opponent 3 --stage-trials 100 --seed 1 --duels 1 --workers 1 --search 0
```

Use the same command to resume. With one duel per replay, the trainer always gives Gladiator Beasts the first turn on that seed. The fresh-seed check covers both starting seats. Search 0 trains play with lookahead disabled. Fixed-opponent workers skip the diagnostic turn replay audit. The source scoring table and starting champion are copied into a timestamped folder under DuelSim/tuning/glad-seed-100-backups/ before each session. Check glad-seed-100-evolve.log in DuelSim/tuning/ for progress.
