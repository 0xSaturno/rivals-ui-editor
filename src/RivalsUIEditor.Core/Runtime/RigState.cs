using System;
using System.Collections.Generic;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Runtime;

public sealed class BoneState
{
    public BoneData Data { get; }
    public BoneState? Parent { get; set; }
    public List<BoneState> Children { get; } = new();

    // Local pose
    public float X, Y, Rotation, ScaleX, ScaleY, ShearX, ShearY;
    // Motion layer offsets, kept apart from the keyed pose so keying never captures them
    public float MotionX, MotionY, MotionRotation, MotionScaleX = 1f, MotionScaleY = 1f;
    // Applied pose (for constraint solving)
    public float AX, AY, ARotation, AScaleX, AScaleY, AShearX, AShearY;
    // 2x3 world affine matrix
    public float A, B, C, D, WorldX, WorldY;

    public bool Active = true;
    internal bool Sorted;

    public BoneState(BoneData data)
    {
        Data = data;
        SetToSetupPose();
    }

    public void SetToSetupPose()
    {
        X = AX = Data.X;
        Y = AY = Data.Y;
        Rotation = ARotation = Data.Rotation;
        ScaleX = AScaleX = Data.ScaleX;
        ScaleY = AScaleY = Data.ScaleY;
        ShearX = AShearX = Data.ShearX;
        ShearY = AShearY = Data.ShearY;
        MotionX = MotionY = MotionRotation = 0f;
        MotionScaleX = MotionScaleY = 1f;
    }

    public void WorldToLocal(float wx, float wy, out float lx, out float ly)
    {
        float det = A * D - B * C;
        if (MathF.Abs(det) < 1e-10f)
        {
            lx = 0;
            ly = 0;
            return;
        }
        float invDet = 1f / det;
        float dx = wx - WorldX;
        float dy = wy - WorldY;
        lx = (dx * D - dy * B) * invDet;
        ly = (dy * A - dx * C) * invDet;
    }

    public void LocalToWorld(float lx, float ly, out float wx, out float wy)
    {
        wx = lx * A + ly * B + WorldX;
        wy = lx * C + ly * D + WorldY;
    }

    public float WorldRotationX => MathF.Atan2(C, A) * (180f / MathF.PI);
    public float WorldRotationY => MathF.Atan2(D, B) * (180f / MathF.PI);
    public float WorldScaleX => MathF.Sqrt(A * A + C * C);
    public float WorldScaleY => MathF.Sqrt(B * B + D * D);

    public float LocalToWorldRotation(float localDeg)
    {
        float rad = localDeg * (MathF.PI / 180f);
        float sin = MathF.Sin(rad);
        float cos = MathF.Cos(rad);
        return MathF.Atan2(sin * D + cos * C, sin * B + cos * A) * (180f / MathF.PI);
    }

    public float WorldToLocalRotation(float worldDeg)
    {
        float rad = worldDeg * (MathF.PI / 180f);
        float sin = MathF.Sin(rad);
        float cos = MathF.Cos(rad);
        float side = A * D - B * C < 0f ? -1f : 1f; // under a mirrored bone it would point the opposite way
        return MathF.Atan2((sin * A - cos * C) * side, (cos * D - sin * B) * side) * (180f / MathF.PI);
    }
}

public sealed class SlotState
{
    public SlotData Data { get; }
    public BoneState Bone { get; }
    public Color4 Color;
    public Color4? DarkColor;
    public RigAttachment? Attachment;
    public RigAttachment? SetupAttachment;
    public float[] Deform = Array.Empty<float>();
    public int DeformLength;
    public bool Visible = true;
    public bool MediaClipOwned;
    public RuntimeMediaFrame? RuntimeMediaFrame;

    public SlotState(SlotData data, BoneState bone)
    {
        Data = data;
        Bone = bone;
        Color = data.Color;
        DarkColor = data.DarkColor;
        Visible = !data.IsHidden;
    }
}

public sealed class IkConstraintState
{
    public IkConstraintData Data { get; }
    public BoneState[] Bones { get; }
    public BoneState Target { get; }
    public float Mix;
    public float Softness;
    public sbyte BendDirection;
    public bool Compress;
    public bool Stretch;
    public bool Active = true;

    public IkConstraintState(IkConstraintData data, BoneState[] bones, BoneState target)
    {
        Data = data;
        Bones = bones;
        Target = target;
        SetToSetupPose();
    }

    public void SetToSetupPose()
    {
        Mix = Data.Mix;
        Softness = Data.Softness;
        BendDirection = Data.BendDirection;
        Compress = Data.Compress;
        Stretch = Data.Stretch;
    }
}

