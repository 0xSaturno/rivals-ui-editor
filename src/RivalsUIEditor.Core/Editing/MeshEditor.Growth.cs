using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using SkiaSharp;

namespace RivalsUIEditor.Core.Editing;

/// <summary>Growing a mesh around art that was added to its sprite. The part that was there keeps its vertices, triangles, weights and deform keys.</summary>
public static partial class MeshEditor
{
    /// <summary>The added art that no layer shows, because it is outside every mesh outline.</summary>
    public static List<(int X, int Y)> HiddenArt(RigDocument doc, SpriteArt art)
    {
        var users = doc.Skins.SelectMany(s => s.Attachments.Values).SelectMany(byName => byName.Values).ToList();
        if (users.OfType<RegionAttachment>().Any(r => r.Path == art.Sprite)) return new(); // shown whole
        var outlines = users.OfType<MeshAttachment>().Where(m => m.Path == art.Sprite && m.HullLength >= 3).Select(m => Outline(m.RegionUVs, m.HullLength)).ToList();
        return outlines.Count == 0 ? new() : Outside(art, art.Added, outlines);
    }

    /// <summary>
    /// Grows the meshes of a sprite until all its added art shows. Each piece goes to the nearest mesh, and to meshes that show the same part of the picture.
    /// Changes nothing itself: run an <see cref="EditMeshCommand"/> for each result.
    /// </summary>
    public static List<(MeshAttachment Mesh, MeshSnapshot Before, MeshSnapshot After)> GrowAround(RigState rig, SpriteArt art)
    {
        var doc = rig.Document;
        var corners = PackedCorners(doc.Atlas?.FindRegion(art.Sprite)).Select((c, i) => c * (i % 2 == 0 ? art.Width : art.Height)).ToArray();
        var meshes = doc.Skins.SelectMany(s => s.Attachments)
            .SelectMany(slot => slot.Value.Values.OfType<MeshAttachment>().Where(m => m.Path == art.Sprite && m.HullLength >= 3 && m.Triangles.Length >= 3).Select(m => (Slot: rig.Slots[slot.Key], Mesh: m)))
            .DistinctBy(p => p.Mesh.VertexData).ToList();
        var before = meshes.Select(p => TakeSnapshot(p.Mesh, doc)).ToArray();
        var now = before.ToArray();
        var left = HiddenArt(doc, art);

        const int Rounds = 12; // then everything that is left goes in one piece
        for (int round = 1; left.Count > 0 && meshes.Count > 0 && round <= Rounds; round++)
        {
            var piece = round < Rounds ? LargestPiece(left) : left;
            var around = SimplifyOutward(ConvexHull(piece.SelectMany(c => Enumerable.Range(0, 4).Select(i => // with a margin of 1 px, inside the packed picture
                (Math.Clamp((c.X + i % 2) * art.Step + (i % 2 * 2 - 1), corners[0], corners[4]), Math.Clamp((c.Y + i / 2) * art.Step + (i / 2 * 2 - 1), corners[1], corners[5])))).ToList()), 6f, corners);

            var outlines = now.Select(m => Outline(m.RegionUVs, m.HullLength).Select(p => new SKPoint(p.X * art.Width, p.Y * art.Height)).ToArray()).ToArray();
            int nearest = Enumerable.Range(0, now.Length).MinBy(i => NearestEdge(outlines[i], around).Distance);
            for (int i = 0; i < now.Length; i++)
                if (i == nearest || ShowSamePart(outlines[i], outlines[nearest]))
                    now[i] = Grow(rig, meshes[i].Slot, now[i], outlines[i], around, art) ?? now[i];

            var hidden = Outside(art, left, now.Select(m => Outline(m.RegionUVs, m.HullLength)).ToList());
            left = hidden.Count < left.Count ? hidden : left.Except(piece).ToList(); // a piece that can't be reached must not block the others
        }
        return Enumerable.Range(0, now.Length).Where(i => now[i] != before[i]).Select(i => (meshes[i].Mesh, before[i], now[i])).ToList();
    }

