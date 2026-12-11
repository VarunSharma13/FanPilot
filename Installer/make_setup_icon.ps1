# Draws setup.ico: the FanPilot fan tile with an install arrow badge, so FanPilot Setup never looks like the app itself.
param([string]$OutDir = $PSScriptRoot)
Add-Type -AssemblyName System.Drawing

$tile  = [System.Drawing.Color]::FromArgb(255, 0x1C, 0x20, 0x29)
$amber = [System.Drawing.Color]::FromArgb(255, 0xF5, 0xA5, 0x24)
$dark  = [System.Drawing.Color]::FromArgb(255, 0x12, 0x14, 0x18)

function Rounded([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath; $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); return $p
}

function New-SetupIcon([int]$s) {
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.Clear([System.Drawing.Color]::Transparent)
    $g.FillPath((New-Object System.Drawing.SolidBrush $tile), (Rounded 0 0 ($s - 1) ($s - 1) ($s * 0.24)))

    # fan, shifted up and left to leave room for the badge
    $cx = $s * 0.42; $cy = $s * 0.42; $fs = $s * 0.78
    $brush = New-Object System.Drawing.SolidBrush $amber
    for ($k = 0; $k -lt 3; $k++) {
        $g.ResetTransform(); $g.TranslateTransform([single]$cx, [single]$cy); $g.RotateTransform([single](120 * $k))
        $b = New-Object System.Drawing.Drawing2D.GraphicsPath
        $b.AddBezier([single]0, [single]0, [single](-$fs * 0.26), [single](-$fs * 0.12), [single](-$fs * 0.18), [single](-$fs * 0.40), [single]($fs * 0.02), [single](-$fs * 0.38))
        $b.AddBezier([single]($fs * 0.02), [single](-$fs * 0.38), [single]($fs * 0.14), [single](-$fs * 0.30), [single]($fs * 0.10), [single](-$fs * 0.12), [single]0, [single]0)
        $g.FillPath($brush, $b)
    }
    $g.ResetTransform()
    $hub = $fs * 0.13
    $g.FillEllipse((New-Object System.Drawing.SolidBrush $tile), [single]($cx - $hub), [single]($cy - $hub), [single]($hub * 2), [single]($hub * 2))

    # badge: amber circle with a dark downward arrow into a tray
    $bd = $s * 0.50; $bx = $s - $bd - $s * 0.02; $by = $s - $bd - $s * 0.02
    $g.FillEllipse((New-Object System.Drawing.SolidBrush $tile), [single]($bx - $s * 0.04), [single]($by - $s * 0.04), [single]($bd + $s * 0.08), [single]($bd + $s * 0.08))
    $g.FillEllipse($brush, [single]$bx, [single]$by, [single]$bd, [single]$bd)
    $pen = New-Object System.Drawing.Pen $dark, ([single][Math]::Max(1.5, $s * 0.055))
    $pen.StartCap = 'Round'; $pen.EndCap = 'Round'; $pen.LineJoin = 'Round'
    $mx = $bx + $bd / 2; $top = $by + $bd * 0.24; $tip = $by + $bd * 0.60
    $g.DrawLine($pen, [single]$mx, [single]$top, [single]$mx, [single]$tip)
    $g.DrawLines($pen, [System.Drawing.PointF[]]@(
        (New-Object System.Drawing.PointF ([single]($mx - $bd * 0.17)), ([single]($tip - $bd * 0.16))),
        (New-Object System.Drawing.PointF ([single]$mx), ([single]$tip)),
        (New-Object System.Drawing.PointF ([single]($mx + $bd * 0.17)), ([single]($tip - $bd * 0.16)))))
    $g.DrawLine($pen, [single]($mx - $bd * 0.22), [single]($by + $bd * 0.76), [single]($mx + $bd * 0.22), [single]($by + $bd * 0.76))
    $g.Dispose()
    return $bmp
}

$sizes = 256, 64, 48, 32, 24, 16
$pngs = foreach ($sz in $sizes) {
    $b = New-SetupIcon $sz
    $ms = New-Object System.IO.MemoryStream
    $b.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $b.Dispose()
    , $ms.ToArray()
}
$fs = [System.IO.File]::Create((Join-Path $OutDir 'setup.ico'))
$w = New-Object System.IO.BinaryWriter $fs
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]; $len = $pngs[$i].Length
    $w.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz }))); $w.Write([byte]($(if ($sz -ge 256) { 0 } else { $sz })))
    $w.Write([byte]0); $w.Write([byte]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$len); $w.Write([uint32]$offset); $offset += $len
}
foreach ($p in $pngs) { $w.Write($p) }
$w.Close()
"setup.ico"
