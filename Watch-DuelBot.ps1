# Started by Launch-DuelBot.ps1, hidden: waits for the bot to end and writes how it ended to launcher.log. A crash restarts
# it (the bot then rejoins its duel by itself), at most 3 times in 10 minutes.
# Not a crash: exit code 0 (the AI Room page was closed) and -1 (a new launch stopped it).
param([int]$BotPid, [string]$Exe, [string]$Project)
$logFile  = Join-Path $PSScriptRoot 'launcher.log'
$errorLog = Join-Path $PSScriptRoot 'bot-errors.log'
function Log($text) { "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff')  $text" | Add-Content $logFile -Encoding utf8 }
$restarts = @()
try {
    $bot = Get-Process -Id $BotPid -ErrorAction Stop
    while ($true) {
        $null = $bot.Handle   # without this, ExitCode is empty
        $bot.WaitForExit()
        $code = $bot.ExitCode
        Log "bot (pid $($bot.Id)) ended, exit code $code"
        if ($null -eq $code -or $code -eq 0 -or $code -eq -1) { exit 0 }
        if (Test-Path $errorLog) { Copy-Item $errorLog (Join-Path $PSScriptRoot 'bot-errors-previous.log') -Force }
        $restarts = @($restarts | Where-Object { $_ -gt (Get-Date).AddMinutes(-10) })
        if ($restarts.Count -ge 3) { Log 'crashed 3 times in 10 minutes: not restarted'; exit 1 }
        $restarts += Get-Date
        Start-Sleep -Seconds 2
        if (Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue) { exit 0 }   # a new launch has started one
        $bot = Start-Process -FilePath $Exe -WorkingDirectory $Project -WindowStyle Hidden -RedirectStandardError $errorLog -PassThru
        Log "restarted the bot after a crash (pid $($bot.Id))"
    }
} catch {
    Log "watcher stopped: $($_.Exception.Message)"
}
