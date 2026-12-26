using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

public enum WeightBrushMode
{
    Add,
    Remove,
    Smooth,
    /// <summary>No brush: click one vertex and type its weights.</summary>
    Direct
}

/// <summary>
/// Mesh vertex weight painting & skinning engine (docs/04 §3.3):
/// - Bind/Unbind bones (preserving exact world positions)
/// - Auto-Weight via capsule-distance falloff
/// - Smooth Weights across mesh edges
/// - Prune tiny weights & renormalize
/// - Update Bindings after moving bones in Rig Mode
/// - Radial viewport weight brush (Add / Remove / Smooth)
/// </summary>
public static class WeightEditor
{
    /// <summary>Returns distinct sorted bone indices currently bound to the mesh.</summary>
    public static List<int> GetBoundBoneIndices(MeshAttachment mesh)
    {
        var set = new SortedSet<int>();
        var bones = mesh.VertexData.Bones;
        if (bones == null) return new List<int>();
        int idx = 0;
        int vCount = mesh.VertexData.WorldVerticesLength / 2;
        for (int v = 0; v < vCount && idx < bones.Length; v++)
        {
            int c = bones[idx++];
            for (int k = 0; k < c && idx < bones.Length; k++)
                set.Add(bones[idx++]);
        }
        return set.ToList();
    }

    /// <summary>Extracts per-vertex (BoneIndex -> Weight) dictionary array for easy manipulation.</summary>
    public static Dictionary<int, float>[] ExtractWeightTable(MeshAttachment mesh, int fallbackSlotBoneIndex)
    {
        int vCount = mesh.VertexData.WorldVerticesLength / 2;
        var table = new Dictionary<int, float>[vCount];
        var vd = mesh.VertexData;

        if (!vd.IsWeighted)
        {
            for (int v = 0; v < vCount; v++)
                table[v] = new Dictionary<int, float> { [fallbackSlotBoneIndex] = 1f };
            return table;
        }

        var bones = vd.Bones!;
        var verts = vd.Vertices;
        int bi = 0, vi = 0;
        for (int v = 0; v < vCount; v++)
        {
            var dict = new Dictionary<int, float>();
            int c = bones[bi++];
            for (int k = 0; k < c; k++)
            {
                int boneIdx = bones[bi++];
                float w = verts[vi + 2];
                vi += 3;
                if (dict.TryGetValue(boneIdx, out float prev)) dict[boneIdx] = prev + w;
                else dict[boneIdx] = w;
            }
            table[v] = dict;
        }
        return table;
    }

    /// <summary>
    /// Rebuilds MeshAttachment.VertexData (Bones[] + Vertices[]) from the normalized weight table,
    /// guaranteeing zero mesh displacement in bind pose! Deform keys are carried over.
    /// </summary>
    public static void RebuildWeightedVertexData(RigState rig, SlotState slot, MeshAttachment mesh, Dictionary<int, float>[] weightTable)
    {
        var (rest, restSlot) = AtRest(rig, slot);
        var worldCoords = MeshEditor.ComputeWorldVertices(rest, restSlot, mesh);
        int vCount = worldCoords.Length / 2;
        var boneList = new List<int>(vCount * 4);
        var vertList = new List<float>(vCount * 9);

        for (int v = 0; v < vCount; v++)
        {
            var map = weightTable[v];
            NormalizeWeightMap(map);

            float wx = worldCoords[v * 2];
            float wy = worldCoords[v * 2 + 1];

            boneList.Add(map.Count);
            foreach (var kv in map.OrderBy(k => k.Key))
            {
                int bIdx = Math.Clamp(kv.Key, 0, rest.Bones.Length - 1);
                var bone = rest.Bones[bIdx];
                bone.WorldToLocal(wx, wy, out float lx, out float ly);
                boneList.Add(bIdx);
                vertList.Add(lx);
                vertList.Add(ly);
                vertList.Add(kv.Value);
            }
        }

        ReplacePairs(rig, slot, mesh.VertexData, boneList.ToArray(), vertList.ToArray());
    }

