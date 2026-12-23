using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Sources;
using SkiaSharp;

namespace RivalsUIEditor.Core.Runtime;

public enum TitleQuality
{
    Normal = 0,
    Purple = 1,
    Orange = 2
}

public enum NameplateWidgetTextField
{
    None = 0,
    Level = 1,
    PlayerName = 2,
    Title = 3
}

public readonly record struct NameplateRigPlacement(float K, SKPoint Origin);

public readonly record struct NameplateWidgetHitBoxes(
    SKRect LevelRect,
    SKRect PlayerNameRect,
    SKRect TitleRect,
    float LevelBaselineY,
    float NameBaselineY,
    float TitleBaselineY);

/// <summary>
/// Cached common textures and fonts for the in-game nameplate widget preview.
/// Loaded once per GamePaksSource session (with clean geometric/system fallbacks when offline).
/// </summary>
public sealed class NameplateWidgetCommonAssets : IDisposable
{
    public const string NameBarTexturePackage = "/Game/Marvel/UI/Textures/Squad/Squad_V3/img_nameplate_bg";
    public const string CardMaskTexturePackage = "/Game/Marvel/UI/Textures/Show/Nameplate/img_nameplate";
    public const string CardMaskFallbackTexturePackage = "/Game/Marvel/UI/Textures/Show/Nameplate/img_nameplate_30000001";
    public const string PrimaryFontPackage = "/Game/Marvel/Font/Font_New/FONT_Refrigerator_Deluxe_Bold";
    public const string CjkFallbackFontPackage = "/Game/Marvel/Font/Font_New/FONT_CJK_Title_Bold";
    public const string LegendaryTitleMaskPackage = "/Game/Marvel/VFX/Textures/Common/Masks/T_Font_01_001_M";
    public const string LegendaryTitleMaskContainer = "pakchunkCommon-Windows.utoc";

    public SKImage? NameBarImage { get; private set; }
    public SKImage? CardMaskImage { get; private set; }
    public SKImage? LegendaryTitleRampDark { get; private set; }
    public SKImage? LegendaryTitleRampLight { get; private set; }
    public SKTypeface PrimaryTypeface { get; private set; }
    public SKTypeface? FallbackTypeface { get; private set; }
    public bool LoadedFromGamePaks { get; private set; }
    public bool HasGameFont { get; private set; }
    public bool HasGameTitleShaderMask { get; private set; }

    private bool _ownsPrimaryTypeface;
    private bool _ownsFallbackTypeface;
    private bool _disposed;

    public NameplateWidgetCommonAssets()
    {
        PrimaryTypeface = CreateSystemFallbackTypeface(out _ownsPrimaryTypeface);
        (LegendaryTitleRampDark, LegendaryTitleRampLight) = BakeLegendaryTitleRamps(null, 0, 0);
    }

    public static NameplateWidgetCommonAssets LoadFromSource(GamePaksSource? source, CancellationToken ct = default)
    {
        var assets = new NameplateWidgetCommonAssets();
        if (source == null) return assets;

        assets.LoadedFromGamePaks = true;

        // 1. Name bar texture (full resolution)
        var bar = source.TryDecodeTextureRgba(NameBarTexturePackage, maxDimension: 0, ct);
        if (bar.Success && bar.RgbaBytes != null && bar.Width > 0 && bar.Height > 0)
            assets.NameBarImage = CreateSkImageFromRgba(bar.RgbaBytes, bar.Width, bar.Height);

        // 2. Card mask texture (848 x 192 alpha mask from MI_MaskCut_Nameplate)
        var mask = source.TryDecodeTextureRgba(CardMaskTexturePackage, maxDimension: 0, ct);
        if (!mask.Success || mask.RgbaBytes == null)
            mask = source.TryDecodeTextureRgba(CardMaskFallbackTexturePackage, maxDimension: 0, ct);
        if (mask.Success && mask.RgbaBytes != null && mask.Width > 0 && mask.Height > 0)
            assets.CardMaskImage = CreateSkImageFromRgba(mask.RgbaBytes, mask.Width, mask.Height);

        // 3. Primary font: Refrigerator Deluxe Bold from game files (fallback to installed / system)
        byte[]? primaryFontBytes = source.TryExtractFontBytes(PrimaryFontPackage, ct);
        if (primaryFontBytes != null && primaryFontBytes.Length > 0)
        {
            var tf = TryCreateTypefaceFromBytes(primaryFontBytes);
            if (tf != null)
            {
                if (assets._ownsPrimaryTypeface) assets.PrimaryTypeface.Dispose();
                assets.PrimaryTypeface = tf;
                assets._ownsPrimaryTypeface = true;
                assets.HasGameFont = true;
            }
        }

        // 4. Optional CJK fallback font
        byte[]? cjkFontBytes = source.TryExtractFontBytes(CjkFallbackFontPackage, ct);
        if (cjkFontBytes != null && cjkFontBytes.Length > 0)
        {
            var tf = TryCreateTypefaceFromBytes(cjkFontBytes);
            if (tf != null)
            {
                assets.FallbackTypeface = tf;
                assets._ownsFallbackTypeface = true;
            }
        }

        // 5. Legendary title animated shader mask (T_Font_01_001_M used by MI_ColorFont_Bright)
        var titleMask = source.TryDecodeTextureFromContainer(LegendaryTitleMaskPackage, LegendaryTitleMaskContainer, maxDimension: 0, ct);
        if (!titleMask.Success || titleMask.RgbaBytes == null)
            titleMask = source.TryDecodeTextureRgba(LegendaryTitleMaskPackage, maxDimension: 0, ct);
        if (titleMask.Success && titleMask.RgbaBytes != null && titleMask.Width > 0 && titleMask.Height > 0)
        {
            var (darkRamp, lightRamp) = BakeLegendaryTitleRamps(titleMask.RgbaBytes, titleMask.Width, titleMask.Height);
            if (darkRamp != null && lightRamp != null)
            {
                assets.LegendaryTitleRampDark?.Dispose();
                assets.LegendaryTitleRampLight?.Dispose();
                assets.LegendaryTitleRampDark = darkRamp;
                assets.LegendaryTitleRampLight = lightRamp;
                assets.HasGameTitleShaderMask = true;
            }
            else
            {
                darkRamp?.Dispose();
                lightRamp?.Dispose();
            }
        }

        return assets;
    }

