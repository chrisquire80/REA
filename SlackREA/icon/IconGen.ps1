<#
  Genera l'icona originale di SlackREA: fumetto chat vettoriale con linee messaggio su sfondo blu NOREA e badge corallo.
  Disegno vettoriale con System.Drawing, senza immagini di terzi.
#>
param([string]$Out, [string]$Preview)

Add-Type -AssemblyName System.Drawing
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

function C([string]$hex) { [System.Drawing.ColorTranslator]::FromHtml($hex) }
function Brush($color) { New-Object System.Drawing.SolidBrush $color }

function Draw([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)
    $u = $size / 32.0

    $bg = New-Object System.Drawing.Drawing2D.GraphicsPath
    $bg.AddArc((1*$u), (1*$u), (14*$u), (14*$u), 180, 90)
    $bg.AddArc((17*$u), (1*$u), (14*$u), (14*$u), 270, 90)
    $bg.AddArc((17*$u), (17*$u), (14*$u), (14*$u), 0, 90)
    $bg.AddArc((1*$u), (17*$u), (14*$u), (14*$u), 90, 90)
    $bg.CloseFigure()
    $grad = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, 0)), ([System.Drawing.PointF]::new($size, $size)), (C '#2B88D8'), (C '#11122A')
    $g.FillPath($grad, $bg)

    $white = Brush (C '#F8FAFC')
    $blueLine = Brush (C '#435BD2')
    $coral = Brush (C '#DC0711')

    # Fumetto chat principale
    $bubble = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 4.0 * $u
    $bubble.AddArc((6.0*$u), (7.5*$u), $r, $r, 180, 90)
    $bubble.AddArc((26.0*$u - $r), (7.5*$u), $r, $r, 270, 90)
    $bubble.AddArc((26.0*$u - $r), (21.5*$u - $r), $r, $r, 0, 90)
    $bubble.AddArc((6.0*$u), (21.5*$u - $r), $r, $r, 90, 90)
    $bubble.CloseFigure()
    $g.FillPath($white, $bubble)

    $tail = [System.Drawing.PointF[]]@(
        [System.Drawing.PointF]::new(10.0*$u, 20.5*$u),
        [System.Drawing.PointF]::new(8.2*$u, 25.5*$u),
        [System.Drawing.PointF]::new(14.8*$u, 20.5*$u)
    )
    $g.FillPolygon($white, $tail)

    # Righe messaggio stilizzate
    $g.FillRectangle($blueLine, (9.5*$u), (11.5*$u), (13.0*$u), (2.2*$u))
    $g.FillRectangle($blueLine, (9.5*$u), (15.5*$u), (8.5*$u), (2.2*$u))

    # Indicatore notifica rosso ETJCA/NOREA
    $g.FillEllipse($coral, (20.8*$u), (5.5*$u), (6.0*$u), (6.0*$u))

    $g.Dispose()
    $grad.Dispose()
    $bg.Dispose()
    $bubble.Dispose()
    $white.Dispose()
    $blueLine.Dispose()
    $coral.Dispose()
    return $bmp
}

if (-not $Out) { $Out = Join-Path $root 'app.ico' }
$outPath = [IO.Path]::GetFullPath($Out)

if ($Preview) {
    $previewPath = [IO.Path]::GetFullPath($Preview)
    $previewBitmap = Draw 256
    $previewBitmap.Save($previewPath, [System.Drawing.Imaging.ImageFormat]::Png)
    $previewBitmap.Dispose()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$pngs = foreach ($size in $sizes) {
    $bitmap = Draw $size
    $stream = New-Object IO.MemoryStream
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
    ,$stream.ToArray()
}

$file = [IO.File]::Create($outPath)
$writer = New-Object IO.BinaryWriter $file
$writer.Write([uint16]0)
$writer.Write([uint16]1)
$writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $size = $sizes[$i]
    $data = $pngs[$i]
    $writer.Write([byte]($size % 256))
    $writer.Write([byte]($size % 256))
    $writer.Write([byte]0)
    $writer.Write([byte]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]32)
    $writer.Write([uint32]$data.Length)
    $writer.Write([uint32]$offset)
    $offset += $data.Length
}
foreach ($data in $pngs) { $writer.Write($data) }
$writer.Flush()
$file.Close()
Write-Output "Generated icon: $outPath"
