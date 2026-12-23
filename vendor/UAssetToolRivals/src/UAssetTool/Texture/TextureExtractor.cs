using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using BCnEncoder.Decoder;
using BCnEncoder.Shared;
using BCnEncoder.ImageSharp;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Bmp;
using UAssetAPI;
using UAssetAPI.ExportTypes;
using UAssetAPI.ExportTypes.Texture;
using UAssetAPI.UnrealTypes;
using UAssetAPI.Unversioned;

namespace UAssetTool.Texture;

/// <summary>
/// Supported output formats for texture extraction.
/// </summary>
public enum TextureOutputFormat
{
    PNG,
    TGA,
    DDS,
    BMP
}

/// <summary>
/// Result of a texture extraction operation.
/// </summary>
public class TextureExtractionResult
{
    public bool Success { get; set; }
    public string? ErrorMessage { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int MipCount { get; set; }
    public string? PixelFormat { get; set; }
    public string? OutputPath { get; set; }

    /// <summary>
    /// Encoded PNG bytes populated by <see cref="TextureExtractor.ExtractToPngBytes"/>,
    /// or by <see cref="TextureExtractor.Extract"/> when no <c>outputPath</c> is provided.
    /// Null for disk-backed extractions.
    /// </summary>
    public byte[]? PngBytes { get; set; }

    /// <summary>
    /// Raw tightly-packed RGBA8888 pixel bytes (Width * Height * 4) populated by
    /// <see cref="TextureExtractor.ExtractFromMemory"/> for zero-copy GPU/Skia upload.
    /// </summary>
    public byte[]? RgbaBytes { get; set; }
}

/// <summary>
/// Extracts textures from Texture2D .uasset files to common image formats.
/// Uses UAssetAPI to parse the asset and BCnEncoder to decode block-compressed data.
/// </summary>
public class TextureExtractor
{
    /// <summary>
    /// Extract a texture from a .uasset file to an image file.
    /// </summary>
    /// <param name="uassetPath">Path to the .uasset file</param>
    /// <param name="outputPath">Path for the output image file</param>
    /// <param name="outputFormat">Output image format</param>
    /// <param name="mipIndex">Which mip to extract (0 = largest)</param>
    /// <param name="usmapPath">Optional path to usmap file for unversioned assets</param>
    /// <returns>Result of the extraction</returns>
    /// <summary>
    /// In-memory equivalent of <see cref="Extract"/>: decodes the texture and returns
    /// PNG bytes in <see cref="TextureExtractionResult.PngBytes"/> without touching disk.
    /// Intended for UI scenarios (hero icon grids, previews) where persistent extraction
    /// isn't needed.
    /// </summary>
    public static TextureExtractionResult ExtractToPngBytes(
        string uassetPath,
        int mipIndex = 0,
        string? usmapPath = null)
        => Extract(uassetPath, outputPath: null, TextureOutputFormat.PNG, mipIndex, usmapPath);

