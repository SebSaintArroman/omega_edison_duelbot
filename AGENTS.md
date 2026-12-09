# Duel review preferences

- When I ask why the bot made a play, trace the exact live decision and explain in plain language what caused it.
- Run the comparisons and checks you can run yourself before recommending a change. Report the measured result and name the code change you recommend. When a replay is unavailable, explain what you verified from the logs or the engine and what is still uncertain.
- Address each comment directly. Propose a concrete fix and a regression check instead of restating my feedback or handing the investigation back to me.
- Improve how search models the duel, explores lines, and scores outcomes so it can find the play itself. Avoid overriding the search verdict or hard-coding fixes for individual cards, boards, or logged duels when the issue is general.

# DuelSim fidelity

DuelSim simulates live duels. Use the same decision logic and information available to the live bot. Keep simulator-only facts, such as the opponent's exact decklist, in duel setup and result analysis. A hunch always identifies a card exactly. The hunch percentage controls how often that information is given. Without a hunch, use the bot's ordinary deck estimate.

# Live bot latency

For a follow-up on decision speed, read `DuelSim/latency-handoff.txt` for the previous benchmarks, rejected experiments and open leads.
