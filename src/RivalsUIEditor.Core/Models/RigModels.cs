using System;
using System.Collections.Generic;

namespace RivalsUIEditor.Core.Models;

public readonly record struct Color4(float R, float G, float B, float A)
{
    public static readonly Color4 White = new(1f, 1f, 1f, 1f);
    public static readonly Color4 DefaultBone = FromRgba8888(unchecked((int)0x9B9B9BFF));

    public static Color4 FromRgba8888(int rgba)
    {
        float r = ((rgba >> 24) & 0xFF) / 255f;
        float g = ((rgba >> 16) & 0xFF) / 255f;
        float b = ((rgba >> 8) & 0xFF) / 255f;
        float a = (rgba & 0xFF) / 255f;
        return new Color4(r, g, b, a);
    }

    public static Color4? FromRgb888Dark(int rgb)
    {
        if (rgb == -1) return null;
        float r = ((rgb >> 16) & 0xFF) / 255f;
        float g = ((rgb >> 8) & 0xFF) / 255f;
        float b = (rgb & 0xFF) / 255f;
        return new Color4(r, g, b, 1f);
    }

    public int ToRgba8888()
    {
        int r = Math.Clamp((int)MathF.Round(R * 255f), 0, 255);
        int g = Math.Clamp((int)MathF.Round(G * 255f), 0, 255);
        int b = Math.Clamp((int)MathF.Round(B * 255f), 0, 255);
        int a = Math.Clamp((int)MathF.Round(A * 255f), 0, 255);
        return (r << 24) | (g << 16) | (b << 8) | a;
    }

    public int ToRgb888Dark()
    {
        int r = Math.Clamp((int)MathF.Round(R * 255f), 0, 255);
        int g = Math.Clamp((int)MathF.Round(G * 255f), 0, 255);
        int b = Math.Clamp((int)MathF.Round(B * 255f), 0, 255);
        return (r << 16) | (g << 8) | b;
    }
}

public enum TransformMode
{
    Normal = 0,
    OnlyTranslation = 1,
    NoRotationOrReflection = 2,
    NoScale = 3,
    NoScaleOrReflection = 4
}

public enum SlotBlendMode
{
    Normal = 0,
    Additive = 1,
    Multiply = 2,
    Screen = 3
}

public enum PositionMode
{
    Fixed = 0,
    Percent = 1
}

public enum SpacingMode
{
    Length = 0,
    Fixed = 1,
    Percent = 2,
    Proportional = 3
}

public enum RotateMode
{
    Tangent = 0,
    Chain = 1,
    ChainScale = 2
}

public enum AttachmentType : byte
{
    Region = 0,
    BoundingBox = 1,
    Mesh = 2,
    LinkedMesh = 3,
    Path = 4,
    Point = 5,
    Clipping = 6
}

public enum CurveType : byte
{
    Linear = 0,
    Stepped = 1,
    Bezier = 2
}

public sealed class RigHeader
{
    public int HashLow { get; set; }
    public int HashHigh { get; set; }
    public string Version { get; set; } = "4.0.45";
    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }
    public bool Nonessential { get; set; } = true;
    public float Fps { get; set; } = 30f;
    public string? ImagesPath { get; set; }
    public string? AudioPath { get; set; }
}

public sealed class BoneData
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public int ParentIndex { get; set; } = -1;
    public float Rotation { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float ScaleX { get; set; } = 1f;
    public float ScaleY { get; set; } = 1f;
    public float ShearX { get; set; }
    public float ShearY { get; set; }
    public float Length { get; set; }
    public TransformMode TransformMode { get; set; } = TransformMode.Normal;
    public bool SkinRequired { get; set; }
    public Color4 Color { get; set; } = Color4.DefaultBone;
}

public sealed class SlotData
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public int BoneIndex { get; set; }
    public Color4 Color { get; set; } = Color4.White;
    public Color4? DarkColor { get; set; }
    public string? AttachmentName { get; set; }
    public SlotBlendMode BlendMode { get; set; } = SlotBlendMode.Normal;
    /// <summary>
    /// WYSIWYG layer visibility toggle. When true, the slot is hidden in the Editor,
    /// Export preview, rendered media, and muted on Spine/UAsset export while remaining
    /// non-destructively toggleable back on in the workspace (.ruiproj).
    /// </summary>
    public bool IsHidden { get; set; }
}

