using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Codecs;

/// <summary>
/// Byte-for-byte v4.0 (.skel 4.0.45) binary skeletal reader & writer.
/// Matches docs/02-skeletal-binary-and-json-format.md exactly.
/// </summary>
public static class SkelBinaryCodec
{
    public static RigDocument Read(byte[] data, float scale = 1f)
    {
        var r = new BigEndianReader(data);
        var doc = new RigDocument();
        int nextAttachmentId = 1;

        // Section 1: Rig Header
        doc.Header.HashLow = r.ReadInt32();
        doc.Header.HashHigh = r.ReadInt32();
        doc.Header.Version = r.ReadString() ?? string.Empty;
        doc.Header.X = r.ReadFloat();
        doc.Header.Y = r.ReadFloat();
        doc.Header.Width = r.ReadFloat();
        doc.Header.Height = r.ReadFloat();
        doc.Header.Nonessential = r.ReadBool();
        if (doc.Header.Nonessential)
        {
            doc.Header.Fps = r.ReadFloat();
            doc.Header.ImagesPath = r.ReadString();
            doc.Header.AudioPath = r.ReadString();
        }
        bool nonessential = doc.Header.Nonessential;

        // Section 2: Shared String Table
        int stringCount = r.ReadVarInt(true);
        var strings = new string?[stringCount];
        for (int i = 0; i < stringCount; i++)
            strings[i] = r.ReadString();

        string? ReadStringRef()
        {
            int idx = r.ReadVarInt(true);
            return idx == 0 ? null : strings[idx - 1];
        }

        // Section 3: Bones
        int boneCount = r.ReadVarInt(true);
        for (int i = 0; i < boneCount; i++)
        {
            var bone = new BoneData
            {
                Index = i,
                Name = r.ReadString() ?? string.Empty,
                ParentIndex = i == 0 ? -1 : r.ReadVarInt(true),
                Rotation = r.ReadFloat(),
                X = r.ReadFloat() * scale,
                Y = r.ReadFloat() * scale,
                ScaleX = r.ReadFloat(),
                ScaleY = r.ReadFloat(),
                ShearX = r.ReadFloat(),
                ShearY = r.ReadFloat(),
                Length = r.ReadFloat() * scale,
                TransformMode = (TransformMode)r.ReadVarInt(true),
                SkinRequired = r.ReadBool()
            };
            if (nonessential)
                bone.Color = Color4.FromRgba8888(r.ReadInt32());
            doc.Bones.Add(bone);
        }

        // Section 4: Slots
        int slotCount = r.ReadVarInt(true);
        for (int i = 0; i < slotCount; i++)
        {
            var slot = new SlotData
            {
                Index = i,
                Name = r.ReadString() ?? string.Empty,
                BoneIndex = r.ReadVarInt(true),
                Color = Color4.FromRgba8888(r.ReadInt32()),
                DarkColor = Color4.FromRgb888Dark(r.ReadInt32()),
                AttachmentName = ReadStringRef(),
                BlendMode = (SlotBlendMode)r.ReadVarInt(true)
            };
            doc.Slots.Add(slot);
        }

        // Section 5: IK Constraints
        int ikCount = r.ReadVarInt(true);
        for (int i = 0; i < ikCount; i++)
        {
            var ik = new IkConstraintData
            {
                Index = i,
                Name = r.ReadString() ?? string.Empty,
                Order = r.ReadVarInt(true),
                SkinRequired = r.ReadBool()
            };
            int n = r.ReadVarInt(true);
            for (int k = 0; k < n; k++)
                ik.BoneIndices.Add(r.ReadVarInt(true));
            ik.TargetBoneIndex = r.ReadVarInt(true);
            ik.Mix = r.ReadFloat();
            ik.Softness = r.ReadFloat() * scale;
            ik.BendDirection = r.ReadSByte();
            ik.Compress = r.ReadBool();
            ik.Stretch = r.ReadBool();
            ik.Uniform = r.ReadBool();
            doc.IkConstraints.Add(ik);
        }

        // Section 6: Transform Constraints
        int tcCount = r.ReadVarInt(true);
        for (int i = 0; i < tcCount; i++)
        {
            var tc = new TransformConstraintData
            {
                Index = i,
                Name = r.ReadString() ?? string.Empty,
                Order = r.ReadVarInt(true),
                SkinRequired = r.ReadBool()
            };
            int n = r.ReadVarInt(true);
            for (int k = 0; k < n; k++)
                tc.BoneIndices.Add(r.ReadVarInt(true));
            tc.TargetBoneIndex = r.ReadVarInt(true);
            tc.Local = r.ReadBool();
            tc.Relative = r.ReadBool();
            tc.OffsetRotation = r.ReadFloat();
            tc.OffsetX = r.ReadFloat() * scale;
            tc.OffsetY = r.ReadFloat() * scale;
            tc.OffsetScaleX = r.ReadFloat();
            tc.OffsetScaleY = r.ReadFloat();
            tc.OffsetShearY = r.ReadFloat();
            tc.MixRotate = r.ReadFloat();
            tc.MixX = r.ReadFloat();
            tc.MixY = r.ReadFloat();
            tc.MixScaleX = r.ReadFloat();
            tc.MixScaleY = r.ReadFloat();
            tc.MixShearY = r.ReadFloat();
            doc.TransformConstraints.Add(tc);
        }

        // Section 7: Path Constraints
        int pcCount = r.ReadVarInt(true);
        for (int i = 0; i < pcCount; i++)
        {
            var pc = new PathConstraintData
            {
                Index = i,
                Name = r.ReadString() ?? string.Empty,
                Order = r.ReadVarInt(true),
                SkinRequired = r.ReadBool()
            };
            int n = r.ReadVarInt(true);
            for (int k = 0; k < n; k++)
                pc.BoneIndices.Add(r.ReadVarInt(true));
            pc.TargetSlotIndex = r.ReadVarInt(true);
            pc.PositionMode = (PositionMode)r.ReadVarInt(true);
            pc.SpacingMode = (SpacingMode)r.ReadVarInt(true);
            pc.RotateMode = (RotateMode)r.ReadVarInt(true);
            pc.OffsetRotation = r.ReadFloat();
            pc.Position = r.ReadFloat();
            if (pc.PositionMode == PositionMode.Fixed) pc.Position *= scale;
            pc.Spacing = r.ReadFloat();
            if (pc.SpacingMode == SpacingMode.Length || pc.SpacingMode == SpacingMode.Fixed) pc.Spacing *= scale;
            pc.MixRotate = r.ReadFloat();
            pc.MixX = r.ReadFloat();
            pc.MixY = r.ReadFloat();
            doc.PathConstraints.Add(pc);
        }

        // Section 8: Skins & Attachments
        var deferredLinkedMeshes = new List<(MeshAttachment Mesh, string? SkinName, int SlotIndex, string ParentName)>();

        VertexData ReadVertices(int vertexCount)
        {
            int verticesLength = vertexCount * 2;
            bool hasWeights = r.ReadBool();
            if (!hasWeights)
            {
                var verts = ReadFloatArray(r, verticesLength, scale);
                return new VertexData { WorldVerticesLength = verticesLength, Bones = null, Vertices = verts };
            }

            var bonesList = new List<int>(vertexCount * 4);
            var weightsList = new List<float>(vertexCount * 9);
            for (int i = 0; i < vertexCount; i++)
            {
                int bc = r.ReadVarInt(true);
                bonesList.Add(bc);
                for (int k = 0; k < bc; k++)
                {
                    bonesList.Add(r.ReadVarInt(true));
                    weightsList.Add(r.ReadFloat() * scale);
                    weightsList.Add(r.ReadFloat() * scale);
                    weightsList.Add(r.ReadFloat());
                }
            }
            return new VertexData
            {
                WorldVerticesLength = verticesLength,
                Bones = bonesList.ToArray(),
                Vertices = weightsList.ToArray()
            };
        }

        RigAttachment ReadAttachment(int slotIndex, string keyName)
        {
            string name = ReadStringRef() ?? keyName;
            var type = (AttachmentType)r.ReadByte();
            switch (type)
            {
                case AttachmentType.Region:
                {
                    string path = ReadStringRef() ?? name;
                    return new RegionAttachment
                    {
                        Name = name,
                        Path = path,
                        Rotation = r.ReadFloat(),
                        X = r.ReadFloat() * scale,
                        Y = r.ReadFloat() * scale,
                        ScaleX = r.ReadFloat(),
                        ScaleY = r.ReadFloat(),
                        Width = r.ReadFloat() * scale,
                        Height = r.ReadFloat() * scale,
                        Color = Color4.FromRgba8888(r.ReadInt32())
                    };
                }
                case AttachmentType.BoundingBox:
                {
                    int vc = r.ReadVarInt(true);
                    var vd = ReadVertices(vc);
                    var color = nonessential ? Color4.FromRgba8888(r.ReadInt32()) : new Color4(0.38f, 0.94f, 0f, 1f);
                    return new BoundingBoxAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        VertexData = vd,
                        Color = color
                    };
                }
                case AttachmentType.Mesh:
                {
                    string path = ReadStringRef() ?? name;
                    var color = Color4.FromRgba8888(r.ReadInt32());
                    int vc = r.ReadVarInt(true);
                    var regionUVs = ReadFloatArray(r, vc * 2, 1f);
                    var triangles = ReadShortArray(r);
                    var vd = ReadVertices(vc);
                    int hullLength = r.ReadVarInt(true);
                    ushort[]? edges = null;
                    float width = 0, height = 0;
                    if (nonessential)
                    {
                        edges = ReadShortArray(r);
                        width = r.ReadFloat() * scale;
                        height = r.ReadFloat() * scale;
                    }
                    return new MeshAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        Path = path,
                        Color = color,
                        RegionUVs = regionUVs,
                        Triangles = triangles,
                        VertexData = vd,
                        HullLength = hullLength,
                        Edges = edges,
                        Width = width,
                        Height = height
                    };
                }
                case AttachmentType.LinkedMesh:
                {
                    string path = ReadStringRef() ?? name;
                    var color = Color4.FromRgba8888(r.ReadInt32());
                    string? skinName = ReadStringRef();
                    string parentName = ReadStringRef() ?? string.Empty;
                    bool inheritTimelines = r.ReadBool();
                    float width = 0, height = 0;
                    if (nonessential)
                    {
                        width = r.ReadFloat() * scale;
                        height = r.ReadFloat() * scale;
                    }
                    var mesh = new MeshAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        Path = path,
                        Color = color,
                        IsLinkedMesh = true,
                        ParentSkinName = skinName,
                        ParentMeshName = parentName,
                        InheritTimelines = inheritTimelines,
                        Width = width,
                        Height = height
                    };
                    deferredLinkedMeshes.Add((mesh, skinName, slotIndex, parentName));
                    return mesh;
                }
                case AttachmentType.Path:
                {
                    bool closed = r.ReadBool();
                    bool constantSpeed = r.ReadBool();
                    int vc = r.ReadVarInt(true);
                    var vd = ReadVertices(vc);
                    var lengths = ReadFloatArray(r, vc / 3, scale);
                    var color = nonessential ? Color4.FromRgba8888(r.ReadInt32()) : new Color4(1f, 0.5f, 0f, 1f);
                    return new PathAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        Closed = closed,
                        ConstantSpeed = constantSpeed,
                        VertexData = vd,
                        Lengths = lengths,
                        Color = color
                    };
                }
                case AttachmentType.Point:
                {
                    float rotation = r.ReadFloat();
                    float x = r.ReadFloat() * scale;
                    float y = r.ReadFloat() * scale;
                    var color = nonessential ? Color4.FromRgba8888(r.ReadInt32()) : new Color4(0.945f, 0.945f, 0f, 1f);
                    return new PointAttachment
                    {
                        Name = name,
                        Rotation = rotation,
                        X = x,
                        Y = y,
                        Color = color
                    };
                }
                case AttachmentType.Clipping:
                {
                    int rawEndSlot = r.ReadVarInt(true);
                    int endSlotIndex = rawEndSlot == 0 ? -1 : rawEndSlot - 1;
                    int vc = r.ReadVarInt(true);
                    var vd = ReadVertices(vc);
                    var color = nonessential ? Color4.FromRgba8888(r.ReadInt32()) : new Color4(0.2275f, 0.2275f, 0.8078f, 1f);
                    return new ClippingAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        EndSlotIndex = endSlotIndex,
                        VertexData = vd,
                        Color = color
                    };
                }
                default:
                    throw new InvalidDataException($"Unknown attachment type ID: {(byte)type}");
            }
        }

        SkinData? ReadSkin(bool isDefault)
        {
            SkinData skin;
            int slotMapCount;
            if (isDefault)
            {
                slotMapCount = r.ReadVarInt(true);
                if (slotMapCount == 0) return null;
                skin = new SkinData { Name = "default" };
            }
            else
            {
                skin = new SkinData { Name = ReadStringRef() ?? string.Empty };
                int bc = r.ReadVarInt(true);
                for (int i = 0; i < bc; i++) skin.BoneIndices.Add(r.ReadVarInt(true));
                int ic = r.ReadVarInt(true);
                for (int i = 0; i < ic; i++) skin.IkConstraintIndices.Add(r.ReadVarInt(true));
                int tcc = r.ReadVarInt(true);
                for (int i = 0; i < tcc; i++) skin.TransformConstraintIndices.Add(r.ReadVarInt(true));
                int pcc = r.ReadVarInt(true);
                for (int i = 0; i < pcc; i++) skin.PathConstraintIndices.Add(r.ReadVarInt(true));
                slotMapCount = r.ReadVarInt(true);
            }

            for (int i = 0; i < slotMapCount; i++)
            {
                int slotIndex = r.ReadVarInt(true);
                int attCount = r.ReadVarInt(true);
                for (int k = 0; k < attCount; k++)
                {
                    string keyName = ReadStringRef() ?? string.Empty;
                    var att = ReadAttachment(slotIndex, keyName);
                    skin.SetAttachment(slotIndex, keyName, att);
                }
            }
            return skin;
        }

        var defaultSkin = ReadSkin(isDefault: true);
        if (defaultSkin != null)
        {
            doc.DefaultSkin = defaultSkin;
            doc.Skins.Add(defaultSkin);
        }

        int customSkinCount = r.ReadVarInt(true);
        for (int i = 0; i < customSkinCount; i++)
        {
            var skin = ReadSkin(isDefault: false);
            if (skin != null) doc.Skins.Add(skin);
        }

        // Deferred linked mesh resolution
        foreach (var (mesh, skinName, slotIndex, parentName) in deferredLinkedMeshes)
        {
            var targetSkin = string.IsNullOrEmpty(skinName) ? doc.DefaultSkin : doc.FindSkin(skinName);
            if (targetSkin?.GetAttachment(slotIndex, parentName) is MeshAttachment parent)
            {
                mesh.ParentMesh = parent;
                mesh.VertexData = parent.VertexData;
                mesh.RegionUVs = parent.RegionUVs;
                mesh.Triangles = parent.Triangles;
                mesh.HullLength = parent.HullLength;
                mesh.Edges = parent.Edges;
                mesh.TimelineAttachment = mesh.InheritTimelines ? parent : mesh;
            }
        }

        // Section 9: Events
        int eventCount = r.ReadVarInt(true);
        for (int i = 0; i < eventCount; i++)
        {
            var ev = new EventData
            {
                Name = ReadStringRef() ?? string.Empty,
                IntValue = r.ReadVarInt(false),
                FloatValue = r.ReadFloat(),
                StringValue = r.ReadString() ?? string.Empty,
                AudioPath = r.ReadString()
            };
            if (!string.IsNullOrEmpty(ev.AudioPath))
            {
                ev.Volume = r.ReadFloat();
                ev.Balance = r.ReadFloat();
            }
            doc.Events.Add(ev);
        }

        // Section 10: Animations
        int animCount = r.ReadCount(1);
        for (int a = 0; a < animCount; a++)
        {
            var anim = new AnimationData { Name = r.ReadString() ?? string.Empty };
            _ = r.ReadVarInt(true); // numTimelines prealloc hint

            // Group 1: Slot Tracks
            int slotGroupCount = r.ReadCount(1);
            for (int sg = 0; sg < slotGroupCount; sg++)
            {
                int slotIndex = r.ReadVarInt(true);
                int trackCount = r.ReadCount(1);
                for (int tk = 0; tk < trackCount; tk++)
                {
                    byte trackType = r.ReadByte();
                    int frameCount = r.ReadCount(4);
                    if (trackType == 0) // SLOT_ATTACHMENT
                    {
                        var tl = new SlotAttachmentTimeline
                        {
                            SlotIndex = slotIndex,
                            Times = new float[frameCount],
                            AttachmentNames = new string?[frameCount]
                        };
                        for (int f = 0; f < frameCount; f++)
                        {
                            tl.Times[f] = r.ReadFloat();
                            tl.AttachmentNames[f] = ReadStringRef();
                        }
                        anim.Timelines.Add(tl);
                    }
                    else
                    {
                        _ = r.ReadVarInt(true); // bezierCount
                        var kind = (SlotColorTimelineKind)trackType;
                        int ch = kind switch
                        {
                            SlotColorTimelineKind.Rgba => 4,
                            SlotColorTimelineKind.Rgb => 3,
                            SlotColorTimelineKind.Rgba2 => 7,
                            SlotColorTimelineKind.Rgb2 => 6,
                            SlotColorTimelineKind.Alpha => 1,
                            _ => throw new InvalidDataException($"Unknown slot track type: {trackType}")
                        };
                        var tl = new SlotColorTimeline
                        {
                            SlotIndex = slotIndex,
                            Kind = kind,
                            ChannelCount = ch,
                            Times = new float[frameCount],
                            Values = new float[frameCount * ch],
                            CurveTypes = new CurveType[Math.Max(0, frameCount - 1)],
                            Beziers = new BezierHandles[]?[Math.Max(0, frameCount - 1)]
                        };
                        if (frameCount > 0)
                        {
                            tl.Times[0] = r.ReadFloat();
                            for (int c = 0; c < ch; c++) tl.Values[c] = r.ReadByte() / 255f;
                            for (int f = 0; f < frameCount - 1; f++)
                            {
                                tl.Times[f + 1] = r.ReadFloat();
                                int baseIdx = (f + 1) * ch;
                                for (int c = 0; c < ch; c++) tl.Values[baseIdx + c] = r.ReadByte() / 255f;
                                var ctype = (CurveType)r.ReadByte();
                                tl.CurveTypes[f] = ctype;
                                if (ctype == CurveType.Bezier)
                                    tl.Beziers[f] = ReadBezierChannels(r, ch, 1f);
                            }
                            tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, ch, tl.CurveTypes, tl.Beziers);
                        }
                        anim.Timelines.Add(tl);
                    }
                }
            }

            // Group 2: Bone Tracks
            int boneGroupCount = r.ReadCount(1);
            for (int bg = 0; bg < boneGroupCount; bg++)
            {
                int boneIndex = r.ReadVarInt(true);
                int trackCount = r.ReadCount(1);
                for (int tk = 0; tk < trackCount; tk++)
                {
                    var kind = (BoneTimelineKind)r.ReadByte();
                    int frameCount = r.ReadCount(4);
                    _ = r.ReadVarInt(true); // bezierCount
                    int ch = kind switch
                    {
                        BoneTimelineKind.Translate or BoneTimelineKind.Scale or BoneTimelineKind.Shear => 2,
                        _ => 1
                    };
                    float valScale = kind is BoneTimelineKind.Translate or BoneTimelineKind.TranslateX or BoneTimelineKind.TranslateY
                        ? scale
                        : 1f;

                    var tl = new BoneTimeline
                    {
                        BoneIndex = boneIndex,
                        Kind = kind,
                        ChannelCount = ch,
                        Times = new float[frameCount],
                        Values = new float[frameCount * ch],
                        CurveTypes = new CurveType[Math.Max(0, frameCount - 1)],
                        Beziers = new BezierHandles[]?[Math.Max(0, frameCount - 1)]
                    };
                    if (frameCount > 0)
                    {
                        tl.Times[0] = r.ReadFloat();
                        for (int c = 0; c < ch; c++) tl.Values[c] = r.ReadFloat() * valScale;
                        for (int f = 0; f < frameCount - 1; f++)
                        {
                            tl.Times[f + 1] = r.ReadFloat();
                            int baseIdx = (f + 1) * ch;
                            for (int c = 0; c < ch; c++) tl.Values[baseIdx + c] = r.ReadFloat() * valScale;
                            var ctype = (CurveType)r.ReadByte();
                            tl.CurveTypes[f] = ctype;
                            if (ctype == CurveType.Bezier)
                                tl.Beziers[f] = ReadBezierChannels(r, ch, valScale);
                        }
                        tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, ch, tl.CurveTypes, tl.Beziers);
                    }
                    anim.Timelines.Add(tl);
                }
            }

            // Group 3: IK Constraint Tracks
            int ikTrackCount = r.ReadCount(1);
            for (int it = 0; it < ikTrackCount; it++)
            {
                int ikIndex = r.ReadVarInt(true);
                int frameCount = r.ReadCount(4);
                _ = r.ReadVarInt(true); // bezierCount
                var tl = new IkConstraintTimeline
                {
                    IkConstraintIndex = ikIndex,
                    Times = new float[frameCount],
                    Mix = new float[frameCount],
                    Softness = new float[frameCount],
                    BendDirection = new sbyte[frameCount],
                    Compress = new bool[frameCount],
                    Stretch = new bool[frameCount],
                    CurveTypes = new CurveType[Math.Max(0, frameCount - 1)],
                    Beziers = new BezierHandles[]?[Math.Max(0, frameCount - 1)]
                };
                if (frameCount > 0)
                {
                    tl.Times[0] = r.ReadFloat();
                    tl.Mix[0] = r.ReadFloat();
                    tl.Softness[0] = r.ReadFloat() * scale;
                    tl.BendDirection[0] = r.ReadSByte();
                    tl.Compress[0] = r.ReadBool();
                    tl.Stretch[0] = r.ReadBool();
                    for (int f = 0; f < frameCount - 1; f++)
                    {
                        tl.Times[f + 1] = r.ReadFloat();
                        tl.Mix[f + 1] = r.ReadFloat();
                        tl.Softness[f + 1] = r.ReadFloat() * scale;
                        var ctype = (CurveType)r.ReadByte();
                        tl.CurveTypes[f] = ctype;
                        if (ctype == CurveType.Bezier)
                        {
                            var b0 = ReadSingleBezier(r, 1f);
                            var b1 = ReadSingleBezier(r, scale);
                            tl.Beziers[f] = new[] { b0, b1 };
                        }
                        tl.BendDirection[f + 1] = r.ReadSByte();
                        tl.Compress[f + 1] = r.ReadBool();
                        tl.Stretch[f + 1] = r.ReadBool();
                    }
                    var luts = new BezierLut[]?[Math.Max(0, frameCount - 1)];
                    for (int f = 0; f < frameCount - 1; f++)
                    {
                        if (tl.CurveTypes[f] == CurveType.Bezier && tl.Beziers[f] is { Length: 2 } bh)
                        {
                            luts[f] = new[]
                            {
                                BezierLut.Build(tl.Times[f], tl.Mix[f], bh[0].Cx1, bh[0].Cy1, bh[0].Cx2, bh[0].Cy2, tl.Times[f + 1], tl.Mix[f + 1]),
                                BezierLut.Build(tl.Times[f], tl.Softness[f], bh[1].Cx1, bh[1].Cy1, bh[1].Cx2, bh[1].Cy2, tl.Times[f + 1], tl.Softness[f + 1])
                            };
                        }
                    }
                    tl.BezierLuts = luts;
                }
                anim.Timelines.Add(tl);
            }

            // Group 4: Transform Constraint Tracks
            int tcTrackCount = r.ReadCount(1);
            for (int tt = 0; tt < tcTrackCount; tt++)
            {
                int tcIndex = r.ReadVarInt(true);
                int frameCount = r.ReadCount(4);
                _ = r.ReadVarInt(true); // bezierCount
                const int ch = 6;
                var tl = new TransformConstraintTimeline
                {
                    TransformConstraintIndex = tcIndex,
                    Times = new float[frameCount],
                    Values = new float[frameCount * ch],
                    CurveTypes = new CurveType[Math.Max(0, frameCount - 1)],
                    Beziers = new BezierHandles[]?[Math.Max(0, frameCount - 1)]
                };
                if (frameCount > 0)
                {
                    tl.Times[0] = r.ReadFloat();
                    for (int c = 0; c < ch; c++) tl.Values[c] = r.ReadFloat();
                    for (int f = 0; f < frameCount - 1; f++)
                    {
                        tl.Times[f + 1] = r.ReadFloat();
                        int baseIdx = (f + 1) * ch;
                        for (int c = 0; c < ch; c++) tl.Values[baseIdx + c] = r.ReadFloat();
                        var ctype = (CurveType)r.ReadByte();
                        tl.CurveTypes[f] = ctype;
                        if (ctype == CurveType.Bezier)
                            tl.Beziers[f] = ReadBezierChannels(r, ch, 1f);
                    }
                    tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, ch, tl.CurveTypes, tl.Beziers);
                }
                anim.Timelines.Add(tl);
            }

            // Group 5: Path Constraint Tracks
            int pcGroupCount = r.ReadCount(1);
            for (int pg = 0; pg < pcGroupCount; pg++)
            {
                int pcIndex = r.ReadVarInt(true);
                var pcData = doc.PathConstraints[pcIndex];
                int trackCount = r.ReadCount(1);
                for (int tk = 0; tk < trackCount; tk++)
                {
                    var kind = (PathTimelineKind)r.ReadByte();
                    int frameCount = r.ReadCount(4);
                    _ = r.ReadVarInt(true); // bezierCount
                    int ch = kind == PathTimelineKind.Mix ? 3 : 1;
                    float valScale = kind switch
                    {
                        PathTimelineKind.Position when pcData.PositionMode == PositionMode.Fixed => scale,
                        PathTimelineKind.Spacing when pcData.SpacingMode is SpacingMode.Length or SpacingMode.Fixed => scale,
                        _ => 1f
                    };

                    var tl = new PathConstraintTimeline
                    {
                        PathConstraintIndex = pcIndex,
                        Kind = kind,
                        ChannelCount = ch,
                        Times = new float[frameCount],
                        Values = new float[frameCount * ch],
                        CurveTypes = new CurveType[Math.Max(0, frameCount - 1)],
                        Beziers = new BezierHandles[]?[Math.Max(0, frameCount - 1)]
                    };
                    if (frameCount > 0)
                    {
                        tl.Times[0] = r.ReadFloat();
                        for (int c = 0; c < ch; c++) tl.Values[c] = r.ReadFloat() * valScale;
                        for (int f = 0; f < frameCount - 1; f++)
                        {
                            tl.Times[f + 1] = r.ReadFloat();
                            int baseIdx = (f + 1) * ch;
                            for (int c = 0; c < ch; c++) tl.Values[baseIdx + c] = r.ReadFloat() * valScale;
                            var ctype = (CurveType)r.ReadByte();
                            tl.CurveTypes[f] = ctype;
                            if (ctype == CurveType.Bezier)
                                tl.Beziers[f] = ReadBezierChannels(r, ch, valScale);
                        }
                        tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, ch, tl.CurveTypes, tl.Beziers);
                    }
                    anim.Timelines.Add(tl);
                }
            }

            // Group 6: Vertex Deform Tracks
            int skinGroupCount = r.ReadCount(1);
            for (int skg = 0; skg < skinGroupCount; skg++)
            {
                int skinIndex = r.ReadVarInt(true);
                var skin = doc.Skins[skinIndex];
                int dSlotCount = r.ReadCount(1);
                for (int dsg = 0; dsg < dSlotCount; dsg++)
                {
                    int slotIndex = r.ReadVarInt(true);
                    int attCount = r.ReadCount(1);
                    for (int da = 0; da < attCount; da++)
                    {
                        string attName = ReadStringRef() ?? string.Empty;
                        int frameCount = r.ReadCount(4);
                        _ = r.ReadVarInt(true); // bezierCount

                        var vertexAtt = skin.GetAttachment(slotIndex, attName) as VertexAttachment
                            ?? throw new InvalidDataException($"Deform attachment '{attName}' not found in skin[{skinIndex}] slot[{slotIndex}].");
                        bool weighted = vertexAtt.VertexData.IsWeighted;
                        int deformLen = vertexAtt.VertexData.DeformFloatCount;

                        var tl = new DeformTimeline
                        {
                            SkinIndex = skinIndex,
                            SlotIndex = slotIndex,
                            AttachmentName = attName,
                            Attachment = vertexAtt,
                            Times = new float[frameCount],
                            FrameVertices = new float[frameCount][],
                            CurveTypes = new CurveType[Math.Max(0, frameCount - 1)],
                            Beziers = new BezierHandles?[Math.Max(0, frameCount - 1)],
                            BezierLuts = new BezierLut?[Math.Max(0, frameCount - 1)]
                        };

                        if (frameCount > 0)
                        {
                            float time = r.ReadFloat();
                            for (int f = 0; ; f++)
                            {
                                tl.Times[f] = time;
                                int end = r.ReadVarInt(true);
                                float[] frameVerts;
                                if (end == 0)
                                {
                                    frameVerts = weighted ? new float[deformLen] : (float[])vertexAtt.VertexData.Vertices.Clone();
                                }
                                else
                                {
                                    frameVerts = new float[deformLen];
                                    int start = r.ReadVarInt(true);
                                    int limit = start + end;
                                    if (!weighted)
                                    {
                                        Array.Copy(vertexAtt.VertexData.Vertices, frameVerts, Math.Min(deformLen, vertexAtt.VertexData.Vertices.Length));
                                        for (int k = start; k < limit; k++)
                                            frameVerts[k] += r.ReadFloat() * scale;
                                    }
                                    else
                                    {
                                        for (int k = start; k < limit; k++)
                                            frameVerts[k] = r.ReadFloat() * scale;
                                    }
                                }
                                tl.FrameVertices[f] = frameVerts;

                                if (f == frameCount - 1) break;

                                float time2 = r.ReadFloat();
                                var ctype = (CurveType)r.ReadByte();
                                tl.CurveTypes[f] = ctype;
                                if (ctype == CurveType.Bezier)
                                {
                                    var bh = ReadSingleBezier(r, 1f);
                                    tl.Beziers[f] = bh;
                                    tl.BezierLuts[f] = BezierLut.Build(time, 0f, bh.Cx1, bh.Cy1, bh.Cx2, bh.Cy2, time2, 1f);
                                }
                                time = time2;
                            }
                        }

                        anim.Timelines.Add(tl);
                    }
                }
            }

            // Group 7: Draw Order Track
            int drawOrderCount = r.ReadCount(4);
            if (drawOrderCount > 0)
            {
                var tl = new DrawOrderTimeline();
                for (int d = 0; d < drawOrderCount; d++)
                {
                    var key = new DrawOrderKey { Time = r.ReadFloat() };
                    int offsetCount = r.ReadCount(1);
                    if (offsetCount > 0)
                    {
                        var drawOrder = new int[slotCount];
                        Array.Fill(drawOrder, -1);
                        var unchanged = new int[slotCount - offsetCount];
                        int originalIndex = 0;
                        int unchangedIndex = 0;
                        for (int o = 0; o < offsetCount; o++)
                        {
                            int slotIndex = r.ReadVarInt(true);
                            int amount = r.ReadVarInt(true); // signed int32 on 32-bit wrap
                            key.RawOffsets.Add((slotIndex, amount));
                            while (originalIndex != slotIndex)
                                unchanged[unchangedIndex++] = originalIndex++;
                            drawOrder[originalIndex + amount] = originalIndex++;
                        }
                        while (originalIndex < slotCount)
                            unchanged[unchangedIndex++] = originalIndex++;
                        for (int i = slotCount - 1; i >= 0; i--)
                        {
                            if (drawOrder[i] == -1)
                                drawOrder[i] = unchanged[--unchangedIndex];
                        }
                        key.DrawOrder = drawOrder;
                    }
                    tl.Keys.Add(key);
                }
                anim.Timelines.Add(tl);
            }

            // Group 8: Event Track
            int evKeyCount = r.ReadCount(4);
            if (evKeyCount > 0)
            {
                var tl = new EventTimeline();
                for (int e = 0; e < evKeyCount; e++)
                {
                    float time = r.ReadFloat();
                    int evIndex = r.ReadVarInt(true);
                    var evDef = doc.Events[evIndex];
                    int intVal = r.ReadVarInt(false);
                    float floatVal = r.ReadFloat();
                    bool hasStr = r.ReadBool();
                    string strVal = hasStr ? (r.ReadString() ?? string.Empty) : evDef.StringValue;
                    float vol = evDef.Volume;
                    float bal = evDef.Balance;
                    if (!string.IsNullOrEmpty(evDef.AudioPath))
                    {
                        vol = r.ReadFloat();
                        bal = r.ReadFloat();
                    }
                    tl.Keys.Add(new EventKey
                    {
                        Time = time,
                        EventIndex = evIndex,
                        IntValue = intVal,
                        FloatValue = floatVal,
                        HasCustomString = hasStr,
                        StringValue = strVal,
                        Volume = vol,
                        Balance = bal
                    });
                }
                anim.Timelines.Add(tl);
            }

            anim.RecomputeDuration();
            doc.Animations.Add(anim);
        }

        doc.ParsedBinaryByteCount = r.Position;
        doc.TrailingBinaryByteCount = r.Remaining;
        return doc;
    }

    private static float[] ReadFloatArray(BigEndianReader r, int count, float scale)
    {
        var arr = new float[count];
        if (scale == 1f)
        {
            for (int i = 0; i < count; i++) arr[i] = r.ReadFloat();
        }
        else
        {
            for (int i = 0; i < count; i++) arr[i] = r.ReadFloat() * scale;
        }
        return arr;
    }

    private static ushort[] ReadShortArray(BigEndianReader r)
    {
        int count = r.ReadVarInt(true);
        var arr = new ushort[count];
        for (int i = 0; i < count; i++) arr[i] = r.ReadUInt16();
        return arr;
    }

    private static BezierHandles ReadSingleBezier(BigEndianReader r, float valScale)
    {
        return new BezierHandles(
            r.ReadFloat(),
            r.ReadFloat() * valScale,
            r.ReadFloat(),
            r.ReadFloat() * valScale);
    }

    private static BezierHandles[] ReadBezierChannels(BigEndianReader r, int channels, float valScale)
    {
        var arr = new BezierHandles[channels];
        for (int c = 0; c < channels; c++)
            arr[c] = ReadSingleBezier(r, valScale);
        return arr;
    }

    private sealed class BigEndianReader
    {
        private readonly byte[] _buf;
        private int _pos;

        public BigEndianReader(byte[] buf) => _buf = buf;
        public int Position => _pos;
        public int Remaining => _buf.Length - _pos;

        public byte ReadByte() => _buf[_pos++];
        public sbyte ReadSByte() => unchecked((sbyte)_buf[_pos++]);
        public bool ReadBool() => _buf[_pos++] != 0;

        public ushort ReadUInt16()
        {
            ushort v = BinaryPrimitives.ReadUInt16BigEndian(_buf.AsSpan(_pos, 2));
            _pos += 2;
            return v;
        }

        public int ReadInt32()
        {
            int v = BinaryPrimitives.ReadInt32BigEndian(_buf.AsSpan(_pos, 4));
            _pos += 4;
            return v;
        }

        public float ReadFloat()
        {
            float v = BinaryPrimitives.ReadSingleBigEndian(_buf.AsSpan(_pos, 4));
            _pos += 4;
            return v;
        }

        public int ReadVarInt(bool optimizePositive)
        {
            int b = _buf[_pos++];
            int result = b & 0x7F;
            if ((b & 0x80) != 0)
            {
                b = _buf[_pos++];
                result |= (b & 0x7F) << 7;
                if ((b & 0x80) != 0)
                {
                    b = _buf[_pos++];
                    result |= (b & 0x7F) << 14;
                    if ((b & 0x80) != 0)
                    {
                        b = _buf[_pos++];
                        result |= (b & 0x7F) << 21;
                        if ((b & 0x80) != 0)
                        {
                            b = _buf[_pos++];
                            result |= (b & 0x7F) << 28;
                        }
                    }
                }
            }
            return optimizePositive ? result : ((int)((uint)result >> 1) ^ -(result & 1));
        }

        public int ReadCount(int minBytesPerItem = 1)
        {
            int count = ReadVarInt(true);
            if (count < 0 || (long)count * minBytesPerItem > Remaining)
                throw new InvalidDataException($"Invalid Spine binary count {count} (remaining {Remaining} bytes).");
            return count;
        }

        public string? ReadString()
        {
            int byteCount = ReadVarInt(true);
            if (byteCount == 0) return null;
            if (byteCount == 1) return string.Empty;
            int len = byteCount - 1;
            if (len < 0 || len > Remaining)
                throw new InvalidDataException($"Invalid Spine string length {len} (remaining {Remaining} bytes).");
            string s = Encoding.UTF8.GetString(_buf, _pos, len);
            _pos += len;
            return s;
        }
    }
}
