using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Export;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

public enum RigConstraintKind
{
    Ik,
    Transform,
    Path
}

/// <summary>
/// Safe, lossless, Undo/Redo-backed structural deletion for Spine v4.0.45 rigs:
/// - Delete Slot / Layer (remapping skins, timelines, draw-order, clipping masks, path constraints, and GIF clips)
/// - Delete Bone &amp; Descendants (cascading to attached slots/media and remapping all weighted meshes &amp; constraints)
/// - Delete Constraint (IK / Transform / Path)
/// - Delete GIF Media Clip (automatically cleaning up its dedicated gif_* slot &amp; bone when no split siblings remain)
/// </summary>
public static class RigDeletionManager
{
    /// <summary>
    /// Builds an undoable command to delete a single Slot (layer) and remap all rig references cleanly.
    /// </summary>
    public static IEditorCommand? BuildDeleteSlotCommand(RigDocument doc, int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= doc.Slots.Count) return null;
        string slotName = doc.Slots[slotIndex].Name;
        var slotsToDelete = new HashSet<int> { slotIndex };
        var bonesToDelete = new HashSet<int>();
        return BuildStructuralCommand(
            doc,
            $"Delete Layer '{slotName}'",
            d => ApplyStructuralDelete(d, bonesToDelete, slotsToDelete, null, null, null));
    }

    /// <summary>
    /// Builds an undoable command to delete a Bone, all of its descendant bones, all slots bound to them,
    /// and any associated GIF media clips / timelines / constraints. Root bone (index 0) cannot be deleted.
    /// </summary>
    public static IEditorCommand? BuildDeleteBoneCommand(RigDocument doc, int boneIndex)
    {
        if (boneIndex <= 0 || boneIndex >= doc.Bones.Count) return null;
        string boneName = doc.Bones[boneIndex].Name;

        // Collect bone + all descendants
        var bonesToDelete = new HashSet<int> { boneIndex };
        bool added = true;
        while (added)
        {
            added = false;
            for (int i = 1; i < doc.Bones.Count; i++)
            {
                if (!bonesToDelete.Contains(i) && bonesToDelete.Contains(doc.Bones[i].ParentIndex))
                {
                    bonesToDelete.Add(i);
                    added = true;
                }
            }
        }

        // Collect every slot hosted on any deleted bone
        var slotsToDelete = new HashSet<int>();
        for (int s = 0; s < doc.Slots.Count; s++)
        {
            if (bonesToDelete.Contains(doc.Slots[s].BoneIndex))
                slotsToDelete.Add(s);
        }

        string desc = bonesToDelete.Count > 1
            ? $"Delete Bone '{boneName}' (+{bonesToDelete.Count - 1} child)"
            : $"Delete Bone '{boneName}'";

        return BuildStructuralCommand(
            doc,
            desc,
            d => ApplyStructuralDelete(d, bonesToDelete, slotsToDelete, null, null, null));
    }

    /// <summary>
    /// Returns true if <paramref name="candidateIndex"/> is <paramref name="ancestorIndex"/> or one of its descendants.
    /// </summary>
    public static bool IsBoneSelfOrDescendant(RigDocument doc, int candidateIndex, int ancestorIndex)
    {
        if (candidateIndex == ancestorIndex) return true;
        int cur = candidateIndex;
        int guard = 0;
        while (cur >= 0 && cur < doc.Bones.Count && guard++ < doc.Bones.Count)
        {
            if (cur == ancestorIndex) return true;
            cur = doc.Bones[cur].ParentIndex;
        }
        return false;
    }

    /// <summary>
    /// Builds an undoable structural command that reparents <paramref name="boneIndex"/> under
    /// <paramref name="newParentIndex"/> while preserving its world transform (position, rotation, scale)
    /// and automatically topologically sorting <c>doc.Bones</c> (DFS pre-order) + remapping all bone references
    /// across slots, weighted meshes, constraints, timelines, and media clips so Spine v4.0's
    /// <c>parentIndex &lt; boneIndex</c> invariant always holds even when reparenting under a higher-indexed bone.
    /// </summary>
    public static IEditorCommand? BuildReparentBoneCommand(
        RigDocument doc,
        int boneIndex,
        int newParentIndex,
        out int newBoneIndexAfterReorder)
    {
        newBoneIndexAfterReorder = boneIndex;
        if (boneIndex <= 0 || boneIndex >= doc.Bones.Count) return null;
        if (newParentIndex < 0 || newParentIndex >= doc.Bones.Count) return null;
        if (IsBoneSelfOrDescendant(doc, newParentIndex, boneIndex)) return null;
        if (doc.Bones[boneIndex].ParentIndex == newParentIndex) return null;

        string boneName = doc.Bones[boneIndex].Name;
        string parentName = doc.Bones[newParentIndex].Name;

        // Pre-compute the remapped bone index after DFS topological sort
        int resolvedIdx = boneIndex;
        var cmd = BuildStructuralCommand(
            doc,
            $"Reparent Bone '{boneName}' -> '{parentName}'",
            d => resolvedIdx = ApplyReparentAndTopologicalSort(d, boneIndex, newParentIndex));

        newBoneIndexAfterReorder = resolvedIdx;
        return cmd;
    }

    private static int ApplyReparentAndTopologicalSort(RigDocument doc, int boneIndex, int newParentIndex)
    {
        // 1. Preserve the moved bone's setup-pose world transform in the new parent's local coordinate frame
        var rig = new RigState(doc);
        rig.SetToSetupPose();
        rig.UpdateWorldTransform(disableConstraints: true);

        var bd = doc.Bones[boneIndex];
        var bState = rig.Bones[boneIndex];
        var pState = rig.Bones[newParentIndex];

        pState.WorldToLocal(bState.WorldX, bState.WorldY, out float lx, out float ly);
        float pDet = pState.A * pState.D - pState.B * pState.C;
        float lRot = pState.WorldToLocalRotation(bState.WorldRotationX);
        if (pDet < 0f) lRot = -lRot;
        float pSx = MathF.Max(1e-4f, pState.WorldScaleX);
        float pSy = MathF.Max(1e-4f, pState.WorldScaleY);
        float lSx = bd.ScaleX < 0 ? -(bState.WorldScaleX / pSx) : (bState.WorldScaleX / pSx);
        float lSy = bd.ScaleY < 0 ? -(bState.WorldScaleY / pSy) : (bState.WorldScaleY / pSy);

        bd.ParentIndex = newParentIndex;
        bd.X = lx;
        bd.Y = ly;
        bd.Rotation = lRot;
        bd.ScaleX = lSx;
        bd.ScaleY = lSy;

        // 2. DFS pre-order topological sort starting from root (0) so every parent precedes its children
        //    and children appear grouped directly beneath their parent in the hierarchy list.
        int n = doc.Bones.Count;
        var children = new List<int>[n];
        for (int i = 0; i < n; i++) children[i] = new List<int>();
        for (int i = 1; i < n; i++)
        {
            int p = doc.Bones[i].ParentIndex;
            if (p < 0 || p >= n || p == i) p = 0;
            children[p].Add(i);
        }

        var orderedOldIndices = new List<int>(n);
        var visited = new bool[n];
        void Dfs(int idx)
        {
            if (visited[idx]) return;
            visited[idx] = true;
            orderedOldIndices.Add(idx);
            foreach (int c in children[idx])
                Dfs(c);
        }
        Dfs(0);
        for (int i = 0; i < n; i++)
            if (!visited[i]) Dfs(i);

        int[] boneRemap = new int[n];
        var reorderedBones = new List<BoneData>(n);
        for (int newIdx = 0; newIdx < orderedOldIndices.Count; newIdx++)
        {
            int oldIdx = orderedOldIndices[newIdx];
            boneRemap[oldIdx] = newIdx;
            reorderedBones.Add(doc.Bones[oldIdx]);
        }

        for (int newIdx = 0; newIdx < reorderedBones.Count; newIdx++)
        {
            var b = reorderedBones[newIdx];
            b.Index = newIdx;
            b.ParentIndex = newIdx == 0 ? -1 : boneRemap[b.ParentIndex];
        }
        doc.Bones.Clear();
        doc.Bones.AddRange(reorderedBones);

        // 3. Remap every bone reference in the document
        foreach (var s in doc.Slots)
        {
            if (s.BoneIndex >= 0 && s.BoneIndex < boneRemap.Length)
                s.BoneIndex = boneRemap[s.BoneIndex];
        }

        foreach (var ik in doc.IkConstraints)
        {
            RemapIndexList(ik.BoneIndices, boneRemap);
            if (ik.TargetBoneIndex >= 0 && ik.TargetBoneIndex < boneRemap.Length)
                ik.TargetBoneIndex = boneRemap[ik.TargetBoneIndex];
        }

        foreach (var tr in doc.TransformConstraints)
        {
            RemapIndexList(tr.BoneIndices, boneRemap);
            if (tr.TargetBoneIndex >= 0 && tr.TargetBoneIndex < boneRemap.Length)
                tr.TargetBoneIndex = boneRemap[tr.TargetBoneIndex];
        }

        foreach (var pa in doc.PathConstraints)
        {
            RemapIndexList(pa.BoneIndices, boneRemap);
        }

        var remappedVertices = new HashSet<VertexData>(); // linked meshes share their parent's vertices
        foreach (var skin in doc.Skins)
        {
            RemapIndexList(skin.BoneIndices, boneRemap);
            foreach (var attMap in skin.Attachments.Values)
            {
                foreach (var att in attMap.Values)
                {
                    if (att is VertexAttachment va && va.VertexData.Bones != null && remappedVertices.Add(va.VertexData))
                        RemapWeightedVertexBones(va.VertexData.Bones, old => old >= 0 && old < boneRemap.Length ? boneRemap[old] : 0);
                }
            }
        }

        foreach (var anim in doc.Animations)
        {
            foreach (var tl in anim.Timelines)
            {
                if (tl is BoneTimeline bt && bt.BoneIndex >= 0 && bt.BoneIndex < boneRemap.Length)
                    bt.BoneIndex = boneRemap[bt.BoneIndex];
            }
        }

        foreach (var clip in doc.MediaClips)
        {
            if (clip.BoneIndex >= 0 && clip.BoneIndex < boneRemap.Length)
                clip.BoneIndex = boneRemap[clip.BoneIndex];
        }

        foreach (var layer in doc.MotionLayers)
        {
            if (layer.BoneIndex >= 0 && layer.BoneIndex < boneRemap.Length)
                layer.BoneIndex = boneRemap[layer.BoneIndex];
        }

        doc.BindAtlasRegions();
        return boneRemap[boneIndex];
    }

    /// <summary>
    /// Builds an undoable command to delete an IK, Transform, or Path constraint and remap all timelines &amp; skin refs.
    /// </summary>
    public static IEditorCommand? BuildDeleteConstraintCommand(RigDocument doc, RigConstraintKind kind, int constraintIndex)
    {
        string? name = kind switch
        {
            RigConstraintKind.Ik when constraintIndex >= 0 && constraintIndex < doc.IkConstraints.Count => doc.IkConstraints[constraintIndex].Name,
            RigConstraintKind.Transform when constraintIndex >= 0 && constraintIndex < doc.TransformConstraints.Count => doc.TransformConstraints[constraintIndex].Name,
            RigConstraintKind.Path when constraintIndex >= 0 && constraintIndex < doc.PathConstraints.Count => doc.PathConstraints[constraintIndex].Name,
            _ => null
        };
        if (name == null) return null;

        var ikDel = kind == RigConstraintKind.Ik ? new HashSet<int> { constraintIndex } : null;
        var trDel = kind == RigConstraintKind.Transform ? new HashSet<int> { constraintIndex } : null;
        var paDel = kind == RigConstraintKind.Path ? new HashSet<int> { constraintIndex } : null;

        return BuildStructuralCommand(
            doc,
            $"Delete {kind} Constraint '{name}'",
            d => ApplyStructuralDelete(d, new HashSet<int>(), new HashSet<int>(), ikDel, trDel, paDel));
    }

    /// <summary>
    /// Builds an undoable command to delete a GIF Media Clip. If no other split clip shares its slot and the slot
    /// is a dedicated GIF placeholder layer, also deletes that slot (and its dedicated bone if otherwise unused).
    /// </summary>
    public static IEditorCommand? BuildDeleteMediaClipCommand(RigDocument doc, GifMediaClip clip)
    {
        int clipIdx = doc.MediaClips.IndexOf(clip);
        if (clipIdx < 0) return null;

        string clipName = clip.Name;
        int slotIdx = clip.SlotIndex;
        int boneIdx = clip.BoneIndex;
        string clipId = clip.Id;

        return BuildStructuralCommand(
            doc,
            $"Delete GIF Clip '{clipName}'",
            d =>
            {
                d.MediaClips.RemoveAll(c => c.Id == clipId);

                // Clean up orphaned GIF source if no clips reference it anymore
                var usedSources = new HashSet<string>(d.MediaClips.Select(c => c.SourceId), StringComparer.Ordinal);
                d.GifSources.RemoveAll(s => !usedSources.Contains(s.Id));

                // If no sibling clips remain on this slot and it is a dedicated GIF placeholder slot, remove slot (+ bone if unused)
                bool slotStillUsedByMedia = d.MediaClips.Any(c => c.SlotIndex == slotIdx);
                if (!slotStillUsedByMedia && slotIdx >= 0 && slotIdx < d.Slots.Count)
                {
                    bool isDedicatedGifSlot = d.Skins.Any(sk =>
                        sk.Attachments.TryGetValue(slotIdx, out var map) &&
                        map.ContainsKey(GifClipManager.PlaceholderRegionName));

                    if (isDedicatedGifSlot)
                    {
                        var slotsToDel = new HashSet<int> { slotIdx };
                        var bonesToDel = new HashSet<int>();

                        if (boneIdx > 0 && boneIdx < d.Bones.Count)
                        {
                            bool hasChildBones = d.Bones.Any(b => b.ParentIndex == boneIdx);
                            bool hasOtherSlots = d.Slots.Any(s => s.Index != slotIdx && s.BoneIndex == boneIdx);
                            if (!hasChildBones && !hasOtherSlots)
                                bonesToDel.Add(boneIdx);
                        }

                        ApplyStructuralDelete(d, bonesToDel, slotsToDel, null, null, null);
                    }
                }
            });
    }

    /// <summary>
    /// Builds an undoable command from an edit that may change anything in the document.
    /// <paramref name="mutator"/> runs right away, on a copy; <paramref name="doc"/> only changes when the command executes.
    /// </summary>
    public static IEditorCommand BuildStructuralCommand(
        RigDocument doc,
        string description,
        Action<RigDocument> mutator)
    {
        var edited = ProjectWorkspace.CloneRigDocument(doc, copyAtlas: false);
        mutator(edited);
        return new StructuralEditCommand(doc, description, new DocumentState(edited));
    }

    private static void ApplyStructuralDelete(
        RigDocument doc,
        HashSet<int> deletedBones,
        HashSet<int> deletedSlots,
        HashSet<int>? explicitDeletedIk,
        HashSet<int>? explicitDeletedTransform,
        HashSet<int>? explicitDeletedPath)
    {
        int oldBoneCount = doc.Bones.Count;
        int oldSlotCount = doc.Slots.Count;

        // Cache old bone parents for nearest-surviving-ancestor fallback on weighted meshes
        int[] oldParents = new int[oldBoneCount];
        for (int i = 0; i < oldBoneCount; i++)
            oldParents[i] = doc.Bones[i].ParentIndex;

        // 1. Build Bone index remap
        int[] boneRemap = new int[oldBoneCount];
        Array.Fill(boneRemap, -1);
        var survivingBones = new List<BoneData>(oldBoneCount);
        for (int i = 0; i < oldBoneCount; i++)
        {
            if (deletedBones.Contains(i)) continue;
            boneRemap[i] = survivingBones.Count;
            survivingBones.Add(doc.Bones[i]);
        }

        int FallbackBone(int oldIdx)
        {
            int cur = oldIdx;
            int guard = 0;
            while (cur >= 0 && cur < oldBoneCount && guard++ < oldBoneCount)
            {
                if (boneRemap[cur] >= 0) return boneRemap[cur];
                cur = oldParents[cur];
            }
            return 0;
        }

        for (int i = 0; i < survivingBones.Count; i++)
        {
            var b = survivingBones[i];
            b.Index = i;
            b.ParentIndex = i == 0 ? -1 : FallbackBone(b.ParentIndex);
        }
        doc.Bones.Clear();
        doc.Bones.AddRange(survivingBones);

        // 2. Build Slot index remap
        int[] slotRemap = new int[oldSlotCount];
        Array.Fill(slotRemap, -1);
        var survivingSlots = new List<SlotData>(oldSlotCount);
        for (int i = 0; i < oldSlotCount; i++)
        {
            if (deletedSlots.Contains(i) || deletedBones.Contains(doc.Slots[i].BoneIndex))
            {
                deletedSlots.Add(i);
                continue;
            }
            slotRemap[i] = survivingSlots.Count;
            survivingSlots.Add(doc.Slots[i]);
        }
        for (int i = 0; i < survivingSlots.Count; i++)
        {
            survivingSlots[i].Index = i;
            survivingSlots[i].BoneIndex = FallbackBone(survivingSlots[i].BoneIndex);
        }
        doc.Slots.Clear();
        doc.Slots.AddRange(survivingSlots);

        // 3. Remap Constraints (IK, Transform, Path)
        int[] ikRemap = RemapIkConstraints(doc, boneRemap, explicitDeletedIk);
        int[] trRemap = RemapTransformConstraints(doc, boneRemap, explicitDeletedTransform);
        int[] paRemap = RemapPathConstraints(doc, boneRemap, slotRemap, explicitDeletedPath);

        // 4. Remap Skins (Attachments, Bone/Constraint refs, weighted VertexData, Clipping EndSlotIndex)
        var remappedVertices = new HashSet<VertexData>(); // linked meshes share their parent's vertices
        foreach (var skin in doc.Skins)
        {
            RemapIndexList(skin.BoneIndices, boneRemap);
            RemapIndexList(skin.IkConstraintIndices, ikRemap);
            RemapIndexList(skin.TransformConstraintIndices, trRemap);
            RemapIndexList(skin.PathConstraintIndices, paRemap);

            var rebuiltAtts = new Dictionary<int, Dictionary<string, RigAttachment>>();
            foreach (var (oldSlot, attMap) in skin.Attachments)
            {
                if (oldSlot < 0 || oldSlot >= slotRemap.Length || slotRemap[oldSlot] < 0)
                    continue;

                int newSlot = slotRemap[oldSlot];
                foreach (var att in attMap.Values)
                {
                    if (att is VertexAttachment va && va.VertexData.Bones != null && remappedVertices.Add(va.VertexData))
                        RemapWeightedVertexBones(va.VertexData.Bones, FallbackBone);

                    if (att is ClippingAttachment ca && ca.EndSlotIndex >= 0)
                    {
                        if (ca.EndSlotIndex < slotRemap.Length && slotRemap[ca.EndSlotIndex] >= 0)
                        {
                            ca.EndSlotIndex = slotRemap[ca.EndSlotIndex];
                        }
                        else
                        {
                            // Walk backwards to nearest preceding surviving slot, else -1 (clip to end)
                            int fallbackEnd = -1;
                            for (int s = Math.Min(ca.EndSlotIndex - 1, slotRemap.Length - 1); s >= 0; s--)
                            {
                                if (slotRemap[s] >= 0) { fallbackEnd = slotRemap[s]; break; }
                            }
                            ca.EndSlotIndex = fallbackEnd;
                        }
                    }
                }
                rebuiltAtts[newSlot] = attMap;
            }
            skin.Attachments.Clear();
            foreach (var kv in rebuiltAtts)
                skin.Attachments[kv.Key] = kv.Value;
        }

        // 5. Remap Animation Timelines
        foreach (var anim in doc.Animations)
        {
            for (int t = anim.Timelines.Count - 1; t >= 0; t--)
            {
                switch (anim.Timelines[t])
                {
                    case BoneTimeline bt:
                        if (bt.BoneIndex < 0 || bt.BoneIndex >= boneRemap.Length || boneRemap[bt.BoneIndex] < 0)
                            anim.Timelines.RemoveAt(t);
                        else
                            bt.BoneIndex = boneRemap[bt.BoneIndex];
                        break;

                    case SlotAttachmentTimeline sat:
                        if (sat.SlotIndex < 0 || sat.SlotIndex >= slotRemap.Length || slotRemap[sat.SlotIndex] < 0)
                            anim.Timelines.RemoveAt(t);
                        else
                            sat.SlotIndex = slotRemap[sat.SlotIndex];
                        break;

                    case SlotColorTimeline sct:
                        if (sct.SlotIndex < 0 || sct.SlotIndex >= slotRemap.Length || slotRemap[sct.SlotIndex] < 0)
                            anim.Timelines.RemoveAt(t);
                        else
                            sct.SlotIndex = slotRemap[sct.SlotIndex];
                        break;

                    case DeformTimeline dt:
                        if (dt.SlotIndex < 0 || dt.SlotIndex >= slotRemap.Length || slotRemap[dt.SlotIndex] < 0)
                            anim.Timelines.RemoveAt(t);
                        else
                            dt.SlotIndex = slotRemap[dt.SlotIndex];
                        break;

                    case IkConstraintTimeline ikt:
                        if (ikt.IkConstraintIndex < 0 || ikt.IkConstraintIndex >= ikRemap.Length || ikRemap[ikt.IkConstraintIndex] < 0)
                            anim.Timelines.RemoveAt(t);
                        else
                            ikt.IkConstraintIndex = ikRemap[ikt.IkConstraintIndex];
                        break;

                    case TransformConstraintTimeline trt:
                        if (trt.TransformConstraintIndex < 0 || trt.TransformConstraintIndex >= trRemap.Length || trRemap[trt.TransformConstraintIndex] < 0)
                            anim.Timelines.RemoveAt(t);
                        else
                            trt.TransformConstraintIndex = trRemap[trt.TransformConstraintIndex];
                        break;

                    case PathConstraintTimeline pat:
                        if (pat.PathConstraintIndex < 0 || pat.PathConstraintIndex >= paRemap.Length || paRemap[pat.PathConstraintIndex] < 0)
                            anim.Timelines.RemoveAt(t);
                        else
                            pat.PathConstraintIndex = paRemap[pat.PathConstraintIndex];
                        break;

                    case DrawOrderTimeline dot:
                        foreach (var key in dot.Keys)
                        {
                            if (key.DrawOrder != null)
                            {
                                var nextOrder = new List<int>(survivingSlots.Count);
                                foreach (int sIdx in key.DrawOrder)
                                {
                                    if (sIdx >= 0 && sIdx < slotRemap.Length && slotRemap[sIdx] >= 0)
                                        nextOrder.Add(slotRemap[sIdx]);
                                }
                                key.DrawOrder = nextOrder.Count == survivingSlots.Count ? nextOrder.ToArray() : null;
                                key.RawOffsets.Clear();
                            }
                        }
                        break;
                }
            }
            anim.RecomputeDuration();
        }

        // 6. Remap GIF MediaClips & prune orphaned GifSources
        for (int i = doc.MediaClips.Count - 1; i >= 0; i--)
        {
            var c = doc.MediaClips[i];
            bool badSlot = c.SlotIndex < 0 || c.SlotIndex >= slotRemap.Length || slotRemap[c.SlotIndex] < 0;
            bool badBone = c.BoneIndex < 0 || c.BoneIndex >= boneRemap.Length || boneRemap[c.BoneIndex] < 0;
            if (badSlot || badBone)
            {
                doc.MediaClips.RemoveAt(i);
            }
            else
            {
                c.SlotIndex = slotRemap[c.SlotIndex];
                c.BoneIndex = boneRemap[c.BoneIndex];
            }
        }

        // Motion layers follow their bone/slot, or go with it when it is deleted
        doc.MotionLayers.RemoveAll(l => l.TargetsSlot
            ? l.SlotIndex < 0 || l.SlotIndex >= slotRemap.Length || slotRemap[l.SlotIndex] < 0
            : l.BoneIndex < 0 || l.BoneIndex >= boneRemap.Length || boneRemap[l.BoneIndex] < 0);
        foreach (var l in doc.MotionLayers)
        {
            if (l.TargetsSlot) l.SlotIndex = slotRemap[l.SlotIndex];
            else l.BoneIndex = boneRemap[l.BoneIndex];
        }

        var activeSrcIds = new HashSet<string>(doc.MediaClips.Select(c => c.SourceId), StringComparer.Ordinal);
        doc.GifSources.RemoveAll(s => !activeSrcIds.Contains(s.Id));

        doc.BindAtlasRegions();
    }

    private static int[] RemapIkConstraints(RigDocument doc, int[] boneRemap, HashSet<int>? explicitDeleted)
    {
        int[] remap = new int[doc.IkConstraints.Count];
        Array.Fill(remap, -1);
        var kept = new List<IkConstraintData>();
        for (int i = 0; i < doc.IkConstraints.Count; i++)
        {
            var c = doc.IkConstraints[i];
            if (explicitDeleted?.Contains(i) == true) continue;
            if (c.TargetBoneIndex < 0 || c.TargetBoneIndex >= boneRemap.Length || boneRemap[c.TargetBoneIndex] < 0) continue;
            RemapIndexList(c.BoneIndices, boneRemap);
            if (c.BoneIndices.Count == 0) continue;
            c.TargetBoneIndex = boneRemap[c.TargetBoneIndex];
            c.Index = kept.Count;
            remap[i] = kept.Count;
            kept.Add(c);
        }
        doc.IkConstraints.Clear();
        doc.IkConstraints.AddRange(kept);
        return remap;
    }

    private static int[] RemapTransformConstraints(RigDocument doc, int[] boneRemap, HashSet<int>? explicitDeleted)
    {
        int[] remap = new int[doc.TransformConstraints.Count];
        Array.Fill(remap, -1);
        var kept = new List<TransformConstraintData>();
        for (int i = 0; i < doc.TransformConstraints.Count; i++)
        {
            var c = doc.TransformConstraints[i];
            if (explicitDeleted?.Contains(i) == true) continue;
            if (c.TargetBoneIndex < 0 || c.TargetBoneIndex >= boneRemap.Length || boneRemap[c.TargetBoneIndex] < 0) continue;
            RemapIndexList(c.BoneIndices, boneRemap);
            if (c.BoneIndices.Count == 0) continue;
            c.TargetBoneIndex = boneRemap[c.TargetBoneIndex];
            c.Index = kept.Count;
            remap[i] = kept.Count;
            kept.Add(c);
        }
        doc.TransformConstraints.Clear();
        doc.TransformConstraints.AddRange(kept);
        return remap;
    }

    private static int[] RemapPathConstraints(RigDocument doc, int[] boneRemap, int[] slotRemap, HashSet<int>? explicitDeleted)
    {
        int[] remap = new int[doc.PathConstraints.Count];
        Array.Fill(remap, -1);
        var kept = new List<PathConstraintData>();
        for (int i = 0; i < doc.PathConstraints.Count; i++)
        {
            var c = doc.PathConstraints[i];
            if (explicitDeleted?.Contains(i) == true) continue;
            if (c.TargetSlotIndex < 0 || c.TargetSlotIndex >= slotRemap.Length || slotRemap[c.TargetSlotIndex] < 0) continue;
            RemapIndexList(c.BoneIndices, boneRemap);
            if (c.BoneIndices.Count == 0) continue;
            c.TargetSlotIndex = slotRemap[c.TargetSlotIndex];
            c.Index = kept.Count;
            remap[i] = kept.Count;
            kept.Add(c);
        }
        doc.PathConstraints.Clear();
        doc.PathConstraints.AddRange(kept);
        return remap;
    }

    private static void RemapIndexList(List<int> list, int[] remap)
    {
        var next = new List<int>(list.Count);
        foreach (int idx in list)
        {
            if (idx >= 0 && idx < remap.Length && remap[idx] >= 0)
                next.Add(remap[idx]);
        }
        list.Clear();
        list.AddRange(next);
    }

    private static void RemapWeightedVertexBones(int[] bones, Func<int, int> fallbackBone)
    {
        int idx = 0;
        while (idx < bones.Length)
        {
            int count = bones[idx++];
            int end = Math.Min(bones.Length, idx + count);
            for (int k = idx; k < end; k++)
                bones[k] = fallbackBone(bones[k]);
            idx = end;
        }
    }

    // =========================================================================
    // Undo/Redo Command
    // =========================================================================

    /// <summary>
    /// The objects a document is made of. Undo puts the same objects back (never copies),
    /// so commands made before this one still edit the live document.
    /// </summary>
    private sealed class DocumentState
    {
        private readonly RigHeader _header;
        private readonly SkinData? _defaultSkin;
        private readonly BoneData[] _bones;
        private readonly SlotData[] _slots;
        private readonly IkConstraintData[] _ik;
        private readonly TransformConstraintData[] _transform;
        private readonly PathConstraintData[] _path;
        private readonly SkinData[] _skins;
        private readonly EventData[] _events;
        private readonly AnimationData[] _animations;
        private readonly GifSourceAsset[] _gifSources;
        private readonly GifMediaClip[] _mediaClips;
        private readonly MotionLayer[] _motionLayers;

        public AtlasDocument? Atlas { get; }

        public DocumentState(RigDocument doc)
        {
            _header = doc.Header;
            _defaultSkin = doc.DefaultSkin;
            Atlas = doc.Atlas;
            _bones = doc.Bones.ToArray();
            _slots = doc.Slots.ToArray();
            _ik = doc.IkConstraints.ToArray();
            _transform = doc.TransformConstraints.ToArray();
            _path = doc.PathConstraints.ToArray();
            _skins = doc.Skins.ToArray();
            _events = doc.Events.ToArray();
            _animations = doc.Animations.ToArray();
            _gifSources = doc.GifSources.ToArray();
            _mediaClips = doc.MediaClips.ToArray();
            _motionLayers = doc.MotionLayers.ToArray();
        }

        public void ApplyTo(RigDocument doc)
        {
            doc.Header = _header;
            doc.DefaultSkin = _defaultSkin;
            doc.Atlas = Atlas;
            Replace(doc.Bones, _bones);
            Replace(doc.Slots, _slots);
            Replace(doc.IkConstraints, _ik);
            Replace(doc.TransformConstraints, _transform);
            Replace(doc.PathConstraints, _path);
            Replace(doc.Skins, _skins);
            Replace(doc.Events, _events);
            Replace(doc.Animations, _animations);
            Replace(doc.GifSources, _gifSources);
            Replace(doc.MediaClips, _mediaClips);
            Replace(doc.MotionLayers, _motionLayers);
            doc.BindAtlasRegions();
        }

        private static void Replace<T>(List<T> list, T[] items)
        {
            list.Clear();
            list.AddRange(items);
        }
    }

    private sealed class StructuralEditCommand : IEditorCommand
    {
        private readonly RigDocument _doc;
        private readonly DocumentState _after;
        private DocumentState? _before;
        public string Description { get; }
        public long HeldBytes => _before?.Atlas != _after.Atlas ? _before?.Atlas?.PixelBytes ?? 0 : 0;

        public StructuralEditCommand(RigDocument doc, string description, DocumentState after)
        {
            _doc = doc;
            Description = description;
            _after = after;
        }

        public void Execute()
        {
            _before = new DocumentState(_doc);
            _after.ApplyTo(_doc);
        }

        public void Undo() => _before?.ApplyTo(_doc);
    }
}
