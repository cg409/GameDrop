# Generates the GameDrop brand assets from the supplied logo
# (src\GameDrop.App\Assets\gamedrop-logo.png):
#   - src\GameDrop.App\Assets\gamedrop-logo-tile.png: the GameDrop mark in porcelain
#     white on a deep crimson rounded tile with a dark rim and a soft sheen.
#     The crimson fill keeps the icon unmistakable in File Explorer next to
#     pale DLL icons, on the dark title bar and in the taskbar.
#   - src\GameDrop.App\Assets\GameDrop.ico: multi-resolution application icon
#     drawn from the same tile (PNG-compressed 32bpp frames).
# The original transparent gamedrop-logo.png is never modified.
[CmdletBinding()]
param(
    [string]$OutputPath = '',
    [string]$SourcePath = '',
    [string]$TilePath = '',
    [switch]$SkipIcon,
    [switch]$SkipTile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($SourcePath)) {
    $SourcePath = Join-Path $PSScriptRoot '..\src\GameDrop.App\Assets\gamedrop-logo.png'
}
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $PSScriptRoot '..\src\GameDrop.App\Assets\GameDrop.ico'
}
if ([string]::IsNullOrWhiteSpace($TilePath)) {
    $TilePath = Join-Path $PSScriptRoot '..\src\GameDrop.App\Assets\gamedrop-logo-tile.png'
}

Add-Type -AssemblyName System.Drawing
if (-not ('GameDropBrandTile' -as [type])) {
    Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

public static class GameDropBrandTile
{
    // Height of the opaque mark inside the 512 px source image.
    private const float MarkSourceHeight = 478f;

    private static readonly Color MarkColor = Color.FromArgb(255, 249, 244);
    private static readonly Color ShadowColor = Color.FromArgb(66, 4, 10);
    private static readonly Color RimColor = Color.FromArgb(235, 96, 8, 18);
    private static readonly Color TileTop = Color.FromArgb(255, 214, 30, 40);
    private static readonly Color TileBottom = Color.FromArgb(255, 98, 6, 16);

    private static GraphicsPath RoundedSquare(RectangleF rect, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    // Recolours the mark's alpha channel to porcelain white so it reads
    // brightly on the crimson tile at every size.
    private static Bitmap CreatePorcelainMark(Bitmap source)
    {
        var mark = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                Color c = source.GetPixel(x, y);
                if (c.A == 0)
                {
                    continue;
                }

                mark.SetPixel(x, y, Color.FromArgb(c.A, MarkColor.R, MarkColor.G, MarkColor.B));
            }
        }
        return mark;
    }

    // A low-alpha deep-red copy of the mark, offset a hair downwards to give
    // the porcelain mark a little depth against the bright tile.
    private static Bitmap CreateShadowMark(Bitmap source)
    {
        var mark = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        for (int y = 0; y < source.Height; y++)
        {
            for (int x = 0; x < source.Width; x++)
            {
                Color c = source.GetPixel(x, y);
                if (c.A == 0)
                {
                    continue;
                }

                int alpha = (int)Math.Round(c.A * 0.38f);
                mark.SetPixel(x, y, Color.FromArgb(alpha, ShadowColor.R, ShadowColor.G, ShadowColor.B));
            }
        }
        return mark;
    }

    private static void DrawMark(Graphics g, Bitmap mark, float size, float coverage, float offsetY)
    {
        float drawHeight = size * coverage;
        float scale = drawHeight / MarkSourceHeight;
        float destSize = 512f * scale;
        var dest = new RectangleF(
            size / 2f - destSize / 2f,
            size / 2f - destSize / 2f + offsetY,
            destSize, destSize);
        g.DrawImage(mark, dest);
    }

    private static Bitmap RenderTileAt(Bitmap source, Bitmap porcelain, Bitmap shadow, int size)
    {
        var tile = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(tile))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.Clear(Color.Transparent);

            float pad = size * 0.02f;
            var rect = new RectangleF(pad, pad, size - pad * 2, size - pad * 2);
            float radius = size * 0.23f;
            using (var shape = RoundedSquare(rect, radius))
            {
                var oldClip = g.Clip;
                g.SetClip(shape, CombineMode.Intersect);

                // Deep crimson tile.
                using (var background = new LinearGradientBrush(rect, TileTop, TileBottom, 45f))
                {
                    g.FillPath(background, shape);
                }

                // Warm light behind the mark.
                var glowRect = new RectangleF(size * 0.14f, size * 0.10f, size * 0.72f, size * 0.72f);
                using (var glowPath = new GraphicsPath())
                {
                    glowPath.AddEllipse(glowRect);
                    using (var glow = new PathGradientBrush(glowPath))
                    {
                        glow.CenterColor = Color.FromArgb(70, 255, 96, 70);
                        glow.SurroundColors = new[] { Color.FromArgb(0, 255, 96, 70) };
                        glow.FocusScales = new PointF(0.10f, 0.10f);
                        g.FillRectangle(glow, rect);
                    }
                }

                // Porcelain mark: 86% of the tile, slightly larger in small
                // frames so it stays readable in Explorer and the taskbar.
                float coverage = size <= 24 ? 0.88f : 0.86f;
                DrawMark(g, shadow, size, coverage, size * 0.010f);
                DrawMark(g, porcelain, size, coverage, 0f);

                // Top sheen.
                var sheenRect = new RectangleF(rect.X, rect.Y, rect.Width, rect.Height * 0.44f);
                using (var sheen = new LinearGradientBrush(
                    sheenRect,
                    Color.FromArgb(32, 255, 255, 255),
                    Color.FromArgb(0, 255, 255, 255), 90f))
                {
                    g.FillRectangle(sheen, sheenRect);
                }

                g.Clip = oldClip;

                float borderWidth = Math.Max(1f, size * 0.016f);
                using (var border = new Pen(RimColor, borderWidth))
                {
                    g.DrawPath(border, shape);
                }

                float inset = Math.Max(1f, size * 0.018f);
                var innerRect = new RectangleF(rect.X + inset, rect.Y + inset, rect.Width - inset * 2, rect.Height - inset * 2);
                using (var innerShape = RoundedSquare(innerRect, Math.Max(1f, radius - inset)))
                using (var highlight = new Pen(Color.FromArgb(100, 255, 214, 204), Math.Max(1f, size * 0.011f)))
                {
                    g.DrawPath(highlight, innerShape);
                }
            }
        }
        return tile;
    }

    private static Bitmap RenderTile(Bitmap source, int size)
    {
        // Supersample, then shrink with high-quality bicubic so the rounded
        // rim and the mark stay crisp at 16-64 px.
        int scale = size <= 64 ? 4 : 2;
        using (var porcelain = CreatePorcelainMark(source))
        using (var shadow = CreateShadowMark(source))
        using (var big = RenderTileAt(source, porcelain, shadow, size * scale))
        {
            var tile = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(tile))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);
                g.DrawImage(big, new Rectangle(0, 0, size, size), 0, 0, big.Width, big.Height, GraphicsUnit.Pixel);
            }
            return tile;
        }
    }

    public static byte[] RenderPng(string sourcePath, int size)
    {
        using (var source = new Bitmap(sourcePath))
        using (var tile = RenderTile(source, size))
        using (var stream = new MemoryStream())
        {
            tile.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }
    }
}
'@
}

