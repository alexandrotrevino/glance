# Removes Glance. Same as Settings > Apps > Glance > Uninstall.
$exe = Join-Path $env:LOCALAPPDATA 'Programs\Glance\Glance.exe'
if (Test-Path $exe) {
    (Start-Process $exe -ArgumentList '--uninstall', '--quiet' -PassThru).WaitForExit()
    Start-Sleep -Seconds 3   # the folder is removed a moment after Glance exits
}
"Glance has been removed."