public sealed class IkConstraintData
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Order { get; set; }
    public bool SkinRequired { get; set; }
    public List<int> BoneIndices { get; } = new();
    public int TargetBoneIndex { get; set; }
    public float Mix { get; set; } = 1f;
    public float Softness { get; set; }
    public sbyte BendDirection { get; set; } = 1;
    public bool Compress { get; set; }
    public bool Stretch { get; set; }
    public bool Uniform { get; set; }
}

public sealed class TransformConstraintData
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Order { get; set; }
    public bool SkinRequired { get; set; }
    public List<int> BoneIndices { get; } = new();
    public int TargetBoneIndex { get; set; }
    public bool Local { get; set; }
    public bool Relative { get; set; }
    public float OffsetRotation { get; set; }
    public float OffsetX { get; set; }
    public float OffsetY { get; set; }
    public float OffsetScaleX { get; set; }
    public float OffsetScaleY { get; set; }
    public float OffsetShearY { get; set; }
    public float MixRotate { get; set; }
    public float MixX { get; set; }
    public float MixY { get; set; }
    public float MixScaleX { get; set; }
    public float MixScaleY { get; set; }
    public float MixShearY { get; set; }
}

public sealed class PathConstraintData
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Order { get; set; }
    public bool SkinRequired { get; set; }
    public List<int> BoneIndices { get; } = new();
    public int TargetSlotIndex { get; set; }
    public PositionMode PositionMode { get; set; }
    public SpacingMode SpacingMode { get; set; }
    public RotateMode RotateMode { get; set; }
    public float OffsetRotation { get; set; }
    public float Position { get; set; }
    public float Spacing { get; set; }
    public float MixRotate { get; set; }
    public float MixX { get; set; }
    public float MixY { get; set; }
}

public sealed class VertexData
{
    public int WorldVerticesLength { get; set; } // vertexCount * 2
    /// <summary>Null if unweighted. Otherwise encoded as [boneCount, boneIdx0, ..., boneCount, ...]</summary>
    public int[]? Bones { get; set; }
    /// <summary>If unweighted: [x0, y0, ...]. If weighted: [vx, vy, weight, ...] per bone entry.</summary>
    public float[] Vertices { get; set; } = Array.Empty<float>();

    public bool IsWeighted => Bones != null;

    /// <summary>Length of deform float array: unweighted = WorldVerticesLength, weighted = 2 * totalBoneWeightEntries.</summary>
    public int DeformFloatCount => IsWeighted ? (Vertices.Length / 3) * 2 : WorldVerticesLength;
}

public abstract class RigAttachment
{
    public string Name { get; set; } = string.Empty;
    public abstract AttachmentType Type { get; }
}

