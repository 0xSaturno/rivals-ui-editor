using System;
using System.Collections.Generic;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using SkiaSharp;

namespace RivalsUIEditor.Core.Editing;

/// <summary>
/// Canonical Marvel Rivals Nameplate geometry &amp; in-editor blank template generator:
/// - Safe Frame Guide &amp; In-Game Nameplate Cutout Clipping Mask anchored to SP_AnimSpine_0000305_VX ('caijian', 848.103 x 192.147)
/// - 2000x1000 UE Spine widget anchor bounds via 4 corner 'box' pins (-1000..1000 x -500..500)
/// </summary>
public static class NameplateTemplateFactory
{
    // Exact Safe Frame Guide from SP_AnimSpine_0000305_VX
    public const float SafeFrameX = 12.413f;
    public const float SafeFrameY = 50.814f;
    public const float SafeFrameWidth = 848.103f;
    public const float SafeFrameHeight = 192.147f;

    // Exact Hero Focal Zone from SP_AnimSpine_0000305_VX ('01' focal region)
    public const float FocalZoneX = 497.70f;
    public const float FocalZoneY = 62.82f;
    public const float FocalZoneWidth = 213.0f;
    public const float FocalZoneHeight = 167.0f;

    // Exact UE Widget Canvas Anchor Bounds ('box'..'box4' pins)
    public const float UeCanvasX = -1000f;
    public const float UeCanvasY = -500f;
    public const float UeCanvasWidth = 2000f;
    public const float UeCanvasHeight = 1000f;

    // Exact In-Game Nameplate Cutout Clipping Polygon from SP_AnimSpine_0000305_VX ('caijian', world space: TL, BL, BR, TR)
    // Fits flush inside SafeFrame (X: 12.413..860.516, Y: 50.814..242.961, 800px parallelogram width with ~47.7px slant)
    public static readonly float[] InGameCutoutPolygon =
    {
        60.260f, 242.961f,
        12.413f, 50.920f,
        812.900f, 50.814f,
        860.516f, 242.830f
    };

    /// <summary>
    /// A bone for a newly imported picture, in the middle of the nameplate.
    /// On root, not on "all": most game rigs scale and shift "all" in their animations, which would drag the picture along.
    /// </summary>
    /// <summary>
    /// Moves a new layer bone (built by <see cref="CreateCenteredBone"/> in world space) under the bone that carries
    /// the card art, keeping its on-screen placement in the animation's first frame. The layer then follows the card
    /// in Rig mode (setup pose) and Animate mode alike, even when the card bone is scaled differently in each.
    /// </summary>
    public static void AttachToContentBone(RigDocument doc, BoneData bone, AnimationData? anim)
    {
        int parent = FindContentBone(doc);
        if (parent <= 0 || parent >= doc.Bones.Count) return;

        var rig = new RigState(doc);
        rig.SetToSetupPose();
        if (anim != null) RigEvaluator.ApplyAnimation(rig, anim, 0f, loop: false, motionLayers: false);
        rig.UpdateWorldTransform();
        var p = rig.Bones[parent];

        float sx = MathF.Sqrt(p.A * p.A + p.C * p.C);
        float sy = MathF.Sqrt(p.B * p.B + p.D * p.D);
        if (sx < 1e-6f || sy < 1e-6f) return;

        p.WorldToLocal(bone.X, bone.Y, out float lx, out float ly);
        bone.ParentIndex = parent;
        bone.X = lx;
        bone.Y = ly;
        bone.Rotation = -MathF.Atan2(p.C, p.A) * 180f / MathF.PI;
        bone.ScaleX = 1f / sx;
        bone.ScaleY = 1f / sy;
    }

    /// <summary>Deepest bone that every existing slot hangs under (root when the slots share nothing more).</summary>
    public static int FindContentBone(RigDocument doc)
    {
        List<int>? common = null;
        foreach (var slot in doc.Slots)
        {
            var chain = new List<int>();
            for (int b = slot.BoneIndex; b >= 0 && b < doc.Bones.Count && chain.Count <= doc.Bones.Count; b = doc.Bones[b].ParentIndex)
                chain.Insert(0, b);
            if (common == null) { common = chain; continue; }
            int n = 0;
            while (n < common.Count && n < chain.Count && common[n] == chain[n]) n++;
            common.RemoveRange(n, common.Count - n);
        }
        return common is { Count: > 0 } ? common[^1] : 0;
    }