    /// <summary>
    /// Pre-bakes MI_ColorFont_Bright's MF_3SmoothStepColorPure color ramp onto the T_Font_01_001_M grayscale mask
    /// (or a procedural slanted cosine-wave fallback when game paks are unavailable).
    /// Colors match MarvelHeroTitleData EItemQualityType::ORANGE in linear RGB converted to sRGB.
    /// </summary>
    private static (SKImage? Dark, SKImage? Light) BakeLegendaryTitleRamps(byte[]? maskRgba, int width, int height)
    {
        bool procedural = maskRgba == null || width <= 0 || height <= 0 || maskRgba.Length < width * height * 4;
        int w = procedural ? 256 : width;
        int h = procedural ? 64 : height;
        int pixelCount = w * h;

        byte[] darkBytes = new byte[pixelCount * 4];
        byte[] lightBytes = new byte[pixelCount * 4];

        // Exact MI_ColorFont_Bright / MarvelHeroTitleData (EItemQualityType::ORANGE) linear RGB colors:
        // Dark bg: Step1=(1.0, 0.815, 0.053) #FFE941, Step2=(1.0, 0.552, 0.0) #FFC400, Step3=(1.0, 0.250, 0.0) #FF8900
        // Light bg: Step1=(0.88, 0.584, 0.0) #F1C900, Step2=(0.913, 0.371, 0.0) #F5A400, Step3=(0.855, 0.202, 0.0) #EE7C00
        const float d1R = 1.000f, d1G = 0.815f, d1B = 0.053f;
        const float d2R = 1.000f, d2G = 0.552f, d2B = 0.000f;
        const float d3R = 1.000f, d3G = 0.250f, d3B = 0.000f;

        const float l1R = 0.880f, l1G = 0.584f, l1B = 0.000f;
        const float l2R = 0.913f, l2G = 0.371f, l2B = 0.000f;
        const float l3R = 0.855f, l3G = 0.202f, l3B = 0.000f;

        // Precompute 256-entry LUTs for fast, exact linear->sRGB smoothstep baking
        Span<byte> darkLutR = stackalloc byte[256];
        Span<byte> darkLutG = stackalloc byte[256];
        Span<byte> darkLutB = stackalloc byte[256];
        Span<byte> lightLutR = stackalloc byte[256];
        Span<byte> lightLutG = stackalloc byte[256];
        Span<byte> lightLutB = stackalloc byte[256];

        for (int i = 0; i < 256; i++)
        {
            float m = i / 255f;
            // MI_ColorFont_Bright: Step3=1.0, Step3_Smooth=0.8 -> [0.20..1.0]; Step1=1.0, Step1_Smooth=0.356 -> [0.644..1.0]
            float wMid = SmoothStep(0.20f, 1.00f, m);
            float wHi = SmoothStep(0.644f, 1.00f, m);

            float dr = Lerp(Lerp(d3R, d2R, wMid), d1R, wHi);
            float dg = Lerp(Lerp(d3G, d2G, wMid), d1G, wHi);
            float db = Lerp(Lerp(d3B, d2B, wMid), d1B, wHi);
            darkLutR[i] = LinearToSrgbByte(dr);
            darkLutG[i] = LinearToSrgbByte(dg);
            darkLutB[i] = LinearToSrgbByte(db);

            float lr = Lerp(Lerp(l3R, l2R, wMid), l1R, wHi);
            float lg = Lerp(Lerp(l3G, l2G, wMid), l1G, wHi);
            float lb = Lerp(Lerp(l3B, l2B, wMid), l1B, wHi);
            lightLutR[i] = LinearToSrgbByte(lr);
            lightLutG[i] = LinearToSrgbByte(lg);
            lightLutB[i] = LinearToSrgbByte(lb);
        }

        if (procedural)
        {
            for (int y = 0; y < h; y++)
            {
                float v = y / (float)h;
                int rowOff = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    float u = x / (float)w;
                    float wave = 0.5f + 0.5f * MathF.Cos(2f * MathF.PI * (u - 0.18f * v));
                    int idx = Math.Clamp((int)MathF.Round(MathF.Pow(wave, 2.2f) * 255f), 0, 255);
                    int o = rowOff + x * 4;
                    darkBytes[o] = darkLutR[idx];
                    darkBytes[o + 1] = darkLutG[idx];
                    darkBytes[o + 2] = darkLutB[idx];
                    darkBytes[o + 3] = 255;

                    lightBytes[o] = lightLutR[idx];
                    lightBytes[o + 1] = lightLutG[idx];
                    lightBytes[o + 2] = lightLutB[idx];
                    lightBytes[o + 3] = 255;
                }
            }
        }
        else
        {
            for (int p = 0; p < pixelCount; p++)
            {
                int o = p * 4;
                byte idx = maskRgba![o]; // T_Font_01_001_M is grayscale (R=G=B) linear mask
                darkBytes[o] = darkLutR[idx];
                darkBytes[o + 1] = darkLutG[idx];
                darkBytes[o + 2] = darkLutB[idx];
                darkBytes[o + 3] = 255;

                lightBytes[o] = lightLutR[idx];
                lightBytes[o + 1] = lightLutG[idx];
                lightBytes[o + 2] = lightLutB[idx];
                lightBytes[o + 3] = 255;
            }
        }

        return (CreateSkImageFromRgba(darkBytes, w, h), CreateSkImageFromRgba(lightBytes, w, h));
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    private static byte LinearToSrgbByte(float linear)
    {
        float c = Math.Clamp(linear, 0f, 1f);
        float srgb = c <= 0.0031308f
            ? c * 12.92f
            : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp((int)MathF.Round(srgb * 255f), 0, 255);
    }

    internal static SKImage? CreateSkImageFromRgba(byte[] rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || rgba.Length < width * height * 4) return null;
        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        using var bmp = new SKBitmap(info);
        Marshal.Copy(rgba, 0, bmp.GetPixels(), width * height * 4);
        return SKImage.FromBitmap(bmp);
    }

    private static SKTypeface? TryCreateTypefaceFromBytes(byte[] bytes)
    {
        try
        {
            using var data = SKData.CreateCopy(bytes);
            return SKTypeface.FromData(data);
        }
        catch
        {
            return null;
        }
    }

    private static SKTypeface CreateSystemFallbackTypeface(out bool owns)
    {
        // Try installed Refrigerator Deluxe first, then condensed bold sans fonts
        string[] families =
        {
            "Refrigerator Deluxe",
            "Refrigerator Deluxe Bold",
            "Bahnschrift",
            "DIN Condensed",
            "Franklin Gothic Medium",
            "Arial Narrow",
            "Segoe UI"
        };

        foreach (var fam in families)
        {
            var tf = SKTypeface.FromFamilyName(fam, SKFontStyleWeight.Bold, SKFontStyleWidth.Condensed, SKFontStyleSlant.Upright)
                     ?? SKTypeface.FromFamilyName(fam, SKFontStyle.Bold);
            if (tf != null && tf.FamilyName.Contains(fam.Split(' ')[0], StringComparison.OrdinalIgnoreCase))
            {
                owns = true;
                return tf;
            }
            tf?.Dispose();
        }

        owns = false;
        return SKTypeface.Default;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NameBarImage?.Dispose();
        NameBarImage = null;
        CardMaskImage?.Dispose();
        CardMaskImage = null;
        LegendaryTitleRampDark?.Dispose();
        LegendaryTitleRampDark = null;
        LegendaryTitleRampLight?.Dispose();
        LegendaryTitleRampLight = null;
        if (_ownsPrimaryTypeface) PrimaryTypeface.Dispose();
        if (_ownsFallbackTypeface) FallbackTypeface?.Dispose();
        FallbackTypeface = null;
    }
}

/// <summary>
/// Loaded static texture or animated Spine rigs for a single seasonal nameplate frame (MarvelNameplateFrameTable row).
/// </summary>
public sealed class NameplateWidgetFrameAssets : IDisposable
{
    public NameplateFrameDescriptor Descriptor { get; }
    public SKImage? StaticImage { get; private set; }
    public RigDocument? MainRigDoc { get; private set; }
    public RigState? MainRigState { get; private set; }
    public AnimationData? MainAnimation { get; private set; }
    public SkiaRigRenderer? MainRenderer { get; private set; }
    public NameplateRigPlacement MainPlacement { get; private set; }

    public RigDocument? DiRigDoc { get; private set; }
    public RigState? DiRigState { get; private set; }
    public AnimationData? DiAnimation { get; private set; }
    public SkiaRigRenderer? DiRenderer { get; private set; }
    public NameplateRigPlacement DiPlacement { get; private set; }

    public SKImage? DynamicFallbackBarImage { get; private set; }

    private bool _disposed;

    private NameplateWidgetFrameAssets(NameplateFrameDescriptor descriptor)
    {
        Descriptor = descriptor;
    }

