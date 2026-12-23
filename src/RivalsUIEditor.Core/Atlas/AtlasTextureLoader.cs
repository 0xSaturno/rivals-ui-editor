using System;
using System.IO;
using System.Runtime.InteropServices;
using BCnEncoder.Decoder;
using BCnEncoder.ImageSharp;
using Pfim;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Bmp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Tga;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SkiaSharp;

namespace RivalsUIEditor.Core.Atlas;

public sealed record DecodedAtlasTexture(
    byte[] RgbaBytes,
    int Width,
    int Height,
    string FormatLabel);

/// <summary>
/// Decodes full atlas replacement textures (PNG, TGA, DDS, WebP, JPG, BMP)
/// into tightly packed unpremultiplied RGBA8888 pixel buffers without premultiply precision loss.
/// </summary>
public static class AtlasTextureLoader
{
    public static readonly string[] SupportedExtensions =
    {
        ".png", ".tga", ".dds", ".webp", ".jpg", ".jpeg", ".bmp"
    };

    public static bool IsSupportedImageExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext = Path.GetExtension(path);
        foreach (string s in SupportedExtensions)
        {
            if (ext.Equals(s, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static DecodedAtlasTexture LoadFromFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException($"Texture file not found: {filePath}", filePath);

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        if (ext == ".dds")
            return LoadDds(filePath);

        if (ext == ".tga")
            return LoadWithImageSharpOrPfim(filePath, "TGA (RGBA8888)");

        string label = string.IsNullOrEmpty(ext) ? "IMG (RGBA8888)" : $"{ext.TrimStart('.').ToUpperInvariant()} (RGBA8888)";
        using var codec = SKCodec.Create(filePath);
        // Fallback to ImageSharp for any valid image format Skia didn't handle
        return DecodeWithSkia(codec, label) ?? LoadWithImageSharp(filePath, label);
    }

    /// <summary>
    /// Decodes straight into unpremultiplied RGBA8888, so colours of soft and fully transparent pixels survive
    /// (SKBitmap.Decode premultiplies them away). Null when Skia can't read the image.
    /// </summary>
    public static DecodedAtlasTexture? DecodeWithSkia(SKCodec? codec, string formatLabel)
    {
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0) return null;
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        byte[] rgba = new byte[info.BytesSize];
        var handle = GCHandle.Alloc(rgba, GCHandleType.Pinned);
        try
        {
            var res = codec.GetPixels(info, handle.AddrOfPinnedObject());
            return res == SKCodecResult.Success || res == SKCodecResult.IncompleteInput
                ? new DecodedAtlasTexture(rgba, info.Width, info.Height, formatLabel)
                : null;
        }
        finally
        {
            handle.Free();
        }
    }

    private static DecodedAtlasTexture LoadDds(string filePath)
    {
        // Prefer BCnEncoder first because it natively decodes BC7 and DX10 DDS textures used in UE5 / Marvel Rivals
        try
        {
            using var fs = File.OpenRead(filePath);
            var decoder = new BcDecoder();
            using var img = decoder.DecodeToImageRgba32(fs);
            if (img != null && img.Width > 0 && img.Height > 0)
            {
                byte[] rgba = CopyImageSharpRgba(img);
                return new DecodedAtlasTexture(rgba, img.Width, img.Height, "DDS (RGBA8888)");
            }
        }
        catch
        {
            // Fall back to Pfim below for uncommon uncompressed DDS layouts
        }

        return LoadWithPfim(filePath, "DDS (RGBA8888)");
    }

    private static DecodedAtlasTexture LoadWithImageSharpOrPfim(string filePath, string formatLabel)
    {
        try
        {
            return LoadWithImageSharp(filePath, formatLabel);
        }
        catch
        {
            return LoadWithPfim(filePath, formatLabel);
        }
    }

    // ImageSharp goes by content, not extension. Files can come from strangers, so its other decoders stay off:
    // the TIFF one can write out of bounds before 3.2, and 3.2 needs a licence key to build.
    private static readonly DecoderOptions SafeDecoding = new()
    {
        SkipMetadata = true,
        Configuration = new Configuration(
            new PngConfigurationModule(), new TgaConfigurationModule(), new WebpConfigurationModule(),
            new JpegConfigurationModule(), new BmpConfigurationModule())
    };

    private static DecodedAtlasTexture LoadWithImageSharp(string filePath, string formatLabel)
    {
        using var img = Image.Load<Rgba32>(SafeDecoding, filePath);
        if (img.Width <= 0 || img.Height <= 0)
            throw new InvalidDataException($"Image '{Path.GetFileName(filePath)}' has invalid dimensions.");
        byte[] rgba = CopyImageSharpRgba(img);
        return new DecodedAtlasTexture(rgba, img.Width, img.Height, formatLabel);
    }

    private static byte[] CopyImageSharpRgba(Image<Rgba32> img)
    {
        byte[] rgba = new byte[img.Width * img.Height * 4];
        img.CopyPixelDataTo(rgba);
        return rgba;
    }

    private static DecodedAtlasTexture LoadWithPfim(string filePath, string formatLabel)
    {
        using var image = Pfimage.FromFile(filePath);
        if (image.Compressed)
            image.Decompress();

        int width = image.Width;
        int height = image.Height;
        if (width <= 0 || height <= 0)
            throw new InvalidDataException($"Image '{Path.GetFileName(filePath)}' has invalid dimensions.");

        byte[] data = image.Data;
        int stride = image.Stride;
        int bpp = Math.Max(1, image.BitsPerPixel / 8);
        byte[] rgba = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            int dstRow = y * width * 4;
            int srcRow = y * stride;
            for (int x = 0; x < width; x++)
            {
                int src = srcRow + x * bpp;
                int dst = dstRow + x * 4;
                if (image.Format == Pfim.ImageFormat.Rgba32 || bpp >= 4)
                {
                    rgba[dst + 0] = data[src + 2];
                    rgba[dst + 1] = data[src + 1];
                    rgba[dst + 2] = data[src + 0];
                    rgba[dst + 3] = data[src + 3];
                }
                else if (image.Format == Pfim.ImageFormat.Rgb24 || bpp == 3)
                {
                    rgba[dst + 0] = data[src + 2];
                    rgba[dst + 1] = data[src + 1];
                    rgba[dst + 2] = data[src + 0];
                    rgba[dst + 3] = 255;
                }
                else
                {
                    byte g = data[src];
                    rgba[dst + 0] = g;
                    rgba[dst + 1] = g;
                    rgba[dst + 2] = g;
                    rgba[dst + 3] = 255;
                }
            }
        }

        return new DecodedAtlasTexture(rgba, width, height, formatLabel);
    }
}
