# Measures how fast and how light Glance is, and optionally compares two builds side by side.
#
#   .\bench\bench.ps1                                   time bin\Glance.exe (built first if missing)
#   .\bench\bench.ps1 -BaseExe C:\old\Glance.exe        compare against another build; runs are interleaved
#                                                       so both see the same machine conditions
# What it measures:
#   - exe size
#   - startup: launch (--portable) until the app is idle and waiting for input
#   - idle: private memory, working set, handles and threads once Glance has settled in the tray,
#           and CPU time used while idle
#   - per file type: time until the preview window first shows, until it has finished loading (cold, the
#     first preview in a fresh process), the same again with everything warmed up (warm, what you get from
#     the second Space onward), and peak memory
# Sample files come from fixtures.ps1, generated once into -Fixtures. Results go to -Json and -Markdown.
# Nothing here fails on a slowdown: regressions are listed and, inside GitHub Actions, raised as warnings.
param(
    [string]$Exe,
    [string]$BaseExe,
    [int]$Runs = 5,
    [int]$StartupRuns = 3,
    [int]$IdleSeconds = 10,
    [string]$Fixtures = (Join-Path $env:TEMP 'glance-bench'),
    [string]$Json,
    [string]$Markdown,
    [string]$Only          # comma-separated sample names, to time a subset
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if (-not $Exe) {
    $Exe = Join-Path $root 'bin\Glance.exe'
    if (-not (Test-Path $Exe)) { & (Join-Path $root 'build.ps1') }
}
$Exe = (Resolve-Path $Exe).Path
if ($BaseExe) { $BaseExe = (Resolve-Path $BaseExe).Path }
$inv = [System.Globalization.CultureInfo]::InvariantCulture
$inCI = [bool]$env:GITHUB_ACTIONS

Write-Host 'Preparing sample files...'
& (Join-Path $PSScriptRoot 'fixtures.ps1') -Dir $Fixtures
$samples = [ordered]@{
    'Text, 4,000 lines of code' = 'code.cs'
    'Text, 50 MB log'           = 'big.log'
    'JPEG, 6000x4000'           = 'photo.jpg'
    'PNG, 2000x2000'            = 'image.png'
    'SVG, 1,500 shapes'         = 'drawing.svg'
    'HTML, long page'           = 'page.html'
    'Word, 2,500 paragraphs'    = 'report.docx'
    'Excel, 6,000 rows'         = 'sheet.xlsx'
    'PowerPoint, 40 slides'     = 'deck.pptx'
    'PDF, 30 pages'             = 'doc.pdf'
    'Zip, 3,000 entries'        = 'archive.zip'
    'Folder, 1,000 files'       = 'folder'
    'Signed program (notepad)'  = (Join-Path $env:WINDIR 'System32\notepad.exe')
}
if ($Only) {
    $keep = $Only.Split(',') | ForEach-Object { $_.Trim() }
    foreach ($k in @($samples.Keys)) { if ($keep -notcontains $samples[$k] -and $keep -notcontains $k) { $samples.Remove($k) } }
}

$builds = [ordered]@{}
if ($BaseExe) { $builds['base'] = $BaseExe }
$builds['head'] = $Exe
$scratch = Join-Path $env:TEMP ('glance-bench-run-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Force $scratch | Out-Null

function Median($xs) {
    $v = @($xs | Where-Object { $_ -ne $null -and $_ -ge 0 } | Sort-Object)
    if ($v.Count -eq 0) { return $null }
    if ($v.Count % 2) { return [double]$v[($v.Count - 1) / 2] }
    return ([double]$v[$v.Count / 2 - 1] + [double]$v[$v.Count / 2]) / 2
}

# Any running Glance (including an installed copy) shares the single-instance lock, so it is asked to quit
# first and started again at the end. Only the builds under test are ever killed.
function Stop-Glance([string]$exe) {
    $q = Start-Process $exe -ArgumentList '--quit' -PassThru
    $q.WaitForExit(5000) | Out-Null
    Get-Process Glance -ErrorAction SilentlyContinue | ForEach-Object {
        if (-not $_.WaitForExit(5000) -and $builds.Values -contains $_.Path) { $_.Kill() }
    }
}
$restart = @(Get-Process Glance -ErrorAction SilentlyContinue | ForEach-Object { $_.Path } |
    Where-Object { $_ -and $builds.Values -notcontains $_ } | Select-Object -Unique)

# One --snapshot run: returns a hashtable of the numbers it printed, or $null if it failed.
function Snap([string]$exe, [string]$file, [int]$repeat) {
    $png = Join-Path $scratch 'snap.png'
    $log = Join-Path $scratch 'snap.txt'
    Remove-Item $png, $log -ErrorAction SilentlyContinue
    $p = Start-Process $exe -ArgumentList @('--snapshot', "`"$file`"", "`"$png`"", "--repeat=$repeat") `
        -RedirectStandardOutput $log -PassThru
    if (-not $p.WaitForExit(60000)) { $p.Kill(); return $null }
    if (-not (Test-Path $log)) { return $null }
    $text = [string](Get-Content $log -Raw)
    $r = @{ text = $text.Trim(); timedout = $text.Contains('timedout') }
    foreach ($m in [regex]::Matches($text, '(\w+)=(-?[\d.]+)(?:ms|MB)')) {
        $r[$m.Groups[1].Value] = [double]::Parse($m.Groups[2].Value, $inv)
    }
    if (-not $r.ContainsKey('settled')) { return $null }
    if ($r.timedout) { $r.settled = -1; $r.warmsettled = -1 }
    return $r
}

# One resident run: launch, wait for idle, let it trim, sample memory and CPU.
function Resident([string]$exe) {
    Stop-Glance $exe
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process $exe -ArgumentList '--portable' -PassThru
    $ready = $p.WaitForInputIdle(15000)
    $startup = $sw.Elapsed.TotalMilliseconds
    if (-not $ready) { $startup = -1 }
    Start-Sleep -Seconds 4          # Glance hands memory back 3 s after starting
    $p.Refresh()
    $cpu0 = $p.TotalProcessorTime.TotalMilliseconds
    Start-Sleep -Seconds $IdleSeconds
    $p.Refresh()
    $r = @{
        startup  = $startup
        idleCpu  = $p.TotalProcessorTime.TotalMilliseconds - $cpu0
        private  = $p.PrivateMemorySize64 / 1MB
        ws       = $p.WorkingSet64 / 1MB
        handles  = $p.HandleCount
        threads  = $p.Threads.Count
    }
    Stop-Glance $exe
    return $r
}

# ---------------------------------------------------------------- measure
$raw = @{}
foreach ($b in $builds.Keys) { $raw[$b] = @{ resident = @(); snaps = @{} } }

Write-Host "Startup and idle ($StartupRuns runs per build)..."
for ($i = 0; $i -lt $StartupRuns; $i++) {
    $order = @($builds.Keys); if ($i % 2) { [array]::Reverse($order) }
    foreach ($b in $order) { $raw[$b].resident += , (Resident $builds[$b]) }
}

$skipPreviews = @()
$timeouts = New-Object System.Collections.Generic.List[string]
Write-Host "Previews ($Runs runs per sample per build, plus a warm-up)..."
foreach ($name in $samples.Keys) {
    $file = $samples[$name]
    if (-not [IO.Path]::IsPathRooted($file)) { $file = Join-Path $Fixtures $file }
    Write-Host "  $name"
    foreach ($b in $builds.Keys) {
        $raw[$b].snaps[$name] = @()
        if ($skipPreviews -contains $b) { continue }
        $w = Snap $builds[$b] $file 1          # warm the disk and thumbnail caches
        # Builds from before bench.ps1 existed time previews by polling, and can wait out a 12 s timeout:
        # their numbers aren't comparable, so only their startup and idle cost is measured.
        if ($w -and -not $w.ContainsKey('peakws')) {
            Write-Host "    $b build predates precise preview timing; skipping its previews"
            $skipPreviews += $b; continue
        }
    }
    for ($i = 0; $i -lt $Runs; $i++) {
        $order = @($builds.Keys); if ($i % 2) { [array]::Reverse($order) }
        foreach ($b in $order) {
            if ($skipPreviews -contains $b) { continue }
            $r = Snap $builds[$b] $file 4
            if ($r) {
                $raw[$b].snaps[$name] += , $r
                Write-Host "    $b  $($r.text)"
                if ($r.timedout) { $timeouts.Add("$name ($b)") }
            } else { Write-Host "    $b  failed"; $timeouts.Add("$name ($b) failed") }
        }
    }
}
Remove-Item -Recurse -Force $scratch -ErrorAction SilentlyContinue
foreach ($x in $restart) { Write-Host "Restarting $x"; Start-Process $x }

# ---------------------------------------------------------------- summarise
# Each row: label, unit, and how big a change must be before it is called out (relative AND absolute).
$rows = New-Object System.Collections.Generic.List[object]
function Row([string]$group, [string]$label, [string]$unit, [double]$pct, [double]$abs, [scriptblock]$get) {
    $vals = @{}
    foreach ($b in $builds.Keys) { $vals[$b] = & $get $raw[$b] $builds[$b] $group }
    $rows.Add([pscustomobject]@{ group = $group; label = $label; unit = $unit; pct = $pct; abs = $abs
                                 base = $vals['base']; head = $vals['head'] })
}
Row 'App' 'Exe size' 'KB' 0.05 8 { param($r, $exe) (Get-Item $exe).Length / 1KB }
Row 'App' 'Startup to idle' 'ms' 0.25 50 { param($r) Median ($r.resident | ForEach-Object { $_.startup }) }
Row 'App' 'Idle private memory' 'MB' 0.10 2 { param($r) Median ($r.resident | ForEach-Object { $_.private }) }
Row 'App' 'Idle working set' 'MB' 0.25 2 { param($r) Median ($r.resident | ForEach-Object { $_.ws }) }
Row 'App' "Idle CPU over ${IdleSeconds} s" 'ms' 0.50 20 { param($r) Median ($r.resident | ForEach-Object { $_.idleCpu }) }
Row 'App' 'Idle handles' '' 0.15 20 { param($r) Median ($r.resident | ForEach-Object { $_.handles }) }
Row 'App' 'Idle threads' '' 0.25 2 { param($r) Median ($r.resident | ForEach-Object { $_.threads }) }
foreach ($name in $samples.Keys) {
    Row $name 'first preview' 'ms' 0.25 30 { param($r, $e, $n) Median ($r.snaps[$n] | ForEach-Object { $_.settled }) }
    Row $name 'warm preview' 'ms' 0.30 10 { param($r, $e, $n) Median ($r.snaps[$n] | ForEach-Object { $_.warmsettled }) }
    Row $name 'window shown (warm)' 'ms' 0.30 10 { param($r, $e, $n) Median ($r.snaps[$n] | ForEach-Object { $_.warmshown }) }
    Row $name 'peak memory' 'MB' 0.15 5 { param($r, $e, $n) Median ($r.snaps[$n] | ForEach-Object { $_.peakws }) }
}

function Fmt($v, [string]$unit) {
    if ($v -eq $null) { return 'n/a' }
    $f = '{0:0}'; if ($unit -eq 'MB' -or ($unit -eq 'ms' -and [math]::Abs($v) -lt 100)) { $f = '{0:0.0}' }
    $s = [string]::Format($inv, $f, $v)
    if ($unit) { $s += " $unit" }
    return $s
}

$regressions = New-Object System.Collections.Generic.List[string]
$improvements = 0
foreach ($r in $rows) {
    $r | Add-Member verdict ''
    if ($r.base -eq $null -or $r.head -eq $null) { continue }
    $d = $r.head - $r.base
    $rel = 0; if ($r.base -gt 0) { $rel = $d / $r.base }
    if ($d -gt $r.abs -and $rel -gt $r.pct) {
        $r.verdict = 'slower'
        $what = $r.label; if ($r.group -ne 'App') { $what = "$($r.group): $($r.label)" }
        $regressions.Add("$what went from $(Fmt $r.base $r.unit) to $(Fmt $r.head $r.unit) ($([string]::Format($inv, '{0:+0%;-0%}', $rel)))")
    } elseif (-$d -gt $r.abs -and -$rel -gt $r.pct) { $r.verdict = 'faster'; $improvements++ }
}

# ---------------------------------------------------------------- report
$cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name.Trim()
$os = (Get-CimInstance Win32_OperatingSystem).Caption
$md = New-Object System.Text.StringBuilder
[void]$md.AppendLine('<!-- glance-perf -->')
if ($BaseExe) {
    [void]$md.AppendLine('## Glance performance: this change vs. its base')
    if ($regressions.Count -eq 0) { [void]$md.AppendLine("No regressions beyond the noise thresholds. $improvements measure(s) improved.") }
    else {
        [void]$md.AppendLine("**$($regressions.Count) possible regression(s)** (warning only, nothing is blocked):")
        foreach ($x in $regressions) { [void]$md.AppendLine("- $x") }
    }
} else { [void]$md.AppendLine('## Glance performance') }
[void]$md.AppendLine('')
$hdr = '| Measure | '; $sep = '| --- | '
if ($BaseExe) { $hdr += 'Base | This change | Change |'; $sep += '---: | ---: | ---: |' } else { $hdr += 'Value |'; $sep += '---: |' }
$group = $null
foreach ($r in $rows) {
    if ($r.group -ne $group) {
        $group = $r.group
        [void]$md.AppendLine(''); [void]$md.AppendLine("**$group**"); [void]$md.AppendLine(''); [void]$md.AppendLine($hdr); [void]$md.AppendLine($sep)
    }
    if ($BaseExe) {
        $chg = 'n/a'
        if ($r.base -ne $null -and $r.head -ne $null) {
            $chg = [string]::Format($inv, '{0:+0.0;-0.0;0}', $r.head - $r.base)
            if ($r.base -gt 0) { $chg += [string]::Format($inv, ' ({0:+0%;-0%;0%})', ($r.head - $r.base) / $r.base) }
            if ($r.verdict -eq 'slower') { $chg = ":warning: $chg" } elseif ($r.verdict -eq 'faster') { $chg = ":green_circle: $chg" }
        }
        [void]$md.AppendLine("| $($r.label) | $(Fmt $r.base $r.unit) | $(Fmt $r.head $r.unit) | $chg |")
    } else {
        [void]$md.AppendLine("| $($r.label) | $(Fmt $r.head $r.unit) |")
    }
}
if ($timeouts.Count) {
    [void]$md.AppendLine('')
    [void]$md.AppendLine("**Previews that did not finish within 12 s or failed:** $([string]::Join(', ', ($timeouts | Select-Object -Unique)))")
}
if ($skipPreviews.Count) {
    [void]$md.AppendLine('')
    [void]$md.AppendLine("Preview times for the base are n/a: it predates precise preview timing. They will compare once this benchmark is on main.")
}
[void]$md.AppendLine('')
[void]$md.AppendLine("<sub>Medians of $Runs runs per sample and $StartupRuns startups per build, runs interleaved. Machine: $cpu, $os, $([Environment]::ProcessorCount) logical CPUs. " +
    "A change is called out when it is beyond both a relative and an absolute threshold, because shared CI machines are noisy. Generated by bench/bench.ps1.</sub>")
$report = $md.ToString()

Write-Host ''
Write-Host $report
if ($Markdown) { [IO.File]::WriteAllText($Markdown, $report) }
if ($Json) {
    $o = [ordered]@{ machine = "$cpu, $os"; runs = $Runs; exe = $Exe; baseExe = $BaseExe; rows = $rows; raw = $raw }
    [IO.File]::WriteAllText($Json, ($o | ConvertTo-Json -Depth 8))
}
if ($inCI) { foreach ($x in $regressions) { Write-Host "::warning title=Possible performance regression::$x" } }
exit 0
