using System;
using System.Collections.Generic;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

public sealed record MultiBoneDragTarget(
    int BoneIndex,
    BonePose StartPose,
    float StartWorldX,
    float StartWorldY,
    float ParentA,
    float ParentB,
    float ParentC,
    float ParentD,
    TransformMode Mode)
{
    public float ParentDet => ParentA * ParentD - ParentB * ParentC;
}

/// <summary>
/// Computes the median point anchor and exact multi-bone world-space transforms
/// (Translate, Rotate, Scale, Shear) for multi-selected layers in the Spine viewport.
/// </summary>
public static class MultiLayerTransformHelper
{
    /// <summary>
    /// Collects the deduplicated, ancestor-pruned driving bone indices for the selected slots.
    /// If a bone's ancestor is also selected, the descendant is omitted so it moves rigidly
    /// with its ancestor instead of being double-transformed.
    /// </summary>
    public static List<int> CollectTargetBoneIndices(RigState rig, IReadOnlyList<int> selectedSlotIndices)
    {
        var rawBones = new HashSet<int>();
        if (rig == null || selectedSlotIndices == null || selectedSlotIndices.Count == 0)
            return new List<int>();

        for (int i = 0; i < selectedSlotIndices.Count; i++)
        {
            int sIdx = selectedSlotIndices[i];
            if (sIdx < 0 || sIdx >= rig.Slots.Length) continue;
            var slot = rig.Slots[sIdx];
            int directBone = slot.Bone.Data.Index;

            if (slot.Attachment is MeshAttachment mesh && mesh.VertexData.IsWeighted)
            {
                var table = WeightEditor.ExtractWeightTable(mesh, directBone);
                var meshBones = new HashSet<int>();
                for (int v = 0; v < table.Length; v++)
                {
                    foreach (var kv in table[v])
                    {
                        if (kv.Value > 1e-4f && kv.Key >= 0 && kv.Key < rig.Bones.Length)
                            meshBones.Add(kv.Key);
                    }
                }

                bool hasNonRoot = false;
                foreach (int b in meshBones)
                {
                    if (b > 0) { hasNonRoot = true; break; }
                }

                if (meshBones.Count > 0)
                {
                    foreach (int b in meshBones)
                    {
                        if (!hasNonRoot || b > 0)
                            rawBones.Add(b);
                    }
                }
                else if (directBone >= 0 && directBone < rig.Bones.Length)
                {
                    rawBones.Add(directBone);
                }
            }
            else if (directBone >= 0 && directBone < rig.Bones.Length)
            {
                rawBones.Add(directBone);
            }
        }

        // Prune any bone whose ancestor is already in rawBones
        var result = new List<int>(rawBones.Count);
        foreach (int bIdx in rawBones)
        {
            bool hasSelectedAncestor = false;
            int cur = rig.Bones[bIdx].Data.ParentIndex;
            int guard = 0;
            while (cur >= 0 && cur < rig.Bones.Length && guard++ < rig.Bones.Length)
            {
                if (rawBones.Contains(cur))
                {
                    hasSelectedAncestor = true;
                    break;
                }
                cur = rig.Bones[cur].Data.ParentIndex;
            }
            if (!hasSelectedAncestor)
                result.Add(bIdx);
        }

        result.Sort();
        return result;
    }

    /// <summary>
    /// Computes the world-space median point anchor (centroid) of the selected layers.
    /// Uses each selected layer's visual attachment bounding-box center when available,
    /// falling back to its driving bone's world origin.
    /// </summary>
    public static bool TryComputeMedianAnchorWorld(
        RigState rig,
        IReadOnlyList<int> selectedSlotIndices,
        out float medianWorldX,
        out float medianWorldY)
    {
        medianWorldX = 0f;
        medianWorldY = 0f;
        if (rig == null || selectedSlotIndices == null || selectedSlotIndices.Count == 0)
            return false;

        double sumX = 0, sumY = 0;
        int count = 0;
        Span<float> quadWorld = stackalloc float[8];

        for (int i = 0; i < selectedSlotIndices.Count; i++)
        {
            int sIdx = selectedSlotIndices[i];
            if (sIdx < 0 || sIdx >= rig.Slots.Length) continue;
            var slot = rig.Slots[sIdx];

            if (TryGetSlotVisualCenterWorld(rig, slot, quadWorld, out float cx, out float cy))
            {
                sumX += cx;
                sumY += cy;
                count++;
            }
            else
            {
                sumX += slot.Bone.WorldX;
                sumY += slot.Bone.WorldY;
                count++;
            }
        }

        if (count == 0) return false;
        medianWorldX = (float)(sumX / count);
        medianWorldY = (float)(sumY / count);
        return true;
    }

