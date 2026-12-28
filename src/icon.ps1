# Draws the app icon: a list of chats with a green, a yellow and a red light. Only needed when the icon changes.
param([string]$To = (Join-Path $PSScriptRoot 'icon.ico'))
Add-Type -AssemblyName System.Drawing
# Side of the icon and of a light, gap between the rows, thickness of a line. Each size has a pixel grid of its own, so that the small ones stay sharp.
$sizes = @(16, 3, 1, 1), @(20, 4, 1, 2), @(24, 4, 3, 2), @(32, 6, 3, 4), @(40, 7, 5, 5), @(48, 9, 5, 5), @(64, 12, 7, 6), @(256, 46, 26, 26)
$lights = '#26B05C', '#F0AC1E', '#E8422E'
$long = 1.0, 0.7, 0.87 # how long the lines are
$paper = '#FCF9F3', '#E8E2D7'; $edge = '#C4BCAD'; $ink = '#5C5750'

function New-Color([string]$hex) { [System.Drawing.ColorTranslator]::FromHtml($hex) }
function Add-Box($g, $brush, [float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    if ($r -lt 0.6) { $g.FillRectangle($brush, $x, $y, $w, $h); return }
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90); $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    $g.FillPath($brush, $p)
}

$frames = foreach ($z in $sizes) {
    $s, $side, $gap, $thick = $z
    $b = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($b)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'Half' # whole numbers are the edges of pixels
    $whole = New-Object System.Drawing.RectangleF 0, -1, $s, ($s + 2)
    $rim = [Math]::Max(1, [Math]::Round($s / 64)); $inside = $s - 2 * $rim
    Add-Box $g (New-Object System.Drawing.SolidBrush (New-Color $edge)) 0 0 $s $s ($s * 0.22)
    Add-Box $g (New-Object System.Drawing.Drawing2D.LinearGradientBrush $whole, (New-Color $paper[0]), (New-Color $paper[1]), 90) $rim $rim $inside $inside ($s * 0.22 - $rim)
    $x = [Math]::Max(2, [Math]::Round($s * 0.18)); $start = $x + $side + [Math]::Max(2, [Math]::Round($s * 0.1))
    $y = [Math]::Ceiling(($s - 3 * $side - 2 * $gap) / 2)
    for ($i = 0; $i -lt 3; $i++) {
        Add-Box $g (New-Object System.Drawing.SolidBrush (New-Color $lights[$i])) $x $y $side $side $(if ($side -ge 6) { $side * 0.22 } else { 0 })
        Add-Box $g (New-Object System.Drawing.SolidBrush (New-Color $ink)) $start ($y + ($side - $thick) / 2) ([Math]::Round(($s - $x - $start) * $long[$i])) $thick ($thick * 0.3)
        $y += $side + $gap
    }
    $g.Dispose()
    $m = New-Object IO.MemoryStream
    $b.Save($m, [System.Drawing.Imaging.ImageFormat]::Png)
    , $m.ToArray()
}
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $n = if ($sizes[$i][0] -eq 256) { 0 } else { $sizes[$i][0] }
    $w.Write([byte]$n); $w.Write([byte]$n); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$frames[$i].Length); $w.Write([uint32]$offset); $offset += $frames[$i].Length
}
foreach ($f in $frames) { $w.Write($f) }
[IO.File]::WriteAllBytes($To, $out.ToArray())