    public static async Task<NameplateWidgetFrameAssets> LoadAsync(
        GamePaksSource source,
        NameplateFrameDescriptor descriptor,
        CancellationToken ct = default)
    {
        var assets = new NameplateWidgetFrameAssets(descriptor);
        if (!descriptor.IsDynamic)
        {
            if (!string.IsNullOrWhiteSpace(descriptor.StaticImagePackage))
            {
                var tex = await Task.Run(() =>
                    source.TryDecodeTextureRgba(descriptor.StaticImagePackage, maxDimension: 0, ct), ct);
                if (tex.Success && tex.RgbaBytes != null)
                    assets.StaticImage = NameplateWidgetCommonAssets.CreateSkImageFromRgba(tex.RgbaBytes, tex.Width, tex.Height);
            }
            return assets;
        }

        // Dynamic frame: 1) Main rig centred on (420, 138)
        if (!string.IsNullOrWhiteSpace(descriptor.DynamicMainSkeletonPackage) &&
            !string.IsNullOrWhiteSpace(descriptor.DynamicMainAtlasPackage))
        {
            var mainDoc = await source.TryLoadSpineDocumentByPathsAsync(
                descriptor.DynamicMainSkeletonPackage, descriptor.DynamicMainAtlasPackage, ct);
            if (mainDoc != null)
            {
                var setup = new RigState(mainDoc);
                setup.SetToSetupPose();
                setup.UpdateWorldTransform();
                assets.MainPlacement = NameplateWidgetRenderer.PlaceRig(setup, NameplateWidgetRenderer.FrameMainCentre);
                assets.MainRigDoc = mainDoc;
                assets.MainRigState = setup;
                assets.MainAnimation = mainDoc.FindAnimation("Anim_Loop") ?? mainDoc.Animations.FirstOrDefault();
                assets.MainRenderer = new SkiaRigRenderer();
                assets.EvaluateRig(assets.MainRigState, assets.MainAnimation, 0f);
            }
        }

        // Dynamic frame: 2) Optional Di rig centred on (420, 137), else DynamicData.Image
        if (descriptor.HasDiRig)
        {
            var diDoc = await source.TryLoadSpineDocumentByPathsAsync(
                descriptor.DynamicDiSkeletonPackage, descriptor.DynamicDiAtlasPackage, ct);
            if (diDoc != null)
            {
                var setup = new RigState(diDoc);
                setup.SetToSetupPose();
                setup.UpdateWorldTransform();
                assets.DiPlacement = NameplateWidgetRenderer.PlaceRig(setup, NameplateWidgetRenderer.FrameDiCentre);
                assets.DiRigDoc = diDoc;
                assets.DiRigState = setup;
                assets.DiAnimation = diDoc.FindAnimation("Anim_Loop") ?? diDoc.Animations.FirstOrDefault();
                assets.DiRenderer = new SkiaRigRenderer();
                assets.EvaluateRig(assets.DiRigState, assets.DiAnimation, 0f);
            }
        }

        if (assets.DiRigState == null && !string.IsNullOrWhiteSpace(descriptor.DynamicFallbackBarImagePackage))
        {
            var tex = await Task.Run(() =>
                source.TryDecodeTextureRgba(descriptor.DynamicFallbackBarImagePackage, maxDimension: 0, ct), ct);
            if (tex.Success && tex.RgbaBytes != null)
                assets.DynamicFallbackBarImage = NameplateWidgetCommonAssets.CreateSkImageFromRgba(tex.RgbaBytes, tex.Width, tex.Height);
        }

        return assets;
    }

    public void EvaluateAtTime(float timeSeconds)
    {
        if (_disposed) return;
        if (MainRigState != null) EvaluateRig(MainRigState, MainAnimation, timeSeconds);
        if (DiRigState != null) EvaluateRig(DiRigState, DiAnimation, timeSeconds);
    }

    /// <summary>
    /// Creates an isolated export clone sharing immutable SKImages & RigDocuments, with fresh RigStates & renderers
    /// so offscreen GIF/PNG exports never race with the live preview thread.
    /// </summary>
    public NameplateWidgetFrameExportSession CreateExportSession()
    {
        return new NameplateWidgetFrameExportSession(this);
    }

    private void EvaluateRig(RigState state, AnimationData? anim, float timeSeconds)
    {
        state.SetToSetupPose();
        if (anim != null)
            RigEvaluator.ApplyAnimation(state, anim, timeSeconds, loop: true);
        state.UpdateWorldTransform();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StaticImage?.Dispose();
        StaticImage = null;
        DynamicFallbackBarImage?.Dispose();
        DynamicFallbackBarImage = null;
        MainRenderer?.Dispose();
        MainRenderer = null;
        DiRenderer?.Dispose();
        DiRenderer = null;
    }
}

public sealed class NameplateWidgetFrameExportSession : IDisposable
{
    public NameplateFrameDescriptor Descriptor { get; }
    public SKImage? StaticImage { get; }
    public SKImage? DynamicFallbackBarImage { get; }
    public RigState? MainRigState { get; }
    public AnimationData? MainAnimation { get; }
    public SkiaRigRenderer? MainRenderer { get; }
    public NameplateRigPlacement MainPlacement { get; }

    public RigState? DiRigState { get; }
    public AnimationData? DiAnimation { get; }
    public SkiaRigRenderer? DiRenderer { get; }
    public NameplateRigPlacement DiPlacement { get; }

    public NameplateWidgetFrameExportSession(NameplateWidgetFrameAssets source)
    {
        Descriptor = source.Descriptor;
        StaticImage = source.StaticImage;
        DynamicFallbackBarImage = source.DynamicFallbackBarImage;

        if (source.MainRigDoc != null)
        {
            MainRigState = new RigState(source.MainRigDoc);
            MainAnimation = source.MainAnimation;
            MainRenderer = new SkiaRigRenderer();
            MainPlacement = source.MainPlacement;
        }
        if (source.DiRigDoc != null)
        {
            DiRigState = new RigState(source.DiRigDoc);
            DiAnimation = source.DiAnimation;
            DiRenderer = new SkiaRigRenderer();
            DiPlacement = source.DiPlacement;
        }
    }

    public void EvaluateAtTime(float timeSeconds)
    {
        if (MainRigState != null)
        {
            MainRigState.SetToSetupPose();
            if (MainAnimation != null) RigEvaluator.ApplyAnimation(MainRigState, MainAnimation, timeSeconds, loop: true);
            MainRigState.UpdateWorldTransform();
        }
        if (DiRigState != null)
        {
            DiRigState.SetToSetupPose();
            if (DiAnimation != null) RigEvaluator.ApplyAnimation(DiRigState, DiAnimation, timeSeconds, loop: true);
            DiRigState.UpdateWorldTransform();
        }
    }

    public void Dispose()
    {
        MainRenderer?.Dispose();
        DiRenderer?.Dispose();
    }
}

public sealed record NameplateWidgetState(
    string Level,
    string PlayerName,
    bool IsSelf,
    string Title,
    TitleQuality Quality,
    NameplateWidgetFrameAssets? Frame,
    SKImage? MoodSticker = null,
    float AnimationTime = 0f);

/// <summary>
/// Renders the full in-game WBP_Nameplate_V2 widget (card mask, name bar, static/dynamic seasonal frame,
/// level/separator/playername/title text row, and 3D unmasked "Broken" layer) in SkiaSharp.
/// Shared by both the live Export preview monitor and offscreen PNG/GIF preview exports.
/// </summary>
public static class NameplateWidgetRenderer
{
    // Card space (§1): origin at card top-left, Y down
    public const float CardWidth = 848f;
    public const float CardHeight = 240f;
    public const float ArtHeight = 192f;
    public const float OverhangMargin = 80f;

    // Fit centres (§3)
    public static readonly SKPoint NameplateCentre = new(-12f, 242f);
    public static readonly SKPoint Nameplate3DCentre = new(-12f, 243f);
    public static readonly SKPoint FrameMainCentre = new(420f, 138f);
    public static readonly SKPoint FrameDiCentre = new(420f, 137f);

