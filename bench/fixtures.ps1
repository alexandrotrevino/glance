# Writes the sample files bench.ps1 times Glance against. Everything is generated from a fixed seed, so the
# same commit always gets the same files, and nothing is downloaded. Safe to re-run: existing files are kept.
#   .\bench\fixtures.ps1 -Dir C:\temp\glance-bench
param([Parameter(Mandatory = $true)][string]$Dir)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing, System.IO.Compression, System.IO.Compression.FileSystem
New-Item -ItemType Directory -Force $Dir | Out-Null
$Dir = (Resolve-Path $Dir).Path
$rng = New-Object System.Random 1234
$utf8 = New-Object System.Text.UTF8Encoding $false
$words = 'glance preview file explorer window space quick render layout thread stream cache page sheet slide table ' +
         'heading paragraph number value image vector archive folder signature download origin icon tray memory'
$words = $words.Split(' ')

function Sentence([int]$n) {
    $w = New-Object string[] $n
    for ($i = 0; $i -lt $n; $i++) { $w[$i] = $words[$rng.Next($words.Length)] }
    $s = [string]::Join(' ', $w)
    return $s.Substring(0, 1).ToUpperInvariant() + $s.Substring(1) + '.'
}
function Esc([string]$s) { return [System.Security.SecurityElement]::Escape($s) }
function Need([string]$name) {
    $p = Join-Path $Dir $name
    if (Test-Path $p) { return $null }
    Write-Host "  making $name"
    return $p
}
function Zip([string]$path, [hashtable]$parts) {
    $z = [System.IO.Compression.ZipFile]::Open($path, 'Create')
    try {
        foreach ($k in ($parts.Keys | Sort-Object)) {
            $e = $z.CreateEntry($k)
            $w = New-Object System.IO.StreamWriter($e.Open(), $utf8)
            $w.Write($parts[$k]); $w.Dispose()
        }
    } finally { $z.Dispose() }
}

# ---------------------------------------------------------------- text
if ($p = Need 'code.cs') {
    $sb = New-Object System.Text.StringBuilder
    for ($i = 0; $i -lt 4000; $i++) {
        if ($i % 40 -eq 0) { [void]$sb.AppendLine("    // $(Sentence 10)") ; [void]$sb.AppendLine("    static int Method$i(int a, string b)") ; [void]$sb.AppendLine('    {') }
        [void]$sb.AppendLine("        var v$i = a * $i + b.Length; // $(Sentence 6)")
        if ($i % 40 -eq 39) { [void]$sb.AppendLine("        return a;") ; [void]$sb.AppendLine('    }') }
    }
    [IO.File]::WriteAllText($p, $sb.ToString(), $utf8)
}
if ($p = Need 'big.log') {
    # 50 MB: Glance reads only the first 512 KB, so this should open as fast as a small file.
    $w = New-Object System.IO.StreamWriter($p, $false, $utf8)
    $line = "2026-12-09T12:00:00.000Z INFO  worker-07 request handled in 12 ms, status 200, bytes 18432, path /api/items"
    $n = [int](50MB / ($line.Length + 2))
    for ($i = 0; $i -lt $n; $i++) { $w.WriteLine($line) }
    $w.Dispose()
}

# ---------------------------------------------------------------- images
function Picture([string]$path, [int]$w, [int]$h, $format) {
    $b = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($b)
    $g.SmoothingMode = 'AntiAlias'
    $rect = New-Object System.Drawing.Rectangle 0, 0, $w, $h
    $bg = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(30, 60, 120)), ([System.Drawing.Color]::FromArgb(240, 120, 160)), 35.0
    $g.FillRectangle($bg, $rect)
    for ($i = 0; $i -lt 2500; $i++) {
        $c = [System.Drawing.Color]::FromArgb(90 + $rng.Next(120), $rng.Next(256), $rng.Next(256), $rng.Next(256))
        $br = New-Object System.Drawing.SolidBrush $c
        $s = 10 + $rng.Next([int]($w / 12))
        $g.FillEllipse($br, $rng.Next($w), $rng.Next($h), $s, $s)
        $br.Dispose()
    }
    $g.Dispose(); $bg.Dispose()
    $b.Save($path, $format)
    $b.Dispose()
}
if ($p = Need 'photo.jpg') { Picture $p 6000 4000 ([System.Drawing.Imaging.ImageFormat]::Jpeg) }
if ($p = Need 'image.png') { Picture $p 2000 2000 ([System.Drawing.Imaging.ImageFormat]::Png) }

