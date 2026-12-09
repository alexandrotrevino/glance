# Removes Glance: stops it, removes the startup entry, deletes the installed copy.
$dir = Join-Path $env:LOCALAPPDATA 'Programs\Glance'
$exe = Join-Path $dir 'Glance.exe'
if (Test-Path $exe) { & $exe --quit; Start-Sleep -Milliseconds 600 }
Get-Process Glance -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'Glance' -ErrorAction SilentlyContinue
Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue
"Glance has been removed."
