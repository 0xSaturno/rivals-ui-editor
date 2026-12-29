using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using SkiaSharp;

namespace RivalsUIEditor.Core.Editing;

/// <summary>Auto-Trace: a new outline close around the art, on a mesh that keeps its detail.</summary>
public static partial class MeshEditor
{
    private const int MostCorners = 200; // finer outlines than this are no use to anyone

    /// <summary>
    /// Fits the outline to the visible art of the mesh's sprite. The new outline lies on the old mesh, so the picture stays in place and keeps
    /// its weights and deform keys. Inner vertices inside the new outline stay as they are. Returns the number of outline vertices, 0 when there is nothing to trace.
    /// </summary>
    /// <param name="simplify">How far the outline may be from the art, in 1/300 of the art's size. More gives fewer vertices.</param>
    public static int TraceAlphaHull(RigState rig, SlotState slot, AtlasDocument atlas, MeshAttachment mesh, byte alphaThreshold = 24, float simplify = 6f, float paddingPx = 1f)
    {
        if (atlas.FindRegion(mesh.Path) is not { } region) return 0;
        var sprite = AtlasUnpacker.ExtractRegion(atlas, region, restoreOriginalSize: true);
        int w = sprite.Width, h = sprite.Height;
        if (w < 4 || h < 4) return 0;

        var corners = PackedCorners(region).Select((c, i) => c * (i % 2 == 0 ? w : h)).ToArray();
        var packed = SKRectI.Round(new SKRect(corners[0], corners[1], corners[4], corners[5]));
        using var art = VisibleArt(sprite, alphaThreshold, (int)MathF.Ceiling(paddingPx));
        if (art.IsEmpty) return 0;
        float room = MathF.Max(3f, simplify * Math.Max(art.Bounds.Width, art.Bounds.Height) / 300f); // how far the outline may be from the art

        var old = TakeSnapshot(mesh, rig.Document);
        int count = old.WorldVerticesLength / 2;
        SKPoint At(int v) => new(old.RegionUVs[v * 2] * w, old.RegionUVs[v * 2 + 1] * h);
        for (int attempt = 0; attempt < 4; attempt++) // looser each time the outline gets too fine, as around many specks, and at last a plain hull
        {
            float loose = room * (1 << attempt % 3);
            var outline = attempt < 3 ? OutlineAround(art, packed, loose) : HullAround(art, packed, loose, corners);
            if (outline.Count is < 3 or > MostCorners) continue;
            var ring = WithDetailOf(Enumerable.Range(0, old.HullLength).Select(At), outline, loose * 2f);
            var polygon = ring.Select(p => (p.X, p.Y)).ToArray();
            var kept = Enumerable.Range(0, count).Reverse() // inner vertices first
                .Where(v => PointInPolygon(At(v).X, At(v).Y, polygon) && ring.Select((p, i) => Along(At(v), p, ring[(i + 1) % ring.Count]).Distance).Min() >= (v < old.HullLength ? loose * 3f : loose)) // an old outline vertex close to the outline has a new one there
                .Aggregate(new List<int>(), (list, v) => { if (list.All(o => SKPoint.Distance(At(o), At(v)) >= loose / 2f)) list.Add(v); return list; });
            kept.Reverse();

            var places = ring.Select(p => Locate(old.RegionUVs, old.Triangles, Math.Clamp(p.X / w, 0f, 1f), Math.Clamp(p.Y / h, 0f, 1f))).ToArray();
            if (places[0].Length == 0) return 0; // no triangles to go by
            if (Arrange(Append(rig, slot, old, places), Enumerable.Range(count, ring.Count).Concat(kept).ToList(), ring.Count) is not { } traced) continue;
            RestoreSnapshot(mesh, traced, atlas);
            return ring.Count;
        }
        return 0;
    }

    /// <summary>The visible pixels with a margin around them. Large pictures are read in blocks.</summary>
    private static SKRegion VisibleArt(UnpackedSprite sprite, byte alphaThreshold, int margin)
    {
        int w = sprite.Width, h = sprite.Height, step = Math.Max(1, Math.Max(w, h) / 256);
        var runs = new List<SKRectI>();
        for (int top = 0; top < h; top += step)
        {
            bool Shows(int left)
            {
                for (int y = top; y < Math.Min(h, top + step); y++)
                    for (int x = left; x < Math.Min(w, left + step); x++)
                        if (sprite.RgbaBytes[(y * w + x) * 4 + 3] >= alphaThreshold) return true;
                return false;
            }
            for (int x = 0; x < w; x += step)
            {
                if (!Shows(x)) continue;
                int start = x;
                while (x < w && Shows(x)) x += step;
                runs.Add(new SKRectI(start - margin, top - margin, Math.Min(w, x) + margin, Math.Min(h, top + step) + margin));
            }
        }
        var art = new SKRegion();
        if (runs.Count > 0) art.SetRects(runs.ToArray());
        return art;
    }

    private static SKRegion Spread(SKRegion region, int by)
    {
        var rects = new List<SKRectI>();
        using (var it = region.CreateRectIterator())
            while (it.Next(out var r)) rects.Add(SKRectI.Inflate(r, by, by));
        var spread = new SKRegion();
        if (rects.Count > 0) spread.SetRects(rects.ToArray());
        return spread;
    }

