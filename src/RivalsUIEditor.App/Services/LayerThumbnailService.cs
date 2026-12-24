using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using SkiaSharp;

namespace RivalsUIEditor.App.Services;

/// <summary>
/// Generates and caches crisp Photoshop-style upright thumbnails for Slots directly from
/// loaded AtlasPage RGBA buffers (or GIF media clips) with zero PNG encode/decode overhead.
/// </summary>
public sealed class LayerThumbnailService : IDisposable
{
    private const int ThumbSize = 48;

    private readonly Dictionary<(byte[] BytesRef, string Key), WriteableBitmap> _cache = new();
    private readonly Dictionary<byte[], SKImage> _pageImages = new();

    public void Clear()
    {
        foreach (var img in _pageImages.Values)
            img.Dispose();
        _pageImages.Clear();
        _cache.Clear();
    }

    public WriteableBitmap? GetSlotThumbnail(RigDocument doc, RigState rigState, SlotState slot)
    {
        // 1. GIF Media Clip slot: render first frame of the GIF source
        if (slot.MediaClipOwned)
        {
            var clip = doc.MediaClips.Find(c => c.SlotIndex == slot.Data.Index);
            var gifSrc = clip != null ? doc.FindGifSource(clip.SourceId) : null;
            if (gifSrc != null && gifSrc.Frames.Count > 0)
            {
                var f0 = gifSrc.Frames[0];
                if (f0.RgbaBytes.Length > 0 && f0.Width > 0 && f0.Height > 0)
                {
                    var key = (f0.RgbaBytes, $"gif:{gifSrc.Id}");
                    if (_cache.TryGetValue(key, out var cached))
                        return cached;
                    var bmp = RenderRawRgbaThumbnail(f0.RgbaBytes, f0.Width, f0.Height, pma: false);
                    if (bmp != null) _cache[key] = bmp;
                    return bmp;
                }
            }
        }

        // 2. Resolve best AtlasRegion for this slot (active -> setup -> first skin attachment)
        var region = ResolveBestRegionForSlot(doc, rigState, slot);
        if (region == null || doc.Atlas == null)
            return null;

        if (region.PageIndex < 0 || region.PageIndex >= doc.Atlas.Pages.Count)
            return null;

        var page = doc.Atlas.Pages[region.PageIndex];
        if (page.RgbaBytes == null || page.PhysicalWidth <= 0 || page.PhysicalHeight <= 0)
            return null;

        // Skip 1x1 blank placeholders
        if (region.Width <= 1 && region.Height <= 1 && region.OffsetX == 0 && region.OffsetY == 0)
            return null;

        var cacheKey = (page.RgbaBytes, $"{region.PageIndex}:{region.Name}:{region.X},{region.Y},{region.Width},{region.Height},{region.Degrees}");
        if (_cache.TryGetValue(cacheKey, out var existing))
            return existing;

        var pageImg = GetOrCreatePageImage(page);
        if (pageImg == null) return null;

        var created = RenderAtlasRegionThumbnail(pageImg, page, region);
        if (created != null)
            _cache[cacheKey] = created;
        return created;
    }

    public static AtlasRegion? ResolveBestRegionForSlot(RigDocument doc, RigState rigState, SlotState slot)
    {
        static AtlasRegion? FromAttachment(RigAttachment? att) => att switch
        {
            RegionAttachment ra => ra.Region,
            MeshAttachment ma => ma.Region,
            _ => null
        };

        var r = FromAttachment(slot.Attachment) ?? FromAttachment(slot.SetupAttachment);
        if (r != null) return r;

        var skin = rigState.ActiveSkin ?? doc.DefaultSkin;
        if (skin != null && skin.Attachments.TryGetValue(slot.Data.Index, out var map))
        {
            foreach (var att in map.Values)
            {
                r = FromAttachment(att);
                if (r != null) return r;
            }
        }

        if (doc.DefaultSkin != null && doc.DefaultSkin != skin &&
            doc.DefaultSkin.Attachments.TryGetValue(slot.Data.Index, out var defMap))
        {
            foreach (var att in defMap.Values)
            {
                r = FromAttachment(att);
                if (r != null) return r;
            }
        }

        return null;
    }

    private SKImage? GetOrCreatePageImage(AtlasPage page)
    {
        if (page.RgbaBytes == null) return null;
        if (_pageImages.TryGetValue(page.RgbaBytes, out var img))
            return img;

        var info = new SKImageInfo(
            page.PhysicalWidth,
            page.PhysicalHeight,
            SKColorType.Rgba8888,
            page.Pma ? SKAlphaType.Premul : SKAlphaType.Unpremul);
        using var data = SKData.CreateCopy(page.RgbaBytes);
        img = SKImage.FromPixels(info, data, info.RowBytes);
        if (img != null)
            _pageImages[page.RgbaBytes] = img;
        return img;
    }

