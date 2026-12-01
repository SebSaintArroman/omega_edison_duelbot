# Installer

`Install-DuelBot.ps1` is the one-line installer, published with every release. Paste into PowerShell:

```powershell
irm https://github.com/SebSaintArroman/omega_edison_duelbot/releases/latest/download/Install-DuelBot.ps1 | iex
```

It downloads the release's `DuelBot.zip` into `%LOCALAPPDATA%\Programs\DuelBot`, then runs `Setup.ps1` on a first install. Running it again updates in place. There is no setup exe: Smart App Control blocks unsigned exes, while pasted PowerShell runs.

To update an install by hand, paste the same line again: it updates in place and keeps settings, logs and comments.