    // Rects in card space (§2, §5, §6)
    public static readonly SKRect ArtRect = SKRect.Create(0f, 0f, 848f, 192f);
    public static readonly SKRect NameBarRect = SKRect.Create(-12f, 190f, 814f, 50f);
    public static readonly SKRect StaticFrameRect = SKRect.Create(-38f, -5f, 920f, 250f);
    public static readonly SKRect DynamicFallbackBarRect = SKRect.Create(-38f, 189f, 920f, 52f);
    public static readonly SKRect FramedExportRect = SKRect.Create(-OverhangMargin, -OverhangMargin, CardWidth + OverhangMargin * 2f, CardHeight + OverhangMargin * 2f);

    // Text layout constants (§6)
    public const float TextRowCenterY = 215f;
    public const float LevelStartX = 12f;
    public const float LevelFontSize = 44f;
    public const float NameFontSize = 40f;
    public const float NameTrackingPx = -0.8f; // tracking -20 (-0.8 px per letter)
    public const float NameMaxWidth = 664f;
    public const float TitleRightEdgeX = 785f;
    public const float TitleFontSize = 40f;
    public const float TitleMaxWidth = 490f;

    // Colours (§6)
    public static readonly SKColor ColorLevel = SKColor.Parse("#BEBFCB");
    public static readonly SKColor ColorSeparator = new(0x9F, 0xA1, 0xCA, 102); // #9FA1CA @ 40%
    public static readonly SKColor ColorNameSelf = SKColor.Parse("#D0C38C");
    public static readonly SKColor ColorNameOther = SKColor.Parse("#BEBFCB");
    public static readonly SKColor ColorTitleNormal = SKColor.Parse("#BEBFCB");
    public static readonly SKColor ColorTitlePurpleDark = SKColor.Parse("#CF96FF");
    public static readonly SKColor ColorTitlePurpleLight = SKColor.Parse("#A659E7");

    // MI_ColorFont_Bright UV tiling & panning parameters (EItemQualityType::ORANGE / Legendary title)
    public const float LegendaryTitleTileU = 1.3f;
    public const float LegendaryTitleTileV = 0.4f;
    public const float LegendaryTitlePanSpeedU = -0.25f; // cycles/sec (pans horizontally left-to-right, 4.0s seamless loop)

    private static readonly SKColor[] OrangeGradientDark =
    {
        SKColor.Parse("#FF8900"),
        SKColor.Parse("#FFC400"),
        SKColor.Parse("#FFE941")
    };

    private static readonly SKColor[] OrangeGradientLight =
    {
        SKColor.Parse("#EE7C00"),
        SKColor.Parse("#F5A400"),
        SKColor.Parse("#F1C900")
    };

    private static readonly float[] OrangeGradientStops = { 0f, 0.5f, 1f };

    /// <summary>
    /// Computes the setup-pose bounding box of EVERY region and mesh attachment, INCLUDING invisible `box` pins (§3).
    /// Must be called on a fresh setup-pose RigState after UpdateWorldTransform().
    /// </summary>
    public static SKRect SetupBounds(RigState setupPose)
    {
        float minX = float.PositiveInfinity, minY = float.PositiveInfinity;
        float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity;
        float[] scratch = new float[64];

        for (int i = 0; i < setupPose.Slots.Length; i++)
        {
            var slot = setupPose.Slots[i];
            var att = slot.Attachment;
            if (att == null) continue;

            if (att is RegionAttachment reg)
            {
                RigEvaluator.ComputeRegionWorldVertices(reg, slot.Bone, scratch.AsSpan(0, 8));
                AccumulateBounds(scratch.AsSpan(0, 8), ref minX, ref minY, ref maxX, ref maxY);
            }
            else if (att is MeshAttachment mesh && mesh.VertexData.WorldVerticesLength >= 6)
            {
                int wLen = mesh.VertexData.WorldVerticesLength;
                if (scratch.Length < wLen) scratch = new float[wLen];
                RigEvaluator.ComputeWorldVertices(setupPose, mesh, slot, scratch.AsSpan(0, wLen));
                AccumulateBounds(scratch.AsSpan(0, wLen), ref minX, ref minY, ref maxX, ref maxY);
            }
        }

        if (!float.IsFinite(minX) || maxX - minX < 1e-3f || maxY - minY < 1e-3f)
            return new SKRect(-1000f, -500f, 1000f, 500f);

        return new SKRect(minX, minY, maxX, maxY);
    }

    /// <summary>
    /// Fits the setup-pose bounds into a 2000 × 1000 box (uniform scale) and centres them on <paramref name="centre"/> (§3).
    /// </summary>
    public static NameplateRigPlacement PlaceRig(RigState setupPose, SKPoint centre)
    {
        var b = SetupBounds(setupPose);
        return PlaceBounds(b, centre);
    }

    public static NameplateRigPlacement PlaceDocument(RigDocument doc, SKPoint centre)
    {
        var setup = new RigState(doc);
        setup.SetToSetupPose();
        setup.UpdateWorldTransform();
        return PlaceRig(setup, centre);
    }

    public static NameplateRigPlacement PlaceBounds(SKRect bounds, SKPoint centre)
    {
        float w = MathF.Max(1e-3f, bounds.Width);
        float h = MathF.Max(1e-3f, bounds.Height);
        float k = MathF.Min(2000f / w, 1000f / h);
        return new NameplateRigPlacement(k, new SKPoint(centre.X - bounds.MidX * k, centre.Y + bounds.MidY * k));
    }

    private static void AccumulateBounds(ReadOnlySpan<float> xy, ref float minX, ref float minY, ref float maxX, ref float maxY)
    {
        for (int i = 0; i + 1 < xy.Length; i += 2)
        {
            float x = xy[i], y = xy[i + 1];
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }
    }

