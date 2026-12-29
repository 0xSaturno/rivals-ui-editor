using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.App.Services;
using SkiaSharp;

namespace RivalsUIEditor.App.Controls;

/// <summary>
/// Hardware-accelerated SkiaSharp preview viewport for Static Banners, Sprays, and Animated Emoji sprite sheets.
/// Supports checkerboard transparency, animated flipbook playback, full-sheet grid overlay, Before/After toggle,
/// and optional in-game nameplate frame overlay.
/// </summary>
public sealed class UiTexturePreviewControl : Control
{
    private byte[]? _rgba;
    private int _width;
    private int _height;
    private byte[]? _originalRgba;
    private int _origWidth;
    private int _origHeight;

    private int _cols = 1;
    private int _rows = 1;
    private float _animLength = 1.5f;
    private bool _forceSquareCells = true;
    private float _pixelAspect = 1f;
    private bool _showFullSheet;
    private bool _showGridOverlay = true;
    private bool _showOriginal;
    private bool _isPlaying = true;
    private int _currentFrame;
    private double _elapsedSec;

    // Real in-game nameplate widget preview (for static banners)
    private bool _widgetPreviewEnabled;
    private NameplateWidgetState? _widgetState;
    private NameplateWidgetCommonAssets? _widgetCommonAssets;
    private double _widgetAnimClock;

    private readonly DispatcherTimer _timer;
    private DateTime _lastTick = DateTime.UtcNow;

    public event Action<double, int, int>? PlaybackTicked;

