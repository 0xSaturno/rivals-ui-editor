using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Models;
using SkiaSharp;

namespace RivalsUIEditor.Core.Runtime;

public sealed class RenderOptions
{
    public bool ShowImages { get; set; } = true;
    public bool ShowBones { get; set; } = false;
    public bool ShowMeshWireframe { get; set; } = false;
    public bool ShowClippingMasks { get; set; } = false;
    public bool ShowNameplateFrame { get; set; } = false;
    public bool ClipToNameplateCutout { get; set; } = false;
    public bool SilhouetteMode { get; set; } = false;
    public bool DisableConstraints { get; set; } = false;
    public bool FlipX { get; set; } = false;
    public bool UseClipping { get; set; } = true;
    public int SelectedBoneIndex { get; set; } = -1;
    public int SelectedSlotIndex { get; set; } = -1;
    public bool GhostingEnabled { get; set; } = false;
    public int GhostBeforeCount { get; set; } = 3;
    public int GhostAfterCount { get; set; } = 3;
    public int GhostStepFrames { get; set; } = 3;
    public bool GhostShowMotionArc { get; set; } = true;
}

public sealed class RenderMetrics
{
    public int VisibleSlots { get; set; }
    public int DrawCalls { get; set; }
    public int TotalVertices { get; set; }
    public int TotalTriangles { get; set; }
    public int ActiveMasks { get; set; }
    public int MaskTriangles { get; set; }
    public int ClippedTriangles { get; set; }
}

/// <summary>
/// High-performance batched SkiaSharp renderer for v4.0 skeletal rigs.
/// Uses GPU ClipPath for Polygon Masks and batches consecutive compatible slots
/// into minimal SKVertices draw calls for rock-solid VSync performance.
/// </summary>
public sealed class SkiaRigRenderer : IDisposable
{
    /// <summary>
    /// A picture plus half-size copies of it, each made the first time a layer is shown that small.
    /// Skia's own mipmaps can't do this: on the GPU they follow the canvas zoom and ignore a layer's own scale,
    /// so shrunk layers came out jagged, and forcing them on blurs layers that are only slightly shrunk.
    /// </summary>
    private sealed class ScaledPicture : IDisposable
    {
        private readonly List<(SKImage Image, SKShader Shader)> _copies = new();

        public ScaledPicture(SKImage image) => Add(image);

        private void Add(SKImage image) => _copies.Add((image, image.ToShader(
            SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, SKMatrix.CreateScale(1f / image.Width, 1f / image.Height))));

        /// <summary>How often to halve a picture so that it is drawn at 50-100% of its size.</summary>
        public static int HalvingsFor(float screenArea, float pictureArea) =>
            screenArea >= 1f && pictureArea > screenArea ? Math.Min(8, (int)(0.5f * MathF.Log2(pictureArea / screenArea))) : 0;

        /// <summary>Texture coordinates run 0..1, so they fit every copy.</summary>
        public SKShader Shader(int halvings)
        {
            while (_copies.Count <= halvings)
            {
                var last = _copies[^1].Image;
                using var half = new SKBitmap(new SKImageInfo(
                    Math.Max(1, last.Width / 2), Math.Max(1, last.Height / 2), SKColorType.Rgba8888, SKAlphaType.Premul));
                last.ScalePixels(half.PeekPixels(), SKFilterQuality.Medium); // averages the pixels, odd sizes too (Low skips some)
                half.SetImmutable(); // lets the image share the pixels instead of copying them
                Add(SKImage.FromBitmap(half));
            }
            return _copies[halvings].Shader;
        }

        public void Dispose()
        {
            foreach (var (image, shader) in _copies)
            {
                shader.Dispose();
                image.Dispose();
            }
        }
    }

    private sealed class PageGpuResource : IDisposable
    {
        public ScaledPicture Picture { get; }
        public int Width { get; }
        public int Height { get; }
        public byte[] SourceBytes { get; }
        public bool Pma { get; }

        public PageGpuResource(AtlasPage page)
        {
            Width = page.PhysicalWidth;
            Height = page.PhysicalHeight;
            Pma = page.Pma;
            var src = page.RgbaBytes!;
            SourceBytes = src;
            byte[] premul = new byte[src.Length];
            if (page.Pma)
            {
                Buffer.BlockCopy(src, 0, premul, 0, src.Length);
            }
            else
            {
                // Convert straight-alpha RGBA8888 to premultiplied RGBA8888 in parallel for fast texture upload
                int height = Height;
                int rowBytes = Width * 4;
                if (Width * height >= 131072)
                {
                    Parallel.For(0, height, y =>
                    {
                        int rowStart = y * rowBytes;
                        int rowEnd = rowStart + rowBytes;
                        for (int i = rowStart; i < rowEnd; i += 4)
                        {
                            byte a = src[i + 3];
                            if (a == 255)
                            {
                                premul[i] = src[i];
                                premul[i + 1] = src[i + 1];
                                premul[i + 2] = src[i + 2];
                                premul[i + 3] = 255;
                            }
                            else if (a != 0)
                            {
                                premul[i] = (byte)((src[i] * a + 127) / 255);
                                premul[i + 1] = (byte)((src[i + 1] * a + 127) / 255);
                                premul[i + 2] = (byte)((src[i + 2] * a + 127) / 255);
                                premul[i + 3] = a;
                            }
                        }
                    });
                }
                else
                {
                    for (int i = 0; i < src.Length; i += 4)
                    {
                        byte a = src[i + 3];
                        if (a == 255)
                        {
                            premul[i] = src[i];
                            premul[i + 1] = src[i + 1];
                            premul[i + 2] = src[i + 2];
                            premul[i + 3] = 255;
                        }
                        else if (a != 0)
                        {
                            premul[i] = (byte)((src[i] * a + 127) / 255);
                            premul[i + 1] = (byte)((src[i + 1] * a + 127) / 255);
                            premul[i + 2] = (byte)((src[i + 2] * a + 127) / 255);
                            premul[i + 3] = a;
                        }
                    }
                }
            }

            var info = new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var skData = SKData.CreateCopy(premul);
            Picture = new ScaledPicture(SKImage.FromPixels(info, skData, info.RowBytes));
        }

        public void Dispose() => Picture.Dispose();
    }

    private readonly object _sync = new();
    private bool _disposed;
    private readonly Dictionary<int, PageGpuResource> _pageCache = new();
    private readonly Dictionary<(string SourceId, int FrameIndex), ScaledPicture> _mediaFrameCache = new();
    private AtlasDocument? _boundAtlas;

    // Reusable per-frame scratch buffers (zero steady-state GC churn)
    private float[] _worldVertsScratch = new float[2048];
    private readonly List<SKPoint> _batchPts = new(2048);
    private readonly List<SKPoint> _batchTexs = new(2048);
    private readonly List<SKColor> _batchColors = new(2048);
    private readonly List<ushort> _batchIndices = new(4096);
    private readonly List<(SKPoint A, SKPoint B)> _wireLines = new(1024);

    // Exact-size cached batch arrays for zero steady-state per-frame GC allocations
    private readonly Dictionary<int, SKPoint[]> _ptsPool = new();
    private readonly Dictionary<int, SKPoint[]> _texsPool = new();
    private readonly Dictionary<int, SKColor[]> _colorsPool = new();
    private readonly Dictionary<int, ushort[]> _idxPool = new();
    private readonly RenderMetrics _reusedMetrics = new();

