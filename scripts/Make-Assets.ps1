$ErrorActionPreference = 'Stop'
$project = Split-Path $PSScriptRoot
$output = Join-Path $project 'assets/menu'
New-Item -ItemType Directory -Force -Path $output | Out-Null
Add-Type -AssemblyName PresentationCore,WindowsBase

function Save-Png($Bitmap, [IO.Stream] $Stream) {
    $encoder = [Windows.Media.Imaging.PngBitmapEncoder]::new()
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($Bitmap))
    $encoder.Save($Stream)
}

Get-ChildItem -LiteralPath (Join-Path $project 'assets/lucide') -Filter '*.svg' | ForEach-Object {
    [xml] $svg = Get-Content -LiteralPath $_.FullName -Raw
    $visual = [Windows.Media.DrawingVisual]::new()
    $context = $visual.RenderOpen()
    $pen = [Windows.Media.Pen]::new([Windows.Media.Brushes]::White, 1.65)
    $pen.StartLineCap = $pen.EndLineCap = [Windows.Media.PenLineCap]::Round
    $pen.LineJoin = [Windows.Media.PenLineJoin]::Round
    $context.PushTransform([Windows.Media.ScaleTransform]::new(4, 4))
    foreach ($shape in $svg.DocumentElement.ChildNodes) {
        switch ($shape.LocalName) {
            'path' {
                $context.DrawGeometry($null, $pen, [Windows.Media.Geometry]::Parse($shape.d))
            }
            'circle' {
                $context.DrawEllipse($null, $pen, [Windows.Point]::new($shape.cx, $shape.cy), $shape.r, $shape.r)
            }
            'line' {
                $context.DrawLine($pen, [Windows.Point]::new($shape.x1, $shape.y1), [Windows.Point]::new($shape.x2, $shape.y2))
            }
            'rect' {
                $bounds = [Windows.Rect]::new($shape.x, $shape.y, $shape.width, $shape.height)
                $context.DrawRoundedRectangle($null, $pen, $bounds, $shape.rx, $shape.rx)
            }
            '#comment' { }
            default { throw "Unsupported SVG element $($shape.LocalName) in $($_.Name)" }
        }
    }
    $context.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new(96, 96, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    $stream = [IO.File]::Create((Join-Path $output ($_.BaseName + '.png')))
    try { Save-Png $bitmap $stream } finally { $stream.Dispose() }
}

$image = [Windows.Media.Imaging.BitmapFrame]::Create([uri](Join-Path $project 'assets/artwork.jpg'))
$size = [Math]::Min($image.PixelWidth, $image.PixelHeight)
$crop = [Windows.Media.Imaging.CroppedBitmap]::new($image, [Windows.Int32Rect]::new(
    [int](($image.PixelWidth - $size) / 2), 0, $size, $size))
function New-SquareImage([int] $Pixels) {
    $visual = [Windows.Media.DrawingVisual]::new()
    [Windows.Media.RenderOptions]::SetBitmapScalingMode($visual, [Windows.Media.BitmapScalingMode]::Fant)
    $context = $visual.RenderOpen()
    $context.DrawImage($crop, [Windows.Rect]::new(0, 0, $Pixels, $Pixels))
    $context.Close()
    $bitmap = [Windows.Media.Imaging.RenderTargetBitmap]::new($Pixels, $Pixels, 96, 96, [Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($visual)
    return $bitmap
}
$header = [IO.File]::Create((Join-Path $project 'assets/tray-art.png'))
try { Save-Png (New-SquareImage 136) $header } finally { $header.Dispose() }

$sizes = 16, 20, 24, 28, 32, 36, 40, 48, 64, 128, 256
$frames = foreach ($pixels in $sizes) {
    $stream = [IO.MemoryStream]::new()
    try {
        Save-Png (New-SquareImage $pixels) $stream
        [pscustomobject]@{ Size = $pixels; Bytes = $stream.ToArray() }
    } finally { $stream.Dispose() }
}
$writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $project 'assets/app.ico')))
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $writer.Write([byte]($frame.Size % 256))
        $writer.Write([byte]($frame.Size % 256))
        $writer.Write([uint16]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length)
        $writer.Write([uint32]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
} finally { $writer.Dispose() }
