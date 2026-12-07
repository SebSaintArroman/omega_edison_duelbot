# Starts everything for a bot session: YGO Omega (if it isn't running) and the BotTest bot server, restarting the bot if
# it's already running (so a fresh build is picked up), then opens the AI Room page, or reloads it if one is open already.
# Omega starts in a maximized window.
# The desktop shortcut "Duel Bot" runs this.
# Rebuilds first when the code or the scoring table changed since the last build.
#   -Build   rebuild even if nothing changed
# The bot runs without a console window and stops when its last AI Room page is closed.
# Every launch writes what it did to launcher.log next to this script.
param([switch]$Build)

$ErrorActionPreference = 'Stop'
$repo     = $PSScriptRoot
$project  = Join-Path $repo 'BotTest'
$omegaExe = 'C:\Program Files (x86)\YGO Omega\YGO Omega.exe'
$pageUrl  = 'http://localhost:58966/'
$probeUrl = 'http://127.0.0.1:58966/api/state'
$pageOpenUrl = 'http://127.0.0.1:58966/api/page-open'
$pageReloadUrl = 'http://127.0.0.1:58966/api/page-reload'
# Omega opens windowed (no Unity fullscreen); the launcher then maximizes its window (Windows maximize).
$omegaArgs = @('-screen-fullscreen', '0')
$logFile  = Join-Path $repo 'launcher.log'
$errorLog = Join-Path $repo 'bot-errors.log'
$buildLog = Join-Path $repo 'build.log'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -Namespace LaunchDuelBot -Name Win -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool ShowWindow(System.IntPtr hWnd, int nCmdShow);
[DllImport("user32.dll")] public static extern bool IsZoomed(System.IntPtr hWnd);
'@

# Maximizes Omega's window. Unity can resize the window while it loads, so it re-maximizes until the window has stayed
# maximized for 5 seconds, giving up after $timeoutSec.
function Set-OmegaMaximized($timeoutSec) {
    $deadline = (Get-Date).AddSeconds($timeoutSec)
    $zoomedSince = $null
    while ((Get-Date) -lt $deadline) {
        $p = Get-Process -Name 'YGO Omega' -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero } | Select-Object -First 1
        if ($p) {
            if ([LaunchDuelBot.Win]::IsZoomed($p.MainWindowHandle)) {
                if (-not $zoomedSince) { $zoomedSince = Get-Date }
                elseif (((Get-Date) - $zoomedSince).TotalSeconds -ge 5) { return $true }
            } else {
                $zoomedSince = $null
                [LaunchDuelBot.Win]::ShowWindow($p.MainWindowHandle, 3) | Out-Null   # 3 = SW_MAXIMIZE
            }
        }
        Start-Sleep -Milliseconds 500
    }
    return $false
}

