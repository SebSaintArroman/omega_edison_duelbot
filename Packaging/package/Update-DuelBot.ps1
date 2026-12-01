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
# GitHub needs TLS 1.2, which older Windows PowerShell setups don't turn on by themselves.
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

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

# ---------------------------------------------------------------- downloading only the changes
# The package zip is about 75 MB, but an update usually changes about 3 MB of it (the bot's own files and the page); the
# .NET runtime and the card scripts rarely change. GitHub serves parts of a download (HTTP range requests), so:
#   1. read the zip's index from its end (where each file sits in the zip),
#   2. fetch the package's files.sha256 (every file's SHA-256 and size, written by Package-DuelBot.ps1),
#   3. compare it with the installed files, and fetch and unpack only the files that differ.
# Anything unexpected (a package without files.sha256, a server that ignores ranges) throws, and the caller downloads
# the whole zip instead.

$PackageRoot = 'DuelBot/'   # the zip's root folder
$ManifestName = 'files.sha256'

# One range of the download: bytes $from..$to. Asks the URL directly (no redirects: Resolve-DownloadUrl first), and
# insists on a partial answer.
function Get-Range([string] $url, [long] $from, [long] $to) {
    $request = [System.Net.HttpWebRequest]::Create($url)
    $request.UserAgent = 'DuelBot-installer'
    $request.AllowAutoRedirect = $false
    $request.AddRange($from, $to)
    $response = $request.GetResponse()
    try {
        if ([int]$response.StatusCode -ne 206) { throw "the server sent the whole file (status $([int]$response.StatusCode)) instead of a part" }
        $total = [long](($response.Headers['Content-Range']) -replace '^.*/', '')
        $buffer = New-Object System.IO.MemoryStream
        $response.GetResponseStream().CopyTo($buffer)
        return @{ Bytes = $buffer.ToArray(); Total = $total }
    } finally { $response.Dispose() }
}

# GitHub sends release downloads on to a storage server: find where, so the range requests go straight there. Returns
# that URL and the download's size (its storage server refuses "the last N bytes" ranges, so the index is asked for by
# position).
function Resolve-DownloadUrl([string] $url) {
    for ($i = 0; $i -lt 6; $i++) {
        $request = [System.Net.HttpWebRequest]::Create($url)
        $request.UserAgent = 'DuelBot-installer'
        $request.AllowAutoRedirect = $false
        $request.AddRange(0, 0)
        $response = $request.GetResponse()
        try {
            $code = [int]$response.StatusCode
            if ($code -lt 300 -or $code -ge 400) {
                if ($code -ne 206) { throw "the server doesn't send parts of the download (status $code)" }
                return @{ Url = $url; Total = [long](($response.Headers['Content-Range']) -replace '^.*/', '') }
            }
            $url = (New-Object System.Uri ((New-Object System.Uri $url), $response.Headers['Location'])).AbsoluteUri
        } finally { $response.Dispose() }
    }
    throw 'too many redirects'
}