    public static BoneData CreateCenteredBone(int index, string name, float pictureWidth) => new()
    {
        Index = index,
        Name = name,
        ParentIndex = 0,
        X = SafeFrameX + SafeFrameWidth * 0.5f,
        Y = SafeFrameY + SafeFrameHeight * 0.5f,
        Length = MathF.Min(90f, pictureWidth * 0.25f)
    };

    /// <summary>
    /// Creates a ready-to-edit, 100% Spine v4.0.45-valid Marvel Rivals Nameplate template RigDocument
    /// with baked placeholder atlas sprites, exact 1015210_VX cutout clipping mask, 0000305_VX safe-frame BG,
    /// UE 2000x1000 corner anchor pins, and a clean 3.00s Anim_Loop base animation.
    /// </summary>
    public static RigDocument CreateBlankNameplateTemplate(string assetName = "SP_Custom_Nameplate_VX")
    {
        var atlas = BuildTemplateAtlas(assetName);

        var doc = new RigDocument
        {
            Header = new RigHeader
            {
                Version = "4.0.45",
                X = -1001f,
                Y = -501f,
                Width = 2002f,
                Height = 1002f,
                Fps = 30f,
                ImagesPath = "./images/",
                AudioPath = string.Empty,
                Nonessential = true
            },
            Atlas = atlas,
            UeMetadata = new UeBundleMetadata
            {
                SourceKind = "Template",
                DisplayName = "Custom Nameplate Template",
                Category = "Nameplate",
                SkeletonName = assetName,
                SkeletonDataFileName = assetName + ".skel",
                AtlasName = assetName + "_Atlas",
                AtlasFileName = assetName + ".atlas",
                SkeletonPackage = "/Game/Marvel/UI/SpineAnimation/Custom/" + assetName,
                AtlasPackage = "/Game/Marvel/UI/SpineAnimation/Custom/" + assetName + "_Atlas"
            }
        };

        float bgCx = SafeFrameX + SafeFrameWidth * 0.5f;
        float bgCy = SafeFrameY + SafeFrameHeight * 0.5f;
        float heroCx = FocalZoneX + FocalZoneWidth * 0.5f;
        float heroCy = FocalZoneY + FocalZoneHeight * 0.5f;

        // 1. Clean Bone Hierarchy
        doc.Bones.Add(new BoneData { Index = 0, Name = "root", ParentIndex = -1 });
        doc.Bones.Add(new BoneData { Index = 1, Name = "all", ParentIndex = 0, X = 0f, Y = 0f });
        doc.Bones.Add(new BoneData { Index = 2, Name = "frame_mask", ParentIndex = 1, X = 0f, Y = 0f });
        doc.Bones.Add(new BoneData { Index = 3, Name = "bg", ParentIndex = 1, X = bgCx, Y = bgCy, Length = 90f });
        doc.Bones.Add(new BoneData { Index = 4, Name = "art_main", ParentIndex = 1, X = heroCx, Y = heroCy, Length = 80f });
        doc.Bones.Add(new BoneData { Index = 5, Name = "fx_overlay", ParentIndex = 1, X = bgCx, Y = bgCy, Length = 60f });

        // 2. Slots (Draw Order): Clipping mask -> BG -> Art -> FX -> 4 UE anchor corner pins
        doc.Slots.Add(new SlotData { Index = 0, Name = "nameplate_clip", BoneIndex = 2, AttachmentName = "nameplate_clip" });
        doc.Slots.Add(new SlotData { Index = 1, Name = "bg", BoneIndex = 3, AttachmentName = "bg_canvas" });
        doc.Slots.Add(new SlotData { Index = 2, Name = "art_main", BoneIndex = 4, AttachmentName = "hero_art" });
        doc.Slots.Add(new SlotData { Index = 3, Name = "fx_overlay", BoneIndex = 5, AttachmentName = null, BlendMode = SlotBlendMode.Additive });
        doc.Slots.Add(new SlotData { Index = 4, Name = "box", BoneIndex = 0, AttachmentName = "box" });
        doc.Slots.Add(new SlotData { Index = 5, Name = "box2", BoneIndex = 0, AttachmentName = "box2" });
        doc.Slots.Add(new SlotData { Index = 6, Name = "box3", BoneIndex = 0, AttachmentName = "box3" });
        doc.Slots.Add(new SlotData { Index = 7, Name = "box4", BoneIndex = 0, AttachmentName = "box4" });

        // 3. Default Skin & Attachments
        var skin = new SkinData { Name = "default" };
        doc.DefaultSkin = skin;
        doc.Skins.Add(skin);

        // Slot 0: Exact In-Game Cutout Clipping Mask from SP_AnimSpine_1015210_VX (EndSlotIndex = -1 matches 1015210_VX & 0000305_VX)
        var clip = new ClippingAttachment
        {
            Name = "nameplate_clip",
            EndSlotIndex = -1,
            Color = new Color4(0.22f, 0.74f, 0.97f, 1f),
            VertexData = new VertexData
            {
                WorldVerticesLength = InGameCutoutPolygon.Length,
                Bones = null,
                Vertices = (float[])InGameCutoutPolygon.Clone()
            }
        };
        skin.SetAttachment(0, "nameplate_clip", clip);

        // Slot 1: BG Region filling exact SP_AnimSpine_0000305_VX Safe Frame (848.103 x 192.147)
        var bgAtt = new RegionAttachment
        {
            Name = "bg_canvas",
            Path = "bg_canvas",
            X = 0f,
            Y = 0f,
            Width = SafeFrameWidth,
            Height = SafeFrameHeight
        };
        bgAtt.UpdateRegion(atlas.FindRegion("bg_canvas"));
        skin.SetAttachment(1, "bg_canvas", bgAtt);

        // Slot 2: Focal Hero/Art Layer placeholder positioned in the right focal zone
        var heroAtt = new RegionAttachment
        {
            Name = "hero_art",
            Path = "hero_art",
            X = 0f,
            Y = 0f,
            Width = 220f,
            Height = 180f
        };
        heroAtt.UpdateRegion(atlas.FindRegion("hero_art"));
        skin.SetAttachment(2, "hero_art", heroAtt);

        // Slots 4..7: 2x2 transparent anchor pins defining the 2000x1000 UE Spine widget bounding box
        var boxRegion = atlas.FindRegion("box");
        (int slotIdx, string key, float px, float py)[] pins =
        {
            (4, "box",  -1000f,  500f),
            (5, "box2",  1000f,  500f),
            (6, "box3", -1000f, -500f),
            (7, "box4",  1000f, -500f)
        };
        foreach (var (sIdx, key, px, py) in pins)
        {
            var pin = new RegionAttachment
            {
                Name = key,
                Path = "box",
                X = px,
                Y = py,
                Width = 2f,
                Height = 2f
            };
            pin.UpdateRegion(boxRegion);
            skin.SetAttachment(sIdx, key, pin);
        }

        // 4. Clean 3.00s Anim_Loop starter animation (frame 0 & frame 90 locked seamlessly)
        var loop = new AnimationData { Name = "Anim_Loop", Duration = 3.0f };
        loop.Timelines.Add(CreateStaticBoneTimeline(3, BoneTimelineKind.Translate, 3.0f, 0f, 0f));
        loop.Timelines.Add(CreateStaticBoneTimeline(4, BoneTimelineKind.Translate, 3.0f, 0f, 0f));
        loop.Timelines.Add(CreateStaticBoneTimeline(4, BoneTimelineKind.Rotate, 3.0f, 0f));
        loop.Timelines.Add(CreateStaticBoneTimeline(5, BoneTimelineKind.Translate, 3.0f, 0f, 0f));
        loop.RecomputeDuration();
        doc.Animations.Add(loop);

        return doc;
    }