    /// <summary>
    /// Renders the complete 5-layer widget around the edited rig using the viewport's rig-space camera (§7).
    /// </summary>
    public static RenderMetrics RenderInViewport(
        SKCanvas canvas,
        float viewportWidth,
        float viewportHeight,
        float camX,
        float camY,
        float zoom,
        SkiaRigRenderer primaryRenderer,
        RigState primaryRig,
        NameplateRigPlacement platePlacement,
        bool primaryIsBroken,
        IReadOnlyList<(SkiaRigRenderer Renderer, RigState Rig, bool BehindActive, bool IsBroken)>? compositeLayers,
        RenderOptions baseOptions,
        NameplateWidgetState widgetState,
        NameplateWidgetCommonAssets commonAssets,
        NameplateWidgetFrameExportSession? exportFrameOverride = null,
        NameplateWidgetTextField hoveredField = NameplateWidgetTextField.None,
        NameplateWidgetTextField editingField = NameplateWidgetTextField.None)
    {
        // Card transform from rig camera (§7):
        float cardZoom = zoom / MathF.Max(1e-5f, platePlacement.K);
        float cardX = viewportWidth * 0.5f + camX - platePlacement.Origin.X * cardZoom;
        float cardY = viewportHeight * 0.5f + camY - platePlacement.Origin.Y * cardZoom;

        var plateOpts = new RenderOptions
        {
            ShowImages = baseOptions.ShowImages,
            ShowBones = false,
            ShowMeshWireframe = false,
            ShowClippingMasks = false,
            ShowNameplateFrame = false,
            ClipToNameplateCutout = false,
            UseClipping = baseOptions.UseClipping,
            DisableConstraints = baseOptions.DisableConstraints,
            SilhouetteMode = baseOptions.SilhouetteMode,
            GhostingEnabled = false,
            FlipX = false,
            SelectedBoneIndex = -1,
            SelectedSlotIndex = -1
        };

        var metrics = new RenderMetrics();

        // ---------------------------------------------------------------------
        // LAYER 1: Nameplate rig (+ non-Broken 3D composite layers), MASKED (§2, §4)
        // ---------------------------------------------------------------------
        // Clip strictly to ArtRect inside SaveLayer so zero pixels outside (0,0,848,192) can bypass DstIn!
        var maskScreenBounds = new SKRect(
            cardX + ArtRect.Left * cardZoom,
            cardY + ArtRect.Top * cardZoom,
            cardX + ArtRect.Right * cardZoom,
            cardY + ArtRect.Bottom * cardZoom);

        int layerSave = canvas.SaveLayer(maskScreenBounds, null);
        canvas.ClipRect(maskScreenBounds, SKClipOperation.Intersect, antialias: true);

        if (compositeLayers != null)
        {
            for (int i = 0; i < compositeLayers.Count; i++)
            {
                var l = compositeLayers[i];
                if (l.BehindActive && !l.IsBroken)
                    l.Renderer.Render(canvas, l.Rig, viewportWidth, viewportHeight, camX, camY, zoom, plateOpts);
            }
        }

        if (!primaryIsBroken)
            metrics = primaryRenderer.Render(canvas, primaryRig, viewportWidth, viewportHeight, camX, camY, zoom, plateOpts);

        if (compositeLayers != null)
        {
            for (int i = 0; i < compositeLayers.Count; i++)
            {
                var l = compositeLayers[i];
                if (!l.BehindActive && !l.IsBroken)
                    l.Renderer.Render(canvas, l.Rig, viewportWidth, viewportHeight, camX, camY, zoom, plateOpts);
            }
        }

        // Apply §4 card mask using SKBlendMode.DstIn
        canvas.Save();
        canvas.Translate(cardX, cardY);
        canvas.Scale(cardZoom, cardZoom);
        DrawCardMaskDstIn(canvas, commonAssets.CardMaskImage);
        canvas.Restore();

        canvas.RestoreToCount(layerSave);

        // ---------------------------------------------------------------------
        // LAYER 2: Name bar (-12, 190, 814, 50)
        // ---------------------------------------------------------------------
        canvas.Save();
        canvas.Translate(cardX, cardY);
        canvas.Scale(cardZoom, cardZoom);
        DrawNameBar(canvas, commonAssets.NameBarImage);
        canvas.Restore();

        // ---------------------------------------------------------------------
        // LAYER 3: Seasonal frame (draws OVER name bar and UNDER text) (§5)
        // ---------------------------------------------------------------------
        if (exportFrameOverride != null)
        {
            DrawFrameExportSession(canvas, viewportWidth, viewportHeight, cardX, cardY, cardZoom, exportFrameOverride);
        }
        else if (widgetState.Frame != null)
        {
            DrawFrameAssets(canvas, viewportWidth, viewportHeight, cardX, cardY, cardZoom, widgetState.Frame);
        }

        // ---------------------------------------------------------------------
        // LAYER 4: Level, separator, name, mood sticker, title (§6)
        // ---------------------------------------------------------------------
        bool isDarkBg = exportFrameOverride?.Descriptor.IsDarkBg
                        ?? widgetState.Frame?.Descriptor.IsDarkBg
                        ?? true;

        canvas.Save();
        canvas.Translate(cardX, cardY);
        canvas.Scale(cardZoom, cardZoom);
        DrawTextRow(canvas, widgetState, commonAssets, isDarkBg, hoveredField, editingField);
        canvas.Restore();

        // ---------------------------------------------------------------------
        // LAYER 5: 3D nameplates only: "Broken" rig, NOT masked (§2)
        // ---------------------------------------------------------------------
        if (primaryIsBroken)
            metrics = primaryRenderer.Render(canvas, primaryRig, viewportWidth, viewportHeight, camX, camY, zoom, plateOpts);

        if (compositeLayers != null)
        {
            for (int i = 0; i < compositeLayers.Count; i++)
            {
                var l = compositeLayers[i];
                if (l.IsBroken)
                    l.Renderer.Render(canvas, l.Rig, viewportWidth, viewportHeight, camX, camY, zoom, plateOpts);
            }
        }

        return metrics;
    }

    /// <summary>
    /// Renders the real in-game WBP_Nameplate_V2 widget around a static banner texture (img_nameplate_*),
    /// auto-fitted inside the given viewport bounds with the exact same card mask, name bar, seasonal frame,
    /// and typography used for animated Spine nameplates.
    /// </summary>
    public static void RenderStaticBannerInViewport(
        SKCanvas canvas,
        float viewportWidth,
        float viewportHeight,
        SKImage bannerImage,
        NameplateWidgetState widgetState,
        NameplateWidgetCommonAssets commonAssets,
        float paddingScale = 0.90f)
    {
        var rect = FramedExportRect;
        float cardZoom = MathF.Min(viewportWidth / rect.Width, viewportHeight / rect.Height) * paddingScale;
        float cardX = viewportWidth * 0.5f - rect.MidX * cardZoom;
        float cardY = viewportHeight * 0.5f - rect.MidY * cardZoom;

        // ---------------------------------------------------------------------
        // LAYER 1: Static banner texture fitted to ArtRect (0, 0, 848, 192), MASKED (§2, §4)
        // ---------------------------------------------------------------------
        var maskScreenBounds = new SKRect(
            cardX + ArtRect.Left * cardZoom,
            cardY + ArtRect.Top * cardZoom,
            cardX + ArtRect.Right * cardZoom,
            cardY + ArtRect.Bottom * cardZoom);

        int layerSave = canvas.SaveLayer(maskScreenBounds, null);
        canvas.ClipRect(maskScreenBounds, SKClipOperation.Intersect, antialias: true);

        canvas.Save();
        canvas.Translate(cardX, cardY);
        canvas.Scale(cardZoom, cardZoom);
        using (var imgPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High })
        {
            canvas.DrawImage(bannerImage, ArtRect, imgPaint);
        }
        DrawCardMaskDstIn(canvas, commonAssets.CardMaskImage);
        canvas.Restore();

        canvas.RestoreToCount(layerSave);

        // ---------------------------------------------------------------------
        // LAYER 2: Name bar (-12, 190, 814, 50)
        // ---------------------------------------------------------------------
        canvas.Save();
        canvas.Translate(cardX, cardY);
        canvas.Scale(cardZoom, cardZoom);
        DrawNameBar(canvas, commonAssets.NameBarImage);
        canvas.Restore();

        // ---------------------------------------------------------------------
        // LAYER 3: Seasonal frame (draws OVER name bar and UNDER text) (§5)
        // ---------------------------------------------------------------------
        if (widgetState.Frame != null)
        {
            DrawFrameAssets(canvas, viewportWidth, viewportHeight, cardX, cardY, cardZoom, widgetState.Frame);
        }

        // ---------------------------------------------------------------------
        // LAYER 4: Level, separator, name, mood sticker, title (§6)
        // ---------------------------------------------------------------------
        bool isDarkBg = widgetState.Frame?.Descriptor.IsDarkBg ?? true;