    private readonly SKPaint _drawPaint = new() { IsAntialias = true, FilterQuality = SKFilterQuality.Low };
    private readonly SKPaint _wirePaint = new() { Style = SKPaintStyle.Stroke, Color = new SKColor(0, 230, 180, 170), IsAntialias = true };
    private readonly SKPaint _boneFillPaint = new() { Style = SKPaintStyle.Fill, IsAntialias = true };
    private readonly SKPaint _boneStrokePaint = new() { Style = SKPaintStyle.Stroke, IsAntialias = true };
    private readonly SKPath _scratchPath = new();

    private static readonly ushort[] QuadIndices = { 0, 1, 2, 0, 2, 3 };

    public void EnsureAtlasLoaded(AtlasDocument? atlas)
    {
        if (ReferenceEquals(_boundAtlas, atlas))
        {
            if (atlas == null) return;
            for (int i = 0; i < atlas.Pages.Count; i++)
            {
                var page = atlas.Pages[i];
                bool hasBytes = page.RgbaBytes != null && page.PhysicalWidth > 0 && page.PhysicalHeight > 0;
                bool hasCached = _pageCache.TryGetValue(i, out var cached);

                if (!hasBytes)
                {
                    if (hasCached)
                    {
                        cached!.Dispose();
                        _pageCache.Remove(i);
                    }
                    continue;
                }

                if (!hasCached ||
                    !ReferenceEquals(cached!.SourceBytes, page.RgbaBytes) ||
                    cached.Width != page.PhysicalWidth ||
                    cached.Height != page.PhysicalHeight ||
                    cached.Pma != page.Pma)
                {
                    cached?.Dispose();
                    _pageCache[i] = new PageGpuResource(page);
                }
            }
            if (_pageCache.Count > atlas.Pages.Count)
            {
                for (int i = atlas.Pages.Count; _pageCache.Remove(i, out var extra); i++)
                    extra.Dispose();
            }
            return;
        }

        ClearCache();
        _boundAtlas = atlas;
        if (atlas == null) return;

        for (int i = 0; i < atlas.Pages.Count; i++)
        {
            var page = atlas.Pages[i];
            if (page.RgbaBytes != null && page.PhysicalWidth > 0 && page.PhysicalHeight > 0)
                _pageCache[i] = new PageGpuResource(page);
        }
    }

    public RenderMetrics Render(
        SKCanvas canvas,
        RigState rig,
        float viewportWidth,
        float viewportHeight,
        float cameraX,
        float cameraY,
        float zoom,
        RenderOptions options)
    {
        lock (_sync)
        {
            var metrics = _reusedMetrics;
            metrics.VisibleSlots = 0;
            metrics.DrawCalls = 0;
            metrics.TotalVertices = 0;
            metrics.TotalTriangles = 0;
            metrics.ActiveMasks = 0;
            metrics.MaskTriangles = 0;
            metrics.ClippedTriangles = 0;
            if (_disposed) return metrics;
            EnsureAtlasLoaded(rig.Document.Atlas);

            canvas.Save();
            // Transform from right-handed Y-up rig space to screen space (origin at viewport center)
            canvas.Translate(viewportWidth * 0.5f + cameraX, viewportHeight * 0.5f + cameraY);
            canvas.Scale(options.FlipX ? -zoom : zoom, -zoom);

            // Compute visible world-space viewport rect for frustum + off-screen clip culling
            float invZoom = 1f / MathF.Max(0.001f, zoom);
            float halfW = viewportWidth * 0.5f;
            float halfH = viewportHeight * 0.5f;
            float wx0 = (-halfW - cameraX) * invZoom;
            float wx1 = (halfW - cameraX) * invZoom;
            if (options.FlipX) { wx0 = -wx0; wx1 = -wx1; }
            float viewMinX = MathF.Min(wx0, wx1);
            float viewMaxX = MathF.Max(wx0, wx1);
            float viewMinY = (-halfH + cameraY) * invZoom;
            float viewMaxY = (halfH + cameraY) * invZoom;

            if (options.ShowImages)
            {
                if (options.ClipToNameplateCutout)
                {
                    var poly = Editing.NameplateTemplateFactory.InGameCutoutPolygon;
                    using var cutoutClip = new SKPath();
                    cutoutClip.MoveTo(poly[0], poly[1]);
                    for (int i = 2; i < poly.Length; i += 2)
                        cutoutClip.LineTo(poly[i], poly[i + 1]);
                    cutoutClip.Close();

                    canvas.Save();
                    canvas.ClipPath(cutoutClip, SKClipOperation.Intersect, antialias: true);
                    DrawAttachmentsBatched(canvas, rig, options, metrics, zoom, viewMinX, viewMaxX, viewMinY, viewMaxY);
                    canvas.Restore();
                }
                else
                {
                    DrawAttachmentsBatched(canvas, rig, options, metrics, zoom, viewMinX, viewMaxX, viewMinY, viewMaxY);
                }
            }

            if (options.ShowClippingMasks)
                DrawClippingOverlays(canvas, rig, zoom);

            if (options.ShowNameplateFrame)
                DrawNameplateGuide(canvas, rig.Document.Header, zoom, options.FlipX);

            if (options.ShowBones)
                DrawBones(canvas, rig, options.SelectedBoneIndex, zoom, viewMinX, viewMaxX, viewMinY, viewMaxY);

            canvas.Restore();
            return metrics;
        }
    }