public sealed class RegionAttachment : RigAttachment
{
    public override AttachmentType Type => AttachmentType.Region;
    public string Path { get; set; } = string.Empty;
    public float Rotation { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float ScaleX { get; set; } = 1f;
    public float ScaleY { get; set; } = 1f;
    public float Width { get; set; }
    public float Height { get; set; }
    public Color4 Color { get; set; } = Color4.White;

    // Precomputed local quad offsets [BL.x, BL.y, TL.x, TL.y, TR.x, TR.y, BR.x, BR.y] and UVs
    public float[] Offset { get; } = new float[8];
    public float[] Uvs { get; } = new float[8];
    public AtlasRegion? Region { get; set; }

    public void UpdateRegion(AtlasRegion? region)
    {
        Region = region;
        if (region == null)
        {
            float halfW = Width * 0.5f * ScaleX;
            float halfH = Height * 0.5f * ScaleY;
            ComputeRotatedOffset(-halfW, -halfH, halfW, halfH);
            Uvs[0] = 0; Uvs[1] = 1;
            Uvs[2] = 0; Uvs[3] = 0;
            Uvs[4] = 1; Uvs[5] = 0;
            Uvs[6] = 1; Uvs[7] = 1;
            return;
        }

        // Exact v4.0 Quad Region UV corner mapping [BL, TL, TR, BR]
        float u = region.U, v = region.V, u2 = region.U2, v2 = region.V2;
        switch (region.Degrees)
        {
            case 90:
                Uvs[0] = u2; Uvs[1] = v2; // BL
                Uvs[2] = u;  Uvs[3] = v2; // TL
                Uvs[4] = u;  Uvs[5] = v;  // TR
                Uvs[6] = u2; Uvs[7] = v;  // BR
                break;
            case 180:
                Uvs[0] = u2; Uvs[1] = v;
                Uvs[2] = u2; Uvs[3] = v2;
                Uvs[4] = u;  Uvs[5] = v2;
                Uvs[6] = u;  Uvs[7] = v;
                break;
            case 270:
                Uvs[0] = u;  Uvs[1] = v;
                Uvs[2] = u2; Uvs[3] = v;
                Uvs[4] = u2; Uvs[5] = v2;
                Uvs[6] = u;  Uvs[7] = v2;
                break;
            default: // 0
                Uvs[0] = u;  Uvs[1] = v2; // BL
                Uvs[2] = u;  Uvs[3] = v;  // TL
                Uvs[4] = u2; Uvs[5] = v;  // TR
                Uvs[6] = u2; Uvs[7] = v2; // BR
                break;
        }

        // Exact v4.0 Whitespace-trimmed local geometry (§4.7)
        float origW = region.OriginalWidth > 0 ? region.OriginalWidth : Math.Max(1, region.Width);
        float origH = region.OriginalHeight > 0 ? region.OriginalHeight : Math.Max(1, region.Height);
        float regionScaleX = Width / origW * ScaleX;
        float regionScaleY = Height / origH * ScaleY;
        float localX = -Width * 0.5f * ScaleX + region.OffsetX * regionScaleX;
        float localY = -Height * 0.5f * ScaleY + region.OffsetY * regionScaleY;
        float localX2 = localX + region.Width * regionScaleX;
        float localY2 = localY + region.Height * regionScaleY;
        ComputeRotatedOffset(localX, localY, localX2, localY2);
    }

    private void ComputeRotatedOffset(float localX, float localY, float localX2, float localY2)
    {
        float rad = Rotation * (MathF.PI / 180f);
        float cos = MathF.Cos(rad);
        float sin = MathF.Sin(rad);
        float lxCos = localX * cos, lxSin = localX * sin;
        float lyCos = localY * cos, lySin = localY * sin;
        float lx2Cos = localX2 * cos, lx2Sin = localX2 * sin;
        float ly2Cos = localY2 * cos, ly2Sin = localY2 * sin;

        // BL, TL, TR, BR
        Offset[0] = lxCos - lySin + X;   Offset[1] = lxSin + lyCos + Y;
        Offset[2] = lxCos - ly2Sin + X;  Offset[3] = lxSin + ly2Cos + Y;
        Offset[4] = lx2Cos - ly2Sin + X; Offset[5] = lx2Sin + ly2Cos + Y;
        Offset[6] = lx2Cos - lySin + X;  Offset[7] = lx2Sin + lyCos + Y;
    }
}

public abstract class VertexAttachment : RigAttachment
{
    public int Id { get; set; }
    public VertexData VertexData { get; set; } = new();
    public VertexAttachment? TimelineAttachment { get; set; }

    public VertexAttachment EffectiveTimelineAttachment => TimelineAttachment ?? this;
}

public sealed class BoundingBoxAttachment : VertexAttachment
{
    public override AttachmentType Type => AttachmentType.BoundingBox;
    public Color4 Color { get; set; } = new(0.38f, 0.94f, 0f, 1f);
}

public sealed class MeshAttachment : VertexAttachment
{
    public override AttachmentType Type => AttachmentType.Mesh;
    public string Path { get; set; } = string.Empty;
    public Color4 Color { get; set; } = Color4.White;
    public float[] RegionUVs { get; set; } = Array.Empty<float>();
    public float[] Uvs { get; set; } = Array.Empty<float>();
    public ushort[] Triangles { get; set; } = Array.Empty<ushort>();
    public int HullLength { get; set; } // vertex count (hull coordinates = HullLength * 2)
    public ushort[]? Edges { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }
    public AtlasRegion? Region { get; set; }

    // Linked mesh metadata (non-null if originally parsed as AttachmentType.LinkedMesh)
    public bool IsLinkedMesh { get; set; }
    public string? ParentSkinName { get; set; }
    public string? ParentMeshName { get; set; }
    public bool InheritTimelines { get; set; }
    public MeshAttachment? ParentMesh { get; set; }