    /// <summary>
    /// Swaps in new vertex-bone pairs. Deform keys store one offset per pair, so every key of this mesh (and the pose on screen) is rewritten to match.
    /// </summary>
    private static void ReplacePairs(RigState rig, SlotState slot, VertexData vd, int[]? bones, float[] vertices)
    {
        var old = new VertexData { WorldVerticesLength = vd.WorldVerticesLength, Bones = vd.Bones, Vertices = vd.Vertices };
        var now = new VertexData { WorldVerticesLength = vd.WorldVerticesLength, Bones = bones, Vertices = vertices };
        var deform = slot.Deform;
        int deformLength = slot.DeformLength;
        if (old.Bones == null || bones == null || !old.Bones.AsSpan().SequenceEqual(bones))
        {
            var (rest, _) = AtRest(rig, slot);
            if (deformLength == old.DeformFloatCount)
            {
                deform = CarryDeform(rest, rig, slot.Bone, old, now, deform);
                deformLength = deform.Length;
            }
            foreach (var anim in rig.Document.Animations)
                foreach (var track in anim.Timelines.OfType<DeformTimeline>())
                {
                    if (track.Attachment?.VertexData != vd || track.FrameVertices.Any(f => f.Length != old.DeformFloatCount)) continue;
                    track.FrameVertices = track.FrameVertices.Select((frame, i) =>
                    {
                        var (pose, _) = AtRest(rig, slot);
                        RigEvaluator.ApplyAnimation(pose, anim, track.Times[i], loop: false);
                        pose.UpdateWorldTransform();
                        return CarryDeform(rest, pose, pose.Slots[track.SlotIndex].Bone, old, now, frame);
                    }).ToArray();
                }
        }
        // Swapped together, last: the viewport draws from these on another thread.
        (vd.Bones, vd.Vertices, slot.Deform, slot.DeformLength) = (bones, vertices, deform, deformLength);
    }

    /// <summary>Rewrites one deform frame: a pair that stays keeps its offset, a new pair gets the offset its vertex has in this pose.</summary>
    private static float[] CarryDeform(RigState rest, RigState pose, BoneState slotBone, VertexData old, VertexData now, float[] frame)
    {
        var result = new float[now.DeformFloatCount];
        int ob = 0, op = 0, nb = 0, np = 0;
        for (int v = 0; v < now.WorldVerticesLength / 2; v++)
        {
            // An unweighted mesh is one full-weight pair per vertex on the layer's bone, and its frames hold whole positions, not offsets.
            int oldCount = old.Bones?[ob++] ?? 1, newCount = now.Bones?[nb++] ?? 1;
            var kept = new Dictionary<int, (float X, float Y)>(oldCount);
            float worldX = 0f, worldY = 0f;
            for (int k = 0; k < oldCount; k++, op++)
            {
                var bone = old.Bones != null ? pose.Bones[old.Bones[ob++]] : slotBone;
                float weight = old.Bones != null ? old.Vertices[op * 3 + 2] : 1f;
                float x = frame[op * 2] - (old.Bones != null ? 0f : old.Vertices[op * 2]);
                float y = frame[op * 2 + 1] - (old.Bones != null ? 0f : old.Vertices[op * 2 + 1]);
                kept[bone.Data.Index] = (x, y);
                worldX += (x * bone.A + y * bone.B) * weight;
                worldY += (x * bone.C + y * bone.D) * weight;
            }
            for (int k = 0; k < newCount; k++, np++)
            {
                var bone = now.Bones != null ? pose.Bones[now.Bones[nb++]] : slotBone;
                int index = bone.Data.Index;
                if (!kept.TryGetValue(index, out var offset))
                {
                    // A bone shrunk below a tenth of its size would need a huge offset, which would jump out as the bone grows back.
                    if (Area(bone) < 0.01f * Area(rest.Bones[index])) bone = rest.Bones[index];
                    bone.WorldToLocal(bone.WorldX + worldX, bone.WorldY + worldY, out offset.X, out offset.Y);
                }
                result[np * 2] = offset.X + (now.Bones != null ? 0f : now.Vertices[np * 2]);
                result[np * 2 + 1] = offset.Y + (now.Bones != null ? 0f : now.Vertices[np * 2 + 1]);
            }
        }
        return result;

        static float Area(BoneState b) => MathF.Abs(b.A * b.D - b.B * b.C);
    }

    /// <summary>The same rig and layer at rest. Weights are always bound here: binding on an animated frame would bake that frame into the mesh.</summary>
    internal static (RigState Rig, SlotState Slot) AtRest(RigState rig, SlotState slot)
    {
        var rest = new RigState(rig.Document);
        if (rig.ActiveSkin != rest.ActiveSkin) rest.SetSkin(rig.ActiveSkin);
        return (rest, rest.Slots[slot.Data.Index]);
    }

