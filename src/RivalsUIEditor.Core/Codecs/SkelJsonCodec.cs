using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Codecs;

/// <summary>
/// Dispatches between v4.0 Binary (.skel) and v4.0 JSON (.json) codecs based on
/// payload inspection, UE SkeletonDataFormat (S11.5+), and/or legacy skeletonDataFileName extension (docs/01 §2.3).
/// </summary>
public static class SkelCodecDispatcher
{
    public static bool IsJsonPayload(byte[] rawData, string? skeletonDataFileName = null, string? skeletonDataFormat = null)
    {
        if (rawData == null || rawData.Length == 0) return false;
        int i = 0;
        // Skip optional UTF-8 BOM
        if (rawData.Length >= 3 && rawData[0] == 0xEF && rawData[1] == 0xBB && rawData[2] == 0xBF)
            i = 3;
        while (i < rawData.Length && (rawData[i] == (byte)' ' || rawData[i] == (byte)'\t' || rawData[i] == (byte)'\r' || rawData[i] == (byte)'\n'))
            i++;
        // A binary skeleton starts with a hash, so its first byte can be '{' by chance: look at what follows too.
        if (i < rawData.Length && rawData[i] == (byte)'{')
        {
            do i++;
            while (i < rawData.Length && (rawData[i] == (byte)' ' || rawData[i] == (byte)'\t' || rawData[i] == (byte)'\r' || rawData[i] == (byte)'\n'));
            if (i < rawData.Length && (rawData[i] == (byte)'"' || rawData[i] == (byte)'}'))
                return true;
        }
        if (!string.IsNullOrEmpty(skeletonDataFormat))
        {
            if (skeletonDataFormat.EndsWith("Json", StringComparison.OrdinalIgnoreCase))
                return true;
            if (skeletonDataFormat.EndsWith("Binary", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (!string.IsNullOrEmpty(skeletonDataFileName) &&
            skeletonDataFileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public static RigDocument Read(byte[] rawData, string? skeletonDataFileName = null, float scale = 1f, string? skeletonDataFormat = null)
    {
        if (IsJsonPayload(rawData, skeletonDataFileName, skeletonDataFormat))
        {
            string json = Encoding.UTF8.GetString(rawData);
            if (json.Length > 0 && json[0] == '\uFEFF') json = json[1..];
            var doc = SkelJsonCodec.Read(json, scale);
            doc.ParsedBinaryByteCount = rawData.Length;
            doc.TrailingBinaryByteCount = 0;
            return doc;
        }
        return SkelBinaryCodec.Read(rawData, scale);
    }
}

/// <summary>
/// Full v4.0 JSON skeletal format reader (docs/02 §5).
/// Supports Marvel Rivals SpineSkeletonDataAsset packages whose rawData contains JSON text.
/// </summary>
public static class SkelJsonCodec
{
    public static RigDocument Read(string jsonText, float scale = 1f)
    {
        using var jdoc = JsonDocument.Parse(jsonText);
        var root = jdoc.RootElement;
        var doc = new RigDocument();
        int nextAttachmentId = 1;

        var boneIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var slotIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var ikIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var tcIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var pcIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var eventIndexMap = new Dictionary<string, int>(StringComparer.Ordinal);

        // 1. Header ("skeleton")
        if (root.TryGetProperty("skeleton", out var skel))
        {
            doc.Header.Version = GetString(skel, "spine") ?? "4.0.0";
            doc.Header.X = GetFloat(skel, "x", 0f);
            doc.Header.Y = GetFloat(skel, "y", 0f);
            doc.Header.Width = GetFloat(skel, "width", 0f);
            doc.Header.Height = GetFloat(skel, "height", 0f);
            doc.Header.Fps = GetFloat(skel, "fps", 30f);
            doc.Header.ImagesPath = GetString(skel, "images");
            doc.Header.AudioPath = GetString(skel, "audio");
            doc.Header.Nonessential = true;
        }

        // 2. Bones
        if (root.TryGetProperty("bones", out var bonesArr) && bonesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in bonesArr.EnumerateArray())
            {
                string name = GetString(b, "name") ?? string.Empty;
                string? parentName = GetString(b, "parent");
                int parentIdx = parentName != null && boneIndexMap.TryGetValue(parentName, out int pi) ? pi : -1;

                var bone = new BoneData
                {
                    Index = doc.Bones.Count,
                    Name = name,
                    ParentIndex = parentIdx,
                    Length = GetFloat(b, "length", 0f) * scale,
                    X = GetFloat(b, "x", 0f) * scale,
                    Y = GetFloat(b, "y", 0f) * scale,
                    Rotation = GetFloat(b, "rotation", 0f),
                    ScaleX = GetFloat(b, "scaleX", 1f),
                    ScaleY = GetFloat(b, "scaleY", 1f),
                    ShearX = GetFloat(b, "shearX", 0f),
                    ShearY = GetFloat(b, "shearY", 0f),
                    TransformMode = ParseTransformMode(GetString(b, "transform")),
                    SkinRequired = GetBool(b, "skin", false),
                    Color = ParseHexRgba(GetString(b, "color"), Color4.DefaultBone)
                };
                boneIndexMap[name] = bone.Index;
                doc.Bones.Add(bone);
            }
        }

        // 3. Slots
        if (root.TryGetProperty("slots", out var slotsArr) && slotsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in slotsArr.EnumerateArray())
            {
                string name = GetString(s, "name") ?? string.Empty;
                string boneName = GetString(s, "bone") ?? string.Empty;
                int boneIdx = boneIndexMap.TryGetValue(boneName, out int bi) ? bi : 0;
                string? darkHex = GetString(s, "dark");

                var slot = new SlotData
                {
                    Index = doc.Slots.Count,
                    Name = name,
                    BoneIndex = boneIdx,
                    Color = ParseHexRgba(GetString(s, "color"), Color4.White),
                    DarkColor = string.IsNullOrEmpty(darkHex) ? null : ParseHexRgb(darkHex),
                    AttachmentName = GetString(s, "attachment"),
                    BlendMode = ParseBlendMode(GetString(s, "blend"))
                };
                slotIndexMap[name] = slot.Index;
                doc.Slots.Add(slot);
            }
        }

        // 4. IK Constraints
        if (root.TryGetProperty("ik", out var ikArr) && ikArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ikArr.EnumerateArray())
            {
                var ik = new IkConstraintData
                {
                    Index = doc.IkConstraints.Count,
                    Name = GetString(item, "name") ?? string.Empty,
                    Order = GetInt(item, "order", 0),
                    SkinRequired = GetBool(item, "skin", false),
                    TargetBoneIndex = boneIndexMap.GetValueOrDefault(GetString(item, "target") ?? "", 0),
                    Mix = GetFloat(item, "mix", 1f),
                    Softness = GetFloat(item, "softness", 0f) * scale,
                    BendDirection = (sbyte)(GetBool(item, "bendPositive", true) ? 1 : -1),
                    Compress = GetBool(item, "compress", false),
                    Stretch = GetBool(item, "stretch", false),
                    Uniform = GetBool(item, "uniform", false)
                };
                if (item.TryGetProperty("bones", out var bList) && bList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var bn in bList.EnumerateArray())
                        if (bn.GetString() is string s && boneIndexMap.TryGetValue(s, out int bi))
                            ik.BoneIndices.Add(bi);
                }
                ikIndexMap[ik.Name] = ik.Index;
                doc.IkConstraints.Add(ik);
            }
        }

        // 5. Transform Constraints
        if (root.TryGetProperty("transform", out var tcArr) && tcArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in tcArr.EnumerateArray())
            {
                var tc = new TransformConstraintData
                {
                    Index = doc.TransformConstraints.Count,
                    Name = GetString(item, "name") ?? string.Empty,
                    Order = GetInt(item, "order", 0),
                    SkinRequired = GetBool(item, "skin", false),
                    TargetBoneIndex = boneIndexMap.GetValueOrDefault(GetString(item, "target") ?? "", 0),
                    Local = GetBool(item, "local", false),
                    Relative = GetBool(item, "relative", false),
                    OffsetRotation = GetFloat(item, "rotation", 0f),
                    OffsetX = GetFloat(item, "x", 0f) * scale,
                    OffsetY = GetFloat(item, "y", 0f) * scale,
                    OffsetScaleX = GetFloat(item, "scaleX", 0f),
                    OffsetScaleY = GetFloat(item, "scaleY", 0f),
                    OffsetShearY = GetFloat(item, "shearY", 0f),
                    MixRotate = GetFloat(item, "mixRotate", GetFloat(item, "rotateMix", 1f)),
                    MixX = GetFloat(item, "mixX", GetFloat(item, "translateMix", 1f)),
                    MixY = GetFloat(item, "mixY", GetFloat(item, "mixX", GetFloat(item, "translateMix", 1f))),
                    MixScaleX = GetFloat(item, "mixScaleX", GetFloat(item, "scaleMix", 1f)),
                    MixScaleY = GetFloat(item, "mixScaleY", GetFloat(item, "mixScaleX", GetFloat(item, "scaleMix", 1f))),
                    MixShearY = GetFloat(item, "mixShearY", GetFloat(item, "shearMix", 1f))
                };
                if (item.TryGetProperty("bones", out var bList) && bList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var bn in bList.EnumerateArray())
                        if (bn.GetString() is string s && boneIndexMap.TryGetValue(s, out int bi))
                            tc.BoneIndices.Add(bi);
                }
                tcIndexMap[tc.Name] = tc.Index;
                doc.TransformConstraints.Add(tc);
            }
        }