    public void UpdateRegion(AtlasRegion? region, AtlasPage? page)
    {
        Region = region;
        int n = RegionUVs.Length;
        if (Uvs.Length != n) Uvs = new float[n];

        if (region == null || page == null || page.DeclaredWidth <= 0 || page.DeclaredHeight <= 0)
        {
            Array.Copy(RegionUVs, Uvs, n);
            return;
        }

        float pageW = page.DeclaredWidth;
        float pageH = page.DeclaredHeight;
        float origW = region.OriginalWidth > 0 ? region.OriginalWidth : region.Width;
        float origH = region.OriginalHeight > 0 ? region.OriginalHeight : region.Height;
        float offX = region.OffsetX;
        float offY = region.OffsetY;
        float packedW = region.Width;
        float packedH = region.Height;

        switch (region.Degrees)
        {
            case 90:
            {
                float u = region.U - (origH - offY - packedH) / pageW;
                float v = region.V - (origW - offX - packedW) / pageH;
                float w = origH / pageW;
                float h = origW / pageH;
                for (int i = 0; i < n; i += 2)
                {
                    Uvs[i] = u + RegionUVs[i + 1] * w;
                    Uvs[i + 1] = v + (1f - RegionUVs[i]) * h;
                }
                break;
            }
            case 180:
            {
                float u = region.U - (origW - offX - packedW) / pageW;
                float v = region.V - offY / pageH;
                float w = origW / pageW;
                float h = origH / pageH;
                for (int i = 0; i < n; i += 2)
                {
                    Uvs[i] = u + (1f - RegionUVs[i]) * w;
                    Uvs[i + 1] = v + (1f - RegionUVs[i + 1]) * h;
                }
                break;
            }
            case 270:
            {
                float u = region.U - offY / pageW;
                float v = region.V - offX / pageH;
                float w = origH / pageW;
                float h = origW / pageH;
                for (int i = 0; i < n; i += 2)
                {
                    Uvs[i] = u + (1f - RegionUVs[i + 1]) * w;
                    Uvs[i + 1] = v + RegionUVs[i] * h;
                }
                break;
            }
            default:
            {
                float u = region.U - offX / pageW;
                float v = region.V - (origH - offY - packedH) / pageH;
                float w = origW / pageW;
                float h = origH / pageH;
                for (int i = 0; i < n; i += 2)
                {
                    Uvs[i] = u + RegionUVs[i] * w;
                    Uvs[i + 1] = v + RegionUVs[i + 1] * h;
                }
                break;
            }
        }
    }
}

public sealed class PathAttachment : VertexAttachment
{
    public override AttachmentType Type => AttachmentType.Path;
    public bool Closed { get; set; }
    public bool ConstantSpeed { get; set; }
    public float[] Lengths { get; set; } = Array.Empty<float>();
    public Color4 Color { get; set; } = new(1f, 0.5f, 0f, 1f);
}

public sealed class PointAttachment : RigAttachment
{
    public override AttachmentType Type => AttachmentType.Point;
    public float Rotation { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public Color4 Color { get; set; } = new(0.945f, 0.945f, 0f, 1f);
}

public sealed class ClippingAttachment : VertexAttachment
{
    public override AttachmentType Type => AttachmentType.Clipping;
    /// <summary>-1 = null (mask all remaining slots to end of draw order); >= 0 = slot index.</summary>
    public int EndSlotIndex { get; set; } = -1;
    public Color4 Color { get; set; } = new(0.2275f, 0.2275f, 0.8078f, 1f);
}

public sealed class SkinData
{
    public string Name { get; set; } = "default";
    public List<int> BoneIndices { get; } = new();
    public List<int> IkConstraintIndices { get; } = new();
    public List<int> TransformConstraintIndices { get; } = new();
    public List<int> PathConstraintIndices { get; } = new();
    /// <summary>SlotIndex -> (KeyName -> Attachment)</summary>
    public Dictionary<int, Dictionary<string, RigAttachment>> Attachments { get; } = new();

    public void SetAttachment(int slotIndex, string keyName, RigAttachment attachment)
    {
        if (!Attachments.TryGetValue(slotIndex, out var slotMap))
        {
            slotMap = new Dictionary<string, RigAttachment>(StringComparer.Ordinal);
            Attachments[slotIndex] = slotMap;
        }
        slotMap[keyName] = attachment;
    }