    private static void NormalizeWeightMap(Dictionary<int, float> map)
    {
        float sum = 0f;
        foreach (var v in map.Values) sum += MathF.Max(0f, v);
        if (sum <= 1e-6f)
        {
            if (map.Count == 0) return;
            float eq = 1f / map.Count;
            foreach (var k in map.Keys.ToList()) map[k] = eq;
            return;
        }
        foreach (var k in map.Keys.ToList())
            map[k] = MathF.Max(0f, map[k]) / sum;
    }

    /// <summary>
    /// Binds a bone to the mesh (promoting unweighted -> weighted if needed) and optionally auto-weights.
    /// </summary>
    public static void BindBone(RigState rig, SlotState slot, MeshAttachment mesh, int boneIndex, bool autoWeight = true)
    {
        if (boneIndex < 0 || boneIndex >= rig.Bones.Length) return;
        var bound = GetBoundBoneIndices(mesh);
        if (!mesh.VertexData.IsWeighted && !bound.Contains(slot.Bone.Data.Index))
            bound.Add(slot.Bone.Data.Index);
        if (!bound.Contains(boneIndex))
            bound.Add(boneIndex);

        if (autoWeight)
        {
            AutoWeightForBones(rig, slot, mesh, bound);
        }
        else
        {
            var table = ExtractWeightTable(mesh, slot.Bone.Data.Index);
            foreach (var m in table)
                if (!m.ContainsKey(boneIndex)) m[boneIndex] = 0.001f;
            RebuildWeightedVertexData(rig, slot, mesh, table);
        }
    }

    /// <summary>Removes a bone from a weighted mesh and renormalizes remaining influences.</summary>
    public static bool RemoveBone(RigState rig, SlotState slot, MeshAttachment mesh, int boneIndex)
    {
        if (!mesh.VertexData.IsWeighted) return false;
        var bound = GetBoundBoneIndices(mesh);
        if (!bound.Contains(boneIndex)) return false;

        if (bound.Count <= 1)
        {
            // Convert back to unweighted on slot.Bone
            var (rest, restSlot) = AtRest(rig, slot);
            var world = MeshEditor.ComputeWorldVertices(rest, restSlot, mesh);
            var localVerts = new float[world.Length];
            for (int i = 0; i < world.Length; i += 2)
            {
                restSlot.Bone.WorldToLocal(world[i], world[i + 1], out float lx, out float ly);
                localVerts[i] = lx;
                localVerts[i + 1] = ly;
            }
            ReplacePairs(rig, slot, mesh.VertexData, null, localVerts);
            return true;
        }

        int fallback = bound.First(b => b != boneIndex);
        var table = ExtractWeightTable(mesh, fallback);
        foreach (var m in table)
        {
            m.Remove(boneIndex);
            if (m.Count == 0) m[fallback] = 1f;
        }
        RebuildWeightedVertexData(rig, slot, mesh, table);
        return true;
    }

    /// <summary>Computes smooth capsule-distance weights across all currently bound bones.</summary>
    public static void AutoWeight(RigState rig, SlotState slot, MeshAttachment mesh)
    {
        var bound = GetBoundBoneIndices(mesh);
        if (bound.Count == 0) bound.Add(slot.Bone.Data.Index);
        AutoWeightForBones(rig, slot, mesh, bound);
    }

    private static void AutoWeightForBones(RigState rig, SlotState slot, MeshAttachment mesh, List<int> boneIndices)
    {
        var (rest, restSlot) = AtRest(rig, slot);
        var world = MeshEditor.ComputeWorldVertices(rest, restSlot, mesh);
        int vCount = world.Length / 2;
        var table = new Dictionary<int, float>[vCount];

        // Precompute world segment endpoints for each bound bone
        var segs = new (int Idx, float X0, float Y0, float X1, float Y1)[boneIndices.Count];
        for (int i = 0; i < boneIndices.Count; i++)
        {
            var b = rest.Bones[boneIndices[i]];
            b.LocalToWorld(MathF.Max(1f, b.Data.Length), 0f, out float tx, out float ty);
            segs[i] = (boneIndices[i], b.WorldX, b.WorldY, tx, ty);
        }

        for (int v = 0; v < vCount; v++)
        {
            float vx = world[v * 2], vy = world[v * 2 + 1];
            var map = new Dictionary<int, float>(boneIndices.Count);
            foreach (var s in segs)
            {
                float d = DistPointToSeg(vx, vy, s.X0, s.Y0, s.X1, s.Y1);
                float inv = 1f / (d * d + 25f);
                map[s.Idx] = inv;
            }
            NormalizeWeightMap(map);
            table[v] = map;
        }

        RebuildWeightedVertexData(rig, slot, mesh, table);
    }