        // 6. Path Constraints
        if (root.TryGetProperty("path", out var pcArr) && pcArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pcArr.EnumerateArray())
            {
                var posMode = ParsePositionMode(GetString(item, "positionMode"));
                var spcMode = ParseSpacingMode(GetString(item, "spacingMode"));
                float pos = GetFloat(item, "position", 0f);
                if (posMode == PositionMode.Fixed) pos *= scale;
                float spc = GetFloat(item, "spacing", 0f);
                if (spcMode is SpacingMode.Length or SpacingMode.Fixed) spc *= scale;

                var pc = new PathConstraintData
                {
                    Index = doc.PathConstraints.Count,
                    Name = GetString(item, "name") ?? string.Empty,
                    Order = GetInt(item, "order", 0),
                    SkinRequired = GetBool(item, "skin", false),
                    TargetSlotIndex = slotIndexMap.GetValueOrDefault(GetString(item, "target") ?? "", 0),
                    PositionMode = posMode,
                    SpacingMode = spcMode,
                    RotateMode = ParseRotateMode(GetString(item, "rotateMode")),
                    OffsetRotation = GetFloat(item, "rotation", 0f),
                    Position = pos,
                    Spacing = spc,
                    MixRotate = GetFloat(item, "mixRotate", GetFloat(item, "rotateMix", 1f)),
                    MixX = GetFloat(item, "mixX", GetFloat(item, "translateMix", 1f)),
                    MixY = GetFloat(item, "mixY", GetFloat(item, "mixX", GetFloat(item, "translateMix", 1f)))
                };
                if (item.TryGetProperty("bones", out var bList) && bList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var bn in bList.EnumerateArray())
                        if (bn.GetString() is string s && boneIndexMap.TryGetValue(s, out int bi))
                            pc.BoneIndices.Add(bi);
                }
                pcIndexMap[pc.Name] = pc.Index;
                doc.PathConstraints.Add(pc);
            }
        }

        // 7. Skins (v4.0 array OR v3.8 object fallback)
        var deferredLinkedMeshes = new List<(MeshAttachment Mesh, string? SkinName, int SlotIndex, string ParentName)>();

        void ReadSkinAttachments(SkinData skin, JsonElement attMap)
        {
            if (attMap.ValueKind != JsonValueKind.Object) return;
            foreach (var slotProp in attMap.EnumerateObject())
            {
                if (!slotIndexMap.TryGetValue(slotProp.Name, out int slotIdx)) continue;
                if (slotProp.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var entryProp in slotProp.Value.EnumerateObject())
                {
                    var att = ReadAttachment(entryProp.Name, entryProp.Value, slotIdx);
                    if (att != null)
                        skin.SetAttachment(slotIdx, entryProp.Name, att);
                }
            }
        }

        VertexData ReadVertices(JsonElement el, int verticesLength)
        {
            if (!el.TryGetProperty("vertices", out var vertsEl) || vertsEl.ValueKind != JsonValueKind.Array)
                return new VertexData { WorldVerticesLength = verticesLength };

            var raw = ReadFloatArray(vertsEl);
            if (raw.Length == verticesLength)
            {
                if (scale != 1f)
                    for (int i = 0; i < raw.Length; i++) raw[i] *= scale;
                return new VertexData { WorldVerticesLength = verticesLength, Bones = null, Vertices = raw };
            }

            var bones = new List<int>(verticesLength * 2);
            var weights = new List<float>(verticesLength * 3);
            for (int i = 0; i < raw.Length;)
            {
                int bc = (int)raw[i++];
                bones.Add(bc);
                int nn = i + bc * 4;
                for (; i < nn && i + 3 < raw.Length; i += 4)
                {
                    bones.Add((int)raw[i]);
                    weights.Add(raw[i + 1] * scale);
                    weights.Add(raw[i + 2] * scale);
                    weights.Add(raw[i + 3]);
                }
            }
            return new VertexData { WorldVerticesLength = verticesLength, Bones = bones.ToArray(), Vertices = weights.ToArray() };
        }

        RigAttachment? ReadAttachment(string keyName, JsonElement map, int slotIdx)
        {
            string name = GetString(map, "name") ?? keyName;
            string typeStr = GetString(map, "type") ?? "region";
            switch (typeStr)
            {
                case "region":
                    return new RegionAttachment
                    {
                        Name = name,
                        Path = GetString(map, "path") ?? name,
                        X = GetFloat(map, "x", 0f) * scale,
                        Y = GetFloat(map, "y", 0f) * scale,
                        ScaleX = GetFloat(map, "scaleX", 1f),
                        ScaleY = GetFloat(map, "scaleY", 1f),
                        Rotation = GetFloat(map, "rotation", 0f),
                        Width = GetFloat(map, "width", 32f) * scale,
                        Height = GetFloat(map, "height", 32f) * scale,
                        Color = ParseHexRgba(GetString(map, "color"), Color4.White)
                    };
                case "boundingbox":
                {
                    int vc = GetInt(map, "vertexCount", 0);
                    return new BoundingBoxAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        VertexData = ReadVertices(map, vc * 2),
                        Color = ParseHexRgba(GetString(map, "color"), new Color4(0.38f, 0.94f, 0f, 1f))
                    };
                }
                case "mesh":
                {
                    var uvs = map.TryGetProperty("uvs", out var uEl) ? ReadFloatArray(uEl) : Array.Empty<float>();
                    var tris = map.TryGetProperty("triangles", out var tEl) ? ReadUShortArray(tEl) : Array.Empty<ushort>();
                    var edges = map.TryGetProperty("edges", out var eEl) ? ReadUShortArray(eEl) : null;
                    return new MeshAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        Path = GetString(map, "path") ?? name,
                        Color = ParseHexRgba(GetString(map, "color"), Color4.White),
                        RegionUVs = uvs,
                        Triangles = tris,
                        VertexData = ReadVertices(map, uvs.Length),
                        HullLength = GetInt(map, "hull", 0),
                        Edges = edges,
                        Width = GetFloat(map, "width", 0f) * scale,
                        Height = GetFloat(map, "height", 0f) * scale
                    };
                }
                case "linkedmesh":
                {
                    string? parentSkin = GetString(map, "skin");
                    string parentName = GetString(map, "parent") ?? string.Empty;
                    bool inheritTimelines = GetBool(map, "timelines", true);
                    var mesh = new MeshAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        Path = GetString(map, "path") ?? name,
                        Color = ParseHexRgba(GetString(map, "color"), Color4.White),
                        IsLinkedMesh = true,
                        ParentSkinName = parentSkin,
                        ParentMeshName = parentName,
                        InheritTimelines = inheritTimelines,
                        Width = GetFloat(map, "width", 0f) * scale,
                        Height = GetFloat(map, "height", 0f) * scale
                    };
                    deferredLinkedMeshes.Add((mesh, parentSkin, slotIdx, parentName));
                    return mesh;
                }
                case "path":
                {
                    int vc = GetInt(map, "vertexCount", 0);
                    var lengths = map.TryGetProperty("lengths", out var lEl) ? ReadFloatArray(lEl) : Array.Empty<float>();
                    if (scale != 1f) for (int i = 0; i < lengths.Length; i++) lengths[i] *= scale;
                    return new PathAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        Closed = GetBool(map, "closed", false),
                        ConstantSpeed = GetBool(map, "constantSpeed", true),
                        VertexData = ReadVertices(map, vc * 2),
                        Lengths = lengths,
                        Color = ParseHexRgba(GetString(map, "color"), new Color4(1f, 0.5f, 0f, 1f))
                    };
                }
                case "point":
                    return new PointAttachment
                    {
                        Name = name,
                        X = GetFloat(map, "x", 0f) * scale,
                        Y = GetFloat(map, "y", 0f) * scale,
                        Rotation = GetFloat(map, "rotation", 0f),
                        Color = ParseHexRgba(GetString(map, "color"), new Color4(0.945f, 0.945f, 0f, 1f))
                    };
                case "clipping":
                {
                    int vc = GetInt(map, "vertexCount", 0);
                    string? endSlotName = GetString(map, "end");
                    int endSlotIdx = !string.IsNullOrEmpty(endSlotName) && slotIndexMap.TryGetValue(endSlotName, out int esi) ? esi : -1;
                    return new ClippingAttachment
                    {
                        Id = nextAttachmentId++,
                        Name = name,
                        EndSlotIndex = endSlotIdx,
                        VertexData = ReadVertices(map, vc * 2),
                        Color = ParseHexRgba(GetString(map, "color"), new Color4(0.2275f, 0.2275f, 0.8078f, 1f))
                    };
                }
                default:
                    return null;
            }
        }

        if (root.TryGetProperty("skins", out var skinsEl))
        {
            if (skinsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var sEl in skinsEl.EnumerateArray())
                {
                    var skin = new SkinData { Name = GetString(sEl, "name") ?? "default" };
                    if (sEl.TryGetProperty("bones", out var sb) && sb.ValueKind == JsonValueKind.Array)
                        foreach (var bn in sb.EnumerateArray())
                            if (bn.GetString() is string s && boneIndexMap.TryGetValue(s, out int bi)) skin.BoneIndices.Add(bi);
                    if (sEl.TryGetProperty("ik", out var si) && si.ValueKind == JsonValueKind.Array)
                        foreach (var n in si.EnumerateArray())
                            if (n.GetString() is string s && ikIndexMap.TryGetValue(s, out int idx)) skin.IkConstraintIndices.Add(idx);
                    if (sEl.TryGetProperty("transform", out var st) && st.ValueKind == JsonValueKind.Array)
                        foreach (var n in st.EnumerateArray())
                            if (n.GetString() is string s && tcIndexMap.TryGetValue(s, out int idx)) skin.TransformConstraintIndices.Add(idx);
                    if (sEl.TryGetProperty("path", out var sp) && sp.ValueKind == JsonValueKind.Array)
                        foreach (var n in sp.EnumerateArray())
                            if (n.GetString() is string s && pcIndexMap.TryGetValue(s, out int idx)) skin.PathConstraintIndices.Add(idx);
                    if (sEl.TryGetProperty("attachments", out var atts))
                        ReadSkinAttachments(skin, atts);

                    doc.Skins.Add(skin);
                    if (skin.Name == "default") doc.DefaultSkin = skin;
                }
            }
            else if (skinsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var sProp in skinsEl.EnumerateObject())
                {
                    var skin = new SkinData { Name = sProp.Name };
                    ReadSkinAttachments(skin, sProp.Value);
                    doc.Skins.Add(skin);
                    if (skin.Name == "default") doc.DefaultSkin = skin;
                }
            }
        }

        foreach (var (mesh, skinName, slotIdx, parentName) in deferredLinkedMeshes)
        {
            var targetSkin = string.IsNullOrEmpty(skinName) ? doc.DefaultSkin : doc.FindSkin(skinName);
            if (targetSkin?.GetAttachment(slotIdx, parentName) is MeshAttachment parent)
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

        // 8. Events
        if (root.TryGetProperty("events", out var eventsEl) && eventsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var evProp in eventsEl.EnumerateObject())
            {
                var ev = new EventData
                {
                    Name = evProp.Name,
                    IntValue = GetInt(evProp.Value, "int", 0),
                    FloatValue = GetFloat(evProp.Value, "float", 0f),
                    StringValue = GetString(evProp.Value, "string") ?? string.Empty,
                    AudioPath = GetString(evProp.Value, "audio"),
                    Volume = GetFloat(evProp.Value, "volume", 1f),
                    Balance = GetFloat(evProp.Value, "balance", 0f)
                };
                eventIndexMap[ev.Name] = doc.Events.Count;
                doc.Events.Add(ev);
            }
        }

        // 9. Animations
        if (root.TryGetProperty("animations", out var animsEl) && animsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var animProp in animsEl.EnumerateObject())
            {
                var anim = ReadAnimation(animProp.Name, animProp.Value, doc, boneIndexMap, slotIndexMap, ikIndexMap, tcIndexMap, pcIndexMap, eventIndexMap, scale);
                doc.Animations.Add(anim);
            }
        }

        return doc;
    }

    private static AnimationData ReadAnimation(
        string name,
        JsonElement map,
        RigDocument doc,
        Dictionary<string, int> boneIndexMap,
        Dictionary<string, int> slotIndexMap,
        Dictionary<string, int> ikIndexMap,
        Dictionary<string, int> tcIndexMap,
        Dictionary<string, int> pcIndexMap,
        Dictionary<string, int> eventIndexMap,
        float scale)
    {
        var anim = new AnimationData { Name = name };

        // Slot timelines
        if (map.TryGetProperty("slots", out var slotsEl) && slotsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var sProp in slotsEl.EnumerateObject())
            {
                if (!slotIndexMap.TryGetValue(sProp.Name, out int slotIdx)) continue;
                foreach (var tlProp in sProp.Value.EnumerateObject())
                {
                    if (tlProp.Value.ValueKind != JsonValueKind.Array) continue;
                    int count = tlProp.Value.GetArrayLength();
                    if (count == 0) continue;

                    if (tlProp.Name == "attachment")
                    {
                        var tl = new SlotAttachmentTimeline
                        {
                            SlotIndex = slotIdx,
                            Times = new float[count],
                            AttachmentNames = new string?[count]
                        };
                        int f = 0;
                        foreach (var kf in tlProp.Value.EnumerateArray())
                        {
                            tl.Times[f] = GetFloat(kf, "time", 0f);
                            tl.AttachmentNames[f] = GetString(kf, "name");
                            f++;
                        }
                        anim.Timelines.Add(tl);
                    }
                    else if (tlProp.Name is "rgba" or "rgb" or "rgba2" or "rgb2" or "alpha" or "color" or "twoColor")
                    {
                        var (kind, ch) = tlProp.Name switch
                        {
                            "rgba" or "color" => (SlotColorTimelineKind.Rgba, 4),
                            "rgb" => (SlotColorTimelineKind.Rgb, 3),
                            "rgba2" or "twoColor" => (SlotColorTimelineKind.Rgba2, 7),
                            "rgb2" => (SlotColorTimelineKind.Rgb2, 6),
                            "alpha" => (SlotColorTimelineKind.Alpha, 1),
                            _ => (SlotColorTimelineKind.Rgba, 4)
                        };
                        var tl = new SlotColorTimeline
                        {
                            SlotIndex = slotIdx,
                            Kind = kind,
                            ChannelCount = ch,
                            Times = new float[count],
                            Values = new float[count * ch],
                            CurveTypes = new CurveType[Math.Max(0, count - 1)],
                            Beziers = new BezierHandles[]?[Math.Max(0, count - 1)]
                        };
                        int f = 0;
                        foreach (var kf in tlProp.Value.EnumerateArray())
                        {
                            tl.Times[f] = GetFloat(kf, "time", 0f);
                            int b = f * ch;
                            switch (kind)
                            {
                                case SlotColorTimelineKind.Rgba:
                                {
                                    var c = ParseHexRgba(GetString(kf, "color"), Color4.White);
                                    tl.Values[b] = c.R; tl.Values[b + 1] = c.G; tl.Values[b + 2] = c.B; tl.Values[b + 3] = c.A;
                                    break;
                                }
                                case SlotColorTimelineKind.Rgb:
                                {
                                    var c = ParseHexRgb(GetString(kf, "color") ?? "ffffff");
                                    tl.Values[b] = c.R; tl.Values[b + 1] = c.G; tl.Values[b + 2] = c.B;
                                    break;
                                }
                                case SlotColorTimelineKind.Alpha:
                                    tl.Values[b] = GetFloat(kf, "value", 1f);
                                    break;
                                case SlotColorTimelineKind.Rgba2:
                                {
                                    var l = ParseHexRgba(GetString(kf, "light"), Color4.White);
                                    var d = ParseHexRgb(GetString(kf, "dark") ?? "000000");
                                    tl.Values[b] = l.R; tl.Values[b + 1] = l.G; tl.Values[b + 2] = l.B; tl.Values[b + 3] = l.A;
                                    tl.Values[b + 4] = d.R; tl.Values[b + 5] = d.G; tl.Values[b + 6] = d.B;
                                    break;
                                }
                                case SlotColorTimelineKind.Rgb2:
                                {
                                    var l = ParseHexRgb(GetString(kf, "light") ?? "ffffff");
                                    var d = ParseHexRgb(GetString(kf, "dark") ?? "000000");
                                    tl.Values[b] = l.R; tl.Values[b + 1] = l.G; tl.Values[b + 2] = l.B;
                                    tl.Values[b + 3] = d.R; tl.Values[b + 4] = d.G; tl.Values[b + 5] = d.B;
                                    break;
                                }
                            }
                            if (f < count - 1)
                                ReadJsonCurve(kf, ch, 1f, out tl.CurveTypes[f], out tl.Beziers[f]);
                            f++;
                        }
                        tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, ch, tl.CurveTypes, tl.Beziers);
                        anim.Timelines.Add(tl);
                    }
                }
            }
        }

        // Bone timelines
        if (map.TryGetProperty("bones", out var bonesEl) && bonesEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var bProp in bonesEl.EnumerateObject())
            {
                if (!boneIndexMap.TryGetValue(bProp.Name, out int boneIdx)) continue;
                foreach (var tlProp in bProp.Value.EnumerateObject())
                {
                    if (tlProp.Value.ValueKind != JsonValueKind.Array) continue;
                    int count = tlProp.Value.GetArrayLength();
                    if (count == 0) continue;

                    (BoneTimelineKind Kind, int Ch, float DefVal, float ScaleMult)? spec = tlProp.Name switch
                    {
                        "rotate" => (BoneTimelineKind.Rotate, 1, 0f, 1f),
                        "translate" => (BoneTimelineKind.Translate, 2, 0f, scale),
                        "translatex" => (BoneTimelineKind.TranslateX, 1, 0f, scale),
                        "translatey" => (BoneTimelineKind.TranslateY, 1, 0f, scale),
                        "scale" => (BoneTimelineKind.Scale, 2, 1f, 1f),
                        "scalex" => (BoneTimelineKind.ScaleX, 1, 1f, 1f),
                        "scaley" => (BoneTimelineKind.ScaleY, 1, 1f, 1f),
                        "shear" => (BoneTimelineKind.Shear, 2, 0f, 1f),
                        "shearx" => (BoneTimelineKind.ShearX, 1, 0f, 1f),
                        "sheary" => (BoneTimelineKind.ShearY, 1, 0f, 1f),
                        _ => null
                    };
                    if (spec == null) continue;
                    var (kind, ch, defVal, valScale) = spec.Value;

                    var tl = new BoneTimeline
                    {
                        BoneIndex = boneIdx,
                        Kind = kind,
                        ChannelCount = ch,
                        Times = new float[count],
                        Values = new float[count * ch],
                        CurveTypes = new CurveType[Math.Max(0, count - 1)],
                        Beziers = new BezierHandles[]?[Math.Max(0, count - 1)]
                    };

                    int f = 0;
                    foreach (var kf in tlProp.Value.EnumerateArray())
                    {
                        tl.Times[f] = GetFloat(kf, "time", 0f);
                        if (ch == 1)
                        {
                            float val = kind == BoneTimelineKind.Rotate
                                ? GetFloat(kf, "value", GetFloat(kf, "angle", defVal))
                                : GetFloat(kf, "value", defVal);
                            tl.Values[f] = val * valScale;
                        }
                        else
                        {
                            tl.Values[f * 2] = GetFloat(kf, "x", defVal) * valScale;
                            tl.Values[f * 2 + 1] = GetFloat(kf, "y", defVal) * valScale;
                        }
                        if (f < count - 1)
                            ReadJsonCurve(kf, ch, valScale, out tl.CurveTypes[f], out tl.Beziers[f]);
                        f++;
                    }
                    tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, ch, tl.CurveTypes, tl.Beziers);
                    anim.Timelines.Add(tl);
                }
            }
        }

        // IK timelines
        if (map.TryGetProperty("ik", out var ikEl) && ikEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var ikProp in ikEl.EnumerateObject())
            {
                if (!ikIndexMap.TryGetValue(ikProp.Name, out int ikIdx)) continue;
                if (ikProp.Value.ValueKind != JsonValueKind.Array) continue;
                int count = ikProp.Value.GetArrayLength();
                if (count == 0) continue;

                var tl = new IkConstraintTimeline
                {
                    IkConstraintIndex = ikIdx,
                    Times = new float[count],
                    Mix = new float[count],
                    Softness = new float[count],
                    BendDirection = new sbyte[count],
                    Compress = new bool[count],
                    Stretch = new bool[count],
                    CurveTypes = new CurveType[Math.Max(0, count - 1)],
                    Beziers = new BezierHandles[]?[Math.Max(0, count - 1)]
                };
                int f = 0;
                foreach (var kf in ikProp.Value.EnumerateArray())
                {
                    tl.Times[f] = GetFloat(kf, "time", 0f);
                    tl.Mix[f] = GetFloat(kf, "mix", 1f);
                    tl.Softness[f] = GetFloat(kf, "softness", 0f) * scale;
                    tl.BendDirection[f] = (sbyte)(GetBool(kf, "bendPositive", true) ? 1 : -1);
                    tl.Compress[f] = GetBool(kf, "compress", false);
                    tl.Stretch[f] = GetBool(kf, "stretch", false);
                    if (f < count - 1)
                        ReadJsonCurve(kf, 2, 1f, out tl.CurveTypes[f], out tl.Beziers[f]);
                    f++;
                }
                var luts = new BezierLut[]?[Math.Max(0, count - 1)];
                for (int i = 0; i < count - 1; i++)
                {
                    if (tl.CurveTypes[i] == CurveType.Bezier && tl.Beziers[i] is { Length: 2 } bh)
                    {
                        luts[i] = new[]
                        {
                            BezierLut.Build(tl.Times[i], tl.Mix[i], bh[0].Cx1, bh[0].Cy1, bh[0].Cx2, bh[0].Cy2, tl.Times[i + 1], tl.Mix[i + 1]),
                            BezierLut.Build(tl.Times[i], tl.Softness[i], bh[1].Cx1, bh[1].Cy1 * scale, bh[1].Cx2, bh[1].Cy2 * scale, tl.Times[i + 1], tl.Softness[i + 1])
                        };
                    }
                }
                tl.BezierLuts = luts;
                anim.Timelines.Add(tl);
            }
        }

        // Transform constraint timelines
        if (map.TryGetProperty("transform", out var tcEl) && tcEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var tcProp in tcEl.EnumerateObject())
            {
                if (!tcIndexMap.TryGetValue(tcProp.Name, out int tcIdx)) continue;
                if (tcProp.Value.ValueKind != JsonValueKind.Array) continue;
                int count = tcProp.Value.GetArrayLength();
                if (count == 0) continue;

                var tl = new TransformConstraintTimeline
                {
                    TransformConstraintIndex = tcIdx,
                    Times = new float[count],
                    Values = new float[count * 6],
                    CurveTypes = new CurveType[Math.Max(0, count - 1)],
                    Beziers = new BezierHandles[]?[Math.Max(0, count - 1)]
                };
                int f = 0;
                foreach (var kf in tcProp.Value.EnumerateArray())
                {
                    tl.Times[f] = GetFloat(kf, "time", 0f);
                    int b = f * 6;
                    tl.Values[b + 0] = GetFloat(kf, "mixRotate", 1f);
                    tl.Values[b + 1] = GetFloat(kf, "mixX", 1f);
                    tl.Values[b + 2] = GetFloat(kf, "mixY", tl.Values[b + 1]);
                    tl.Values[b + 3] = GetFloat(kf, "mixScaleX", 1f);
                    tl.Values[b + 4] = GetFloat(kf, "mixScaleY", tl.Values[b + 3]);
                    tl.Values[b + 5] = GetFloat(kf, "mixShearY", 1f);
                    if (f < count - 1)
                        ReadJsonCurve(kf, 6, 1f, out tl.CurveTypes[f], out tl.Beziers[f]);
                    f++;
                }
                tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, 6, tl.CurveTypes, tl.Beziers);
                anim.Timelines.Add(tl);
            }
        }

        // Path constraint timelines
        if (map.TryGetProperty("path", out var pcEl) && pcEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var pcProp in pcEl.EnumerateObject())
            {
                if (!pcIndexMap.TryGetValue(pcProp.Name, out int pcIdx)) continue;
                var pcData = doc.PathConstraints[pcIdx];
                foreach (var tlProp in pcProp.Value.EnumerateObject())
                {
                    if (tlProp.Value.ValueKind != JsonValueKind.Array) continue;
                    int count = tlProp.Value.GetArrayLength();
                    if (count == 0) continue;

                    (PathTimelineKind Kind, int Ch, float ScaleMult)? spec = tlProp.Name switch
                    {
                        "position" => (PathTimelineKind.Position, 1, pcData.PositionMode == PositionMode.Fixed ? scale : 1f),
                        "spacing" => (PathTimelineKind.Spacing, 1, pcData.SpacingMode is SpacingMode.Length or SpacingMode.Fixed ? scale : 1f),
                        "mix" => (PathTimelineKind.Mix, 3, 1f),
                        _ => null
                    };
                    if (spec == null) continue;
                    var (kind, ch, valScale) = spec.Value;

                    var tl = new PathConstraintTimeline
                    {
                        PathConstraintIndex = pcIdx,
                        Kind = kind,
                        ChannelCount = ch,
                        Times = new float[count],
                        Values = new float[count * ch],
                        CurveTypes = new CurveType[Math.Max(0, count - 1)],
                        Beziers = new BezierHandles[]?[Math.Max(0, count - 1)]
                    };
                    int f = 0;
                    foreach (var kf in tlProp.Value.EnumerateArray())
                    {
                        tl.Times[f] = GetFloat(kf, "time", 0f);
                        if (kind == PathTimelineKind.Mix)
                        {
                            tl.Values[f * 3 + 0] = GetFloat(kf, "mixRotate", 1f);
                            tl.Values[f * 3 + 1] = GetFloat(kf, "mixX", 1f);
                            tl.Values[f * 3 + 2] = GetFloat(kf, "mixY", tl.Values[f * 3 + 1]);
                        }
                        else
                        {
                            tl.Values[f] = GetFloat(kf, kind == PathTimelineKind.Position ? "value" : "value",
                                GetFloat(kf, tlProp.Name, 0f)) * valScale;
                        }
                        if (f < count - 1)
                            ReadJsonCurve(kf, ch, valScale, out tl.CurveTypes[f], out tl.Beziers[f]);
                        f++;
                    }
                    tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, ch, tl.CurveTypes, tl.Beziers);
                    anim.Timelines.Add(tl);
                }
            }
        }

        // Deform timelines ("attachments" in v4.0, "deform" in v3.8)
        if (map.TryGetProperty("attachments", out var attsEl) && attsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var skinProp in attsEl.EnumerateObject())
            {
                var skin = doc.FindSkin(skinProp.Name);
                if (skin == null) continue;
                int skinIdx = doc.Skins.IndexOf(skin);
                foreach (var slotProp in skinProp.Value.EnumerateObject())
                {
                    if (!slotIndexMap.TryGetValue(slotProp.Name, out int slotIdx)) continue;
                    foreach (var attProp in slotProp.Value.EnumerateObject())
                    {
                        if (!attProp.Value.TryGetProperty("deform", out var defArr) || defArr.ValueKind != JsonValueKind.Array)
                            continue;
                        if (skin.GetAttachment(slotIdx, attProp.Name) is not VertexAttachment vAtt) continue;
                        AddDeformTimeline(anim, skinIdx, slotIdx, attProp.Name, vAtt, defArr, scale);
                    }
                }
            }
        }

        // Draw Order timeline
        if (map.TryGetProperty("drawOrder", out var doEl) && doEl.ValueKind == JsonValueKind.Array)
        {
            var tl = new DrawOrderTimeline();
            int slotCount = doc.Slots.Count;
            foreach (var kf in doEl.EnumerateArray())
            {
                var key = new DrawOrderKey { Time = GetFloat(kf, "time", 0f) };
                if (kf.TryGetProperty("offsets", out var offArr) && offArr.ValueKind == JsonValueKind.Array && offArr.GetArrayLength() > 0)
                {
                    var drawOrder = new int[slotCount];
                    Array.Fill(drawOrder, -1);
                    int offsetCount = offArr.GetArrayLength();
                    var unchanged = new int[Math.Max(0, slotCount - offsetCount)];
                    int origIdx = 0, unchIdx = 0;
                    foreach (var off in offArr.EnumerateArray())
                    {
                        string sName = GetString(off, "slot") ?? string.Empty;
                        if (!slotIndexMap.TryGetValue(sName, out int sIdx)) continue;
                        int amount = GetInt(off, "offset", 0);
                        key.RawOffsets.Add((sIdx, amount));
                        while (origIdx != sIdx && origIdx < slotCount)
                            unchanged[unchIdx++] = origIdx++;
                        int dest = origIdx + amount;
                        if (dest >= 0 && dest < slotCount)
                            drawOrder[dest] = origIdx++;
                    }
                    while (origIdx < slotCount && unchIdx < unchanged.Length)
                        unchanged[unchIdx++] = origIdx++;
                    for (int i = slotCount - 1; i >= 0; i--)
                        if (drawOrder[i] == -1 && unchIdx > 0)
                            drawOrder[i] = unchanged[--unchIdx];
                    key.DrawOrder = drawOrder;
                }
                tl.Keys.Add(key);
            }
            if (tl.Keys.Count > 0) anim.Timelines.Add(tl);
        }

        // Events timeline
        if (map.TryGetProperty("events", out var evEl) && evEl.ValueKind == JsonValueKind.Array)
        {
            var tl = new EventTimeline();
            foreach (var kf in evEl.EnumerateArray())
            {
                string evName = GetString(kf, "name") ?? string.Empty;
                if (!eventIndexMap.TryGetValue(evName, out int evIdx)) continue;
                var evDef = doc.Events[evIdx];
                bool hasCustomStr = kf.TryGetProperty("string", out var strEl) && strEl.ValueKind == JsonValueKind.String;
                tl.Keys.Add(new EventKey
                {
                    Time = GetFloat(kf, "time", 0f),
                    EventIndex = evIdx,
                    IntValue = GetInt(kf, "int", evDef.IntValue),
                    FloatValue = GetFloat(kf, "float", evDef.FloatValue),
                    HasCustomString = hasCustomStr,
                    StringValue = hasCustomStr ? (strEl.GetString() ?? string.Empty) : evDef.StringValue,
                    Volume = GetFloat(kf, "volume", evDef.Volume),
                    Balance = GetFloat(kf, "balance", evDef.Balance)
                });
            }
            if (tl.Keys.Count > 0) anim.Timelines.Add(tl);
        }

        anim.RecomputeDuration();
        return anim;
    }

    private static void AddDeformTimeline(
        AnimationData anim, int skinIdx, int slotIdx, string attName,
        VertexAttachment vAtt, JsonElement defArr, float scale)
    {
        int count = defArr.GetArrayLength();
        if (count == 0) return;

        bool weighted = vAtt.VertexData.IsWeighted;
        int deformLen = vAtt.VertexData.DeformFloatCount;

        var tl = new DeformTimeline
        {
            SkinIndex = skinIdx,
            SlotIndex = slotIdx,
            AttachmentName = attName,
            Attachment = vAtt,
            Times = new float[count],
            FrameVertices = new float[count][],
            CurveTypes = new CurveType[Math.Max(0, count - 1)],
            Beziers = new BezierHandles?[Math.Max(0, count - 1)],
            BezierLuts = new BezierLut?[Math.Max(0, count - 1)]
        };

        int f = 0;
        foreach (var kf in defArr.EnumerateArray())
        {
            tl.Times[f] = GetFloat(kf, "time", 0f);
            float[] frameVerts;
            if (!kf.TryGetProperty("vertices", out var vEl) || vEl.ValueKind != JsonValueKind.Array || vEl.GetArrayLength() == 0)
            {
                frameVerts = weighted ? new float[deformLen] : (float[])vAtt.VertexData.Vertices.Clone();
            }
            else
            {
                frameVerts = new float[deformLen];
                int start = GetInt(kf, "offset", 0);
                var deltas = ReadFloatArray(vEl);
                if (!weighted)
                {
                    Array.Copy(vAtt.VertexData.Vertices, frameVerts, Math.Min(deformLen, vAtt.VertexData.Vertices.Length));
                    for (int k = 0; k < deltas.Length && start + k < deformLen; k++)
                        frameVerts[start + k] += deltas[k] * scale;
                }
                else
                {
                    for (int k = 0; k < deltas.Length && start + k < deformLen; k++)
                        frameVerts[start + k] = deltas[k] * scale;
                }
            }
            tl.FrameVertices[f] = frameVerts;

            if (f < count - 1)
            {
                ReadJsonCurve(kf, 1, 1f, out tl.CurveTypes[f], out var bez);
                if (bez != null && bez.Length > 0) tl.Beziers[f] = bez[0];
            }
            f++;
        }

        for (int i = 0; i < count - 1; i++)
        {
            if (tl.CurveTypes[i] == CurveType.Bezier && tl.Beziers[i] is { } bh)
                tl.BezierLuts[i] = BezierLut.Build(tl.Times[i], 0f, bh.Cx1, bh.Cy1, bh.Cx2, bh.Cy2, tl.Times[i + 1], 1f);
        }

        anim.Timelines.Add(tl);
    }

    private static void ReadJsonCurve(JsonElement kf, int ch, float valScale, out CurveType curveType, out BezierHandles[]? beziers)
    {
        curveType = CurveType.Linear;
        beziers = null;
        if (!kf.TryGetProperty("curve", out var cEl)) return;

        if (cEl.ValueKind == JsonValueKind.String)
        {
            if (string.Equals(cEl.GetString(), "stepped", StringComparison.OrdinalIgnoreCase))
                curveType = CurveType.Stepped;
            return;
        }

        if (cEl.ValueKind == JsonValueKind.Array)
        {
            var vals = ReadFloatArray(cEl);
            if (vals.Length >= 4)
            {
                curveType = CurveType.Bezier;
                beziers = new BezierHandles[ch];
                for (int c = 0; c < ch; c++)
                {
                    int o = c * 4 + 3 < vals.Length ? c * 4 : 0;
                    beziers[c] = new BezierHandles(vals[o], vals[o + 1] * valScale, vals[o + 2], vals[o + 3] * valScale);
                }
            }
        }
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static float GetFloat(JsonElement el, string prop, float def) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetSingle() : def;

    private static int GetInt(JsonElement el, string prop, int def) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : def;

    private static bool GetBool(JsonElement el, string prop, bool def) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : def;

    private static float[] ReadFloatArray(JsonElement arr)
    {
        var res = new float[arr.GetArrayLength()];
        int i = 0;
        foreach (var v in arr.EnumerateArray()) res[i++] = v.GetSingle();
        return res;
    }

    private static ushort[] ReadUShortArray(JsonElement arr)
    {
        var res = new ushort[arr.GetArrayLength()];
        int i = 0;
        foreach (var v in arr.EnumerateArray()) res[i++] = (ushort)v.GetInt32();
        return res;
    }

    private static Color4 ParseHexRgba(string? hex, Color4 fallback)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length < 6) return fallback;
        float r = byte.Parse(hex.AsSpan(0, 2), NumberStyles.HexNumber) / 255f;
        float g = byte.Parse(hex.AsSpan(2, 2), NumberStyles.HexNumber) / 255f;
        float b = byte.Parse(hex.AsSpan(4, 2), NumberStyles.HexNumber) / 255f;
        float a = hex.Length >= 8 ? byte.Parse(hex.AsSpan(6, 2), NumberStyles.HexNumber) / 255f : 1f;
        return new Color4(r, g, b, a);
    }

    private static Color4 ParseHexRgb(string hex)
    {
        if (hex.Length < 6) return new Color4(0, 0, 0, 1);
        float r = byte.Parse(hex.AsSpan(0, 2), NumberStyles.HexNumber) / 255f;
        float g = byte.Parse(hex.AsSpan(2, 2), NumberStyles.HexNumber) / 255f;
        float b = byte.Parse(hex.AsSpan(4, 2), NumberStyles.HexNumber) / 255f;
        return new Color4(r, g, b, 1f);
    }

    private static TransformMode ParseTransformMode(string? s) => s?.ToLowerInvariant() switch
    {
        "onlytranslation" => TransformMode.OnlyTranslation,
        "norotationorreflection" => TransformMode.NoRotationOrReflection,
        "noscale" => TransformMode.NoScale,
        "noscaleorreflection" => TransformMode.NoScaleOrReflection,
        _ => TransformMode.Normal
    };

    private static SlotBlendMode ParseBlendMode(string? s) => s?.ToLowerInvariant() switch
    {
        "additive" => SlotBlendMode.Additive,
        "multiply" => SlotBlendMode.Multiply,
        "screen" => SlotBlendMode.Screen,
        _ => SlotBlendMode.Normal
    };

    private static PositionMode ParsePositionMode(string? s) =>
        string.Equals(s, "fixed", StringComparison.OrdinalIgnoreCase) ? PositionMode.Fixed : PositionMode.Percent;

    private static SpacingMode ParseSpacingMode(string? s) => s?.ToLowerInvariant() switch
    {
        "fixed" => SpacingMode.Fixed,
        "percent" => SpacingMode.Percent,
        "proportional" => SpacingMode.Proportional,
        _ => SpacingMode.Length
    };

    private static RotateMode ParseRotateMode(string? s) => s?.ToLowerInvariant() switch
    {
        "chain" => RotateMode.Chain,
        "chainscale" => RotateMode.ChainScale,
        _ => RotateMode.Tangent
    };
}