    private static (float X, float Y)[] Outline(float[] uvs, int hull) => Enumerable.Range(0, hull).Select(i => (uvs[i * 2], uvs[i * 2 + 1])).ToArray();

    private static List<(int X, int Y)> Outside(SpriteArt art, List<(int X, int Y)> cells, List<(float X, float Y)[]> outlines) =>
        cells.Where(c => !outlines.Any(o => PointInPolygon((c.X + 0.5f) * art.Step / art.Width, (c.Y + 0.5f) * art.Step / art.Height, o))).ToList();

    /// <summary>The most cells that hang together. Gaps of up to two cells don't part them.</summary>
    private static List<(int X, int Y)> LargestPiece(List<(int X, int Y)> cells)
    {
        var todo = cells.ToHashSet();
        var largest = new List<(int X, int Y)>();
        while (todo.Count > largest.Count)
        {
            var piece = new List<(int X, int Y)> { todo.First() };
            todo.Remove(piece[0]);
            for (int i = 0; i < piece.Count; i++)
                for (int dy = -3; dy <= 3; dy++)
                    for (int dx = -3; dx <= 3; dx++)
                        if (todo.Remove((piece[i].X + dx, piece[i].Y + dy))) piece.Add((piece[i].X + dx, piece[i].Y + dy));
            if (piece.Count > largest.Count) largest = piece;
        }
        return largest;
    }

    private const float Same = 0.02f; // px between two points that count as one

    private static (int Edge, float Distance) NearestEdge(SKPoint[] outline, List<(float X, float Y)> shape)
    {
        var ring = shape.Select(p => new SKPoint(p.X, p.Y)).ToArray();
        return Enumerable.Range(0, outline.Length).Select(i =>
        {
            var (a, b) = (outline[i], outline[(i + 1) % outline.Length]);
            return (i, MathF.Min(ring.Min(p => Along(p, a, b).Distance), ring.Select((p, k) => MathF.Min(Along(a, p, ring[(k + 1) % ring.Length]).Distance, Along(b, p, ring[(k + 1) % ring.Length]).Distance)).Min()));
        }).MinBy(e => e.Item2);
    }

    /// <summary>How far a point is from a line between two others, and how far along it (0..1) the nearest spot is.</summary>
    private static (float Distance, float T) Along(SKPoint p, SKPoint a, SKPoint b)
    {
        var d = b - a;
        float t = Math.Clamp(((p.X - a.X) * d.X + (p.Y - a.Y) * d.Y) / MathF.Max(d.LengthSquared, 1e-9f), 0f, 1f);
        return (SKPoint.Distance(p, new SKPoint(a.X + d.X * t, a.Y + d.Y * t)), t);
    }

    private static SKPath PathOf(SKPoint[] points)
    {
        var path = new SKPath();
        path.AddPoly(points, close: true);
        return path;
    }

    internal static double Area(IReadOnlyList<SKPoint> ring) =>
        Enumerable.Range(0, ring.Count).Sum(i => (double)ring[i].X * ring[(i + 1) % ring.Count].Y - (double)ring[(i + 1) % ring.Count].X * ring[i].Y) / 2;

    /// <summary>The outer line around two shapes together (or around what they share), without holes.</summary>
    private static List<SKPoint> Combine(SKPoint[] a, SKPoint[] b, SKPathOp op)
    {
        using var pathA = PathOf(a);
        using var pathB = PathOf(b);
        using var result = pathA.Op(pathB, op);
        return result == null ? new() : Rings(result).MaxBy(r => Math.Abs(Area(r))) ?? new();
    }

    /// <summary>The closed lines of a path that has no curves.</summary>
    private static List<List<SKPoint>> Rings(SKPath path)
    {
        var rings = new List<List<SKPoint>>();
        using var it = path.CreateRawIterator();
        var points = new SKPoint[4];
        for (var verb = it.Next(points); verb != SKPathVerb.Done; verb = it.Next(points))
        {
            if (verb == SKPathVerb.Move) rings.Add(new() { points[0] });
            else if (verb == SKPathVerb.Line) rings[^1].Add(points[1]);
        }
        return rings.Select(r => r.Where((p, i) => SKPoint.Distance(p, r[(i + 1) % r.Count]) >= Same).ToList()).Where(r => r.Count >= 3).ToList(); // Skia may repeat the first point at the end
    }

