# Omega Edison Duel Bot

A Yu-Gi-Oh! bot for [YGO Omega](https://omega.duelistsunite.org/) that plays the Edison format (Master Duel rules). You start a custom-AI duel in Omega, and the bot plays it.

Each of its decisions is checked by a search: it plays thousands of short lines with a copy of the real rules engine, scores the positions they reach, and picks the move whose lines come out best.

## Install (no build needed)

You need Windows 10 or 11 (64-bit) and [YGO Omega](https://omega.duelistsunite.org/).

1. Open PowerShell: press **Win+X**, then click **Terminal** (or **Windows PowerShell**).
2. Paste this line and press Enter:
   ```powershell
   irm https://github.com/SebSaintArroman/omega_edison_duelbot/releases/latest/download/Install-DuelBot.ps1 | iex
   ```
   It downloads the latest release into `%LOCALAPPDATA%\Programs\DuelBot`. There's no setup exe, so Smart App Control and "Windows protected your PC" don't get in the way.
3. The setup then:
   - installs the Microsoft Visual C++ runtime if it's missing (Windows may ask for permission);
   - finds YGO Omega, or asks where `YGO Omega.exe` is;
   - asks for a name to put on your log exports;
   - puts two shortcuts on your desktop: **Duel Bot** and **Duel Bot - Export Logs**.

The bot installs to `%LOCALAPPDATA%\Programs\DuelBot`. No admin rights or .NET install are needed.

To play, double-click **Duel Bot** on your desktop, then follow steps 2 and 3 of [Play against it](#play-against-it).

### Updates

Every push to `main` builds a new release here on GitHub. When you start the **Duel Bot** shortcut, it checks for a newer release and offers to update. If you say yes, it downloads and installs the update (your settings, duel logs and comments are kept), then starts the bot. You can also paste the install line again: it updates in place.

### Sending your logs back

Double-click **Duel Bot - Export Logs**. It saves `DuelBot-logs-<your name>-<date>.zip` on your desktop, with your duel logs and comments.

## Build from source

You need:

- Windows 10 or 11 (64-bit)
- [YGO Omega](https://omega.duelistsunite.org/), installed in its default folder (`C:\Program Files (x86)\YGO Omega`)
- The [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)

    git clone https://github.com/SebSaintArroman/omega_edison_duelbot.git
    cd omega_edison_duelbot
    powershell -ExecutionPolicy Bypass -File DuelSim\setup.ps1
    dotnet build

`DuelSim\setup.ps1` downloads the card database and card scripts that the search needs, once.

A plain `dotnet build` makes the Release build (the fast one), which is what the launcher runs.

## Play against it

1. Run the launcher, from the repo folder:

       powershell -ExecutionPolicy Bypass -File Launch-DuelBot.ps1

   It starts YGO Omega if it isn't already open, starts the bot, and opens the **AI Room** page in its own window (Edge app mode; a browser tab if Edge is missing; http://localhost:58966). If the bot is already running, it restarts it, so a new build is picked up. To have a one-click start, make a desktop shortcut to that command.
2. In the AI Room page, choose the bot's **Deck** (or a random one).
3. In YGO Omega, create a duel against the custom AI (**AI_CUSTOM**). The bot joins and plays.

While you play, the page shows what the bot did and why. Each decision expands to show the board and the bot's reasons. Tick **Thinking** to watch its search progress, or **Engine chatter** to see the low-level messages. **Pause auto-start** stops the bot from joining new duels on its own.

## Decks

All Edison format:

- Miracle Vayu
- Blackwing
- Blackwing Hybrid
- Gladiator Control
- Hero Frog Monarchs
- Machina Control
- Machina Jinzo

## Duel logs and comments

Every duel is written to `BotTest/duel-logs/`: a readable `.log`, and a `.jsonl` with the full detail. If the bot plays badly, use **Comment on this duel** on the page. The comment is saved to `BotTest/duel-logs/comments.jsonl`, together with the decision it's about, which makes it easy to find the moment in the log later.

## Tuning

Edit [the scoring table](BotTest/scoring-table.csv) and restart the bot. Each deck and strategic state has its own column. See the [tuning guide](BotTest/README.md#scoring-table) for examples.

## DuelSim (bot against bot, offline)

`DuelSim/` runs whole duels between two of the bots without Omega. It's useful for testing changes. See [DuelSim/README.md](DuelSim/README.md).

## Making the installer yourself

- `Packaging/installer/Install-DuelBot.ps1` is the one-line installer the releases publish next to `DuelBot.zip`. A locally built package never offers updates.
- `Packaging/Package-DuelBot.ps1` builds only the zip inside it: `dist/DuelBot-<date>.zip`, a self-contained copy with a setup script, a start script and a log-export script.
- `.github/workflows/release.yml` builds and publishes a release on every push to `main`.

## Project layout

- [OmegaBotWrapper](OmegaBotWrapper/README.md) connects to Omega's custom-AI API and records decisions.
- [BotTest](BotTest/README.md) contains the deck brains, play search, and AI Room.
- [DuelSim](DuelSim/README.md) runs offline duels and supplies the native rules engine used by search.
- [Packaging](Packaging/README.md) builds the Windows release and installer.
- [Technical documentation](docs/README.md) covers the architecture, rules, protocol, and build process.
- `Launch-DuelBot.ps1` starts the live bot and opens the AI Room.

## Known limits of Omega's bot API

- Omega never asks the bot "attack directly?". A monster that can attack directly always does, even if there are monsters on the field.
- Effects that choose a zone to disable (Ojama King, Boompoline!!) aren't handled by the server and can end the duel.

## Credits

- Built on the Duel Bot Wrapper from the [Duelists Unite](https://duelistsunite.org/) community, by Kunogi ([@Kunogi](https://gitlab.com/Kunogi)) and BBeretta ([@BPBCoding](https://gitlab.com/BPBCoding)).
- Ideas and flow from [IceYGO/windbot](https://github.com/IceYGO/windbot).
- The rules engine is [edo9300/ygopro-core](https://github.com/edo9300/ygopro-core) (AGPL-3.0), built unmodified for 64-bit from commit 9cd0936 (`DuelSim/vendor/ocgcore-x64/ocgcore.dll`). Card scripts and the card database are from [Project Ignis](https://github.com/ProjectIgnis).
- YGO Omega is developed by the Duelists Unite community: [discord.gg/duelistsunite](https://discord.gg/duelistsunite).
