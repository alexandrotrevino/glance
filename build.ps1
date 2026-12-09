# Builds bin\Glance.exe using the C# compiler that ships with Windows. Nothing to install.
#   -Version 1.2.3     stamps the file and product version (default 1.0.0)
#   -Sign              signs the exe with Authenticode after building (see "Signing" below)
param(
    [string]$Version = '1.0.0',
    [switch]$Sign
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$fw   = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$csc  = Join-Path $fw 'csc.exe'
$bin  = Join-Path $root 'bin'
$obj  = Join-Path $root 'obj'
$exe  = Join-Path $bin 'Glance.exe'
$ico  = Join-Path $bin 'Glance.ico'
New-Item -ItemType Directory -Force $bin, $obj | Out-Null

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must look like 1.2.3 (got '$Version')." }
$ver4 = "$Version.0"
@"
[assembly: System.Reflection.AssemblyVersion("$ver4")]
[assembly: System.Reflection.AssemblyFileVersion("$ver4")]
[assembly: System.Reflection.AssemblyInformationalVersion("$Version")]
"@ | Set-Content -Encoding UTF8 (Join-Path $obj 'Version.cs')

$refs = @(
    'System.dll', 'System.Core.dll', 'System.Drawing.dll', 'System.Windows.Forms.dll',
    'System.IO.Compression.dll', 'System.Xml.dll', 'System.Runtime.dll', 'System.Runtime.WindowsRuntime.dll',
    'System.Runtime.InteropServices.WindowsRuntime.dll',
    # UI Automation, to read the selected item in Open and Save dialogs (they are not reachable through the shell)
    'WPF\UIAutomationClient.dll', 'WPF\UIAutomationTypes.dll', 'WPF\WindowsBase.dll'
) | ForEach-Object { "/r:$(Join-Path $fw $_)" }
# The Windows PDF engine is described by Windows.winmd, which comes with the Windows SDK.
# It is only needed to compile; at run time Windows supplies the engine itself.
$winmd = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\UnionMetadata\*\Windows.winmd" -ErrorAction SilentlyContinue |
    Where-Object { $_.Directory.Name -match '^\d+(\.\d+)+$' } |
    Sort-Object { [version]$_.Directory.Name } | Select-Object -Last 1
if (-not $winmd) { throw "Windows SDK metadata (Windows.winmd) not found. Install any Windows 10/11 SDK to build." }
$refs += "/r:$($winmd.FullName)"

$common = @('/nologo', '/target:winexe', '/optimize+', '/unsafe', '/platform:anycpu', '/nowarn:1701,1702',
            "/win32manifest:$(Join-Path $root 'src\app.manifest')",
            "/resource:$(Join-Path $root 'assets\glance.svg'),Glance.icon.svg",
            "/resource:$(Join-Path $root 'assets\glance-small.svg'),Glance.icon-small.svg") + $refs
$src = @((Join-Path $root 'src\*.cs'), (Join-Path $obj 'Version.cs'))

function Invoke-Csc([string[]]$extra) {
    & $csc @common @extra @src
    if ($LASTEXITCODE -ne 0) { throw "Compile failed." }
}

# Pass 1 builds the exe, which can then draw its own icon from the embedded SVGs; pass 2 embeds that icon.
# The .ico is rebuilt whenever either SVG is newer than it.
$svgs = Get-ChildItem (Join-Path $root 'assets\glance*.svg')
if (-not (Test-Path $ico) -or ($svgs | Where-Object { $_.LastWriteTimeUtc -gt (Get-Item $ico).LastWriteTimeUtc })) {
    Invoke-Csc @("/out:$exe")
    & $exe --makeicon $ico | Out-Null
    Start-Sleep -Milliseconds 300
}
Invoke-Csc @("/out:$exe", "/win32icon:$ico")

# Signing: needs a code-signing certificate in the current user's certificate store (an OV/EV certificate,
# or a hardware token that exposes one). Set GLANCE_SIGN_THUMBPRINT to its SHA-1 thumbprint.
# GLANCE_TIMESTAMP_URL overrides the RFC 3161 timestamp server. Timestamping keeps the signature valid
# after the certificate itself expires.
if ($Sign) {
    $thumb = $env:GLANCE_SIGN_THUMBPRINT
    if (-not $thumb) { throw "-Sign needs GLANCE_SIGN_THUMBPRINT set to the signing certificate's thumbprint." }
    $ts = if ($env:GLANCE_TIMESTAMP_URL) { $env:GLANCE_TIMESTAMP_URL } else { 'http://timestamp.digicert.com' }
    $signtool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Parent.Name -match '^\d+(\.\d+)+$' } |
        Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1
    if (-not $signtool) { throw "signtool.exe not found. It comes with the Windows SDK." }
    & $signtool.FullName sign /sha1 $thumb /fd sha256 /tr $ts /td sha256 /d Glance $exe
    if ($LASTEXITCODE -ne 0) { throw "Signing failed." }
    & $signtool.FullName verify /pa $exe
    if ($LASTEXITCODE -ne 0) { throw "Signature did not verify." }
}

$hash = (Get-FileHash $exe -Algorithm SHA256).Hash
"Built $exe ({0:N0} KB), version $Version" -f ((Get-Item $exe).Length / 1KB)
"SHA-256 $hash"