public sealed class TransformConstraintState
{
    public TransformConstraintData Data { get; }
    public BoneState[] Bones { get; }
    public BoneState Target { get; }
    public float MixRotate, MixX, MixY, MixScaleX, MixScaleY, MixShearY;
    public bool Active = true;

    public TransformConstraintState(TransformConstraintData data, BoneState[] bones, BoneState target)
    {
        Data = data;
        Bones = bones;
        Target = target;
        SetToSetupPose();
    }

    public void SetToSetupPose()
    {
        MixRotate = Data.MixRotate;
        MixX = Data.MixX;
        MixY = Data.MixY;
        MixScaleX = Data.MixScaleX;
        MixScaleY = Data.MixScaleY;
        MixShearY = Data.MixShearY;
    }
}

public sealed class PathConstraintState
{
    public PathConstraintData Data { get; }
    public BoneState[] Bones { get; }
    public SlotState Target { get; }
    public float Position, Spacing, MixRotate, MixX, MixY;
    public bool Active = true;

    public PathConstraintState(PathConstraintData data, BoneState[] bones, SlotState target)
    {
        Data = data;
        Bones = bones;
        Target = target;
        SetToSetupPose();
    }

    public void SetToSetupPose()
    {
        Position = Data.Position;
        Spacing = Data.Spacing;
        MixRotate = Data.MixRotate;
        MixX = Data.MixX;
        MixY = Data.MixY;
    }
}

public enum EvalStepKind : byte
{
    Bone,
    IkConstraint,
    TransformConstraint,
    PathConstraint
}

public readonly record struct EvalStep(EvalStepKind Kind, int Index);

/// <summary>
/// Live runtime state of a RigDocument, owning the unified dependency evaluation cache.
/// </summary>
public sealed class RigState
{
    public RigDocument Document { get; }
    public BoneState[] Bones { get; }
    public SlotState[] Slots { get; }
    public SlotState[] DrawOrder { get; }
    public IkConstraintState[] IkConstraints { get; }
    public TransformConstraintState[] TransformConstraints { get; }
    public PathConstraintState[] PathConstraints { get; }

    public SkinData? ActiveSkin { get; private set; }
    public Color4 Color = Color4.White;
    public float X, Y;
    public float ScaleX = 1f, ScaleY = 1f;

    private readonly List<EvalStep> _evalOrder = new();
    public IReadOnlyList<EvalStep> EvaluationOrder => _evalOrder;

    public RigState(RigDocument doc)
    {
        Document = doc;
        Bones = new BoneState[doc.Bones.Count];
        for (int i = 0; i < doc.Bones.Count; i++)
            Bones[i] = new BoneState(doc.Bones[i]);

        for (int i = 0; i < doc.Bones.Count; i++)
        {
            int p = doc.Bones[i].ParentIndex;
            if (p >= 0 && p < Bones.Length)
            {
                Bones[i].Parent = Bones[p];
                Bones[p].Children.Add(Bones[i]);
            }
        }

        Slots = new SlotState[doc.Slots.Count];
        DrawOrder = new SlotState[doc.Slots.Count];
        for (int i = 0; i < doc.Slots.Count; i++)
        {
            var sd = doc.Slots[i];
            var bone = sd.BoneIndex >= 0 && sd.BoneIndex < Bones.Length ? Bones[sd.BoneIndex] : Bones[0];
            Slots[i] = new SlotState(sd, bone);
            DrawOrder[i] = Slots[i];
        }

        IkConstraints = new IkConstraintState[doc.IkConstraints.Count];
        for (int i = 0; i < doc.IkConstraints.Count; i++)
        {
            var d = doc.IkConstraints[i];
            var cBones = new BoneState[d.BoneIndices.Count];
            for (int k = 0; k < d.BoneIndices.Count; k++) cBones[k] = Bones[d.BoneIndices[k]];
            IkConstraints[i] = new IkConstraintState(d, cBones, Bones[d.TargetBoneIndex]);
        }

        TransformConstraints = new TransformConstraintState[doc.TransformConstraints.Count];
        for (int i = 0; i < doc.TransformConstraints.Count; i++)
        {
            var d = doc.TransformConstraints[i];
            var cBones = new BoneState[d.BoneIndices.Count];
            for (int k = 0; k < d.BoneIndices.Count; k++) cBones[k] = Bones[d.BoneIndices[k]];
            TransformConstraints[i] = new TransformConstraintState(d, cBones, Bones[d.TargetBoneIndex]);
        }

        PathConstraints = new PathConstraintState[doc.PathConstraints.Count];
        for (int i = 0; i < doc.PathConstraints.Count; i++)
        {
            var d = doc.PathConstraints[i];
            var cBones = new BoneState[d.BoneIndices.Count];
            for (int k = 0; k < d.BoneIndices.Count; k++) cBones[k] = Bones[d.BoneIndices[k]];
            PathConstraints[i] = new PathConstraintState(d, cBones, Slots[d.TargetSlotIndex]);
        }

        ActiveSkin = doc.DefaultSkin ?? (doc.Skins.Count > 0 ? doc.Skins[0] : null);
        CacheSetupAttachments();
        BuildEvaluationOrder();
        SetToSetupPose();
        UpdateWorldTransform();
    }