    private static WriteableBitmap? RenderAtlasRegionThumbnail(SKImage pageImg, AtlasPage page, AtlasRegion region)
    {
        float cookX = page.DeclaredWidth > 0 ? (float)page.PhysicalWidth / page.DeclaredWidth : 1f;
        float cookY = page.DeclaredHeight > 0 ? (float)page.PhysicalHeight / page.DeclaredHeight : 1f;

        float srcX = Math.Clamp(region.X * cookX, 0f, page.PhysicalWidth - 1);
        float srcY = Math.Clamp(region.Y * cookY, 0f, page.PhysicalHeight - 1);
        float occW = Math.Max(1f, region.OccupiedAtlasWidth * cookX);
        float occH = Math.Max(1f, region.OccupiedAtlasHeight * cookY);
        float srcRight = Math.Clamp(srcX + occW, srcX + 1f, page.PhysicalWidth);
        float srcBottom = Math.Clamp(srcY + occH, srcY + 1f, page.PhysicalHeight);
        var srcRect = new SKRect(srcX, srcY, srcRight, srcBottom);

        // Upright logical aspect dimensions
        float logicalW = Math.Max(1f, region.Width);
        float logicalH = Math.Max(1f, region.Height);

        const float pad = 3f;
        float avail = ThumbSize - pad * 2f;
        float scale = MathF.Min(avail / logicalW, avail / logicalH);
        float drawW = Math.Max(1f, logicalW * scale);
        float drawH = Math.Max(1f, logicalH * scale);

        var info = new SKImageInfo(ThumbSize, ThumbSize, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface == null) return null;

        var canvas = surface.Canvas;
        DrawCheckerBackground(canvas, ThumbSize, ThumbSize);

        canvas.Save();
        canvas.Translate(ThumbSize * 0.5f, ThumbSize * 0.5f);

        // Match AtlasUnpacker.ExtractRegion rotation convention:
        // Degrees == 90 in Spine 4.0 atlas means stored 90° CCW -> rotate +90° CW to stand upright.
        SKRect localDst;
        switch (region.Degrees)
        {
            case 90:
                canvas.RotateDegrees(90f);
                localDst = new SKRect(-drawH * 0.5f, -drawW * 0.5f, drawH * 0.5f, drawW * 0.5f);
                break;
            case 180:
                canvas.RotateDegrees(180f);
                localDst = new SKRect(-drawW * 0.5f, -drawH * 0.5f, drawW * 0.5f, drawH * 0.5f);
                break;
            case 270:
                canvas.RotateDegrees(-90f);
                localDst = new SKRect(-drawH * 0.5f, -drawW * 0.5f, drawH * 0.5f, drawW * 0.5f);
                break;
            default:
                localDst = new SKRect(-drawW * 0.5f, -drawH * 0.5f, drawW * 0.5f, drawH * 0.5f);
                break;
        }

        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
        canvas.DrawImage(pageImg, srcRect, localDst, paint);
        canvas.Restore();

        return SurfaceToWriteableBitmap(surface, ThumbSize, ThumbSize);
    }

    private static WriteableBitmap? RenderRawRgbaThumbnail(byte[] rgba, int width, int height, bool pma)
    {
        var srcInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, pma ? SKAlphaType.Premul : SKAlphaType.Unpremul);
        using var data = SKData.CreateCopy(rgba);
        using var img = SKImage.FromPixels(srcInfo, data, srcInfo.RowBytes);
        if (img == null) return null;

        const float pad = 3f;
        float avail = ThumbSize - pad * 2f;
        float scale = MathF.Min(avail / width, avail / height);
        float drawW = Math.Max(1f, width * scale);
        float drawH = Math.Max(1f, height * scale);

        var info = new SKImageInfo(ThumbSize, ThumbSize, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface == null) return null;

        var canvas = surface.Canvas;
        DrawCheckerBackground(canvas, ThumbSize, ThumbSize);
        var dst = new SKRect(
            (ThumbSize - drawW) * 0.5f,
            (ThumbSize - drawH) * 0.5f,
            (ThumbSize + drawW) * 0.5f,
            (ThumbSize + drawH) * 0.5f);
        using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
        canvas.DrawImage(img, dst, paint);

        return SurfaceToWriteableBitmap(surface, ThumbSize, ThumbSize);
    }

    private static void DrawCheckerBackground(SKCanvas canvas, int w, int h)
    {
        canvas.Clear(ThemeColors.Neutral(20, 24, 34));
        using var light = new SKPaint { Color = ThemeColors.Neutral(31, 37, 52), Style = SKPaintStyle.Fill };
        const int cell = 6;
        for (int y = 0; y < h; y += cell)
        {
            for (int x = ((y / cell) & 1) * cell; x < w; x += cell * 2)
                canvas.DrawRect(x, y, cell, cell, light);
        }
    }

    private static WriteableBitmap SurfaceToWriteableBitmap(SKSurface surface, int w, int h)
    {
        var wb = new WriteableBitmap(
            new PixelSize(w, h),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        using var fb = wb.Lock();
        var dstInfo = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        surface.ReadPixels(dstInfo, fb.Address, fb.RowBytes, 0, 0);
        return wb;
    }

    public void Dispose() => Clear();
}