    /// <summary>Laplacian weight smoothing across mesh triangle edges.</summary>
    public static void SmoothWeights(RigState rig, SlotState slot, MeshAttachment mesh, int iterations = 2, float factor = 0.5f)
    {
        if (!mesh.VertexData.IsWeighted) return;
        int vCount = mesh.VertexData.WorldVerticesLength / 2;
        var table = ExtractWeightTable(mesh, slot.Bone.Data.Index);

        var adj = new HashSet<int>[vCount];
        for (int i = 0; i < vCount; i++) adj[i] = new HashSet<int>();
        var tris = mesh.Triangles;
        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            if (a < vCount && b < vCount && c < vCount)
            {
                adj[a].Add(b); adj[a].Add(c);
                adj[b].Add(a); adj[b].Add(c);
                adj[c].Add(a); adj[c].Add(b);
            }
        }

        for (int it = 0; it < iterations; it++)
        {
            var next = new Dictionary<int, float>[vCount];
            for (int v = 0; v < vCount; v++)
            {
                if (adj[v].Count == 0)
                {
                    next[v] = new Dictionary<int, float>(table[v]);
                    continue;
                }

                var avg = new Dictionary<int, float>();
                foreach (int nb in adj[v])
                {
                    foreach (var kv in table[nb])
                        avg[kv.Key] = avg.TryGetValue(kv.Key, out float prev) ? prev + kv.Value : kv.Value;
                }
                float invDeg = 1f / adj[v].Count;
                foreach (var k in avg.Keys.ToList()) avg[k] *= invDeg;

                var blended = new Dictionary<int, float>();
                var allKeys = new HashSet<int>(table[v].Keys);
                allKeys.UnionWith(avg.Keys);
                foreach (int k in allKeys)
                {
                    float cur = table[v].TryGetValue(k, out float cv) ? cv : 0f;
                    float av = avg.TryGetValue(k, out float avv) ? avv : 0f;
                    float val = cur * (1f - factor) + av * factor;
                    if (val > 0.0005f) blended[k] = val;
                }
                NormalizeWeightMap(blended);
                next[v] = blended;
            }
            table = next;
        }

