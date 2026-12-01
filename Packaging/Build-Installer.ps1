# Builds the one-click installer: dist\DuelBot-Setup-<date>.exe.
# Run it on the development machine from the repo (needs Inno Setup 6: https://jrsoftware.org/isdl.php, free):
#   powershell -ExecutionPolicy Bypass -File Packaging\Build-Installer.ps1
# It makes the package (Package-DuelBot.ps1), then compiles installer\DuelBot.iss around the package folder with Inno
# Setup. On the other PC: double-click the exe. It installs to %LOCALAPPDATA%\Programs\DuelBot (no admin needed; an
# earlier install's settings, logs and comments are kept) and asks the setup questions itself: no scripts run.
# Inno Setup, not IExpress: an IExpress exe running PowerShell with -ExecutionPolicy Bypass looks like malware to
# antivirus engines (Defender flagged it), while Inno installers are everyday software.

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$dist = Join-Path $repo 'dist'

# 1. The package (dist\DuelBot, plus the zip that updates download).
& (Join-Path $PSScriptRoot 'Package-DuelBot.ps1')
$zip = Get-ChildItem $dist -Filter 'DuelBot-*.zip' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $zip) { throw 'no package zip was made' }
$stamp = $zip.BaseName.Substring('DuelBot-'.Length)
$package = Join-Path $dist 'DuelBot'

# 2. Inno Setup's compiler.
$iscc = @(
    (Get-Command 'ISCC.exe' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source),
    (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found: install it from https://jrsoftware.org/isdl.php' }

# 3. The installer. Its version is the release name (v1.9.2 (build-26)) on GitHub, the date for a local build.
$version = if ($env:DUELBOT_RELEASE) { $env:DUELBOT_RELEASE } else { "local $stamp" }
$name = "DuelBot-Setup-$stamp"
Write-Host 'Building the installer exe...'
& $iscc /Q "/DPackageDir=$package" "/DAppVersion=$version" "/DOutputName=$name" "/O$dist" (Join-Path $PSScriptRoot 'installer\DuelBot.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed (code $LASTEXITCODE)" }
$exe = Join-Path $dist "$name.exe"
if (-not (Test-Path $exe)) { throw 'Inno Setup did not make the exe' }

$size = '{0:N0} MB' -f ((Get-Item $exe).Length / 1MB)
Write-Host "Done: $exe ($size)"
