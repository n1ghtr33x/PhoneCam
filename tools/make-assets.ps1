# Рисует иконки приложений и картинку «нет сигнала» для виртуальной камеры.
# Результат хранится в репозитории; запускать нужно только при изменении дизайна.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object Drawing.Drawing2D.GraphicsPath
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    $p
}

function New-Icon([int]$size, [bool]$rounded) {
    $format = if ($rounded) { [Drawing.Imaging.PixelFormat]::Format32bppArgb } else { [Drawing.Imaging.PixelFormat]::Format24bppRgb }
    $b = New-Object Drawing.Bitmap $size, $size, $format
    $g = [Drawing.Graphics]::FromImage($b)
    $g.SmoothingMode = 'AntiAlias'
    $s = $size / 1024.0
    $g.ScaleTransform($s, $s)
    $back = New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(24, 58, 110))
    if ($rounded) { $g.FillPath($back, (New-RoundedPath 0 0 1024 1024 200)) } else { $g.FillRectangle($back, 0, 0, 1024, 1024) }
    $white = [Drawing.Brushes]::White
    $g.FillPath($white, (New-RoundedPath 322 152 380 720 72))
    $g.FillEllipse($back, 382, 382, 260, 260)
    $g.FillEllipse((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(96, 178, 255))), 432, 432, 160, 160)
    $g.FillEllipse($back, 487, 222, 50, 50)
    $g.Dispose()
    $b
}

$icon = New-Icon 1024 $false
$icon.Save("$root\ios\PhoneCam\Assets.xcassets\AppIcon.appiconset\icon.png", [Drawing.Imaging.ImageFormat]::Png)

# ICO с PNG внутри.
$sizes = 16, 24, 32, 48, 64, 256
$images = foreach ($n in $sizes) { $m = New-Object IO.MemoryStream; (New-Icon $n $true).Save($m, [Drawing.Imaging.ImageFormat]::Png); , $m.ToArray() }
$out = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $out
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $n = $sizes[$i] % 256
    $w.Write([byte]$n); $w.Write([byte]$n); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($i in $images) { $w.Write([byte[]]$i) }
[IO.File]::WriteAllBytes("$root\windows\Studio\phonecam.ico", $out.ToArray())

# Заглушка: яркость 1280x720 в RLE (пары «длина u16 LE, значение u8»).
$b = New-Object Drawing.Bitmap 1280, 720
$g = [Drawing.Graphics]::FromImage($b)
$g.Clear([Drawing.Color]::FromArgb(28, 28, 28))
$g.TextRenderingHint = 'AntiAliasGridFit'
$g.SmoothingMode = 'AntiAlias'
$pen = New-Object Drawing.Pen ([Drawing.Color]::FromArgb(170, 170, 170)), 8
$g.DrawPath($pen, (New-RoundedPath 590 170 100 190 18))
$g.DrawEllipse($pen, 615, 240, 50, 50)
$pen.StartCap = 'Round'; $pen.EndCap = 'Round'
$g.DrawLine($pen, 545, 375, 735, 155)
$center = New-Object Drawing.StringFormat
$center.Alignment = 'Center'
$title = [string]::Concat('PhoneCam: ', (-join [char[]](0x43D, 0x435, 0x442, 0x20, 0x441, 0x438, 0x433, 0x43D, 0x430, 0x43B, 0x430)))
$g.DrawString($title, (New-Object Drawing.Font 'Segoe UI', 46, ([Drawing.FontStyle]::Regular), ([Drawing.GraphicsUnit]::Pixel)), [Drawing.Brushes]::White, 640, 420, $center)
$g.Dispose()
$b.Save("$root\windows\VirtualCam\Common\placeholder.png", [Drawing.Imaging.ImageFormat]::Png)
$data = $b.LockBits((New-Object Drawing.Rectangle 0, 0, 1280, 720), 'ReadOnly', 'Format32bppArgb')
$raw = New-Object byte[] (1280 * 720 * 4)
[Runtime.InteropServices.Marshal]::Copy($data.Scan0, $raw, 0, $raw.Length)
$b.UnlockBits($data)
$rle = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $rle
$run = 0; $last = -1
for ($i = 1; $i -lt $raw.Length; $i += 4) {
    $y = [int](16 + $raw[$i] * 219 / 255)
    if ($y -eq $last -and $run -lt 65535) { $run++; continue }
    if ($run) { $w.Write([uint16]$run); $w.Write([byte]$last) }
    $last = $y; $run = 1
}
$w.Write([uint16]$run); $w.Write([byte]$last)
[IO.File]::WriteAllBytes("$root\windows\VirtualCam\Common\placeholder.bin", $rle.ToArray())
"placeholder.bin: $($rle.Length) bytes"