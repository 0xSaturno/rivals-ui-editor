using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SkiaSharp;

namespace RivalsUIEditor.Core.Codecs;

/// <summary>
/// The drawing inside a T_Vec_Silhouette_* texture. Its 128x128 half-float texels are not a picture: they hold outlines, shaded triangles and
/// crease lines that the game's shader draws sharp at any size. This part reads and draws them the way that shader does, the other part writes them.
/// </summary>
public static partial class VectorSilhouette
{
    public const int TextureSize = 128;
    public const int DataLength = TextureSize * TextureSize * 8;

    /// <summary>The size the editor draws and edits at.</summary>
    public const int CanvasSize = 1024;

    // First texel of each list. The texel rows of a list follow each other, so a list is one plain array.
    private const int Edges = 16 * 128, Triangles = 32 * 128, ColorsA = 48 * 128, ColorsB = 56 * 128, ColorsC = 64 * 128, TriangleIds = 72 * 128, Lines = 88 * 128;
    private const int MostEdges = Triangles - Edges, MostTriangles = ColorsB - ColorsA, MostIdTexels = Lines - TriangleIds, MostLines = (128 * 128 - Lines) / 2;

    // The drawing is cut in 16x16 cells. Each cell lists only what touches it, in four texels next to each other: first item and count of
    // the two outlines in CellMasks and CellArt, of the triangles and lines in CellShading, and the highlight color in CellHighlight.
    private const int Cells = 16, CellMasks = 0, CellArt = 16, CellShading = 32, CellHighlight = 48;
    private const int Header = 64; // highlight and outline softness, 1 when CellHighlight.X is a base alpha, then the color where a cell has no triangle

    /// <summary>What the shader knows about one point before it mixes the layers.</summary>
    private struct Layers
    {
        public float Coverage, Highlight, BaseAlpha;
        public int Triangle;         // the one drawn at this point, -1 for none
        public Vector3 HighlightColor, Creases;
        public Vector4 Shade;        // the triangles' color and alpha
    }

    /// <summary>True when the texture data is a complete drawing in this format. Everything the renderer looks up is checked here.</summary>
    public static bool IsDrawing(byte[]? data)
    {
        if (data is not { Length: DataLength }) return false;
        var t = Unpack(data);
        foreach (var v in t)
            if (!float.IsFinite(v.X + v.Y + v.Z + v.W)) return false;

        static bool Fits(float first, int count, int most) => first is >= 0 and < 32768 && count >= 0 && Int(first) + count <= most;
        for (int cell = 0; cell < Cells * Cells; cell++)
        {
            int at = CellAt(cell);
            Vector4 masks = t[at + CellMasks], art = t[at + CellArt], shading = t[at + CellShading];
            if (!Fits(masks.X, Int(masks.Y) >> 1, MostEdges) || !Fits(masks.Z, Int(masks.W) >> 1, MostEdges) ||
                !Fits(art.X, Int(art.Y) >> 1, MostEdges) || !Fits(art.Z, Int(art.W) >> 1, MostEdges) ||
                !Fits(shading.X, (Int(shading.Y) + 3) >> 2, MostIdTexels) || !Fits(shading.Z, Int(shading.W), MostLines)) return false;
            for (int i = 0; i < Int(shading.Y); i++)
                if (TriangleId(t, shading, i) is < 0 or >= MostTriangles) return false;
        }
        return true;
    }

    /// <summary>Draws the hero art as straight-alpha RGBA, as the hero page shows it.</summary>
    public static byte[] Render(byte[] data, int size) => Render(Unpack(data), size);

    /// <summary>The picture where the mask is white, and nothing where it is black. What was see-through stays so.</summary>
    public static byte[] CutTo(byte[] rgba, byte[] mask)
    {
        var result = (byte[])rgba.Clone();
        for (int i = 0; i < result.Length; i += 4)
            result[i + 3] = ToByte((mask[i] + mask[i + 1] + mask[i + 2]) / 765f * mask[i + 3] / 255f * rgba[i + 3] / 255f);
        return result;
    }