        RebuildWeightedVertexData(rig, slot, mesh, table);
    }

    /// <summary>Strips tiny weights below threshold and renormalizes.</summary>
    public static int PruneWeights(RigState rig, SlotState slot, MeshAttachment mesh, float threshold = 0.01f)
    {
        if (!mesh.VertexData.IsWeighted) return 0;
        var table = ExtractWeightTable(mesh, slot.Bone.Data.Index);
        int pruned = 0;

        foreach (var m in table)
        {
            if (m.Count <= 1) continue;
            var toRemove = m.Where(kv => kv.Value < threshold).Select(kv => kv.Key).ToList();
            if (toRemove.Count >= m.Count)
            {
                int keep = m.OrderByDescending(kv => kv.Value).First().Key;
                toRemove.Remove(keep);
            }
            foreach (int k in toRemove) { m.Remove(k); pruned++; }
            NormalizeWeightMap(m);
        }

        if (pruned > 0)
            RebuildWeightedVertexData(rig, slot, mesh, table);
        return pruned;
    }

    /// <summary>Paints bone weights with a soft radial brush in world space while locking bind-pose geometry.</summary>
    public static bool PaintBrush(
        RigState rig,
        SlotState slot,
        MeshAttachment mesh,
        int targetBoneIndex,
        float brushWorldX,
        float brushWorldY,
        float brushRadiusWorld,
        float strength,
        WeightBrushMode mode)
    {
        if (targetBoneIndex < 0 || targetBoneIndex >= rig.Bones.Length || brushRadiusWorld <= 1e-3f) return false;
        var world = MeshEditor.ComputeWorldVertices(rig, slot, mesh);
        var table = ExtractWeightTable(mesh, slot.Bone.Data.Index);
        int vCount = world.Length / 2;
        bool modified = false;

        for (int v = 0; v < vCount; v++)
        {
            float dx = world[v * 2] - brushWorldX;
            float dy = world[v * 2 + 1] - brushWorldY;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist > brushRadiusWorld) continue;

            float falloff = 1f - (dist / brushRadiusWorld);
            float delta = Math.Clamp(strength * falloff * falloff, 0.01f, 1f);
            var map = table[v];

            if (mode == WeightBrushMode.Add)
            {
                float cur = map.TryGetValue(targetBoneIndex, out float cv) ? cv : 0f;
                float next = Math.Clamp(cur + delta, 0f, 1f);
                float remain = 1f - next;
                float otherSum = map.Where(kv => kv.Key != targetBoneIndex).Sum(kv => kv.Value);
                if (otherSum > 1e-5f)
                {
                    foreach (var k in map.Keys.Where(k => k != targetBoneIndex).ToList())
                        map[k] = map[k] / otherSum * remain;
                }
                map[targetBoneIndex] = next;
                NormalizeWeightMap(map);
                modified = true;
            }
            else if (mode == WeightBrushMode.Remove && map.ContainsKey(targetBoneIndex) && map.Count > 1)
            {
                float cur = map[targetBoneIndex];
                float next = MathF.Max(0f, cur - delta);
                if (next <= 0.001f) map.Remove(targetBoneIndex);
                else map[targetBoneIndex] = next;
                NormalizeWeightMap(map);
                modified = true;
            }
        }

        if (modified)
            RebuildWeightedVertexData(rig, slot, mesh, table);
        return modified;
    }

    /// <summary>
    /// Sets one bone's share of one vertex; the vertex's other bones split the rest in their old proportions.
    /// Bind positions stay as they are, so this works in any pose. Returns false when the weight cannot change.
    /// </summary>
    public static bool SetVertexWeight(RigState rig, SlotState slot, MeshAttachment mesh, int vertex, int boneIndex, float weight)
    {
        var vd = mesh.VertexData;
        if (vd.Bones == null || vertex < 0 || vertex >= vd.WorldVerticesLength / 2) return false;
        int bi = 0, vi = 0;
        for (int v = 0; v < vertex; v++)
        {
            vi += vd.Bones[bi] * 3;
            bi += vd.Bones[bi] + 1;
        }

        int count = vd.Bones[bi];
        int entry = Array.IndexOf(vd.Bones, boneIndex, bi + 1, count) - bi - 1;
        if (entry < 0)
        {
            var (rest, restSlot) = AtRest(rig, slot);
            var world = MeshEditor.ComputeWorldVertices(rest, restSlot, mesh);
            rest.Bones[boneIndex].WorldToLocal(world[vertex * 2], world[vertex * 2 + 1], out float lx, out float ly);

            entry = count++;
            var bones = vd.Bones.ToList();
            bones[bi] = count;
            bones.Insert(bi + count, boneIndex);
            var verts = vd.Vertices.ToList();
            verts.InsertRange(vi + entry * 3, new[] { lx, ly, 0f });
            ReplacePairs(rig, slot, vd, bones.ToArray(), verts.ToArray());
        }
        if (count == 1) return false; // the only bone always has 100%

        weight = Math.Clamp(weight, 0f, 1f);
        float others = -vd.Vertices[vi + entry * 3 + 2];
        for (int k = 0; k < count; k++) others += vd.Vertices[vi + k * 3 + 2];
        for (int k = 0; k < count; k++)
        {
            ref float w = ref vd.Vertices[vi + k * 3 + 2];
            w = k == entry ? weight
                : others > 1e-5f ? w / others * (1f - weight)
                : (1f - weight) / (count - 1);
        }
        return true;
    }

    private static float DistPointToSeg(float px, float py, float x0, float y0, float x1, float y1)
    {
        float dx = x1 - x0, dy = y1 - y0;
        float lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-5f) return MathF.Sqrt((px - x0) * (px - x0) + (py - y0) * (py - y0));
        float t = Math.Clamp(((px - x0) * dx + (py - y0) * dy) / lenSq, 0f, 1f);
        float rx = px - (x0 + t * dx), ry = py - (y0 + t * dy);
        return MathF.Sqrt(rx * rx + ry * ry);
    }
}
