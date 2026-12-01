# Starts the automated replay-miss loop (DuelSim/tools/auto/autoloop.sh) in one go: login token (asked once, the first
# time), DuelSim builds, round robins, fix sessions, BotTest rebuild, your summary, cleanup.
# Usage: .\Start-AutoLoop.ps1 [-Cycles 3] [-Stages 6] [-Duels 2] [-Parallel 3]
# Stop gently: create the file DuelSim\out\auto\STOP. Instructions: DuelSim\tools\auto\README.md
param([int]$Cycles = 3, [int]$Stages = 6, [int]$Duels = 2, [int]$Parallel = 3)
$ErrorActionPreference = 'Stop'
$bash = @("$env:ProgramFiles\Git\bin\bash.exe", "${env:ProgramFiles(x86)}\Git\bin\bash.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $bash) { throw 'Git Bash not found (Git for Windows is needed).' }
Set-Location $PSScriptRoot
& $bash DuelSim/tools/auto/autoloop.sh $Cycles $Stages $Duels $Parallel