    /// <summary>
    /// Fast in-memory single-cell flipbook crop: decodes ONLY the pixel/BCn blocks intersecting
    /// cell (<paramref name="cellCol"/>, <paramref name="cellRow"/>) of a
    /// (<paramref name="gridCols"/> x <paramref name="gridRows"/>) sprite sheet, downsampled
    /// directly to <paramref name="maxCellDimension"/> without decoding or allocating the rest of the sheet.
    /// </summary>
    public static TextureExtractionResult ExtractCellFromMemory(
        UAsset asset,
        int gridCols,
        int gridRows,
        int cellCol = 0,
        int cellRow = 0,
        int maxCellDimension = 200,
        byte[]? uexpBytes = null,
        byte[]? ubulkBytes = null,
        byte[]? uptnlBytes = null,
        byte[]? memoryMappedBulkBytes = null)
    {
        var result = new TextureExtractionResult();
        try
        {
            gridCols = Math.Max(1, gridCols);
            gridRows = Math.Max(1, gridRows);
            cellCol = Math.Clamp(cellCol, 0, gridCols - 1);
            cellRow = Math.Clamp(cellRow, 0, gridRows - 1);

            TextureExport? texExport = null;
            foreach (var export in asset.Exports)
            {
                if (export is TextureExport tex)
                {
                    texExport = tex;
                    break;
                }
            }

            if (texExport == null)
            {
                result.ErrorMessage = "No Texture2D export found in asset.";
                return result;
            }

            var platformData = texExport.PlatformData;
            if (platformData == null || platformData.Mips.Count == 0)
            {
                result.ErrorMessage = "TextureExport has no PlatformData or mipmaps.";
                return result;
            }

            string pixelFormat = platformData.PixelFormat;
            int sizeX = platformData.SizeX;
            int sizeY = platformData.SizeY;

            // Choose the smallest mip whose single cell is still >= maxCellDimension (or largest available)
            int desiredMip = 0;
            if (maxCellDimension > 0)
            {
                for (int m = 0; m < platformData.Mips.Count; m++)
                {
                    int w = platformData.Mips[m].SizeX > 0 ? platformData.Mips[m].SizeX : Math.Max(1, sizeX >> m);
                    int h = platformData.Mips[m].SizeY > 0 ? platformData.Mips[m].SizeY : Math.Max(1, sizeY >> m);
                    int cw = Math.Max(1, w / gridCols);
                    int ch = Math.Max(1, h / gridRows);
                    desiredMip = m;
                    if (Math.Max(cw, ch) <= maxCellDimension)
                        break;
                }
            }

            byte[]? pixelData = null;
            int mipWidth = 0;
            int mipHeight = 0;

            var candidateOrder = new List<int>(platformData.Mips.Count);
            for (int m = desiredMip; m >= 0; m--) candidateOrder.Add(m);
            for (int m = desiredMip + 1; m < platformData.Mips.Count; m++) candidateOrder.Add(m);

            foreach (int m in candidateOrder)
            {
                var tryMip = platformData.Mips[m];
                int tryW = tryMip.SizeX > 0 ? tryMip.SizeX : Math.Max(1, sizeX >> m);
                int tryH = tryMip.SizeY > 0 ? tryMip.SizeY : Math.Max(1, sizeY >> m);
                int expected = CalculateDataSize(tryW, tryH, pixelFormat);

                byte[]? data = tryMip.GetData();
                if (data == null || data.Length < expected)
                    data = ReadMipDataFromBuffers(asset, tryMip, m, uexpBytes, ubulkBytes, uptnlBytes, memoryMappedBulkBytes);
                if (data == null || data.Length < expected)
                    continue;

                pixelData = data;
                mipWidth = tryW;
                mipHeight = tryH;
                break;
            }

            if (pixelData == null)
            {
                result.ErrorMessage = "No decodable mip data found in texture buffers.";
                return result;
            }

            int srcCellX = (cellCol * mipWidth) / gridCols;
            int srcCellY = (cellRow * mipHeight) / gridRows;
            int srcCellW = Math.Max(1, ((cellCol + 1) * mipWidth) / gridCols - srcCellX);
            int srcCellH = Math.Max(1, ((cellRow + 1) * mipHeight) / gridRows - srcCellY);

            int outW = srcCellW;
            int outH = srcCellH;
            if (maxCellDimension > 0 && Math.Max(srcCellW, srcCellH) > maxCellDimension)
            {
                double scale = (double)maxCellDimension / Math.Max(srcCellW, srcCellH);
                outW = Math.Max(1, (int)Math.Round(srcCellW * scale));
                outH = Math.Max(1, (int)Math.Round(srcCellH * scale));
            }

            byte[] rgba = new byte[outW * outH * 4];
            var compressionFormat = GetBCnCompressionFormat(pixelFormat);
            if (compressionFormat.HasValue)
            {
                var decoder = new BcDecoder();
                decoder.GetBlockCount(mipWidth, mipHeight, out int blocksW, out int blocksH);
                int blockBytes = decoder.GetBlockSize(compressionFormat.Value);

                int minBx = Math.Clamp(srcCellX >> 2, 0, blocksW - 1);
                int maxBx = Math.Clamp((srcCellX + srcCellW - 1) >> 2, 0, blocksW - 1);
                int rowBlockCount = maxBx - minBx + 1;
                var rowCache = new ColorRgba32[rowBlockCount * 16];
                int cachedBy = -1;

                for (int dy = 0; dy < outH; dy++)
                {
                    int sy = Math.Min(mipHeight - 1, srcCellY + (int)(((dy + 0.5) * srcCellH) / outH));
                    int by = Math.Min(blocksH - 1, sy >> 2);
                    int py = sy & 3;

                    // Decode each needed BCn block row at most ONCE across all output scanlines
                    if (by != cachedBy)
                    {
                        for (int i = 0; i < rowBlockCount; i++)
                        {
                            int bx = minBx + i;
                            int blockOffset = (by * blocksW + bx) * blockBytes;
                            var blockSpan = new CommunityToolkit.HighPerformance.Span2D<ColorRgba32>(rowCache, i * 16, 4, 4, 0);
                            if (blockOffset >= 0 && blockOffset + blockBytes <= pixelData.Length)
                                decoder.DecodeBlock(pixelData.AsSpan(blockOffset, blockBytes), compressionFormat.Value, blockSpan);
                            else
                                Array.Clear(rowCache, i * 16, 16);
                        }
                        cachedBy = by;
                    }

                    int dstRow = dy * outW * 4;
                    for (int dx = 0; dx < outW; dx++)
                    {
                        int sx = Math.Min(mipWidth - 1, srcCellX + (int)(((dx + 0.5) * srcCellW) / outW));
                        int bx = Math.Clamp(sx >> 2, minBx, maxBx);
                        int px = sx & 3;
                        var c = rowCache[(bx - minBx) * 16 + py * 4 + px];
                        int dstOff = dstRow + dx * 4;
                        rgba[dstOff + 0] = c.r;
                        rgba[dstOff + 1] = c.g;
                        rgba[dstOff + 2] = c.b;
                        rgba[dstOff + 3] = c.a;
                    }
                }
            }
            else if (pixelFormat is "PF_B8G8R8A8" or "PF_R8G8B8A8")
            {
                bool swapRb = pixelFormat == "PF_B8G8R8A8";
                for (int dy = 0; dy < outH; dy++)
                {
                    int sy = Math.Min(mipHeight - 1, srcCellY + (int)(((dy + 0.5) * srcCellH) / outH));
                    int dstRow = dy * outW * 4;
                    int srcRow = sy * mipWidth * 4;
                    for (int dx = 0; dx < outW; dx++)
                    {
                        int sx = Math.Min(mipWidth - 1, srcCellX + (int)(((dx + 0.5) * srcCellW) / outW));
                        int so = srcRow + sx * 4;
                        if (so + 3 >= pixelData.Length) continue;
                        int d = dstRow + dx * 4;
                        rgba[d + 0] = swapRb ? pixelData[so + 2] : pixelData[so + 0];
                        rgba[d + 1] = pixelData[so + 1];
                        rgba[d + 2] = swapRb ? pixelData[so + 0] : pixelData[so + 2];
                        rgba[d + 3] = pixelData[so + 3];
                    }
                }
            }
            else
            {
                // Fallback for exotic formats: full extract then crop
                return ExtractFromMemory(asset, uexpBytes, ubulkBytes, uptnlBytes, memoryMappedBulkBytes, 0, Math.Max(256, maxCellDimension * Math.Max(gridCols, gridRows)), false);
            }

            result.Success = true;
            result.Width = outW;
            result.Height = outH;
            result.MipCount = platformData.Mips.Count;
            result.PixelFormat = pixelFormat;
            result.RgbaBytes = rgba;
            return result;
        }
        catch (Exception ex)
        {
            result.ErrorMessage = ex.Message;
            return result;
        }
    }