    /// <summary>
    /// Computes a clean world-space bounding box for framing the rig:
    /// 1. Prefers an outer card ClippingAttachment (EndSlotIndex == -1, substantial size) so inner eye/shine masks never hijack framing.
    /// 2. Otherwise frames opaque Normal-blend art (skipping 1x1 blank placeholders & faint/additive VFX scatter), falling back to all visible slots.
    /// 3. Falls back to RigHeader bounds if no visible geometry exists.
    /// </summary>
    public SKRect ComputeVisibleBounds(RigState rig)
    {
        // Pass 1: Look for an outer card ClippingAttachment (masks to end of draw order OR spans >= 5 slots with substantial size)
        // so tiny local masks (e.g., eye/pupil/visor shine masking 1-4 slots) never hijack framing.
        SKRect outerClipBounds = default;
        float bestOuterClipArea = 0f;
        var drawOrder = rig.DrawOrder;
        for (int i = 0; i < drawOrder.Length; i++)
        {
            var slot = drawOrder[i];
            if (!slot.Visible || !slot.Bone.Active) continue;
            if (slot.Attachment is ClippingAttachment clipAtt &&
                clipAtt.VertexData.WorldVerticesLength >= 6)
            {
                int maskedSpan;
                if (clipAtt.EndSlotIndex < 0)
                {
                    maskedSpan = drawOrder.Length - i - 1;
                }
                else
                {
                    int endDrawIdx = drawOrder.Length - 1;
                    for (int j = i + 1; j < drawOrder.Length; j++)
                    {
                        if (drawOrder[j].Data.Index == clipAtt.EndSlotIndex)
                        {
                            endDrawIdx = j;
                            break;
                        }
                    }
                    maskedSpan = endDrawIdx - i;
                }

                if (maskedSpan < 5 && clipAtt.EndSlotIndex >= 0) continue;

                int wLen = clipAtt.VertexData.WorldVerticesLength;
                EnsureScratch(wLen);
                RigEvaluator.ComputeWorldVertices(rig, clipAtt, slot, _worldVertsScratch.AsSpan(0, wLen));
                var r = ComputeSpanBounds(_worldVertsScratch.AsSpan(0, wLen));
                float area = r.Width * r.Height;
                if (area > bestOuterClipArea && r.Width >= 150f && r.Height >= 60f)
                {
                    bestOuterClipArea = area;
                    outerClipBounds = r;
                }
            }
        }
        if (bestOuterClipArea > 0f)
            return outerClipBounds;

        // Pass 2: Gather visible Normal-blend non-placeholder geometry (and track all visible geometry as fallback)
        float nMinX = float.PositiveInfinity, nMinY = float.PositiveInfinity;
        float nMaxX = float.NegativeInfinity, nMaxY = float.NegativeInfinity;
        float aMinX = float.PositiveInfinity, aMinY = float.PositiveInfinity;
        float aMaxX = float.NegativeInfinity, aMaxY = float.NegativeInfinity;

        bool clipActive = false;
        int clipEndSlot = -1;
        SKRect activeClipRect = default;

        foreach (var slot in rig.DrawOrder)
        {
            if (slot.Visible && slot.Bone.Active && slot.Attachment is ClippingAttachment ca && ca.VertexData.WorldVerticesLength >= 6)
            {
                // Official Spine 4.0 spec (SkeletonClipping.ClipStart): nested clipping attachments are ignored while a clip is active.
                if (!clipActive)
                {
                    int wLen = ca.VertexData.WorldVerticesLength;
                    EnsureScratch(wLen);
                    RigEvaluator.ComputeWorldVertices(rig, ca, slot, _worldVertsScratch.AsSpan(0, wLen));
                    activeClipRect = ComputeSpanBounds(_worldVertsScratch.AsSpan(0, wLen));
                    clipActive = true;
                    clipEndSlot = ca.EndSlotIndex;
                }
                if (clipActive && clipEndSlot == slot.Data.Index)
                {
                    clipActive = false;
                    clipEndSlot = -1;
                }
                continue;
            }

            if (slot.Visible && slot.Bone.Active && slot.Attachment != null && slot.Color.A > 0.02f)
            {
                SKRect slotRect = default;
                bool hasRect = false;

                if (slot.Attachment is RegionAttachment reg && reg.Region != null)
                {
                    // Skip 1x1 blank flipbook placeholders (e.g. "box", "xiantiao/0017")
                    if (reg.Region.Width > 2 || reg.Region.Height > 2)
                    {
                        EnsureScratch(8);
                        RigEvaluator.ComputeRegionWorldVertices(reg, slot.Bone, _worldVertsScratch.AsSpan(0, 8));
                        slotRect = ComputeSpanBounds(_worldVertsScratch.AsSpan(0, 8));
                        hasRect = true;
                    }
                }
                else if (slot.Attachment is MeshAttachment mesh && mesh.Region != null && mesh.VertexData.WorldVerticesLength >= 6)
                {
                    if (mesh.Region.Width > 2 || mesh.Region.Height > 2)
                    {
                        int wLen = mesh.VertexData.WorldVerticesLength;
                        EnsureScratch(wLen);
                        RigEvaluator.ComputeWorldVertices(rig, mesh, slot, _worldVertsScratch.AsSpan(0, wLen));
                        slotRect = ComputeSpanBounds(_worldVertsScratch.AsSpan(0, wLen));
                        hasRect = true;
                    }
                }

                if (hasRect && slotRect.Width > 0.5f && slotRect.Height > 0.5f)
                {
                    if (clipActive)
                    {
                        slotRect = SKRect.Intersect(slotRect, activeClipRect);
                        if (slotRect.IsEmpty) hasRect = false;
                    }
                }

                if (hasRect)
                {
                    if (slotRect.Left < aMinX) aMinX = slotRect.Left;
                    if (slotRect.Right > aMaxX) aMaxX = slotRect.Right;
                    if (slotRect.Top < aMinY) aMinY = slotRect.Top;
                    if (slotRect.Bottom > aMaxY) aMaxY = slotRect.Bottom;

                    if (slot.Data.BlendMode == SlotBlendMode.Normal && slot.Color.A >= 0.2f)
                    {
                        if (slotRect.Left < nMinX) nMinX = slotRect.Left;
                        if (slotRect.Right > nMaxX) nMaxX = slotRect.Right;
                        if (slotRect.Top < nMinY) nMinY = slotRect.Top;
                        if (slotRect.Bottom > nMaxY) nMaxY = slotRect.Bottom;
                    }
                }
            }

            if (clipActive && clipEndSlot == slot.Data.Index)
            {
                clipActive = false;
                clipEndSlot = -1;
            }
        }

        if (float.IsFinite(nMinX) && nMaxX - nMinX >= 4f && nMaxY - nMinY >= 4f)
            return new SKRect(nMinX, nMinY, nMaxX, nMaxY);

        if (float.IsFinite(aMinX) && aMaxX - aMinX >= 4f && aMaxY - aMinY >= 4f)
            return new SKRect(aMinX, aMinY, aMaxX, aMaxY);

        var h = rig.Document.Header;
        float bw = h.Width > 10f ? h.Width : 2000f;
        float bh = h.Height > 10f ? h.Height : 1000f;
        float bx = h.Width > 10f ? h.X : -1000f;
        float by = h.Height > 10f ? h.Y : -500f;
        return new SKRect(bx, by, bx + bw, by + bh);
    }