    private static BoneTimeline CreateStaticBoneTimeline(int boneIndex, BoneTimelineKind kind, float duration, params float[] frameValues)
    {
        int ch = frameValues.Length;
        var vals = new float[ch * 2];
        Array.Copy(frameValues, 0, vals, 0, ch);
        Array.Copy(frameValues, 0, vals, ch, ch);

        return new BoneTimeline
        {
            BoneIndex = boneIndex,
            Kind = kind,
            ChannelCount = ch,
            Times = new[] { 0f, duration },
            Values = vals,
            CurveTypes = new[] { CurveType.Linear, CurveType.Linear },
            Beziers = new BezierHandles[]?[] { null, null },
            BezierLuts = null
        };
    }

    private static AtlasDocument BuildTemplateAtlas(string assetName)
    {
        const int atlasW = 1024;
        const int atlasH = 512;

        string pageName = assetName + ".png";
        string atlasText =
            $"{pageName}\n" +
            $"size: {atlasW},{atlasH}\n" +
            "format: RGBA8888\n" +
            "filter: Linear,Linear\n" +
            "repeat: none\n" +
            "bg_canvas\n" +
            "  rotate: false\n" +
            "  xy: 2, 2\n" +
            "  size: 848, 192\n" +
            "  orig: 848, 192\n" +
            "  offset: 0, 0\n" +
            "  index: -1\n" +
            "hero_art\n" +
            "  rotate: false\n" +
            "  xy: 2, 198\n" +
            "  size: 220, 180\n" +
            "  orig: 220, 180\n" +
            "  offset: 0, 0\n" +
            "  index: -1\n" +
            "box\n" +
            "  rotate: false\n" +
            "  xy: 854, 2\n" +
            "  size: 2, 2\n" +
            "  orig: 2, 2\n" +
            "  offset: 0, 0\n" +
            "  index: -1\n";

        var atlas = AtlasTextCodec.Parse(atlasText);
        var page = atlas.Pages[0];
        page.PhysicalWidth = atlasW;
        page.PhysicalHeight = atlasH;
        page.PixelFormat = "PF_B8G8R8A8";
        page.TextureObjectName = assetName;
        page.RgbaBytes = RenderTemplateAtlasRgba(atlasW, atlasH);
        return atlas;
    }

