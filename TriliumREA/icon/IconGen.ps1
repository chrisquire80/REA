<#
  Genera l'icona originale di TriliumREA: albero gerarchico / nodi connessi di knowledge base.
  Disegno vettoriale con System.Drawing, senza immagini di terzi.
  Uso: .\IconGen.ps1 [-Out file.ico] [-Preview file.png]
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

    $background = New-Object System.Drawing.Drawing2D.GraphicsPath
    $background.AddArc((1*$u), (1*$u), (14*$u), (14*$u), 180, 90)
    $background.AddArc((17*$u), (1*$u), (14*$u), (14*$u), 270, 90)
    $background.AddArc((17*$u), (17*$u), (14*$u), (14*$u), 0, 90)
    $background.AddArc((1*$u), (17*$u), (14*$u), (14*$u), 90, 90)
    $background.CloseFigure()
    $gradient = New-Object System.Drawing.Drawing2D.LinearGradientBrush ([System.Drawing.PointF]::new(0, 0)), ([System.Drawing.PointF]::new($size, $size)), (C '#2B88D8'), (C '#14448A')
    $g.FillPath($gradient, $background)

    # Rami gerarchici tra i nodi
    $linkPen = New-Object System.Drawing.Pen (C '#DCEBFA'), (2.0 * $u)
    $linkPen.StartCap = 'Round'
    $linkPen.EndCap = 'Round'
    $g.DrawLine($linkPen, (16.0*$u), (9.5*$u), (9.5*$u), (17.5*$u))
    $g.DrawLine($linkPen, (16.0*$u), (9.5*$u), (22.5*$u), (17.5*$u))
    $g.DrawLine($linkPen, (22.5*$u), (17.5*$u), (22.5*$u), (24.0*$u))
    $g.DrawLine($linkPen, (9.5*$u), (17.5*$u), (9.5*$u), (24.0*$u))

    # Nodi foglia bianchi
    $whiteBrush = Brush (C '#F8FAFC')
    $g.FillEllipse($whiteBrush, (6.5*$u), (14.5*$u), (6.0*$u), (6.0*$u))
    $g.FillEllipse($whiteBrush, (19.5*$u), (14.5*$u), (6.0*$u), (6.0*$u))
    $g.FillEllipse($whiteBrush, (7.0*$u), (21.5*$u), (5.0*$u), (5.0*$u))
    $g.FillEllipse($whiteBrush, (20.0*$u), (21.5*$u), (5.0*$u), (5.0*$u))

    # Nodo radice corallo NOREA
    $coralBrush = Brush (C '#F27867')
    $g.FillEllipse($coralBrush, (12.2*$u), (5.7*$u), (7.6*$u), (7.6*$u))

    $g.Dispose()
    $gradient.Dispose()
    $background.Dispose()
    $linkPen.Dispose()
    $whiteBrush.Dispose()
    $coralBrush.Dispose()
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
foreach ($data in $pngs) { $writer.Write([byte[]]$data) }
$writer.Close()
"Icona scritta: $outPath"
