# Draws the app icon: white rays on clay, put together as a gauge. Only needed when the icon changes.
param([string]$To = (Join-Path $PSScriptRoot 'icon.ico'))
Add-Type -AssemblyName System.Drawing
# Side of the icon, number of rays, how many of them are pale, the point where they meet (x is the middle), where they begin and end, and how thick they are.
$sizes = @(16, 5, 1, 11, 3, 5.6, 2), @(20, 5, 1, 14, 3.6, 7.2, 2), @(24, 5, 1, 17, 4.2, 8.6, 2.6), @(32, 7, 2, 22.4, 5.4, 11, 2.6), @(40, 7, 2, 28, 6.8, 13.8, 3.2),
    @(48, 7, 2, 33.6, 8.2, 16.6, 3.9), @(64, 7, 2, 44.8, 10.9, 22, 5.2), @(256, 7, 2, 179, 43.5, 88, 21)
$clay = '#DE7D5E', '#C6613F'

$frames = foreach ($z in $sizes) {
    $s, $rays, $pale, $y, $from, $to2, $thick = $z
    $b = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($b)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'Half' # whole numbers are the edges of pixels
    $d = [float](2 * 0.225 * $s); $e = $s - $d
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $p.AddArc(0, 0, $d, $d, 180, 90); $p.AddArc($e, 0, $d, $d, 270, 90); $p.AddArc($e, $e, $d, $d, 0, 90); $p.AddArc(0, $e, $d, $d, 90, 90); $p.CloseFigure()
    $whole = New-Object System.Drawing.RectangleF 0, -1, $s, ($s + 2)
    $g.FillPath((New-Object System.Drawing.Drawing2D.LinearGradientBrush $whole, ([System.Drawing.ColorTranslator]::FromHtml($clay[0])), ([System.Drawing.ColorTranslator]::FromHtml($clay[1])), 90), $p)
    for ($i = 0; $i -lt $rays; $i++) {
        $angle = [Math]::PI * (1 - $i / ($rays - 1)); $cos = [Math]::Cos($angle); $sin = [Math]::Sin($angle)
        $alpha = if ($i -ge $rays - $pale) { 115 } else { 255 }
        $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb($alpha, 255, 255, 255)), $thick
        $pen.StartCap = $pen.EndCap = 'Round'
        $g.DrawLine($pen, [float]($s / 2 + $cos * $from), [float]($y - $sin * $from), [float]($s / 2 + $cos * $to2), [float]($y - $sin * $to2))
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
