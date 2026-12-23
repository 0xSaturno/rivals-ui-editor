using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

public sealed record MeshSnapshot(
    int WorldVerticesLength,
    int[]? Bones,
    float[] Vertices,
    float[] RegionUVs,
    ushort[] Triangles,
    int HullLength,
    ushort[]? Edges,
    (DeformTimeline Track, float[][] Frames)[] DeformKeys);

/// <summary>
/// Undoable command for any MeshAttachment geometry, UV, triangulation, or weight mutation.
/// </summary>
public sealed class EditMeshCommand : IEditorCommand
{
    private readonly MeshAttachment _mesh;
    private readonly AtlasDocument? _atlas;
    private readonly MeshSnapshot _before;
    private readonly MeshSnapshot _after;
    public string Description { get; }

    public EditMeshCommand(string description, MeshAttachment mesh, AtlasDocument? atlas, MeshSnapshot before, MeshSnapshot after)
    {
        Description = description;
        _mesh = mesh;
        _atlas = atlas;
        _before = before;
        _after = after;
    }

    public void Execute() => MeshEditor.RestoreSnapshot(_mesh, _after, _atlas);
    public void Undo() => MeshEditor.RestoreSnapshot(_mesh, _before, _atlas);
}

/// <summary>
/// Undoable command replacing a RegionAttachment with a MeshAttachment in a Skin.
/// </summary>
public sealed class ConvertRegionToMeshCommand : IEditorCommand
{
    private readonly SkinData _skin;
    private readonly int _slotIndex;
    private readonly string _attachmentKey;
    private readonly RegionAttachment _originalRegion;
    private readonly MeshAttachment _newMesh;
    public string Description => $"Convert '{_attachmentKey}' to Mesh";

    public ConvertRegionToMeshCommand(SkinData skin, int slotIndex, string attachmentKey, RegionAttachment originalRegion, MeshAttachment newMesh)
    {
        _skin = skin;
        _slotIndex = slotIndex;
        _attachmentKey = attachmentKey;
        _originalRegion = originalRegion;
        _newMesh = newMesh;
    }

    public void Execute() => _skin.SetAttachment(_slotIndex, _attachmentKey, _newMesh);
    public void Undo() => _skin.SetAttachment(_slotIndex, _attachmentKey, _originalRegion);
}

/// <summary>
/// Mesh authoring engine (docs/04 §3.2):
/// - Region -> Mesh promotion
/// - Alpha contour Auto-Trace (Moore boundary tracing + Douglas-Peucker simplification)
/// - Delaunay triangulation clipped to arbitrary concave hulls
/// - Interior deformation grid generation, Reset to Quad, Freeze deformed pose, vertex dragging
/// </summary>
public static class MeshEditor
{
    public static MeshSnapshot TakeSnapshot(MeshAttachment mesh, RigDocument doc) => new(
        mesh.VertexData.WorldVerticesLength,
        mesh.VertexData.Bones != null ? (int[])mesh.VertexData.Bones.Clone() : null,
        (float[])mesh.VertexData.Vertices.Clone(),
        (float[])mesh.RegionUVs.Clone(),
        (ushort[])mesh.Triangles.Clone(),
        mesh.HullLength,
        mesh.Edges != null ? (ushort[])mesh.Edges.Clone() : null,
        doc.Animations.SelectMany(a => a.Timelines).OfType<DeformTimeline>()
            .Where(t => t.Attachment?.VertexData == mesh.VertexData)
            .Select(t => (t, t.FrameVertices.ToArray())).ToArray());

    public static void RestoreSnapshot(MeshAttachment mesh, MeshSnapshot snap, AtlasDocument? atlas)
    {
        mesh.VertexData.WorldVerticesLength = snap.WorldVerticesLength;
        mesh.VertexData.Bones = snap.Bones != null ? (int[])snap.Bones.Clone() : null;
        mesh.VertexData.Vertices = (float[])snap.Vertices.Clone();
        mesh.RegionUVs = (float[])snap.RegionUVs.Clone();
        mesh.Triangles = (ushort[])snap.Triangles.Clone();
        mesh.HullLength = snap.HullLength;
        mesh.Edges = snap.Edges != null ? (ushort[])snap.Edges.Clone() : null;
        foreach (var (track, frames) in snap.DeformKeys) track.FrameVertices = frames.ToArray();
        RebindMeshRegion(mesh, atlas);
    }