    /// <summary>
    /// Fast in-memory texture decoding directly from a parsed <see cref="UAsset"/> and optional
    /// in-memory .uexp/.ubulk/.uptnl buffers. Avoids disk I/O, avoids reloading Usmap per texture,
    /// and returns raw RGBA8888 bytes directly (with optional PNG encoding).
    /// </summary>
    public static TextureExtractionResult ExtractFromMemory(
        UAsset asset,
        byte[]? uexpBytes = null,
        byte[]? ubulkBytes = null,
        byte[]? uptnlBytes = null,
        byte[]? memoryMappedBulkBytes = null,
        int mipIndex = 0,
        int maxDimension = 0,
        bool encodePng = false)
    {
        var result = new TextureExtractionResult();
        try
        {
            TextureExport? texExport = null;
            foreach (var export in asset.Exports)
            {
                if (export is TextureExport tex)
                {
                    texExport = tex;
                    break;
                }
            }

            if (texExport == null)
            {
                result.ErrorMessage = "No Texture2D export found in asset.";
                return result;
            }

            var platformData = texExport.PlatformData;
            if (platformData == null || platformData.Mips.Count == 0)
            {
                result.ErrorMessage = "TextureExport has no PlatformData or mipmaps.";
                return result;
            }

            string pixelFormat = platformData.PixelFormat;
            int sizeX = platformData.SizeX;
            int sizeY = platformData.SizeY;

            int desiredMip = Math.Clamp(mipIndex, 0, platformData.Mips.Count - 1);
            if (maxDimension > 0)
            {
                for (int m = desiredMip; m < platformData.Mips.Count; m++)
                {
                    int w = platformData.Mips[m].SizeX > 0 ? platformData.Mips[m].SizeX : Math.Max(1, sizeX >> m);
                    int h = platformData.Mips[m].SizeY > 0 ? platformData.Mips[m].SizeY : Math.Max(1, sizeY >> m);
                    desiredMip = m;
                    if (Math.Max(w, h) <= maxDimension)
                        break;
                }
            }

            byte[]? pixelData = null;
            int mipWidth = 0;
            int mipHeight = 0;
            int chosenMip = -1;

            // Try desired mip first, then scan forward for smaller mips, then backward for larger mips
            var candidateOrder = new List<int>(platformData.Mips.Count);
            for (int m = desiredMip; m < platformData.Mips.Count; m++) candidateOrder.Add(m);
            for (int m = desiredMip - 1; m >= 0; m--) candidateOrder.Add(m);

            foreach (int m in candidateOrder)
            {
                var tryMip = platformData.Mips[m];
                int tryW = tryMip.SizeX > 0 ? tryMip.SizeX : Math.Max(1, sizeX >> m);
                int tryH = tryMip.SizeY > 0 ? tryMip.SizeY : Math.Max(1, sizeY >> m);
                int expected = CalculateDataSize(tryW, tryH, pixelFormat);

                byte[]? data = tryMip.GetData();
                if (data == null || data.Length < expected)
                    data = ReadMipDataFromBuffers(asset, tryMip, m, uexpBytes, ubulkBytes, uptnlBytes, memoryMappedBulkBytes);
                if (data == null || data.Length < expected)
                    continue;

                if (data.Length > expected && !(maxDimension > 0 && Math.Max(tryW, tryH) > maxDimension))
                {
                    var trimmed = new byte[expected];
                    Array.Copy(data, 0, trimmed, 0, expected);
                    data = trimmed;
                }

                pixelData = data;
                mipWidth = tryW;
                mipHeight = tryH;
                chosenMip = m;
                break;
            }

            if (pixelData == null || chosenMip < 0)
            {
                result.ErrorMessage = "No decodable mip data found in texture buffers.";
                return result;
            }

            bool downsample = maxDimension > 0 && Math.Max(mipWidth, mipHeight) > maxDimension;
            int outWidth = mipWidth;
            int outHeight = mipHeight;
            if (downsample)
            {
                double scale = (double)maxDimension / Math.Max(mipWidth, mipHeight);
                outWidth = Math.Max(1, (int)Math.Round(mipWidth * scale));
                outHeight = Math.Max(1, (int)Math.Round(mipHeight * scale));
            }

            byte[] rgba = new byte[outWidth * outHeight * 4];
            var compressionFormat = GetBCnCompressionFormat(pixelFormat);
            if (compressionFormat.HasValue)
            {
                var decoder = new BcDecoder();
                if (downsample)
                {
                    decoder.GetBlockCount(mipWidth, mipHeight, out int blocksW, out int blocksH);
                    int blockBytes = decoder.GetBlockSize(compressionFormat.Value);
                    bool averageBlock = mipWidth >= outWidth * 3 || mipHeight >= outHeight * 3;
                    var blockBuf = new ColorRgba32[16];
                    var blockSpan = new CommunityToolkit.HighPerformance.Span2D<ColorRgba32>(blockBuf, 4, 4);

                    for (int dy = 0; dy < outHeight; dy++)
                    {
                        int sy = Math.Min(mipHeight - 1, (int)(((dy + 0.5) * mipHeight) / outHeight));
                        int by = Math.Min(blocksH - 1, sy >> 2);
                        int py = sy & 3;
                        int lastBx = -1;
                        int dstRow = dy * outWidth * 4;

                        for (int dx = 0; dx < outWidth; dx++)
                        {
                            int sx = Math.Min(mipWidth - 1, (int)(((dx + 0.5) * mipWidth) / outWidth));
                            int bx = Math.Min(blocksW - 1, sx >> 2);
                            int px = sx & 3;

                            if (bx != lastBx)
                            {
                                int blockOffset = (by * blocksW + bx) * blockBytes;
                                if (blockOffset >= 0 && blockOffset + blockBytes <= pixelData.Length)
                                    decoder.DecodeBlock(pixelData.AsSpan(blockOffset, blockBytes), compressionFormat.Value, blockSpan);
                                else
                                    Array.Clear(blockBuf, 0, 16);
                                lastBx = bx;
                            }

                            int dstOff = dstRow + dx * 4;
                            if (averageBlock)
                            {
                                int r = 0, g = 0, b = 0, a = 0;
                                for (int k = 0; k < 16; k++)
                                {
                                    var c = blockBuf[k];
                                    r += c.r; g += c.g; b += c.b; a += c.a;
                                }
                                rgba[dstOff + 0] = (byte)(r >> 4);
                                rgba[dstOff + 1] = (byte)(g >> 4);
                                rgba[dstOff + 2] = (byte)(b >> 4);
                                rgba[dstOff + 3] = (byte)(a >> 4);
                            }
                            else
                            {
                                var c = blockBuf[py * 4 + px];
                                rgba[dstOff + 0] = c.r;
                                rgba[dstOff + 1] = c.g;
                                rgba[dstOff + 2] = c.b;
                                rgba[dstOff + 3] = c.a;
                            }
                        }
                    }
                }
                else
                {
                    decoder.Options.IsParallel = true;
                    decoder.Options.TaskCount = Math.Max(1, Environment.ProcessorCount);
                    var decoded = decoder.DecodeRaw(pixelData, mipWidth, mipHeight, compressionFormat.Value);
                    MemoryMarshal.AsBytes(decoded.AsSpan()).CopyTo(rgba.AsSpan());
                }
            }
            else if (pixelFormat == "PF_B8G8R8A8")
            {
                if (downsample)
                {
                    for (int dy = 0; dy < outHeight; dy++)
                    {
                        int sy = Math.Min(mipHeight - 1, (int)(((dy + 0.5) * mipHeight) / outHeight));
                        int dstRow = dy * outWidth * 4;
                        int srcRow = sy * mipWidth * 4;
                        for (int dx = 0; dx < outWidth; dx++)
                        {
                            int sx = Math.Min(mipWidth - 1, (int)(((dx + 0.5) * mipWidth) / outWidth));
                            int so = srcRow + sx * 4;
                            if (so + 3 >= pixelData.Length) continue;
                            int d = dstRow + dx * 4;
                            rgba[d + 0] = pixelData[so + 2];
                            rgba[d + 1] = pixelData[so + 1];
                            rgba[d + 2] = pixelData[so + 0];
                            rgba[d + 3] = pixelData[so + 3];
                        }
                    }
                }
                else
                {
                    int pixelCount = mipWidth * mipHeight;
                    for (int i = 0; i < pixelCount && i * 4 + 3 < pixelData.Length; i++)
                    {
                        int o = i * 4;
                        rgba[o + 0] = pixelData[o + 2];
                        rgba[o + 1] = pixelData[o + 1];
                        rgba[o + 2] = pixelData[o + 0];
                        rgba[o + 3] = pixelData[o + 3];
                    }
                }
            }
            else if (pixelFormat == "PF_R8G8B8A8")
            {
                if (downsample)
                {
                    for (int dy = 0; dy < outHeight; dy++)
                    {
                        int sy = Math.Min(mipHeight - 1, (int)(((dy + 0.5) * mipHeight) / outHeight));
                        int dstRow = dy * outWidth * 4;
                        int srcRow = sy * mipWidth * 4;
                        for (int dx = 0; dx < outWidth; dx++)
                        {
                            int sx = Math.Min(mipWidth - 1, (int)(((dx + 0.5) * mipWidth) / outWidth));
                            int so = srcRow + sx * 4;
                            if (so + 3 >= pixelData.Length) continue;
                            int d = dstRow + dx * 4;
                            rgba[d + 0] = pixelData[so + 0];
                            rgba[d + 1] = pixelData[so + 1];
                            rgba[d + 2] = pixelData[so + 2];
                            rgba[d + 3] = pixelData[so + 3];
                        }
                    }
                }
                else
                {
                    Array.Copy(pixelData, 0, rgba, 0, Math.Min(pixelData.Length, rgba.Length));
                }
            }
            else if (pixelFormat == "PF_G8")
            {
                if (downsample)
                {
                    for (int dy = 0; dy < outHeight; dy++)
                    {
                        int sy = Math.Min(mipHeight - 1, (int)(((dy + 0.5) * mipHeight) / outHeight));
                        int dstRow = dy * outWidth * 4;
                        int srcRow = sy * mipWidth;
                        for (int dx = 0; dx < outWidth; dx++)
                        {
                            int sx = Math.Min(mipWidth - 1, (int)(((dx + 0.5) * mipWidth) / outWidth));
                            int so = srcRow + sx;
                            if (so >= pixelData.Length) continue;
                            byte v = pixelData[so];
                            int d = dstRow + dx * 4;
                            rgba[d + 0] = v;
                            rgba[d + 1] = v;
                            rgba[d + 2] = v;
                            rgba[d + 3] = 255;
                        }
                    }
                }
                else
                {
                    int pixelCount = mipWidth * mipHeight;
                    for (int i = 0; i < pixelCount && i < pixelData.Length; i++)
                    {
                        byte v = pixelData[i];
                        int o = i * 4;
                        rgba[o + 0] = v;
                        rgba[o + 1] = v;
                        rgba[o + 2] = v;
                        rgba[o + 3] = 255;
                    }
                }
            }
            else
            {
                result.ErrorMessage = $"Unsupported pixel format: {pixelFormat}";
                return result;
            }

            result.RgbaBytes = rgba;
            if (encodePng)
            {
                using var img = Image.LoadPixelData<Rgba32>(rgba, outWidth, outHeight);
                using var ms = new MemoryStream();
                img.SaveAsPng(ms);
                result.PngBytes = ms.ToArray();
            }

            result.Success = true;
            result.Width = outWidth;
            result.Height = outHeight;
            result.MipCount = platformData.Mips.Count;
            result.PixelFormat = pixelFormat;
            return result;
        }
        catch (Exception ex)
        {
            result.ErrorMessage = $"In-memory extraction failed: {ex.Message}";
            return result;
        }
    }

