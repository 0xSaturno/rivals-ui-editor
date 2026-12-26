using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using RivalsUIEditor.Core.Models;
using SkiaSharp;

namespace RivalsUIEditor.Core.Atlas;

public sealed class UnpackedSprite
{
    public string Name { get; init; } = string.Empty;
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>Tightly packed unpremultiplied RGBA8888 pixels (Width * Height * 4).</summary>
    public byte[] RgbaBytes { get; init; } = Array.Empty<byte>();
}

/// <summary>
/// Extracts individual untrimmed RGBA sprites from a v4.0 AtlasDocument,
/// automatically inverting rotate:90/180/270, restoring whitespace offsets,
/// and scaling properly when UE cooked textures are downscaled relative to atlas header size.
/// </summary>
public static class AtlasUnpacker
{
    /// <summary>
    /// Extracts a single region into an untrimmed RGBA8888 sprite matching its logical (OriginalWidth x OriginalHeight)
    /// or physical cooked aspect ratio.
    /// </summary>
    public static UnpackedSprite ExtractRegion(AtlasDocument atlas, AtlasRegion region, bool restoreOriginalSize = true)
    {
        if (region.PageIndex < 0 || region.PageIndex >= atlas.Pages.Count)
            throw new ArgumentOutOfRangeException(nameof(region), "Region page index out of bounds.");

        var page = atlas.Pages[region.PageIndex];
        if (page.RgbaBytes == null || page.PhysicalWidth <= 0 || page.PhysicalHeight <= 0)
            throw new InvalidOperationException($"Atlas page {region.PageIndex} has no decoded pixel data.");

        int origW = Math.Max(1, region.OriginalWidth > 0 ? region.OriginalWidth : region.Width);
        int origH = Math.Max(1, region.OriginalHeight > 0 ? region.OriginalHeight : region.Height);
        int packedW = Math.Max(1, region.Width);
        int packedH = Math.Max(1, region.Height);

        // Determine output sprite dimensions:
        // If restoreOriginalSize is true, we output at logical (origW x origH) so mesh regionUVs & offsets stay 1:1.
        // For heavily downscaled cooked textures, bilinear sampling smoothly maps physical pixels to logical coordinates.
        int outW = restoreOriginalSize ? origW : Math.Max(1, (int)MathF.Round(origW * page.CookScaleX));
        int outH = restoreOriginalSize ? origH : Math.Max(1, (int)MathF.Round(origH * page.CookScaleY));

        float scaleToOutX = (float)outW / origW;
        float scaleToOutY = (float)outH / origH;

        int dstPackedW = Math.Max(1, (int)MathF.Round(packedW * scaleToOutX));
        int dstPackedH = Math.Max(1, (int)MathF.Round(packedH * scaleToOutY));
        int dstOffX = (int)MathF.Round(region.OffsetX * scaleToOutX);
        // offY is trimmed from BOTTOM (Y-up); top offset in Y-down image coordinates is origH - offY - packedH
        int dstOffTop = (int)MathF.Round((origH - region.OffsetY - packedH) * scaleToOutY);

        byte[] outRgba = new byte[outW * outH * 4];
        byte[] srcRgba = page.RgbaBytes;
        int physW = page.PhysicalWidth;
        int physH = page.PhysicalHeight;
        float cookX = page.DeclaredWidth > 0 ? (float)physW / page.DeclaredWidth : 1f;
        float cookY = page.DeclaredHeight > 0 ? (float)physH / page.DeclaredHeight : 1f;

        // If blank 1x1 placeholder, leave transparent
        bool isBlankPlaceholder = packedW == 1 && packedH == 1 && region.OffsetX == 0 && region.OffsetY == 0;
        if (!isBlankPlaceholder)
        {
            for (int sy = 0; sy < dstPackedH; sy++)
            {
                int dy = dstOffTop + sy;
                if (dy < 0 || dy >= outH) continue;

                // Normalized coordinate within logical packed rect [0..packedH)
                float ly = (sy + 0.5f) * packedH / dstPackedH;
                for (int sx = 0; sx < dstPackedW; sx++)
                {
                    int dx = dstOffX + sx;
                    if (dx < 0 || dx >= outW) continue;

                    float lx = (sx + 0.5f) * packedW / dstPackedW;

                    // Map logical upright (lx, ly) to atlas header pixel (ax, ay) matching docs/01 §4.5
                    float ax, ay;
                    switch (region.Degrees)
                    {
                        case 90:
                            // TL=(u,v2), TR=(u,v), BL=(u2,v2), BR=(u2,v)
                            ax = region.X + ly;
                            ay = region.Y + (packedW - lx);
                            break;
                        case 180:
                            ax = region.X + (packedW - lx);
                            ay = region.Y + (packedH - ly);
                            break;
                        case 270:
                            ax = region.X + (packedH - ly);
                            ay = region.Y + lx;
                            break;
                        default: // 0
                            ax = region.X + lx;
                            ay = region.Y + ly;
                            break;
                    }

                    // Convert atlas header coordinates to physical texture coordinates
                    float px = ax * cookX - 0.5f;
                    float py = ay * cookY - 0.5f;

                    SampleBilinear(srcRgba, physW, physH, px, py, out byte r, out byte g, out byte b, out byte a);
                    int dstO = (dy * outW + dx) * 4;
                    outRgba[dstO + 0] = r;
                    outRgba[dstO + 1] = g;
                    outRgba[dstO + 2] = b;
                    outRgba[dstO + 3] = a;
                }
            }
        }

        return new UnpackedSprite
        {
            Name = region.Name,
            Width = outW,
            Height = outH,
            RgbaBytes = outRgba
        };
    }