    public RigAttachment? GetAttachment(int slotIndex, string keyName)
    {
        return Attachments.TryGetValue(slotIndex, out var slotMap) && slotMap.TryGetValue(keyName, out var att)
            ? att
            : null;
    }
}

public sealed class EventData
{
    public string Name { get; set; } = string.Empty;
    public int IntValue { get; set; }
    public float FloatValue { get; set; }
    public string StringValue { get; set; } = string.Empty;
    public string? AudioPath { get; set; }
    public float Volume { get; set; } = 1f;
    public float Balance { get; set; }
}

// =========================================================================
// Animation Timelines (all 23 v4.0 track types)
// =========================================================================

public readonly record struct BezierHandles(float Cx1, float Cy1, float Cx2, float Cy2);

/// <summary>Precomputed 18-segment forward-differenced Bezier LUT matching UE v4.0 runtime exactly.</summary>
public sealed class BezierLut
{
    public const int Segments = 18;
    // 18 pairs of (x, y) -> 36 floats
    public readonly float[] Points = new float[Segments * 2];

    public static BezierLut Build(float x1, float y1, float cx1, float cy1, float cx2, float cy2, float x2, float y2)
    {
        var lut = new BezierLut();
        const float subdiv1 = 1f / Segments;
        const float subdiv2 = subdiv1 * subdiv1;
        const float subdiv3 = subdiv2 * subdiv1;
        const float pre1 = 3f * subdiv1;
        const float pre2 = 3f * subdiv2;
        const float pre4 = 6f * subdiv2;
        const float pre5 = 6f * subdiv3;

        float tmp1x = x1 - cx1 * 2f + cx2;
        float tmp1y = y1 - cy1 * 2f + cy2;
        float tmp2x = (cx1 - cx2) * 3f - x1 + x2;
        float tmp2y = (cy1 - cy2) * 3f - y1 + y2;

        float dfx = (cx1 - x1) * pre1 + tmp1x * pre2 + tmp2x * subdiv3;
        float dfy = (cy1 - y1) * pre1 + tmp1y * pre2 + tmp2y * subdiv3;
        float ddfx = tmp1x * pre4 + tmp2x * pre5;
        float ddfy = tmp1y * pre4 + tmp2y * pre5;
        float dddfx = tmp2x * pre5;
        float dddfy = tmp2y * pre5;

        float x = x1, y = y1;
        for (int i = 0; i < Segments * 2; i += 2)
        {
            x += dfx;
            y += dfy;
            dfx += ddfx;
            dfy += ddfy;
            ddfx += dddfx;
            ddfy += dddfy;
            lut.Points[i] = x;
            lut.Points[i + 1] = y;
        }
        return lut;
    }

    /// <summary>The curve table of every gap between two keys; null where that gap is not a bezier.</summary>
    public static BezierLut[]?[] BuildAll(float[] times, float[] values, int channels, CurveType[] curves, BezierHandles[]?[] handles)
    {
        var luts = new BezierLut[]?[Math.Max(0, times.Length - 1)];
        for (int f = 0; f < luts.Length; f++)
        {
            if (f >= curves.Length || curves[f] != CurveType.Bezier || f >= handles.Length ||
                handles[f] is not { } h || h.Length != channels) continue;
            var gap = new BezierLut[channels];
            for (int c = 0; c < channels; c++)
                gap[c] = Build(times[f], values[f * channels + c], h[c].Cx1, h[c].Cy1, h[c].Cx2, h[c].Cy2, times[f + 1], values[(f + 1) * channels + c]);
            luts[f] = gap;
        }
        return luts;
    }

