using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.App.Services;
using SkiaSharp;

namespace RivalsUIEditor.App.Controls;

/// <summary>
/// Displays a decoded AtlasPage texture with region bounds overlays and selected region highlight.
/// Accounts for Marvel Rivals cooked downscale ratio (PhysicalWidth / DeclaredWidth) and rotate:90.
/// </summary>
public sealed class AtlasPreviewControl : Control
{
    public static readonly StyledProperty<AtlasPage?> PageProperty =
        AvaloniaProperty.Register<AtlasPreviewControl, AtlasPage?>(nameof(Page));

    public static readonly StyledProperty<AtlasRegion?> SelectedRegionProperty =
        AvaloniaProperty.Register<AtlasPreviewControl, AtlasRegion?>(nameof(SelectedRegion));

    public static readonly StyledProperty<bool> ShowAllRegionsProperty =
        AvaloniaProperty.Register<AtlasPreviewControl, bool>(nameof(ShowAllRegions), true);

    public static readonly StyledProperty<int> TextureRevisionProperty =
        AvaloniaProperty.Register<AtlasPreviewControl, int>(nameof(TextureRevision));

    private SKImage? _cachedImage;
    private AtlasPage? _cachedPage;
    private byte[]? _cachedBytes;
    private int _cachedWidth;
    private int _cachedHeight;

    public AtlasPage? Page
    {
        get => GetValue(PageProperty);
        set => SetValue(PageProperty, value);
    }

    public AtlasRegion? SelectedRegion
    {
        get => GetValue(SelectedRegionProperty);
        set => SetValue(SelectedRegionProperty, value);
    }

    public bool ShowAllRegions
    {
        get => GetValue(ShowAllRegionsProperty);
        set => SetValue(ShowAllRegionsProperty, value);
    }

    public int TextureRevision
    {
        get => GetValue(TextureRevisionProperty);
        set => SetValue(TextureRevisionProperty, value);
    }

    static AtlasPreviewControl()
    {
        AffectsRender<AtlasPreviewControl>(PageProperty, SelectedRegionProperty, ShowAllRegionsProperty, TextureRevisionProperty);
    }

    public AtlasPreviewControl()
    {
        ClipToBounds = true;
    }

    private SKImage? GetOrCreateImage(AtlasPage? page)
    {
        if (ReferenceEquals(_cachedPage, page) &&
            ReferenceEquals(_cachedBytes, page?.RgbaBytes) &&
            _cachedWidth == (page?.PhysicalWidth ?? 0) &&
            _cachedHeight == (page?.PhysicalHeight ?? 0))
            return _cachedImage;

        FreeImage();
        _cachedPage = page;
        _cachedBytes = page?.RgbaBytes;
        _cachedWidth = page?.PhysicalWidth ?? 0;
        _cachedHeight = page?.PhysicalHeight ?? 0;

        if (page?.RgbaBytes == null || page.PhysicalWidth <= 0 || page.PhysicalHeight <= 0)
            return null;

        var info = new SKImageInfo(page.PhysicalWidth, page.PhysicalHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var skData = SKData.CreateCopy(page.RgbaBytes);
        _cachedImage = SKImage.FromPixels(info, skData, info.RowBytes);
        return _cachedImage;
    }

    /// <summary>The render thread can still be drawing the old picture, and drawing a freed one ends the whole app. The lock waits for it.</summary>
    private void FreeImage()
    {
        if (_cachedImage is not { } image) return;
        lock (image) image.Dispose();
        _cachedImage = null;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;

        var page = Page;
        var img = GetOrCreateImage(page);
        context.Custom(new AtlasDrawOp(
            new Rect(0, 0, Bounds.Width, Bounds.Height),
            page,
            img,
            SelectedRegion,
            ShowAllRegions));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        FreeImage();
        _cachedPage = null;
        _cachedBytes = null;
        _cachedWidth = 0;
        _cachedHeight = 0;
    }

    private sealed class AtlasDrawOp : ICustomDrawOperation
    {
        private readonly AtlasPage? _page;
        private readonly SKImage? _image;
        private readonly AtlasRegion? _selected;
        private readonly bool _showAll;

        public Rect Bounds { get; }

        public AtlasDrawOp(Rect bounds, AtlasPage? page, SKImage? image, AtlasRegion? selected, bool showAll)
        {
            Bounds = bounds;
            _page = page;
            _image = image;
            _selected = selected;
            _showAll = showAll;
        }

        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => Bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            float w = (float)Bounds.Width;
            float h = (float)Bounds.Height;

            using var bg = new SKPaint { Color = ThemeColors.Neutral(18, 20, 26) };
            canvas.DrawRect(0, 0, w, h, bg);

            if (_page == null || _image == null)
            {
                using var txt = new SKPaint { Color = ThemeColors.Neutral(140, 150, 165), TextSize = 12, IsAntialias = true, TextAlign = SKTextAlign.Center };
                string msg = _page?.TextureLoadError ?? "No atlas texture loaded";
                canvas.DrawText(msg, w * 0.5f, h * 0.5f, txt);
                return;
            }

            lock (_image) DrawPage(canvas, w, h, _page, _image);
        }

        private void DrawPage(SKCanvas canvas, float w, float h, AtlasPage page, SKImage image)
        {
            if (image.Handle == IntPtr.Zero) return; // freed since this frame was prepared; the next one shows the new picture

            float imgW = image.Width;
            float imgH = image.Height;
            float scale = MathF.Min((w - 12f) / imgW, (h - 12f) / imgH);
            float drawW = imgW * scale;
            float drawH = imgH * scale;
            float ox = (w - drawW) * 0.5f;
            float oy = (h - drawH) * 0.5f;

            // Checkerboard under texture
            using var chk = new SKPaint { Color = ThemeColors.Neutral(32, 35, 44) };
            canvas.DrawRect(ox, oy, drawW, drawH, chk);

            using var imgPaint = new SKPaint { FilterQuality = SKFilterQuality.Medium, IsAntialias = true };
            canvas.DrawImage(image, new SKRect(ox, oy, ox + drawW, oy + drawH), imgPaint);

            float sx = page.DeclaredWidth > 0 ? drawW / page.DeclaredWidth : scale;
            float sy = page.DeclaredHeight > 0 ? drawH / page.DeclaredHeight : scale;

            if (_showAll)
            {
                using var boxPaint = new SKPaint
                {
                    Style = SKPaintStyle.Stroke,
                    Color = new SKColor(0, 210, 255, 70),
                    StrokeWidth = 1f
                };
                foreach (var r in page.Regions)
                {
                    var rect = new SKRect(
                        ox + r.X * sx,
                        oy + r.Y * sy,
                        ox + (r.X + r.OccupiedAtlasWidth) * sx,
                        oy + (r.Y + r.OccupiedAtlasHeight) * sy);
                    canvas.DrawRect(rect, boxPaint);
                }
            }

            if (_selected != null && _selected.PageIndex == page.PageIndex)
            {
                var rect = new SKRect(
                    ox + _selected.X * sx,
                    oy + _selected.Y * sy,
                    ox + (_selected.X + _selected.OccupiedAtlasWidth) * sx,
                    oy + (_selected.Y + _selected.OccupiedAtlasHeight) * sy);

                using var selFill = new SKPaint { Style = SKPaintStyle.Fill, Color = new SKColor(255, 200, 50, 55) };
                using var selStroke = new SKPaint { Style = SKPaintStyle.Stroke, Color = new SKColor(255, 215, 64, 255), StrokeWidth = 2f };
                canvas.DrawRect(rect, selFill);
                canvas.DrawRect(rect, selStroke);
            }
        }
    }
}