    public static List<UnpackedSprite> UnpackAllToMemory(AtlasDocument atlas, bool restoreOriginalSize = true)
    {
        var result = new List<UnpackedSprite>(atlas.Regions.Count);
        foreach (var r in atlas.Regions)
            result.Add(ExtractRegion(atlas, r, restoreOriginalSize));
        return result;
    }

    public static int UnpackAllToDirectory(AtlasDocument atlas, string outputDirectory, bool restoreOriginalSize = true)
    {
        Directory.CreateDirectory(outputDirectory);
        int count = 0;
        foreach (var region in atlas.Regions)
        {
            var sprite = ExtractRegion(atlas, region, restoreOriginalSize);
            string filePath = CombineInside(outputDirectory, region.Name.TrimStart('/', '\\') + ".png");
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            SavePng(sprite.RgbaBytes, sprite.Width, sprite.Height, filePath);
            count++;
        }
        return count;
    }

    /// <summary>Joins a name read from a file onto a folder, refusing names that point outside it ("../", "/x", "C:\x").</summary>
    internal static string CombineInside(string folder, string name)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(root, name));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"'{name}' points outside the output folder, so it was not written.");
        return full;
    }

    public static byte[] EncodePng(byte[] rgba, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned); // no copy: atlas pages can be 64 MB
        try
        {
            using var img = SKImage.FromPixels(info, handle.AddrOfPinnedObject(), info.RowBytes);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }
        finally
        {
            handle.Free();
        }
    }

    public static void SavePng(byte[] rgba, int width, int height, string filePath)
    {
        byte[] png = EncodePng(rgba, width, height);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        File.WriteAllBytes(filePath, png);
    }

    /// <summary>A copy of the page's picture with a box around every region. The boxes lie just inside the regions; all other pixels stay exact.</summary>
    public static byte[] DrawRegionBoxes(AtlasPage page)
    {
        var (rgba, w, h) = ((byte[])page.RgbaBytes!.Clone(), page.PhysicalWidth, page.PhysicalHeight);
        float sx = page.DeclaredWidth > 0 ? w / (float)page.DeclaredWidth : 1f, sy = page.DeclaredHeight > 0 ? h / (float)page.DeclaredHeight : 1f;
        int line = Math.Max(1, Math.Max(w, h) / 1024);
        ReadOnlySpan<byte> cyan = [0, 210, 255, 255], dark = [0, 0, 0, 255];
        foreach (var r in page.Regions)
        {
            int x0 = Math.Clamp((int)MathF.Round(r.X * sx), 0, w - 1), x1 = Math.Clamp((int)MathF.Round((r.X + r.OccupiedAtlasWidth) * sx), x0 + 1, w);
            int y0 = Math.Clamp((int)MathF.Round(r.Y * sy), 0, h - 1), y1 = Math.Clamp((int)MathF.Round((r.Y + r.OccupiedAtlasHeight) * sy), y0 + 1, h);
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int edge = Math.Min(Math.Min(x - x0, x1 - 1 - x), Math.Min(y - y0, y1 - 1 - y));
                    if (edge >= line * 2) { x = x1 - line * 2 - 1; continue; } // skip the inside
                    // Cyan with a dark line inside it, so one of the two stands out on any art
                    (edge < line ? cyan : dark).CopyTo(rgba.AsSpan((y * w + x) * 4));
                }
        }
        return rgba;
    }

    /// <summary>Multiplies colours by alpha, as atlases marked <c>pma:true</c> store them.</summary>
    public static void Premultiply(byte[] rgba)
    {
        for (int i = 0; i < rgba.Length; i += 4)
        {
            int a = rgba[i + 3];
            for (int c = i; c < i + 3; c++)
                rgba[c] = (byte)((rgba[c] * a + 127) / 255);
        }
    }

    /// <param name="premultiply">True for atlases marked <c>pma:true</c>, which store colours already multiplied by alpha.</param>
    public static UnpackedSprite LoadSpriteFromImageFile(string filePath, string regionName, bool premultiply = false)
    {
        var image = AtlasTextureLoader.LoadFromFile(filePath);
        byte[] rgba = image.RgbaBytes;
        if (premultiply) Premultiply(rgba);
        return new UnpackedSprite
        {
            Name = regionName,
            Width = image.Width,
            Height = image.Height,
            RgbaBytes = rgba
        };
    }

    private static void SampleBilinear(byte[] src, int w, int h, float x, float y, out byte r, out byte g, out byte b, out byte a)
    {
        int x0 = Math.Clamp((int)MathF.Floor(x), 0, w - 1);
        int y0 = Math.Clamp((int)MathF.Floor(y), 0, h - 1);
        int x1 = Math.Clamp(x0 + 1, 0, w - 1);
        int y1 = Math.Clamp(y0 + 1, 0, h - 1);
        float fx = Math.Clamp(x - x0, 0f, 1f);
        float fy = Math.Clamp(y - y0, 0f, 1f);

        int o00 = (y0 * w + x0) * 4;
        int o10 = (y0 * w + x1) * 4;
        int o01 = (y1 * w + x0) * 4;
        int o11 = (y1 * w + x1) * 4;

        float w00 = (1f - fx) * (1f - fy);
        float w10 = fx * (1f - fy);
        float w01 = (1f - fx) * fy;
        float w11 = fx * fy;

        // Alpha-weighted interpolation avoids dark RGB fringe bleeding from adjacent transparent pixels
        float a00 = src[o00 + 3] * w00;
        float a10 = src[o10 + 3] * w10;
        float a01 = src[o01 + 3] * w01;
        float a11 = src[o11 + 3] * w11;
        float aSum = a00 + a10 + a01 + a11;

        a = (byte)Math.Clamp((int)MathF.Round(aSum), 0, 255);
        if (aSum > 0.001f)
        {
            float invA = 1f / aSum;
            r = (byte)Math.Clamp((int)MathF.Round((src[o00] * a00 + src[o10] * a10 + src[o01] * a01 + src[o11] * a11) * invA), 0, 255);
            g = (byte)Math.Clamp((int)MathF.Round((src[o00 + 1] * a00 + src[o10 + 1] * a10 + src[o01 + 1] * a01 + src[o11 + 1] * a11) * invA), 0, 255);
            b = (byte)Math.Clamp((int)MathF.Round((src[o00 + 2] * a00 + src[o10 + 2] * a10 + src[o01 + 2] * a01 + src[o11 + 2] * a11) * invA), 0, 255);
        }
        else
        {
            r = g = b = 0;
        }
    }
}