# The zip's index: name -> where the file's data sits (Local .. End), how it's stored (Method, Comp bytes).
function Get-ZipIndex([string] $url, [long] $total) {
    $tailStart = [math]::Max(0, $total - 65557)   # the end record (22 bytes) plus room for a zip comment
    $tail = (Get-Range $url $tailStart ($total - 1)).Bytes
    $end = -1
    for ($i = $tail.Length - 22; $i -ge 0; $i--) {
        if ($tail[$i] -eq 0x50 -and $tail[$i + 1] -eq 0x4b -and $tail[$i + 2] -eq 5 -and $tail[$i + 3] -eq 6) { $end = $i; break }
    }
    if ($end -lt 0) { throw 'the package has no zip index' }
    $count = [BitConverter]::ToUInt16($tail, $end + 10)
    $size = [BitConverter]::ToUInt32($tail, $end + 12)
    $offset = [BitConverter]::ToUInt32($tail, $end + 16)
    if ($count -eq 0xFFFF -or $offset -eq [uint32]::MaxValue) { throw 'the package is a zip64 file' }
    $index = (Get-Range $url $offset ($offset + $size - 1)).Bytes

    $entries = New-Object System.Collections.Generic.List[object]
    $p = 0
    for ($n = 0; $n -lt $count; $n++) {
        if ([BitConverter]::ToUInt32($index, $p) -ne 0x02014b50) { throw 'the zip index is damaged' }
        $nameLength = [BitConverter]::ToUInt16($index, $p + 28)
        $entries.Add([pscustomobject]@{
            # Windows PowerShell's zip (the release build's) writes backslashes: one separator throughout.
            Name   = [System.Text.Encoding]::UTF8.GetString($index, $p + 46, $nameLength).Replace('\', '/')
            Method = [BitConverter]::ToUInt16($index, $p + 10)
            Comp   = [long][BitConverter]::ToUInt32($index, $p + 20)
            Local  = [long][BitConverter]::ToUInt32($index, $p + 42)
            End    = [long]0
        })
        $p += 46 + $nameLength + [BitConverter]::ToUInt16($index, $p + 30) + [BitConverter]::ToUInt16($index, $p + 32)
    }
    # Each file's bytes run up to the next file's header (the last one's up to the index).
    $sorted = @($entries | Sort-Object Local)
    for ($i = 0; $i -lt $sorted.Count; $i++) {
        $sorted[$i].End = if ($i + 1 -lt $sorted.Count) { $sorted[$i + 1].Local } else { [long]$offset }
    }
    $byName = @{}
    foreach ($e in $sorted) { $byName[$e.Name] = $e }
    return $byName
}

# Fetches the given zip entries and unpacks them under $destination (paths below the zip's root folder). Entries close
# together in the zip come in one request.
function Save-ZipEntries([string] $url, $entries, [string] $destination, [string] $label) {
    $runs = New-Object System.Collections.Generic.List[object]
    foreach ($e in @($entries | Sort-Object Local)) {
        $last = if ($runs.Count) { $runs[$runs.Count - 1] } else { $null }
        if ($last -and $e.Local - $last.End -le 512KB) { $last.Entries.Add($e); $last.End = $e.End }
        else {
            $run = [pscustomobject]@{ Start = $e.Local; End = $e.End; Entries = (New-Object System.Collections.Generic.List[object]) }
            $run.Entries.Add($e)
            $runs.Add($run)
        }
    }
    $total = 0L
    foreach ($r in $runs) { $total += $r.End - $r.Start }
    $done = 0L
    foreach ($r in $runs) {
        $bytes = (Get-Range $url $r.Start ($r.End - 1)).Bytes
        foreach ($e in $r.Entries) {
            $o = [int]($e.Local - $r.Start)
            if ([BitConverter]::ToUInt32($bytes, $o) -ne 0x04034b50) { throw "the package's data for $($e.Name) is damaged" }
            $data = $o + 30 + [BitConverter]::ToUInt16($bytes, $o + 26) + [BitConverter]::ToUInt16($bytes, $o + 28)
            $path = Join-Path $destination ($e.Name.Substring($PackageRoot.Length) -replace '/', '\')
            [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($path))
            $packed = New-Object System.IO.MemoryStream ($bytes, $data, [int]$e.Comp)
            $output = [System.IO.File]::Create($path)
            try {
                if ($e.Method -eq 8) {
                    $inflate = New-Object System.IO.Compression.DeflateStream ($packed, [System.IO.Compression.CompressionMode]::Decompress)
                    try { $inflate.CopyTo($output) } finally { $inflate.Dispose() }
                } elseif ($e.Method -eq 0) {
                    $packed.CopyTo($output)
                } else { throw "$($e.Name) uses an unknown zip method ($($e.Method))" }
            } finally { $output.Dispose(); $packed.Dispose() }
        }
        $done += $r.End - $r.Start
        Show-Bar $label $done $total ('{0:N1} / {1:N1} MB' -f ($done / 1MB), ($total / 1MB))
    }
    Write-Host ''
}

function Get-Sha256([string] $path, $sha) {
    $stream = [System.IO.File]::OpenRead($path)
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') } finally { $stream.Dispose() }
}

# A files.sha256 list: path -> (sha256, size, path). Lines: <sha256> <size> <path>
function Read-Manifest([string] $path) {
    $list = @{}
    foreach ($line in [System.IO.File]::ReadAllLines($path)) {
        $parts = $line.Split([char[]]@(' '), 3)
        if ($parts.Count -eq 3) { $list[$parts[2]] = $parts }
    }
    return $list
}

# Downloads into $destination only the package files that differ from this install (plus the package's files.sha256).
function Save-ChangedFiles([string] $zipUrl, [string] $destination) {
    Add-Type -AssemblyName System.IO.Compression
    Write-Host 'Reading the package index...'
    $download = Resolve-DownloadUrl $zipUrl
    $url = $download.Url
    $index = Get-ZipIndex $url $download.Total
    $manifestEntry = $index[$PackageRoot + $ManifestName]
    if (-not $manifestEntry) { throw "this package has no $ManifestName" }
    $manifestDir = Join-Path $temp 'manifest'
    Save-ZipEntries $url @($manifestEntry) $manifestDir 'Index      '
    $wanted = Read-Manifest (Join-Path $manifestDir $ManifestName)
    # The installed package's own list (installed with it): its hashes stand for the installed files, so nothing needs
    # hashing. Only an install without one hashes its files (a few seconds).
    $installedList = Join-Path $target $ManifestName
    $installed = if ([System.IO.File]::Exists($installedList)) { Read-Manifest $installedList } else { $null }
    # Every installed file's size, in one pass over the folder (a lookup per file took far longer).
    $sizes = @{}
    $prefix = [System.IO.Path]::GetFullPath($target).TrimEnd('\').Length + 1
    foreach ($f in (New-Object System.IO.DirectoryInfo $target).EnumerateFiles('*', [System.IO.SearchOption]::AllDirectories)) {
        $sizes[$f.FullName.Substring($prefix).Replace('\', '/')] = $f.Length
    }

    $sha = [System.Security.Cryptography.SHA256]::Create()
    $changed = New-Object System.Collections.Generic.List[object]
    $files = @($index.Values | Where-Object { -not $_.Name.EndsWith('/') })
    $i = 0
    foreach ($e in $files) {
        $i++
        $relative = $e.Name.Substring($PackageRoot.Length)
        $expected = $wanted[$relative]
        $same = $false
        # A missing file, or one whose size differs from the list (edited or half-copied), is fetched either way.
        # The version files are always fetched: they're tiny, and they decide whether the update counts as installed.
        if ($expected -and $relative -notin 'tag.txt', 'release.txt', 'version.txt' -and
            $sizes.ContainsKey($relative) -and $sizes[$relative] -eq [long]$expected[1]) {
            $local = [System.IO.Path]::Combine($target, $relative.Replace('/', '\'))
            $had = if ($installed) { $installed[$relative] } else { $null }
            $same = if ($had) { $had[0] -eq $expected[0] } else { (Get-Sha256 $local $sha) -eq $expected[0] }
        }
        if (-not $same) { $changed.Add($e) }
        if ($i % 500 -eq 0 -or $i -eq $files.Count) { Show-Bar 'Checking   ' $i $files.Count ('{0:N0} / {1:N0} files' -f $i, $files.Count) }
    }
    Write-Host ''
    $sha.Dispose()

    $size = 0L
    foreach ($e in $changed) { $size += $e.Comp }
    Write-Host ('{0:N0} of {1:N0} files changed ({2:N1} MB to download).' -f $changed.Count, $files.Count, ($size / 1MB))
    Save-ZipEntries $url $changed $destination 'Downloading'
}

try {
    Write-Host "== Updating the Duel Bot to $Name ==" -ForegroundColor Cyan
    New-Item -ItemType Directory -Force $temp | Out-Null
    $zip = Join-Path $temp 'DuelBot.zip'
    $source = Join-Path $temp 'files\DuelBot'

    # Only the files that changed, when it can (see Save-ChangedFiles); otherwise the whole package, as before.
    $quick = $false
    try {
        Save-ChangedFiles $ZipUrl $source
        $quick = $true
    } catch {
        Write-Host ''
        Write-Host "Can't download only the changes ($($_.Exception.Message)): downloading the whole package." -ForegroundColor Yellow
        if (Test-Path (Join-Path $temp 'files')) { Remove-Item (Join-Path $temp 'files') -Recurse -Force }
    }
    if (-not $quick) {
        Get-FileWithProgress $ZipUrl $zip
        Expand-ZipWithProgress $zip (Join-Path $temp 'files')
    }
    if (-not (Test-Path (Join-Path $source 'tag.txt'))) { throw 'the download is not a Duel Bot package' }

    Write-Host "Installing to $target ..."
    robocopy $source $target /E /XF tag.txt release.txt files.sha256 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "copying the files failed (robocopy code $LASTEXITCODE)" }
    # The version files last: an update stopped part-way (window closed, error) still reads as the old version, so the
    # launcher says it didn't finish and offers it again, which copies everything properly.
    foreach ($file in 'files.sha256', 'release.txt', 'tag.txt') {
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
