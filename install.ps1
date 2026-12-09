# Installs Glance for the current user (no admin needed). Same as opening Glance.exe and choosing Install:
#   - copies Glance.exe to %LOCALAPPDATA%\Programs\Glance
#   - adds a Start menu shortcut and an entry in Settings > Apps (with Uninstall)
#   - starts it when you sign in (pass -NoStartup to skip)
#   - starts it now
# Running it again upgrades in place.
param([switch]$NoStartup)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src  = Join-Path $root 'bin\Glance.exe'
if (-not (Test-Path $src)) { & (Join-Path $root 'build.ps1') }

$a = @('--install')
if ($NoStartup) { $a += '--no-startup' }
# WaitForExit, not -Wait: -Wait would also wait for the Glance that --install starts, which keeps running.
$p = Start-Process $src -ArgumentList $a -PassThru
$p.WaitForExit()
if ($p.ExitCode -ne 0) { throw "Install failed (exit code $($p.ExitCode))." }
"Glance is installed at $env:LOCALAPPDATA\Programs\Glance\Glance.exe and running."
"Select a file in File Explorer and press Space."
