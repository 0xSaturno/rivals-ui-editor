using System;
using System.IO;
using System.Runtime.InteropServices;
using RivalsUIEditor.Core.Models;
using SkiaSharp;

namespace RivalsUIEditor.Core.Editing;

/// <summary>
/// Full animated GIF decoder using SkiaSharp's native SKCodec.
/// Properly composites delta frames &amp; disposal methods (Keep / RestoreBackground / RestorePrevious)
/// into clean RGBA8888 unpremultiplied frames with accurate per-frame durations.
/// </summary>
public static class GifDecoder
{
    public static GifSourceAsset DecodeFile(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("GIF file not found.", filePath);
        byte[] bytes = File.ReadAllBytes(filePath);
        return Decode(bytes, Path.GetFileName(filePath));
    }

    public static GifSourceAsset Decode(byte[] gifBytes, string fileName = "clip.gif", string? forcedId = null)
    {
        if (gifBytes == null || gifBytes.Length == 0)
            throw new InvalidDataException("GIF byte buffer is empty.");

        using var data = SKData.CreateCopy(gifBytes);
        using var codec = SKCodec.Create(data)
            ?? throw new InvalidDataException($"Could not decode '{fileName}' as a valid GIF/image.");

        int w = codec.Info.Width;
        int h = codec.Info.Height;
        if (w <= 0 || h <= 0)
            throw new InvalidDataException($"Invalid GIF dimensions ({w}x{h}) in '{fileName}'.");

        var asset = new GifSourceAsset
        {
            Id = string.IsNullOrWhiteSpace(forcedId) ? Guid.NewGuid().ToString("N")[..10] : forcedId,
            FileName = string.IsNullOrWhiteSpace(fileName) ? "clip.gif" : fileName,
            RawGifBytes = (byte[])gifBytes.Clone(),
            Width = w,
            Height = h
        };

        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        int byteLen = w * h * 4;
        int frameCount = Math.Max(1, codec.FrameCount);
        var frameInfos = codec.FrameInfo;

        // SKCodec resolves RequiredFrame dependencies internally when we pass PriorFrame,
        // so we keep decoded frame buffers in an array for exact disposal & delta compositing.
        var decodedFrames = new byte[frameCount][];
        float cursorSec = 0f;

        using var workBmp = new SKBitmap(info);
        for (int i = 0; i < frameCount; i++)
        {
            var opts = new SKCodecOptions(i);
            int required = (frameInfos != null && i < frameInfos.Length) ? frameInfos[i].RequiredFrame : -1;

            if (required >= 0 && required < i && decodedFrames[required] != null)
            {
                Marshal.Copy(decodedFrames[required], 0, workBmp.GetPixels(), byteLen);
                opts = new SKCodecOptions(i, required);
            }
            else
            {
                workBmp.Erase(SKColors.Transparent);
            }

            var res = codec.GetPixels(info, workBmp.GetPixels(), opts);
            if (res != SKCodecResult.Success && res != SKCodecResult.IncompleteInput)
            {
                // Fallback decode without PriorFrame if codec rejected required frame
                workBmp.Erase(SKColors.Transparent);
                codec.GetPixels(info, workBmp.GetPixels(), new SKCodecOptions(i));
            }

            var rgba = new byte[byteLen];
            Marshal.Copy(workBmp.GetPixels(), rgba, 0, byteLen);
            decodedFrames[i] = rgba;

            int durMs = (frameInfos != null && i < frameInfos.Length) ? frameInfos[i].Duration : 100;
            // Match browser / Premiere standard: 0ms or <=10ms GIF delays default to 100ms (10 FPS)
            if (durMs <= 10) durMs = 100;
            float durSec = durMs / 1000f;

            asset.Frames.Add(new GifDecodedFrame
            {
                RgbaBytes = rgba,
                Width = w,
                Height = h,
                StartTimeSec = cursorSec,
                DurationSec = durSec
            });
            cursorSec += durSec;
        }

        asset.TotalDurationSec = MathF.Max(0.05f, cursorSec);
        return asset;
    }

    /// <summary>
    /// Creates a minimal valid animated GIF in memory (useful for unit tests &amp; synthetic validation).
    /// </summary>
    public static byte[] CreateTestGifBytes(int width, int height, int frameCount, int delayCentiseconds = 10)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // GIF89a Header
        bw.Write("GIF89a"u8.ToArray());
        bw.Write((ushort)width);
        bw.Write((ushort)height);
        // Global Color Table Flag (1), Color Res (7), Sort (0), Size of GCT (1 -> 4 colors)
        bw.Write((byte)0xF1);
        bw.Write((byte)0); // bg color index
        bw.Write((byte)0); // pixel aspect ratio

        // 4-color Global Color Table: Black, Cyan, Amber, Magenta
        bw.Write(new byte[]
        {
            16, 20, 30,
            56, 189, 248,
            251, 191, 36,
            232, 121, 249
        });

        // Netscape 2.0 Looping Application Extension
        bw.Write(new byte[] { 0x21, 0xFF, 0x0B });
        bw.Write("NETSCAPE2.0"u8.ToArray());
        bw.Write(new byte[] { 0x03, 0x01, 0x00, 0x00, 0x00 });

        int pixelCount = width * height;
        for (int f = 0; f < frameCount; f++)
        {
            // Graphic Control Extension
            bw.Write(new byte[] { 0x21, 0xF9, 0x04, 0x04 });
            bw.Write((ushort)Math.Max(2, delayCentiseconds));
            bw.Write((byte)0); // transparent index unused
            bw.Write((byte)0);

            // Image Descriptor
            bw.Write((byte)0x2C);
            bw.Write((ushort)0);
            bw.Write((ushort)0);
            bw.Write((ushort)width);
            bw.Write((ushort)height);
            bw.Write((byte)0); // no local color table

            // Uncompressed LZW stream (minCodeSize = 2 -> clear=4, eoi=5, 3-bit codes!)
            // Emit Clear every 2 pixels so code width stays 3 bits forever — ultra-simple & 100% spec-compliant!
            bw.Write((byte)2);
            var bitBytes = new System.Collections.Generic.List<byte>();
            int bitBuf = 0, bitCount = 0;
            void Emit3(int code)
            {
                bitBuf |= (code & 7) << bitCount;
                bitCount += 3;
                while (bitCount >= 8)
                {
                    bitBytes.Add((byte)(bitBuf & 0xFF));
                    bitBuf >>= 8;
                    bitCount -= 8;
                }
            }

            byte colorIdx = (byte)((f % 3) + 1);
            Emit3(4); // Clear
            for (int p = 0; p < pixelCount; p++)
            {
                if (p > 0 && (p % 2) == 0) Emit3(4); // Reset before table grows past 3-bit codes
                int px = p % width;
                byte idx = (px >= (f * 2) % width && px < ((f * 2) % width) + Math.Max(2, width / 4)) ? colorIdx : (byte)0;
                Emit3(idx);
            }
            Emit3(5); // EOI
            if (bitCount > 0) bitBytes.Add((byte)(bitBuf & 0xFF));

            // Write LZW sub-blocks (max 255 bytes each)
            int off = 0;
            while (off < bitBytes.Count)
            {
                int chunk = Math.Min(255, bitBytes.Count - off);
                bw.Write((byte)chunk);
                for (int k = 0; k < chunk; k++) bw.Write(bitBytes[off + k]);
                off += chunk;
            }
            bw.Write((byte)0); // Block terminator
        }

        bw.Write((byte)0x3B); // GIF Trailer
        return ms.ToArray();
    }
}
