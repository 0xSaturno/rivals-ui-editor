using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.Processing.Processors.Quantization;
using SkiaSharp;

namespace RivalsUIEditor.Core.Export;

public sealed class WidgetCompositeLayerExportInput
{
    public RigDocument Document { get; init; } = null!;
    public AnimationData? Animation { get; init; }
    public bool BehindActive { get; init; }
    public bool IsBroken { get; init; }
}

public sealed class MediaWidgetExportContext
{
    public NameplateWidgetState WidgetState { get; init; } = null!;
    public NameplateWidgetCommonAssets CommonAssets { get; init; } = null!;
    public bool Is3DNameplate { get; init; }
    public bool PrimaryIsBroken { get; init; }
    public IReadOnlyList<WidgetCompositeLayerExportInput>? CompositeLayers { get; init; }
}

public sealed class MediaExportOptions
{
    public int Width { get; set; } = 960;
    public int Height { get; set; } = 360;
    public int Fps { get; set; } = 24;
    public bool TransparentBackground { get; set; } = false;
    public SKColor BackgroundColor { get; set; } = new(18, 20, 26, 255);
    /// <summary>Optional composition region start (seconds); null = 0s.</summary>
    public float? StartTime { get; set; }
    /// <summary>Optional composition region end (seconds); null = full animation duration.</summary>
    public float? EndTime { get; set; }
    /// <summary>Optional in-game widget context. When set, exports render the full framed nameplate widget.</summary>
    public MediaWidgetExportContext? WidgetContext { get; set; }
}

/// <summary>
/// Visual preview media exporter (docs/04 §8):
/// Exports nameplate animations to PNG image sequences or smooth looping Animated GIFs,
/// optionally framed inside the full in-game WBP_Nameplate_V2 widget.
/// </summary>
public static class MediaExporter
{
    /// <summary>Frames of an earlier PNG sequence in the folder, in the exporter's own frame_0000.png naming.</summary>
    public static List<string> FindSequenceFrames(string directory) =>
        Directory.EnumerateFiles(directory, "frame_*.png")
            .Where(f => Regex.IsMatch(Path.GetFileName(f), @"^frame_\d{4,}\.png$", RegexOptions.IgnoreCase))
            .ToList();

