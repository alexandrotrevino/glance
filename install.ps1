# Installs Glance for the current user (no admin needed):
#   - copies Glance.exe to %LOCALAPPDATA%\Programs\Glance
#   - registers it to start when you sign in
#   - starts it
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src  = Join-Path $root 'bin\Glance.exe'
if (-not (Test-Path $src)) { & (Join-Path $root 'build.ps1') }

$dir = Join-Path $env:LOCALAPPDATA 'Programs\Glance'
$exe = Join-Path $dir 'Glance.exe'
New-Item -ItemType Directory -Force $dir | Out-Null

# Stop any copy that is running (the installed one, or one started from the build folder).
if (Test-Path $exe) { & $exe --quit } else { & $src --quit }
Start-Sleep -Milliseconds 600
Get-Process Glance -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

Copy-Item $src $exe -Force
Set-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'Glance' -Value "`"$exe`""
Start-Process $exe
"Glance is installed at $exe, running, and will start when you sign in."
"Select a file in File Explorer and press Space."