    public void SetSkin(SkinData? skin)
    {
        ActiveSkin = skin ?? Document.DefaultSkin;
        CacheSetupAttachments();
        BuildEvaluationOrder();
        SetSlotsToSetupPose();
        UpdateWorldTransform();
    }

    private void CacheSetupAttachments()
    {
        for (int i = 0; i < Slots.Length; i++)
            Slots[i].SetupAttachment = GetAttachment(i, Slots[i].Data.AttachmentName);
    }

    public RigAttachment? GetAttachment(int slotIndex, string? attachmentName)
    {
        if (string.IsNullOrEmpty(attachmentName)) return null;
        if (ActiveSkin != null)
        {
            var att = ActiveSkin.GetAttachment(slotIndex, attachmentName);
            if (att != null) return att;
        }
        if (Document.DefaultSkin != null && Document.DefaultSkin != ActiveSkin)
            return Document.DefaultSkin.GetAttachment(slotIndex, attachmentName);
        return null;
    }

    public void SetToSetupPose()
    {
        SetBonesToSetupPose();
        SetSlotsToSetupPose();
    }

    public void SetBonesToSetupPose()
    {
        foreach (var b in Bones) b.SetToSetupPose();
        foreach (var ik in IkConstraints) ik.SetToSetupPose();
        foreach (var tc in TransformConstraints) tc.SetToSetupPose();
        foreach (var pc in PathConstraints) pc.SetToSetupPose();
    }

