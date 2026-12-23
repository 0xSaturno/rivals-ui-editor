using System;
using System.Linq;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

public sealed record DeformTimelineSnapshot(
    float[] Times,
    float[][] FrameVertices,
    CurveType[] CurveTypes,
    BezierHandles?[] Beziers);

public sealed class DeformTimelineMutationCommand : IEditorCommand
{
    private readonly AnimationData _anim;
    private readonly DeformTimeline _timeline;
    private readonly bool _wasPresent;
    private readonly DeformTimelineSnapshot _before;
    private readonly DeformTimelineSnapshot _after;
    public string Description { get; }

    public DeformTimelineMutationCommand(
        string description,
        AnimationData anim,
        DeformTimeline timeline,
        bool wasPresent,
        DeformTimelineSnapshot before,
        DeformTimelineSnapshot after)
    {
        Description = description;
        _anim = anim;
        _timeline = timeline;
        _wasPresent = wasPresent;
        _before = before;
        _after = after;
    }

    public void Execute()
    {
        DeformEditor.RestoreSnapshot(_timeline, _after);
        if (_timeline.Times.Length == 0) _anim.Timelines.Remove(_timeline);
        else if (!_anim.Timelines.Contains(_timeline)) _anim.Timelines.Add(_timeline);
        _anim.RecomputeDuration();
    }

    public void Undo()
    {
        DeformEditor.RestoreSnapshot(_timeline, _before);
        if (!_wasPresent || _timeline.Times.Length == 0) _anim.Timelines.Remove(_timeline);
        else if (!_anim.Timelines.Contains(_timeline)) _anim.Timelines.Add(_timeline);
        _anim.RecomputeDuration();
    }
}

/// <summary>
/// Animate-Mode DeformTimeline authoring helper:
/// Converts live world vertex drags into exact unweighted or weighted v4.0 DeformTimeline keyframes.
/// </summary>
public static class DeformEditor
{
    public static DeformTimelineSnapshot TakeSnapshot(DeformTimeline tl) => new(
        (float[])tl.Times.Clone(),
        tl.FrameVertices.Select(a => (float[])a.Clone()).ToArray(),
        (CurveType[])tl.CurveTypes.Clone(),
        (BezierHandles?[])tl.Beziers.Clone());

    public static void RestoreSnapshot(DeformTimeline tl, DeformTimelineSnapshot snap)
    {
        tl.Times = (float[])snap.Times.Clone();
        tl.FrameVertices = snap.FrameVertices.Select(a => (float[])a.Clone()).ToArray();
        tl.CurveTypes = (CurveType[])snap.CurveTypes.Clone();
        tl.Beziers = (BezierHandles?[])snap.Beziers.Clone();
        RebuildLuts(tl);
    }

    public static DeformTimeline? FindDeformTimeline(AnimationData anim, int skinIndex, int slotIndex, MeshAttachment mesh)
    {
        var eff = mesh.EffectiveTimelineAttachment;
        foreach (var tl in anim.Timelines)
        {
            if (tl is DeformTimeline dt && dt.SkinIndex == skinIndex && dt.SlotIndex == slotIndex &&
                (ReferenceEquals(dt.Attachment, eff) || string.Equals(dt.AttachmentName, eff.Name, StringComparison.Ordinal)))
            {
                return dt;
            }
        }
        return null;
    }

    /// <summary>
    /// Applies a world-space vertex delta to slot.Deform live (without mutating bind-pose mesh vertices),
    /// and returns a fresh array suitable for keying into a DeformTimeline.
    /// </summary>
    public static float[] ApplyWorldVertexToSlotDeform(
        RigState rig, SlotState slot, MeshAttachment mesh, int vertexIndex, float newWorldX, float newWorldY)
    {
        var vd = mesh.VertexData;
        int deformCount = vd.DeformFloatCount;

        // Initialize slot.Deform from current live deform or setup defaults
        var deform = new float[deformCount];
        if (slot.DeformLength >= deformCount)
        {
            Array.Copy(slot.Deform, deform, deformCount);
        }
        else if (!vd.IsWeighted)
        {
            Array.Copy(vd.Vertices, deform, Math.Min(vd.Vertices.Length, deformCount));
        }

        if (!vd.IsWeighted)
        {
            slot.Bone.WorldToLocal(newWorldX, newWorldY, out float lx, out float ly);
            deform[vertexIndex * 2] = lx;
            deform[vertexIndex * 2 + 1] = ly;
        }
        else
        {
            // For weighted meshes, compute bone-local delta relative to bind coordinates so sum(w_k * LocalToWorld(v_k + d_k)) == newWorld!
            var bones = vd.Bones!;
            var verts = vd.Vertices;
            int vCount = vd.WorldVerticesLength / 2;
            int bi = 0, vi = 0, di = 0;
            for (int v = 0; v < vCount; v++)
            {
                int bc = bones[bi++];
                if (v == vertexIndex)
                {
                    for (int k = 0; k < bc; k++)
                    {
                        var bone = rig.Bones[bones[bi + k]];
                        bone.WorldToLocal(newWorldX, newWorldY, out float targetLx, out float targetLy);
                        float bindLx = verts[vi + k * 3];
                        float bindLy = verts[vi + k * 3 + 1];
                        deform[di + k * 2] = targetLx - bindLx;
                        deform[di + k * 2 + 1] = targetLy - bindLy;
                    }
                    break;
                }
                bi += bc;
                vi += bc * 3;
                di += bc * 2;
            }
        }

        slot.Deform = deform;
        slot.DeformLength = deformCount;
        return deform;
    }

