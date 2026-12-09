# Builds bin\Glance.exe using the C# compiler that ships with Windows. Nothing to install.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw   = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc  = Join-Path $fw 'csc.exe'
$bin  = Join-Path $root 'bin'
$exe  = Join-Path $bin 'Glance.exe'
$ico  = Join-Path $bin 'Glance.ico'
New-Item -ItemType Directory -Force $bin | Out-Null

$refs = @(
    'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll',
    'System.IO.Compression.dll', 'System.Xml.dll', 'System.Runtime.dll', 'System.Runtime.WindowsRuntime.dll',
    'System.Runtime.InteropServices.WindowsRuntime.dll'
) | ForEach-Object { "/r:$(Join-Path $fw $_)" }
# The Windows PDF engine is described by Windows.winmd, which comes with the Windows SDK.
# It is only needed to compile; at run time Windows supplies the engine itself.
$winmd = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\UnionMetadata\*\Windows.winmd" -ErrorAction SilentlyContinue |
    Where-Object { $_.Directory.Name -match '^\d+(\.\d+)+$' } |
    Sort-Object { [version]$_.Directory.Name } | Select-Object -Last 1
if (-not $winmd) { throw "Windows SDK metadata (Windows.winmd) not found. Install any Windows 10/11 SDK to build." }
$refs += "/r:$($winmd.FullName)"

$common = @('/nologo', '/target:winexe', '/optimize+', '/unsafe', '/platform:anycpu', '/nowarn:1701,1702',
            "/win32manifest:$(Join-Path $root 'src\app.manifest')") + $refs
$src = Join-Path $root 'src\*.cs'

function Invoke-Csc([string[]]$extra) {
    & $csc @common @extra $src
    if ($LASTEXITCODE -ne 0) { throw "Compile failed." }
}

# Pass 1 builds the exe, which can then draw its own icon; pass 2 embeds that icon.
if (-not (Test-Path $ico)) {
    Invoke-Csc @("/out:$exe")
    & $exe --makeicon $ico | Out-Null
    Start-Sleep -Milliseconds 300
}
Invoke-Csc @("/out:$exe", "/win32icon:$ico")
"Built $exe ({0:N0} KB)" -f ((Get-Item $exe).Length / 1KB)
