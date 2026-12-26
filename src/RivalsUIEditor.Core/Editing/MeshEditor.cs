using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using SkiaSharp;

namespace RivalsUIEditor.Core.Editing;

public sealed record MeshSnapshot(
    int WorldVerticesLength,
    int[]? Bones,
    float[] Vertices,
    float[] RegionUVs,
    ushort[] Triangles,
    int HullLength,
    ushort[]? Edges,
    (DeformTimeline Track, float[][] Frames)[] DeformKeys,
    MeshAttachment[] Linked);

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
/// - Auto-Trace (MeshEditor.Trace.cs) and growing around new art (MeshEditor.Growth.cs)
/// - Delaunay triangulation clipped to arbitrary concave hulls
/// - Interior deformation grid generation, Reset to Quad, Freeze deformed pose, vertex dragging
/// </summary>
public static partial class MeshEditor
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
            .Select(t => (t, t.FrameVertices.ToArray())).ToArray(),
        doc.Skins.SelectMany(s => s.Attachments.Values).SelectMany(a => a.Values).OfType<MeshAttachment>()
            .Where(m => m != mesh && m.VertexData == mesh.VertexData).ToArray());

    public static void RestoreSnapshot(MeshAttachment mesh, MeshSnapshot snap, AtlasDocument? atlas)
    {
        mesh.VertexData.WorldVerticesLength = snap.WorldVerticesLength;
        mesh.VertexData.Bones = snap.Bones != null ? (int[])snap.Bones.Clone() : null;
        mesh.VertexData.Vertices = (float[])snap.Vertices.Clone();
        foreach (var (track, frames) in snap.DeformKeys) track.FrameVertices = frames.ToArray();
        foreach (var m in snap.Linked.Prepend(mesh)) // linked meshes share the vertices, so the rest has to match too
        {
            m.RegionUVs = (float[])snap.RegionUVs.Clone();
            m.Triangles = (ushort[])snap.Triangles.Clone();
            m.HullLength = snap.HullLength;
            m.Edges = snap.Edges != null ? (ushort[])snap.Edges.Clone() : null;
            RebindMeshRegion(m, atlas);
        }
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
    /// Converts a Quad RegionAttachment to an identical 4-vertex unweighted MeshAttachment, without the empty margins the atlas has no pixels for.
    /// </summary>
    public static MeshAttachment CreateMeshFromRegion(RegionAttachment regionAtt, AtlasDocument? atlas, int newVertexId)
    {
        // Compute local corners matching RegionAttachment's Width/Height/X/Y/Rotation/Scale
        float halfW = regionAtt.Width * 0.5f * regionAtt.ScaleX;
        float halfH = regionAtt.Height * 0.5f * regionAtt.ScaleY;
        float rad = regionAtt.Rotation * (MathF.PI / 180f);
        float cos = MathF.Cos(rad), sin = MathF.Sin(rad);

        var uvs = PackedCorners(atlas?.FindRegion(regionAtt.Path));
        var corners = uvs.Chunk(2).SelectMany(uv =>
        {
            float lx = (uv[0] * 2f - 1f) * halfW, ly = (1f - uv[1] * 2f) * halfH;
            return new[] { lx * cos - ly * sin + regionAtt.X, lx * sin + ly * cos + regionAtt.Y };
        }).ToArray();

        var mesh = new MeshAttachment
        {
            Id = newVertexId,
            Name = regionAtt.Name,
            Path = regionAtt.Path,
            Color = regionAtt.Color,
            Width = regionAtt.Width,
            Height = regionAtt.Height,
            HullLength = 4,
            RegionUVs = uvs,
            Triangles = new ushort[] { 0, 1, 2, 0, 2, 3 },
            Edges = new ushort[] { 0, 2, 2, 4, 4, 6, 6, 0 },
            VertexData = new VertexData
            {
                WorldVerticesLength = 8,
                Bones = null,
                Vertices = corners
            }
        };

        RebindMeshRegion(mesh, atlas);
        return mesh;
    }

    /// <summary>
    /// Corners (top left, top right, bottom right, bottom left) of the part of a picture that is in the atlas, in 0..1 of the whole picture.
    /// Around it the atlas has other sprites, and a mesh that reaches there shows them.
    /// </summary>
    private static float[] PackedCorners(AtlasRegion? region)
    {
        var (left, top, right, bottom) = (0f, 0f, 1f, 1f);
        if (region is { OriginalWidth: > 0, OriginalHeight: > 0 } r && (r.Width > 1 || r.Height > 1)) // a blank picture is packed as one pixel
        {
            (left, right) = (Math.Clamp(r.OffsetX / (float)r.OriginalWidth, 0f, 1f), Math.Clamp((r.OffsetX + r.Width) / (float)r.OriginalWidth, 0f, 1f));
            (top, bottom) = (Math.Clamp(1f - (r.OffsetY + r.Height) / (float)r.OriginalHeight, 0f, 1f), Math.Clamp(1f - r.OffsetY / (float)r.OriginalHeight, 0f, 1f));
        }
        return new[] { left, top, right, top, right, bottom, left, bottom };
    }

    public static float[] ComputeWorldVertices(RigState rig, SlotState slot, MeshAttachment mesh)
    {
        var world = new float[mesh.VertexData.WorldVerticesLength];
        RigEvaluator.ComputeWorldVertices(rig, mesh, slot, world);
        return world;
    }

    // Vertex tools: each takes the mesh as a snapshot and returns the edited one, or null when the edit would break the mesh.

    /// <summary>
    /// Adds a vertex under a world point without changing the picture. Within <paramref name="reach"/> of the outline it becomes part of the outline,
    /// and within half of that it goes onto an inner edge, because a vertex right next to an edge makes a triangle too thin to bend well.
    /// Null when the point is off the mesh.
    /// </summary>
    public static MeshSnapshot? AddVertex(RigState rig, SlotState slot, MeshSnapshot mesh, float worldX, float worldY, float reach, out int index)
    {
        var world = WorldOf(rig, slot, mesh);
        int count = world.Length / 2, hull = mesh.HullLength;
        SKPoint At(int v) => new(world[v * 2], world[v * 2 + 1]);
        ((int A, int B) Edge, float Distance, float T) Nearest(IEnumerable<(int A, int B)> edges) => edges.Select(e =>
        {
            var (distance, t) = Along(new SKPoint(worldX, worldY), At(e.A), At(e.B));
            return (e, distance, t);
        }).DefaultIfEmpty(((0, 0), float.MaxValue, 0f)).MinBy(e => e.Item2);

        var at = Nearest(Enumerable.Range(0, hull).Select(i => (i, (i + 1) % hull)));
        bool onOutline = at.Distance <= reach;
        if (!onOutline) at = Nearest(EdgesOf(mesh.Triangles));
        index = onOutline ? at.Edge.A + 1 : count;
        var mix = onOutline || at.Distance <= reach / 2 ? new (int V, float Share)[] { (at.Edge.A, 1f - at.T), (at.Edge.B, at.T) } : Locate(world, mesh.Triangles, worldX, worldY);
        if (mix.Length == 0 || mix.Min(m => m.Share) < -1e-4f) return null;
        var order = Enumerable.Range(0, count).ToList();
        order.Insert(index, count);
        return Arrange(Append(rig, slot, mesh, mix), order, onOutline ? hull + 1 : hull);
    }

    /// <summary>Every edge of the triangles once, with the lower vertex first.</summary>
    private static IEnumerable<(int A, int B)> EdgesOf(ushort[] triangles) =>
        triangles.Chunk(3).SelectMany(t => new (int A, int B)[] { (t[0], t[1]), (t[1], t[2]), (t[2], t[0]) }).Select(e => (A: Math.Min(e.A, e.B), B: Math.Max(e.A, e.B))).Distinct();

    /// <summary>
    /// Moves a vertex across the picture while the picture stays where it is, so the mesh can be fitted to the art.
    /// With <paramref name="alongEdge"/> it only goes along the edge nearest to the point, up to just before the vertex at the other end.
    /// Null when the outline would cross itself or lose an inner vertex.
    /// </summary>
    public static MeshSnapshot? SlideVertex(RigState rig, SlotState slot, MeshSnapshot mesh, int vertex, float worldX, float worldY, bool alongEdge = false)
    {
        var world = WorldOf(rig, slot, mesh);
        if (alongEdge)
        {
            SKPoint At(int v) => new(world[v * 2], world[v * 2 + 1]);
            var (_, t, end) = EdgesOf(mesh.Triangles).Where(e => e.A == vertex || e.B == vertex).Select(e => e.A + e.B - vertex)
                .Select(other => (Along(new SKPoint(worldX, worldY), At(vertex), At(other)), other)).Select(e => (e.Item1.Distance, e.Item1.T, e.other)).DefaultIfEmpty((0f, 0f, vertex)).MinBy(e => e.Item1);
            t = Math.Min(t, 0.95f);
            (worldX, worldY) = (At(vertex).X * (1 - t) + At(end).X * t, At(vertex).Y * (1 - t) + At(end).Y * t);
        }
        var at = Locate(world, mesh.Triangles, worldX, worldY);
        if (at.Length == 0 || (vertex >= mesh.HullLength && at.Min(m => m.Share) < -1e-4f)) return null; // an inner vertex has no place off the picture
        // Not past the picture's own borders: there is nothing to show there.
        var area = PackedCorners((slot.Attachment as MeshAttachment)?.Region);
        float u = Math.Clamp(at.Sum(m => m.Share * mesh.RegionUVs[m.V * 2]), area[0], area[4]);
        float v = Math.Clamp(at.Sum(m => m.Share * mesh.RegionUVs[m.V * 2 + 1]), area[1], area[5]);
        var mix = Locate(mesh.RegionUVs, at.Select(m => (ushort)m.V).ToArray(), u, v); // the same triangle, or the vertex would jump away from the mouse on a bent mesh
        if (mix.Length == 0) return null;
        var order = Enumerable.Range(0, mesh.RegionUVs.Length / 2).ToList();
        int moved = order[vertex] = order.Count;
        return Arrange(Append(rig, slot, mesh, mix) with { Triangles = mesh.Triangles.Select(v => v == vertex ? (ushort)moved : v).ToArray() }, order, mesh.HullLength);
    }

    /// <summary>
    /// Deletes a vertex. Cutting off an outline corner puts the inner vertices it uncovers on the outline.
    /// Null when fewer than 3 outline vertices would be left or the outline would cross itself.
    /// </summary>
    public static MeshSnapshot? DeleteVertex(MeshSnapshot mesh, int vertex)
    {
        int count = mesh.RegionUVs.Length / 2, hull = mesh.HullLength;
        var outline = Enumerable.Range(0, Math.Min(hull, count)).ToList();
        if (vertex < hull)
        {
            int prev = (vertex + hull - 1) % hull, next = (vertex + 1) % hull;
            double turn = Side(mesh.RegionUVs, prev, next, vertex) < 0 ? -1 : 1;
            bool Beyond(int a, int b, int p) => Side(mesh.RegionUVs, a, b, p) * turn >= -Flat;
            var uncovered = Enumerable.Range(hull, count - hull).Where(p => Beyond(prev, next, p) && Beyond(next, vertex, p) && Beyond(vertex, prev, p)).ToList();
            float Distance(int a, int b) => float.Hypot(mesh.RegionUVs[a * 2] - mesh.RegionUVs[b * 2], mesh.RegionUVs[a * 2 + 1] - mesh.RegionUVs[b * 2 + 1]);

            // Walk from one neighbor to the other around the outside of the uncovered vertices.
            var path = new List<int>();
            for (int at = prev; uncovered.Count > 0; path.Add(at))
            {
                int best = next;
                foreach (int p in uncovered)
                {
                    double side = Side(mesh.RegionUVs, at, best, p) * turn;
                    if (side > Flat || (side >= -Flat && Distance(at, p) < Distance(at, best))) best = p;
                }
                if (best == next) break;
                uncovered.Remove(best);
                at = best;
            }
            outline.RemoveAt(vertex);
            outline.InsertRange(vertex, path);
        }
        var order = outline.Concat(Enumerable.Range(hull, count - hull).Where(p => p != vertex && !outline.Contains(p))).ToList();
        return Arrange(mesh, order, outline.Count);
    }

    private static float[] WorldOf(RigState rig, SlotState slot, MeshSnapshot m) => ComputeWorldVertices(rig, slot,
        new MeshAttachment { VertexData = new VertexData { WorldVerticesLength = m.WorldVerticesLength, Bones = m.Bones, Vertices = m.Vertices } });

    /// <summary>
    /// Shares of the three corners that make up a point, from the triangle that holds it. Outside the mesh the best placed triangle
    /// is extended and some shares are negative.
    /// </summary>
    private static (int V, float Share)[] Locate(float[] points, ushort[] triangles, float x, float y)
    {
        var best = Array.Empty<(int, float)>();
        double bestInside = double.NegativeInfinity;
        for (int i = 0; i + 2 < triangles.Length; i += 3)
        {
            int a = triangles[i], b = triangles[i + 1], c = triangles[i + 2];
            double ax = points[a * 2] - (double)x, ay = points[a * 2 + 1] - (double)y;
            double bx = points[b * 2] - (double)x, by = points[b * 2 + 1] - (double)y;
            double cx = points[c * 2] - (double)x, cy = points[c * 2 + 1] - (double)y;
            double area = Side(points, a, b, c);
            if (Math.Abs(area) < 1e-9) continue;
            double sa = (bx * cy - by * cx) / area, sb = (cx * ay - cy * ax) / area, sc = 1 - sa - sb;
            double inside = Math.Min(sa, Math.Min(sb, sc));
            if (inside <= bestInside) continue;
            bestInside = inside;
            best = new[] { (a, (float)sa), (b, (float)sb), (c, (float)sc) };
        }
        return best;
    }

    /// <summary>Where each vertex's bone pairs start, plus the end. An unweighted mesh has one pair per vertex.</summary>
    private static int[] PairStarts(MeshSnapshot m)
    {
        var starts = new int[m.WorldVerticesLength / 2 + 1];
        for (int v = 0; v + 1 < starts.Length; v++) starts[v + 1] = starts[v] + (m.Bones?[starts[v] + v] ?? 1);
        return starts;
    }

    /// <summary>Applies an edit to every deform frame, except frames that already don't fit this mesh.</summary>
    private static (DeformTimeline, float[][])[] EditFrames(MeshSnapshot m, int pairs, Func<float[], float[]> edit) =>
        m.DeformKeys.Select(k => (k.Track, k.Frames.Select(f => f.Length == pairs * 2 ? edit(f) : f).ToArray())).ToArray();

    /// <summary>Adds vertices at the end, each mixed from existing ones: position at rest, UV, weights and deform keys. The triangles don't use them yet.</summary>
    private static MeshSnapshot Append(RigState rig, SlotState slot, MeshSnapshot m, params (int V, float Share)[][] mixes)
    {
        float[] Mixed(float[] points) => points.Concat(mixes.SelectMany(mix => new[]
        {
            mix.Sum(s => s.Share * points[s.V * 2]), mix.Sum(s => s.Share * points[s.V * 2 + 1])
        })).ToArray();
        var starts = PairStarts(m);
        var grown = m with { WorldVerticesLength = m.WorldVerticesLength + mixes.Length * 2, RegionUVs = Mixed(m.RegionUVs) };
        if (m.Bones == null) return grown with { Vertices = Mixed(m.Vertices), DeformKeys = EditFrames(m, starts[^1], Mixed) };

        var (rest, restSlot) = WeightEditor.AtRest(rig, slot);
        var at = Mixed(WorldOf(rest, restSlot, m))[m.WorldVerticesLength..];
        var added = mixes.Select(mix =>
            (from s in mix
             where s.Share > 0f
             from pair in Enumerable.Range(starts[s.V], starts[s.V + 1] - starts[s.V])
             let weight = s.Share * m.Vertices[pair * 3 + 2]
             where weight > 1e-4f
             group (Pair: pair, Weight: weight) by m.Bones[pair + s.V + 1] into bone
             orderby bone.Key
             select (Index: bone.Key, Weight: bone.Sum(p => p.Weight), Pairs: bone.ToArray())).ToArray()).ToArray();
        return grown with
        {
            Bones = m.Bones.Concat(added.SelectMany(bones => bones.Select(b => b.Index).Prepend(bones.Length))).ToArray(),
            Vertices = m.Vertices.Concat(added.SelectMany((bones, i) => bones.SelectMany(b =>
            {
                rest.Bones[b.Index].WorldToLocal(at[i * 2], at[i * 2 + 1], out float x, out float y);
                return new[] { x, y, b.Weight / bones.Sum(o => o.Weight) };
            }))).ToArray(),
            DeformKeys = EditFrames(m, starts[^1], f => f.Concat(added.SelectMany(bones => bones).SelectMany(b => new[]
            {
                b.Pairs.Sum(p => p.Weight * f[p.Pair * 2]) / b.Weight,
                b.Pairs.Sum(p => p.Weight * f[p.Pair * 2 + 1]) / b.Weight
            })).ToArray())
        };
    }

    /// <summary>
    /// Keeps the listed vertices in this order, the outline first, and fits the triangles to them. Old edges stay where they can, because a bent
    /// picture jumps when it is cut into other triangles. Null when the outline is broken.
    /// </summary>
    private static MeshSnapshot? Arrange(MeshSnapshot m, List<int> order, int hull)
    {
        var starts = PairStarts(m);
        float[] Pick(float[] data, int perPair) => order.SelectMany(v => data[(starts[v] * perPair)..(starts[v + 1] * perPair)]).ToArray();
        var uvs = order.SelectMany(v => new[] { m.RegionUVs[v * 2], m.RegionUVs[v * 2 + 1] }).ToArray();
        if (!IsOutlineSound(uvs, hull)) return null;

        var place = order.Select((v, i) => (v, i)).ToDictionary(p => p.v, p => p.i);
        var edges = EdgesOf(m.Triangles).Where(e => place.ContainsKey(e.A) && place.ContainsKey(e.B))
            .OrderByDescending(e => e.B) // of two that cross the later one wins, so a moved vertex (it has the highest number) gives way
            .Select(e => (place[e.A], place[e.B])).ToList();
        int stride = m.Bones == null ? 2 : 3;
        var frames = m.DeformKeys.SelectMany(k => k.Frames).Where(f => f.Length == starts[^1] * 2).ToArray();

        // Whether the picture looks the same with edge p-q instead of a-b, at rest, in every deform key and however the bones move.
        // The most it could shift is where the two edges cross.
        bool Stays(int a, int b, int p, int q)
        {
            double sideA = Side(uvs, p, q, a), sideP = Side(uvs, a, b, p);
            double t = sideA / (sideA - Side(uvs, p, q, b)), u = sideP / (sideP - Side(uvs, a, b, q));
            var byBone = new (int V, double Share)[] { (order[a], 1 - t), (order[b], t), (order[p], u - 1), (order[q], -u) }.SelectMany(e =>
                Enumerable.Range(starts[e.V], starts[e.V + 1] - starts[e.V]).Select(pair =>
                    (Bone: m.Bones?[pair + e.V + 1] ?? 0, Pair: pair, Share: e.Share * (m.Bones == null ? 1f : m.Vertices[pair * 3 + 2])))).GroupBy(x => x.Bone).ToArray();
            bool Still(float[] data, int step) => byBone.All(bone =>
                Math.Abs(bone.Sum(x => x.Share * data[x.Pair * step])) < 0.05 && Math.Abs(bone.Sum(x => x.Share * data[x.Pair * step + 1])) < 0.05);
            return byBone.All(bone => Math.Abs(bone.Sum(x => x.Share)) < 0.001) && Still(m.Vertices, stride) && frames.All(f => Still(f, 2));
        }

        return m with
        {
            WorldVerticesLength = order.Count * 2,
            RegionUVs = uvs,
            Bones = m.Bones == null ? null : order.SelectMany(v => m.Bones[(starts[v] + v)..(starts[v + 1] + v + 1)]).ToArray(),
            Vertices = Pick(m.Vertices, stride),
            DeformKeys = EditFrames(m, starts[^1], f => Pick(f, 2)),
            HullLength = hull,
            // shortcut: fold lines drawn inside the mesh in Spine are dropped, keep them if someone needs them back in Spine (the game ignores them)
            Edges = m.Edges == null ? null : Enumerable.Range(0, hull).SelectMany(i => new[] { (ushort)(i * 2), (ushort)((i + 1) % hull * 2) }).ToArray(),
            Triangles = Triangulate(uvs, hull, edges, Stays)
        };
    }

    /// <summary>True when the outline has an area, never touches itself, and holds every inner vertex.</summary>
    private static bool IsOutlineSound(float[] uvs, int hull)
    {
        if (hull < 3 || (hull == 3 && Math.Abs(Side(uvs, 0, 1, 2)) <= Flat)) return false;
        for (int a = 0; a < hull; a++)
            for (int c = a + 2; c < hull; c++)
            {
                int b = a + 1, d = (c + 1) % hull;
                if (d == a) continue;
                bool Apart(int axis) =>
                    MathF.Max(uvs[a * 2 + axis], uvs[b * 2 + axis]) < MathF.Min(uvs[c * 2 + axis], uvs[d * 2 + axis]) ||
                    MathF.Max(uvs[c * 2 + axis], uvs[d * 2 + axis]) < MathF.Min(uvs[a * 2 + axis], uvs[b * 2 + axis]);
                if (!Apart(0) && !Apart(1) && Side(uvs, a, b, c) * Side(uvs, a, b, d) <= 0 && Side(uvs, c, d, a) * Side(uvs, c, d, b) <= 0) return false;
            }
        var outline = Enumerable.Range(0, hull).Select(i => (uvs[i * 2], uvs[i * 2 + 1])).ToArray();
        return Enumerable.Range(hull, uvs.Length / 2 - hull).All(i => PointInPolygon(uvs[i * 2], uvs[i * 2 + 1], outline));
    }

    /// <summary>
    /// Resets a mesh to a clean 4-vertex quad around the whole picture, unbent and placed where the picture is at rest.
    /// Weights are dropped and deform keys go flat, because both belong to the old shape.
    /// </summary>
    public static void ResetToQuad(RigState rig, SlotState slot, MeshAttachment mesh)
    {
        float w = mesh.Width > 1f ? mesh.Width : (mesh.Region?.OriginalWidth ?? 100f);
        float h = mesh.Height > 1f ? mesh.Height : (mesh.Region?.OriginalHeight ?? 100f);
        var old = TakeSnapshot(mesh, rig.Document);
        var uvs = PackedCorners(mesh.Region);
        // Points as complex numbers: multiplying turns and scales them.
        Complex[] Unbent(float[] uv) => uv.Chunk(2).Select(p => new Complex((p[0] - 0.5f) * w, (0.5f - p[1]) * h)).ToArray();
        var flat = Unbent(old.RegionUVs);
        var now = PlacesOnBone().Chunk(2).Select(p => new Complex(p[0], p[1])).ToArray();

        // Of all placements that keep two vertices where they are, take the one that fits all vertices best. A few bent ones don't tilt it.
        var (turn, shift, bestMiss) = (Complex.One, Complex.Zero, double.MaxValue);
        for (int i = 0; i < flat.Length; i++)
            for (int j = i + 1; j < flat.Length; j++)
            {
                if ((flat[j] - flat[i]).Magnitude < 1e-3) continue;
                var t = (now[j] - now[i]) / (flat[j] - flat[i]);
                if (t.Magnitude < 1e-3) continue; // both in one spot: that would shrink the picture to nothing
                var s = now[i] - t * flat[i];
                double miss = 0;
                for (int v = 0; v < flat.Length && miss < bestMiss; v++) miss += (t * flat[v] + s - now[v]).Magnitude;
                if (miss < bestMiss) (turn, shift, bestMiss) = (t, s, miss);
            }
        var corners = Unbent(uvs).Select(c => turn * c + shift).SelectMany(c => new[] { (float)c.Real, (float)c.Imaginary }).ToArray();
        RestoreSnapshot(mesh, old with
        {
            WorldVerticesLength = 8,
            Bones = null,
            Vertices = corners,
            RegionUVs = uvs,
            HullLength = 4,
            Triangles = new ushort[] { 0, 1, 2, 0, 2, 3 },
            Edges = new ushort[] { 0, 2, 2, 4, 4, 6, 6, 0 },
            DeformKeys = old.DeformKeys.Select(k => (k.Track, k.Frames.Select(_ => (float[])corners.Clone()).ToArray())).ToArray()
        }, rig.Document.Atlas);

        float[] PlacesOnBone()
        {
            if (old.Bones == null) return old.Vertices;
            var (rest, restSlot) = WeightEditor.AtRest(rig, slot);
            return WorldOf(rest, restSlot, old).Chunk(2).SelectMany(p =>
            {
                restSlot.Bone.WorldToLocal(p[0], p[1], out float x, out float y);
                return new[] { x, y };
            }).ToArray();
        }
    }

    /// <summary>Monotone Chain Convex Hull (fast O(N log N), guaranteed non-self-intersecting).</summary>
    private static List<(float X, float Y)> ConvexHull(List<(float X, float Y)> pts)
    {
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
        return lower;
    }

    /// <summary>
    /// Fewer corners for a convex outline: an edge goes when the two next to it, made longer, meet close beyond it.
    /// That only ever grows the outline, so it never cuts into the picture.
    /// </summary>
    private static List<(float X, float Y)> SimplifyOutward(List<(float X, float Y)> ring, float eps, float[] corners)
    {
        eps = MathF.Max(1.5f, eps);
        var res = new List<(float X, float Y)>(ring);
        while (res.Count > 4)
        {
            var (edge, meet, nearest) = (-1, (X: 0f, Y: 0f), eps);
            for (int i = 0; i < res.Count; i++)
            {
                var (before, a, b, after) = (res[(i + res.Count - 1) % res.Count], res[i], res[(i + 1) % res.Count], res[(i + 2) % res.Count]);
                float ax = a.X - before.X, ay = a.Y - before.Y, bx = b.X - after.X, by = b.Y - after.Y;
                float det = ax * by - ay * bx;
                if (MathF.Abs(det) < 1e-6f) continue;
                float alongA = ((b.X - a.X) * by - (b.Y - a.Y) * bx) / det, alongB = ((b.X - a.X) * ay - (b.Y - a.Y) * ax) / det;
                if (alongA < 0f || alongB < 0f) continue; // they part
                var m = (X: a.X + ax * alongA, Y: a.Y + ay * alongA);
                float d = PointToLineDist(m, a, b);
                if (d >= nearest || m.X < corners[0] || m.X > corners[4] || m.Y < corners[1] || m.Y > corners[5]) continue;
                (edge, meet, nearest) = (i, m, d);
            }
            if (edge < 0) break;
            res[edge] = meet;
            res.RemoveAt((edge + 1) % res.Count);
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
    /// Adds evenly spaced interior deformation vertices inside the mesh hull and re-triangulates. Each further call makes them denser. The picture, weights and deform keys stay as they are.
    /// </summary>
    public static int GenerateInteriorVertices(RigState rig, SlotState slot, MeshAttachment mesh, AtlasDocument? atlas, int gridDivisions = 3)
    {
        int hullCount = mesh.HullLength;
        if (hullCount < 3 || hullCount > mesh.RegionUVs.Length / 2 || mesh.Triangles.Length < 3) return 0;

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
        var old = TakeSnapshot(mesh, rig.Document);
        var places = new List<(int V, float Share)[]>();
        for (int divs = Math.Clamp(gridDivisions, 2, 12); divs <= 12 && places.Count == 0; divs++) // finer while nothing fits, as on thin art
        {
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
                    places.Add(Locate(old.RegionUVs, old.Triangles, u, v));
                }
            }
        }

        if (places.Count == 0) return 0;
        var grown = Append(rig, slot, old, places.ToArray());
        if (Arrange(grown, Enumerable.Range(0, grown.WorldVerticesLength / 2).ToList(), hullCount) is not { } filled) return 0;
        RestoreSnapshot(mesh, filled, atlas);
        return places.Count;
    }

    /// <summary>Twice the UV area of a triangle below which its corners count as one line (float rounding).</summary>
    private const double Flat = 1e-7;

    /// <summary>Twice the signed area of a triangle: positive when c is on the inner side of a to b.</summary>
    private static double Side(float[] points, int a, int b, int c) =>
        ((double)points[b * 2] - points[a * 2]) * ((double)points[c * 2 + 1] - points[a * 2 + 1]) -
        ((double)points[b * 2 + 1] - points[a * 2 + 1]) * ((double)points[c * 2] - points[a * 2]);

    /// <summary>
    /// Constrained Delaunay triangulation in UV space: cuts the outline into ears, splits them at the inner vertices, then flips edges
    /// until the triangles are as round as they get. It fills exactly the outline, also a concave one.
    /// Edges to <paramref name="keep"/> go in again where they fit, and only flip where <paramref name="mayFlip"/> allows it.
    /// </summary>
    private static ushort[] Triangulate(float[] uvs, int hull, List<(int A, int B)>? keep = null, Func<int, int, int, int, bool>? mayFlip = null)
    {
        // A triangle is three entries: each of its edges, in turning order, leads to the corner across from it.
        var corners = new Dictionary<(int A, int B), int>();
        void Add(int a, int b, int c) => (corners[(a, b)], corners[(b, c)], corners[(c, a)]) = (c, a, b);
        void Remove(int a, int b, int c) { corners.Remove((a, b)); corners.Remove((b, c)); corners.Remove((c, a)); }

        var ring = Enumerable.Range(0, hull).ToList();
        if (Enumerable.Range(1, hull - 2).Sum(i => Side(uvs, 0, i, i + 1)) < 0) ring.Reverse();
        while (ring.Count >= 3)
        {
            (int A, int B, int C) Ear(int i) => (ring[(i + ring.Count - 1) % ring.Count], ring[i], ring[(i + 1) % ring.Count]);
            bool IsOpen(int i)
            {
                var (a, b, c) = Ear(i);
                return Side(uvs, a, b, c) > Flat && !ring.Any(p => p != a && p != b && p != c &&
                    Side(uvs, a, b, p) >= -Flat && Side(uvs, b, c, p) >= -Flat && Side(uvs, c, a, p) >= -Flat);
            }
            var spots = Enumerable.Range(0, ring.Count);
            int ear = spots.Where(IsOpen).DefaultIfEmpty(-1).First();
            if (ear < 0) ear = spots.MaxBy(i => { var (a, b, c) = Ear(i); return Side(uvs, a, b, c); }); // a broken outline: fill what can be filled
            var (x, y, z) = Ear(ear);
            if (Side(uvs, x, y, z) <= 0) break;
            Add(x, y, z);
            ring.RemoveAt(ear);
        }

        for (int p = hull; p < uvs.Length / 2 && corners.Count > 0; p++)
        {
            double Inside((int A, int B) e) => Math.Min(Side(uvs, e.A, e.B, p), Math.Min(Side(uvs, e.B, corners[e], p), Side(uvs, corners[e], e.A, p)));
            var edge = corners.Keys.MaxBy(Inside);
            if (Inside(edge) < -Flat) continue; // outside the outline
            var (a, b, c) = (edge.A, edge.B, corners[edge]);
            Remove(a, b, c);
            Add(a, b, p); Add(b, c, p); Add(c, a, p);
        }

        (double, double) At(int i) => (uvs[i * 2], uvs[i * 2 + 1]);
        bool IsInner((int A, int B) e) => corners.ContainsKey(e) && corners.ContainsKey((e.B, e.A));
        // Turns the edge between two triangles into the other diagonal, when they form a shape that has one.
        bool Flip(int a, int b, Func<int, int, bool> wanted)
        {
            int p = corners[(a, b)], q = corners[(b, a)];
            if (Side(uvs, a, q, p) <= Flat || Side(uvs, q, b, p) <= Flat || !wanted(p, q)) return false;
            Remove(a, b, p); Remove(b, a, q);
            Add(a, q, p); Add(q, b, p);
            return true;
        }
        void MakeRound(Func<int, int, int, int, bool> allowed)
        {
            var suspects = new Stack<(int A, int B)>(corners.Keys);
            while (suspects.TryPop(out var edge))
            {
                if (!IsInner(edge)) continue; // on the outline, or already flipped
                var (a, b) = edge;
                int p = corners[(a, b)], q = corners[(b, a)];
                if (!Flip(a, b, (_, _) => (Side(uvs, a, b, p) <= Flat || Side(uvs, b, a, q) <= Flat || InCircumcircle(At(q), At(a), At(b), At(p))) && allowed(a, b, p, q))) continue;
                foreach (var next in new[] { (a, q), (q, b), (b, p), (p, a) }) suspects.Push(next);
            }
        }
        MakeRound((_, _, _, _) => true);
        if (keep != null)
        {
            var kept = new HashSet<(int, int)>();
            foreach (var (from, to) in keep)
            {
                // An edge with vertices on it goes in piece by piece.
                double dx = uvs[to * 2] - (double)uvs[from * 2], dy = uvs[to * 2 + 1] - (double)uvs[from * 2 + 1], length = dx * dx + dy * dy;
                double Along(int p) => ((uvs[p * 2] - (double)uvs[from * 2]) * dx + (uvs[p * 2 + 1] - (double)uvs[from * 2 + 1]) * dy) / length;
                var stops = Enumerable.Range(0, uvs.Length / 2).Where(p => p != from && p != to && Math.Pow(Side(uvs, from, to, p), 2) < 1e-10 * length && Along(p) is > 0 and < 1)
                    .OrderBy(Along).Prepend(from).Append(to).ToArray();
                for (int i = 1; i < stops.Length; i++)
                {
                    Insert(stops[i - 1], stops[i]);
                    kept.Add((stops[i - 1], stops[i])); kept.Add((stops[i], stops[i - 1]));
                }
            }
            MakeRound((a, b, _, _) => !kept.Contains((a, b)));
            MakeRound(mayFlip!);
        }

        // Flips whatever crosses a-b until it is an edge. Leaves it out when it would leave the outline.
        void Insert(int a, int b)
        {
            if (corners.ContainsKey((a, b)) || corners.ContainsKey((b, a))) return;
            bool Crosses(int c, int d) => Side(uvs, a, b, c) * Side(uvs, a, b, d) < 0 && Side(uvs, c, d, a) * Side(uvs, c, d, b) < 0;
            var crossing = new Queue<(int A, int B)>(corners.Keys.Where(e => (e.A < e.B || !IsInner(e)) && Crosses(e.A, e.B)));
            if (crossing.Any(e => !IsInner(e))) return;
            for (int left = crossing.Count * crossing.Count + 1; left > 0 && crossing.TryDequeue(out var e); left--)
            {
                var made = (0, 0);
                if (!Flip(e.A, e.B, (p, q) => { made = (p, q); return true; })) crossing.Enqueue(e);
                else if (Crosses(made.Item1, made.Item2)) crossing.Enqueue(made);
            }
        }
        return corners.Where(t => t.Key.A < t.Key.B && t.Key.A < t.Value)
            .SelectMany(t => new[] { (ushort)t.Key.A, (ushort)t.Key.B, (ushort)t.Value }).ToArray();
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