    public void SetSlotsToSetupPose()
    {
        for (int i = 0; i < Slots.Length; i++)
        {
            var s = Slots[i];
            DrawOrder[i] = s;
            s.Color = s.Data.Color;
            s.DarkColor = s.Data.DarkColor;
            s.DeformLength = 0;
            s.Attachment = s.SetupAttachment;
            s.MediaClipOwned = false;
            s.RuntimeMediaFrame = null;
        }

        // In Setup Pose / Rig Mode, display frame 0 of any bound GIF clip so artists can position/scale it visually
        if (Document.MediaClips.Count > 0)
        {
            for (int i = 0; i < Document.MediaClips.Count; i++)
            {
                var clip = Document.MediaClips[i];
                if (!clip.Enabled || clip.SlotIndex < 0 || clip.SlotIndex >= Slots.Length) continue;
                var slot = Slots[clip.SlotIndex];
                slot.MediaClipOwned = true;
                if (slot.RuntimeMediaFrame == null)
                {
                    var src = Document.FindGifSource(clip.SourceId);
                    if (src != null && src.Frames.Count > 0)
                    {
                        int f0 = src.SampleFrameIndexAt(clip.SourceIn);
                        slot.RuntimeMediaFrame = new RuntimeMediaFrame(src, f0, clip.DisplayWidth, clip.DisplayHeight);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Exact v4.0 Unified Dependency Evaluation Cache (docs/03 §3).
    /// Interleaves IK, Transform, and Path constraints in ascending global order.
    /// </summary>
    public void BuildEvaluationOrder()
    {
        _evalOrder.Clear();

        foreach (var b in Bones)
        {
            b.Sorted = false;
            b.Active = !b.Data.SkinRequired;
        }
        foreach (var ik in IkConstraints) ik.Active = !ik.Data.SkinRequired;
        foreach (var tc in TransformConstraints) tc.Active = !tc.Data.SkinRequired;
        foreach (var pc in PathConstraints) pc.Active = !pc.Data.SkinRequired;

        if (ActiveSkin != null)
        {
            foreach (int bi in ActiveSkin.BoneIndices)
                if (bi >= 0 && bi < Bones.Length) Bones[bi].Active = true;
            foreach (int ii in ActiveSkin.IkConstraintIndices)
                if (ii >= 0 && ii < IkConstraints.Length) IkConstraints[ii].Active = true;
            foreach (int ti in ActiveSkin.TransformConstraintIndices)
                if (ti >= 0 && ti < TransformConstraints.Length) TransformConstraints[ti].Active = true;
            foreach (int pi in ActiveSkin.PathConstraintIndices)
                if (pi >= 0 && pi < PathConstraints.Length) PathConstraints[pi].Active = true;
        }

        // Gather all active constraints sorted by unified global Order
        var constraints = new List<(int Order, EvalStep Step)>();
        for (int i = 0; i < IkConstraints.Length; i++)
            if (IkConstraints[i].Active) constraints.Add((IkConstraints[i].Data.Order, new EvalStep(EvalStepKind.IkConstraint, i)));
        for (int i = 0; i < TransformConstraints.Length; i++)
            if (TransformConstraints[i].Active) constraints.Add((TransformConstraints[i].Data.Order, new EvalStep(EvalStepKind.TransformConstraint, i)));
        for (int i = 0; i < PathConstraints.Length; i++)
            if (PathConstraints[i].Active) constraints.Add((PathConstraints[i].Data.Order, new EvalStep(EvalStepKind.PathConstraint, i)));

        constraints.Sort((a, b) => a.Order.CompareTo(b.Order));

        void SortBone(BoneState bone)
        {
            if (bone.Sorted) return;
            if (bone.Parent != null) SortBone(bone.Parent);
            bone.Sorted = true;
            _evalOrder.Add(new EvalStep(EvalStepKind.Bone, bone.Data.Index));
        }

        void SortReset(List<BoneState> children)
        {
            foreach (var child in children)
            {
                if (!child.Active) continue;
                if (child.Sorted) SortReset(child.Children);
                child.Sorted = false;
            }
        }

        foreach (var (_, step) in constraints)
        {
            switch (step.Kind)
            {
                case EvalStepKind.IkConstraint:
                {
                    var ik = IkConstraints[step.Index];
                    SortBone(ik.Target);
                    foreach (var cb in ik.Bones) SortBone(cb);
                    _evalOrder.Add(step);
                    foreach (var cb in ik.Bones) SortReset(cb.Children);
                    if (ik.Bones.Length > 0) ik.Bones[^1].Sorted = true;
                    break;
                }
                case EvalStepKind.TransformConstraint:
                {
                    var tc = TransformConstraints[step.Index];
                    SortBone(tc.Target);
                    if (tc.Data.Local)
                    {
                        foreach (var cb in tc.Bones)
                        {
                            if (cb.Parent != null) SortBone(cb.Parent);
                            if (!cb.Sorted) SortBone(cb);
                        }
                    }
                    else
                    {
                        foreach (var cb in tc.Bones) SortBone(cb);
                    }
                    _evalOrder.Add(step);
                    foreach (var cb in tc.Bones)
                    {
                        SortReset(cb.Children);
                        cb.Sorted = true;
                    }
                    break;
                }
                case EvalStepKind.PathConstraint:
                {
                    var pc = PathConstraints[step.Index];
                    var slot = pc.Target;
                    if (slot.Bone != null) SortBone(slot.Bone);
                    if (slot.Attachment is PathAttachment pathAtt && pathAtt.VertexData.Bones != null)
                    {
                        int[] pb = pathAtt.VertexData.Bones;
                        for (int i = 0; i < pb.Length;)
                        {
                            int n = pb[i++];
                            for (int k = 0; k < n; k++)
                                SortBone(Bones[pb[i++]]);
                        }
                    }
                    foreach (var cb in pc.Bones) SortBone(cb);
                    _evalOrder.Add(step);
                    foreach (var cb in pc.Bones)
                    {
                        SortReset(cb.Children);
                        cb.Sorted = true;
                    }
                    break;
                }
            }
        }

        for (int i = 0; i < Bones.Length; i++)
        {
            if (Bones[i].Active) SortBone(Bones[i]);
        }
    }

    public void UpdateWorldTransform(bool disableConstraints = false)
    {
        foreach (var b in Bones)
        {
            b.AX = b.X + b.MotionX;
            b.AY = b.Y + b.MotionY;
            b.ARotation = b.Rotation + b.MotionRotation;
            b.AScaleX = b.ScaleX * b.MotionScaleX;
            b.AScaleY = b.ScaleY * b.MotionScaleY;
            b.AShearX = b.ShearX;
            b.AShearY = b.ShearY;
        }

        if (disableConstraints)
        {
            foreach (var b in Bones)
            {
                if (b.Active) RigEvaluator.UpdateBoneWorldTransform(this, b);
            }
            return;
        }

        foreach (var step in _evalOrder)
        {
            switch (step.Kind)
            {
                case EvalStepKind.Bone:
                    RigEvaluator.UpdateBoneWorldTransform(this, Bones[step.Index]);
                    break;
                case EvalStepKind.IkConstraint:
                    RigEvaluator.ApplyIkConstraint(this, IkConstraints[step.Index]);
                    break;
                case EvalStepKind.TransformConstraint:
                    RigEvaluator.ApplyTransformConstraint(this, TransformConstraints[step.Index]);
                    break;
                case EvalStepKind.PathConstraint:
                    RigEvaluator.ApplyPathConstraint(this, PathConstraints[step.Index]);
                    break;
            }
        }
    }
}
