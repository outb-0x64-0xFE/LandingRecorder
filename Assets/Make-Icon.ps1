# Regenerates app.ico (and app-256.png for docs) by rendering vector geometry with WPF.
# Run from Windows PowerShell (STA by default):  powershell -File Assets\Make-Icon.ps1
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase

$outDir = $PSScriptRoot
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256

function Brush($hex) { $b = [Windows.Media.SolidColorBrush][Windows.Media.ColorConverter]::ConvertFromString($hex); $b.Freeze(); $b }
function Geo($path) { [Windows.Media.Geometry]::Parse($path) }

function Render-Icon([int]$size) {
    $small = $size -le 24
    $dv = New-Object Windows.Media.DrawingVisual
    $dc = $dv.RenderOpen()
    # Everything is designed on a 256x256 canvas.
    $dc.PushTransform((New-Object Windows.Media.ScaleTransform ($size / 256.0), ($size / 256.0)))

    # Background: rounded square, dark navy matching the app's theme.
    $bg = New-Object Windows.Media.LinearGradientBrush ([Windows.Media.Color]::FromRgb(0x16, 0x3a, 0x66)), ([Windows.Media.Color]::FromRgb(0x07, 0x11, 0x1f)), 90
    $radius = if ($small) { 36 } else { 48 }
    $dc.DrawRoundedRectangle($bg, $null, (New-Object Windows.Rect 4, 4, 248, 248), $radius, $radius)

    # Runway in perspective, with centerline dashes.
    $dc.DrawGeometry((Brush '#3b4a5e'), $null, (Geo 'M 20,236 L 236,236 L 210,196 L 46,196 Z'))
    if (-not $small) {
        $dash = Brush '#e8eef6'
        foreach ($x in 52, 104, 156) { $dc.DrawGeometry($dash, $null, (Geo "M $x,218 L $($x + 32),218 L $($x + 32),224 L $x,224 Z")) }
    }

    # Recorded flight path: the glide slope flaring into the touchdown.
    $pathWidth = if ($small) { 22 } else { 12 }
    $pen = New-Object Windows.Media.Pen (Brush '#38d9ff'), $pathWidth
    $pen.StartLineCap = 'Round'; $pen.EndLineCap = 'Round'
    $dc.DrawGeometry($null, $pen, (Geo 'M 26,36 C 34,90 50,122 84,132'))

    # Side-view airliner in a slight nose-down attitude at the end of the glide path.
    $dc.PushTransform((New-Object Windows.Media.TranslateTransform 152, 150))
    $dc.PushTransform((New-Object Windows.Media.RotateTransform 15))
    $plane = Brush '#ffffff'
    $dc.DrawGeometry($plane, $null, (Geo 'M -62,-8 L 44,-8 C 58,-8 66,-3 68,0 C 66,4 58,8 44,8 L -62,8 C -66,8 -66,-8 -62,-8 Z'))   # fuselage
    $dc.DrawGeometry($plane, $null, (Geo 'M -46,-6 L -62,-6 L -74,-44 L -62,-44 Z'))                                                # fin
    $dc.DrawGeometry($plane, $null, (Geo 'M 12,0 L -8,0 L -34,30 L -20,30 Z'))                                                      # wing
    if (-not $small) {
        $dc.DrawGeometry($plane, $null, (Geo 'M -50,2 L -60,2 L -76,14 L -68,14 Z'))                                                # stabilizer
        $dc.DrawGeometry((Brush '#163a66'), $null, (Geo 'M 46,-5 L 58,-5 C 62,-4 63,-2 64,-1 L 46,-1 Z'))                          # cockpit window
    }
    $dc.Pop(); $dc.Pop()

    # Recording dot.
    $dotRadius = if ($small) { 34 } else { 24 }
    if (-not $small) { $dc.DrawEllipse((Brush '#55ff3b3b'), $null, (New-Object Windows.Point 206, 52), 34, 34) }
    $dc.DrawEllipse((Brush '#ff3b3b'), $null, (New-Object Windows.Point 206, 52), $dotRadius, $dotRadius)

    $dc.Pop()
    $dc.Close()

    $rtb = New-Object Windows.Media.Imaging.RenderTargetBitmap $size, $size, 96, 96, ([Windows.Media.PixelFormats]::Pbgra32)
    $rtb.Render($dv)
    $enc = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($rtb))
    $ms = New-Object IO.MemoryStream
    $enc.Save($ms)
    , $ms.ToArray()
}

# ICO container with PNG-compressed frames (supported by Windows Vista and later).
$images = foreach ($s in $sizes) { , (Render-Icon $s) }
$ico = New-Object IO.MemoryStream
$w = New-Object IO.BinaryWriter $ico
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dim = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
    $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$images[$i].Length); $w.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($img in $images) { $w.Write($img) }
$w.Flush()
[IO.File]::WriteAllBytes((Join-Path $outDir 'app.ico'), $ico.ToArray())
[IO.File]::WriteAllBytes((Join-Path $outDir 'app-256.png'), $images[-1])
Write-Output "Wrote app.ico ($($sizes -join ', ') px) and app-256.png"
