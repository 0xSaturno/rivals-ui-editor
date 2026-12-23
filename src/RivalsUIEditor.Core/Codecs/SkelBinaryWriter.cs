using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Codecs;

/// <summary>
/// Byte-exact v4.0 (.skel 4.0.45) binary writer matching SkelBinaryCodec.Read()
/// and docs/02-skeletal-binary-and-json-format.md.
/// </summary>
public static class SkelBinaryWriter
{
    public static byte[] Write(RigDocument doc, bool applyHiddenSlots = true)
    {
        bool IsSlotHidden(int idx) => applyHiddenSlots && idx >= 0 && idx < doc.Slots.Count && doc.Slots[idx].IsHidden;

        var w = new BigEndianWriter(Math.Max(4096, doc.ParsedBinaryByteCount));
        bool nonessential = doc.Header.Nonessential;

        // Build deduplicated shared string table for all stringRef fields
        var stringTable = new List<string>();
        var stringLookup = new Dictionary<string, int>(StringComparer.Ordinal);
        int Intern(string? s)
        {
            if (s == null) return 0;
            if (stringLookup.TryGetValue(s, out int idx)) return idx;
            idx = stringTable.Count + 1; // 1-based
            stringTable.Add(s);
            stringLookup[s] = idx;
            return idx;
        }

        // Pre-scan all stringRef fields in deterministic order
        foreach (var slot in doc.Slots)
            if (!(applyHiddenSlots && slot.IsHidden))
                Intern(slot.AttachmentName);

        void ScanSkinStrings(SkinData skin, bool isDefault)
        {
            if (!isDefault) Intern(skin.Name);
            foreach (var (_, attMap) in skin.Attachments.OrderBy(kv => kv.Key))
            {
                foreach (var (keyName, att) in attMap)
                {
                    Intern(keyName);
                    if (att.Name != keyName) Intern(att.Name);
                    switch (att)
                    {
                        case RegionAttachment ra:
                            if (ra.Path != ra.Name) Intern(ra.Path);
                            break;
                        case MeshAttachment ma:
                            if (ma.Path != ma.Name) Intern(ma.Path);
                            if (ma.IsLinkedMesh)
                            {
                                Intern(ma.ParentSkinName);
                                Intern(ma.ParentMeshName);
                            }
                            break;
                    }
                }
            }
        }

        if (doc.DefaultSkin != null) ScanSkinStrings(doc.DefaultSkin, isDefault: true);
        foreach (var skin in doc.Skins)
            if (skin != doc.DefaultSkin) ScanSkinStrings(skin, isDefault: false);

        foreach (var ev in doc.Events) Intern(ev.Name);

        foreach (var anim in doc.Animations)
        {
            foreach (var tl in anim.Timelines)
            {
                if (tl is SlotAttachmentTimeline satl)
                {
                    if (IsSlotHidden(satl.SlotIndex)) continue;
                    foreach (var name in satl.AttachmentNames) Intern(name);
                }
                else if (tl is DeformTimeline dtl)
                {
                    Intern(dtl.AttachmentName);
                }
            }
        }

        void WriteStringRef(string? s) => w.WriteVarInt(s == null ? 0 : stringLookup[s], true);

        // Section 1: Rig Header
        w.WriteInt32(doc.Header.HashLow);
        w.WriteInt32(doc.Header.HashHigh);
        string ver = string.IsNullOrWhiteSpace(doc.Header.Version) ? "4.0.45" : doc.Header.Version;
        w.WriteString(ver);
        w.WriteFloat(doc.Header.X);
        w.WriteFloat(doc.Header.Y);
        w.WriteFloat(doc.Header.Width);
        w.WriteFloat(doc.Header.Height);
        w.WriteBool(nonessential);
        if (nonessential)
        {
            w.WriteFloat(doc.Header.Fps > 0 ? doc.Header.Fps : 30f);
            w.WriteString(doc.Header.ImagesPath);
            w.WriteString(doc.Header.AudioPath);
        }

        // Section 2: Shared String Table
        w.WriteVarInt(stringTable.Count, true);
        foreach (var s in stringTable)
            w.WriteString(s);

        // Section 3: Bones
        w.WriteVarInt(doc.Bones.Count, true);
        for (int i = 0; i < doc.Bones.Count; i++)
        {
            var b = doc.Bones[i];
            w.WriteString(b.Name);
            if (i > 0) w.WriteVarInt(b.ParentIndex, true);
            w.WriteFloat(b.Rotation);
            w.WriteFloat(b.X);
            w.WriteFloat(b.Y);
            w.WriteFloat(b.ScaleX);
            w.WriteFloat(b.ScaleY);
            w.WriteFloat(b.ShearX);
            w.WriteFloat(b.ShearY);
            w.WriteFloat(b.Length);
            w.WriteVarInt((int)b.TransformMode, true);
            w.WriteBool(b.SkinRequired);
            if (nonessential)
                w.WriteInt32(b.Color.ToRgba8888());
        }

        // Section 4: Slots
        w.WriteVarInt(doc.Slots.Count, true);
        foreach (var s in doc.Slots)
        {
            bool hidden = applyHiddenSlots && s.IsHidden;
            var color = hidden ? new Color4(s.Color.R, s.Color.G, s.Color.B, 0f) : s.Color;
            w.WriteString(s.Name);
            w.WriteVarInt(s.BoneIndex, true);
            w.WriteInt32(color.ToRgba8888());
            w.WriteInt32(s.DarkColor.HasValue ? s.DarkColor.Value.ToRgb888Dark() : -1);
            WriteStringRef(hidden ? null : s.AttachmentName);
            w.WriteVarInt((int)s.BlendMode, true);
        }

        // Section 5: IK Constraints
        w.WriteVarInt(doc.IkConstraints.Count, true);
        foreach (var ik in doc.IkConstraints)
        {
            w.WriteString(ik.Name);
            w.WriteVarInt(ik.Order, true);
            w.WriteBool(ik.SkinRequired);
            w.WriteVarInt(ik.BoneIndices.Count, true);
            foreach (int bi in ik.BoneIndices) w.WriteVarInt(bi, true);
            w.WriteVarInt(ik.TargetBoneIndex, true);
            w.WriteFloat(ik.Mix);
            w.WriteFloat(ik.Softness);
            w.WriteSByte(ik.BendDirection);
            w.WriteBool(ik.Compress);
            w.WriteBool(ik.Stretch);
            w.WriteBool(ik.Uniform);
        }

        // Section 6: Transform Constraints
        w.WriteVarInt(doc.TransformConstraints.Count, true);
        foreach (var tc in doc.TransformConstraints)
        {
            w.WriteString(tc.Name);
            w.WriteVarInt(tc.Order, true);
            w.WriteBool(tc.SkinRequired);
            w.WriteVarInt(tc.BoneIndices.Count, true);
            foreach (int bi in tc.BoneIndices) w.WriteVarInt(bi, true);
            w.WriteVarInt(tc.TargetBoneIndex, true);
            w.WriteBool(tc.Local);
            w.WriteBool(tc.Relative);
            w.WriteFloat(tc.OffsetRotation);
            w.WriteFloat(tc.OffsetX);
            w.WriteFloat(tc.OffsetY);
            w.WriteFloat(tc.OffsetScaleX);
            w.WriteFloat(tc.OffsetScaleY);
            w.WriteFloat(tc.OffsetShearY);
            w.WriteFloat(tc.MixRotate);
            w.WriteFloat(tc.MixX);
            w.WriteFloat(tc.MixY);
            w.WriteFloat(tc.MixScaleX);
            w.WriteFloat(tc.MixScaleY);
            w.WriteFloat(tc.MixShearY);
        }

        // Section 7: Path Constraints
        w.WriteVarInt(doc.PathConstraints.Count, true);
        foreach (var pc in doc.PathConstraints)
        {
            w.WriteString(pc.Name);
            w.WriteVarInt(pc.Order, true);
            w.WriteBool(pc.SkinRequired);
            w.WriteVarInt(pc.BoneIndices.Count, true);
            foreach (int bi in pc.BoneIndices) w.WriteVarInt(bi, true);
            w.WriteVarInt(pc.TargetSlotIndex, true);
            w.WriteVarInt((int)pc.PositionMode, true);
            w.WriteVarInt((int)pc.SpacingMode, true);
            w.WriteVarInt((int)pc.RotateMode, true);
            w.WriteFloat(pc.OffsetRotation);
            w.WriteFloat(pc.Position);
            w.WriteFloat(pc.Spacing);
            w.WriteFloat(pc.MixRotate);
            w.WriteFloat(pc.MixX);
            w.WriteFloat(pc.MixY);
        }

        // Section 8: Skins & Attachments
        void WriteVertices(VertexData vd)
        {
            if (!vd.IsWeighted)
            {
                w.WriteBool(false);
                for (int i = 0; i < vd.WorldVerticesLength; i++)
                    w.WriteFloat(vd.Vertices[i]);
            }
            else
            {
                w.WriteBool(true);
                int vertexCount = vd.WorldVerticesLength / 2;
                var bones = vd.Bones!;
                var verts = vd.Vertices;
                int bIdx = 0, vIdx = 0;
                for (int i = 0; i < vertexCount; i++)
                {
                    int bc = bones[bIdx++];
                    w.WriteVarInt(bc, true);
                    for (int k = 0; k < bc; k++)
                    {
                        w.WriteVarInt(bones[bIdx++], true);
                        w.WriteFloat(verts[vIdx++]);
                        w.WriteFloat(verts[vIdx++]);
                        w.WriteFloat(verts[vIdx++]);
                    }
                }
            }
        }

        void WriteShortArray(ushort[]? arr)
        {
            int len = arr?.Length ?? 0;
            w.WriteVarInt(len, true);
            if (arr != null)
            {
                for (int i = 0; i < len; i++) w.WriteUInt16(arr[i]);
            }
        }

        void WriteAttachment(string keyName, RigAttachment att)
        {
            WriteStringRef(att.Name == keyName ? null : att.Name);
            switch (att)
            {
                case RegionAttachment ra:
                    w.WriteByte((byte)AttachmentType.Region);
                    WriteStringRef(ra.Path == ra.Name ? null : ra.Path);
                    w.WriteFloat(ra.Rotation);
                    w.WriteFloat(ra.X);
                    w.WriteFloat(ra.Y);
                    w.WriteFloat(ra.ScaleX);
                    w.WriteFloat(ra.ScaleY);
                    w.WriteFloat(ra.Width);
                    w.WriteFloat(ra.Height);
                    w.WriteInt32(ra.Color.ToRgba8888());
                    break;
                case BoundingBoxAttachment bb:
                    w.WriteByte((byte)AttachmentType.BoundingBox);
                    w.WriteVarInt(bb.VertexData.WorldVerticesLength / 2, true);
                    WriteVertices(bb.VertexData);
                    if (nonessential) w.WriteInt32(bb.Color.ToRgba8888());
                    break;
                case MeshAttachment ma when ma.IsLinkedMesh:
                    w.WriteByte((byte)AttachmentType.LinkedMesh);
                    WriteStringRef(ma.Path == ma.Name ? null : ma.Path);
                    w.WriteInt32(ma.Color.ToRgba8888());
                    WriteStringRef(ma.ParentSkinName);
                    WriteStringRef(ma.ParentMeshName);
                    w.WriteBool(ma.InheritTimelines);
                    if (nonessential)
                    {
                        w.WriteFloat(ma.Width);
                        w.WriteFloat(ma.Height);
                    }
                    break;
                case MeshAttachment ma:
                    w.WriteByte((byte)AttachmentType.Mesh);
                    WriteStringRef(ma.Path == ma.Name ? null : ma.Path);
                    w.WriteInt32(ma.Color.ToRgba8888());
                    int vc = ma.RegionUVs.Length / 2;
                    w.WriteVarInt(vc, true);
                    for (int i = 0; i < ma.RegionUVs.Length; i++) w.WriteFloat(ma.RegionUVs[i]);
                    WriteShortArray(ma.Triangles);
                    WriteVertices(ma.VertexData);
                    w.WriteVarInt(ma.HullLength, true);
                    if (nonessential)
                    {
                        WriteShortArray(ma.Edges);
                        w.WriteFloat(ma.Width);
                        w.WriteFloat(ma.Height);
                    }
                    break;
                case PathAttachment pa:
                    w.WriteByte((byte)AttachmentType.Path);
                    w.WriteBool(pa.Closed);
                    w.WriteBool(pa.ConstantSpeed);
                    w.WriteVarInt(pa.VertexData.WorldVerticesLength / 2, true);
                    WriteVertices(pa.VertexData);
                    for (int i = 0; i < pa.Lengths.Length; i++) w.WriteFloat(pa.Lengths[i]);
                    if (nonessential) w.WriteInt32(pa.Color.ToRgba8888());
                    break;
                case PointAttachment pt:
                    w.WriteByte((byte)AttachmentType.Point);
                    w.WriteFloat(pt.Rotation);
                    w.WriteFloat(pt.X);
                    w.WriteFloat(pt.Y);
                    if (nonessential) w.WriteInt32(pt.Color.ToRgba8888());
                    break;
                case ClippingAttachment ca:
                    w.WriteByte((byte)AttachmentType.Clipping);
                    w.WriteVarInt(ca.EndSlotIndex < 0 ? 0 : ca.EndSlotIndex + 1, true);
                    w.WriteVarInt(ca.VertexData.WorldVerticesLength / 2, true);
                    WriteVertices(ca.VertexData);
                    if (nonessential) w.WriteInt32(ca.Color.ToRgba8888());
                    break;
                default:
                    throw new NotSupportedException($"Unsupported attachment type: {att.GetType().Name}");
            }
        }

        void WriteSkinSlots(SkinData skin)
        {
            var orderedSlots = skin.Attachments.Where(kv => kv.Value.Count > 0).OrderBy(kv => kv.Key).ToList();
            w.WriteVarInt(orderedSlots.Count, true);
            foreach (var (slotIndex, attMap) in orderedSlots)
            {
                w.WriteVarInt(slotIndex, true);
                w.WriteVarInt(attMap.Count, true);
                foreach (var (keyName, att) in attMap)
                {
                    WriteStringRef(keyName);
                    WriteAttachment(keyName, att);
                }
            }
        }

        // Default skin
        if (doc.DefaultSkin != null)
            WriteSkinSlots(doc.DefaultSkin);
        else
            w.WriteVarInt(0, true);

        // Custom skins
        var customSkins = doc.Skins.Where(s => s != doc.DefaultSkin).ToList();
        w.WriteVarInt(customSkins.Count, true);
        // Readers skip an empty default skin, which moves every other skin up by one.
        var writtenSkins = new List<SkinData>(customSkins);
        if (doc.DefaultSkin != null && doc.DefaultSkin.Attachments.Values.Any(a => a.Count > 0))
            writtenSkins.Insert(0, doc.DefaultSkin);
        foreach (var skin in customSkins)
        {
            WriteStringRef(skin.Name);
            w.WriteVarInt(skin.BoneIndices.Count, true);
            foreach (int i in skin.BoneIndices) w.WriteVarInt(i, true);
            w.WriteVarInt(skin.IkConstraintIndices.Count, true);
            foreach (int i in skin.IkConstraintIndices) w.WriteVarInt(i, true);
            w.WriteVarInt(skin.TransformConstraintIndices.Count, true);
            foreach (int i in skin.TransformConstraintIndices) w.WriteVarInt(i, true);
            w.WriteVarInt(skin.PathConstraintIndices.Count, true);
            foreach (int i in skin.PathConstraintIndices) w.WriteVarInt(i, true);
            WriteSkinSlots(skin);
        }

        // Section 9: Events
        w.WriteVarInt(doc.Events.Count, true);
        foreach (var ev in doc.Events)
        {
            WriteStringRef(ev.Name);
            w.WriteVarInt(ev.IntValue, false);
            w.WriteFloat(ev.FloatValue);
            w.WriteString(ev.StringValue);
            w.WriteString(ev.AudioPath);
            if (!string.IsNullOrEmpty(ev.AudioPath))
            {
                w.WriteFloat(ev.Volume);
                w.WriteFloat(ev.Balance);
            }
        }

        // Section 10: Animations
        w.WriteVarInt(doc.Animations.Count, true);
        foreach (var anim in doc.Animations)
        {
            w.WriteString(anim.Name);
            int skippedAttach = applyHiddenSlots
                ? anim.Timelines.Count(tl => tl is SlotAttachmentTimeline sat && IsSlotHidden(sat.SlotIndex))
                : 0;
            w.WriteVarInt(anim.Timelines.Count - skippedAttach, true);

            // Group 1: Slot Tracks
            var slotGroups = new Dictionary<int, List<TimelineData>>();
            foreach (var tl in anim.Timelines)
            {
                if (tl is SlotAttachmentTimeline hiddenSat && IsSlotHidden(hiddenSat.SlotIndex))
                    continue;
                int slotIdx = tl switch
                {
                    SlotAttachmentTimeline satl => satl.SlotIndex,
                    SlotColorTimeline sctl => sctl.SlotIndex,
                    _ => -1
                };
                if (slotIdx < 0) continue;
                if (!slotGroups.TryGetValue(slotIdx, out var list)) slotGroups[slotIdx] = list = new();
                list.Add(tl);
            }

            w.WriteVarInt(slotGroups.Count, true);
            foreach (var (slotIdx, list) in slotGroups.OrderBy(kv => kv.Key))
            {
                w.WriteVarInt(slotIdx, true);
                w.WriteVarInt(list.Count, true);
                foreach (var tl in list)
                {
                    if (tl is SlotAttachmentTimeline satl)
                    {
                        w.WriteByte(0);
                        w.WriteVarInt(satl.FrameCount, true);
                        for (int f = 0; f < satl.FrameCount; f++)
                        {
                            w.WriteFloat(satl.Times[f]);
                            WriteStringRef(satl.AttachmentNames[f]);
                        }
                    }
                    else if (tl is SlotColorTimeline sctl)
                    {
                        w.WriteByte((byte)sctl.Kind);
                        w.WriteVarInt(sctl.FrameCount, true);
                        w.WriteVarInt(CountBeziers(sctl.CurveTypes, sctl.ChannelCount), true);
                        int ch = sctl.ChannelCount;
                        if (sctl.FrameCount > 0)
                        {
                            w.WriteFloat(sctl.Times[0]);
                            for (int c = 0; c < ch; c++) w.WriteByte(ToByte255(sctl.Values[c]));
                            for (int f = 0; f < sctl.FrameCount - 1; f++)
                            {
                                w.WriteFloat(sctl.Times[f + 1]);
                                int baseIdx = (f + 1) * ch;
                                for (int c = 0; c < ch; c++) w.WriteByte(ToByte255(sctl.Values[baseIdx + c]));
                                WriteCurveAndBeziers(w, sctl.CurveTypes[f], sctl.Beziers[f], ch);
                            }
                        }
                    }
                }
            }

            // Group 2: Bone Tracks
            var boneGroups = new Dictionary<int, List<BoneTimeline>>();
            foreach (var tl in anim.Timelines.OfType<BoneTimeline>())
            {
                if (!boneGroups.TryGetValue(tl.BoneIndex, out var list)) boneGroups[tl.BoneIndex] = list = new();
                list.Add(tl);
            }
            w.WriteVarInt(boneGroups.Count, true);
            foreach (var (boneIdx, list) in boneGroups.OrderBy(kv => kv.Key))
            {
                w.WriteVarInt(boneIdx, true);
                w.WriteVarInt(list.Count, true);
                foreach (var tl in list)
                {
                    w.WriteByte((byte)tl.Kind);
                    w.WriteVarInt(tl.FrameCount, true);
                    w.WriteVarInt(CountBeziers(tl.CurveTypes, tl.ChannelCount), true);
                    int ch = tl.ChannelCount;
                    if (tl.FrameCount > 0)
                    {
                        w.WriteFloat(tl.Times[0]);
                        for (int c = 0; c < ch; c++) w.WriteFloat(tl.Values[c]);
                        for (int f = 0; f < tl.FrameCount - 1; f++)
                        {
                            w.WriteFloat(tl.Times[f + 1]);
                            int baseIdx = (f + 1) * ch;
                            for (int c = 0; c < ch; c++) w.WriteFloat(tl.Values[baseIdx + c]);
                            WriteCurveAndBeziers(w, tl.CurveTypes[f], tl.Beziers[f], ch);
                        }
                    }
                }
            }

            // Group 3: IK Constraint Tracks
            var ikTracks = anim.Timelines.OfType<IkConstraintTimeline>().ToList();
            w.WriteVarInt(ikTracks.Count, true);
            foreach (var tl in ikTracks)
            {
                w.WriteVarInt(tl.IkConstraintIndex, true);
                w.WriteVarInt(tl.FrameCount, true);
                w.WriteVarInt(CountBeziers(tl.CurveTypes, 2), true);
                if (tl.FrameCount > 0)
                {
                    w.WriteFloat(tl.Times[0]);
                    w.WriteFloat(tl.Mix[0]);
                    w.WriteFloat(tl.Softness[0]);
                    w.WriteSByte(tl.BendDirection[0]);
                    w.WriteBool(tl.Compress[0]);
                    w.WriteBool(tl.Stretch[0]);
                    for (int f = 0; f < tl.FrameCount - 1; f++)
                    {
                        w.WriteFloat(tl.Times[f + 1]);
                        w.WriteFloat(tl.Mix[f + 1]);
                        w.WriteFloat(tl.Softness[f + 1]);
                        WriteCurveAndBeziers(w, tl.CurveTypes[f], tl.Beziers[f], 2);
                        w.WriteSByte(tl.BendDirection[f + 1]);
                        w.WriteBool(tl.Compress[f + 1]);
                        w.WriteBool(tl.Stretch[f + 1]);
                    }
                }
            }

            // Group 4: Transform Constraint Tracks
            var tcTracks = anim.Timelines.OfType<TransformConstraintTimeline>().ToList();
            w.WriteVarInt(tcTracks.Count, true);
            foreach (var tl in tcTracks)
            {
                w.WriteVarInt(tl.TransformConstraintIndex, true);
                w.WriteVarInt(tl.FrameCount, true);
                w.WriteVarInt(CountBeziers(tl.CurveTypes, 6), true);
                if (tl.FrameCount > 0)
                {
                    w.WriteFloat(tl.Times[0]);
                    for (int c = 0; c < 6; c++) w.WriteFloat(tl.Values[c]);
                    for (int f = 0; f < tl.FrameCount - 1; f++)
                    {
                        w.WriteFloat(tl.Times[f + 1]);
                        int baseIdx = (f + 1) * 6;
                        for (int c = 0; c < 6; c++) w.WriteFloat(tl.Values[baseIdx + c]);
                        WriteCurveAndBeziers(w, tl.CurveTypes[f], tl.Beziers[f], 6);
                    }
                }
            }

            // Group 5: Path Constraint Tracks
            var pcGroups = new Dictionary<int, List<PathConstraintTimeline>>();
            foreach (var tl in anim.Timelines.OfType<PathConstraintTimeline>())
            {
                if (!pcGroups.TryGetValue(tl.PathConstraintIndex, out var list)) pcGroups[tl.PathConstraintIndex] = list = new();
                list.Add(tl);
            }
            w.WriteVarInt(pcGroups.Count, true);
            foreach (var (pcIdx, list) in pcGroups.OrderBy(kv => kv.Key))
            {
                w.WriteVarInt(pcIdx, true);
                w.WriteVarInt(list.Count, true);
                foreach (var tl in list)
                {
                    w.WriteByte((byte)tl.Kind);
                    w.WriteVarInt(tl.FrameCount, true);
                    w.WriteVarInt(CountBeziers(tl.CurveTypes, tl.ChannelCount), true);
                    int ch = tl.ChannelCount;
                    if (tl.FrameCount > 0)
                    {
                        w.WriteFloat(tl.Times[0]);
                        for (int c = 0; c < ch; c++) w.WriteFloat(tl.Values[c]);
                        for (int f = 0; f < tl.FrameCount - 1; f++)
                        {
                            w.WriteFloat(tl.Times[f + 1]);
                            int baseIdx = (f + 1) * ch;
                            for (int c = 0; c < ch; c++) w.WriteFloat(tl.Values[baseIdx + c]);
                            WriteCurveAndBeziers(w, tl.CurveTypes[f], tl.Beziers[f], ch);
                        }
                    }
                }
            }

            // Group 6: Vertex Deform Tracks (Skin -> Slot -> Attachment)
            var deformSkins = new Dictionary<int, Dictionary<int, List<DeformTimeline>>>();
            foreach (var tl in anim.Timelines.OfType<DeformTimeline>())
            {
                if (!deformSkins.TryGetValue(tl.SkinIndex, out var slotMap)) deformSkins[tl.SkinIndex] = slotMap = new();
                if (!slotMap.TryGetValue(tl.SlotIndex, out var attList)) slotMap[tl.SlotIndex] = attList = new();
                attList.Add(tl);
            }
            w.WriteVarInt(deformSkins.Count, true);
            foreach (var (skinIdx, slotMap) in deformSkins.OrderBy(kv => kv.Key))
            {
                w.WriteVarInt(writtenSkins.IndexOf(doc.Skins[skinIdx]), true);
                w.WriteVarInt(slotMap.Count, true);
                foreach (var (slotIdx, attList) in slotMap.OrderBy(kv => kv.Key))
                {
                    w.WriteVarInt(slotIdx, true);
                    w.WriteVarInt(attList.Count, true);
                    foreach (var tl in attList)
                    {
                        WriteStringRef(tl.AttachmentName);
                        w.WriteVarInt(tl.FrameCount, true);
                        w.WriteVarInt(CountBeziers(tl.CurveTypes, 1), true);

                        if (tl.FrameCount > 0)
                        {
                            bool weighted = tl.Attachment?.VertexData.IsWeighted ?? false;
                            float[]? setupVerts = !weighted ? tl.Attachment?.VertexData.Vertices : null;

                            w.WriteFloat(tl.Times[0]);
                            for (int f = 0; f < tl.FrameCount; f++)
                            {
                                var fv = tl.FrameVertices[f];
                                ComputeDeformDeltaSlice(fv, setupVerts, out int start, out int count, out float[]? deltas);
                                w.WriteVarInt(count, true);
                                if (count > 0 && deltas != null)
                                {
                                    w.WriteVarInt(start, true);
                                    for (int k = 0; k < count; k++) w.WriteFloat(deltas[k]);
                                }

                                if (f == tl.FrameCount - 1) break;

                                w.WriteFloat(tl.Times[f + 1]);
                                var ctype = tl.CurveTypes[f];
                                w.WriteByte((byte)ctype);
                                if (ctype == CurveType.Bezier)
                                {
                                    var bh = tl.Beziers[f] ?? default;
                                    w.WriteFloat(bh.Cx1);
                                    w.WriteFloat(bh.Cy1);
                                    w.WriteFloat(bh.Cx2);
                                    w.WriteFloat(bh.Cy2);
                                }
                            }
                        }
                    }
                }
            }

            // Group 7: Draw Order Track
            var doTl = anim.Timelines.OfType<DrawOrderTimeline>().FirstOrDefault();
            if (doTl != null && doTl.Keys.Count > 0)
            {
                w.WriteVarInt(doTl.Keys.Count, true);
                foreach (var key in doTl.Keys)
                {
                    w.WriteFloat(key.Time);
                    if (key.DrawOrder == null)
                    {
                        w.WriteVarInt(0, true);
                    }
                    else
                    {
                        var offsets = key.RawOffsets.Count > 0
                            ? key.RawOffsets
                            : ComputeDrawOrderOffsets(key.DrawOrder);
                        w.WriteVarInt(offsets.Count, true);
                        foreach (var (slotIdx, amount) in offsets)
                        {
                            w.WriteVarInt(slotIdx, true);
                            w.WriteVarInt(amount, true);
                        }
                    }
                }
            }
            else
            {
                w.WriteVarInt(0, true);
            }

            // Group 8: Event Track
            var evTl = anim.Timelines.OfType<EventTimeline>().FirstOrDefault();
            if (evTl != null && evTl.Keys.Count > 0)
            {
                w.WriteVarInt(evTl.Keys.Count, true);
                foreach (var key in evTl.Keys)
                {
                    w.WriteFloat(key.Time);
                    w.WriteVarInt(key.EventIndex, true);
                    w.WriteVarInt(key.IntValue, false);
                    w.WriteFloat(key.FloatValue);
                    w.WriteBool(key.HasCustomString);
                    if (key.HasCustomString) w.WriteString(key.StringValue);
                    var evDef = doc.Events[key.EventIndex];
                    if (!string.IsNullOrEmpty(evDef.AudioPath))
                    {
                        w.WriteFloat(key.Volume);
                        w.WriteFloat(key.Balance);
                    }
                }
            }
            else
            {
                w.WriteVarInt(0, true);
            }
        }

        return w.ToArray();
    }

