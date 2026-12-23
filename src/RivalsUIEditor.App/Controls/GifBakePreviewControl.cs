using System;
using System.Collections.Generic;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
using RivalsUIEditor.Core.Editing;
using SkiaSharp;

namespace RivalsUIEditor.App.Controls;

/// <summary>
/// Live animated SkiaSharp preview control for the GIF Export Optimizer inside ExportPageView.
/// Plays back the exact decimated, resized, deduplicated frames at TargetFps so authors see
/// smoothness &amp; sharpness live before baking to a UE5.3 atlas!
/// </summary>
public sealed class GifBakePreviewControl : Control
{
    private sealed class PreviewFrameSet : IDisposable
    {
        public readonly object SyncRoot = new();
        public readonly List<SKImage> Images = new();
        public readonly List<float> FrameTimes = new();
        public float DurationSec = 1f;
        public float Fps = 15f;
        public int FrameW;
        public int FrameH;
        public bool Disposed;

        public void Dispose()
        {
            lock (SyncRoot)
            {
                if (Disposed) return;
                Disposed = true;
                foreach (var img in Images) img.Dispose();
                Images.Clear();
            }
        }
    }

    private PreviewFrameSet? _frameSet;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private DispatcherTimer? _timer;

    private static readonly Lazy<SKPaint> CheckerPaint = new(() =>
    {
        const int t = 10;
        var info = new SKImageInfo(t * 2, t * 2, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info);
        var c = surface.Canvas;
        c.Clear(new SKColor(18, 21, 28));
        using var p2 = new SKPaint { Color = new SKColor(26, 30, 40) };
        c.DrawRect(t, 0, t, t, p2);
        c.DrawRect(0, t, t, t, p2);
        using var img = surface.Snapshot();
        return new SKPaint { Shader = img.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat) };
    });

    public GifBakePreviewControl()
    {
        ClipToBounds = true;
    }

    public void SetPreview(GifBakePreviewResult? preview)
    {
        var oldSet = _frameSet;
        PreviewFrameSet? newSet = null;

        if (preview != null && preview.PreviewFrames.Count > 0)
        {
            newSet = new PreviewFrameSet
            {
                Fps = Math.Clamp(preview.EffectiveFps, 4f, 30f),
                DurationSec = MathF.Max(0.1f, preview.PreviewDurationSec),
                FrameW = preview.PreviewFrames[0].Width,
                FrameH = preview.PreviewFrames[0].Height
            };

            foreach (var f in preview.PreviewFrames)
            {
                if (f.Width <= 0 || f.Height <= 0 || f.RgbaBytes.Length < f.Width * f.Height * 4)
                    continue;
                var info = new SKImageInfo(f.Width, f.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
                using var data = SKData.CreateCopy(f.RgbaBytes);
                var img = SKImage.FromPixels(info, data, info.RowBytes);
                if (img != null)
                {
                    newSet.Images.Add(img);
                    newSet.FrameTimes.Add(f.TimelineTimeSec);
                }
            }
        }

        _frameSet = newSet;
        oldSet?.Dispose();

        if (newSet != null && newSet.Images.Count > 0)
        {
            _clock.Restart();
            EnsureTimerRunning();
        }
        else
        {
            StopTimer();
        }

        InvalidateVisual();
    }

    private void EnsureTimerRunning()
    {
        if (_timer == null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick += (_, _) => InvalidateVisual();
        }
        if (!_timer.IsEnabled) _timer.Start();
    }

    private void StopTimer()
    {
        if (_timer != null && _timer.IsEnabled)
            _timer.Stop();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        StopTimer();
        var old = _frameSet;
        _frameSet = null;
        old?.Dispose();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;

        var set = _frameSet;
        int curIdx = 0;
        int total = set?.Images.Count ?? 0;
        string hud = "No preview";
        if (set != null && total > 0)
        {
            float t = (float)(_clock.Elapsed.TotalSeconds % set.DurationSec);
            int lo = 0, hi = total - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                if (set.FrameTimes[mid] <= t) lo = mid;
                else hi = mid - 1;
            }
            curIdx = Math.Clamp(lo, 0, total - 1);
            hud = $"{set.FrameW}×{set.FrameH} · {set.Fps:0} FPS · F{curIdx + 1}/{total}";
        }

        context.Custom(new PreviewDrawOp(new Rect(0, 0, Bounds.Width, Bounds.Height), set, curIdx, hud));
    }

    private sealed class PreviewDrawOp : ICustomDrawOperation
    {
        private readonly PreviewFrameSet? _frameSet;
        private readonly int _frameIndex;
        private readonly string _hud;
        public Rect Bounds { get; }

        public PreviewDrawOp(Rect bounds, PreviewFrameSet? frameSet, int frameIndex, string hud)
        {
            Bounds = bounds;
            _frameSet = frameSet;
            _frameIndex = frameIndex;
            _hud = hud;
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

            canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, w, h));
            canvas.DrawRect(0, 0, w, h, CheckerPaint.Value);

            if (_frameSet != null)
            {
                lock (_frameSet.SyncRoot)
                {
                    if (!_frameSet.Disposed && _frameIndex >= 0 && _frameIndex < _frameSet.Images.Count)
                    {
                        var image = _frameSet.Images[_frameIndex];
                        if (image.Width > 0 && image.Height > 0)
                        {
                            float pad = 8f;
                            float availW = MathF.Max(1f, w - pad * 2f);
                            float availH = MathF.Max(1f, h - pad * 2f - 18f);
                            float scale = MathF.Min(availW / image.Width, availH / image.Height);
                            float dw = image.Width * scale;
                            float dh = image.Height * scale;
                            float dx = (w - dw) * 0.5f;
                            float dy = (h - 18f - dh) * 0.5f;

                            using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };
                            canvas.DrawImage(image, new SKRect(dx, dy, dx + dw, dy + dh), paint);
                        }
                    }
                }
            }

            // Bottom translucent HUD pill
            using var hudBg = new SKPaint { Color = new SKColor(12, 16, 24, 210) };
            canvas.DrawRect(0, h - 20f, w, 20f, hudBg);
            using var hudTxt = new SKPaint
            {
                Color = new SKColor(125, 211, 252),
                TextSize = 10.5f,
                IsAntialias = true,
                TextAlign = SKTextAlign.Center
            };
            canvas.DrawText(_hud, w * 0.5f, h - 6f, hudTxt);

            canvas.Restore();
        }
    }
}