    /// <summary>Writes the animation as frame_0000.png and up, replacing any earlier sequence in the folder.</summary>
    public static int ExportPngSequence(
        RigDocument doc,
        AnimationData? anim,
        string outputDirectory,
        MediaExportOptions options,
        Action<int, int>? progress = null)
    {
        Directory.CreateDirectory(outputDirectory);
        int fps = Math.Clamp(options.Fps, 1, 60);
        float startT = MathF.Max(0f, options.StartTime ?? 0f);
        float endT = options.EndTime ?? (anim != null ? MathF.Max(anim.Duration, doc.ComputeContentDuration(anim)) : 0f);
        float duration = MathF.Max(0f, endT - startT);
        int frameCount = duration > 0.01f ? Math.Max(1, (int)MathF.Ceiling(duration * fps)) : 1;

        var state = new RigState(doc);
        using var renderer = new SkiaRigRenderer();
        var renderOpts = new RenderOptions { UseClipping = true, ShowImages = true };
        var bg = options.TransparentBackground ? SKColors.Transparent : options.BackgroundColor;

        var widgetCtx = options.WidgetContext;
        using var widgetSession = widgetCtx != null ? new WidgetExportRenderSession(doc, widgetCtx, options.Width, options.Height) : null;

        float zoom = 1f, camX = 0f, camY = 0f;
        if (widgetSession == null)
        {
            EvaluateFrame(state, anim, startT);
            var bounds = renderer.ComputeVisibleBounds(state);
            float bw = MathF.Max(1f, bounds.Width);
            float bh = MathF.Max(1f, bounds.Height);
            float cx = (bounds.Left + bounds.Right) * 0.5f;
            float cy = (bounds.Top + bounds.Bottom) * 0.5f;
            zoom = MathF.Min(options.Width / bw, options.Height / bh) * 0.92f;
            camX = -cx * zoom;
            camY = cy * zoom;
        }

        var info = new SKImageInfo(options.Width, options.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var leftovers = new HashSet<string>(FindSequenceFrames(outputDirectory).Select(p => Path.GetFileName(p)!), StringComparer.OrdinalIgnoreCase);

        for (int f = 0; f < frameCount; f++)
        {
            float t = frameCount > 1 ? MathF.Min(endT, startT + (f / (float)fps)) : startT;
            EvaluateFrame(state, anim, t);

            surface.Canvas.Clear(bg);
            if (widgetSession != null)
                widgetSession.RenderFrame(surface.Canvas, renderer, state, renderOpts, t, options.Width, options.Height);
            else
                renderer.Render(surface.Canvas, state, options.Width, options.Height, camX, camY, zoom, renderOpts);

            using var snap = surface.Snapshot();
            using var encoded = snap.Encode(SKEncodedImageFormat.Png, 95);
            string fileName = $"frame_{f:D4}.png";
            leftovers.Remove(fileName);
            using var fs = File.Create(Path.Combine(outputDirectory, fileName));
            encoded.SaveTo(fs);

            progress?.Invoke(f + 1, frameCount);
        }

        foreach (string name in leftovers)
            File.Delete(Path.Combine(outputDirectory, name));
        return frameCount;
    }

    public static int ExportAnimatedGif(
        RigDocument doc,
        AnimationData? anim,
        string outputGifPath,
        MediaExportOptions options,
        Action<int, int>? progress = null)
    {
        int fps = Math.Clamp(options.Fps, 1, 50);
        float startT = MathF.Max(0f, options.StartTime ?? 0f);
        float endT = options.EndTime ?? (anim != null ? MathF.Max(anim.Duration, doc.ComputeContentDuration(anim)) : 0f);
        float duration = MathF.Max(0f, endT - startT);
        // GIF frames last whole 1/100 s, so 30 fps really plays at 33.3: pick frames at the real speed
        int delayCs = Math.Max(2, (int)Math.Round(100.0 / fps));
        int frameCount = duration > 0.01f ? Math.Max(1, (int)MathF.Ceiling(duration * 100f / delayCs)) : 1;

        var state = new RigState(doc);
        using var renderer = new SkiaRigRenderer();
        var renderOpts = new RenderOptions { UseClipping = true, ShowImages = true };
        var bg = options.TransparentBackground ? SKColors.Transparent : options.BackgroundColor;

        var widgetCtx = options.WidgetContext;
        using var widgetSession = widgetCtx != null ? new WidgetExportRenderSession(doc, widgetCtx, options.Width, options.Height) : null;

        float zoom = 1f, camX = 0f, camY = 0f;
        if (widgetSession == null)
        {
            EvaluateFrame(state, anim, startT);
            var bounds = renderer.ComputeVisibleBounds(state);
            float bw = MathF.Max(1f, bounds.Width);
            float bh = MathF.Max(1f, bounds.Height);
            float cx = (bounds.Left + bounds.Right) * 0.5f;
            float cy = (bounds.Top + bounds.Bottom) * 0.5f;
            zoom = MathF.Min(options.Width / bw, options.Height / bh) * 0.92f;
            camX = -cx * zoom;
            camY = cy * zoom;
        }

        var info = new SKImageInfo(options.Width, options.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(info);
        using var canvas = new SKCanvas(bmp);
        byte[] rgbaBuf = new byte[options.Width * options.Height * 4];

        Image<Rgba32>? gif = null;
        try
        {
            for (int f = 0; f < frameCount; f++)
            {
                float t = frameCount > 1 ? MathF.Min(endT, startT + f * delayCs / 100f) : startT;
                EvaluateFrame(state, anim, t);

                canvas.Clear(bg);
                if (widgetSession != null)
                    widgetSession.RenderFrame(canvas, renderer, state, renderOpts, t, options.Width, options.Height);
                else
                    renderer.Render(canvas, state, options.Width, options.Height, camX, camY, zoom, renderOpts);

                Marshal.Copy(bmp.GetPixels(), rgbaBuf, 0, rgbaBuf.Length);
                using var frameImg = Image.LoadPixelData<Rgba32>(rgbaBuf, options.Width, options.Height);
                var frameMeta = frameImg.Frames.RootFrame.Metadata.GetGifMetadata();
                frameMeta.FrameDelay = delayCs;
                frameMeta.DisposalMethod = options.TransparentBackground
                    ? GifDisposalMethod.RestoreToBackground
                    : GifDisposalMethod.NotDispose;

                if (gif == null)
                {
                    gif = frameImg.Clone();
                    var gifMeta = gif.Metadata.GetGifMetadata();
                    gifMeta.RepeatCount = 0; // loop forever
                }
                else
                {
                    gif.Frames.AddFrame(frameImg.Frames.RootFrame);
                }

                progress?.Invoke(f + 1, frameCount);
            }

            if (gif != null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputGifPath))!);
                var encoder = new GifEncoder
                {
                    ColorTableMode = GifColorTableMode.Local,
                    Quantizer = new WuQuantizer(new QuantizerOptions
                    {
                        MaxColors = 256,
                        Dither = KnownDitherings.FloydSteinberg,
                        DitherScale = 0.75f
                    })
                };
                gif.SaveAsGif(outputGifPath, encoder);
            }
        }
        finally
        {
            gif?.Dispose();
        }