    public float Evaluate(float t, float x1, float y1, float x2, float y2)
    {
        if (t <= x1) return y1;
        if (t >= x2) return y2;

        float prevX = x1;
        float prevY = y1;
        for (int i = 0; i < Segments * 2; i += 2)
        {
            float sx = Points[i];
            float sy = Points[i + 1];
            if (sx >= t)
            {
                float denom = sx - prevX;
                return denom > 1e-7f ? prevY + (sy - prevY) * ((t - prevX) / denom) : sy;
            }
            prevX = sx;
            prevY = sy;
        }

        float lastDenom = x2 - prevX;
        return lastDenom > 1e-7f ? prevY + (y2 - prevY) * ((t - prevX) / lastDenom) : y2;
    }
}

public abstract class TimelineData
{
    public abstract float Duration { get; }
    public abstract int FrameCount { get; }
}

public sealed class SlotAttachmentTimeline : TimelineData
{
    public int SlotIndex { get; set; }
    public float[] Times { get; set; } = Array.Empty<float>();
    public string?[] AttachmentNames { get; set; } = Array.Empty<string?>();
    public override float Duration => Times.Length > 0 ? Times[^1] : 0f;
    public override int FrameCount => Times.Length;
}

public enum SlotColorTimelineKind : byte
{
    Rgba = 1,
    Rgb = 2,
    Rgba2 = 3,
    Rgb2 = 4,
    Alpha = 5
}

public sealed class SlotColorTimeline : TimelineData
{
    public int SlotIndex { get; set; }
    public SlotColorTimelineKind Kind { get; set; }
    public int ChannelCount { get; set; }
    public float[] Times { get; set; } = Array.Empty<float>();
    /// <summary>Flattened [frame * ChannelCount + ch], values in [0..1].</summary>
    public float[] Values { get; set; } = Array.Empty<float>();
    public CurveType[] CurveTypes { get; set; } = Array.Empty<CurveType>();
    /// <summary>Indexed by transition frame (0..FrameCount-2), null unless CurveTypes[f] == Bezier; length = ChannelCount.</summary>
    public BezierHandles[]?[] Beziers { get; set; } = Array.Empty<BezierHandles[]?>();
    public BezierLut[]?[]? BezierLuts { get; set; }

    public override float Duration => Times.Length > 0 ? Times[^1] : 0f;
    public override int FrameCount => Times.Length;
}

public enum BoneTimelineKind : byte
{
    Rotate = 0,
    Translate = 1,
    TranslateX = 2,
    TranslateY = 3,
    Scale = 4,
    ScaleX = 5,
    ScaleY = 6,
    Shear = 7,
    ShearX = 8,
    ShearY = 9
}

public sealed class BoneTimeline : TimelineData
{
    public int BoneIndex { get; set; }
    public BoneTimelineKind Kind { get; set; }
    public int ChannelCount { get; set; }
    public float[] Times { get; set; } = Array.Empty<float>();
    public float[] Values { get; set; } = Array.Empty<float>();
    public CurveType[] CurveTypes { get; set; } = Array.Empty<CurveType>();
    public BezierHandles[]?[] Beziers { get; set; } = Array.Empty<BezierHandles[]?>();
    public BezierLut[]?[]? BezierLuts { get; set; }

    public override float Duration => Times.Length > 0 ? Times[^1] : 0f;
    public override int FrameCount => Times.Length;
}

public sealed class IkConstraintTimeline : TimelineData
{
    public int IkConstraintIndex { get; set; }
    public float[] Times { get; set; } = Array.Empty<float>();
    public float[] Mix { get; set; } = Array.Empty<float>();
    public float[] Softness { get; set; } = Array.Empty<float>();
    public sbyte[] BendDirection { get; set; } = Array.Empty<sbyte>();
    public bool[] Compress { get; set; } = Array.Empty<bool>();
    public bool[] Stretch { get; set; } = Array.Empty<bool>();
    public CurveType[] CurveTypes { get; set; } = Array.Empty<CurveType>();
    /// <summary>2 channels per Bezier segment: [0]=mix, [1]=softness.</summary>
    public BezierHandles[]?[] Beziers { get; set; } = Array.Empty<BezierHandles[]?>();
    public BezierLut[]?[]? BezierLuts { get; set; }

    public override float Duration => Times.Length > 0 ? Times[^1] : 0f;
    public override int FrameCount => Times.Length;
}

public sealed class TransformConstraintTimeline : TimelineData
{
    public int TransformConstraintIndex { get; set; }
    public float[] Times { get; set; } = Array.Empty<float>();
    /// <summary>6 channels per frame: mixRotate, mixX, mixY, mixScaleX, mixScaleY, mixShearY.</summary>
    public float[] Values { get; set; } = Array.Empty<float>();
    public CurveType[] CurveTypes { get; set; } = Array.Empty<CurveType>();
    public BezierHandles[]?[] Beziers { get; set; } = Array.Empty<BezierHandles[]?>();
    public BezierLut[]?[]? BezierLuts { get; set; }