    public UiTexturePreviewControl()
    {
        ClipToBounds = true;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _timer.Tick += OnTimerTick;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _lastTick = DateTime.UtcNow;
        UpdateTimerState();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public void SetTexture(
        byte[]? activeRgba, int width, int height,
        byte[]? originalRgba, int origWidth, int origHeight,
        int cols, int rows, float animLengthSeconds,
        bool forceSquareCells = true, float pixelAspect = 1f)
    {
        _pixelAspect = pixelAspect;
        _rgba = activeRgba;
        _width = width;
        _height = height;
        _originalRgba = originalRgba;
        _origWidth = origWidth;
        _origHeight = origHeight;
        _cols = Math.Max(1, cols);
        _rows = Math.Max(1, rows);
        _animLength = animLengthSeconds > 0.05f ? animLengthSeconds : Math.Max(0.5f, (_cols * _rows) / 10f);
        _forceSquareCells = forceSquareCells;

        int total = _cols * _rows;
        if (_currentFrame >= total) _currentFrame = 0;

        UpdateTimerState();
        InvalidateVisual();
    }

    public void SetDisplayOptions(bool showFullSheet, bool showGridOverlay, bool showOriginal, bool isPlaying)
    {
        _showFullSheet = showFullSheet;
        _showGridOverlay = showGridOverlay;
        _showOriginal = showOriginal;
        _isPlaying = isPlaying;
        UpdateTimerState();
        InvalidateVisual();
    }

    public void SetWidgetPreview(bool enabled, NameplateWidgetState? widgetState, NameplateWidgetCommonAssets? commonAssets)
    {
        _widgetPreviewEnabled = enabled;
        _widgetState = widgetState;
        _widgetCommonAssets = commonAssets;
        UpdateTimerState();
        InvalidateVisual();
    }

    public void SetCurrentTime(double timeSeconds)
    {
        int total = Math.Max(1, _cols * _rows);
        double dur = Math.Max(0.1, _animLength);
        _elapsedSec = Math.Clamp(timeSeconds, 0.0, dur);
        int nextFrame = _elapsedSec >= dur - 1e-4
            ? total - 1
            : Math.Clamp((int)Math.Floor((_elapsedSec / dur) * total), 0, total - 1);
        _currentFrame = nextFrame;
        InvalidateVisual();
    }

    private bool NeedsWidgetAnimation =>
        _widgetPreviewEnabled && _widgetState != null && _widgetCommonAssets != null &&
        (_widgetState.Frame?.Descriptor.IsDynamic == true || _widgetState.Quality == TitleQuality.Orange);

    private void UpdateTimerState()
    {
        bool flipbookAnim = _isPlaying && !_showFullSheet && (_cols > 1 || _rows > 1);
        bool shouldRun = (flipbookAnim || NeedsWidgetAnimation) && VisualRoot != null;
        if (shouldRun && !_timer.IsEnabled)
        {
            _lastTick = DateTime.UtcNow;
            _timer.Start();
        }
        else if (!shouldRun && _timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        if (!IsEffectivelyVisible)
        {
            _lastTick = now;
            return;
        }
        double dt = Math.Clamp((now - _lastTick).TotalSeconds, 0.0, 0.1);
        _lastTick = now;

        bool dirty = false;

        if (NeedsWidgetAnimation)
        {
            _widgetAnimClock += dt;
            _widgetState?.Frame?.EvaluateAtTime((float)_widgetAnimClock);
            dirty = true;
        }

        int total = Math.Max(1, _cols * _rows);
        if (total > 1 && !_showFullSheet && _isPlaying)
        {
            double dur = Math.Max(0.1, _animLength);
            _elapsedSec = (_elapsedSec + dt) % dur;
            int nextFrame = Math.Clamp((int)Math.Floor((_elapsedSec / dur) * total), 0, total - 1);
            if (nextFrame != _currentFrame)
            {
                _currentFrame = nextFrame;
                double steppedTime = (_currentFrame / (double)total) * dur;
                PlaybackTicked?.Invoke(steppedTime, _currentFrame, total);
                dirty = true;
            }
        }

        if (dirty)
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(0, 0, Bounds.Width, Bounds.Height);
        if (bounds.Width < 2 || bounds.Height < 2) return;

        var rgba = _showOriginal ? (_originalRgba ?? _rgba) : _rgba;
        int w = _showOriginal ? (_originalRgba != null ? _origWidth : _width) : _width;
        int h = _showOriginal ? (_originalRgba != null ? _origHeight : _height) : _height;

        NameplateWidgetState? activeWidgetState = null;
        if (_widgetPreviewEnabled && _widgetState != null && _widgetCommonAssets != null)
            activeWidgetState = _widgetState with { AnimationTime = (float)_widgetAnimClock };

        context.Custom(new PreviewDrawOp(
            bounds, rgba, w, h,
            _cols, _rows, _currentFrame,
            _showFullSheet, _showGridOverlay, _showOriginal, _forceSquareCells, _pixelAspect,
            activeWidgetState, _widgetCommonAssets));
    }

    private sealed class PreviewDrawOp : ICustomDrawOperation
    {
        private readonly Rect _bounds;
        private readonly byte[]? _rgba;
        private readonly int _w;
        private readonly int _h;
        private readonly int _cols;
        private readonly int _rows;
        private readonly int _frame;
        private readonly bool _showFullSheet;
        private readonly bool _showGridOverlay;
        private readonly bool _showOriginal;
        private readonly bool _forceSquareCells;
        private readonly float _pixelAspect;
        private readonly NameplateWidgetState? _widgetState;
        private readonly NameplateWidgetCommonAssets? _widgetCommonAssets;

        public PreviewDrawOp(
            Rect bounds, byte[]? rgba, int w, int h,
            int cols, int rows, int frame,
            bool showFullSheet, bool showGridOverlay, bool showOriginal, bool forceSquareCells, float pixelAspect,
            NameplateWidgetState? widgetState,
            NameplateWidgetCommonAssets? widgetCommonAssets)
        {
            _bounds = bounds;
            _rgba = rgba;
            _w = w;
            _h = h;
            _cols = cols;
            _rows = rows;
            _frame = frame;
            _showFullSheet = showFullSheet;
            _showGridOverlay = showGridOverlay;
            _showOriginal = showOriginal;
            _forceSquareCells = forceSquareCells;
            _pixelAspect = pixelAspect;
            _widgetState = widgetState;
            _widgetCommonAssets = widgetCommonAssets;
        }

        public Rect Bounds => _bounds;
        public void Dispose() { }
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p) => _bounds.Contains(p);

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null) return;
            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            float vw = (float)_bounds.Width;
            float vh = (float)_bounds.Height;

            canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, vw, vh));
            canvas.Clear(ThemeColors.Neutral(0x11, 0x15, 0x20));

            if (_rgba == null || _w <= 0 || _h <= 0 || _rgba.Length < _w * _h * 4)
            {
                using var txtPaint = new SKPaint { Color = ThemeColors.Neutral(0x64, 0x74, 0x8B), IsAntialias = true, TextSize = 13, TextAlign = SKTextAlign.Center };
                canvas.DrawText("Drop an image, GIF, or video here to replace", vw * 0.5f, vh * 0.5f, txtPaint);
                canvas.Restore();
                return;
            }

            bool isFlipbook = _cols > 1 || _rows > 1;
            bool renderWidget = !isFlipbook && _widgetState != null && _widgetCommonAssets != null;

            if (renderWidget)
            {
                var widgetImgInfo = new SKImageInfo(_w, _h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                using (var bmp = new SKBitmap(widgetImgInfo))
                {
                    Marshal.Copy(_rgba, 0, bmp.GetPixels(), _w * _h * 4);
                    using var img = SKImage.FromBitmap(bmp);
                    if (img != null)
                    {
                        NameplateWidgetRenderer.RenderStaticBannerInViewport(
                            canvas, vw, vh, img, _widgetState!, _widgetCommonAssets!, paddingScale: 0.90f);
                    }
                }

                canvas.Restore();
                return;
            }

            bool showSingleCell = isFlipbook && !_showFullSheet;

            SKRect srcRect;
            if (showSingleCell)
            {
                float cw = (float)_w / _cols;
                float ch = (float)_h / _rows;
                int c = _frame % _cols;
                int r = _frame / _cols;
                srcRect = new SKRect(c * cw, r * ch, (c + 1) * cw, (r + 1) * ch);
            }
            else
            {
                srcRect = new SKRect(0, 0, _w, _h);
            }

            float pad = 28f;
            float availW = MathF.Max(16f, vw - pad * 2f);
            float availH = MathF.Max(16f, vh - pad * 2f);
            float drawW, drawH;
            if (showSingleCell && _forceSquareCells)
            {
                // In-game flipbook shaders (chat bubble emojis & spray decals) map each SubUV cell onto a 1:1 square quad,
                // even when the sheet grid is non-square (e.g. 4x3 or 3x2 on a 2048x2048 texture).
                float side = MathF.Min(availW, availH);
                drawW = side;
                drawH = side;
            }
            else
            {
                float shownW = srcRect.Width * _pixelAspect;
                float scale = MathF.Min(availW / shownW, availH / srcRect.Height);
                drawW = shownW * scale;
                drawH = srcRect.Height * scale;
            }
            var dstRect = new SKRect(
                (vw - drawW) * 0.5f,
                (vh - drawH) * 0.5f,
                (vw + drawW) * 0.5f,
                (vh + drawH) * 0.5f);

            // Checkerboard backdrop behind texture
            DrawCheckerboard(canvas, dstRect, 10f);

            var info = new SKImageInfo(_w, _h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using (var bmp = new SKBitmap(info))
            {
                Marshal.Copy(_rgba, 0, bmp.GetPixels(), _w * _h * 4);
                using var imgPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
                canvas.DrawBitmap(bmp, srcRect, dstRect, imgPaint);
            }

            // Crisp border around preview
            using (var borderPaint = new SKPaint { Color = ThemeColors.Neutral(0x38, 0x45, 0x60), Style = SKPaintStyle.Stroke, StrokeWidth = 1f })
                canvas.DrawRect(dstRect, borderPaint);

            // Full-sheet cell grid overlay
            if (isFlipbook && _showFullSheet && _showGridOverlay)
            {
                using var gridPaint = new SKPaint { Color = new SKColor(0x38, 0xBD, 0xF8, 0x99), Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
                for (int c = 1; c < _cols; c++)
                {
                    float x = dstRect.Left + (dstRect.Width * c) / _cols;
                    canvas.DrawLine(x, dstRect.Top, x, dstRect.Bottom, gridPaint);
                }
                for (int r = 1; r < _rows; r++)
                {
                    float y = dstRect.Top + (dstRect.Height * r) / _rows;
                    canvas.DrawLine(dstRect.Left, y, dstRect.Right, y, gridPaint);
                }
            }

            canvas.Restore();
        }

        private static void DrawCheckerboard(SKCanvas canvas, SKRect rect, float tile)
        {
            canvas.Save();
            canvas.ClipRect(rect);
            using var light = new SKPaint { Color = ThemeColors.Neutral(0x1E, 0x25, 0x36) };
            using var dark = new SKPaint { Color = ThemeColors.Neutral(0x16, 0x1B, 0x28) };
            canvas.DrawRect(rect, dark);
            int cols = (int)MathF.Ceiling(rect.Width / tile);
            int rows = (int)MathF.Ceiling(rect.Height / tile);
            for (int r = 0; r < rows; r++)
            {
                for (int c = (r & 1); c < cols; c += 2)
                {
                    canvas.DrawRect(rect.Left + c * tile, rect.Top + r * tile, tile, tile, light);
                }
            }
            canvas.Restore();
        }
    }
}
