# Значок приложения: шестерёнка с «APS». Пишет src/AutoProdScripts/Assets/app.ico.
# Запуск: powershell -STA -File render.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$out = $PSScriptRoot
$inv = [Globalization.CultureInfo]::InvariantCulture

function C([string]$hex) { [Windows.Media.ColorConverter]::ConvertFromString($hex) }
function Solid($hex) { New-Object Windows.Media.SolidColorBrush (C $hex) }
function Pt($x, $y) { New-Object Windows.Point $x, $y }
function Grad($x1, $y1, $x2, $y2, [string[]]$stops) {
  $b = New-Object Windows.Media.LinearGradientBrush
  $b.MappingMode = 'Absolute'; $b.StartPoint = Pt $x1 $y1; $b.EndPoint = Pt $x2 $y2
  for ($i = 0; $i -lt $stops.Count; $i++) {
    $b.GradientStops.Add((New-Object Windows.Media.GradientStop (C $stops[$i]), ($i / ($stops.Count - 1))))
  }
  $b
}
function Geo([string]$data) { [Windows.Media.Geometry]::Parse($data) }
function Circle($r, $cx = 256, $cy = 256) { New-Object Windows.Media.EllipseGeometry (Pt $cx $cy), $r, $r }
function RoundPen($brush, $width) {
  $p = New-Object Windows.Media.Pen $brush, $width
  $p.StartLineCap = 'Round'; $p.EndLineCap = 'Round'; $p.LineJoin = 'Round'
  $p
}

# Шестерня: зубья-трапеции между внутренним и внешним радиусом.
function Gear($teeth, $outer, $root, $cx = 256, $cy = 256) {
  $step = 2 * [Math]::PI / $teeth
  $points = New-Object Collections.Generic.List[string]
  for ($i = 0; $i -lt $teeth; $i++) {
    $a = $i * $step - [Math]::PI / 2
    foreach ($p in @(@(-0.34, $root), @(-0.20, $outer), @(0.20, $outer), @(0.34, $root), @(0.5, $root))) {
      $t = $a + $p[0] * $step
      $x = $cx + $p[1] * [Math]::Cos($t); $y = $cy + $p[1] * [Math]::Sin($t)
      $points.Add($x.ToString('0.##', $inv) + ',' + $y.ToString('0.##', $inv))
    }
  }
  Geo ('M ' + ($points -join ' L ') + ' Z')
}

# Надпись по центру (cx, cy), при необходимости сжимается до maxWidth.
function Label($dc, $text, $font, $weight, $size, $cx, $cy, $brush, $maxWidth, $pen = $null, $style = 'Normal') {
  $face = New-Object Windows.Media.Typeface (New-Object Windows.Media.FontFamily $font),
    ([Windows.FontStyles]::$style), ([Windows.FontWeights]::$weight), ([Windows.FontStretches]::Normal)
  $ft = New-Object Windows.Media.FormattedText $text, $inv, ([Windows.FlowDirection]::LeftToRight), $face, $size, ([Windows.Media.Brushes]::White), 1.0
  $g = $ft.BuildGeometry((Pt 0 0))
  $b = $g.Bounds
  $k = [Math]::Min(1.0, $maxWidth / $b.Width)
  $m = New-Object Windows.Media.Matrix
  $m.Translate( - ($b.X + $b.Width / 2), - ($b.Y + $b.Height / 2)); $m.Scale($k, $k); $m.Translate($cx, $cy)
  $group = New-Object Windows.Media.GeometryGroup
  $group.FillRule = 'Nonzero'; $group.Children.Add($g); $group.Transform = New-Object Windows.Media.MatrixTransform $m
  if ($pen) { $dc.DrawGeometry($null, $pen, $group) }
  $dc.DrawGeometry($brush, $null, $group)
}

$night = Grad 0 0 512 512 '#2E1752', '#12061F'
$neon = Grad 40 256 472 256 '#35E0E0', '#7B6CF6', '#FF2E93'

function Render($draw, $size) {
  $visual = New-Object Windows.Media.DrawingVisual
  $dc = $visual.RenderOpen()
  $dc.PushTransform((New-Object Windows.Media.ScaleTransform ($size / 512), ($size / 512)))
  & $draw $dc
  $dc.Pop(); $dc.Close()
  $bmp = New-Object Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
  $bmp.Render($visual)
  $bmp
}
# Обод тонкий, буквы вытянуты по высоте: главное — читаться на панели задач.
function IconGear($dc, $teeth, $root, $inner, $outlineWidth, $width, $stretch) {
  $outline = Gear $teeth 249 $root
  $dc.DrawGeometry($null, (RoundPen (Solid '#000000') $outlineWidth), $outline)
  $dc.DrawGeometry($neon, $null, $outline)
  $dc.DrawGeometry($night, $null, (Circle $inner))
  $dc.PushTransform((New-Object Windows.Media.ScaleTransform 1, $stretch, 256, 256))
  Label $dc 'APS' 'Impact' 'Normal' 300 256 256 (Solid '#FFFFFF') $width
  $dc.Pop()
}
$full = { param($dc) IconGear $dc 12 218 196 12 330 1.2 }
# На 16–24 px: меньше зубьев и ещё крупнее буквы.
$small = { param($dc) IconGear $dc 8 218 204 16 372 1.3 }

$images = foreach ($size in 16, 20, 24, 32, 40, 48, 64, 128, 256) {
  $draw = if ($size -le 24) { $small } else { $full }
  $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
  $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create((Render $draw $size)))
  $memory = New-Object IO.MemoryStream
  $encoder.Save($memory)
  [pscustomobject]@{ Size = $size; Bytes = $memory.ToArray() }
}

# Формат ICO: заголовок, каталог по 16 байт на размер, затем PNG.
$stream = [IO.File]::Create((Join-Path $out '..\..\src\AutoProdScripts\Assets\app.ico'))
$writer = New-Object IO.BinaryWriter $stream
try {
  $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$images.Count)
  $offset = 6 + 16 * $images.Count
  foreach ($image in $images) {
    $side = [byte]($image.Size % 256)   # 256 записывается как 0
    $writer.Write($side); $writer.Write($side); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$image.Bytes.Length); $writer.Write([uint32]$offset)
    $offset += $image.Bytes.Length
  }
  foreach ($image in $images) { $writer.Write($image.Bytes) }
}
finally { $writer.Close() }
'app.ico written'
