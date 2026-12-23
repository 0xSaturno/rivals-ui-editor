using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Codecs;

/// <summary>
/// Full Spine v4.0.45 JSON serializer (docs/02 §5 & docs/04 §8),
/// symmetric with SkelJsonCodec so .skel <-> .json conversion is lossless and round-trippable.
/// </summary>
public static class SkelJsonWriter
{
    public static string Write(RigDocument doc, bool indented = true, bool applyHiddenSlots = true)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = indented }))
        {
            w.WriteStartObject();
            WriteSkeletonHeader(w, doc.Header);
            WriteBones(w, doc.Bones);
            WriteSlots(w, doc, applyHiddenSlots);
            if (doc.IkConstraints.Count > 0) WriteIkConstraints(w, doc);
            if (doc.TransformConstraints.Count > 0) WriteTransformConstraints(w, doc);
            if (doc.PathConstraints.Count > 0) WritePathConstraints(w, doc);
            WriteSkins(w, doc);
            if (doc.Events.Count > 0) WriteEvents(w, doc);
            WriteAnimations(w, doc, applyHiddenSlots);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteSkeletonHeader(Utf8JsonWriter w, RigHeader h)
    {
        w.WriteStartObject("skeleton");
        w.WriteString("spine", string.IsNullOrWhiteSpace(h.Version) ? "4.0.45" : h.Version);
        if (h.X != 0) w.WriteNumber("x", h.X);
        if (h.Y != 0) w.WriteNumber("y", h.Y);
        if (h.Width != 0) w.WriteNumber("width", h.Width);
        if (h.Height != 0) w.WriteNumber("height", h.Height);
        if (h.Fps > 0 && MathF.Abs(h.Fps - 30f) > 0.01f) w.WriteNumber("fps", h.Fps);
        else w.WriteNumber("fps", 30f);
        if (!string.IsNullOrEmpty(h.ImagesPath)) w.WriteString("images", h.ImagesPath);
        if (!string.IsNullOrEmpty(h.AudioPath)) w.WriteString("audio", h.AudioPath);
        w.WriteEndObject();
    }

    private static void WriteBones(Utf8JsonWriter w, List<BoneData> bones)
    {
        w.WriteStartArray("bones");
        foreach (var b in bones)
        {
            w.WriteStartObject();
            w.WriteString("name", b.Name);
            if (b.ParentIndex >= 0 && b.ParentIndex < bones.Count)
                w.WriteString("parent", bones[b.ParentIndex].Name);
            if (b.Length != 0) w.WriteNumber("length", b.Length);
            if (b.X != 0) w.WriteNumber("x", b.X);
            if (b.Y != 0) w.WriteNumber("y", b.Y);
            if (b.Rotation != 0) w.WriteNumber("rotation", b.Rotation);
            if (b.ScaleX != 1f) w.WriteNumber("scaleX", b.ScaleX);
            if (b.ScaleY != 1f) w.WriteNumber("scaleY", b.ScaleY);
            if (b.ShearX != 0) w.WriteNumber("shearX", b.ShearX);
            if (b.ShearY != 0) w.WriteNumber("shearY", b.ShearY);
            if (b.TransformMode != TransformMode.Normal)
                w.WriteString("transform", TransformModeName(b.TransformMode));
            if (b.SkinRequired) w.WriteBoolean("skin", true);
            if (b.Color != Color4.DefaultBone) w.WriteString("color", FormatHexRgba(b.Color));
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteSlots(Utf8JsonWriter w, RigDocument doc, bool applyHiddenSlots)
    {
        w.WriteStartArray("slots");
        foreach (var s in doc.Slots)
        {
            bool hidden = applyHiddenSlots && s.IsHidden;
            var color = hidden ? new Color4(s.Color.R, s.Color.G, s.Color.B, 0f) : s.Color;
            w.WriteStartObject();
            w.WriteString("name", s.Name);
            w.WriteString("bone", doc.Bones[s.BoneIndex].Name);
            if (color != Color4.White) w.WriteString("color", FormatHexRgba(color));
            if (s.DarkColor.HasValue) w.WriteString("dark", FormatHexRgb(s.DarkColor.Value));
            if (!hidden && !string.IsNullOrEmpty(s.AttachmentName)) w.WriteString("attachment", s.AttachmentName);
            if (s.BlendMode != SlotBlendMode.Normal) w.WriteString("blend", BlendModeName(s.BlendMode));
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteIkConstraints(Utf8JsonWriter w, RigDocument doc)
    {
        w.WriteStartArray("ik");
        foreach (var ik in doc.IkConstraints)
        {
            w.WriteStartObject();
            w.WriteString("name", ik.Name);
            if (ik.Order != 0) w.WriteNumber("order", ik.Order);
            if (ik.SkinRequired) w.WriteBoolean("skin", true);
            w.WriteStartArray("bones");
            foreach (int bi in ik.BoneIndices) w.WriteStringValue(doc.Bones[bi].Name);
            w.WriteEndArray();
            w.WriteString("target", doc.Bones[ik.TargetBoneIndex].Name);
            if (ik.Mix != 1f) w.WriteNumber("mix", ik.Mix);
            if (ik.Softness != 0f) w.WriteNumber("softness", ik.Softness);
            if (ik.BendDirection < 0) w.WriteBoolean("bendPositive", false);
            if (ik.Compress) w.WriteBoolean("compress", true);
            if (ik.Stretch) w.WriteBoolean("stretch", true);
            if (ik.Uniform) w.WriteBoolean("uniform", true);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteTransformConstraints(Utf8JsonWriter w, RigDocument doc)
    {
        w.WriteStartArray("transform");
        foreach (var tc in doc.TransformConstraints)
        {
            w.WriteStartObject();
            w.WriteString("name", tc.Name);
            if (tc.Order != 0) w.WriteNumber("order", tc.Order);
            if (tc.SkinRequired) w.WriteBoolean("skin", true);
            w.WriteStartArray("bones");
            foreach (int bi in tc.BoneIndices) w.WriteStringValue(doc.Bones[bi].Name);
            w.WriteEndArray();
            w.WriteString("target", doc.Bones[tc.TargetBoneIndex].Name);
            if (tc.Local) w.WriteBoolean("local", true);
            if (tc.Relative) w.WriteBoolean("relative", true);
            if (tc.OffsetRotation != 0) w.WriteNumber("rotation", tc.OffsetRotation);
            if (tc.OffsetX != 0) w.WriteNumber("x", tc.OffsetX);
            if (tc.OffsetY != 0) w.WriteNumber("y", tc.OffsetY);
            if (tc.OffsetScaleX != 0) w.WriteNumber("scaleX", tc.OffsetScaleX);
            if (tc.OffsetScaleY != 0) w.WriteNumber("scaleY", tc.OffsetScaleY);
            if (tc.OffsetShearY != 0) w.WriteNumber("shearY", tc.OffsetShearY);
            if (tc.MixRotate != 1f) w.WriteNumber("mixRotate", tc.MixRotate);
            if (tc.MixX != 1f) w.WriteNumber("mixX", tc.MixX);
            if (tc.MixY != tc.MixX) w.WriteNumber("mixY", tc.MixY);
            if (tc.MixScaleX != 1f) w.WriteNumber("mixScaleX", tc.MixScaleX);
            if (tc.MixScaleY != tc.MixScaleX) w.WriteNumber("mixScaleY", tc.MixScaleY);
            if (tc.MixShearY != 1f) w.WriteNumber("mixShearY", tc.MixShearY);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WritePathConstraints(Utf8JsonWriter w, RigDocument doc)
    {
        w.WriteStartArray("path");
        foreach (var pc in doc.PathConstraints)
        {
            w.WriteStartObject();
            w.WriteString("name", pc.Name);
            if (pc.Order != 0) w.WriteNumber("order", pc.Order);
            if (pc.SkinRequired) w.WriteBoolean("skin", true);
            w.WriteStartArray("bones");
            foreach (int bi in pc.BoneIndices) w.WriteStringValue(doc.Bones[bi].Name);
            w.WriteEndArray();
            w.WriteString("target", doc.Slots[pc.TargetSlotIndex].Name);
            w.WriteString("positionMode", pc.PositionMode == PositionMode.Fixed ? "fixed" : "percent");
            w.WriteString("spacingMode", pc.SpacingMode.ToString().ToLowerInvariant());
            w.WriteString("rotateMode", pc.RotateMode switch
            {
                RotateMode.Chain => "chain",
                RotateMode.ChainScale => "chainScale",
                _ => "tangent"
            });
            if (pc.OffsetRotation != 0) w.WriteNumber("rotation", pc.OffsetRotation);
            if (pc.Position != 0) w.WriteNumber("position", pc.Position);
            if (pc.Spacing != 0) w.WriteNumber("spacing", pc.Spacing);
            if (pc.MixRotate != 1f) w.WriteNumber("mixRotate", pc.MixRotate);
            if (pc.MixX != 1f) w.WriteNumber("mixX", pc.MixX);
            if (pc.MixY != pc.MixX) w.WriteNumber("mixY", pc.MixY);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteSkins(Utf8JsonWriter w, RigDocument doc)
    {
        w.WriteStartArray("skins");
        foreach (var skin in doc.Skins)
        {
            w.WriteStartObject();
            w.WriteString("name", skin.Name);
            if (skin.BoneIndices.Count > 0)
            {
                w.WriteStartArray("bones");
                foreach (int bi in skin.BoneIndices) w.WriteStringValue(doc.Bones[bi].Name);
                w.WriteEndArray();
            }
            if (skin.IkConstraintIndices.Count > 0)
            {
                w.WriteStartArray("ik");
                foreach (int i in skin.IkConstraintIndices) w.WriteStringValue(doc.IkConstraints[i].Name);
                w.WriteEndArray();
            }
            if (skin.TransformConstraintIndices.Count > 0)
            {
                w.WriteStartArray("transform");
                foreach (int i in skin.TransformConstraintIndices) w.WriteStringValue(doc.TransformConstraints[i].Name);
                w.WriteEndArray();
            }
            if (skin.PathConstraintIndices.Count > 0)
            {
                w.WriteStartArray("path");
                foreach (int i in skin.PathConstraintIndices) w.WriteStringValue(doc.PathConstraints[i].Name);
                w.WriteEndArray();
            }

            if (skin.Attachments.Count > 0)
            {
                w.WriteStartObject("attachments");
                foreach (var kvSlot in skin.Attachments.OrderBy(k => k.Key))
                {
                    if (kvSlot.Key < 0 || kvSlot.Key >= doc.Slots.Count) continue;
                    w.WriteStartObject(doc.Slots[kvSlot.Key].Name);
                    foreach (var kvAtt in kvSlot.Value)
                    {
                        WriteAttachment(w, doc, kvAtt.Key, kvAtt.Value);
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    private static void WriteAttachment(Utf8JsonWriter w, RigDocument doc, string keyName, RigAttachment att)
    {
        w.WriteStartObject(keyName);
        if (att.Name != keyName) w.WriteString("name", att.Name);

        switch (att)
        {
            case RegionAttachment r:
                if (r.Path != r.Name) w.WriteString("path", r.Path);
                if (r.X != 0) w.WriteNumber("x", r.X);
                if (r.Y != 0) w.WriteNumber("y", r.Y);
                if (r.ScaleX != 1f) w.WriteNumber("scaleX", r.ScaleX);
                if (r.ScaleY != 1f) w.WriteNumber("scaleY", r.ScaleY);
                if (r.Rotation != 0) w.WriteNumber("rotation", r.Rotation);
                w.WriteNumber("width", r.Width);
                w.WriteNumber("height", r.Height);
                if (r.Color != Color4.White) w.WriteString("color", FormatHexRgba(r.Color));
                break;

            case MeshAttachment m when m.IsLinkedMesh:
                w.WriteString("type", "linkedmesh");
                if (m.Path != m.Name) w.WriteString("path", m.Path);
                if (!string.IsNullOrEmpty(m.ParentSkinName)) w.WriteString("skin", m.ParentSkinName);
                w.WriteString("parent", m.ParentMeshName ?? string.Empty);
                if (!m.InheritTimelines) w.WriteBoolean("timelines", false);
                if (m.Color != Color4.White) w.WriteString("color", FormatHexRgba(m.Color));
                if (m.Width != 0) w.WriteNumber("width", m.Width);
                if (m.Height != 0) w.WriteNumber("height", m.Height);
                break;

            case MeshAttachment m:
                w.WriteString("type", "mesh");
                if (m.Path != m.Name) w.WriteString("path", m.Path);
                WriteFloatArray(w, "uvs", m.RegionUVs);
                WriteUShortArray(w, "triangles", m.Triangles);
                WriteVertices(w, m.VertexData);
                w.WriteNumber("hull", m.HullLength);
                if (m.Edges != null && m.Edges.Length > 0) WriteUShortArray(w, "edges", m.Edges);
                if (m.Color != Color4.White) w.WriteString("color", FormatHexRgba(m.Color));
                if (m.Width != 0) w.WriteNumber("width", m.Width);
                if (m.Height != 0) w.WriteNumber("height", m.Height);
                break;

            case BoundingBoxAttachment bb:
                w.WriteString("type", "boundingbox");
                w.WriteNumber("vertexCount", bb.VertexData.WorldVerticesLength / 2);
                WriteVertices(w, bb.VertexData);
                w.WriteString("color", FormatHexRgba(bb.Color));
                break;

            case PathAttachment p:
                w.WriteString("type", "path");
                if (p.Closed) w.WriteBoolean("closed", true);
                if (!p.ConstantSpeed) w.WriteBoolean("constantSpeed", false);
                w.WriteNumber("vertexCount", p.VertexData.WorldVerticesLength / 2);
                WriteFloatArray(w, "lengths", p.Lengths);
                WriteVertices(w, p.VertexData);
                w.WriteString("color", FormatHexRgba(p.Color));
                break;

            case PointAttachment pt:
                w.WriteString("type", "point");
                if (pt.X != 0) w.WriteNumber("x", pt.X);
                if (pt.Y != 0) w.WriteNumber("y", pt.Y);
                if (pt.Rotation != 0) w.WriteNumber("rotation", pt.Rotation);
                w.WriteString("color", FormatHexRgba(pt.Color));
                break;

            case ClippingAttachment clip:
                w.WriteString("type", "clipping");
                if (clip.EndSlotIndex >= 0 && clip.EndSlotIndex < doc.Slots.Count)
                    w.WriteString("end", doc.Slots[clip.EndSlotIndex].Name);
                w.WriteNumber("vertexCount", clip.VertexData.WorldVerticesLength / 2);
                WriteVertices(w, clip.VertexData);
                w.WriteString("color", FormatHexRgba(clip.Color));
                break;
        }
        w.WriteEndObject();
    }

    private static void WriteVertices(Utf8JsonWriter w, VertexData vd)
    {
        w.WriteStartArray("vertices");
        if (!vd.IsWeighted)
        {
            foreach (float f in vd.Vertices) w.WriteNumberValue(f);
        }
        else
        {
            var bones = vd.Bones!;
            var verts = vd.Vertices;
            int bi = 0, vi = 0;
            int vCount = vd.WorldVerticesLength / 2;
            for (int v = 0; v < vCount && bi < bones.Length; v++)
            {
                int bc = bones[bi++];
                w.WriteNumberValue(bc);
                for (int k = 0; k < bc; k++)
                {
                    w.WriteNumberValue(bones[bi++]);
                    w.WriteNumberValue(verts[vi++]);
                    w.WriteNumberValue(verts[vi++]);
                    w.WriteNumberValue(verts[vi++]);
                }
            }
        }
        w.WriteEndArray();
    }

    private static void WriteEvents(Utf8JsonWriter w, RigDocument doc)
    {
        w.WriteStartObject("events");
        foreach (var ev in doc.Events)
        {
            w.WriteStartObject(ev.Name);
            if (ev.IntValue != 0) w.WriteNumber("int", ev.IntValue);
            if (ev.FloatValue != 0) w.WriteNumber("float", ev.FloatValue);
            if (!string.IsNullOrEmpty(ev.StringValue)) w.WriteString("string", ev.StringValue);
            if (!string.IsNullOrEmpty(ev.AudioPath))
            {
                w.WriteString("audio", ev.AudioPath);
                if (ev.Volume != 1f) w.WriteNumber("volume", ev.Volume);
                if (ev.Balance != 0f) w.WriteNumber("balance", ev.Balance);
            }
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    private static void WriteAnimations(Utf8JsonWriter w, RigDocument doc, bool applyHiddenSlots)
    {
        w.WriteStartObject("animations");
        foreach (var anim in doc.Animations)
        {
            w.WriteStartObject(anim.Name);

            // Slots
            var slotGroups = anim.Timelines
                .Where(t => (t is SlotAttachmentTimeline sat && !(applyHiddenSlots && sat.SlotIndex >= 0 && sat.SlotIndex < doc.Slots.Count && doc.Slots[sat.SlotIndex].IsHidden))
                         || t is SlotColorTimeline)
                .GroupBy(t => t is SlotAttachmentTimeline sat ? sat.SlotIndex : ((SlotColorTimeline)t).SlotIndex)
                .ToList();
            if (slotGroups.Count > 0)
            {
                w.WriteStartObject("slots");
                foreach (var grp in slotGroups)
                {
                    if (grp.Key < 0 || grp.Key >= doc.Slots.Count) continue;
                    w.WriteStartObject(doc.Slots[grp.Key].Name);
                    foreach (var tl in grp)
                    {
                        if (tl is SlotAttachmentTimeline sat)
                        {
                            w.WriteStartArray("attachment");
                            for (int f = 0; f < sat.Times.Length; f++)
                            {
                                w.WriteStartObject();
                                if (sat.Times[f] != 0) w.WriteNumber("time", sat.Times[f]);
                                if (sat.AttachmentNames[f] != null) w.WriteString("name", sat.AttachmentNames[f]);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                        }
                        else if (tl is SlotColorTimeline sct)
                        {
                            string prop = sct.Kind switch
                            {
                                SlotColorTimelineKind.Rgb => "rgb",
                                SlotColorTimelineKind.Rgba2 => "rgba2",
                                SlotColorTimelineKind.Rgb2 => "rgb2",
                                SlotColorTimelineKind.Alpha => "alpha",
                                _ => "rgba"
                            };
                            w.WriteStartArray(prop);
                            int ch = sct.ChannelCount;
                            for (int f = 0; f < sct.Times.Length; f++)
                            {
                                w.WriteStartObject();
                                if (sct.Times[f] != 0) w.WriteNumber("time", sct.Times[f]);
                                int b = f * ch;
                                switch (sct.Kind)
                                {
                                    case SlotColorTimelineKind.Rgba:
                                        w.WriteString("color", FormatHexRgba(new Color4(sct.Values[b], sct.Values[b + 1], sct.Values[b + 2], sct.Values[b + 3])));
                                        break;
                                    case SlotColorTimelineKind.Rgb:
                                        w.WriteString("color", FormatHexRgb(new Color4(sct.Values[b], sct.Values[b + 1], sct.Values[b + 2], 1f)));
                                        break;
                                    case SlotColorTimelineKind.Alpha:
                                        w.WriteNumber("value", sct.Values[b]);
                                        break;
                                    case SlotColorTimelineKind.Rgba2:
                                        w.WriteString("light", FormatHexRgba(new Color4(sct.Values[b], sct.Values[b + 1], sct.Values[b + 2], sct.Values[b + 3])));
                                        w.WriteString("dark", FormatHexRgb(new Color4(sct.Values[b + 4], sct.Values[b + 5], sct.Values[b + 6], 1f)));
                                        break;
                                    case SlotColorTimelineKind.Rgb2:
                                        w.WriteString("light", FormatHexRgb(new Color4(sct.Values[b], sct.Values[b + 1], sct.Values[b + 2], 1f)));
                                        w.WriteString("dark", FormatHexRgb(new Color4(sct.Values[b + 3], sct.Values[b + 4], sct.Values[b + 5], 1f)));
                                        break;
                                }
                                if (f < sct.Times.Length - 1)
                                    WriteJsonCurve(w, sct.CurveTypes[f], sct.Beziers[f]);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                        }
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }

            // Bones
            var boneGroups = anim.Timelines.OfType<BoneTimeline>().GroupBy(b => b.BoneIndex).ToList();
            if (boneGroups.Count > 0)
            {
                w.WriteStartObject("bones");
                foreach (var grp in boneGroups)
                {
                    if (grp.Key < 0 || grp.Key >= doc.Bones.Count) continue;
                    w.WriteStartObject(doc.Bones[grp.Key].Name);
                    foreach (var bt in grp)
                    {
                        string prop = bt.Kind switch
                        {
                            BoneTimelineKind.Rotate => "rotate",
                            BoneTimelineKind.Translate => "translate",
                            BoneTimelineKind.TranslateX => "translatex",
                            BoneTimelineKind.TranslateY => "translatey",
                            BoneTimelineKind.Scale => "scale",
                            BoneTimelineKind.ScaleX => "scalex",
                            BoneTimelineKind.ScaleY => "scaley",
                            BoneTimelineKind.Shear => "shear",
                            BoneTimelineKind.ShearX => "shearx",
                            BoneTimelineKind.ShearY => "sheary",
                            _ => "translate"
                        };
                        w.WriteStartArray(prop);
                        int ch = bt.ChannelCount;
                        for (int f = 0; f < bt.Times.Length; f++)
                        {
                            w.WriteStartObject();
                            if (bt.Times[f] != 0) w.WriteNumber("time", bt.Times[f]);
                            if (ch == 1)
                            {
                                w.WriteNumber("value", bt.Values[f]);
                            }
                            else
                            {
                                float x = bt.Values[f * 2];
                                float y = bt.Values[f * 2 + 1];
                                float def = bt.Kind == BoneTimelineKind.Scale ? 1f : 0f;
                                if (x != def) w.WriteNumber("x", x);
                                if (y != def) w.WriteNumber("y", y);
                            }
                            if (f < bt.Times.Length - 1)
                                WriteJsonCurve(w, bt.CurveTypes[f], bt.Beziers[f]);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }

            // IK / Transform / Path constraint timelines
            var iks = anim.Timelines.OfType<IkConstraintTimeline>().ToList();
            if (iks.Count > 0)
            {
                w.WriteStartObject("ik");
                foreach (var ik in iks)
                {
                    w.WriteStartArray(doc.IkConstraints[ik.IkConstraintIndex].Name);
                    for (int f = 0; f < ik.Times.Length; f++)
                    {
                        w.WriteStartObject();
                        if (ik.Times[f] != 0) w.WriteNumber("time", ik.Times[f]);
                        if (ik.Mix[f] != 1f) w.WriteNumber("mix", ik.Mix[f]);
                        if (ik.Softness[f] != 0f) w.WriteNumber("softness", ik.Softness[f]);
                        if (ik.BendDirection[f] < 0) w.WriteBoolean("bendPositive", false);
                        if (ik.Compress[f]) w.WriteBoolean("compress", true);
                        if (ik.Stretch[f]) w.WriteBoolean("stretch", true);
                        if (f < ik.Times.Length - 1) WriteJsonCurve(w, ik.CurveTypes[f], ik.Beziers[f]);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }

            var tcs = anim.Timelines.OfType<TransformConstraintTimeline>().ToList();
            if (tcs.Count > 0)
            {
                w.WriteStartObject("transform");
                foreach (var tc in tcs)
                {
                    w.WriteStartArray(doc.TransformConstraints[tc.TransformConstraintIndex].Name);
                    for (int f = 0; f < tc.Times.Length; f++)
                    {
                        w.WriteStartObject();
                        if (tc.Times[f] != 0) w.WriteNumber("time", tc.Times[f]);
                        int b = f * 6;
                        w.WriteNumber("mixRotate", tc.Values[b]);
                        w.WriteNumber("mixX", tc.Values[b + 1]);
                        w.WriteNumber("mixY", tc.Values[b + 2]);
                        w.WriteNumber("mixScaleX", tc.Values[b + 3]);
                        w.WriteNumber("mixScaleY", tc.Values[b + 4]);
                        w.WriteNumber("mixShearY", tc.Values[b + 5]);
                        if (f < tc.Times.Length - 1) WriteJsonCurve(w, tc.CurveTypes[f], tc.Beziers[f]);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            }

            var pathGroups = anim.Timelines.OfType<PathConstraintTimeline>().GroupBy(p => p.PathConstraintIndex).ToList();
            if (pathGroups.Count > 0)
            {
                w.WriteStartObject("path");
                foreach (var grp in pathGroups)
                {
                    w.WriteStartObject(doc.PathConstraints[grp.Key].Name);
                    foreach (var pt in grp)
                    {
                        w.WriteStartArray(pt.Kind switch
                        {
                            PathTimelineKind.Position => "position",
                            PathTimelineKind.Spacing => "spacing",
                            _ => "mix"
                        });
                        for (int f = 0; f < pt.Times.Length; f++)
                        {
                            w.WriteStartObject();
                            if (pt.Times[f] != 0) w.WriteNumber("time", pt.Times[f]);
                            if (pt.Kind == PathTimelineKind.Mix)
                            {
                                w.WriteNumber("mixRotate", pt.Values[f * 3]);
                                w.WriteNumber("mixX", pt.Values[f * 3 + 1]);
                                w.WriteNumber("mixY", pt.Values[f * 3 + 2]);
                            }
                            else
                            {
                                w.WriteNumber("value", pt.Values[f]);
                            }
                            if (f < pt.Times.Length - 1) WriteJsonCurve(w, pt.CurveTypes[f], pt.Beziers[f]);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }

            // Deform timelines
            var deforms = anim.Timelines.OfType<DeformTimeline>().GroupBy(d => d.SkinIndex).ToList();
            if (deforms.Count > 0)
            {
                w.WriteStartObject("attachments");
                foreach (var skinGrp in deforms)
                {
                    if (skinGrp.Key < 0 || skinGrp.Key >= doc.Skins.Count) continue;
                    w.WriteStartObject(doc.Skins[skinGrp.Key].Name);
                    foreach (var slotGrp in skinGrp.GroupBy(d => d.SlotIndex))
                    {
                        if (slotGrp.Key < 0 || slotGrp.Key >= doc.Slots.Count) continue;
                        w.WriteStartObject(doc.Slots[slotGrp.Key].Name);
                        foreach (var dt in slotGrp)
                        {
                            w.WriteStartObject(dt.AttachmentName);
                            w.WriteStartArray("deform");
                            var setupVerts = dt.Attachment != null && !dt.Attachment.VertexData.IsWeighted
                                ? dt.Attachment.VertexData.Vertices
                                : null;
                            for (int f = 0; f < dt.Times.Length; f++)
                            {
                                w.WriteStartObject();
                                if (dt.Times[f] != 0) w.WriteNumber("time", dt.Times[f]);
                                var fv = dt.FrameVertices[f];
                                if (fv.Length > 0)
                                {
                                    w.WriteStartArray("vertices");
                                    for (int i = 0; i < fv.Length; i++)
                                    {
                                        float delta = setupVerts != null && i < setupVerts.Length ? fv[i] - setupVerts[i] : fv[i];
                                        w.WriteNumberValue(delta);
                                    }
                                    w.WriteEndArray();
                                }
                                if (f < dt.Times.Length - 1 && dt.Beziers[f] is { } db)
                                    WriteJsonCurve(w, dt.CurveTypes[f], new[] { db });
                                else if (f < dt.Times.Length - 1)
                                    WriteJsonCurve(w, dt.CurveTypes[f], null);
                                w.WriteEndObject();
                            }
                            w.WriteEndArray();
                            w.WriteEndObject();
                        }
                        w.WriteEndObject();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndObject();
            }

            // Draw Order
            var dot = anim.Timelines.OfType<DrawOrderTimeline>().FirstOrDefault();
            if (dot != null && dot.Keys.Count > 0)
            {
                w.WriteStartArray("drawOrder");
                foreach (var k in dot.Keys)
                {
                    w.WriteStartObject();
                    if (k.Time != 0) w.WriteNumber("time", k.Time);
                    var offsets = k.RawOffsets.Count > 0 || k.DrawOrder == null
                        ? k.RawOffsets
                        : SkelBinaryWriter.ComputeDrawOrderOffsets(k.DrawOrder);
                    if (offsets.Count > 0)
                    {
                        w.WriteStartArray("offsets");
                        foreach (var (si, amt) in offsets)
                        {
                            w.WriteStartObject();
                            w.WriteString("slot", doc.Slots[si].Name);
                            w.WriteNumber("offset", amt);
                            w.WriteEndObject();
                        }
                        w.WriteEndArray();
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            // Events
            var et = anim.Timelines.OfType<EventTimeline>().FirstOrDefault();
            if (et != null && et.Keys.Count > 0)
            {
                w.WriteStartArray("events");
                foreach (var k in et.Keys)
                {
                    w.WriteStartObject();
                    if (k.Time != 0) w.WriteNumber("time", k.Time);
                    var ev = doc.Events[k.EventIndex];
                    w.WriteString("name", ev.Name);
                    if (k.IntValue != ev.IntValue) w.WriteNumber("int", k.IntValue);
                    if (k.FloatValue != ev.FloatValue) w.WriteNumber("float", k.FloatValue);
                    if (k.HasCustomString) w.WriteString("string", k.StringValue);
                    if (!string.IsNullOrEmpty(ev.AudioPath))
                    {
                        w.WriteNumber("volume", k.Volume);
                        w.WriteNumber("balance", k.Balance);
                    }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    private static void WriteJsonCurve(Utf8JsonWriter w, CurveType ct, BezierHandles[]? bez)
    {
        if (ct == CurveType.Stepped)
        {
            w.WriteString("curve", "stepped");
        }
        else if (ct == CurveType.Bezier && bez != null && bez.Length > 0)
        {
            w.WriteStartArray("curve");
            foreach (var h in bez)
            {
                w.WriteNumberValue(h.Cx1);
                w.WriteNumberValue(h.Cy1);
                w.WriteNumberValue(h.Cx2);
                w.WriteNumberValue(h.Cy2);
            }
            w.WriteEndArray();
        }
    }

    private static void WriteFloatArray(Utf8JsonWriter w, string name, float[] arr)
    {
        w.WriteStartArray(name);
        foreach (float f in arr) w.WriteNumberValue(f);
        w.WriteEndArray();
    }

    private static void WriteUShortArray(Utf8JsonWriter w, string name, ushort[] arr)
    {
        w.WriteStartArray(name);
        foreach (ushort v in arr) w.WriteNumberValue(v);
        w.WriteEndArray();
    }

    private static string FormatHexRgba(Color4 c)
    {
        int r = Math.Clamp((int)MathF.Round(c.R * 255f), 0, 255);
        int g = Math.Clamp((int)MathF.Round(c.G * 255f), 0, 255);
        int b = Math.Clamp((int)MathF.Round(c.B * 255f), 0, 255);
        int a = Math.Clamp((int)MathF.Round(c.A * 255f), 0, 255);
        return $"{r:x2}{g:x2}{b:x2}{a:x2}";
    }

    private static string FormatHexRgb(Color4 c)
    {
        int r = Math.Clamp((int)MathF.Round(c.R * 255f), 0, 255);
        int g = Math.Clamp((int)MathF.Round(c.G * 255f), 0, 255);
        int b = Math.Clamp((int)MathF.Round(c.B * 255f), 0, 255);
        return $"{r:x2}{g:x2}{b:x2}";
    }

    private static string TransformModeName(TransformMode m) => m switch
    {
        TransformMode.OnlyTranslation => "onlyTranslation",
        TransformMode.NoRotationOrReflection => "noRotationOrReflection",
        TransformMode.NoScale => "noScale",
        TransformMode.NoScaleOrReflection => "noScaleOrReflection",
        _ => "normal"
    };

    private static string BlendModeName(SlotBlendMode m) => m switch
    {
        SlotBlendMode.Additive => "additive",
        SlotBlendMode.Multiply => "multiply",
        SlotBlendMode.Screen => "screen",
        _ => "normal"
    };
}