$sourceFull = (Resolve-Path -LiteralPath $SourcePath).Path

if (-not $SkipTile) {
    $tileBytes = [GameDropBrandTile]::RenderPng($sourceFull, 256)
    $tileDir = Split-Path -Parent $TilePath
    if (-not (Test-Path -LiteralPath $tileDir)) {
        New-Item -ItemType Directory -Path $tileDir | Out-Null
    }
    [System.IO.File]::WriteAllBytes($TilePath, $tileBytes)
    Write-Host "Wrote $TilePath (256x256 tile) from $SourcePath"
}

if (-not $SkipIcon) {
    $sizes = @(16, 20, 24, 32, 40, 48, 64, 128, 256)
    $frames = @()
    foreach ($size in $sizes) {
        $frames += ,@($size, [GameDropBrandTile]::RenderPng($sourceFull, $size))
    }

    $outDir = Split-Path -Parent $OutputPath
    if (-not (Test-Path -LiteralPath $outDir)) {
        New-Item -ItemType Directory -Path $outDir | Out-Null
    }

    $fs = [System.IO.File]::Create($OutputPath)
    $bw = New-Object System.IO.BinaryWriter($fs)
    try {
        $bw.Write([uint16]0)            # reserved
        $bw.Write([uint16]1)            # type: icon
        $bw.Write([uint16]$frames.Count)
        $offset = 6 + (16 * $frames.Count)
        foreach ($frame in $frames) {
            $size = [int]$frame[0]
            $bytes = [byte[]]$frame[1]
            $bw.Write([byte]($(if ($size -ge 256) { 0 } else { $size })))
            $bw.Write([byte]($(if ($size -ge 256) { 0 } else { $size })))
            $bw.Write([byte]0)          # palette count
            $bw.Write([byte]0)          # reserved
            $bw.Write([uint16]1)        # color planes
            $bw.Write([uint16]32)       # bits per pixel
            $bw.Write([uint32]$bytes.Length)
            $bw.Write([uint32]$offset)
            $offset += $bytes.Length
        }
        foreach ($frame in $frames) {
            $bw.Write([byte[]]$frame[1])
        }
        $bw.Flush()
    }
    finally {
        $bw.Dispose()
        $fs.Dispose()
    }
    Write-Host "Wrote $OutputPath ($($frames.Count) sizes: $($sizes -join ', ')) from $SourcePath"
}