function Log($text) { "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff')  $text" | Add-Content $logFile -Encoding utf8 }
function Fail($text) {
    Log "FAILED: $text"
    [System.Windows.Forms.MessageBox]::Show("$text`n`nDetails: $logFile", 'Duel Bot') | Out-Null
    exit 1
}
function Test-Page {
    try { Invoke-WebRequest -Uri $probeUrl -UseBasicParsing -TimeoutSec 3 | Out-Null; return $true } catch { return $false }
}
# Whether an AI Room page has polled the bot within the last $withinMs (the page polls every second; a background tab's
# timers can be throttled to about once a minute). $null when the bot can't say (not running, or an older build).
function Test-PageOpen($withinMs) {
    try {
        $r = Invoke-RestMethod -Uri "$($pageOpenUrl)?withinMs=$withinMs" -TimeoutSec 3
        return [bool]$r.open
    } catch { return $null }
}
# The newest file the bot is built from (or the scoring table), if it changed after the last build; else $null.
# The stamp file counts too: a build that changes nothing (only the table was edited) leaves BotTest.dll's time as it was.
function Get-NewerSource($outDir) {
    $builds = @((Join-Path $outDir 'BotTest.dll'), (Join-Path $outDir 'launcher-build.stamp')) | Where-Object { Test-Path $_ } |
        ForEach-Object { (Get-Item $_).LastWriteTimeUtc } | Sort-Object
    if (-not $builds) { return $null }
    $builtAt = @($builds)[-1]
    $folders = @('BotTest', 'OmegaBotWrapper', 'DuelSim\src\Native', 'DuelSim\src\Engine', 'DuelSim\src\Data') |
        ForEach-Object { Join-Path $repo $_ } | Where-Object { Test-Path $_ }
    $files = @(Get-ChildItem $folders -Recurse -File -Include '*.cs', '*.csproj' | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' })
    foreach ($extra in 'Directory.Build.props', 'DuelSim\src\SimPaths.cs', 'DuelSim\vendor\ocgcore-x64\ocgcore.dll',
        'BotTest\scoring-table.csv', 'BotTest\Game\AI\Brains\Data\edison-decks.json') {
        $path = Join-Path $repo $extra
        if (Test-Path $path) { $files += Get-Item $path }
    }
    $files | Where-Object { $_.LastWriteTimeUtc -gt $builtAt } | Sort-Object LastWriteTimeUtc | Select-Object -Last 1
}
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

try {
    Log '--- launch'

    # 1. Omega (maximized at the end, once its window is up)
    $startedOmega = $false
    if (Get-Process -Name 'YGO Omega' -ErrorAction SilentlyContinue) {
        Log 'Omega already running'
    } elseif (Test-Path $omegaExe) {
        Start-Process -FilePath $omegaExe -ArgumentList $omegaArgs -WorkingDirectory (Split-Path $omegaExe)
        $startedOmega = $true
        Log 'started Omega'
    } else {
        Log "Omega not found at $omegaExe"
    }

    # 2. A bot already running: note whether a page is open on it, then stop it (a restart picks up the latest build).
    $pageWasOpen = $false
    $existing = Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue
    if ($existing) {
        $pageWasOpen = (Test-PageOpen 70000) -eq $true
        Log "bot running (pid $($existing.Id -join ', ')), page open on it: $pageWasOpen; restarting it"
        $existing | Stop-Process -Force
        $deadline = (Get-Date).AddSeconds(15)
        while ((Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue) -or (Test-Page)) {
            if ((Get-Date) -gt $deadline) { Fail 'The running bot did not stop within 15 seconds.' }
            Start-Sleep -Milliseconds 300
        }
        Log 'old bot stopped'
    }

    # 3. Start the bot server with no console window: the AI Room page shows its output, and closing the page stops the
    #    bot. Its errors (a crash while starting) go to bot-errors.log next to this script.
    # The Release build: optimised, so the play search runs much faster than in a Debug build.
    $exe = Join-Path $project 'bin\Release\net9.0\win-x64\BotTest.exe'
    $newer = Get-NewerSource (Split-Path $exe)
    if ($newer) { Log "changed since the last build: $($newer.FullName) ($($newer.LastWriteTime))" }
    if ($Build -or $newer -or -not (Test-Path $exe)) {
        Log 'building (dotnet build -c Release)'
        $buildProcess = Start-Process -FilePath 'dotnet' -ArgumentList @('build', "`"$project`"", '-c', 'Release') -WorkingDirectory $project `
            -WindowStyle Hidden -RedirectStandardOutput $buildLog -PassThru
        # Not -Wait: that also waits for the compiler's helper processes, which stay open for minutes.
        $null = $buildProcess.Handle   # without this, ExitCode is empty
        $buildProcess.WaitForExit()
        if ($buildProcess.ExitCode -ne 0) { Fail "The build failed. See $buildLog." }
        # Marks the build as done even when it left BotTest.dll as it was.
        Set-Content (Join-Path (Split-Path $exe) 'launcher-build.stamp') 'built by Launch-DuelBot.ps1' -Encoding ascii
        Log 'build done'
    }
    $env:ASPNETCORE_URLS = 'http://localhost:58966'
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $bot = Start-Process -FilePath $exe -WorkingDirectory $project -WindowStyle Hidden -RedirectStandardError $errorLog -PassThru
    # Restarts the bot if it crashes (it then rejoins its duel by itself) and logs how it ended.
    Start-Process -FilePath 'powershell' -WindowStyle Hidden -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File',
        "`"$(Join-Path $repo 'Watch-DuelBot.ps1')`"", '-BotPid', $bot.Id, '-Exe', "`"$exe`"", '-Project', "`"$project`"")
    Log "started $exe (build from $((Get-Item $exe).LastWriteTime))"
    $deadline = (Get-Date).AddMinutes(3)
    while (-not (Test-Page)) {
        if ((Get-Date) -gt $deadline) { Fail "The bot didn't answer on $pageUrl within 3 minutes. See $errorLog." }
        if (-not (Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue)) {
            Start-Sleep -Seconds 2
            if (-not (Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue) -and -not (Test-Page)) {
                Fail "The bot stopped while starting. See $errorLog."
            }
        }
        Start-Sleep -Milliseconds 750
    }
    Log 'bot answering'

    # 4. The AI Room page: only if none is open. An open page reconnects to the new bot by itself; give it a few seconds
    #    to poll (the old bot's answer covers a throttled background tab).
    $open = $pageWasOpen
    if (-not $open) {
        $deadline = (Get-Date).AddSeconds(6)
        while (-not $open -and (Get-Date) -lt $deadline) {
            Start-Sleep -Milliseconds 500
            $open = (Test-PageOpen 5000) -eq $true
        }
    }
    if ($open) {
        try {
            Invoke-RestMethod -Method Post -Uri $pageReloadUrl -TimeoutSec 3 | Out-Null
            Log 'a page is already open: asked it to reload'
        } catch {
            Log "a page is already open; reload request failed: $($_.Exception.Message)"
        }
    } else {
        Open-Page
    }

    # 5. Maximize the Omega window we started (after the bot and page, so they aren't held up by Omega loading).
    if ($startedOmega) {
        if (Set-OmegaMaximized 90) { Log 'Omega window maximized' }
        else { Log 'Omega window did not stay maximized within 90 seconds' }
    }
} catch {
    Fail "Launcher error: $($_.Exception.Message)"
}