    private static bool TryGetSlotVisualCenterWorld(
        RigState rig,
        SlotState slot,
        Span<float> quadWorld,
        out float cx,
        out float cy)
    {
        cx = 0f;
        cy = 0f;
        if (slot.Attachment is RegionAttachment reg)
        {
            RigEvaluator.ComputeRegionWorldVertices(reg, slot.Bone, quadWorld);
            float minX = quadWorld[0], maxX = quadWorld[0];
            float minY = quadWorld[1], maxY = quadWorld[1];
            for (int k = 1; k < 4; k++)
            {
                float x = quadWorld[k * 2];
                float y = quadWorld[k * 2 + 1];
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
            cx = (minX + maxX) * 0.5f;
            cy = (minY + maxY) * 0.5f;
            return true;
        }
        if (slot.Attachment is MeshAttachment mesh)
        {
            var world = MeshEditor.ComputeWorldVertices(rig, slot, mesh);
            if (world.Length < 2) return false;
            float minX = world[0], maxX = world[0];
            float minY = world[1], maxY = world[1];
            for (int k = 2; k + 1 < world.Length; k += 2)
            {
                float x = world[k];
                float y = world[k + 1];
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
            cx = (minX + maxX) * 0.5f;
            cy = (minY + maxY) * 0.5f;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Captures starting poses and parent world matrices for each target bone at drag start.
    /// </summary>
    public static List<MultiBoneDragTarget> SnapshotTargets(
        RigState rig,
        IReadOnlyList<int> targetBoneIndices,
        bool isRigMode)
    {
        var list = new List<MultiBoneDragTarget>(targetBoneIndices.Count);
        for (int i = 0; i < targetBoneIndices.Count; i++)
        {
            int bIdx = targetBoneIndices[i];
            if (bIdx < 0 || bIdx >= rig.Bones.Length) continue;
            var bone = rig.Bones[bIdx];
            var pose = isRigMode ? BonePose.FromData(bone.Data) : BonePose.FromState(bone);

            float pa, pb, pc, pd;
            if (bone.Parent != null)
            {
                pa = bone.Parent.A;
                pb = bone.Parent.B;
                pc = bone.Parent.C;
                pd = bone.Parent.D;
            }
            else
            {
                pa = rig.ScaleX;
                pb = 0f;
                pc = 0f;
                pd = rig.ScaleY;
            }

            list.Add(new MultiBoneDragTarget(bIdx, pose, bone.WorldX, bone.WorldY, pa, pb, pc, pd, bone.Data.TransformMode));
        }
        return list;
    }

    /// <summary>
    /// Translates all target bones by the exact same world-space delta (dwx, dwy).
    /// </summary>
    public static Dictionary<int, BonePose> ComputeTranslatedPoses(
        IReadOnlyList<MultiBoneDragTarget> targets,
        float dwx,
        float dwy)
    {
        var result = new Dictionary<int, BonePose>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            WorldDeltaToParentLocal(t, dwx, dwy, out float dlx, out float dly);
            result[t.BoneIndex] = t.StartPose with
            {
                X = t.StartPose.X + dlx,
                Y = t.StartPose.Y + dly
            };
        }
        return result;
    }

    /// <summary>
    /// Rotates all target bones rigidly around the world-space median anchor (pivotX, pivotY).
    /// </summary>
    public static Dictionary<int, BonePose> ComputeRotatedPoses(
        IReadOnlyList<MultiBoneDragTarget> targets,
        float pivotX,
        float pivotY,
        float deltaDeg)
    {
        float rad = deltaDeg * (MathF.PI / 180f);
        float cos = MathF.Cos(rad);
        float sin = MathF.Sin(rad);

        var result = new Dictionary<int, BonePose>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            float rx = t.StartWorldX - pivotX;
            float ry = t.StartWorldY - pivotY;
            float newWx = pivotX + rx * cos - ry * sin;
            float newWy = pivotY + rx * sin + ry * cos;
            float dwx = newWx - t.StartWorldX;
            float dwy = newWy - t.StartWorldY;

            WorldDeltaToParentLocal(t, dwx, dwy, out float dlx, out float dly);

            result[t.BoneIndex] = t.StartPose with
            {
                X = t.StartPose.X + dlx,
                Y = t.StartPose.Y + dly,
                Rotation = t.StartPose.Rotation + BoneCompensationHelper.LocalTurn(t.StartPose, t.Mode, t.ParentA, t.ParentB, t.ParentC, t.ParentD, deltaDeg)
            };
        }
        return result;
    }

    /// <summary>
    /// Scales all target bones around the world-space median anchor (pivotX, pivotY).
    /// </summary>
    public static Dictionary<int, BonePose> ComputeScaledPoses(
        IReadOnlyList<MultiBoneDragTarget> targets,
        float pivotX,
        float pivotY,
        float mulX,
        float mulY)
    {
        var result = new Dictionary<int, BonePose>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            float newWx = pivotX + (t.StartWorldX - pivotX) * mulX;
            float newWy = pivotY + (t.StartWorldY - pivotY) * mulY;
            float dwx = newWx - t.StartWorldX;
            float dwy = newWy - t.StartWorldY;

            WorldDeltaToParentLocal(t, dwx, dwy, out float dlx, out float dly);
            result[t.BoneIndex] = t.StartPose with
            {
                X = t.StartPose.X + dlx,
                Y = t.StartPose.Y + dly,
                ScaleX = t.StartPose.ScaleX * mulX,
                ScaleY = t.StartPose.ScaleY * mulY
            };
        }
        return result;
    }

    /// <summary>
    /// Applies a shared shear delta to all target bones.
    /// </summary>
    public static Dictionary<int, BonePose> ComputeShearedPoses(
        IReadOnlyList<MultiBoneDragTarget> targets,
        float dShearX,
        float dShearY)
    {
        var result = new Dictionary<int, BonePose>(targets.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            var t = targets[i];
            result[t.BoneIndex] = t.StartPose with
            {
                ShearX = t.StartPose.ShearX + dShearX,
                ShearY = t.StartPose.ShearY + dShearY
            };
        }
        return result;
    }

    private static void WorldDeltaToParentLocal(MultiBoneDragTarget t, float dwx, float dwy, out float dlx, out float dly)
    {
        float det = t.ParentDet;
        if (MathF.Abs(det) > 1e-8f)
        {
            dlx = (dwx * t.ParentD - dwy * t.ParentB) / det;
            dly = (dwy * t.ParentA - dwx * t.ParentC) / det;
        }
        else
        {
            dlx = 0f;
            dly = 0f;
        }
    }
}
