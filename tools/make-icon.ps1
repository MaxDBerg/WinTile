# Generates assets\wintile.ico (multi-size, PNG entries). Run once; the .ico is checked in.
Add-Type -AssemblyName System.Drawing
$out = Join-Path $PSScriptRoot "..\assets\wintile.ico"
New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null

function Draw([int]$s) {
  $bmp = New-Object System.Drawing.Bitmap $s, $s
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'
  $g.Clear([System.Drawing.Color]::Transparent)
  $r = [Math]::Max(2, [int]($s * 0.2))
  $bg = New-Object System.Drawing.Drawing2D.GraphicsPath
  $bg.AddArc(0, 0, $r*2, $r*2, 180, 90); $bg.AddArc($s-$r*2-1, 0, $r*2, $r*2, 270, 90)
  $bg.AddArc($s-$r*2-1, $s-$r*2-1, $r*2, $r*2, 0, 90); $bg.AddArc(0, $s-$r*2-1, $r*2, $r*2, 90, 90); $bg.CloseFigure()
  $g.FillPath((New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(24,24,27))), $bg)
  $pad = [Math]::Max(2, [int]($s * 0.16)); $gap = [Math]::Max(1, [int]($s * 0.07))
  $inner = $s - 2*$pad; $half = [int](($inner - $gap) / 2)
  $accent = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0x33,0xcc,0xff))
  $soft = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(0x1f,0x8f,0xb8))
  $tr = [Math]::Max(1, [int]($s * 0.06))
  function Tile($x,$y,$w,$h,$b) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = $tr*2
    $p.AddArc($x,$y,$d,$d,180,90); $p.AddArc($x+$w-$d,$y,$d,$d,270,90)
    $p.AddArc($x+$w-$d,$y+$h-$d,$d,$d,0,90); $p.AddArc($x,$y+$h-$d,$d,$d,90,90); $p.CloseFigure()
    $g.FillPath($b, $p)
  }
  Tile $pad $pad $half $inner $accent
  Tile ($pad+$half+$gap) $pad ($inner-$half-$gap) $half $soft
  Tile ($pad+$half+$gap) ($pad+$half+$gap) ($inner-$half-$gap) ($inner-$half-$gap) $soft
  $g.Dispose()
  $ms = New-Object System.IO.MemoryStream
  $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
  $bmp.Dispose()
  $script:last = $ms.ToArray()
}

$sizes = 16, 24, 32, 48, 64, 128, 256
$images = New-Object 'System.Collections.Generic.List[byte[]]'
foreach ($s in $sizes) { Draw $s | Out-Null; $images.Add($script:last) }
$fs = [System.IO.File]::Create($out)
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
  $s = $sizes[$i]; $img = $images[$i]
  $w.Write([byte]($s % 256)); $w.Write([byte]($s % 256)); $w.Write([byte]0); $w.Write([byte]0)
  $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]$img.Length); $w.Write([UInt32]$offset)
  $offset += $img.Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Close()
"wrote $out"
