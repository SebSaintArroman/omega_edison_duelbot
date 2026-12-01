# Updates this install from a release's package zip (DuelBot.zip). Start-DuelBot.ps1 runs it in a visible window when you
# accept an update. It does what the installer does (unpack, copy the new files over the old ones; settings.json, duel logs
# and comments stay), but from this folder's own PowerShell: Windows' Smart App Control blocks the scripts the setup exe
# unpacks, and this way none are needed.
param(
    [Parameter(Mandatory)] [string] $ZipUrl,
    [Parameter(Mandatory)] [string] $Name
)

$ErrorActionPreference = 'Stop'
$target = $PSScriptRoot
$temp = Join-Path $env:TEMP ("DuelBot-update-" + [guid]::NewGuid().ToString('N'))

try {
    Write-Host "== Updating the Duel Bot to $Name ==" -ForegroundColor Cyan
    New-Item -ItemType Directory -Force $temp | Out-Null
    $zip = Join-Path $temp 'DuelBot.zip'

    Write-Host 'Downloading...'
    $ProgressPreference = 'SilentlyContinue'   # Windows PowerShell's progress bar slows downloads to a crawl
    Invoke-WebRequest -Uri $ZipUrl -OutFile $zip -UseBasicParsing

    Write-Host 'Unpacking (about a minute: ~21,000 files)...'
    # .NET's unzip, not Expand-Archive (Windows PowerShell's took over 10 minutes on these files).
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::ExtractToDirectory($zip, (Join-Path $temp 'files'))
    $source = Join-Path $temp 'files\DuelBot'
    if (-not (Test-Path (Join-Path $source 'tag.txt'))) { throw 'the download is not a Duel Bot package' }

    Write-Host "Installing to $target ..."
    robocopy $source $target /E /XF tag.txt release.txt /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "copying the files failed (robocopy code $LASTEXITCODE)" }
    # The version files last: an update stopped part-way (window closed, error) still reads as the old version, so the
    # launcher says it didn't finish and offers it again, which copies everything properly.
    foreach ($file in 'release.txt', 'tag.txt') {
        if (Test-Path (Join-Path $source $file)) { Copy-Item (Join-Path $source $file) $target -Force }
    }

    Write-Host "Updated to $Name. Starting the Duel Bot..." -ForegroundColor Green
    Start-Sleep -Seconds 2   # long enough to read before the window closes
}
catch {
    Write-Host ''
    Write-Host "Update failed: $($_.Exception.Message)" -ForegroundColor Red
    Read-Host 'Press Enter to close (your current version starts instead)'
    exit 1
}
finally {
    if (Test-Path $temp) { Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue }
}