    public override float Duration => Times.Length > 0 ? Times[^1] : 0f;
    public override int FrameCount => Times.Length;
}

public enum PathTimelineKind : byte
{
    Position = 0,
    Spacing = 1,
    Mix = 2
}

public sealed class PathConstraintTimeline : TimelineData
{
    public int PathConstraintIndex { get; set; }
    public PathTimelineKind Kind { get; set; }
    public int ChannelCount { get; set; }
    public float[] Times { get; set; } = Array.Empty<float>();
    public float[] Values { get; set; } = Array.Empty<float>();
    public CurveType[] CurveTypes { get; set; } = Array.Empty<CurveType>();
    public BezierHandles[]?[] Beziers { get; set; } = Array.Empty<BezierHandles[]?>();
    public BezierLut[]?[]? BezierLuts { get; set; }

    public override float Duration => Times.Length > 0 ? Times[^1] : 0f;
    public override int FrameCount => Times.Length;
}

public sealed class DeformTimeline : TimelineData
{
    public int SkinIndex { get; set; }
    public int SlotIndex { get; set; }
    public string AttachmentName { get; set; } = string.Empty;
    public VertexAttachment? Attachment { get; set; }
    public float[] Times { get; set; } = Array.Empty<float>();
    /// <summary>Full per-frame target vertex array (unweighted = full setup+delta coords; weighted = additive bone-local deltas).</summary>
    public float[][] FrameVertices { get; set; } = Array.Empty<float[]>();
    public CurveType[] CurveTypes { get; set; } = Array.Empty<CurveType>();
    public BezierHandles?[] Beziers { get; set; } = Array.Empty<BezierHandles?>();
    public BezierLut?[]? BezierLuts { get; set; }

    public override float Duration => Times.Length > 0 ? Times[^1] : 0f;
    public override int FrameCount => Times.Length;
}

public sealed class DrawOrderKey
{
    public float Time { get; set; }
    /// <summary>Null means reset to default setup order; otherwise array of length slotCount.</summary>
    public int[]? DrawOrder { get; set; }
    /// <summary>Original (SlotIndex, Offset) pairs preserved for lossless binary round-trip.</summary>
    public List<(int SlotIndex, int Amount)> RawOffsets { get; } = new();
}

public sealed class DrawOrderTimeline : TimelineData
{
    public List<DrawOrderKey> Keys { get; } = new();
    public override float Duration => Keys.Count > 0 ? Keys[^1].Time : 0f;
    public override int FrameCount => Keys.Count;
}

public sealed class EventKey
{
    public float Time { get; set; }
    public int EventIndex { get; set; }
    public int IntValue { get; set; }
    public float FloatValue { get; set; }
    public bool HasCustomString { get; set; }
    public string StringValue { get; set; } = string.Empty;
    public float Volume { get; set; } = 1f;
    public float Balance { get; set; }
}

public sealed class EventTimeline : TimelineData
{
    public List<EventKey> Keys { get; } = new();
    public override float Duration => Keys.Count > 0 ? Keys[^1].Time : 0f;
    public override int FrameCount => Keys.Count;
}

public sealed class AnimationData
{
    public string Name { get; set; } = string.Empty;
    public List<TimelineData> Timelines { get; } = new();
    public float Duration { get; set; }

    public void RecomputeDuration()
    {
        float max = 0f;
        foreach (var tl in Timelines)
        {
            if (tl.Duration > max) max = tl.Duration;
        }
        Duration = max;
    }
}

/// <summary>A line dragged out of the editor's rulers. Position is a world X when vertical, else a world Y.</summary>
public readonly record struct RulerGuide(bool IsVertical, float Position);

public sealed class RigDocument
{
    public RigHeader Header { get; set; } = new();
    public List<BoneData> Bones { get; } = new();
    public List<SlotData> Slots { get; } = new();
    public List<IkConstraintData> IkConstraints { get; } = new();
    public List<TransformConstraintData> TransformConstraints { get; } = new();
    public List<PathConstraintData> PathConstraints { get; } = new();
    public SkinData? DefaultSkin { get; set; }
    public List<SkinData> Skins { get; } = new();
    public List<EventData> Events { get; } = new();
    public List<AnimationData> Animations { get; } = new();

    public AtlasDocument? Atlas { get; set; }
    public UeBundleMetadata? UeMetadata { get; set; }

