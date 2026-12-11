# Draws the setup wizard artwork (side panel and corner logo) in FanPilot's style, at 100/150/200% sizes.
param([string]$OutDir = $PSScriptRoot)
Add-Type -AssemblyName System.Drawing

$bg     = [System.Drawing.Color]::FromArgb(255, 0x15, 0x18, 0x20)
$tile   = [System.Drawing.Color]::FromArgb(255, 0x1C, 0x20, 0x29)
$amber  = [System.Drawing.Color]::FromArgb(255, 0xF5, 0xA5, 0x24)
$text   = [System.Drawing.Color]::FromArgb(255, 0xE9, 0xEB, 0xEF)
$muted  = [System.Drawing.Color]::FromArgb(255, 0x8C, 0x94, 0xA3)

function Draw-Fan($g, [single]$cx, [single]$cy, [single]$s, $bladeColor, $hubColor) {
    $brush = New-Object System.Drawing.SolidBrush $bladeColor
    for ($k = 0; $k -lt 3; $k++) {
        $g.ResetTransform()
        $g.TranslateTransform($cx, $cy)
        $g.RotateTransform([single](120 * $k))
        $b = New-Object System.Drawing.Drawing2D.GraphicsPath
        $b.AddBezier([single]0, [single]0, [single](-$s * 0.26), [single](-$s * 0.12), [single](-$s * 0.18), [single](-$s * 0.40), [single]($s * 0.02), [single](-$s * 0.38))
        $b.AddBezier([single]($s * 0.02), [single](-$s * 0.38), [single]($s * 0.14), [single](-$s * 0.30), [single]($s * 0.10), [single](-$s * 0.12), [single]0, [single]0)
        $g.FillPath($brush, $b)
    }
    $g.ResetTransform()
    $hub = $s * 0.13; $dot = $s * 0.06
    $g.FillEllipse((New-Object System.Drawing.SolidBrush $hubColor), $cx - $hub, $cy - $hub, $hub * 2, $hub * 2)
    $g.FillEllipse($brush, $cx - $dot, $cy - $dot, $dot * 2, $dot * 2)
}

function Rounded([single]$x, [single]$y, [single]$w, [single]$h, [single]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath; $d = $r * 2
    $p.AddArc($x, $y, $d, $d, 180, 90); $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90); $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure(); return $p
}

# Side panel shown on the Welcome and Finish pages (164 x 314 at 100%)
foreach ($scale in 1.0, 1.5, 2.0) {
    $w = [int](164 * $scale); $h = [int](314 * $scale)
    $bmp = New-Object System.Drawing.Bitmap $w, $h
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.TextRenderingHint = 'AntiAliasGridFit'
    $g.Clear($bg)
    # soft amber glow behind the logo
    $glow = New-Object System.Drawing.Drawing2D.GraphicsPath
    $glow.AddEllipse([single]($w * 0.5 - 70 * $scale), [single](96 * $scale - 70 * $scale), [single](140 * $scale), [single](140 * $scale))
    $pgb = New-Object System.Drawing.Drawing2D.PathGradientBrush $glow
    $pgb.CenterColor = [System.Drawing.Color]::FromArgb(46, 0xF5, 0xA5, 0x24)
    $pgb.SurroundColors = @([System.Drawing.Color]::FromArgb(0, 0xF5, 0xA5, 0x24))
    $g.FillPath($pgb, $glow)
    # logo tile
    $ts = 72 * $scale
    $g.FillPath((New-Object System.Drawing.SolidBrush $tile), (Rounded ($w / 2 - $ts / 2) (96 * $scale - $ts / 2) $ts $ts (18 * $scale)))
    Draw-Fan $g ([single]($w / 2)) ([single](96 * $scale)) ([single]($ts * 0.92)) $amber $tile
    # name and tagline
    $fmt = New-Object System.Drawing.StringFormat; $fmt.Alignment = 'Center'
    $g.DrawString('FanPilot', (New-Object System.Drawing.Font 'Segoe UI Semibold', ([single](17 * $scale)), ([System.Drawing.GraphicsUnit]::Pixel)),
        (New-Object System.Drawing.SolidBrush $text), (New-Object System.Drawing.RectangleF 0, ([single](150 * $scale)), $w, ([single](30 * $scale))), $fmt)
    $g.DrawString("Fan control for`nASUS laptops", (New-Object System.Drawing.Font 'Segoe UI', ([single](11 * $scale)), ([System.Drawing.GraphicsUnit]::Pixel)),
        (New-Object System.Drawing.SolidBrush $muted), (New-Object System.Drawing.RectangleF 0, ([single](178 * $scale)), $w, ([single](40 * $scale))), $fmt)
    # a faint curve along the bottom, like the app's fan curve
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::FromArgb(90, 0xF5, 0xA5, 0x24)), ([single](2 * $scale))
    $pts = @(@(0, 0.93), @(0.28, 0.91), @(0.5, 0.86), @(0.7, 0.79), @(0.86, 0.72), @(1.0, 0.70)) | ForEach-Object { New-Object System.Drawing.PointF ([single]($_[0] * $w)), ([single]($_[1] * $h)) }
    $g.DrawCurve($pen, [System.Drawing.PointF[]]$pts)
    $g.Dispose()
    $name = "wizard$([int](164 * $scale)).png"
    $bmp.Save((Join-Path $OutDir $name), [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    $name
}

# Corner logo on the inner pages (55 x 55 at 100%)
foreach ($scale in 1.0, 1.5, 2.0) {
    $s = [int](55 * $scale)
    $bmp = New-Object System.Drawing.Bitmap $s, $s
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'; $g.Clear([System.Drawing.Color]::Transparent)
    $g.FillPath((New-Object System.Drawing.SolidBrush $tile), (Rounded 0 0 ($s - 1) ($s - 1) ($s * 0.24)))
    Draw-Fan $g ([single]($s / 2)) ([single]($s / 2)) ([single]($s * 0.92)) $amber $tile
    $g.Dispose()
    $name = "small$s.png"
    $bmp.Save((Join-Path $OutDir $name), [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
    $name
}