    private static byte[] RenderTemplateAtlasRgba(int w, int h)
    {
        var info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var rgba = new byte[w * h * 4];
        using var bmp = new SKBitmap(info);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(SKColors.Transparent);

            // 1. bg_canvas region: (2, 2, 848, 192)
            var bgRect = new SKRect(2, 2, 2 + 848, 2 + 192);
            canvas.Save();
            canvas.ClipRect(bgRect);

            using (var bgGrad = new SKPaint
            {
                Shader = SKShader.CreateLinearGradient(
                    new SKPoint(bgRect.Left, bgRect.Top),
                    new SKPoint(bgRect.Right, bgRect.Bottom),
                    new[] { new SKColor(17, 24, 39), new SKColor(30, 41, 59), new SKColor(15, 23, 42) },
                    new[] { 0f, 0.55f, 1f },
                    SKShaderTileMode.Clamp)
            })
            {
                canvas.DrawRect(bgRect, bgGrad);
            }

            // Subtle architectural diagonal lines matching Marvel Rivals nameplate slant
            using (var gridPaint = new SKPaint { Color = new SKColor(148, 163, 184, 24), StrokeWidth = 1f, IsAntialias = true })
            {
                for (float x = bgRect.Left - 80; x < bgRect.Right + 80; x += 36f)
                    canvas.DrawLine(x, bgRect.Bottom, x + 48f, bgRect.Top, gridPaint);
                canvas.DrawLine(bgRect.Left, bgRect.MidY, bgRect.Right, bgRect.MidY, gridPaint);
            }

            canvas.Restore();

            // 2. hero_art region: (2, 198, 220, 180)
            var heroRect = new SKRect(2, 198, 2 + 220, 198 + 180);
            canvas.Save();
            canvas.ClipRect(heroRect);
            var inner = new SKRect(heroRect.Left + 10, heroRect.Top + 10, heroRect.Right - 10, heroRect.Bottom - 10);
            using (var fill = new SKPaint
            {
                Shader = SKShader.CreateRadialGradient(
                    new SKPoint(inner.MidX, inner.MidY),
                    115f,
                    new[] { new SKColor(56, 189, 248, 95), new SKColor(139, 92, 246, 45), new SKColor(15, 23, 42, 0) },
                    new[] { 0f, 0.65f, 1f },
                    SKShaderTileMode.Clamp),
                IsAntialias = true
            })
            {
                canvas.DrawRoundRect(inner, 14f, 14f, fill);
            }
            using (var border = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                Color = new SKColor(56, 189, 248, 175),
                StrokeWidth = 2f,
                IsAntialias = true
            })
            {
                canvas.DrawRoundRect(inner, 14f, 14f, border);
            }
            using (var txt = new SKPaint
            {
                Color = new SKColor(224, 242, 254, 225),
                TextSize = 14f,
                IsAntialias = true,
                FakeBoldText = true,
                TextAlign = SKTextAlign.Center
            })
            using (var sub = new SKPaint
            {
                Color = new SKColor(148, 163, 184, 200),
                TextSize = 11f,
                IsAntialias = true,
                TextAlign = SKTextAlign.Center
            })
            {
                canvas.DrawText("HERO / ART LAYER", inner.MidX, inner.MidY - 2f, txt);
                canvas.DrawText("Swap or Repack PNG", inner.MidX, inner.MidY + 16f, sub);
            }
            canvas.Restore();

            // 3. box region (854, 2, 2, 2) stays transparent (already cleared to Transparent)
        }

        System.Runtime.InteropServices.Marshal.Copy(bmp.GetPixels(), rgba, 0, rgba.Length);
        return rgba;
    }
}