    /// <summary>Non-destructive decoded animated GIF sources shared by <see cref="MediaClips"/>.</summary>
    public List<GifSourceAsset> GifSources { get; } = new();
    /// <summary>Premiere-style timeline GIF media clip blocks bound to Bones &amp; Slots.</summary>
    public List<GifMediaClip> MediaClips { get; } = new();
    /// <summary>Non-destructive motion preset adjustment layers, applied on top of keyframes.</summary>
    public List<MotionLayer> MotionLayers { get; } = new();
    /// <summary>Ruler guides. Saved in the project, never exported.</summary>
    public IReadOnlyList<RulerGuide> Guides { get; set; } = Array.Empty<RulerGuide>();

    // Composition Work Area / Export Region (After Effects / Premiere style loop & export bounds)
    public bool WorkAreaEnabled { get; set; }
    public float WorkAreaStart { get; set; }
    public float WorkAreaEnd { get; set; }

    public float ComputeContentDuration(AnimationData? anim)
    {
        float dur = anim?.Duration ?? 0f;
        if (anim != null)
        {
            for (int i = 0; i < MediaClips.Count; i++)
            {
                var c = MediaClips[i];
                if (c.Enabled && string.Equals(c.AnimationName, anim.Name, StringComparison.Ordinal) && c.TimelineEnd > dur)
                    dur = c.TimelineEnd;
            }
            foreach (var l in MotionLayers)
                if (l.Enabled && string.Equals(l.AnimationName, anim.Name, StringComparison.Ordinal) && l.End > dur)
                    dur = l.End;
        }
        return dur;
    }

    public (float Start, float End) GetEffectiveWorkArea(AnimationData? anim)
    {
        float contentDur = ComputeContentDuration(anim);
        if (WorkAreaEnabled && WorkAreaEnd > WorkAreaStart + 0.02f)
            return (MathF.Max(0f, WorkAreaStart), WorkAreaEnd);
        return (0f, contentDur);
    }

    public GifSourceAsset? FindGifSource(string sourceId)
    {
        for (int i = 0; i < GifSources.Count; i++)
            if (GifSources[i].Id == sourceId) return GifSources[i];
        return null;
    }

    /// <summary>Total bytes consumed when parsed from binary .skel (for diagnostics).</summary>
    public int ParsedBinaryByteCount { get; set; }
    public int TrailingBinaryByteCount { get; set; }

    public SkinData? FindSkin(string name)
    {
        foreach (var skin in Skins)
            if (skin.Name == name) return skin;
        return null;
    }

    public AnimationData? FindAnimation(string name)
    {
        foreach (var anim in Animations)
            if (anim.Name == name) return anim;
        return null;
    }

    /// <summary>Names the pages of a repacked atlas after the game textures they replace, so export still finds them.</summary>
    public void LinkToGameTextures(AtlasDocument newAtlas)
    {
        var gamePages = UeMetadata?.AtlasPages;
        for (int i = 0; gamePages != null && i < newAtlas.Pages.Count && i < gamePages.Count; i++)
        {
            newAtlas.Pages[i].TextureObjectName = gamePages[i].ObjectName;
            newAtlas.Pages[i].TexturePackagePath = gamePages[i].PackagePath;
            newAtlas.Pages[i].TextureObjectPath = gamePages[i].ObjectPath;
        }
    }

    /// <summary>Binds all Region and Mesh attachments in all skins to the attached AtlasDocument.</summary>
    public int BindAtlasRegions()
    {
        int missing = 0;
        foreach (var skin in Skins)
        {
            foreach (var slotMap in skin.Attachments.Values)
            {
                foreach (var att in slotMap.Values)
                {
                    if (att is RegionAttachment regionAtt)
                    {
                        var r = Atlas?.FindRegion(regionAtt.Path);
                        regionAtt.UpdateRegion(r);
                        if (r == null) missing++;
                    }
                    else if (att is MeshAttachment meshAtt)
                    {
                        var r = Atlas?.FindRegion(meshAtt.Path);
                        var page = r != null && Atlas != null && r.PageIndex >= 0 && r.PageIndex < Atlas.Pages.Count
                            ? Atlas.Pages[r.PageIndex]
                            : null;
                        meshAtt.UpdateRegion(r, page);
                        if (r == null) missing++;
                    }
                }
            }
        }
        return missing;
    }
}