    private static byte[]? ReadMipDataFromBuffers(
        UAsset asset,
        FTexture2DMipMap mip,
        int dataResourceIndex,
        byte[]? uexpBytes,
        byte[]? ubulkBytes,
        byte[]? uptnlBytes,
        byte[]? memoryMappedBulkBytes)
    {
        var header = mip.BulkData?.Header;
        if (dataResourceIndex >= 0 && asset.DataResources != null && dataResourceIndex < asset.DataResources.Count)
        {
            var dr = asset.DataResources[dataResourceIndex];
            int size = (int)dr.RawSize;
            if (size <= 0) return null;

            const uint BULKDATA_ForceInlinePayload = 0x40;
            bool isInline = (dr.Flags & EObjectDataResourceFlags.Inline) != 0
                            || (dr.LegacyBulkDataFlags & BULKDATA_ForceInlinePayload) != 0;

            static byte[]? SliceBuffer(byte[]? buf, long offset, int size)
            {
                if (buf == null) return null;
                if (offset >= 0 && offset + size <= buf.Length)
                {
                    var data = new byte[size];
                    Array.Copy(buf, offset, data, 0, size);
                    return data;
                }
                if (offset == 0 && buf.Length == size)
                    return buf;
                return null;
            }

            if (isInline)
            {
                var inlineData = SliceBuffer(uexpBytes, dr.SerialOffset, size);
                if (inlineData != null) return inlineData;
            }
            else
            {
                var d = SliceBuffer(ubulkBytes, dr.SerialOffset, size)
                     ?? SliceBuffer(uptnlBytes, dr.SerialOffset, size)
                     ?? SliceBuffer(memoryMappedBulkBytes, dr.SerialOffset, size)
                     ?? SliceBuffer(uexpBytes, dr.SerialOffset, size);
                if (d != null) return d;
            }
        }

        if (header != null && header.ElementCount > 0 && header.IsInSeparateFile && ubulkBytes != null)
        {
            long offset = header.OffsetInFile;
            int size = (int)header.ElementCount;
            if (offset >= 0 && offset + size <= ubulkBytes.Length)
            {
                var data = new byte[size];
                Array.Copy(ubulkBytes, offset, data, 0, size);
                return data;
            }
        }

        return null;
    }

