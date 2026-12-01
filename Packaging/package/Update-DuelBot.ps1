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
    Write-Host "== Updating the Duel Bot to $Name ==" -ForegroundColor Cyan
    New-Item -ItemType Directory -Force $temp | Out-Null
    $zip = Join-Path $temp 'DuelBot.zip'

    Get-FileWithProgress $ZipUrl $zip

    Expand-ZipWithProgress $zip (Join-Path $temp 'files')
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