        canvas.Save();
        canvas.Translate(cardX, cardY);
        canvas.Scale(cardZoom, cardZoom);
        DrawTextRow(canvas, widgetState, commonAssets, isDarkBg, NameplateWidgetTextField.None, NameplateWidgetTextField.None);
        canvas.Restore();
    }

    /// <summary>
    /// Computes the camera (camX, camY, zoom) that frames the entire widget card + frame overhang
    /// into an output surface of (outWidth × outHeight).
    /// </summary>
    public static (float CamX, float CamY, float Zoom) ComputeFramedCamera(
        NameplateRigPlacement platePlacement,
        float outWidth,
        float outHeight,
        float paddingScale = 0.96f)
    {
        var rect = FramedExportRect;
        float cardZoom = MathF.Min(outWidth / rect.Width, outHeight / rect.Height) * paddingScale;
        float cardX = outWidth * 0.5f - rect.MidX * cardZoom;
        float cardY = outHeight * 0.5f - rect.MidY * cardZoom;

        float zoom = cardZoom * platePlacement.K;
        float camX = cardX - outWidth * 0.5f + platePlacement.Origin.X * cardZoom;
        float camY = cardY - outHeight * 0.5f + platePlacement.Origin.Y * cardZoom;
        return (camX, camY, zoom);
    }

    public static void CardToScreen(
        float cardPtX, float cardPtY,
        float viewportWidth, float viewportHeight,
        float camX, float camY, float zoom,
        NameplateRigPlacement platePlacement,
        out float screenX, out float screenY, out float cardZoom)
    {
        cardZoom = zoom / MathF.Max(1e-5f, platePlacement.K);
        float cardX = viewportWidth * 0.5f + camX - platePlacement.Origin.X * cardZoom;
        float cardY = viewportHeight * 0.5f + camY - platePlacement.Origin.Y * cardZoom;
        screenX = cardX + cardPtX * cardZoom;
        screenY = cardY + cardPtY * cardZoom;
    }

    public static bool ScreenToCard(
        float screenX, float screenY,
        float viewportWidth, float viewportHeight,
        float camX, float camY, float zoom,
        NameplateRigPlacement platePlacement,
        out float cardPtX, out float cardPtY)
    {
        float cardZoom = zoom / MathF.Max(1e-5f, platePlacement.K);
        if (cardZoom <= 1e-5f)
        {
            cardPtX = 0f;
            cardPtY = 0f;
            return false;
        }
        float cardX = viewportWidth * 0.5f + camX - platePlacement.Origin.X * cardZoom;
        float cardY = viewportHeight * 0.5f + camY - platePlacement.Origin.Y * cardZoom;
        cardPtX = (screenX - cardX) / cardZoom;
        cardPtY = (screenY - cardY) / cardZoom;
        return true;
    }

    /// <summary>
    /// Computes exact card-space bounding rectangles for Level, PlayerName, and Title so the preview viewport
    /// can show an I-beam cursor, hover outline, and inline editing TextBox aligned pixel-for-pixel.
    /// </summary>
    public static NameplateWidgetHitBoxes ComputeTextHitBoxes(
        NameplateWidgetState state,
        NameplateWidgetCommonAssets assets)
    {
        using var levelFont = CreateFont(assets.PrimaryTypeface, LevelFontSize);
        using var nameFont = CreateFont(assets.PrimaryTypeface, NameFontSize);
        using var titleFont = CreateFont(assets.PrimaryTypeface, TitleFontSize);

        float levelBaseline = ComputeBaseline(levelFont);
        float nameBaseline = ComputeBaseline(nameFont);
        float titleBaseline = ComputeBaseline(titleFont);

        string levelText = NormalizeLevelText(state.Level);
        string nameText = state.PlayerName ?? string.Empty;
        string titleText = state.Title ?? string.Empty;

        float levelWidth = MeasureTrackedText(levelText, assets, LevelFontSize, 0f);
        float levelEnd = LevelStartX + levelWidth;
        float levelHitW = MathF.Max(levelWidth, 42f);
        var levelRect = new SKRect(LevelStartX - 4f, 193f, LevelStartX + levelHitW + 4f, 237f);

        float sepX = levelEnd + 6f;
        float nameStartX = sepX + 2f + 6f;
        float nameWidth = MathF.Min(NameMaxWidth, MeasureTrackedText(nameText, assets, NameFontSize, NameTrackingPx));
        float nameHitW = Math.Clamp(MathF.Max(nameWidth, 120f), 80f, NameMaxWidth);
        var nameRect = new SKRect(nameStartX - 4f, 193f, MathF.Min(nameStartX + nameHitW + 4f, TitleRightEdgeX - 80f), 237f);

        float afterNameX = nameStartX + nameWidth;
        if (state.MoodSticker != null)
            afterNameX += 10f + 100f;

        float maxTitleAvail = MathF.Min(TitleMaxWidth, MathF.Max(60f, TitleRightEdgeX - (afterNameX + 14f)));
        float titleWidth = MathF.Min(maxTitleAvail, MeasureTrackedText(titleText, assets, TitleFontSize, 0f));
        float titleHitW = MathF.Min(maxTitleAvail, MathF.Max(titleWidth, 140f));
        var titleRect = new SKRect(TitleRightEdgeX - titleHitW - 4f, 193f, TitleRightEdgeX + 4f, 237f);

        return new NameplateWidgetHitBoxes(levelRect, nameRect, titleRect, levelBaseline, nameBaseline, titleBaseline);
    }

    public static NameplateWidgetTextField HitTestTextField(
        float cardX,
        float cardY,
        NameplateWidgetState state,
        NameplateWidgetCommonAssets assets)
    {
        var boxes = ComputeTextHitBoxes(state, assets);
        if (boxes.LevelRect.Contains(cardX, cardY)) return NameplateWidgetTextField.Level;
        if (boxes.TitleRect.Contains(cardX, cardY)) return NameplateWidgetTextField.Title;
        if (boxes.PlayerNameRect.Contains(cardX, cardY)) return NameplateWidgetTextField.PlayerName;
        return NameplateWidgetTextField.None;
    }

    /// <summary>
    /// Renders a single offscreen PNG of the widget + nameplate at the specified output size.
    /// </summary>
    public static byte[] RenderToPng(
        SkiaRigRenderer primaryRenderer,
        RigState primaryRig,
        NameplateRigPlacement platePlacement,
        bool primaryIsBroken,
        IReadOnlyList<(SkiaRigRenderer Renderer, RigState Rig, bool BehindActive, bool IsBroken)>? compositeLayers,
        RenderOptions baseOptions,
        NameplateWidgetState widgetState,
        NameplateWidgetCommonAssets commonAssets,
        int outWidth = 1260,
        int outHeight = 500,
        SKColor? backgroundColor = null,
        NameplateWidgetFrameExportSession? exportFrameOverride = null)
    {
        var info = new SKImageInfo(outWidth, outHeight, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(backgroundColor ?? SKColors.Transparent);

        var (camX, camY, zoom) = ComputeFramedCamera(platePlacement, outWidth, outHeight);
        RenderInViewport(
            canvas, outWidth, outHeight, camX, camY, zoom,
            primaryRenderer, primaryRig, platePlacement, primaryIsBroken,
            compositeLayers, baseOptions, widgetState, commonAssets,
            exportFrameOverride);

        using var snap = surface.Snapshot();
        using var encoded = snap.Encode(SKEncodedImageFormat.Png, 95);
        return encoded.ToArray();
    }

    private static void DrawCardMaskDstIn(SKCanvas canvas, SKImage? maskImage)
    {
        if (maskImage != null)
        {
            using var paint = new SKPaint
            {
                BlendMode = SKBlendMode.DstIn,
                IsAntialias = true,
                FilterQuality = SKFilterQuality.Medium
            };
            canvas.DrawImage(maskImage, ArtRect, paint);
            return;
        }

        // Exact §4 parallelogram fallback: (48, 0), (848, 0), (800, 192), (0, 192)
        using var path = new SKPath();
        path.MoveTo(48f, 0f);
        path.LineTo(848f, 0f);
        path.LineTo(800f, 192f);
        path.LineTo(0f, 192f);
        path.Close();

        using var maskPaint = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Fill,
            IsAntialias = true,
            BlendMode = SKBlendMode.DstIn
        };
        canvas.DrawPath(path, maskPaint);
    }

    private static void DrawNameBar(SKCanvas canvas, SKImage? barImage)
    {
        if (barImage != null)
        {
            using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
            canvas.DrawImage(barImage, NameBarRect, paint);
            return;
        }

        // Fallback slanted dark slate bar matching img_nameplate_bg geometry (-12, 190, 814, 50)
        using var path = new SKPath();
        path.MoveTo(0f, 190f);
        path.LineTo(802f, 190f);
        path.LineTo(790f, 240f);
        path.LineTo(-12f, 240f);
        path.Close();

        using var fill = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Shader = SKShader.CreateLinearGradient(
                new SKPoint(-12f, 190f),
                new SKPoint(802f, 240f),
                new[] { new SKColor(28, 30, 44, 242), new SKColor(22, 24, 36, 242) },
                SKShaderTileMode.Clamp)
        };
        canvas.DrawPath(path, fill);
    }

    private static void DrawFrameAssets(
        SKCanvas canvas,
        float w, float h,
        float cardX, float cardY, float cardZoom,
        NameplateWidgetFrameAssets frame)
    {
        if (!frame.Descriptor.IsDynamic)
        {
            if (frame.StaticImage != null)
            {
                canvas.Save();
                canvas.Translate(cardX, cardY);
                canvas.Scale(cardZoom, cardZoom);
                using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
                canvas.DrawImage(frame.StaticImage, StaticFrameRect, paint);
                canvas.Restore();
            }
            return;
        }

        var frameOpts = new RenderOptions { ShowImages = true, UseClipping = true };

        // 1. Main animated rig centred on (420, 138)
        if (frame.MainRenderer != null && frame.MainRigState != null)
        {
            float sx = cardX + frame.MainPlacement.Origin.X * cardZoom;
            float sy = cardY + frame.MainPlacement.Origin.Y * cardZoom;
            frame.MainRenderer.Render(canvas, frame.MainRigState, w, h, sx - w * 0.5f, sy - h * 0.5f, cardZoom * frame.MainPlacement.K, frameOpts);
        }

        // 2. Di rig centred on (420, 137), OR fallback bar texture at (-38, 189, 920, 52)
        if (frame.DiRenderer != null && frame.DiRigState != null)
        {
            float sx = cardX + frame.DiPlacement.Origin.X * cardZoom;
            float sy = cardY + frame.DiPlacement.Origin.Y * cardZoom;
            frame.DiRenderer.Render(canvas, frame.DiRigState, w, h, sx - w * 0.5f, sy - h * 0.5f, cardZoom * frame.DiPlacement.K, frameOpts);
        }
        else if (frame.DynamicFallbackBarImage != null)
        {
            canvas.Save();
            canvas.Translate(cardX, cardY);
            canvas.Scale(cardZoom, cardZoom);
            using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
            canvas.DrawImage(frame.DynamicFallbackBarImage, DynamicFallbackBarRect, paint);
            canvas.Restore();
        }
    }

    private static void DrawFrameExportSession(
        SKCanvas canvas,
        float w, float h,
        float cardX, float cardY, float cardZoom,
        NameplateWidgetFrameExportSession frame)
    {
        if (!frame.Descriptor.IsDynamic)
        {
            if (frame.StaticImage != null)
            {
                canvas.Save();
                canvas.Translate(cardX, cardY);
                canvas.Scale(cardZoom, cardZoom);
                using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
                canvas.DrawImage(frame.StaticImage, StaticFrameRect, paint);
                canvas.Restore();
            }
            return;
        }

        var frameOpts = new RenderOptions { ShowImages = true, UseClipping = true };

        if (frame.MainRenderer != null && frame.MainRigState != null)
        {
            float sx = cardX + frame.MainPlacement.Origin.X * cardZoom;
            float sy = cardY + frame.MainPlacement.Origin.Y * cardZoom;
            frame.MainRenderer.Render(canvas, frame.MainRigState, w, h, sx - w * 0.5f, sy - h * 0.5f, cardZoom * frame.MainPlacement.K, frameOpts);
        }

        if (frame.DiRenderer != null && frame.DiRigState != null)
        {
            float sx = cardX + frame.DiPlacement.Origin.X * cardZoom;
            float sy = cardY + frame.DiPlacement.Origin.Y * cardZoom;
            frame.DiRenderer.Render(canvas, frame.DiRigState, w, h, sx - w * 0.5f, sy - h * 0.5f, cardZoom * frame.DiPlacement.K, frameOpts);
        }
        else if (frame.DynamicFallbackBarImage != null)
        {
            canvas.Save();
            canvas.Translate(cardX, cardY);
            canvas.Scale(cardZoom, cardZoom);
            using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
            canvas.DrawImage(frame.DynamicFallbackBarImage, DynamicFallbackBarRect, paint);
            canvas.Restore();
        }
    }

    private static void DrawTextRow(
        SKCanvas canvas,
        NameplateWidgetState state,
        NameplateWidgetCommonAssets assets,
        bool isDarkBg,
        NameplateWidgetTextField hoveredField,
        NameplateWidgetTextField editingField)
    {
        var boxes = ComputeTextHitBoxes(state, assets);

        // Hover highlight under text (subtle interactive cue when pointing at an editable field)
        if (hoveredField != NameplateWidgetTextField.None && hoveredField != editingField)
        {
            SKRect hoverRect = hoveredField switch
            {
                NameplateWidgetTextField.Level => boxes.LevelRect,
                NameplateWidgetTextField.PlayerName => boxes.PlayerNameRect,
                NameplateWidgetTextField.Title => boxes.TitleRect,
                _ => default
            };
            if (!hoverRect.IsEmpty)
            {
                using var hoverFill = new SKPaint { Color = new SKColor(56, 189, 248, 34), IsAntialias = true };
                using var hoverStroke = new SKPaint
                {
                    Color = new SKColor(56, 189, 248, 165),
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.6f,
                    IsAntialias = true
                };
                canvas.DrawRoundRect(hoverRect, 5f, 5f, hoverFill);
                canvas.DrawRoundRect(hoverRect, 5f, 5f, hoverStroke);
            }
        }

        string levelText = NormalizeLevelText(state.Level);
        string nameText = state.PlayerName ?? string.Empty;
        string titleText = state.Title ?? string.Empty;

        // 1. Level (starts at x = 12, size 44, #BEBFCB)
        float levelWidth = MeasureTrackedText(levelText, assets, LevelFontSize, 0f);
        float levelEnd = LevelStartX + levelWidth;
        if (editingField != NameplateWidgetTextField.Level && !string.IsNullOrEmpty(levelText))
        {
            using var paint = new SKPaint { Color = ColorLevel, IsAntialias = true };
            DrawTrackedText(canvas, levelText, LevelStartX, boxes.LevelBaselineY, assets, LevelFontSize, 0f, paint);
        }

        // 2. Separator (levelEnd + 6, 2 × 22 rect at y = 204, #9FA1CA @ 40%)
        float sepX = levelEnd + 6f;
        using (var sepPaint = new SKPaint { Color = ColorSeparator, IsAntialias = true })
        {
            canvas.DrawRect(SKRect.Create(sepX, 204f, 2f, 22f), sepPaint);
        }

        // 3. Player name (sepEnd + 6, size 40, tracking -0.8px, max width 664)
        float nameStartX = sepX + 2f + 6f;
        float measuredNameW = MeasureTrackedText(nameText, assets, NameFontSize, NameTrackingPx);
        float clampedNameW = MathF.Min(NameMaxWidth, measuredNameW);
        if (editingField != NameplateWidgetTextField.PlayerName && !string.IsNullOrEmpty(nameText))
        {
            canvas.Save();
            canvas.ClipRect(new SKRect(nameStartX - 2f, 188f, nameStartX + NameMaxWidth, 242f));
            using var namePaint = new SKPaint
            {
                Color = state.IsSelf ? ColorNameSelf : ColorNameOther,
                IsAntialias = true
            };
            DrawTrackedText(canvas, nameText, nameStartX, boxes.NameBaselineY, assets, NameFontSize, NameTrackingPx, namePaint);
            canvas.Restore();
        }

        // 4. Optional mood sticker (nameEnd + 10, 100 × 100 at y = 150)
        float afterNameX = nameStartX + clampedNameW;
        if (state.MoodSticker != null)
        {
            using var moodPaint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.High };
            canvas.DrawImage(state.MoodSticker, SKRect.Create(afterNameX + 10f, 150f, 100f, 100f), moodPaint);
            afterNameX += 110f;
        }

        // 5. Title (right edge at 785, size 40, clipped to min(490, available space))
        if (editingField != NameplateWidgetTextField.Title && !string.IsNullOrEmpty(titleText))
        {
            float availW = MathF.Min(TitleMaxWidth, MathF.Max(40f, TitleRightEdgeX - (afterNameX + 12f)));
            float titleW = MeasureTrackedText(titleText, assets, TitleFontSize, 0f);
            float drawnW = MathF.Min(titleW, availW);
            float drawX = TitleRightEdgeX - drawnW;

            canvas.Save();
            canvas.ClipRect(new SKRect(TitleRightEdgeX - availW, 188f, TitleRightEdgeX + 2f, 242f));

            using var titlePaint = CreateTitlePaint(state.Quality, isDarkBg, drawX, drawnW, boxes.TitleBaselineY, state.AnimationTime, assets);
            try
            {
                DrawTrackedText(canvas, titleText, drawX, boxes.TitleBaselineY, assets, TitleFontSize, 0f, titlePaint);
            }
            finally
            {
                titlePaint.Shader?.Dispose();
            }

            canvas.Restore();
        }
    }

    private static string NormalizeLevelText(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        Span<char> buf = stackalloc char[4];
        int len = 0;
        for (int i = 0; i < raw.Length && len < 4; i++)
        {
            char c = raw[i];
            if (c >= '0' && c <= '9')
                buf[len++] = c;
        }
        return new string(buf[..len]);
    }

    private static SKPaint CreateTitlePaint(
        TitleQuality quality,
        bool isDarkBg,
        float drawX,
        float drawnW,
        float baselineY,
        float animationTime,
        NameplateWidgetCommonAssets assets)
    {
        var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };
        switch (quality)
        {
            case TitleQuality.Purple:
                paint.Color = isDarkBg ? ColorTitlePurpleDark : ColorTitlePurpleLight;
                break;
            case TitleQuality.Orange:
            {
                using var f = CreateFont(assets.PrimaryTypeface, TitleFontSize);
                f.GetFontMetrics(out var fm);
                float topY = baselineY + fm.Ascent * 0.85f;
                float botY = baselineY + fm.Descent * 0.20f;
                float boxH = MathF.Max(12f, botY - topY);
                float boxW = MathF.Max(80f, drawnW);

                var ramp = isDarkBg ? assets.LegendaryTitleRampDark : assets.LegendaryTitleRampLight;
                if (ramp != null && ramp.Width > 0 && ramp.Height > 0)
                {
                    // MI_ColorFont_Bright: UV' = (u * TileU + Time * SpeedU, v * TileV), SpeedU = -0.25 -> sweeps left-to-right
                    float cycleW = boxW / LegendaryTitleTileU;
                    float shiftU = (-LegendaryTitlePanSpeedU * animationTime) % 1f;
                    if (shiftU < 0f) shiftU += 1f;

                    float scaleX = cycleW / ramp.Width;
                    float scaleY = (boxH / LegendaryTitleTileV) / ramp.Height;
                    float translateX = drawX + shiftU * cycleW;

                    var localMatrix = SKMatrix.CreateScaleTranslation(scaleX, scaleY, translateX, topY);
                    paint.Shader = ramp.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, localMatrix);
                }
                else
                {
                    float shiftPx = ((-LegendaryTitlePanSpeedU * animationTime) % 1f) * boxW;
                    paint.Shader = SKShader.CreateLinearGradient(
                        new SKPoint(drawX + shiftPx, topY),
                        new SKPoint(drawX + shiftPx + boxW, topY),
                        isDarkBg ? OrangeGradientDark : OrangeGradientLight,
                        OrangeGradientStops,
                        SKShaderTileMode.Mirror);
                }
                break;
            }
            default:
                paint.Color = ColorTitleNormal;
                break;
        }
        return paint;
    }

    private static SKFont CreateFont(SKTypeface tf, float sizePx) => new(tf, sizePx)
    {
        Subpixel = true,
        Edging = SKFontEdging.Antialias
    };

    private static float ComputeBaseline(SKFont font)
    {
        font.GetFontMetrics(out var fm);
        return TextRowCenterY + (-fm.Ascent - fm.Descent) * 0.5f;
    }

    private static float MeasureGlyphAdvance(SKFont font, int codePoint, string ch)
    {
        ushort glyph = font.GetGlyph(codePoint);
        if (glyph != 0)
        {
            Span<ushort> glyphs = stackalloc ushort[1] { glyph };
            Span<float> widths = stackalloc float[1];
            font.GetGlyphWidths(glyphs, widths, Span<SKRect>.Empty, null);
            return widths[0];
        }
        using var p = new SKPaint { Typeface = font.Typeface, TextSize = font.Size, SubpixelText = true, IsAntialias = true };
        return p.MeasureText(ch);
    }

    private static float MeasureTrackedText(string text, NameplateWidgetCommonAssets assets, float fontSize, float trackingPx)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        using var primaryFont = CreateFont(assets.PrimaryTypeface, fontSize);
        using var fallbackFont = assets.FallbackTypeface != null ? CreateFont(assets.FallbackTypeface, fontSize) : null;

        float total = 0f;
        int count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            string ch = rune.ToString();
            var font = SelectFontForRune(rune.Value, primaryFont, fallbackFont, out SKFont? tempFont);
            try
            {
                total += MeasureGlyphAdvance(font, rune.Value, ch);
                if (count > 0) total += trackingPx;
                count++;
            }
            finally
            {
                tempFont?.Dispose();
            }
        }
        return MathF.Max(0f, total);
    }

    private static void DrawTrackedText(
        SKCanvas canvas,
        string text,
        float startX,
        float baselineY,
        NameplateWidgetCommonAssets assets,
        float fontSize,
        float trackingPx,
        SKPaint paint)
    {
        if (string.IsNullOrEmpty(text)) return;

        // Fast path when no tracking and every rune is in primary typeface
        if (MathF.Abs(trackingPx) < 1e-4f && AllGlyphsInTypeface(text, assets.PrimaryTypeface))
        {
            using var primaryFont = CreateFont(assets.PrimaryTypeface, fontSize);
            canvas.DrawText(text, startX, baselineY, primaryFont, paint);
            return;
        }

        using var pFont = CreateFont(assets.PrimaryTypeface, fontSize);
        using var fFont = assets.FallbackTypeface != null ? CreateFont(assets.FallbackTypeface, fontSize) : null;

        float curX = startX;
        int idx = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (idx > 0) curX += trackingPx;
            string ch = rune.ToString();
            var font = SelectFontForRune(rune.Value, pFont, fFont, out SKFont? tempFont);
            try
            {
                canvas.DrawText(ch, curX, baselineY, font, paint);
                curX += MeasureGlyphAdvance(font, rune.Value, ch);
            }
            finally
            {
                tempFont?.Dispose();
            }
            idx++;
        }
    }

    private static bool AllGlyphsInTypeface(string text, SKTypeface tf)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            if (!tf.ContainsGlyph(rune.Value)) return false;
        }
        return true;
    }

    private static SKFont SelectFontForRune(int codePoint, SKFont primary, SKFont? fallback, out SKFont? tempFont)
    {
        tempFont = null;
        if (primary.Typeface.ContainsGlyph(codePoint))
            return primary;
        if (fallback != null && fallback.Typeface.ContainsGlyph(codePoint))
            return fallback;

        var matched = SKFontManager.Default.MatchCharacter(codePoint);
        if (matched != null)
        {
            tempFont = CreateFont(matched, primary.Size);
            return tempFont;
        }
        return primary;
    }
}