    public static DeformTimelineMutationCommand BuildUpsertDeformKeyCommand(
        RigDocument doc,
        AnimationData anim,
        int skinIndex,
        int slotIndex,
        MeshAttachment mesh,
        float time,
        float[] frameVertices)
    {
        time = MathF.Max(0f, time);
        var eff = mesh.EffectiveTimelineAttachment;
        var existing = FindDeformTimeline(anim, skinIndex, slotIndex, mesh);
        bool wasPresent = existing != null;
        var tl = existing ?? new DeformTimeline
        {
            SkinIndex = skinIndex,
            SlotIndex = slotIndex,
            AttachmentName = eff.Name,
            Attachment = eff
        };

        var before = TakeSnapshot(tl);
        var temp = new DeformTimeline
        {
            SkinIndex = tl.SkinIndex,
            SlotIndex = tl.SlotIndex,
            AttachmentName = tl.AttachmentName,
            Attachment = tl.Attachment
        };
        RestoreSnapshot(temp, before);
        UpsertDeformKey(temp, time, frameVertices);
        var after = TakeSnapshot(temp);

        return new DeformTimelineMutationCommand($"Key Deform '{mesh.Name}' at {time:F2}s", anim, tl, wasPresent, before, after);
    }

    private static void UpsertDeformKey(DeformTimeline tl, float time, float[] frameVerts)
    {
        int n = tl.Times.Length;
        int existing = TimelineEditor.FindFrameIndex(tl.Times, time);
        if (existing >= 0)
        {
            tl.FrameVertices[existing] = (float[])frameVerts.Clone();
            RebuildLuts(tl);
            return;
        }

        int ins = 0;
        while (ins < n && tl.Times[ins] < time) ins++;

        var newTimes = new float[n + 1];
        var newVerts = new float[n + 1][];
        var newCurves = new CurveType[n + 1];
        var newBez = new BezierHandles?[n + 1];

        for (int i = 0; i < ins; i++)
        {
            newTimes[i] = tl.Times[i];
            newVerts[i] = tl.FrameVertices[i];
            newCurves[i] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBez[i] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
        }

        newTimes[ins] = time;
        newVerts[ins] = (float[])frameVerts.Clone();
        newCurves[ins] = CurveType.Linear;
        newBez[ins] = null;

        for (int i = ins; i < n; i++)
        {
            newTimes[i + 1] = tl.Times[i];
            newVerts[i + 1] = tl.FrameVertices[i];
            newCurves[i + 1] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBez[i + 1] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
        }

        if (ins > 0 && newCurves[ins - 1] == CurveType.Bezier)
        {
            newCurves[ins - 1] = CurveType.Linear;
            newBez[ins - 1] = null;
        }

        tl.Times = newTimes;
        tl.FrameVertices = newVerts;
        tl.CurveTypes = newCurves;
        tl.Beziers = newBez;
        RebuildLuts(tl);
    }

    private static void RebuildLuts(DeformTimeline tl)
    {
        int n = tl.Times.Length;
        if (n <= 1) { tl.BezierLuts = Array.Empty<BezierLut?>(); return; }
        var luts = new BezierLut?[n - 1];
        for (int i = 0; i < n - 1; i++)
        {
            if (tl.CurveTypes[i] == CurveType.Bezier && tl.Beziers[i] is { } h)
                luts[i] = BezierLut.Build(tl.Times[i], 0f, h.Cx1, h.Cy1, h.Cx2, h.Cy2, tl.Times[i + 1], 1f);
        }
        tl.BezierLuts = luts;
    }
}