if ($p = Need 'drawing.svg') {
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine('<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1600 1200" width="1600" height="1200">')
    [void]$sb.AppendLine('<defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="#1e3c78"/><stop offset="1" stop-color="#f078a0"/></linearGradient>')
    [void]$sb.AppendLine('<radialGradient id="r"><stop offset="0" stop-color="#fff" stop-opacity=".8"/><stop offset="1" stop-color="#fff" stop-opacity="0"/></radialGradient></defs>')
    [void]$sb.AppendLine('<rect width="1600" height="1200" fill="url(#g)"/>')
    for ($i = 0; $i -lt 1500; $i++) {
        $x = $rng.Next(1600); $y = $rng.Next(1200)
        $col = '#{0:x2}{1:x2}{2:x2}' -f $rng.Next(256), $rng.Next(256), $rng.Next(256)
        switch ($i % 4) {
            0 { [void]$sb.AppendLine("<circle cx=`"$x`" cy=`"$y`" r=`"$(4 + $rng.Next(40))`" fill=`"$col`" fill-opacity=`".6`"/>") }
            1 { [void]$sb.AppendLine("<path d=`"M$x $y c 40 -60 120 -60 160 0 s 120 60 160 0`" stroke=`"$col`" stroke-width=`"3`" fill=`"none`"/>") }
            2 { [void]$sb.AppendLine("<g transform=`"translate($x $y) rotate($($rng.Next(360)))`"><rect width=`"60`" height=`"30`" rx=`"6`" fill=`"url(#r)`" stroke=`"$col`"/></g>") }
            3 { [void]$sb.AppendLine("<polygon points=`"$x,$y $($x+30),$($y+50) $($x-30),$($y+50)`" fill=`"$col`" opacity=`".5`"/>") }
        }
    }
    for ($i = 0; $i -lt 40; $i++) { [void]$sb.AppendLine("<text x=`"$($rng.Next(1400))`" y=`"$($rng.Next(1200))`" font-family=`"Segoe UI`" font-size=`"28`" fill=`"#fff`">$(Esc (Sentence 3))</text>") }
    [void]$sb.AppendLine('</svg>')
    [IO.File]::WriteAllText($p, $sb.ToString(), $utf8)
}

# ---------------------------------------------------------------- HTML
if ($p = Need 'page.html') {
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.AppendLine('<!DOCTYPE html><html><head><meta charset="utf-8"><title>Glance benchmark page</title><style>body{font:16px sans-serif}</style></head><body>')
    for ($s = 0; $s -lt 60; $s++) {
        [void]$sb.AppendLine("<h2>Section $s</h2>")
        for ($i = 0; $i -lt 25; $i++) { [void]$sb.AppendLine("<p>$(Esc (Sentence 30)) <a href=`"#s$s`">link</a> <b>bold</b> <code>code()</code></p>") }
        [void]$sb.AppendLine('<ul>'); for ($i = 0; $i -lt 6; $i++) { [void]$sb.AppendLine("<li>$(Esc (Sentence 8))</li>") }; [void]$sb.AppendLine('</ul>')
        [void]$sb.AppendLine('<pre>for (int i = 0; i &lt; n; i++) { total += values[i]; }</pre>')
    }
    [void]$sb.AppendLine('<table><tr><th>Name</th><th>Size</th><th>Kind</th></tr>')
    for ($i = 0; $i -lt 500; $i++) { [void]$sb.AppendLine("<tr><td>file$i.txt</td><td>$($rng.Next(100000))</td><td>Text</td></tr>") }
    [void]$sb.AppendLine('</table><script>var x = 1;</script></body></html>')
    [IO.File]::WriteAllText($p, $sb.ToString(), $utf8)
}

# ---------------------------------------------------------------- Office
$ct = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>{0}</Types>'
$rel = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'

if ($p = Need 'report.docx') {
    $w = 'http://schemas.openxmlformats.org/wordprocessingml/2006/main'
    $sb = New-Object System.Text.StringBuilder
    [void]$sb.Append("<?xml version=`"1.0`" encoding=`"UTF-8`" standalone=`"yes`"?><w:document xmlns:w=`"$w`"><w:body>")
    for ($i = 0; $i -lt 2500; $i++) {
        if ($i % 50 -eq 0) { [void]$sb.Append("<w:p><w:pPr><w:pStyle w:val=`"Heading1`"/></w:pPr><w:r><w:t>Chapter $($i / 50 + 1)</w:t></w:r></w:p>") }
        if ($i % 10 -eq 5) { [void]$sb.Append("<w:p><w:pPr><w:numPr><w:ilvl w:val=`"0`"/><w:numId w:val=`"1`"/></w:numPr></w:pPr><w:r><w:t>$(Esc (Sentence 8))</w:t></w:r></w:p>"); continue }
        [void]$sb.Append("<w:p><w:r><w:t xml:space=`"preserve`">$(Esc (Sentence 40)) </w:t></w:r><w:r><w:rPr><w:b/></w:rPr><w:t>$(Esc (Sentence 4))</w:t></w:r></w:p>")
    }
    [void]$sb.Append('<w:tbl>')
    for ($r = 0; $r -lt 60; $r++) { [void]$sb.Append('<w:tr>'); for ($c = 0; $c -lt 5; $c++) { [void]$sb.Append("<w:tc><w:p><w:r><w:t>R$r C$c</w:t></w:r></w:p></w:tc>") }; [void]$sb.Append('</w:tr>') }
    [void]$sb.Append('</w:tbl></w:body></w:document>')
    Zip $p @{
        '[Content_Types].xml' = ($ct -f '<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>')
        '_rels/.rels' = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><Relationships xmlns=`"http://schemas.openxmlformats.org/package/2006/relationships`"><Relationship Id=`"rId1`" Type=`"$rel/officeDocument`" Target=`"word/document.xml`"/></Relationships>"
        'word/document.xml' = $sb.ToString()
        'word/styles.xml' = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><w:styles xmlns:w=`"$w`"><w:style w:type=`"paragraph`" w:styleId=`"Heading1`"><w:name w:val=`"heading 1`"/><w:pPr><w:outlineLvl w:val=`"0`"/></w:pPr></w:style></w:styles>"
        'word/numbering.xml' = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><w:numbering xmlns:w=`"$w`"><w:abstractNum w:abstractNumId=`"0`"><w:lvl w:ilvl=`"0`"><w:start w:val=`"1`"/><w:numFmt w:val=`"decimal`"/><w:lvlText w:val=`"%1.`"/></w:lvl></w:abstractNum><w:num w:numId=`"1`"><w:abstractNumId w:val=`"0`"/></w:num></w:numbering>"
    }
}

if ($p = Need 'sheet.xlsx') {
    $s = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
    $strings = New-Object System.Text.StringBuilder
    $nStr = 200
    [void]$strings.Append("<?xml version=`"1.0`" encoding=`"UTF-8`"?><sst xmlns=`"$s`" count=`"$nStr`" uniqueCount=`"$nStr`">")
    for ($i = 0; $i -lt $nStr; $i++) { [void]$strings.Append("<si><t>$(Esc (Sentence 3))</t></si>") }
    [void]$strings.Append('</sst>')
    $cols = 'ABCDEFGHIJKL'
    $sheet = New-Object System.Text.StringBuilder
    [void]$sheet.Append("<?xml version=`"1.0`" encoding=`"UTF-8`"?><worksheet xmlns=`"$s`"><sheetData>")
    for ($r = 1; $r -le 6000; $r++) {
        [void]$sheet.Append("<row r=`"$r`">")
        for ($c = 0; $c -lt 12; $c++) {
            $ref = "$($cols[$c])$r"
            if ($c % 3 -eq 0) { [void]$sheet.Append("<c r=`"$ref`" t=`"s`"><v>$($rng.Next($nStr))</v></c>") }
            elseif ($c % 3 -eq 1) { [void]$sheet.Append("<c r=`"$ref`" s=`"1`"><v>$(40000 + $rng.Next(5000))</v></c>") }
            else { [void]$sheet.Append("<c r=`"$ref`"><v>$($rng.Next(1000000) / 100.0)</v></c>") }
        }
        [void]$sheet.Append('</row>')
    }
    [void]$sheet.Append('</sheetData></worksheet>')
    $small = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><worksheet xmlns=`"$s`"><sheetData><row r=`"1`"><c r=`"A1`"><v>1</v></c></row></sheetData></worksheet>"
    Zip $p @{
        '[Content_Types].xml' = ($ct -f '<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>')
        '_rels/.rels' = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><Relationships xmlns=`"http://schemas.openxmlformats.org/package/2006/relationships`"><Relationship Id=`"rId1`" Type=`"$rel/officeDocument`" Target=`"xl/workbook.xml`"/></Relationships>"
        'xl/workbook.xml' = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><workbook xmlns=`"$s`" xmlns:r=`"$rel`"><sheets><sheet name=`"Data`" sheetId=`"1`" r:id=`"rId1`"/><sheet name=`"Notes`" sheetId=`"2`" r:id=`"rId2`"/></sheets></workbook>"
        'xl/_rels/workbook.xml.rels' = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><Relationships xmlns=`"http://schemas.openxmlformats.org/package/2006/relationships`"><Relationship Id=`"rId1`" Type=`"$rel/worksheet`" Target=`"worksheets/sheet1.xml`"/><Relationship Id=`"rId2`" Type=`"$rel/worksheet`" Target=`"worksheets/sheet2.xml`"/></Relationships>"
        'xl/sharedStrings.xml' = $strings.ToString()
        'xl/styles.xml' = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><styleSheet xmlns=`"$s`"><cellXfs count=`"2`"><xf numFmtId=`"0`"/><xf numFmtId=`"14`" applyNumberFormat=`"1`"/></cellXfs></styleSheet>"
        'xl/worksheets/sheet1.xml' = $sheet.ToString()
        'xl/worksheets/sheet2.xml' = $small
    }
}

if ($p = Need 'deck.pptx') {
    $a = 'http://schemas.openxmlformats.org/drawingml/2006/main'
    $pm = 'http://schemas.openxmlformats.org/presentationml/2006/main'
    $parts = @{}
    $ids = New-Object System.Text.StringBuilder
    $rels = New-Object System.Text.StringBuilder
    for ($i = 1; $i -le 40; $i++) {
        [void]$ids.Append("<p:sldId id=`"$(255 + $i)`" r:id=`"rId$i`"/>")
        [void]$rels.Append("<Relationship Id=`"rId$i`" Type=`"$rel/slide`" Target=`"slides/slide$i.xml`"/>")
        $bul = New-Object System.Text.StringBuilder
        for ($k = 0; $k -lt 6; $k++) { [void]$bul.Append("<a:p><a:r><a:t>$(Esc (Sentence 9))</a:t></a:r></a:p>") }
        $parts["ppt/slides/slide$i.xml"] = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><p:sld xmlns:a=`"$a`" xmlns:p=`"$pm`" xmlns:r=`"$rel`"><p:cSld><p:spTree>" +
            "<p:sp><p:nvSpPr><p:cNvPr id=`"2`" name=`"Title`"/><p:cNvSpPr/><p:nvPr><p:ph type=`"title`"/></p:nvPr></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/><a:p><a:r><a:t>Slide $i $(Esc (Sentence 3))</a:t></a:r></a:p></p:txBody></p:sp>" +
            "<p:sp><p:nvSpPr><p:cNvPr id=`"3`" name=`"Body`"/><p:cNvSpPr/><p:nvPr><p:ph idx=`"1`"/></p:nvPr></p:nvSpPr><p:spPr/><p:txBody><a:bodyPr/>$($bul.ToString())</p:txBody></p:sp>" +
            "</p:spTree></p:cSld></p:sld>"
    }
    $parts['[Content_Types].xml'] = ($ct -f '<Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>')
    $parts['_rels/.rels'] = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><Relationships xmlns=`"http://schemas.openxmlformats.org/package/2006/relationships`"><Relationship Id=`"rId1`" Type=`"$rel/officeDocument`" Target=`"ppt/presentation.xml`"/></Relationships>"
    $parts['ppt/presentation.xml'] = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><p:presentation xmlns:a=`"$a`" xmlns:p=`"$pm`" xmlns:r=`"$rel`"><p:sldIdLst>$($ids.ToString())</p:sldIdLst><p:sldSz cx=`"12192000`" cy=`"6858000`"/></p:presentation>"
    $parts['ppt/_rels/presentation.xml.rels'] = "<?xml version=`"1.0`" encoding=`"UTF-8`"?><Relationships xmlns=`"http://schemas.openxmlformats.org/package/2006/relationships`">$($rels.ToString())</Relationships>"
    Zip $p $parts
}

# ---------------------------------------------------------------- PDF (written by hand: 30 pages of text and shapes)
if ($p = Need 'doc.pdf') {
    $pages = 30
    $sb = New-Object System.Text.StringBuilder
    $offsets = New-Object 'System.Collections.Generic.List[int]'
    function Obj([string]$body) { $offsets.Add($sb.Length); [void]$sb.Append("$($offsets.Count) 0 obj`n$body`nendobj`n") }
    [void]$sb.Append("%PDF-1.4`n")
    $kids = (1..$pages | ForEach-Object { "$(3 + 2 * $_) 0 R" }) -join ' '
    Obj '<< /Type /Catalog /Pages 2 0 R >>'
    Obj "<< /Type /Pages /Kids [$kids] /Count $pages >>"
    Obj '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>'
    for ($i = 1; $i -le $pages; $i++) {
        $c = New-Object System.Text.StringBuilder
        [void]$c.Append("0.95 0.6 0.7 rg 50 700 512 60 re f 0 g BT /F1 24 Tf 60 720 Td (Page $i) Tj ET`n")
        for ($l = 0; $l -lt 45; $l++) {
            $t = (Sentence 12) -replace '[()\\]', ''
            [void]$c.Append("BT /F1 10 Tf 60 $(670 - 13 * $l) Td ($t) Tj ET`n")
        }
        for ($k = 0; $k -lt 20; $k++) { [void]$c.Append("$($rng.Next(10) / 10.0) 0.4 0.8 RG $($rng.Next(500)) $($rng.Next(80)) m $($rng.Next(500)) $($rng.Next(80)) l S`n") }
        $content = $c.ToString()
        Obj "<< /Length $($content.Length) >>`nstream`n$content`nendstream"
        Obj "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents $($offsets.Count) 0 R >>"
    }
    $xref = $sb.Length
    [void]$sb.Append("xref`n0 $($offsets.Count + 1)`n0000000000 65535 f`r`n")
    foreach ($o in $offsets) { [void]$sb.Append(('{0:D10} 00000 n' -f $o) + "`r`n") }
    [void]$sb.Append("trailer`n<< /Size $($offsets.Count + 1) /Root 1 0 R >>`nstartxref`n$xref`n%%EOF`n")
    [IO.File]::WriteAllText($p, $sb.ToString(), [System.Text.Encoding]::ASCII)
}

# ---------------------------------------------------------------- zip and folder
if ($p = Need 'archive.zip') {
    $z = [System.IO.Compression.ZipFile]::Open($p, 'Create')
    for ($i = 0; $i -lt 3000; $i++) {
        $e = $z.CreateEntry("dir$($i % 25)/sub$($i % 7)/file$i.txt")
        $w = New-Object System.IO.StreamWriter($e.Open(), $utf8); $w.Write((Sentence 50)); $w.Dispose()
    }
    $z.Dispose()
}
if ($p = Need 'folder') {
    New-Item -ItemType Directory $p | Out-Null
    for ($d = 0; $d -lt 20; $d++) {
        $sub = New-Item -ItemType Directory (Join-Path $p "sub$d")
        for ($i = 0; $i -lt 50; $i++) { [IO.File]::WriteAllText((Join-Path $sub.FullName "file$i.txt"), (Sentence 200), $utf8) }
    }
}