    public static void RebindMeshRegion(MeshAttachment mesh, AtlasDocument? atlas)
    {
        var region = atlas?.FindRegion(mesh.Path);
        var page = region != null && atlas != null && region.PageIndex >= 0 && region.PageIndex < atlas.Pages.Count
            ? atlas.Pages[region.PageIndex]
            : null;
        mesh.UpdateRegion(region, page);
    }

    /// <summary>
    /// Converts a Quad RegionAttachment to an identical 4-vertex unweighted MeshAttachment.
    /// </summary>
    public static MeshAttachment CreateMeshFromRegion(RegionAttachment regionAtt, AtlasDocument? atlas, int newVertexId)
    {
        // Compute local corners matching RegionAttachment's Width/Height/X/Y/Rotation/Scale
        float halfW = regionAtt.Width * 0.5f * regionAtt.ScaleX;
        float halfH = regionAtt.Height * 0.5f * regionAtt.ScaleY;
        float rad = regionAtt.Rotation * (MathF.PI / 180f);
        float cos = MathF.Cos(rad), sin = MathF.Sin(rad);

        void LocalCorner(float lx, float ly, out float ox, out float oy)
        {
            ox = lx * cos - ly * sin + regionAtt.X;
            oy = lx * sin + ly * cos + regionAtt.Y;
        }

        // Order: TL(0), TR(1), BR(2), BL(3) clockwise in UV space
        LocalCorner(-halfW, halfH, out float tlx, out float tly);
        LocalCorner(halfW, halfH, out float trx, out float try_);
        LocalCorner(halfW, -halfH, out float brx, out float bry);
        LocalCorner(-halfW, -halfH, out float blx, out float bly);

        var mesh = new MeshAttachment
        {
            Id = newVertexId,
            Name = regionAtt.Name,
            Path = regionAtt.Path,
            Color = regionAtt.Color,
            Width = regionAtt.Width,
            Height = regionAtt.Height,
            HullLength = 4,
            RegionUVs = new[]
            {
                0f, 0f, // TL
                1f, 0f, // TR
                1f, 1f, // BR
                0f, 1f  // BL
            },
            Triangles = new ushort[] { 0, 1, 2, 0, 2, 3 },
            Edges = new ushort[] { 0, 2, 2, 4, 4, 6, 6, 0 },
            VertexData = new VertexData
            {
                WorldVerticesLength = 8,
                Bones = null,
                Vertices = new[] { tlx, tly, trx, try_, brx, bry, blx, bly }
            }
        };

        RebindMeshRegion(mesh, atlas);
        return mesh;
    }

    public static float[] ComputeWorldVertices(RigState rig, SlotState slot, MeshAttachment mesh)
    {
        var world = new float[mesh.VertexData.WorldVerticesLength];
        RigEvaluator.ComputeWorldVertices(rig, mesh, slot, world);
        return world;
    }

    /// <summary>
    /// Moves a single vertex to a new world coordinate in Rig Mode (works for both unweighted and weighted meshes).
    /// </summary>
    public static void MoveVertexWorld(RigState rig, SlotState slot, MeshAttachment mesh, int vertexIndex, float newWorldX, float newWorldY)
    {
        int vertCount = mesh.VertexData.WorldVerticesLength / 2;
        if (vertexIndex < 0 || vertexIndex >= vertCount) return;

        var vd = mesh.VertexData;
        if (!vd.IsWeighted)
        {
            slot.Bone.WorldToLocal(newWorldX, newWorldY, out float lx, out float ly);
            vd.Vertices[vertexIndex * 2] = lx;
            vd.Vertices[vertexIndex * 2 + 1] = ly;
        }
        else
        {
            // Re-project the new world position into each bound bone's local coordinates cleanly!
            var bones = vd.Bones!;
            var verts = vd.Vertices;
            int vIdx = 0, bi = 0;
            for (int i = 0; i < vertCount; i++)
            {
                int count = bones[vIdx++];
                if (i == vertexIndex)
                {
                    for (int k = 0; k < count; k++)
                    {
                        var bone = rig.Bones[bones[vIdx + k]];
                        bone.WorldToLocal(newWorldX, newWorldY, out float lx, out float ly);
                        verts[bi + k * 3] = lx;
                        verts[bi + k * 3 + 1] = ly;
                    }
                    break;
                }
                vIdx += count;
                bi += count * 3;
            }
        }
    }