    private static void ComputeDeformDeltaSlice(float[] frameVerts, float[]? setupVerts, out int start, out int count, out float[]? deltas)
    {
        int n = frameVerts.Length;
        int firstDiff = -1, lastDiff = -1;
        for (int i = 0; i < n; i++)
        {
            float baseVal = setupVerts != null && i < setupVerts.Length ? setupVerts[i] : 0f;
            float diff = frameVerts[i] - baseVal;
            if (MathF.Abs(diff) > 1e-6f)
            {
                if (firstDiff < 0) firstDiff = i;
                lastDiff = i;
            }
        }
        if (firstDiff < 0)
        {
            start = 0;
            count = 0;
            deltas = null;
            return;
        }
        start = firstDiff;
        count = lastDiff - firstDiff + 1;
        deltas = new float[count];
        for (int k = 0; k < count; k++)
        {
            int idx = start + k;
            float baseVal = setupVerts != null && idx < setupVerts.Length ? setupVerts[idx] : 0f;
            deltas[k] = frameVerts[idx] - baseVal;
        }
    }

    internal static List<(int SlotIndex, int Amount)> ComputeDrawOrderOffsets(int[] drawOrder)
    {
        var result = new List<(int, int)>();
        for (int pos = 0; pos < drawOrder.Length; pos++)
        {
            int slotIndex = drawOrder[pos];
            if (slotIndex != pos)
                result.Add((slotIndex, pos - slotIndex));
        }
        result.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return result;
    }

