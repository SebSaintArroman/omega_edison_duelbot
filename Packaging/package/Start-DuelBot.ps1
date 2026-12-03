# Starts YGO Omega fullscreen (if it isn't running), the bot (if it isn't running), then opens the AI Room page (or
# reloads it if one is open already).
# The bot runs without a console window: the AI Room page shows its output, and closing the page stops the bot.
# Its errors (a crash while starting) go to bot-errors.log in this folder.

$ErrorActionPreference = 'Stop'
$root    = $PSScriptRoot
$botDir  = Join-Path $root 'bot'
$pageUrl = 'http://localhost:58966/'
Add-Type -AssemblyName System.Windows.Forms

$settings = $null
$settingsPath = Join-Path $root 'settings.json'
if (Test-Path $settingsPath) { $settings = Get-Content $settingsPath -Raw | ConvertFrom-Json }

# 0. Updates: a newer GitHub release than this install (tag.txt, build-<n>) is offered before anything starts. No tag.txt
# (a local build) or no internet: skipped.
function Get-BuildNumber($tag) { if ($tag -match '^build-(\d+)$') { [int]$Matches[1] } else { -1 } }
$tagPath = Join-Path $root 'tag.txt'
# What each launch did, for tracking down launcher problems (launcher.log in this folder).
$logFile = Join-Path $root 'launcher.log'
function Log($text) { try { "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff')  $text" | Add-Content $logFile -Encoding utf8 } catch { } }
Log '--- launch'
# Opens the page in its own window (Edge app mode: no tabs or address bar); a normal browser tab if Edge can't start.
function Open-Page {
    try {
        Start-Process -FilePath 'msedge' -ArgumentList "--app=$pageUrl"
        Log "opened $pageUrl in an Edge app window"
    } catch {
        Start-Process $pageUrl
        Log "Edge didn't start ($($_.Exception.Message)): opened $pageUrl in the browser"
    }
}
# Whether an AI Room page is open on the running bot: one that polled within $withinMs and hasn't said it closed (the page
# polls every second; a background tab can be throttled to about once a minute).
function Test-PageOpen($withinMs) {
    try { [bool](Invoke-RestMethod -Uri "http://127.0.0.1:58966/api/page-open?withinMs=$withinMs" -TimeoutSec 3).open } catch { $false }
}
# A bot running with no page open is left over from a closed page (it stops a few seconds after the page closes): stop
# it now, so this launch starts fresh and checks for updates. Only a bot with a page open is reused.
$botRunning = Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue
if ($botRunning) {
    if (Test-PageOpen 70000) {
        Log 'bot running with a page open: reusing it (no update check)'
    } else {
        Log 'bot running with no page open: stopping it'
        $botRunning | Stop-Process -Force -ErrorAction SilentlyContinue
        $deadline = (Get-Date).AddSeconds(15)
        while ((Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 300 }
        $botRunning = Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue
        if ($botRunning) { Log 'the old bot did not stop within 15 seconds' }
    }
}
if ((Test-Path $tagPath) -and -not $botRunning) {
    Log 'checking for updates'
    try {
        $current = (Get-Content $tagPath -Raw).Trim()
        # Names shown to people: the commit names (v1.9.2). The build-<n> tags stay for comparing, which older launchers rely on.
        $namePath = Join-Path $root 'release.txt'
        $currentName = if (Test-Path $namePath) { (Get-Content $namePath -Raw).Trim() } else { $current }
        $release = Invoke-RestMethod -Uri 'https://api.github.com/repos/SebSaintArroman/omega_edison_duelbot/releases/latest' `
            -Headers @{ 'User-Agent' = 'DuelBot-updater' } -TimeoutSec 5
        # Updates come as the package zip, installed by Update-DuelBot.ps1 from here: no setup exe (Smart App Control
        # blocks unsigned exes).
        $zipAsset = $release.assets | Where-Object { $_.name -eq 'DuelBot.zip' } | Select-Object -First 1
        $updater = Join-Path $root 'Update-DuelBot.ps1'
        if ($zipAsset -and (Test-Path $updater) -and (Get-BuildNumber $release.tag_name) -gt (Get-BuildNumber $current)) {
            $newName = if ($release.name) { $release.name } else { $release.tag_name }
            $answer = [System.Windows.Forms.MessageBox]::Show(
                "A new Duel Bot version is out ($newName; you have $currentName).`n`nUpdate now? It takes a minute, keeps your settings and logs, then starts the bot.",
                'Duel Bot update', 'YesNo', 'Question')
            if ($answer -eq 'Yes') {
                $failure = $null
                # In a visible window, so the steps (and any error) show. Afterwards this launcher carries on and starts
                # the bot from the new files.
                try {
                    $update = Start-Process powershell -PassThru -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass',
                        '-File', "`"$updater`"", '-ZipUrl', "`"$($zipAsset.browser_download_url)`"", '-Name', "`"$newName`""
                    $update.WaitForExit()
                } catch { $failure = $_.Exception.Message }
                # Check the release really got installed: a failed update used to leave the old build running with no
                # error shown.
                $installed = if (Test-Path $tagPath) { (Get-Content $tagPath -Raw).Trim() } else { '' }
                if ($failure -or $installed -ne $release.tag_name) {
                    if (-not $failure) { $failure = "this install is still on $installed" }
                    [System.Windows.Forms.MessageBox]::Show(
                        "The update to $newName didn't finish ($failure).`n`nStarting your current version ($currentName) instead. If it was stopped while installing, some files may already be new: accept the update next time you start the bot, which copies everything again.",
                        'Duel Bot update failed', 'OK', 'Warning') | Out-Null
                }
            }
        }
    } catch {
        # No update check this time (offline, GitHub unreachable): play the installed version.
    }
}

# 1. YGO Omega.
if (-not (Get-Process -Name 'YGO Omega' -ErrorAction SilentlyContinue)) {
    if ($settings -and $settings.OmegaPath -and (Test-Path $settings.OmegaPath)) {
        # Omega is a Unity game: these open it as a borderless fullscreen window.
        Start-Process -FilePath $settings.OmegaPath -ArgumentList '-screen-fullscreen', '1', '-window-mode', 'borderless' `
            -WorkingDirectory (Split-Path $settings.OmegaPath)
    } else {
        [System.Windows.Forms.MessageBox]::Show('YGO Omega isn''t set up: run Setup.bat in the Duel Bot folder, or start Omega yourself.', 'Duel Bot') | Out-Null
    }
}

# 2. The bot. Its logs and comments go to bot\duel-logs.
function Test-Page { try { Invoke-WebRequest -Uri $pageUrl -UseBasicParsing -TimeoutSec 2 | Out-Null; $true } catch { $false } }
if (-not (Test-Page)) {
    $env:ASPNETCORE_URLS = 'http://localhost:58966'
    $errorLog = Join-Path $root 'bot-errors.log'
    Start-Process -FilePath (Join-Path $botDir 'BotTest.exe') -WorkingDirectory $botDir -WindowStyle Hidden -RedirectStandardError $errorLog
    Log 'started the bot'
    $deadline = (Get-Date).AddMinutes(2)
    while (-not (Test-Page)) {
        if ((Get-Date) -gt $deadline) {
            Log 'the bot did not answer within 2 minutes'
            [System.Windows.Forms.MessageBox]::Show("The bot didn't start within 2 minutes. See $errorLog for an error.", 'Duel Bot') | Out-Null
            exit 1
        }
        Start-Sleep -Milliseconds 750
    }
}

# 3. The AI Room page: an open page (it polls the bot every second; a background tab can be throttled to about once a
#    minute) is asked to reload instead of opening another tab.
$open = Test-PageOpen 70000
if (-not $open) {
    # A page left open while the bot was down reconnects within a few seconds.
    $deadline = (Get-Date).AddSeconds(6)
    while (-not $open -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 500
        $open = Test-PageOpen 5000
    }
}
if ($open) {
    Log 'a page is open: asking it to reload'
    try { Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:58966/api/page-reload' -TimeoutSec 3 | Out-Null } catch { Open-Page }
} else {
    Open-Page
}