    private static SKRect ComputeSpanBounds(ReadOnlySpan<float> xy)
    {
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        for (int i = 0; i + 1 < xy.Length; i += 2)
        {
            float x = xy[i], y = xy[i + 1];
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
        return new SKRect(minX, minY, maxX, maxY);
    }

    /// <summary>
    /// Renders an Explorer preview thumbnail with exact alpha-pixel bounding box detection,
    /// cropping out empty/transparent margins and centering the visible nameplate uniformly inside the card.
    /// Returns null if the rendered frame is completely empty (allowing caller to try another timestamp).
    /// </summary>
    public byte[]? RenderNormalizedThumbnailPng(
        RigState rig,
        int targetWidth,
        int targetHeight,
        SKColor backgroundColor,
        int paddingPx = 8,
        SKEncodedImageFormat format = SKEncodedImageFormat.Png,
        int quality = 90)
    {
        // Render into an offscreen transparent canvas with headroom so protruding elements don't clip
        int stageW = Math.Max(targetWidth * 2, 520);
        int stageH = Math.Max(targetHeight * 2, 260);
        var stageInfo = new SKImageInfo(stageW, stageH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var stageSurface = SKSurface.Create(stageInfo);
        var stageCanvas = stageSurface.Canvas;
        stageCanvas.Clear(SKColors.Transparent);

        var bounds = ComputeVisibleBounds(rig);
        float bw = MathF.Max(1f, bounds.Width);
        float bh = MathF.Max(1f, bounds.Height);
        float cx = (bounds.Left + bounds.Right) * 0.5f;
        float cy = (bounds.Top + bounds.Bottom) * 0.5f;

        // Leave generous 22% breathing room on stage so protruding character hair/arms aren't clipped before alpha crop
        float stageZoom = MathF.Min(stageW / bw, stageH / bh) * 0.78f;
        Render(stageCanvas, rig, stageW, stageH, -cx * stageZoom, cy * stageZoom, stageZoom, new RenderOptions());

        using var stageSnapshot = stageSurface.Snapshot();
        using var stageBitmap = SKBitmap.FromImage(stageSnapshot);
        if (stageBitmap == null) return null;

        // Scan rendered pixels to find exact tight non-transparent bounding box
        if (!TryFindTightAlphaBounds(stageBitmap, out var cropRect))
            return null;

        // Composite tightly-cropped content centered and uniformly fit into the target card size
        var outInfo = new SKImageInfo(targetWidth, targetHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var outSurface = SKSurface.Create(outInfo);
        var outCanvas = outSurface.Canvas;
        outCanvas.Clear(backgroundColor);

        float availW = MathF.Max(1f, targetWidth - paddingPx * 2f);
        float availH = MathF.Max(1f, targetHeight - paddingPx * 2f);
        float fitScale = MathF.Min(availW / cropRect.Width, availH / cropRect.Height);
        float drawW = cropRect.Width * fitScale;
        float drawH = cropRect.Height * fitScale;
        float destX = (targetWidth - drawW) * 0.5f;
        float destY = (targetHeight - drawH) * 0.5f;

        using var blitPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
        outCanvas.DrawImage(stageSnapshot, cropRect, new SKRect(destX, destY, destX + drawW, destY + drawH), blitPaint);

        using var outSnapshot = outSurface.Snapshot();
        using var encoded = outSnapshot.Encode(format, quality);
        return encoded.ToArray();
    }

    private static bool TryFindTightAlphaBounds(SKBitmap bmp, out SKRect cropRect)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        var pixels = bmp.GetPixelSpan();
        int stride = bmp.RowBytes;

        // First try alpha >= 24 (ignores faint 1-8% outer additive glow wisps that skew centering)
        if (ScanAlphaBounds(pixels, w, h, stride, minAlpha: 24, out cropRect))
            return true;

        // Fallback for very translucent VFX-only assets
        return ScanAlphaBounds(pixels, w, h, stride, minAlpha: 4, out cropRect);
    }

    private static bool ScanAlphaBounds(ReadOnlySpan<byte> pixels, int w, int h, int stride, byte minAlpha, out SKRect rect)
    {
        int minX = w, minY = h, maxX = -1, maxY = -1;
        int nonEmptyCount = 0;

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                int o = row + x * 4;
                byte a = pixels[o + 3];
                // Also count bright additive-only pixels (where RGB > 0 even if alpha is low)
                byte maxCh = Math.Max(a, Math.Max(pixels[o], Math.Max(pixels[o + 1], pixels[o + 2])));
                if (maxCh >= minAlpha)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    nonEmptyCount++;
                }
            }
        }

        if (maxX < minX || maxY < minY || nonEmptyCount < 16)
        {
            rect = default;
            return false;
        }