    private static int CountBeziers(CurveType[] curveTypes, int channels)
    {
        int k = 0;
        for (int i = 0; i < curveTypes.Length; i++)
            if (curveTypes[i] == CurveType.Bezier) k++;
        return k * channels;
    }

    private static byte ToByte255(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    private static void WriteCurveAndBeziers(BigEndianWriter w, CurveType ctype, BezierHandles[]? beziers, int ch)
    {
        w.WriteByte((byte)ctype);
        if (ctype == CurveType.Bezier)
        {
            for (int c = 0; c < ch; c++)
            {
                var bh = beziers != null && c < beziers.Length ? beziers[c] : default;
                w.WriteFloat(bh.Cx1);
                w.WriteFloat(bh.Cy1);
                w.WriteFloat(bh.Cx2);
                w.WriteFloat(bh.Cy2);
            }
        }
    }

    private sealed class BigEndianWriter
    {
        private readonly MemoryStream _ms;
        private readonly byte[] _tmp = new byte[8];

        public BigEndianWriter(int capacity) => _ms = new MemoryStream(capacity);

        public void WriteByte(byte v) => _ms.WriteByte(v);
        public void WriteSByte(sbyte v) => _ms.WriteByte(unchecked((byte)v));
        public void WriteBool(bool v) => _ms.WriteByte(v ? (byte)1 : (byte)0);

        public void WriteUInt16(ushort v)
        {
            BinaryPrimitives.WriteUInt16BigEndian(_tmp, v);
            _ms.Write(_tmp, 0, 2);
        }

        public void WriteInt32(int v)
        {
            BinaryPrimitives.WriteInt32BigEndian(_tmp, v);
            _ms.Write(_tmp, 0, 4);
        }

        public void WriteFloat(float v)
        {
            BinaryPrimitives.WriteSingleBigEndian(_tmp, v);
            _ms.Write(_tmp, 0, 4);
        }

        public void WriteVarInt(int value, bool optimizePositive)
        {
            uint v = optimizePositive
                ? unchecked((uint)value)
                : unchecked((uint)((value << 1) ^ (value >> 31)));

            while (v >= 0x80)
            {
                _ms.WriteByte((byte)((v & 0x7F) | 0x80));
                v >>= 7;
            }
            _ms.WriteByte((byte)v);
        }

        public void WriteString(string? s)
        {
            if (s == null)
            {
                WriteVarInt(0, true);
                return;
            }
            if (s.Length == 0)
            {
                WriteVarInt(1, true);
                return;
            }
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            WriteVarInt(utf8.Length + 1, true);
            _ms.Write(utf8, 0, utf8.Length);
        }

        public byte[] ToArray() => _ms.ToArray();
    }
}
