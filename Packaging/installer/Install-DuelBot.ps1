# Duel Bot installer: paste this line into PowerShell (Win+X -> Terminal) and press Enter:
#   irm https://github.com/SebSaintArroman/omega_edison_duelbot/releases/latest/download/Install-DuelBot.ps1 | iex
# It downloads the latest release's package (DuelBot.zip) into %LOCALAPPDATA%\Programs\DuelBot (no admin needed), then
# runs the first-time setup (Setup.ps1) or, over an earlier install, keeps its settings, duel logs and comments.
# No exe: only Windows' own PowerShell runs, which Smart App Control allows (it blocked every unsigned setup exe).
# Runs inside a script block: an `exit` here would close the user's PowerShell window.

& {
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue'   # Windows PowerShell's progress bar slows downloads to a crawl
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $zipUrl = 'https://github.com/SebSaintArroman/omega_edison_duelbot/releases/latest/download/DuelBot.zip'
    $target = Join-Path $env:LOCALAPPDATA 'Programs\DuelBot'
    $temp = Join-Path $env:TEMP ("DuelBot-install-" + [guid]::NewGuid().ToString('N'))

    # Progress bars for the download and the unpacking: a text bar redrawn on one line (works in any PowerShell window).
    function Show-Bar([string] $label, [double] $done, [double] $total, [string] $suffix) {
        $pct = if ($total -gt 0) { [math]::Min(100, [int](100 * $done / $total)) } else { 0 }
        $bar = ('#' * [int]($pct / 4)).PadRight(25, '-')
        Write-Host -NoNewline ("`r  {0} [{1}] {2,3}%  {3}    " -f $label, $bar, $pct, $suffix)
    }

    function Get-FileWithProgress([string] $url, [string] $path) {
        $request = [System.Net.HttpWebRequest]::Create($url)
        $request.UserAgent = 'DuelBot-installer'
        $response = $request.GetResponse()
        try {
            $total = $response.ContentLength   # -1 when the server doesn't say
            $in = $response.GetResponseStream()
            $out = [System.IO.File]::Create($path)
            try {
                $buffer = New-Object byte[] 262144
                $done = 0L
                $last = [DateTime]::MinValue
                while (($read = $in.Read($buffer, 0, $buffer.Length)) -gt 0) {
                    $out.Write($buffer, 0, $read)
                    $done += $read
                    if (([DateTime]::Now - $last).TotalMilliseconds -ge 200) {
                        Show-Bar 'Downloading' $done $total ('{0:N0} / {1:N0} MB' -f ($done / 1MB), [math]::Max(0, $total / 1MB))
                        $last = [DateTime]::Now
                    }
                }
                Show-Bar 'Downloading' $done ([math]::Max($total, $done)) ('{0:N0} MB' -f ($done / 1MB))
                Write-Host ''
            } finally { $out.Dispose(); $in.Dispose() }
        } finally { $response.Dispose() }
    }

    # Entry by entry (not ZipFile.ExtractToDirectory) so the bar can move; Expand-Archive took over 10 minutes on these files.
    function Expand-ZipWithProgress([string] $zip, [string] $destination) {
        Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
        $root = [System.IO.Path]::GetFullPath($destination).TrimEnd('\') + '\'
        $archive = [System.IO.Compression.ZipFile]::OpenRead($zip)
        try {
            $entries = $archive.Entries
            $total = $entries.Count
            $i = 0
            foreach ($entry in $entries) {
                $i++
                $path = [System.IO.Path]::GetFullPath((Join-Path $root $entry.FullName))
                if (-not $path.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { throw "bad path in the package: $($entry.FullName)" }
                if ($entry.FullName.EndsWith('/')) {
                    [void][System.IO.Directory]::CreateDirectory($path)
                } else {
                    [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($path))
                    [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $path, $true)
                }
                if ($i % 250 -eq 0 -or $i -eq $total) { Show-Bar 'Unpacking  ' $i $total ('{0:N0} / {1:N0} files' -f $i, $total) }
            }
            Write-Host ''
        } finally { $archive.Dispose() }
    }

    try {
        Write-Host '== Duel Bot installer ==' -ForegroundColor Cyan
        # A running bot locks its files: ask to close it first.
        while (Get-Process -Name 'BotTest' -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($target, 'OrdinalIgnoreCase') }) {
            Read-Host 'The Duel Bot is running. Close its console window, then press Enter'
        }
        $updating = Test-Path (Join-Path $target 'settings.json')

        New-Item -ItemType Directory -Force $temp | Out-Null
        $zip = Join-Path $temp 'DuelBot.zip'
        Get-FileWithProgress $zipUrl $zip

        Expand-ZipWithProgress $zip (Join-Path $temp 'files')
        $source = Join-Path $temp 'files\DuelBot'
        if (-not (Test-Path (Join-Path $source 'Start-DuelBot.ps1'))) { throw 'the download is not a Duel Bot package' }

        Write-Host "Installing to $target ..."
        New-Item -ItemType Directory -Force $target | Out-Null
        # Copies the new files over the old ones; anything else already there (settings.json, duel logs, comments) stays.
        robocopy $source $target /E /XF tag.txt release.txt /NFL /NDL /NJH /NJS /NP | Out-Null
        if ($LASTEXITCODE -ge 8) { throw "copying the files failed (robocopy code $LASTEXITCODE)" }
        # The version files last: an update stopped part-way (window closed, error) still reads as the old version, so the
        # launcher says it didn't finish and offers it again, which copies everything properly.
        foreach ($file in 'release.txt', 'tag.txt') {
            if (Test-Path (Join-Path $source $file)) { Copy-Item (Join-Path $source $file) $target -Force }
        }
        $name = Join-Path $target 'release.txt'
        $version = if (Test-Path $name) { (Get-Content $name -Raw).Trim() } else { 'the latest version' }

        if ($updating) {
            Write-Host "Updated to $version." -ForegroundColor Green
        } else {
            # First install: the setup questions (Visual C++ runtime, YGO Omega's location, a name for log exports) and the
            # desktop shortcuts. Its own process: a script file needs the execution policy bypass that pasted code doesn't.
            powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $target 'Setup.ps1')
            if ($LASTEXITCODE) { throw "the setup failed (code $LASTEXITCODE)" }
        }

        Write-Host 'Starting the Duel Bot...'
        Start-Process powershell -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-WindowStyle', 'Hidden',
            '-File', "`"$(Join-Path $target 'Start-DuelBot.ps1')`""
    }
    catch {
        Write-Host ''
        Write-Host "Install failed: $($_.Exception.Message)" -ForegroundColor Red
    }
    finally {
        if (Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
    }
}
