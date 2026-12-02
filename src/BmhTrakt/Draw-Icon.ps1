$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$sizes = 16, 20, 24, 32, 48, 64
$frames = foreach ($size in $sizes) {
    $bitmap = [Drawing.Bitmap]::new($size, $size)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    $stream = [IO.MemoryStream]::new()
    $pen = [Drawing.Pen]::new([Drawing.Color]::White, 2.3)
    $background = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#6D28D9'))
    try {
        $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
        $graphics.ScaleTransform($size / 24.0, $size / 24.0)
        $graphics.FillEllipse($background, 0.5, 0.5, 23, 23)
        $pen.StartCap = $pen.EndCap = [Drawing.Drawing2D.LineCap]::Round
        $pen.LineJoin = [Drawing.Drawing2D.LineJoin]::Round
        $graphics.DrawLines($pen, [Drawing.PointF[]]@(
            [Drawing.PointF]::new(6,9), [Drawing.PointF]::new(17.5,9),
            [Drawing.PointF]::new(14.5,6)))
        $graphics.DrawLines($pen, [Drawing.PointF[]]@(
            [Drawing.PointF]::new(18,15), [Drawing.PointF]::new(6.5,15),
            [Drawing.PointF]::new(9.5,18)))
        $bitmap.Save($stream, [Drawing.Imaging.ImageFormat]::Png)
        [pscustomobject]@{ Size = $size; Bytes = $stream.ToArray() }
    } finally {
        $stream.Dispose(); $background.Dispose(); $pen.Dispose(); $graphics.Dispose(); $bitmap.Dispose()
    }
}
$writer = [IO.BinaryWriter]::new([IO.File]::Create((Join-Path $PSScriptRoot 'Sync.ico')))
try {
    $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($frame in $frames) {
        $writer.Write([byte]$frame.Size); $writer.Write([byte]$frame.Size)
        $writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]32)
        $writer.Write([uint32]$frame.Bytes.Length); $writer.Write([uint32]$offset)
        $offset += $frame.Bytes.Length
    }
    foreach ($frame in $frames) { $writer.Write([byte[]]$frame.Bytes) }
} finally { $writer.Dispose() }