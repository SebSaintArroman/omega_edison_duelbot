# Starts the automated replay-miss loop (DuelSim/tools/auto/autoloop.sh) in one go: login token (asked once, the first
# time), DuelSim builds, round robins, fix sessions, BotTest rebuild, your summary, cleanup.
# Usage: .\Start-AutoLoop.ps1 [-Cycles 3] [-Stages 6] [-Duels 2] [-Parallel 1] [-RrDir DuelSim/out/rr-...]
# Stop gently: create the file DuelSim\out\auto\STOP. Instructions: DuelSim\tools\auto\README.md
param([int]$Cycles = 3, [int]$Stages = 6, [int]$Duels = 2, [int]$Parallel = 1, [string]$RrDir = '')
$ErrorActionPreference = 'Stop'
$bash = @("$env:ProgramFiles\Git\bin\bash.exe", "${env:ProgramFiles(x86)}\Git\bin\bash.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $bash) { throw 'Git Bash not found (Git for Windows is needed).' }
Set-Location $PSScriptRoot
# Reuse an existing round-robin folder for the first cycle instead of running a new one.
if ($RrDir) { $env:RR_DIR = $RrDir }
& $bash DuelSim/tools/auto/autoloop.sh $Cycles $Stages $Duels $Parallel