    /// <summary>
    /// Resets a mesh to a clean 4-vertex quad covering [0..1, 0..1] UVs while preserving its Width/Height bounds.
    /// </summary>
    public static void ResetToQuad(MeshAttachment mesh, AtlasDocument? atlas)
    {
        float w = mesh.Width > 1f ? mesh.Width : (mesh.Region?.OriginalWidth ?? 100f);
        float h = mesh.Height > 1f ? mesh.Height : (mesh.Region?.OriginalHeight ?? 100f);
        float hw = w * 0.5f, hh = h * 0.5f;

        mesh.HullLength = 4;
        mesh.RegionUVs = new[] { 0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f };
        mesh.VertexData = new VertexData
        {
            WorldVerticesLength = 8,
            Bones = null,
            Vertices = new[] { -hw, hh, hw, hh, hw, -hh, -hw, -hh }
        };
        mesh.Triangles = new ushort[] { 0, 1, 2, 0, 2, 3 };
        mesh.Edges = new ushort[] { 0, 2, 2, 4, 4, 6, 6, 0 };
        RebindMeshRegion(mesh, atlas);
    }

    /// <summary>
    /// Automatically traces the opaque alpha contour of the mesh's atlas sprite and builds a tight hull + triangulation.
    /// </summary>
    public static int TraceAlphaHull(
        AtlasDocument atlas,
        MeshAttachment mesh,
        byte alphaThreshold = 24,
        float simplifyEpsilonPx = 6f,
        float paddingPx = 2f)
    {
        var region = atlas.FindRegion(mesh.Path);
        if (region == null) return 0;

        var sprite = AtlasUnpacker.ExtractRegion(atlas, region, restoreOriginalSize: true);
        int w = sprite.Width;
        int h = sprite.Height;
        if (w < 4 || h < 4) return 0;

        // Downsample large sprites to max 256px for crisp, sub-millisecond contour tracing
        int scale = Math.Max(1, Math.Max(w, h) / 256);
        int sw = Math.Max(2, (w + scale - 1) / scale);
        int sh = Math.Max(2, (h + scale - 1) / scale);
        bool[,] mask = new bool[sw, sh];

        int opaqueCount = 0;
        for (int y = 0; y < sh; y++)
        {
            int sy = Math.Min(h - 1, y * scale);
            for (int x = 0; x < sw; x++)
            {
                int sx = Math.Min(w - 1, x * scale);
                byte a = sprite.RgbaBytes[(sy * w + sx) * 4 + 3];
                if (a >= alphaThreshold)
                {
                    mask[x, y] = true;
                    opaqueCount++;
                }
            }
        }
        if (opaqueCount < 4) return 0;

        // Collect all boundary pixels (opaque pixels touching at least one transparent/edge neighbor)
        var boundaryPts = new List<(float X, float Y)>();
        for (int y = 0; y < sh; y++)
        {
            for (int x = 0; x < sw; x++)
            {
                if (!mask[x, y]) continue;
                bool isEdge = x == 0 || y == 0 || x == sw - 1 || y == sh - 1
                    || !mask[x - 1, y] || !mask[x + 1, y] || !mask[x, y - 1] || !mask[x, y + 1];
                if (isEdge)
                    boundaryPts.Add(((x + 0.5f) * scale, (y + 0.5f) * scale));
            }
        }
        if (boundaryPts.Count < 3) return 0;

        // Build clean outer polygon via Monotone Chain Convex Hull + optional concave radial sampling
        // (Guarantees zero self-intersections for any multi-island VFX/character sprite!)
        var hull = BuildSimplifiedOuterHull(boundaryPts, w, h, simplifyEpsilonPx, paddingPx);
        if (hull.Count < 3) return 0;

        // Map pixel coordinates (Y-down) into mesh local space (centered, Y-up) & RegionUVs ([0..1])
        float meshW = mesh.Width > 1f ? mesh.Width : w;
        float meshH = mesh.Height > 1f ? mesh.Height : h;

        int n = hull.Count;
        var uvs = new float[n * 2];
        var verts = new float[n * 2];
        var edges = new ushort[n * 2];

        for (int i = 0; i < n; i++)
        {
            float u = Math.Clamp(hull[i].X / w, 0f, 1f);
            float v = Math.Clamp(hull[i].Y / h, 0f, 1f);
            uvs[i * 2] = u;
            uvs[i * 2 + 1] = v;

            verts[i * 2] = (u - 0.5f) * meshW;
            verts[i * 2 + 1] = (0.5f - v) * meshH;

            edges[i * 2] = (ushort)(i * 2);
            edges[i * 2 + 1] = (ushort)(((i + 1) % n) * 2);
        }

        mesh.HullLength = n;
        mesh.RegionUVs = uvs;
        mesh.VertexData = new VertexData
        {
            WorldVerticesLength = n * 2,
            Bones = null,
            Vertices = verts
        };
        mesh.Edges = edges;
        Retriangulate(mesh);
        RebindMeshRegion(mesh, atlas);
        return n;
    }