    /// <summary>Fills gaps and notches up to twice this wide.</summary>
    private static SKRegion FillGaps(SKRegion region, int by)
    {
        using var spread = Spread(region, by);
        var frame = SKRectI.Inflate(spread.Bounds, by + 1, by + 1);
        using var around = new SKRegion(frame);
        around.Op(spread, SKRegionOperation.Difference);
        using var back = Spread(around, by);
        var filled = new SKRegion(frame);
        filled.Op(back, SKRegionOperation.Difference);
        return filled;
    }

    /// <summary>
    /// One outline around all the art that follows its shape: never cuts into it, and is at most <paramref name="loose"/> px away, except where it fills
    /// a narrow gap or leads over to a separate piece.
    /// </summary>
    private static List<SKPoint> OutlineAround(SKRegion art, SKRectI packed, float loose)
    {
        int gap = (int)MathF.Ceiling(loose);
        using var filled = FillGaps(art, gap);

        // Tie separate pieces together, each to the nearest one that is already tied.
        var pieces = Rings(filled.GetBoundaryPath()).ToList();
        var main = pieces.MaxBy(r => Math.Abs(Area(r)))!;
        pieces.RemoveAll(r => r == main || Area(r) * Area(main) < 0); // the others turn around holes
        if (pieces.Count * 3 > MostCorners) return new();
        var nearest = pieces.ToDictionary(r => r, _ => (Distance: float.MaxValue, Spot: main[0]));
        for (var tied = main; pieces.Count > 0;)
        {
            foreach (var piece in pieces)
                foreach (var p in piece)
                    foreach (var q in tied)
                        if (SKPoint.DistanceSquared(p, q) < nearest[piece].Distance) nearest[piece] = (SKPoint.DistanceSquared(p, q), q);
            tied = pieces.MinBy(r => nearest[r].Distance)!;
            pieces.Remove(tied);
            var spot = nearest[tied].Spot;
            using var tie = PathOf(ConvexHull(tied.Select(p => (p.X, p.Y)).Concat(new[] { (-gap, -gap), (gap, -gap), (gap, gap), (-gap, gap) }.Select(c => (spot.X + c.Item1, spot.Y + c.Item2))).ToList()).Select(p => new SKPoint(p.X, p.Y)).ToArray());
            using var area = new SKRegion();
            area.SetPath(tie, new SKRegion(SKRectI.Inflate(SKRectI.Ceiling(tie.Bounds), 1, 1)));
            filled.Op(area, SKRegionOperation.Union);
        }
        using var whole = FillGaps(filled, gap);
        using var room = Spread(whole, (int)MathF.Ceiling(loose / 2f));
        room.Op(packed, SKRegionOperation.Intersect);
        return Simplify(Rings(room.GetBoundaryPath()).MaxBy(r => Math.Abs(Area(r)))!, loose / 2f, p => p.X <= packed.Left || p.Y <= packed.Top || p.X >= packed.Right || p.Y >= packed.Bottom);
    }

    private static List<SKPoint> HullAround(SKRegion art, SKRectI packed, float loose, float[] corners)
    {
        using var inside = new SKRegion(art);
        inside.Op(packed, SKRegionOperation.Intersect);
        return SimplifyOutward(ConvexHull(Rings(inside.GetBoundaryPath()).SelectMany(r => r).Select(p => (p.X, p.Y)).ToList()), loose, corners).Select(p => new SKPoint(p.X, p.Y)).ToList();
    }

    /// <summary>
    /// Fewer corners for a closed outline (Douglas-Peucker): it moves by at most <paramref name="by"/> px, and never inward at points that are <paramref name="tight"/>.
    /// </summary>
    internal static List<SKPoint> Simplify(List<SKPoint> ring, float by, Func<SKPoint, bool> tight)
    {
        int n = ring.Count;
        double turn = Math.Sign(Area(ring));
        int far = Enumerable.Range(0, n).MaxBy(i => SKPoint.DistanceSquared(ring[i], ring[0]));
        var kept = new SortedSet<int> { 0, far };
        var todo = new Stack<(int From, int To)>(new[] { (0, far), (far, n) });
        while (todo.TryPop(out var part))
        {
            var (a, b) = (ring[part.From], ring[part.To % n]);
            var (split, worst) = (-1, 0.01f);
            for (int i = part.From + 1; i < part.To; i++)
            {
                var p = ring[i];
                bool cutOff = ((b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X)) * turn < 0;
                float beyond = Along(p, a, b).Distance - (cutOff && tight(p) ? 0f : by);
                if (beyond > worst) (split, worst) = (i, beyond);
            }
            if (split < 0) continue;
            kept.Add(split);
            todo.Push((part.From, split));
            todo.Push((split, part.To));
        }
        return kept.Select(i => ring[i]).ToList();
    }

    /// <summary>Adds a vertex next to each of the old ones, unless there is one closer than <paramref name="spacing"/>. So the outline can still bend where it did.</summary>
    private static List<SKPoint> WithDetailOf(IEnumerable<SKPoint> old, List<SKPoint> outline, float spacing)
    {
        var ring = outline.ToList();
        foreach (var p in old)
        {
            var (edge, (_, t)) = Enumerable.Range(0, ring.Count).Select(i => (i, Along(p, ring[i], ring[(i + 1) % ring.Count]))).MinBy(e => e.Item2.Distance);
            var (a, b) = (ring[edge], ring[(edge + 1) % ring.Count]);
            var spot = new SKPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
            if (SKPoint.Distance(spot, a) >= spacing && SKPoint.Distance(spot, b) >= spacing) ring.Insert(edge + 1, spot);
        }
        return ring;
    }
}
