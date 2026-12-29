using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using RivalsUIEditor.Core.Models;
using SkiaSharp;

namespace RivalsUIEditor.Core.Editing;

/// <summary>
/// Pure SkiaSharp image fitting, sprite-sheet slicing, and flipbook sheet composition engine
/// shared by Static Banners, Animated Sprays, and Animated Emojis.
/// </summary>
public static class SpriteSheetCompositor
{
    /// <summary>
    /// Decodes any Skia-supported image file (PNG, JPG, WEBP, BMP, etc.) into tight RGBA8888 bytes.
    /// </summary>
    public static SpriteSheetFrame LoadImageFile(string path)
    {
        using var bmp = SKBitmap.Decode(path)
            ?? throw new InvalidDataException($"Could not decode image '{Path.GetFileName(path)}'.");
        return FromBitmap(bmp);
    }

    public static SpriteSheetFrame FromBitmap(SKBitmap source)
    {
        int w = source.Width;
        int h = source.Height;
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var rgbaBmp = new SKBitmap(info);
        using (var canvas = new SKCanvas(rgbaBmp))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(source, 0, 0);
        }
        var bytes = new byte[w * h * 4];
        Marshal.Copy(rgbaBmp.GetPixels(), bytes, 0, bytes.Length);
        return new SpriteSheetFrame { Width = w, Height = h, RgbaBytes = bytes };
    }

    /// <summary>
    /// Renders a source RGBA image into an exact target pixel size using FillAndCrop, FitContain, or Stretch,
    /// with optional zoom and normalized pan (-1..1).
    /// </summary>
    public static byte[] RenderFittedRgba(
        byte[] srcRgba,
        int srcW,
        int srcH,
        int dstW,
        int dstH,
        ImageFitMode fitMode,
        float zoom = 1f,
        float panX = 0f,
        float panY = 0f,
        float pixelAspect = 1f)
    {
        dstW = Math.Max(1, dstW);
        dstH = Math.Max(1, dstH);
        var dstInfo = new SKImageInfo(dstW, dstH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var dstBmp = new SKBitmap(dstInfo);
        using var canvas = new SKCanvas(dstBmp);
        canvas.Clear(SKColors.Transparent);

        DrawFittedToCanvas(canvas, srcRgba, srcW, srcH, new SKRect(0, 0, dstW, dstH), fitMode, zoom, panX, panY, pixelAspect);

        var outBytes = new byte[dstW * dstH * 4];
        Marshal.Copy(dstBmp.GetPixels(), outBytes, 0, outBytes.Length);
        return outBytes;
    }

    /// <summary>
    /// Slices an existing sprite sheet RGBA buffer into <c>cols * rows</c> individual cell frames (left-to-right, top-to-bottom).
    /// When <paramref name="normalizeToSquare"/> is true (Emojis/Sprays), non-square cells are normalized to 1:1 squares.
    /// When false (Champion Icons), cells preserve their native pixel aspect ratio (e.g. 600x400).
    /// </summary>
    public static List<SpriteSheetFrame> SliceSheet(
        byte[] sheetRgba,
        int sheetW,
        int sheetH,
        int cols,
        int rows,
        bool normalizeToSquare = true)
    {
        cols = Math.Max(1, cols);
        rows = Math.Max(1, rows);
        var frames = new List<SpriteSheetFrame>(cols * rows);
        if (sheetRgba.Length < sheetW * sheetH * 4 || sheetW <= 0 || sheetH <= 0)
            return frames;

        using var srcBmp = CreateBitmapFromRgba(sheetRgba, sheetW, sheetH);
        float cellW = (float)sheetW / cols;
        float cellH = (float)sheetH / rows;
        int side = Math.Max(1, (int)MathF.Round(MathF.Max(cellW, cellH)));
        int outW = normalizeToSquare && cols != rows ? side : Math.Max(1, (int)MathF.Round(cellW));
        int outH = normalizeToSquare && cols != rows ? side : Math.Max(1, (int)MathF.Round(cellH));

        var dstInfo = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };

        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                using var cellBmp = new SKBitmap(dstInfo);
                using (var canvas = new SKCanvas(cellBmp))
                {
                    canvas.Clear(SKColors.Transparent);
                    var srcRect = new SKRect(c * cellW, r * cellH, (c + 1) * cellW, (r + 1) * cellH);
                    var dstRect = new SKRect(0, 0, outW, outH);
                    canvas.DrawBitmap(srcBmp, srcRect, dstRect, paint);
                }
                var bytes = new byte[outW * outH * 4];
                Marshal.Copy(cellBmp.GetPixels(), bytes, 0, bytes.Length);
                frames.Add(new SpriteSheetFrame { Width = outW, Height = outH, RgbaBytes = bytes });
            }
        }
        return frames;
    }

    /// <summary>
    /// Evenly samples <paramref name="targetCount"/> frame indices from <c>[trimStart..trimEnd]</c>.
    /// </summary>
    public static int[] SampleFrameIndices(int sourceCount, int targetCount, int trimStart = 0, int trimEnd = -1)
    {
        if (sourceCount <= 0 || targetCount <= 0) return Array.Empty<int>();
        int start = Math.Clamp(trimStart, 0, sourceCount - 1);
        int end = trimEnd < 0 ? sourceCount - 1 : Math.Clamp(trimEnd, start, sourceCount - 1);
        int span = end - start + 1;

        var result = new int[targetCount];
        if (targetCount == 1 || span == 1)
        {
            Array.Fill(result, start);
            return result;
        }

        for (int i = 0; i < targetCount; i++)
        {
            double frac = (double)i / (targetCount - 1);
            int idx = start + (int)Math.Round(frac * (span - 1));
            result[i] = Math.Clamp(idx, start, end);
        }
        return result;
    }

    /// <summary>
    /// Composes a list of source frames into a <paramref name="cols"/>×<paramref name="rows"/> sprite sheet
    /// of exact pixel dimensions <paramref name="dstW"/>×<paramref name="dstH"/>.
    /// </summary>
    public static byte[] ComposeSheet(
        IReadOnlyList<SpriteSheetFrame> sourceFrames,
        int dstW,
        int dstH,
        int cols,
        int rows,
        ImageFitMode fitMode = ImageFitMode.FitContain,
        float zoom = 1f,
        float panX = 0f,
        float panY = 0f,
        int trimStart = 0,
        int trimEnd = -1,
        bool squareDisplayCells = true)
    {
        dstW = Math.Max(1, dstW);
        dstH = Math.Max(1, dstH);
        cols = Math.Max(1, cols);
        rows = Math.Max(1, rows);

        var dstInfo = new SKImageInfo(dstW, dstH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var dstBmp = new SKBitmap(dstInfo);
        using var canvas = new SKCanvas(dstBmp);
        canvas.Clear(SKColors.Transparent);

        if (sourceFrames.Count > 0)
        {
            int totalCells = cols * rows;
            var sampled = SampleFrameIndices(sourceFrames.Count, totalCells, trimStart, trimEnd);
            float cellW = (float)dstW / cols;
            float cellH = (float)dstH / rows;
            float logicalSide = MathF.Max(cellW, cellH);
            bool anamorphicSquareCell = squareDisplayCells && MathF.Abs(cellW - cellH) > 0.5f;

            for (int i = 0; i < totalCells; i++)
            {
                var frame = sourceFrames[sampled[i]];
                if (frame.RgbaBytes.Length < frame.Width * frame.Height * 4 || frame.Width <= 0 || frame.Height <= 0)
                    continue;

                int r = i / cols;
                int c = i % cols;
                var cellRect = new SKRect(c * cellW, r * cellH, (c + 1) * cellW, (r + 1) * cellH);
                if (anamorphicSquareCell)
                {
                    // Fit source art into a 1:1 logical square then anamorphically scale into the non-square UV cell
                    // so UE's 1:1 quad displays it with zero distortion.
                    canvas.Save();
                    canvas.ClipRect(cellRect);
                    canvas.Translate(cellRect.Left, cellRect.Top);
                    canvas.Scale(cellW / logicalSide, cellH / logicalSide);
                    DrawFittedToCanvas(canvas, frame.RgbaBytes, frame.Width, frame.Height, new SKRect(0, 0, logicalSide, logicalSide), fitMode, zoom, panX, panY);
                    canvas.Restore();
                }
                else
                {
                    DrawFittedToCanvas(canvas, frame.RgbaBytes, frame.Width, frame.Height, cellRect, fitMode, zoom, panX, panY);
                }
            }
        }

        var outBytes = new byte[dstW * dstH * 4];
        Marshal.Copy(dstBmp.GetPixels(), outBytes, 0, outBytes.Length);
        return outBytes;
    }

    private static void DrawFittedToCanvas(
        SKCanvas canvas,
        byte[] srcRgba,
        int srcW,
        int srcH,
        SKRect dstRect,
        ImageFitMode fitMode,
        float zoom,
        float panX,
        float panY,
        float pixelAspect = 1f)
    {
        if (srcW <= 0 || srcH <= 0 || srcRgba.Length < srcW * srcH * 4) return;

        using var srcBmp = CreateBitmapFromRgba(srcRgba, srcW, srcH);
        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };

        canvas.Save();
        canvas.ClipRect(dstRect);

        float z = Math.Clamp(zoom, 0.25f, 4.0f);
        SKRect drawRect;

        if (fitMode == ImageFitMode.Stretch)
        {
            float w = dstRect.Width * z;
            float h = dstRect.Height * z;
            float cx = dstRect.MidX + panX * dstRect.Width * 0.5f;
            float cy = dstRect.MidY + panY * dstRect.Height * 0.5f;
            drawRect = new SKRect(cx - w * 0.5f, cy - h * 0.5f, cx + w * 0.5f, cy + h * 0.5f);
        }
        else
        {
            float shownW = srcW / pixelAspect; // narrower here, so it has its own shape again where the game widens it
            float sx = dstRect.Width / shownW;
            float sy = dstRect.Height / srcH;
            float scale = (fitMode == ImageFitMode.FillAndCrop ? MathF.Max(sx, sy) : MathF.Min(sx, sy)) * z;
            float w = shownW * scale;
            float h = srcH * scale;
            float cx = dstRect.MidX + panX * dstRect.Width * 0.5f;
            float cy = dstRect.MidY + panY * dstRect.Height * 0.5f;
            drawRect = new SKRect(cx - w * 0.5f, cy - h * 0.5f, cx + w * 0.5f, cy + h * 0.5f);
        }

        canvas.DrawBitmap(srcBmp, drawRect, paint);
        canvas.Restore();
    }

    private static SKBitmap CreateBitmapFromRgba(byte[] rgba, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var bmp = new SKBitmap(info);
        Marshal.Copy(rgba, 0, bmp.GetPixels(), Math.Min(rgba.Length, width * height * 4));
        return bmp;
    }
}