    public static TextureExtractionResult Extract(
        string uassetPath,
        string? outputPath,
        TextureOutputFormat outputFormat = TextureOutputFormat.PNG,
        int mipIndex = 0,
        string? usmapPath = null)
    {
        var result = new TextureExtractionResult();
        
        try
        {
            // Validate input
            if (!File.Exists(uassetPath))
            {
                result.ErrorMessage = $"File not found: {uassetPath}";
                return result;
            }
            
            // Load usmap if provided
            Usmap? mappings = null;
            if (!string.IsNullOrEmpty(usmapPath) && File.Exists(usmapPath))
            {
                mappings = new Usmap(usmapPath);
            }
            
            // Load the asset
            var asset = new UAsset(uassetPath, EngineVersion.VER_UE5_3, mappings);
            
            // Find the TextureExport
            TextureExport? texExport = null;
            foreach (var export in asset.Exports)
            {
                if (export is TextureExport tex)
                {
                    texExport = tex;
                    break;
                }
            }
            
            if (texExport == null)
            {
                result.ErrorMessage = "No Texture2D export found in asset. Make sure a usmap is provided for unversioned assets.";
                return result;
            }
            
            if (texExport.PlatformData == null)
            {
                result.ErrorMessage = "TextureExport has no PlatformData";
                return result;
            }
            
            var platformData = texExport.PlatformData;
            string pixelFormat = platformData.PixelFormat;
            int sizeX = platformData.SizeX;
            int sizeY = platformData.SizeY;
            
            Console.WriteLine($"  Texture: {sizeX}x{sizeY}, format={pixelFormat}");
            Console.WriteLine($"  Mip count: {platformData.Mips.Count}");
            
            if (platformData.Mips.Count == 0)
            {
                result.ErrorMessage = "Texture has no mipmaps";
                return result;
            }
            
            if (mipIndex >= platformData.Mips.Count)
            {
                result.ErrorMessage = $"Mip index {mipIndex} out of range (texture has {platformData.Mips.Count} mips)";
                return result;
            }
            
            // Get the mip data
            var mip = platformData.Mips[mipIndex];
            byte[] pixelData = mip.GetData();
            int mipWidth = mip.SizeX > 0 ? mip.SizeX : sizeX >> mipIndex;
            int mipHeight = mip.SizeY > 0 ? mip.SizeY : sizeY >> mipIndex;
            
            // For DataResources format (UE5.3+), pixel data may not have been read
            // by UAssetAPI because it lives in external .ubulk or inline in .uexp
            if (pixelData == null || pixelData.Length == 0)
            {
                pixelData = ReadMipDataFromFiles(asset, mip, uassetPath, mipIndex);
            }
            
            // Validate data size - if wrong for this mip's dimensions, treat as missing
            int expectedMipSize = CalculateDataSize(mipWidth, mipHeight, pixelFormat);
            if (pixelData != null && pixelData.Length > 0 && pixelData.Length < expectedMipSize)
            {
                Console.WriteLine($"  Mip[{mipIndex}] data ({pixelData.Length}) too small for {mipWidth}x{mipHeight} {pixelFormat} (expected {expectedMipSize})");
                pixelData = null;
            }
            
            if (pixelData == null || pixelData.Length == 0)
            {
                // Try to find the first mip that has correctly-sized data
                int fallbackMip = -1;
                byte[]? fallbackData = null;
                for (int m = 0; m < platformData.Mips.Count; m++)
                {
                    var tryMip = platformData.Mips[m];
                    int tryW = tryMip.SizeX > 0 ? tryMip.SizeX : sizeX >> m;
                    int tryH = tryMip.SizeY > 0 ? tryMip.SizeY : sizeY >> m;
                    int tryExpected = CalculateDataSize(tryW, tryH, pixelFormat);
                    
                    // Try GetData first, then ReadMipDataFromFiles (by positional index m,
                    // since the per-mip DataResourceIndex is unreliable for MR textures)
                    byte[] tryData = tryMip.GetData();
                    if (tryData == null || tryData.Length < tryExpected)
                        tryData = ReadMipDataFromFiles(asset, tryMip, uassetPath, m);
                    if (tryData == null || tryData.Length < tryExpected)
                        continue;

                    fallbackMip = m;
                    // Slice to exactly this mip's size so we never decode trailing/foreign bytes
                    fallbackData = tryData.Length > tryExpected ? tryData[..tryExpected] : tryData;
                    break;
                }
                
                if (fallbackMip >= 0 && fallbackData != null)
                {
                    if (fallbackMip != mipIndex)
                        Console.WriteLine($"  Mip[{mipIndex}] has no local data. Falling back to mip[{fallbackMip}].");
                    mip = platformData.Mips[fallbackMip];
                    pixelData = fallbackData;
                    mipWidth = mip.SizeX > 0 ? mip.SizeX : sizeX >> fallbackMip;
                    mipHeight = mip.SizeY > 0 ? mip.SizeY : sizeY >> fallbackMip;
                    mipIndex = fallbackMip;
                }
                else
                {
                    result.ErrorMessage = "No pixel data found in any mip. The largest mips may be stored in IoStore BulkData chunks not available locally.";
                    return result;
                }
            }
            
            // Validate data size matches expected dimensions
            int expectedSize = CalculateDataSize(mipWidth, mipHeight, pixelFormat);
            if (pixelData.Length != expectedSize && pixelData.Length > expectedSize)
            {
                // Data may contain multiple mips concatenated - truncate to expected size
                Console.WriteLine($"  Note: data ({pixelData.Length}) > expected ({expectedSize}), trimming to mip size");
                byte[] trimmed = new byte[expectedSize];
                Array.Copy(pixelData, 0, trimmed, 0, expectedSize);
                pixelData = trimmed;
            }
            
            Console.WriteLine($"  Mip[{mipIndex}]: {mipWidth}x{mipHeight}, {pixelData.Length} bytes");
            
            // Decode the pixel data
            Image<Rgba32> image;
            
            var compressionFormat = GetBCnCompressionFormat(pixelFormat);
            if (compressionFormat.HasValue)
            {
                // Block-compressed format - decode with BCnEncoder
                var decoder = new BcDecoder();
                image = decoder.DecodeRawToImageRgba32(pixelData, mipWidth, mipHeight, compressionFormat.Value);
                Console.WriteLine($"  Decoded {pixelFormat} -> RGBA32");
            }
            else if (pixelFormat == "PF_B8G8R8A8")
            {
                // Uncompressed BGRA8 - convert to RGBA
                image = new Image<Rgba32>(mipWidth, mipHeight);
                int pixelCount = mipWidth * mipHeight;
                for (int i = 0; i < pixelCount && i * 4 + 3 < pixelData.Length; i++)
                {
                    byte b = pixelData[i * 4 + 0];
                    byte g = pixelData[i * 4 + 1];
                    byte r = pixelData[i * 4 + 2];
                    byte a = pixelData[i * 4 + 3];
                    image[i % mipWidth, i / mipWidth] = new Rgba32(r, g, b, a);
                }
                Console.WriteLine($"  Converted BGRA8 -> RGBA32");
            }
            else if (pixelFormat == "PF_R8G8B8A8")
            {
                // Uncompressed RGBA8
                image = new Image<Rgba32>(mipWidth, mipHeight);
                int pixelCount = mipWidth * mipHeight;
                for (int i = 0; i < pixelCount && i * 4 + 3 < pixelData.Length; i++)
                {
                    byte r = pixelData[i * 4 + 0];
                    byte g = pixelData[i * 4 + 1];
                    byte b = pixelData[i * 4 + 2];
                    byte a = pixelData[i * 4 + 3];
                    image[i % mipWidth, i / mipWidth] = new Rgba32(r, g, b, a);
                }
                Console.WriteLine($"  Converted RGBA8 -> RGBA32");
            }
            else if (pixelFormat == "PF_G8")
            {
                // Single channel grayscale
                image = new Image<Rgba32>(mipWidth, mipHeight);
                int pixelCount = mipWidth * mipHeight;
                for (int i = 0; i < pixelCount && i < pixelData.Length; i++)
                {
                    byte v = pixelData[i];
                    image[i % mipWidth, i / mipWidth] = new Rgba32(v, v, v, 255);
                }
                Console.WriteLine($"  Converted G8 -> RGBA32");
            }
            else
            {
                result.ErrorMessage = $"Unsupported pixel format: {pixelFormat}";
                return result;
            }
            
            // Output path missing → caller wants PNG bytes in memory (UI/preview flow).
            // We still force PNG in that branch because DDS/TGA/BMP wouldn't feed a
            // generic Avalonia/SKImage consumer without extra plumbing.
            if (string.IsNullOrEmpty(outputPath))
            {
                using var ms = new MemoryStream();
                image.SaveAsPng(ms);
                result.PngBytes = ms.ToArray();
            }
            else
            {
                // Ensure output directory exists
                string outputDir = Path.GetDirectoryName(outputPath) ?? ".";
                if (!Directory.Exists(outputDir))
                    Directory.CreateDirectory(outputDir);

                // Save in requested format
                switch (outputFormat)
                {
                    case TextureOutputFormat.PNG:
                        if (!outputPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                            outputPath = Path.ChangeExtension(outputPath, ".png");
                        image.SaveAsPng(outputPath);
                        break;

                    case TextureOutputFormat.BMP:
                        if (!outputPath.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase))
                            outputPath = Path.ChangeExtension(outputPath, ".bmp");
                        image.SaveAsBmp(outputPath);
                        break;

                    case TextureOutputFormat.TGA:
                        if (!outputPath.EndsWith(".tga", StringComparison.OrdinalIgnoreCase))
                            outputPath = Path.ChangeExtension(outputPath, ".tga");
                        image.SaveAsTga(outputPath);
                        break;

                    case TextureOutputFormat.DDS:
                        if (!outputPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
                            outputPath = Path.ChangeExtension(outputPath, ".dds");
                        // Write raw DDS with the original compressed data (no re-encoding)
                        WriteDdsFile(outputPath, mipWidth, mipHeight, pixelFormat, pixelData);
                        break;
                }

                Console.WriteLine($"  Saved: {outputPath}");
                result.OutputPath = outputPath;
            }

            result.Success = true;
            result.Width = mipWidth;
            result.Height = mipHeight;
            result.MipCount = platformData.Mips.Count;
            result.PixelFormat = pixelFormat;

            image.Dispose();
            return result;
        }
        catch (Exception ex)
        {
            result.ErrorMessage = $"Extraction failed: {ex.Message}\n{ex.StackTrace}";
            return result;
        }
    }
    
    /// <summary>
    /// Read mip pixel data from .ubulk or .uexp files using DataResource metadata.
    /// </summary>
    private static byte[] ReadMipDataFromFiles(UAsset asset, FTexture2DMipMap mip, string uassetPath, int dataResourceIndexOverride = -1)
    {
        var header = mip.BulkData?.Header;
        // The per-mip DataResourceIndex parsed from the .uexp is unreliable for MR textures
        // (only mip0 parses correctly; mips 1+ read dimension bytes as the index). The caller passes
        // the mip's positional index, which maps 1:1 to asset.DataResources. Prefer it when given.
        int drIndex = dataResourceIndexOverride >= 0 ? dataResourceIndexOverride : (header?.DataResourceIndex ?? -1);
        if (header == null && drIndex < 0) return Array.Empty<byte>();

        // Try DataResources approach (UE5.3+)
        if (drIndex >= 0 && asset.DataResources != null && drIndex < asset.DataResources.Count)
        {
            var dr = asset.DataResources[drIndex];
            int size = (int)dr.RawSize;
            if (size <= 0) return Array.Empty<byte>();

            // Route by the authoritative legacy bulk flags: MR sets dr.Flags=None and stores the real
            // intent in LegacyBulkDataFlags, so check ForceInlinePayload (.uexp) there too.
            const uint BULKDATA_ForceInlinePayload = 0x40;
            bool isInline = (dr.Flags & EObjectDataResourceFlags.Inline) != 0
                            || (dr.LegacyBulkDataFlags & BULKDATA_ForceInlinePayload) != 0;
            
            if (isInline)
            {
                // Read from .uexp at the DataResource's SerialOffset
                string uexpPath = Path.ChangeExtension(uassetPath, ".uexp");
                if (File.Exists(uexpPath))
                {
                    byte[] uexpBytes = File.ReadAllBytes(uexpPath);
                    long offset = dr.SerialOffset;
                    if (offset >= 0 && offset + size <= uexpBytes.Length)
                    {
                        byte[] data = new byte[size];
                        Array.Copy(uexpBytes, offset, data, 0, size);
                        Console.WriteLine($"  Read {size} bytes from .uexp DataResource[{drIndex}] at offset {offset}");
                        return data;
                    }
                }
            }
            else
            {
                // Try .ubulk, .uptnl (optional/high-res mips), and .m.ubulk
                string[] bulkExtensions = { ".ubulk", ".uptnl", ".m.ubulk" };
                foreach (string ext in bulkExtensions)
                {
                    string bulkPath = ext == ".m.ubulk" 
                        ? Path.ChangeExtension(uassetPath, ".m.ubulk")
                        : Path.ChangeExtension(uassetPath, ext);
                    if (!File.Exists(bulkPath)) continue;
                    
                    byte[] bulkBytes = File.ReadAllBytes(bulkPath);
                    long offset = dr.SerialOffset;
                    if (offset >= 0 && offset + size <= bulkBytes.Length)
                    {
                        byte[] data = new byte[size];
                        Array.Copy(bulkBytes, offset, data, 0, size);
                        Console.WriteLine($"  Read {size} bytes from {ext} DataResource[{drIndex}] at offset {offset}");
                        return data;
                    }
                    // If offset is out of range, file might contain just this mip's data
                    if (offset == 0 && bulkBytes.Length == size)
                    {
                        Console.WriteLine($"  Read {size} bytes from {ext} (entire file)");
                        return bulkBytes;
                    }
                }
                
                // No external bulk file found — fall back to .uexp
                // (zen-extracted assets may not set Inline flag even though data is in .uexp)
                string uexpFallback = Path.ChangeExtension(uassetPath, ".uexp");
                if (File.Exists(uexpFallback))
                {
                    byte[] uexpBytes = File.ReadAllBytes(uexpFallback);
                    long offset = dr.SerialOffset;
                    if (offset >= 0 && offset + size <= uexpBytes.Length)
                    {
                        byte[] data = new byte[size];
                        Array.Copy(uexpBytes, offset, data, 0, size);
                        Console.WriteLine($"  Read {size} bytes from .uexp fallback DataResource[{drIndex}] at offset {offset}");
                        return data;
                    }
                }
            }
        }
        
        // Fallback: try legacy bulk data header approach
        if (header != null && header.ElementCount > 0)
        {
            if (header.IsInSeparateFile)
            {
                string ubulkPath = Path.ChangeExtension(uassetPath, ".ubulk");
                if (File.Exists(ubulkPath))
                {
                    byte[] ubulkBytes = File.ReadAllBytes(ubulkPath);
                    long offset = header.OffsetInFile;
                    int size = (int)header.ElementCount;
                    if (offset >= 0 && offset + size <= ubulkBytes.Length)
                    {
                        byte[] data = new byte[size];
                        Array.Copy(ubulkBytes, offset, data, 0, size);
                        Console.WriteLine($"  Read {size} bytes from .ubulk at legacy offset {offset}");
                        return data;
                    }
                }
            }
        }
        
        return Array.Empty<byte>();
    }
    
    /// <summary>
    /// Map UE pixel format names to BCnEncoder CompressionFormat.
    /// </summary>
    private static CompressionFormat? GetBCnCompressionFormat(string pixelFormat)
    {
        return pixelFormat switch
        {
            "PF_DXT1" => CompressionFormat.Bc1,
            "PF_DXT3" => CompressionFormat.Bc2,
            "PF_DXT5" => CompressionFormat.Bc3,
            "PF_BC4" => CompressionFormat.Bc4,
            "PF_BC5" => CompressionFormat.Bc5,
            "PF_BC7" => CompressionFormat.Bc7,
            "PF_BC6H" => CompressionFormat.Bc6U,
            _ => null
        };
    }
    
    /// <summary>
    /// Write a DDS file with the raw compressed pixel data (no re-encoding needed).
    /// </summary>
    private static void WriteDdsFile(string path, int width, int height, string pixelFormat, byte[] data)
    {
        using var fs = new FileStream(path, FileMode.Create);
        using var bw = new BinaryWriter(fs);
        
        // DDS Magic
        bw.Write(0x20534444); // "DDS "
        
        // DDS_HEADER (124 bytes)
        bw.Write(124); // dwSize
        
        uint flags = 0x1 | 0x2 | 0x4 | 0x1000; // CAPS | HEIGHT | WIDTH | PIXELFORMAT
        if (IsBCFormat(pixelFormat))
            flags |= 0x80000; // LINEARSIZE
        else
            flags |= 0x8; // PITCH
        bw.Write(flags); // dwFlags
        
        bw.Write(height); // dwHeight
        bw.Write(width); // dwWidth
        
        // dwPitchOrLinearSize
        int linearSize = CalculateDataSize(width, height, pixelFormat);
        bw.Write(linearSize);
        
        bw.Write(0); // dwDepth
        bw.Write(1); // dwMipMapCount
        
        // dwReserved1[11]
        for (int i = 0; i < 11; i++) bw.Write(0);
        
        // DDS_PIXELFORMAT (32 bytes)
        bw.Write(32); // dwSize
        
        if (pixelFormat == "PF_BC7" || pixelFormat == "PF_BC6H" || pixelFormat == "PF_BC5" || pixelFormat == "PF_BC4")
        {
            // Use DX10 extended header for BC4/5/6/7
            bw.Write(0x4); // dwFlags = FOURCC
            bw.Write(0x30315844); // dwFourCC = "DX10"
            bw.Write(0); // dwRGBBitCount
            bw.Write((uint)0); // dwRBitMask
            bw.Write((uint)0); // dwGBitMask
            bw.Write((uint)0); // dwBBitMask
            bw.Write((uint)0); // dwABitMask
        }
        else if (pixelFormat == "PF_DXT1")
        {
            bw.Write(0x4); // dwFlags = FOURCC
            bw.Write(0x31545844); // dwFourCC = "DXT1"
            bw.Write(0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0);
        }
        else if (pixelFormat == "PF_DXT3")
        {
            bw.Write(0x4); // dwFlags = FOURCC
            bw.Write(0x33545844); // dwFourCC = "DXT3"
            bw.Write(0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0);
        }
        else if (pixelFormat == "PF_DXT5")
        {
            bw.Write(0x4); // dwFlags = FOURCC
            bw.Write(0x35545844); // dwFourCC = "DXT5"
            bw.Write(0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0);
        }
        else if (pixelFormat == "PF_B8G8R8A8" || pixelFormat == "PF_R8G8B8A8")
        {
            bw.Write(0x41); // dwFlags = RGBA
            bw.Write(0); // dwFourCC
            bw.Write(32); // dwRGBBitCount
            if (pixelFormat == "PF_B8G8R8A8")
            {
                bw.Write((uint)0x00FF0000); // R
                bw.Write((uint)0x0000FF00); // G
                bw.Write((uint)0x000000FF); // B
                bw.Write((uint)0xFF000000); // A
            }
            else
            {
                bw.Write((uint)0x000000FF); // R
                bw.Write((uint)0x0000FF00); // G
                bw.Write((uint)0x00FF0000); // B
                bw.Write((uint)0xFF000000); // A
            }
        }
        else
        {
            // Generic fallback
            bw.Write(0x4); // FOURCC
            bw.Write(0); // unknown
            bw.Write(0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0); bw.Write((uint)0);
        }
        
        // dwCaps
        bw.Write(0x1000); // TEXTURE
        bw.Write(0); // dwCaps2
        bw.Write(0); // dwCaps3
        bw.Write(0); // dwCaps4
        bw.Write(0); // dwReserved2
        
        // DX10 extended header for BC4/5/6/7
        if (pixelFormat == "PF_BC7" || pixelFormat == "PF_BC6H" || pixelFormat == "PF_BC5" || pixelFormat == "PF_BC4")
        {
            uint dxgiFormat = pixelFormat switch
            {
                "PF_BC4" => 80,   // DXGI_FORMAT_BC4_UNORM
                "PF_BC5" => 83,   // DXGI_FORMAT_BC5_UNORM
                "PF_BC6H" => 95,  // DXGI_FORMAT_BC6H_UF16
                "PF_BC7" => 98,   // DXGI_FORMAT_BC7_UNORM
                _ => 0
            };
            bw.Write(dxgiFormat); // dxgiFormat
            bw.Write(3); // resourceDimension = D3D10_RESOURCE_DIMENSION_TEXTURE2D
            bw.Write((uint)0); // miscFlag
            bw.Write(1); // arraySize
            bw.Write((uint)0); // miscFlags2
        }
        
        // Write the raw pixel data
        bw.Write(data);
    }
    
    private static bool IsBCFormat(string pixelFormat)
    {
        return pixelFormat switch
        {
            "PF_DXT1" or "PF_DXT3" or "PF_DXT5" or
            "PF_BC4" or "PF_BC5" or "PF_BC6H" or "PF_BC7" => true,
            _ => false
        };
    }
    
    private static int CalculateDataSize(int width, int height, string pixelFormat)
    {
        int blockSize = pixelFormat switch
        {
            "PF_DXT1" => 8,
            "PF_BC4" => 8,
            "PF_DXT3" => 16,
            "PF_DXT5" => 16,
            "PF_BC5" => 16,
            "PF_BC6H" => 16,
            "PF_BC7" => 16,
            _ => 0
        };
        
        if (blockSize > 0)
        {
            int blocksX = Math.Max(1, (width + 3) / 4);
            int blocksY = Math.Max(1, (height + 3) / 4);
            return blocksX * blocksY * blockSize;
        }
        
        // Uncompressed
        return pixelFormat switch
        {
            "PF_B8G8R8A8" or "PF_R8G8B8A8" => width * height * 4,
            "PF_G8" => width * height,
            _ => width * height * 4
        };
    }
    
    /// <summary>
    /// Parse output format from string.
    /// </summary>
    public static TextureOutputFormat ParseOutputFormat(string formatStr)
    {
        return formatStr.ToUpperInvariant() switch
        {
            "PNG" => TextureOutputFormat.PNG,
            "TGA" => TextureOutputFormat.TGA,
            "DDS" => TextureOutputFormat.DDS,
            "BMP" => TextureOutputFormat.BMP,
            _ => TextureOutputFormat.PNG
        };
    }
}