    private static bool ShowSamePart(SKPoint[] a, SKPoint[] b) =>
        Math.Abs(Area(Combine(a, b, SKPathOp.Intersect))) > 0.5 * Math.Min(Math.Abs(Area(a)), Math.Abs(Area(b)));

    /// <summary>
    /// Grows the outline around a shape. New vertices lie where the nearest part of the mesh would continue, and move along with it.
    /// Null when that would break the mesh.
    /// </summary>
    private static MeshSnapshot? Grow(RigState rig, SlotState slot, MeshSnapshot m, SKPoint[] outline, List<(float X, float Y)> shape, SpriteArt art)
    {
        int hull = outline.Length, count = m.RegionUVs.Length / 2;
        SKPoint At(int v) => new(m.RegionUVs[v * 2] * art.Width, m.RegionUVs[v * 2 + 1] * art.Height);

        // Tie the shape to the mesh: to its nearest edge and a bit of the triangle behind that.
        int edge = NearestEdge(outline, shape).Edge;
        if (m.Triangles.Chunk(3).FirstOrDefault(t => t.Contains((ushort)edge) && t.Contains((ushort)((edge + 1) % hull))) is not { } behind) return null;
        var middle = new SKPoint(behind.Average(v => At(v).X), behind.Average(v => At(v).Y));
        var tied = ConvexHull(shape.Concat(new[] { outline[edge], outline[(edge + 1) % hull], middle }.Select(p => (p.X, p.Y))).ToList());
        var ring = Combine(outline, tied.Select(p => new SKPoint(p.X, p.Y)).ToArray(), SKPathOp.Union);
        if (ring.Count < 3 || Math.Abs(Area(ring)) < Math.Abs(Area(outline))) return null;
        if (Area(ring) * Area(outline) < 0) ring.Reverse();

        // The new outline as vertices: old ones where it goes through them, new ones elsewhere.
        var added = new List<(int V, float Share)[]>();
        var onEdge = new List<(int Edge, float T, int Vertex)>();
        var center = Locate(m.RegionUVs, m.Triangles, shape.Average(p => p.X) / art.Width, shape.Average(p => p.Y) / art.Height).Select(p => (ushort)p.V).ToArray();
        var path = new List<int>();
        for (int i = 0; i < ring.Count; i++)
        {
            var (p, next) = (ring[i], ring[(i + 1) % ring.Count]);
            int old = Array.FindIndex(outline, o => SKPoint.Distance(o, p) < Same);
            if (old < 0)
            {
                old = count + added.Count;
                var (cut, t) = Enumerable.Range(0, hull).Select(e => (e, Along(p, outline[e], outline[(e + 1) % hull]))).Where(e => e.Item2.Distance < Same).Select(e => (e.e, e.Item2.T)).DefaultIfEmpty((-1, 0f)).First();
                if (cut >= 0) onEdge.Add((cut, t, old));
                added.Add(cut >= 0 ? new[] { (cut, 1f - t), ((cut + 1) % hull, t) } : Locate(m.RegionUVs, center, p.X / art.Width, p.Y / art.Height)); // all from one triangle, or the new art would get folds
            }
            if (!path.Contains(old)) path.Add(old);
            // Old vertices on a straight line are left out of the ring, but they can bend.
            path.AddRange(Enumerable.Range(0, hull).Where(v => !path.Contains(v) && SKPoint.Distance(outline[v], next) >= Same && SKPoint.Distance(outline[v], p) >= Same && Along(outline[v], p, next).Distance < Same)
                .OrderBy(v => Along(outline[v], p, next).T).ToList());
        }
        if (added.Any(a => a.Length == 0)) return null;

        var grown = Append(rig, slot, m, added.ToArray());
        var order = path.Concat(Enumerable.Range(0, count).Except(path)).ToList();
        return Arrange(grown, order, path.Count);
    }
}