        // Expand by 1px safety halo clamped to stage bounds
        minX = Math.Max(0, minX - 1);
        minY = Math.Max(0, minY - 1);
        maxX = Math.Min(w - 1, maxX + 1);
        maxY = Math.Min(h - 1, maxY + 1);
        rect = new SKRect(minX, minY, maxX + 1, maxY + 1);
        return true;
    }

    /// <summary>
    /// Renders a rig to an offscreen RGBA PNG byte array (for thumbnails and visual export).
    /// </summary>
    public byte[] RenderToPng(
        RigState rig,
        int width,
        int height,
        RenderOptions? options = null,
        SKColor? backgroundColor = null,
        SKEncodedImageFormat format = SKEncodedImageFormat.Png,
        int quality = 92)
    {
        options ??= new RenderOptions();
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(backgroundColor ?? SKColors.Transparent);

        var bounds = ComputeVisibleBounds(rig);
        float bw = MathF.Max(1f, bounds.Width);
        float bh = MathF.Max(1f, bounds.Height);
        float cx = (bounds.Left + bounds.Right) * 0.5f;
        float cy = (bounds.Top + bounds.Bottom) * 0.5f;

        float zoom = MathF.Min(width / bw, height / bh) * 0.94f;
        float camX = -cx * zoom;
        float camY = cy * zoom;

        Render(canvas, rig, width, height, camX, camY, zoom, options);

        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(format, quality);
        return encoded.ToArray();
    }

    private void DrawAttachmentsBatched(
        SKCanvas canvas,
        RigState rig,
        RenderOptions options,
        RenderMetrics metrics,
        float zoom,
        float viewMinX,
        float viewMaxX,
        float viewMinY,
        float viewMaxY)
    {
        bool clipActive = false;
        bool clipCulledOut = false;
        int clipEndSlotIndex = -1;

        int batchPage = -1;
        int batchHalvings = 0;
        float pixelsPerUnit = PixelsPerSquareUnit(canvas);
        SlotBlendMode batchBlend = SlotBlendMode.Normal;
        _batchPts.Clear();
        _batchTexs.Clear();
        _batchColors.Clear();
        _batchIndices.Clear();
        _wireLines.Clear();

        void FlushBatch()
        {
            if (_batchIndices.Count == 0 || batchPage < 0) return;
            if (!_pageCache.TryGetValue(batchPage, out var pageRes))
            {
                _batchPts.Clear();
                _batchTexs.Clear();
                _batchColors.Clear();
                _batchIndices.Clear();
                return;
            }

            _drawPaint.Shader = pageRes.Picture.Shader(batchHalvings);
            _drawPaint.BlendMode = batchBlend switch
            {
                SlotBlendMode.Additive => SKBlendMode.Plus,
                SlotBlendMode.Multiply => SKBlendMode.Multiply,
                SlotBlendMode.Screen => SKBlendMode.Screen,
                _ => SKBlendMode.SrcOver
            };

            if (options.SilhouetteMode)
            {
                _drawPaint.ColorFilter = SKColorFilter.CreateBlendMode(new SKColor(235, 240, 255, 255), SKBlendMode.SrcIn);
            }
            else
            {
                _drawPaint.ColorFilter = null;
            }

            int vCount = _batchPts.Count;
            int iCount = _batchIndices.Count;
            var ptsArr = RentExact(_ptsPool, vCount);
            var texsArr = RentExact(_texsPool, vCount);
            var colorsArr = RentExact(_colorsPool, vCount);
            var idxArr = RentExact(_idxPool, iCount);

            CollectionsMarshal.AsSpan(_batchPts).CopyTo(ptsArr);
            CollectionsMarshal.AsSpan(_batchTexs).CopyTo(texsArr);
            CollectionsMarshal.AsSpan(_batchColors).CopyTo(colorsArr);
            CollectionsMarshal.AsSpan(_batchIndices).CopyTo(idxArr);

            using var skVerts = SKVertices.CreateCopy(
                SKVertexMode.Triangles,
                ptsArr,
                texsArr,
                colorsArr,
                idxArr);

            canvas.DrawVertices(skVerts, SKBlendMode.Modulate, _drawPaint);
            metrics.DrawCalls++;

            if (options.SilhouetteMode)
            {
                _drawPaint.ColorFilter?.Dispose();
                _drawPaint.ColorFilter = null;
            }

            _batchPts.Clear();
            _batchTexs.Clear();
            _batchColors.Clear();
            _batchIndices.Clear();
        }

        void EndClipIfNeeded(SlotState slot)
        {
            if ((clipActive || clipCulledOut) && clipEndSlotIndex == slot.Data.Index)
            {
                if (clipActive)
                {
                    FlushBatch();
                    canvas.Restore();
                    clipActive = false;
                }
                clipCulledOut = false;
                clipEndSlotIndex = -1;
            }
        }

        var drawOrder = rig.DrawOrder;
        for (int i = 0; i < drawOrder.Length; i++)
        {
            var slot = drawOrder[i];
            if (!slot.Visible || !slot.Bone.Active)
            {
                EndClipIfNeeded(slot);
                continue;
            }

            // Live non-destructive GIF media clip rendering (supports full clipping masks, bone transforms & blend modes!)
            if (slot.MediaClipOwned)
            {
                if (!clipCulledOut && slot.RuntimeMediaFrame is { } mf)
                {
                    FlushBatch();
                    DrawMediaFrameSlot(canvas, rig, slot, mf, options, metrics, viewMinX, viewMaxX, viewMinY, viewMaxY);
                }
                EndClipIfNeeded(slot);
                continue;
            }

            var att = slot.Attachment;
            if (att == null)
            {
                EndClipIfNeeded(slot);
                continue;
            }

            if (att is ClippingAttachment clipAtt)
            {
                // Official Spine 4.0 spec (SkeletonClipping.ClipStart): nested clipping attachments are ignored while a clip is active.
                if (options.UseClipping && !clipActive && !clipCulledOut)
                {
                    int wLen = clipAtt.VertexData.WorldVerticesLength;
                    if (wLen >= 6 && clipAtt.EndSlotIndex != slot.Data.Index)
                    {
                        FlushBatch();

                        EnsureScratch(wLen);
                        RigEvaluator.ComputeWorldVertices(rig, clipAtt, slot, _worldVertsScratch.AsSpan(0, wLen));

                        // Frustum-cull off-screen clipping masks completely (avoids GPU AA ClipPath stalls & skips all clipped slots!)
                        float cMinX = float.PositiveInfinity, cMinY = float.PositiveInfinity;
                        float cMaxX = float.NegativeInfinity, cMaxY = float.NegativeInfinity;
                        for (int k = 0; k < wLen; k += 2)
                        {
                            float vx = _worldVertsScratch[k], vy = _worldVertsScratch[k + 1];
                            if (vx < cMinX) cMinX = vx;
                            if (vx > cMaxX) cMaxX = vx;
                            if (vy < cMinY) cMinY = vy;
                            if (vy > cMaxY) cMaxY = vy;
                        }

                        if (cMaxX < viewMinX || cMinX > viewMaxX || cMaxY < viewMinY || cMinY > viewMaxY)
                        {
                            clipCulledOut = true;
                            clipEndSlotIndex = clipAtt.EndSlotIndex;
                            continue;
                        }

                        _scratchPath.Reset();
                        _scratchPath.MoveTo(_worldVertsScratch[0], _worldVertsScratch[1]);
                        for (int k = 2; k < wLen; k += 2)
                            _scratchPath.LineTo(_worldVertsScratch[k], _worldVertsScratch[k + 1]);
                        _scratchPath.Close();

                        canvas.Save();
                        canvas.ClipPath(_scratchPath, SKClipOperation.Intersect, antialias: true);
                        if (canvas.IsClipEmpty)
                        {
                            canvas.Restore();
                            clipCulledOut = true;
                            clipEndSlotIndex = clipAtt.EndSlotIndex;
                            continue;
                        }
                        clipActive = true;
                        clipEndSlotIndex = clipAtt.EndSlotIndex;
                        metrics.ActiveMasks++;
                        metrics.MaskTriangles += Math.Max(1, wLen / 2 - 2);
                    }
                }
                EndClipIfNeeded(slot);
                continue;
            }

            // If active clipping mask is completely off-screen, skip all slots clipped by it!
            if (clipCulledOut)
            {
                EndClipIfNeeded(slot);
                continue;
            }

            int pageIndex;
            int vertCount;
            float[] uvs;
            ushort[] indices;
            Color4 attColor;
            bool isMesh = false;

            if (att is RegionAttachment regionAtt)
            {
                if (regionAtt.Region == null) { EndClipIfNeeded(slot); continue; }
                pageIndex = regionAtt.Region.PageIndex;
                EnsureScratch(8);
                RigEvaluator.ComputeRegionWorldVertices(regionAtt, slot.Bone, _worldVertsScratch.AsSpan(0, 8));
                vertCount = 4;
                uvs = regionAtt.Uvs;
                indices = QuadIndices;
                attColor = regionAtt.Color;
            }
            else if (att is MeshAttachment meshAtt)
            {
                if (meshAtt.Region == null || meshAtt.Triangles.Length < 3) { EndClipIfNeeded(slot); continue; }
                pageIndex = meshAtt.Region.PageIndex;
                int wLen = meshAtt.VertexData.WorldVerticesLength;
                EnsureScratch(wLen);
                RigEvaluator.ComputeWorldVertices(rig, meshAtt, slot, _worldVertsScratch.AsSpan(0, wLen));
                vertCount = wLen / 2;
                uvs = meshAtt.Uvs;
                indices = meshAtt.Triangles;
                attColor = meshAtt.Color;
                isMesh = true;
            }
            else
            {
                EndClipIfNeeded(slot);
                continue;
            }

            float r = rig.Color.R * slot.Color.R * attColor.R;
            float g = rig.Color.G * slot.Color.G * attColor.G;
            float b = rig.Color.B * slot.Color.B * attColor.B;
            float a = rig.Color.A * slot.Color.A * attColor.A;
            if (a <= 0.001f)
            {
                EndClipIfNeeded(slot);
                continue;
            }

            // Frustum-cull individual off-screen slots so off-screen geometry builds 0 SKVertices / 0 GPU draw calls
            float sMinX = float.PositiveInfinity, sMinY = float.PositiveInfinity;
            float sMaxX = float.NegativeInfinity, sMaxY = float.NegativeInfinity;
            for (int k = 0; k < vertCount * 2; k += 2)
            {
                float vx = _worldVertsScratch[k], vy = _worldVertsScratch[k + 1];
                if (vx < sMinX) sMinX = vx;
                if (vx > sMaxX) sMaxX = vx;
                if (vy < sMinY) sMinY = vy;
                if (vy > sMaxY) sMaxY = vy;
            }
            if (sMaxX < viewMinX || sMinX > viewMaxX || sMaxY < viewMinY || sMinY > viewMaxY)
            {
                EndClipIfNeeded(slot);
                continue;
            }

            if (!_pageCache.TryGetValue(pageIndex, out var pageRes))
            {
                EndClipIfNeeded(slot);
                continue;
            }

            float texW = pageRes.Width;
            float texH = pageRes.Height;
            float layerArea = 0f, pictureArea = 0f; // both x2, only their ratio counts
            for (int t = 0; t + 2 < indices.Length; t += 3)
            {
                int i0 = indices[t] * 2, i1 = indices[t + 1] * 2, i2 = indices[t + 2] * 2;
                layerArea += TriangleArea2(_worldVertsScratch, i0, i1, i2);
                pictureArea += TriangleArea2(uvs, i0, i1, i2);
            }
            int halvings = ScaledPicture.HalvingsFor(layerArea * pixelsPerUnit, pictureArea * texW * texH);

            // Flush if batch state changed or ushort vertex index would overflow
            if (_batchIndices.Count > 0 &&
                (pageIndex != batchPage || halvings != batchHalvings || slot.Data.BlendMode != batchBlend || _batchPts.Count + vertCount > 65000))
            {
                FlushBatch();
            }

            batchPage = pageIndex;
            batchHalvings = halvings;
            batchBlend = slot.Data.BlendMode;

            ushort baseVertex = (ushort)_batchPts.Count;

            var vColor = new SKColor(
                (byte)Math.Clamp((int)(r * 255f + 0.5f), 0, 255),
                (byte)Math.Clamp((int)(g * 255f + 0.5f), 0, 255),
                (byte)Math.Clamp((int)(b * 255f + 0.5f), 0, 255),
                (byte)Math.Clamp((int)(a * 255f + 0.5f), 0, 255));

            for (int k = 0; k < vertCount; k++)
            {
                _batchPts.Add(new SKPoint(_worldVertsScratch[k * 2], _worldVertsScratch[k * 2 + 1]));
                _batchTexs.Add(new SKPoint(uvs[k * 2], uvs[k * 2 + 1]));
                _batchColors.Add(vColor);
            }

            for (int t = 0; t < indices.Length; t++)
                _batchIndices.Add((ushort)(baseVertex + indices[t]));

            metrics.VisibleSlots++;
            metrics.TotalVertices += vertCount;
            metrics.TotalTriangles += indices.Length / 3;
            if (clipActive) metrics.ClippedTriangles += indices.Length / 3;

            if (options.ShowMeshWireframe && isMesh)
            {
                for (int t = 0; t + 2 < indices.Length; t += 3)
                {
                    var p0 = _batchPts[baseVertex + indices[t]];
                    var p1 = _batchPts[baseVertex + indices[t + 1]];
                    var p2 = _batchPts[baseVertex + indices[t + 2]];
                    _wireLines.Add((p0, p1));
                    _wireLines.Add((p1, p2));
                    _wireLines.Add((p2, p0));
                }
            }

            EndClipIfNeeded(slot);
        }

        FlushBatch();

        if (clipActive)
        {
            canvas.Restore();
            clipActive = false;
        }

        if (options.ShowMeshWireframe && _wireLines.Count > 0)
        {
            _wirePaint.StrokeWidth = 1f / MathF.Max(0.05f, zoom);
            foreach (var (pA, pB) in _wireLines)
                canvas.DrawLine(pA, pB, _wirePaint);
        }
    }

    private static float PixelsPerSquareUnit(SKCanvas canvas)
    {
        var m = canvas.TotalMatrix;
        return MathF.Abs(m.ScaleX * m.ScaleY - m.SkewX * m.SkewY);
    }

    private static float TriangleArea2(float[] xy, int a, int b, int c) =>
        MathF.Abs((xy[b] - xy[a]) * (xy[c + 1] - xy[a + 1]) - (xy[c] - xy[a]) * (xy[b + 1] - xy[a + 1]));

    private void DrawNameplateGuide(SKCanvas canvas, RigHeader header, float zoom, bool flipX)
    {
        float invZ = 1f / MathF.Max(0.05f, zoom);

        // 1. Subtle outer UE 2000x1000 Spine widget anchor bounds ('box' pins) + world origin crosshair
        float ux = Editing.NameplateTemplateFactory.UeCanvasX;
        float uy = Editing.NameplateTemplateFactory.UeCanvasY;
        float uw = Editing.NameplateTemplateFactory.UeCanvasWidth;
        float uh = Editing.NameplateTemplateFactory.UeCanvasHeight;

        using var outerPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(148, 163, 184, 52),
            StrokeWidth = 1f * invZ,
            PathEffect = SKPathEffect.CreateDash(new[] { 10f * invZ, 8f * invZ }, 0),
            IsAntialias = true
        };
        canvas.DrawRect(ux, uy, uw, uh, outerPaint);

        using var axisPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(255, 255, 255, 36),
            StrokeWidth = 1f * invZ
        };
        canvas.DrawLine(ux, 0, ux + uw, 0, axisPaint);
        canvas.DrawLine(0, uy, 0, uy + uh, axisPaint);

        // 2. Canonical Safe Frame Guide anchored to SP_AnimSpine_0000305_VX (848.103 x 192.147)
        float sx = Editing.NameplateTemplateFactory.SafeFrameX;
        float sy = Editing.NameplateTemplateFactory.SafeFrameY;
        float sw = Editing.NameplateTemplateFactory.SafeFrameWidth;
        float sh = Editing.NameplateTemplateFactory.SafeFrameHeight;

        using var safePaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(251, 191, 36, 200),
            StrokeWidth = 1.5f * invZ,
            PathEffect = SKPathEffect.CreateDash(new[] { 8f * invZ, 5f * invZ }, 0),
            IsAntialias = true
        };
        canvas.DrawRect(sx, sy, sw, sh, safePaint);

        // Crisp corner brackets on the Safe Frame
        float tick = 14f * invZ;
        using var bracketPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(251, 191, 36, 240),
            StrokeWidth = 2.2f * invZ,
            IsAntialias = true
        };
        // BL
        canvas.DrawLine(sx, sy, sx + tick, sy, bracketPaint);
        canvas.DrawLine(sx, sy, sx, sy + tick, bracketPaint);
        // BR
        canvas.DrawLine(sx + sw, sy, sx + sw - tick, sy, bracketPaint);
        canvas.DrawLine(sx + sw, sy, sx + sw, sy + tick, bracketPaint);
        // TL
        canvas.DrawLine(sx, sy + sh, sx + tick, sy + sh, bracketPaint);
        canvas.DrawLine(sx, sy + sh, sx, sy + sh - tick, bracketPaint);
        // TR
        canvas.DrawLine(sx + sw, sy + sh, sx + sw - tick, sy + sh, bracketPaint);
        canvas.DrawLine(sx + sw, sy + sh, sx + sw, sy + sh - tick, bracketPaint);

        // 3. Exact In-Game Slanted Nameplate Cutout Polygon from SP_AnimSpine_0000305_VX
        var poly = Editing.NameplateTemplateFactory.InGameCutoutPolygon;
        using var cutoutPath = new SKPath();
        cutoutPath.MoveTo(poly[0], poly[1]);
        for (int i = 2; i < poly.Length; i += 2)
            cutoutPath.LineTo(poly[i], poly[i + 1]);
        cutoutPath.Close();

        using var cutoutStroke = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(56, 189, 248, 225),
            StrokeWidth = 1.8f * invZ,
            IsAntialias = true
        };
        canvas.DrawPath(cutoutPath, cutoutStroke);
    }

    private void DrawClippingOverlays(SKCanvas canvas, RigState rig, float zoom)
    {
        float invZ = 1f / MathF.Max(0.05f, zoom);
        using var stroke = new SKPaint
        {
            Style = SKPaintStyle.Stroke,
            Color = new SKColor(96, 165, 250, 220),
            StrokeWidth = 2f * invZ,
            PathEffect = SKPathEffect.CreateDash(new[] { 10f * invZ, 6f * invZ }, 0),
            IsAntialias = true
        };

        foreach (var slot in rig.DrawOrder)
        {
            if (slot.Attachment is not ClippingAttachment clipAtt) continue;
            int wLen = clipAtt.VertexData.WorldVerticesLength;
            if (wLen < 6) continue;
            EnsureScratch(wLen);
            RigEvaluator.ComputeWorldVertices(rig, clipAtt, slot, _worldVertsScratch.AsSpan(0, wLen));
            _scratchPath.Reset();
            _scratchPath.MoveTo(_worldVertsScratch[0], _worldVertsScratch[1]);
            for (int i = 2; i < wLen; i += 2)
                _scratchPath.LineTo(_worldVertsScratch[i], _worldVertsScratch[i + 1]);
            _scratchPath.Close();
            canvas.DrawPath(_scratchPath, stroke);
        }
    }

    private void DrawBones(
        SKCanvas canvas,
        RigState rig,
        int selectedBoneIndex,
        float zoom,
        float viewMinX,
        float viewMaxX,
        float viewMinY,
        float viewMaxY)
    {
        float invZ = 1f / MathF.Max(0.05f, zoom);
        float pad = 40f * invZ;
        float minX = viewMinX - pad, maxX = viewMaxX + pad;
        float minY = viewMinY - pad, maxY = viewMaxY + pad;
        _boneStrokePaint.StrokeWidth = 1.25f * invZ;

        foreach (var b in rig.Bones)
        {
            if (!b.Active) continue;
            float x0 = b.WorldX, y0 = b.WorldY;
            float bLen = b.Data.Length;
            float x1 = bLen > 0.5f ? x0 + bLen * b.A : x0;
            float y1 = bLen > 0.5f ? y0 + bLen * b.C : y0;
            if ((x0 < minX && x1 < minX) || (x0 > maxX && x1 > maxX) ||
                (y0 < minY && y1 < minY) || (y0 > maxY && y1 > maxY))
                continue;
            bool sel = b.Data.Index == selectedBoneIndex;
            var bc = b.Data.Color;
            var baseCol = sel
                ? new SKColor(255, 215, 64, 240)
                : new SKColor(
                    (byte)(bc.R * 255f),
                    (byte)(bc.G * 255f),
                    (byte)(bc.B * 255f),
                    200);

            float len = b.Data.Length;
            if (len > 0.5f)
            {
                b.LocalToWorld(len, 0, out float tx, out float ty);
                float dx = tx - b.WorldX;
                float dy = ty - b.WorldY;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                if (dist > 0.01f)
                {
                    float nx = -dy / dist;
                    float ny = dx / dist;
                    float w = MathF.Min(dist * 0.14f, 6f * invZ);
                    float mx = b.WorldX + dx * 0.18f;
                    float my = b.WorldY + dy * 0.18f;

                    _scratchPath.Reset();
                    _scratchPath.MoveTo(b.WorldX, b.WorldY);
                    _scratchPath.LineTo(mx + nx * w, my + ny * w);
                    _scratchPath.LineTo(tx, ty);
                    _scratchPath.LineTo(mx - nx * w, my - ny * w);
                    _scratchPath.Close();

                    _boneFillPaint.Color = baseCol.WithAlpha(90);
                    _boneStrokePaint.Color = baseCol;
                    canvas.DrawPath(_scratchPath, _boneFillPaint);
                    canvas.DrawPath(_scratchPath, _boneStrokePaint);
                }
            }
            else
            {
                float r = 4.5f * invZ;
                _boneFillPaint.Color = baseCol.WithAlpha(110);
                _boneStrokePaint.Color = baseCol;
                canvas.DrawCircle(b.WorldX, b.WorldY, r, _boneFillPaint);
                canvas.DrawCircle(b.WorldX, b.WorldY, r, _boneStrokePaint);
            }
        }
    }

    private void EnsureScratch(int needed)
    {
        if (_worldVertsScratch.Length < needed)
            _worldVertsScratch = new float[Math.Max(needed, _worldVertsScratch.Length * 2)];
    }

    private static T[] RentExact<T>(Dictionary<int, T[]> pool, int length)
    {
        if (pool.TryGetValue(length, out var arr)) return arr;
        if (pool.Count >= 64) pool.Clear();
        arr = new T[length];
        pool[length] = arr;
        return arr;
    }

    private RigState? _ghostRigScratch;
    private RigDocument? _ghostDocRef;

    /// <summary>
    /// Renders multi-frame onion-skin ghosts (warm coral-orange before, cool cyan-blue after)
    /// plus an optional motion trajectory arc for the selected bone (docs/04 §4.4).
    /// </summary>
    public void RenderGhosting(
        SKCanvas canvas,
        RigState mainRig,
        AnimationData? anim,
        float currentTime,
        float viewportWidth,
        float viewportHeight,
        float cameraX,
        float cameraY,
        float zoom,
        RenderOptions options)
    {
        lock (_sync)
        {
            if (_disposed || !options.GhostingEnabled || anim == null || anim.Duration <= 0.01f) return;

            var doc = mainRig.Document;
            EnsureAtlasLoaded(doc.Atlas);
            if (_ghostRigScratch == null || !ReferenceEquals(_ghostDocRef, doc) || _ghostRigScratch.Bones.Length != doc.Bones.Count || _ghostRigScratch.Slots.Length != doc.Slots.Count)
            {
                _ghostRigScratch = new RigState(doc);
                _ghostDocRef = doc;
            }
            var ghostRig = _ghostRigScratch;
            if (mainRig.ActiveSkin != null && !ReferenceEquals(ghostRig.ActiveSkin, mainRig.ActiveSkin))
                ghostRig.SetSkin(mainRig.ActiveSkin);

            float fps = doc.Header.Fps > 0 ? doc.Header.Fps : 30f;
            float stepSec = Math.Max(1, options.GhostStepFrames) / fps;
            float dur = anim.Duration;

            var ghostRenderOpts = new RenderOptions
            {
                ShowImages = true,
                ShowBones = false,
                ShowMeshWireframe = false,
                ShowClippingMasks = false,
                ShowNameplateFrame = false,
                UseClipping = options.UseClipping,
                DisableConstraints = options.DisableConstraints,
                SilhouetteMode = true,
                FlipX = options.FlipX
            };

            void DrawGhostAt(float sampleTime, SKColor tint)
            {
                float wrapped = sampleTime % dur;
                if (wrapped < 0f) wrapped += dur;
                ghostRig.SetToSetupPose();
                RigEvaluator.ApplyAnimation(ghostRig, anim, wrapped, loop: true);
                ghostRig.UpdateWorldTransform(disableConstraints: options.DisableConstraints);

                using var layerPaint = new SKPaint
                {
                    ColorFilter = SKColorFilter.CreateBlendMode(tint, SKBlendMode.SrcIn)
                };
                canvas.SaveLayer(layerPaint);
                Render(canvas, ghostRig, viewportWidth, viewportHeight, cameraX, cameraY, zoom, ghostRenderOpts);
                canvas.Restore();
            }

            int beforeN = Math.Clamp(options.GhostBeforeCount, 0, 8);
            int afterN = Math.Clamp(options.GhostAfterCount, 0, 8);

            for (int i = beforeN; i >= 1; i--)
            {
                byte alpha = (byte)Math.Clamp(115 - (i - 1) * 28, 25, 130);
                DrawGhostAt(currentTime - i * stepSec, new SKColor(255, 95, 55, alpha));
            }
            for (int i = afterN; i >= 1; i--)
            {
                byte alpha = (byte)Math.Clamp(115 - (i - 1) * 28, 25, 130);
                DrawGhostAt(currentTime + i * stepSec, new SKColor(55, 195, 255, alpha));
            }

            // Motion trajectory arc for selected bone
            if (options.GhostShowMotionArc && options.SelectedBoneIndex >= 0 && options.SelectedBoneIndex < ghostRig.Bones.Length)
            {
                int samples = Math.Max(12, (beforeN + afterN) * 3);
                float tStart = currentTime - Math.Max(1, beforeN) * stepSec;
                float tEnd = currentTime + Math.Max(1, afterN) * stepSec;

                canvas.Save();
                canvas.Translate(viewportWidth * 0.5f + cameraX, viewportHeight * 0.5f + cameraY);
                canvas.Scale(options.FlipX ? -zoom : zoom, -zoom);

                using var arcPath = new SKPath();
                using var dotPaint = new SKPaint { Color = new SKColor(251, 191, 36, 210), IsAntialias = true };
                for (int s = 0; s <= samples; s++)
                {
                    float t = tStart + (tEnd - tStart) * (s / (float)samples);
                    float wrapped = t % dur;
                    if (wrapped < 0f) wrapped += dur;
                    ghostRig.SetToSetupPose();
                    RigEvaluator.ApplyAnimation(ghostRig, anim, wrapped, loop: true);
                    ghostRig.UpdateWorldTransform(disableConstraints: options.DisableConstraints);
                    var b = ghostRig.Bones[options.SelectedBoneIndex];
                    if (s == 0) arcPath.MoveTo(b.WorldX, b.WorldY);
                    else arcPath.LineTo(b.WorldX, b.WorldY);
                    if (s % 3 == 0)
                        canvas.DrawCircle(b.WorldX, b.WorldY, 3.2f / MathF.Max(0.05f, zoom), dotPaint);
                }

                using var arcPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = new SKColor(251, 191, 36, 175),
                    StrokeWidth = 2f / MathF.Max(0.05f, zoom),
                    IsAntialias = true
                };
                canvas.DrawPath(arcPath, arcPaint);
                canvas.Restore();
            }
        }
    }

    private void DrawMediaFrameSlot(
        SKCanvas canvas,
        RigState rig,
        SlotState slot,
        RuntimeMediaFrame mf,
        RenderOptions options,
        RenderMetrics metrics,
        float viewMinX,
        float viewMaxX,
        float viewMinY,
        float viewMaxY)
    {
        if (mf.FrameIndex < 0 || mf.FrameIndex >= mf.Source.Frames.Count) return;
        float a = slot.Color.A * rig.Color.A;
        if (a <= 0.001f) return;

        float hw = mf.DisplayWidth * 0.5f;
        float hh = mf.DisplayHeight * 0.5f;
        var bone = slot.Bone;

        // Spine Y-up quad corners: BL, TL, TR, BR -> Texture Y-down (0,1), (0,0), (1,0), (1,1)
        bone.LocalToWorld(-hw, -hh, out float x0, out float y0);
        bone.LocalToWorld(-hw,  hh, out float x1, out float y1);
        bone.LocalToWorld( hw,  hh, out float x2, out float y2);
        bone.LocalToWorld( hw, -hh, out float x3, out float y3);

        float minX = MathF.Min(MathF.Min(x0, x1), MathF.Min(x2, x3));
        float maxX = MathF.Max(MathF.Max(x0, x1), MathF.Max(x2, x3));
        float minY = MathF.Min(MathF.Min(y0, y1), MathF.Min(y2, y3));
        float maxY = MathF.Max(MathF.Max(y0, y1), MathF.Max(y2, y3));
        if (maxX < viewMinX || minX > viewMaxX || maxY < viewMinY || minY > viewMaxY)
            return;

        var key = (mf.Source.Id, mf.FrameIndex);
        if (!_mediaFrameCache.TryGetValue(key, out var cached))
        {
            if (_mediaFrameCache.Count > 400)
            {
                foreach (var old in _mediaFrameCache.Values)
                    old.Dispose();
                _mediaFrameCache.Clear();
            }

            var frame = mf.Source.Frames[mf.FrameIndex];
            byte[] premul = new byte[frame.RgbaBytes.Length];
            var src = frame.RgbaBytes;
            for (int i = 0; i < src.Length; i += 4)
            {
                byte fa = src[i + 3];
                if (fa == 255)
                {
                    premul[i] = src[i];
                    premul[i + 1] = src[i + 1];
                    premul[i + 2] = src[i + 2];
                    premul[i + 3] = 255;
                }
                else if (fa != 0)
                {
                    premul[i] = (byte)((src[i] * fa + 127) / 255);
                    premul[i + 1] = (byte)((src[i + 1] * fa + 127) / 255);
                    premul[i + 2] = (byte)((src[i + 2] * fa + 127) / 255);
                    premul[i + 3] = fa;
                }
            }

            var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var skData = SKData.CreateCopy(premul);
            cached = new ScaledPicture(SKImage.FromPixels(info, skData, info.RowBytes));
            _mediaFrameCache[key] = cached;
        }

        byte cr = (byte)Math.Clamp((int)(slot.Color.R * rig.Color.R * 255f), 0, 255);
        byte cg = (byte)Math.Clamp((int)(slot.Color.G * rig.Color.G * 255f), 0, 255);
        byte cb = (byte)Math.Clamp((int)(slot.Color.B * rig.Color.B * 255f), 0, 255);
        byte ca = (byte)Math.Clamp((int)(a * 255f), 0, 255);
        var skCol = new SKColor(cr, cg, cb, ca);

        var pts = new[] { new SKPoint(x0, y0), new SKPoint(x1, y1), new SKPoint(x2, y2), new SKPoint(x3, y3) };
        var texs = new[] { new SKPoint(0, 1), new SKPoint(0, 0), new SKPoint(1, 0), new SKPoint(1, 1) };
        var cols = new[] { skCol, skCol, skCol, skCol };

        float layerArea = MathF.Abs((x3 - x0) * (y1 - y0) - (x1 - x0) * (y3 - y0)) * PixelsPerSquareUnit(canvas);
        var pictureFrame = mf.Source.Frames[mf.FrameIndex];
        _drawPaint.Shader = cached.Shader(ScaledPicture.HalvingsFor(layerArea, (float)pictureFrame.Width * pictureFrame.Height));
        _drawPaint.BlendMode = slot.Data.BlendMode switch
        {
            SlotBlendMode.Additive => SKBlendMode.Plus,
            SlotBlendMode.Multiply => SKBlendMode.Multiply,
            SlotBlendMode.Screen => SKBlendMode.Screen,
            _ => SKBlendMode.SrcOver
        };
        if (options.SilhouetteMode)
            _drawPaint.ColorFilter = SKColorFilter.CreateBlendMode(new SKColor(235, 240, 255, 255), SKBlendMode.SrcIn);
        else
            _drawPaint.ColorFilter = null;

        using var skVerts = SKVertices.CreateCopy(SKVertexMode.Triangles, pts, texs, cols, QuadIndices);
        canvas.DrawVertices(skVerts, SKBlendMode.Modulate, _drawPaint);

        if (options.SilhouetteMode)
        {
            _drawPaint.ColorFilter?.Dispose();
            _drawPaint.ColorFilter = null;
        }

        metrics.VisibleSlots++;
        metrics.DrawCalls++;
        metrics.TotalVertices += 4;
        metrics.TotalTriangles += 2;
    }

    public void ClearCache()
    {
        lock (_sync)
        {
            foreach (var res in _pageCache.Values)
                res.Dispose();
            _pageCache.Clear();
            foreach (var m in _mediaFrameCache.Values)
                m.Dispose();
            _mediaFrameCache.Clear();
            _ptsPool.Clear();
            _texsPool.Clear();
            _colorsPool.Clear();
            _idxPool.Clear();
            _boundAtlas = null;
            _ghostRigScratch = null;
            _ghostDocRef = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            ClearCache();
            _drawPaint.Dispose();
            _wirePaint.Dispose();
            _boneFillPaint.Dispose();
            _boneStrokePaint.Dispose();
            _scratchPath.Dispose();
        }
    }
}