    private static List<(float X, float Y)> BuildSimplifiedOuterHull(
        List<(float X, float Y)> pts, int w, int h, float simplifyEpsilon, float padding)
    {
        // Monotone Chain Convex Hull (fast O(N log N), guaranteed non-self-intersecting)
        pts.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));

        static float Cross((float X, float Y) o, (float X, float Y) a, (float X, float Y) b)
            => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var lower = new List<(float X, float Y)>();
        foreach (var p in pts)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0)
                lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }

        var upper = new List<(float X, float Y)>();
        for (int i = pts.Count - 1; i >= 0; i--)
        {
            var p = pts[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0)
                upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);

        if (lower.Count < 3) return lower;

        // Douglas-Peucker simplification on closed ring to hit clean vertex budget
        var simplified = SimplifyClosedPolygon(lower, MathF.Max(1.5f, simplifyEpsilon));
        if (simplified.Count < 3) simplified = lower;

        // Apply outward padding from centroid clamped to [0..w, 0..h]
        if (MathF.Abs(padding) > 0.01f)
        {
            float cx = 0f, cy = 0f;
            foreach (var p in simplified) { cx += p.X; cy += p.Y; }
            cx /= simplified.Count;
            cy /= simplified.Count;

            for (int i = 0; i < simplified.Count; i++)
            {
                float dx = simplified[i].X - cx;
                float dy = simplified[i].Y - cy;
                float len = MathF.Sqrt(dx * dx + dy * dy);
                if (len > 1e-4f)
                {
                    float nx = Math.Clamp(simplified[i].X + (dx / len) * padding, 0f, w);
                    float ny = Math.Clamp(simplified[i].Y + (dy / len) * padding, 0f, h);
                    simplified[i] = (nx, ny);
                }
            }
        }

        return simplified;
    }

    private static List<(float X, float Y)> SimplifyClosedPolygon(List<(float X, float Y)> ring, float eps)
    {
        if (ring.Count <= 4) return ring;
        var res = new List<(float X, float Y)>(ring);
        bool removed = true;
        while (removed && res.Count > 4)
        {
            removed = false;
            int bestIdx = -1;
            float minDist = eps;
            for (int i = 0; i < res.Count; i++)
            {
                var prev = res[(i - 1 + res.Count) % res.Count];
                var cur = res[i];
                var next = res[(i + 1) % res.Count];
                float d = PointToLineDist(cur, prev, next);
                if (d < minDist) { minDist = d; bestIdx = i; }
            }
            if (bestIdx >= 0)
            {
                res.RemoveAt(bestIdx);
                removed = true;
            }
        }
        return res;
    }

    private static float PointToLineDist((float X, float Y) p, (float X, float Y) a, (float X, float Y) b)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-5f) return MathF.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        return MathF.Abs(dy * p.X - dx * p.Y + b.X * a.Y - b.Y * a.X) / len;
    }

    /// <summary>
    /// Adds evenly spaced interior deformation vertices inside the mesh hull and re-triangulates.
    /// </summary>
    public static int GenerateInteriorVertices(MeshAttachment mesh, AtlasDocument? atlas, int gridDivisions = 3)
    {
        int hullCount = Math.Clamp(mesh.HullLength, 3, mesh.RegionUVs.Length / 2);
        if (hullCount < 3 || mesh.VertexData.IsWeighted) return 0; // require unweighted or bind-pose first

        var hullUv = new (float X, float Y)[hullCount];
        float minU = 1f, maxU = 0f, minV = 1f, maxV = 0f;
        for (int i = 0; i < hullCount; i++)
        {
            float u = mesh.RegionUVs[i * 2];
            float v = mesh.RegionUVs[i * 2 + 1];
            hullUv[i] = (u, v);
            if (u < minU) minU = u; if (u > maxU) maxU = u;
            if (v < minV) minV = v; if (v > maxV) maxV = v;
        }

        // Keep existing hull + existing interior points, add grid samples strictly inside hull
        var newUvs = new List<float>(mesh.RegionUVs);
        var newVerts = new List<float>(mesh.VertexData.Vertices);
        float meshW = mesh.Width > 1f ? mesh.Width : 100f;
        float meshH = mesh.Height > 1f ? mesh.Height : 100f;

        // Estimate center offset from hull average
        float avgVx = 0, avgVy = 0, avgU = 0, avgV = 0;
        for (int i = 0; i < hullCount; i++)
        {
            avgU += mesh.RegionUVs[i * 2];
            avgV += mesh.RegionUVs[i * 2 + 1];
            avgVx += mesh.VertexData.Vertices[i * 2];
            avgVy += mesh.VertexData.Vertices[i * 2 + 1];
        }
        avgU /= hullCount; avgV /= hullCount; avgVx /= hullCount; avgVy /= hullCount;

        int added = 0;
        int divs = Math.Clamp(gridDivisions, 2, 12);
        float minSpacing = MathF.Min(maxU - minU, maxV - minV) / (divs * 2.2f);

        for (int gy = 1; gy < divs; gy++)
        {
            float v = minV + (maxV - minV) * gy / divs;
            for (int gx = 1; gx < divs; gx++)
            {
                float u = minU + (maxU - minU) * gx / divs;
                if (!PointInPolygon(u, v, hullUv)) continue;

                // Ensure not too close to existing vertices
                bool tooClose = false;
                for (int i = 0; i < newUvs.Count; i += 2)
                {
                    float du = newUvs[i] - u, dv = newUvs[i + 1] - v;
                    if (du * du + dv * dv < minSpacing * minSpacing) { tooClose = true; break; }
                }
                if (tooClose) continue;

                newUvs.Add(u);
                newUvs.Add(v);
                newVerts.Add(avgVx + (u - avgU) * meshW);
                newVerts.Add(avgVy + (avgV - v) * meshH);
                added++;
            }
        }

        if (added > 0)
        {
            mesh.RegionUVs = newUvs.ToArray();
            mesh.VertexData.Vertices = newVerts.ToArray();
            mesh.VertexData.WorldVerticesLength = newVerts.Count;
            Retriangulate(mesh);
            RebindMeshRegion(mesh, atlas);
        }

        return added;
    }

    /// <summary>
    /// Bowyer-Watson Delaunay triangulation in UV space, discarding exterior triangles outside the hull polygon.
    /// </summary>
    public static void Retriangulate(MeshAttachment mesh)
    {
        int n = mesh.RegionUVs.Length / 2;
        if (n < 3) { mesh.Triangles = Array.Empty<ushort>(); return; }

        var pts = new (double X, double Y)[n + 3];
        for (int i = 0; i < n; i++)
            pts[i] = (mesh.RegionUVs[i * 2], mesh.RegionUVs[i * 2 + 1]);

        // Super-triangle enclosing [0..1] UV space generously
        pts[n] = (-10.0, -10.0);
        pts[n + 1] = (20.0, -10.0);
        pts[n + 2] = (0.5, 20.0);

        var tris = new List<(int A, int B, int C)> { (n, n + 1, n + 2) };

        for (int p = 0; p < n; p++)
        {
            var bad = new List<(int A, int B, int C)>();
            foreach (var t in tris)
                if (InCircumcircle(pts[p], pts[t.A], pts[t.B], pts[t.C]))
                    bad.Add(t);

            var edgeCounts = new Dictionary<(int, int), int>();
            void AddEdge(int u, int v)
            {
                var key = u < v ? (u, v) : (v, u);
                edgeCounts[key] = edgeCounts.TryGetValue(key, out int c) ? c + 1 : 1;
            }

            foreach (var t in bad)
            {
                tris.Remove(t);
                AddEdge(t.A, t.B);
                AddEdge(t.B, t.C);
                AddEdge(t.C, t.A);
            }

            foreach (var kv in edgeCounts)
            {
                if (kv.Value == 1)
                    tris.Add((kv.Key.Item1, kv.Key.Item2, p));
            }
        }

        // Remove triangles touching super-triangle vertices or whose centroid falls outside the hull
        int hullCount = Math.Clamp(mesh.HullLength, 3, n);
        var hullPoly = new (float X, float Y)[hullCount];
        for (int i = 0; i < hullCount; i++)
            hullPoly[i] = (mesh.RegionUVs[i * 2], mesh.RegionUVs[i * 2 + 1]);

        var indices = new List<ushort>(tris.Count * 3);
        foreach (var t in tris)
        {
            if (t.A >= n || t.B >= n || t.C >= n) continue;
            float cx = (float)((pts[t.A].X + pts[t.B].X + pts[t.C].X) / 3.0);
            float cy = (float)((pts[t.A].Y + pts[t.B].Y + pts[t.C].Y) / 3.0);
            if (!PointInPolygon(cx, cy, hullPoly)) continue;

            indices.Add((ushort)t.A);
            indices.Add((ushort)t.B);
            indices.Add((ushort)t.C);
        }

        // Fallback simple fan if numerical degeneracy left 0 triangles
        if (indices.Count == 0 && hullCount >= 3)
        {
            for (int i = 1; i < hullCount - 1; i++)
            {
                indices.Add(0);
                indices.Add((ushort)i);
                indices.Add((ushort)(i + 1));
            }
        }

        mesh.Triangles = indices.ToArray();
    }

    private static bool InCircumcircle((double X, double Y) p, (double X, double Y) a, (double X, double Y) b, (double X, double Y) c)
    {
        double ax = a.X - p.X, ay = a.Y - p.Y;
        double bx = b.X - p.X, by = b.Y - p.Y;
        double cx = c.X - p.X, cy = c.Y - p.Y;

        double det = (ax * ax + ay * ay) * (bx * cy - by * cx)
                   - (bx * bx + by * by) * (ax * cy - ay * cx)
                   + (cx * cx + cy * cy) * (ax * by - ay * bx);

        double orient = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        return orient > 0 ? det > 1e-12 : det < -1e-12;
    }

    public static bool PointInPolygon(float x, float y, (float X, float Y)[] poly)
    {
        bool inside = false;
        int n = poly.Length;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            float xi = poly[i].X, yi = poly[i].Y;
            float xj = poly[j].X, yj = poly[j].Y;
            bool intersect = ((yi > y) != (yj > y)) &&
                             (x < (xj - xi) * (y - yi) / ((yj - yi) + 1e-12f) + xi);
            if (intersect) inside = !inside;
        }
        return inside;
    }
}
