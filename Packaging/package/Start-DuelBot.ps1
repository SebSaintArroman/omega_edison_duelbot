# Starts YGO Omega fullscreen (if it isn't running), the bot (if it isn't running), then opens the AI Room page (or
# reloads it if one is open already).
# The bot runs in its own console window; close that window to stop it.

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
$botRunning = Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue
if ((Test-Path $tagPath) -and -not $botRunning) {
    try {
        $current = (Get-Content $tagPath -Raw).Trim()
        # Names shown to people: the commit names (v1.9.2). The build-<n> tags stay for comparing, which older launchers rely on.
        $namePath = Join-Path $root 'release.txt'
        $currentName = if (Test-Path $namePath) { (Get-Content $namePath -Raw).Trim() } else { $current }
        $release = Invoke-RestMethod -Uri 'https://api.github.com/repos/SebSaintArroman/omega_edison_duelbot/releases/latest' `
            -Headers @{ 'User-Agent' = 'DuelBot-updater' } -TimeoutSec 5
        # The package zip, updated by Update-DuelBot.ps1 from here (Smart App Control blocks the setup exe's scripts);
        # releases from before the zip was published only have the setup exe.
        $zipAsset = $release.assets | Where-Object { $_.name -eq 'DuelBot.zip' } | Select-Object -First 1
        $setupAsset = $release.assets | Where-Object { $_.name -eq 'DuelBot-Setup.exe' } | Select-Object -First 1
        $updater = Join-Path $root 'Update-DuelBot.ps1'
        $asset = if ($zipAsset -and (Test-Path $updater)) { $zipAsset } else { $setupAsset }
        if ($asset -and (Get-BuildNumber $release.tag_name) -gt (Get-BuildNumber $current)) {
            $newName = if ($release.name) { $release.name } else { $release.tag_name }
            $answer = [System.Windows.Forms.MessageBox]::Show(
                "A new Duel Bot version is out ($newName; you have $currentName).`n`nUpdate now? It takes a minute, keeps your settings and logs, then starts the bot.",
                'Duel Bot update', 'YesNo', 'Question')
            if ($answer -eq 'Yes') {
                $failure = $null
                $setup = $null
                if ($asset -eq $zipAsset) {
                    # In a visible window, so the steps (and any error) show. Afterwards this launcher carries on and
                    # starts the bot from the new files.
                    try {
                        $update = Start-Process powershell -PassThru -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass',
                            '-File', "`"$updater`"", '-ZipUrl', "`"$($zipAsset.browser_download_url)`"", '-Name', "`"$newName`""
                        $update.WaitForExit()
                    } catch { $failure = $_.Exception.Message }
                } else {
                    $setup = Join-Path $env:TEMP 'DuelBot-Setup.exe'
                    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $setup -UseBasicParsing
                    # WaitForExit, not Start-Process -Wait: -Wait also waits for every child, and the installer starts the bot.
                    try { (Start-Process -FilePath $setup -PassThru).WaitForExit() } catch { $failure = $_.Exception.Message }
                }
                # Check the release really got installed: a blocked or failed update used to leave the old build running
                # with no error shown.
                $installed = if (Test-Path $tagPath) { (Get-Content $tagPath -Raw).Trim() } else { '' }
                if (-not $failure -and $installed -eq $release.tag_name) {
                    if ($setup) { exit 0 }   # the installer has started the new version itself
                } else {
                    if (-not $failure) { $failure = "this install is still on $installed" }
                    $where = if ($setup) { "`n`nWindows may have blocked the installer (Smart App Control). It was saved to:`n$setup" } else { '' }
                    [System.Windows.Forms.MessageBox]::Show(
                        "The update to $newName didn't finish ($failure).$where`n`nStarting your current version ($currentName) instead.",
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
    Start-Process -FilePath (Join-Path $botDir 'BotTest.exe') -WorkingDirectory $botDir
    $deadline = (Get-Date).AddMinutes(2)
    while (-not (Test-Page)) {
        if ((Get-Date) -gt $deadline) {
            [System.Windows.Forms.MessageBox]::Show('The bot didn''t start within 2 minutes. Check its console window for an error.', 'Duel Bot') | Out-Null
            exit 1
        }
        Start-Sleep -Milliseconds 750
    }
}

# 3. The AI Room page: an open page (it polls the bot every second; a background tab can be throttled to about once a
#    minute) is asked to reload instead of opening another tab.
function Test-PageOpen($withinMs) {
    try { [bool](Invoke-RestMethod -Uri "http://127.0.0.1:58966/api/page-open?withinMs=$withinMs" -TimeoutSec 3).open } catch { $false }
}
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
    try { Invoke-RestMethod -Method Post -Uri 'http://127.0.0.1:58966/api/page-reload' -TimeoutSec 3 | Out-Null } catch { Start-Process $pageUrl }
} else {
    Start-Process $pageUrl
}
