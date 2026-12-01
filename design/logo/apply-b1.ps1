# Вариант «Б1» надписи (тема GTA): контуры букв записываются в тему, шрифт в приложении не нужен.
# Запуск: powershell -STA -File apply-b1.ps1
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, WindowsBase
$inv = [Globalization.CultureInfo]::InvariantCulture
$path = Join-Path $PSScriptRoot '..\..\src\AutoProdScripts\Themes\Gta6Theme.xaml'

$face = New-Object Windows.Media.Typeface (New-Object Windows.Media.FontFamily 'Impact'),
  ([Windows.FontStyles]::Normal), ([Windows.FontWeights]::Normal), ([Windows.FontStretches]::Normal)
$text = New-Object Windows.Media.FormattedText 'AutoProdScripts', $inv, ([Windows.FlowDirection]::LeftToRight), $face, 19, ([Windows.Media.Brushes]::White), 1.0
$glyphs = $text.BuildGeometry((New-Object Windows.Point 0, 0))
$b = $glyphs.Bounds
$m = New-Object Windows.Media.Matrix
$m.Translate( - $b.X, - ($b.Y + $b.Height / 2))
$m.Append((New-Object Windows.Media.Matrix 1, 0, -0.18, 1, 0, 0))
$group = New-Object Windows.Media.GeometryGroup
$group.FillRule = 'Nonzero'; $group.Children.Add($glyphs); $group.Transform = New-Object Windows.Media.MatrixTransform $m
$flat = $group.GetFlattenedPathGeometry(0.02, 'Absolute')
$data = 'F1 ' + ($flat.Figures.ToString($inv))
$data = [regex]::Replace($data, '-?\d+\.\d+', { param($x) [Math]::Round([double]::Parse($x.Value, $inv), 2).ToString($inv) })

function Layer($brush, $width) {
  "        <GeometryDrawing Geometry=`"$data`">`n          <GeometryDrawing.Pen>`n            <Pen Thickness=`"$width`" LineJoin=`"Round`">`n              <Pen.Brush>$brush</Pen.Brush>`n            </Pen>`n          </GeometryDrawing.Pen>`n        </GeometryDrawing>`n"
}
$shift = '<LinearGradientBrush MappingMode="Absolute" StartPoint="0,0" EndPoint="150,0"><GradientStop Color="#35E0E0" Offset="0"/><GradientStop Color="#B06CF6" Offset="0.5"/><GradientStop Color="#FF2E93" Offset="1"/></LinearGradientBrush>'

$block = "  <!-- Надпись «Б1»: наклонный Impact, белый с чёрным кантом и переливающимся свечением (design/logo/apply-b1.ps1). -->`n" +
  "  <Visibility x:Key=`"LogoTextVisibility`">Collapsed</Visibility>`n" +
  "  <DrawingImage x:Key=`"LogoImage`">`n    <DrawingImage.Drawing>`n      <DrawingGroup>`n" +
  "      <DrawingGroup Opacity=`"0.18`">`n" + (Layer $shift 6.8) + "      </DrawingGroup>`n" +
  "      <DrawingGroup Opacity=`"0.7`">`n" + (Layer $shift 4.6) + "      </DrawingGroup>`n" +
  (Layer '<SolidColorBrush Color="#000000"/>' 2.6) +
  "        <GeometryDrawing Brush=`"#FFFFFF`" Geometry=`"$data`"/>`n" +
  "      </DrawingGroup>`n    </DrawingImage.Drawing>`n  </DrawingImage>`n"

$theme = [IO.File]::ReadAllText($path)
$crlf = $theme.Contains("`r`n")
$theme = $theme.Replace("`r`n", "`n")
$theme = [regex]::Replace($theme, '(?s)  <!-- Надпись «Б1».*?</DrawingImage>\n', '')
$theme = $theme.Replace('</ResourceDictionary>', $block + '</ResourceDictionary>')
if ($crlf) { $theme = $theme.Replace("`n", "`r`n") }
[IO.File]::WriteAllText($path, $theme, (New-Object Text.UTF8Encoding $false))
"written, path length $($data.Length)"