        return frameCount;
    }

    private static void EvaluateFrame(RigState state, AnimationData? anim, float time)
    {
        state.SetToSetupPose();
        if (anim != null)
            RigEvaluator.ApplyAnimation(state, anim, time, loop: true);
        state.UpdateWorldTransform();
    }

    private sealed class WidgetExportRenderSession : IDisposable
    {
        private readonly MediaWidgetExportContext _ctx;
        private readonly NameplateRigPlacement _placement;
        private readonly float _camX, _camY, _zoom;
        private readonly NameplateWidgetFrameExportSession? _frameSession;
        private readonly List<(SkiaRigRenderer Renderer, RigState Rig, AnimationData? Anim, bool BehindActive, bool IsBroken)> _composites = new();
        private readonly List<(SkiaRigRenderer Renderer, RigState Rig, bool BehindActive, bool IsBroken)> _compositeRenderList = new();

        public WidgetExportRenderSession(RigDocument primaryDoc, MediaWidgetExportContext ctx, int width, int height)
        {
            _ctx = ctx;
            var centre = ctx.Is3DNameplate ? NameplateWidgetRenderer.Nameplate3DCentre : NameplateWidgetRenderer.NameplateCentre;
            _placement = NameplateWidgetRenderer.PlaceDocument(primaryDoc, centre);
            (_camX, _camY, _zoom) = NameplateWidgetRenderer.ComputeFramedCamera(_placement, width, height);
            _frameSession = ctx.WidgetState.Frame?.CreateExportSession();

            if (ctx.CompositeLayers != null)
            {
                foreach (var layer in ctx.CompositeLayers)
                {
                    var rs = new RigState(layer.Document);
                    var r = new SkiaRigRenderer();
                    var anim = layer.Animation ?? layer.Document.FindAnimation("Anim_Loop") ?? layer.Document.Animations.FirstOrDefault();
                    _composites.Add((r, rs, anim, layer.BehindActive, layer.IsBroken));
                    _compositeRenderList.Add((r, rs, layer.BehindActive, layer.IsBroken));
                }
            }
        }

        public void RenderFrame(
            SKCanvas canvas,
            SkiaRigRenderer primaryRenderer,
            RigState primaryRig,
            RenderOptions renderOpts,
            float timeSeconds,
            int width,
            int height)
        {
            for (int i = 0; i < _composites.Count; i++)
                EvaluateFrame(_composites[i].Rig, _composites[i].Anim, timeSeconds);

            _frameSession?.EvaluateAtTime(timeSeconds);

            NameplateWidgetRenderer.RenderInViewport(
                canvas, width, height, _camX, _camY, _zoom,
                primaryRenderer, primaryRig, _placement, _ctx.PrimaryIsBroken,
                _compositeRenderList.Count > 0 ? _compositeRenderList : null,
                renderOpts, _ctx.WidgetState with { AnimationTime = timeSeconds }, _ctx.CommonAssets,
                exportFrameOverride: _frameSession);
        }

        public void Dispose()
        {
            _frameSession?.Dispose();
            foreach (var c in _composites) c.Renderer.Dispose();
            _composites.Clear();
        }
    }

    /// <summary>
    /// Renders a static banner texture inside the real in-game WBP_Nameplate_V2 widget to a PNG file.
    /// </summary>
    public static void ExportStaticBannerWidgetPng(
        byte[] bannerRgba,
        int width,
        int height,
        NameplateWidgetState widgetState,
        NameplateWidgetCommonAssets commonAssets,
        string outputPath,
        int outWidth = 1260,
        int outHeight = 500)
    {
        var srcInfo = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(srcInfo);
        Marshal.Copy(bannerRgba, 0, bmp.GetPixels(), width * height * 4);
        using var bannerImg = SKImage.FromBitmap(bmp)
            ?? throw new InvalidOperationException("Failed to create Skia image for static banner.");

        var dstInfo = new SKImageInfo(outWidth, outHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(dstInfo);
        surface.Canvas.Clear(SKColors.Transparent);
        NameplateWidgetRenderer.RenderStaticBannerInViewport(
            surface.Canvas, outWidth, outHeight, bannerImg, widgetState, commonAssets, paddingScale: 0.94f);

        using var snap = surface.Snapshot();
        using var encoded = snap.Encode(SKEncodedImageFormat.Png, 95);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
        using var fs = File.Create(outputPath);
        encoded.SaveTo(fs);
    }

    /// <summary>
    /// Encodes a sequence of RGBA sprite-sheet frames into a looping animated GIF with transparency.
    /// </summary>
    public static void ExportFlipbookGif(
        IReadOnlyList<SpriteSheetFrame> frames,
        float totalDurationSeconds,
        string outputPath)
    {
        if (frames == null || frames.Count == 0)
            throw new InvalidOperationException("No frames available to export.");

        int w = frames[0].Width;
        int h = frames[0].Height;
        int frameDelayCs = Math.Max(2, (int)MathF.Round((MathF.Max(0.2f, totalDurationSeconds) / frames.Count) * 100f));

        using var gif = new Image<Rgba32>(w, h);
        var gifMeta = gif.Metadata.GetGifMetadata();
        gifMeta.RepeatCount = 0;

        for (int i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            using var frameImg = Image.LoadPixelData<Rgba32>(f.RgbaBytes, f.Width, f.Height);
            if (f.Width != w || f.Height != h)
                frameImg.Mutate(x => x.Resize(w, h));

            var rootFrame = frameImg.Frames.RootFrame;
            var meta = rootFrame.Metadata.GetGifMetadata();
            meta.FrameDelay = frameDelayCs;
            meta.DisposalMethod = GifDisposalMethod.RestoreToBackground;

            if (i == 0)
            {
                gif.Frames.AddFrame(rootFrame);
                gif.Frames.RemoveFrame(0);
            }
            else
            {
                gif.Frames.AddFrame(rootFrame);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");
        var encoder = new GifEncoder
        {
            ColorTableMode = GifColorTableMode.Local,
            Quantizer = new OctreeQuantizer(new QuantizerOptions { MaxColors = 256 })
        };
        gif.Save(outputPath, encoder);
    }
}