    /// <summary>The picture with the masks of <paramref name="data"/> on it: a yellow line and a tint behind the art for the background cutout, a pink line for the art. Only for the preview.</summary>
    public static byte[] WithMasksShown(byte[] rgba, int size, byte[] data, bool background, bool art)
    {
        Vector3 yellow = new(1f, 0.75f, 0.2f), pink = new(1f, 0.35f, 0.8f);
        var t = Unpack(data);
        var result = new byte[rgba.Length];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                var p = new Vector2((x + 0.5f) / size, (y + 0.5f) / size);
                int cx = (int)(p.X * Cells), cy = (int)(p.Y * Cells), o = (y * size + x) * 4;
                float Inside(Vector4 outline, float soft) => Cover(t, outline.X, outline.Y, p, CornerOf(cx, cy), soft / size);
                var color = new Vector3(rgba[o], rgba[o + 1], rgba[o + 2]) / 255f;
                float alpha = rgba[o + 3] / 255f;

                void Line(Vector4 outline, Vector3 ink)
                {
                    float away = MathF.Abs(Inside(outline, 12f) - 0.5f) * 12f;
                    float line = 1f - Math.Clamp(away - 1.5f, 0f, 1f), rim = 1f - Math.Clamp(away - 3.5f, 0f, 1f);
                    color = Vector3.Lerp(Vector3.Lerp(color, Vector3.Zero, rim), ink, line); // dark on both sides, so it shows on any art
                    alpha = MathF.Max(alpha, rim);
                }

                if (background)
                {
                    var mask = t[cy * 128 + cx + CellMasks];
                    float tint = Inside(mask, 1f) * 0.35f * (1f - alpha), sum = alpha + tint;
                    if (sum > 0f) color = (color * alpha + yellow * tint) / sum;
                    alpha = sum;
                    Line(mask, yellow);
                }
                if (art) Line(t[cy * 128 + cx + CellArt], pink);
                (result[o], result[o + 1], result[o + 2], result[o + 3]) = (ToByte(color.X), ToByte(color.Y), ToByte(color.Z), ToByte(alpha));
            }
        });
        return result;
    }

    public const int ScreenWidth = 1920, ScreenHeight = 1080;

    // CustomTextureSize and TexUVParams of MI_Herodetail_Character_Common
    private const float TextureAspect = 2980f / 2400f, ScaleX = 0.9f, ScaleY = 0.93f, OffsetX = -0.226f, OffsetY = -0.027f;

    /// <summary>The game draws the square data this much wider than high, about 1.28.</summary>
    public const float Aspect = TextureAspect / ScaleX * ScaleY;

    /// <summary>
    /// A square picture of the drawing as the hero page shows it on a 16:9 screen: on the right and cut off at the edges, placed the way the shader does.
    /// </summary>
    public static byte[] OnHeroPage(byte[] rgba, int size)
    {
        float height = ScreenHeight / ScaleY, width = height * Aspect;
        float left = ScreenWidth / 2f - (0.5f + OffsetX) * width, top = ScreenHeight / 2f - (0.5f + OffsetY) * height;

        using var picture = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Marshal.Copy(rgba, 0, picture.GetPixels(), size * size * 4);
        using var screen = new SKBitmap(new SKImageInfo(ScreenWidth, ScreenHeight, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(screen))
        using (var paint = new SKPaint { FilterQuality = SKFilterQuality.High })
        {
            canvas.Clear(SKColors.Transparent);
            canvas.DrawBitmap(picture, SKRect.Create(left, top, width, height), paint);
        }
        var result = new byte[ScreenWidth * ScreenHeight * 4];
        Marshal.Copy(screen.GetPixels(), result, 0, result.Length);
        return result;
    }

    private static byte[] Render(Vector4[] t, int size)
    {
        var rgba = new byte[size * size * 4];
        Parallel.For(0, size, y =>
        {
            for (int x = 0; x < size; x++)
            {
                var c = Mix(LayersAt(t, (x + 0.5f) / size, (y + 0.5f) / size, 1f / size));
                int o = (y * size + x) * 4;
                rgba[o] = ToByte(c.X);
                rgba[o + 1] = ToByte(c.Y);
                rgba[o + 2] = ToByte(c.Z);
                rgba[o + 3] = ToByte(c.W);
            }
        });
        return rgba;
    }

    private static byte ToByte(float v) => (byte)(v * 255f + 0.5f);

    private static Vector4 Mix(in Layers l)
    {
        if (l.Coverage <= 0.001f && l.BaseAlpha <= 0.001f) return Vector4.Zero;
        var shade = Vector3.Clamp(new Vector3(l.Shade.X, l.Shade.Y, l.Shade.Z) * l.Creases, Vector3.Zero, Vector3.One);
        var rgb = Vector3.Lerp(shade, l.HighlightColor, l.Highlight);
        return new Vector4(rgb, Math.Clamp(l.BaseAlpha + (l.Shade.W - l.BaseAlpha) * l.Coverage, 0f, 1f));
    }

    private static Layers LayersAt(Vector4[] t, float u, float v, float pixel)
    {
        pixel = MathF.Max(pixel, 1f / 2048f);
        int cx = Math.Clamp((int)(u * Cells), 0, Cells - 1), cy = Math.Clamp((int)(v * Cells), 0, Cells - 1);
        int cell = cy * 128 + cx;
        var p = new Vector2(u, v);
        var corner = CornerOf(cx, cy);
        Vector4 art = t[cell + CellArt], shading = t[cell + CellShading], header = t[Header];
        var tint = HighlightAt(t, u, v);

        var l = new Layers
        {
            Coverage = Cover(t, art.X, art.Y, p, corner, MathF.Max(header.Y, 0.8f) * pixel),
            Highlight = Cover(t, art.Z, art.W, p, corner, MathF.Max(header.X, 0.8f) * pixel),
            HighlightColor = Vector3.Clamp(new Vector3(tint.Y, tint.Z, tint.W), Vector3.Zero, Vector3.One),
            BaseAlpha = header.Z > 0.5f ? tint.X : 0f,
            Creases = CreasesAt(t, shading, p, pixel * 2048f)
        };
        (l.Triangle, l.Shade) = ShadeAt(t, shading, p, MathF.Max(pixel * 2048f, 1f));
        if (l.Triangle < 0) l.Shade = new Vector4(header.W, t[Header + 1].X, t[Header + 1].Y, 1f);
        return l;
    }

    /// <summary>How much of a pixel an outline covers. Whether the cell's corner is inside is known, so only edges crossed on the way from there count.</summary>
    private static float Cover(Vector4[] t, float start, float packed, Vector2 p, Vector2 corner, float soft)
    {
        int first = Int(start), count = Int(packed);
        bool inside = (count & 1) != 0;
        count >>= 1;
        if (count < 1) return inside ? 1f : 0f;

        float nearest = 1e9f;
        var way = p - corner;
        for (int i = 0; i < count; i++)
        {
            var (a, b) = Segment(t[Edges + first + i]);
            var edge = b - a;
            if (Cross(way, a - corner) > 0f != Cross(way, b - corner) > 0f && Cross(edge, corner - a) > 0f != Cross(edge, p - a) > 0f) inside = !inside;
            nearest = MathF.Min(nearest, DistanceSquared(p, a, edge));
        }
        float distance = MathF.Sqrt(nearest);
        return Math.Clamp((inside ? distance : -distance) / soft + 0.5f, 0f, 1f);
    }

    /// <summary>The color of the triangle at a point, blended with the next one along their border. Distances are in 1/2048 of the drawing.</summary>
    private static (int Triangle, Vector4 Color) ShadeAt(Vector4[] t, Vector4 shading, Vector2 p, float pixel)
    {
        int inner = -1, closest = -1, next = -1, count = Int(shading.Y);
        float innerDepth = -1e9f, closestDepth = -1e9f, nextDepth = -0.55f * pixel;
        Vector3 innerAt = Vector3.UnitX, closestAt = Vector3.UnitX, nextAt = Vector3.UnitX;
        for (int i = 0; i < count; i++)
        {
            int id = TriangleId(t, shading, i);
            var (a, b, c) = Corners(t, id);
            float area = Cross(b - a, c - a);
            if (MathF.Abs(area) < 1e-10f) continue;
            float wb = Cross(p - a, c - a) / area, wc = Cross(b - a, p - a) / area, wa = 1f - wb - wc;
            var at = new Vector3(wa, wb, wc);
            float least = MathF.Min(MathF.Min(wa, wb), wc), high = 2048f * MathF.Abs(area);
            if (least >= 0f)
            {
                float depth = high * MathF.Min(MathF.Min(wa / Vector2.Distance(b, c), wb / Vector2.Distance(a, c)), wc / Vector2.Distance(a, b));
                if (inner < 0 || depth > innerDepth) (inner, innerDepth, innerAt) = (id, depth, at);
                if (depth >= 0.55f * pixel) return (inner, ColorAt(t, inner, innerAt));
                continue;
            }
            if (least > closestDepth) (closest, closestDepth, closestAt) = (id, least, at);
            if (least <= -0.25f || 1f - least - MathF.Max(MathF.Max(wa, wb), wc) < -0.02f) continue;
            var side = wa <= wb && wa <= wc ? c - b : wb <= wc ? c - a : b - a;
            float outside = high * least / side.Length();
            if (outside > nextDepth) (next, nextDepth, nextAt) = (id, outside, at);
        }

        var color = inner >= 0 ? ColorAt(t, inner, innerAt) : closest >= 0 ? ColorAt(t, closest, closestAt) : default;
        if (inner < 0) return (closest, color);
        float border = MathF.Max(innerDepth, -nextDepth);
        if (next >= 0 && border < 0.5f * pixel) color = Vector4.Lerp(ColorAt(t, next, nextAt), color, Math.Clamp(border / pixel + 0.5f, 0f, 1f));
        return (inner, color);
    }

    private static Vector4 ColorAt(Vector4[] t, int triangle, Vector3 at)
    {
        at = Vector3.Clamp(at, Vector3.Zero, Vector3.One);
        at /= MathF.Max(at.X + at.Y + at.Z, 1e-6f);
        return Vector4.Clamp(t[ColorsA + triangle] * at.X + t[ColorsB + triangle] * at.Y + t[ColorsC + triangle] * at.Z, Vector4.Zero, Vector4.One);
    }

    /// <summary>What the crease lines leave of the color below them.</summary>
    private static Vector3 CreasesAt(Vector4[] t, Vector4 shading, Vector2 p, float pixel)
    {
        var left = Vector3.One;
        int first = Int(shading.Z), count = Int(shading.W);
        for (int i = first; i < first + count; i++)
        {
            var (a, b) = Segment(t[Lines + i * 2]);
            var style = t[Lines + i * 2 + 1];
            float distance = MathF.Sqrt(DistanceSquared(p, a, b - a)) * 2048f, whole = MathF.Floor(style.W);
            float feather = MathF.Max((style.W - whole) * 4f, 0.35f), half = feather * 0.5f + whole / 16f;
            feather = MathF.Max(feather, pixel);
            float cover = MathF.Max(0f, MathF.Min(half, distance + feather / 2f) - MathF.Max(-half, distance - feather / 2f)) / feather;
            left = Vector3.Min(left, Vector3.One - cover * (Vector3.One - new Vector3(style.X, style.Y, style.Z)));
        }
        return left;
    }

    private static Vector4 HighlightAt(Vector4[] t, float u, float v)
    {
        float x = Math.Clamp(u * Cells - 0.5f, 0f, 14.9999f), y = Math.Clamp(v * Cells - 0.5f, 0f, 14.9999f);
        int i = (int)x, j = (int)y;
        Vector4 At(int cx, int cy) => t[cy * 128 + CellHighlight + cx];
        return Vector4.Lerp(Vector4.Lerp(At(i, j), At(i + 1, j), x - i), Vector4.Lerp(At(i, j + 1), At(i + 1, j + 1), x - i), y - j);
    }

    private static int CellAt(int cell) => cell / Cells * 128 + cell % Cells;
    private static Vector2 CornerOf(int cx, int cy) => new(cx / 16f + 1.37e-5f, cy / 16f + 1.73e-5f); // off the grid, so it is never on an edge

    private static int TriangleId(Vector4[] t, Vector4 shading, int i) => Int(t[TriangleIds + Int(shading.X) + (i >> 2)][i & 3]);

    private static (Vector2 A, Vector2 B) Segment(Vector4 e) => (new Vector2(e.X + 0.5f, e.Y + 0.5f), new Vector2(e.Z + 0.5f, e.W + 0.5f));

    private static (Vector2 A, Vector2 B, Vector2 C) Corners(Vector4[] t, int triangle)
    {
        var (a, b) = Segment(t[Triangles + triangle * 2]);
        return (a, b, Segment(t[Triangles + triangle * 2 + 1]).A);
    }

    private static int Int(float v) => (int)MathF.Round(v);
    private static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;

    private static float DistanceSquared(Vector2 p, Vector2 a, Vector2 edge) =>
        Vector2.DistanceSquared(p, a + edge * Math.Clamp(Vector2.Dot(p - a, edge) / (edge.LengthSquared() + 1e-12f), 0f, 1f));

    private static Vector4[] Unpack(byte[] data)
    {
        var halves = MemoryMarshal.Cast<byte, Half>(data);
        var t = new Vector4[TextureSize * TextureSize];
        for (int i = 0; i < t.Length; i++)
            t[i] = new Vector4((float)halves[i * 4], (float)halves[i * 4 + 1], (float)halves[i * 4 + 2], (float)halves[i * 4 + 3]);
        return t;
    }

    private static byte[] Pack(Vector4[] t)
    {
        var data = new byte[DataLength];
        var halves = MemoryMarshal.Cast<byte, Half>(data);
        for (int i = 0; i < t.Length; i++)
            for (int k = 0; k < 4; k++) halves[i * 4 + k] = (Half)t[i][k];
        return data;
    }
}
