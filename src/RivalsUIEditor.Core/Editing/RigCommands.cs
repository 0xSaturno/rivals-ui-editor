using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

public readonly record struct BonePose(
    float X, float Y, float Rotation,
    float ScaleX, float ScaleY,
    float ShearX, float ShearY)
{
    public static BonePose FromData(BoneData d) => new(d.X, d.Y, d.Rotation, d.ScaleX, d.ScaleY, d.ShearX, d.ShearY);
    public static BonePose FromState(BoneState s) => new(s.X, s.Y, s.Rotation, s.ScaleX, s.ScaleY, s.ShearX, s.ShearY);

    public void ApplyToData(BoneData d)
    {
        d.X = X; d.Y = Y; d.Rotation = Rotation;
        d.ScaleX = ScaleX; d.ScaleY = ScaleY;
        d.ShearX = ShearX; d.ShearY = ShearY;
    }

    public void ApplyToState(BoneState s)
    {
        s.X = X; s.Y = Y; s.Rotation = Rotation;
        s.ScaleX = ScaleX; s.ScaleY = ScaleY;
        s.ShearX = ShearX; s.ShearY = ShearY;
    }
}

/// <summary>Groups multiple commands into a single atomic undo/redo step.</summary>
public sealed class CompositeCommand : IEditorCommand
{
    private readonly List<IEditorCommand> _commands;
    public string Description { get; }

    public CompositeCommand(string description, IEnumerable<IEditorCommand> commands)
    {
        Description = description;
        _commands = commands.ToList();
    }

    public void Execute()
    {
        for (int i = 0; i < _commands.Count; i++)
            _commands[i].Execute();
    }

    public void Undo()
    {
        for (int i = _commands.Count - 1; i >= 0; i--)
            _commands[i].Undo();
    }
}

/// <summary>
/// Snapshot of a RegionAttachment's bone-local transform for undoable Image Compensation.
/// </summary>
public readonly record struct RegionAttachmentTransform(
    float X, float Y, float Rotation, float ScaleX, float ScaleY)
{
    public static RegionAttachmentTransform FromAttachment(RegionAttachment r)
        => new(r.X, r.Y, r.Rotation, r.ScaleX, r.ScaleY);

    public void ApplyTo(RegionAttachment r)
    {
        r.X = X;
        r.Y = Y;
        r.Rotation = Rotation;
        r.ScaleX = ScaleX;
        r.ScaleY = ScaleY;
        r.UpdateRegion(r.Region);
    }
}

/// <summary>
/// Snapshot of a PointAttachment's bone-local transform for undoable Image Compensation.
/// </summary>
public readonly record struct PointAttachmentTransform(float X, float Y, float Rotation)
{
    public static PointAttachmentTransform FromAttachment(PointAttachment p)
        => new(p.X, p.Y, p.Rotation);

    public void ApplyTo(PointAttachment p)
    {
        p.X = X;
        p.Y = Y;
        p.Rotation = Rotation;
    }
}

/// <summary>
/// Invertible delta of attachment adjustments computed by Image Compensation so attached
/// images, meshes, clipping masks, paths, bounding boxes, and points stay frozen in world space.
/// </summary>
public sealed class ImageCompensationDelta
{
    public static readonly ImageCompensationDelta Empty = new();

    public List<(RegionAttachment Attachment, RegionAttachmentTransform Before, RegionAttachmentTransform After)> Regions { get; } = new();
    public List<(PointAttachment Attachment, PointAttachmentTransform Before, PointAttachmentTransform After)> Points { get; } = new();
    public List<(VertexData VertexData, float[] Before, float[] After)> Vertices { get; } = new();

    public bool IsEmpty => Regions.Count == 0 && Points.Count == 0 && Vertices.Count == 0;
    public int TotalCount => Regions.Count + Points.Count + Vertices.Count;

    public void ApplyAfter()
    {
        foreach (var (r, _, after) in Regions)
            after.ApplyTo(r);
        foreach (var (p, _, after) in Points)
            after.ApplyTo(p);
        foreach (var (vd, _, after) in Vertices)
            vd.Vertices = (float[])after.Clone();
    }

    public void ApplyBefore()
    {
        foreach (var (r, before, _) in Regions)
            before.ApplyTo(r);
        foreach (var (p, before, _) in Points)
            before.ApplyTo(p);
        foreach (var (vd, before, _) in Vertices)
            vd.Vertices = (float[])before.Clone();
    }

    internal bool MatchesTargets(ImageCompensationDelta other)
    {
        if (Regions.Count != other.Regions.Count ||
            Points.Count != other.Points.Count ||
            Vertices.Count != other.Vertices.Count)
            return false;

        for (int i = 0; i < Regions.Count; i++)
            if (!ReferenceEquals(Regions[i].Attachment, other.Regions[i].Attachment))
                return false;
        for (int i = 0; i < Points.Count; i++)
            if (!ReferenceEquals(Points[i].Attachment, other.Points[i].Attachment))
                return false;
        for (int i = 0; i < Vertices.Count; i++)
            if (!ReferenceEquals(Vertices[i].VertexData, other.Vertices[i].VertexData))
                return false;
        return true;
    }

    internal void MergeAfterFrom(ImageCompensationDelta other)
    {
        for (int i = 0; i < Regions.Count; i++)
            Regions[i] = (Regions[i].Attachment, Regions[i].Before, other.Regions[i].After);
        for (int i = 0; i < Points.Count; i++)
            Points[i] = (Points[i].Attachment, Points[i].Before, other.Points[i].After);
        for (int i = 0; i < Vertices.Count; i++)
            Vertices[i] = (Vertices[i].VertexData, Vertices[i].Before, other.Vertices[i].After);
    }
}

/// <summary>
/// Mutates one or more bones' bind-pose transforms (Rig Mode) with optional Bone Compensation
/// (pins child bones in world space) and/or Image Compensation (pins attached images/meshes in world space).
/// </summary>
public sealed class EditBoneBindPoseCommand : IEditorCommand
{
    private readonly RigDocument _doc;
    private readonly List<(int BoneIndex, BonePose Before, BonePose After)> _entries;
    private readonly ImageCompensationDelta? _imageCompensation;
    public string Description { get; }

    public EditBoneBindPoseCommand(
        string description,
        RigDocument doc,
        List<(int BoneIndex, BonePose Before, BonePose After)> entries,
        ImageCompensationDelta? imageCompensation = null)
    {
        Description = description;
        _doc = doc;
        _entries = entries;
        _imageCompensation = imageCompensation is { IsEmpty: false } ? imageCompensation : null;
    }

    public void Execute()
    {
        foreach (var (idx, _, after) in _entries)
            if (idx >= 0 && idx < _doc.Bones.Count)
                after.ApplyToData(_doc.Bones[idx]);
        _imageCompensation?.ApplyAfter();
    }

    public void Undo()
    {
        foreach (var (idx, before, _) in _entries)
            if (idx >= 0 && idx < _doc.Bones.Count)
                before.ApplyToData(_doc.Bones[idx]);
        _imageCompensation?.ApplyBefore();
    }

    public bool CanMerge(IEditorCommand next)
    {
        if (next is not EditBoneBindPoseCommand other) return false;
        if (other.Description != Description) return false;
        if (other._entries.Count != _entries.Count || _entries.Count == 0) return false;
        for (int i = 0; i < _entries.Count; i++)
            if (other._entries[i].BoneIndex != _entries[i].BoneIndex)
                return false;

        if (_imageCompensation == null && other._imageCompensation == null) return true;
        if (_imageCompensation == null || other._imageCompensation == null) return false;
        return _imageCompensation.MatchesTargets(other._imageCompensation);
    }

    public void Merge(IEditorCommand next)
    {
        var other = (EditBoneBindPoseCommand)next;
        for (int i = 0; i < _entries.Count; i++)
            _entries[i] = (_entries[i].BoneIndex, _entries[i].Before, other._entries[i].After);
        if (_imageCompensation != null && other._imageCompensation != null)
            _imageCompensation.MergeAfterFrom(other._imageCompensation);
    }
}

/// <summary>
/// Mutates bone metadata in Rig Mode (Name, Length, TransformMode).
/// </summary>
public sealed class EditBonePropertiesCommand : IEditorCommand
{
    private readonly BoneData _bone;
    private readonly string _oldName, _newName;
    private readonly float _oldLen, _newLen;
    private readonly TransformMode _oldMode, _newMode;
    public string Description => $"Edit Bone '{_newName}'";

    public EditBonePropertiesCommand(BoneData bone, string newName, float newLength, TransformMode newMode)
    {
        _bone = bone;
        _oldName = bone.Name; _newName = newName;
        _oldLen = bone.Length; _newLen = newLength;
        _oldMode = bone.TransformMode; _newMode = newMode;
    }

    public void Execute()
    {
        _bone.Name = _newName;
        _bone.Length = _newLen;
        _bone.TransformMode = _newMode;
    }

    public void Undo()
    {
        _bone.Name = _oldName;
        _bone.Length = _oldLen;
        _bone.TransformMode = _oldMode;
    }
}

public sealed class RenameSlotCommand : IEditorCommand
{
    private readonly SlotData _slot;
    private readonly string _oldName;
    private readonly string _newName;
    public string Description => $"Rename Layer '{_oldName}' -> '{_newName}'";

    public RenameSlotCommand(SlotData slot, string newName)
    {
        _slot = slot;
        _oldName = slot.Name;
        _newName = newName;
    }

    public void Execute() => _slot.Name = _newName;
    public void Undo() => _slot.Name = _oldName;
}

/// <summary>
/// Snapshot-based invertible mutation of a BoneTimeline (key upsert, delete, move, Bezier handle edit, curve preset).
/// Handles creating/removing the timeline on the AnimationData if it was newly added or emptied.
/// </summary>
public sealed class BoneTimelineMutationCommand : IEditorCommand
{
    private readonly AnimationData _anim;
    private readonly BoneTimeline _timeline;
    private readonly bool _wasPresentBefore;
    private readonly BoneTimelineSnapshot _before;
    private BoneTimelineSnapshot _after;
    public string Description { get; }

    public BoneTimelineMutationCommand(
        string description,
        AnimationData anim,
        BoneTimeline timeline,
        bool wasPresentBefore,
        BoneTimelineSnapshot before,
        BoneTimelineSnapshot after)
    {
        Description = description;
        _anim = anim;
        _timeline = timeline;
        _wasPresentBefore = wasPresentBefore;
        _before = before;
        _after = after;
    }

    public void Execute()
    {
        TimelineEditor.Restore(_timeline, _after);
        if (_timeline.Times.Length == 0)
            _anim.Timelines.Remove(_timeline);
        else if (!_anim.Timelines.Contains(_timeline))
            _anim.Timelines.Add(_timeline);
        _anim.RecomputeDuration();
    }

    public void Undo()
    {
        TimelineEditor.Restore(_timeline, _before);
        if (!_wasPresentBefore || _timeline.Times.Length == 0)
            _anim.Timelines.Remove(_timeline);
        else if (!_anim.Timelines.Contains(_timeline))
            _anim.Timelines.Add(_timeline);
        _anim.RecomputeDuration();
    }

    public bool CanMerge(IEditorCommand next)
        => next is BoneTimelineMutationCommand other
           && ReferenceEquals(other._timeline, _timeline)
           && other.Description == Description;

    public void Merge(IEditorCommand next)
    {
        _after = ((BoneTimelineMutationCommand)next)._after;
    }
}

/// <summary>
/// Snapshot-based invertible mutation of a SlotAttachmentTimeline (layer visibility / attachment swap keys).
/// </summary>
public sealed class SlotAttachmentTimelineMutationCommand : IEditorCommand
{
    private readonly AnimationData _anim;
    private readonly SlotAttachmentTimeline _timeline;
    private readonly bool _wasPresentBefore;
    private readonly SlotAttachmentTimelineSnapshot _before;
    private SlotAttachmentTimelineSnapshot _after;
    public string Description { get; }

    public SlotAttachmentTimelineMutationCommand(
        string description,
        AnimationData anim,
        SlotAttachmentTimeline timeline,
        bool wasPresentBefore,
        SlotAttachmentTimelineSnapshot before,
        SlotAttachmentTimelineSnapshot after)
    {
        Description = description;
        _anim = anim;
        _timeline = timeline;
        _wasPresentBefore = wasPresentBefore;
        _before = before;
        _after = after;
    }

    public void Execute()
    {
        TimelineEditor.Restore(_timeline, _after);
        if (_timeline.Times.Length == 0)
            _anim.Timelines.Remove(_timeline);
        else if (!_anim.Timelines.Contains(_timeline))
            _anim.Timelines.Add(_timeline);
        _anim.RecomputeDuration();
    }

    public void Undo()
    {
        TimelineEditor.Restore(_timeline, _before);
        if (!_wasPresentBefore || _timeline.Times.Length == 0)
            _anim.Timelines.Remove(_timeline);
        else if (!_anim.Timelines.Contains(_timeline))
            _anim.Timelines.Add(_timeline);
        _anim.RecomputeDuration();
    }

    public bool CanMerge(IEditorCommand next)
        => next is SlotAttachmentTimelineMutationCommand other
           && ReferenceEquals(other._timeline, _timeline)
           && other.Description == Description;

    public void Merge(IEditorCommand next)
    {
        _after = ((SlotAttachmentTimelineMutationCommand)next)._after;
    }
}

/// <summary>
/// Edits a Slot's bind-pose color, blend mode, and default attachment.
/// </summary>
public sealed class EditSlotPropertiesCommand : IEditorCommand
{
    private readonly SlotData _slot;
    private readonly Color4 _oldColor, _newColor;
    private readonly SlotBlendMode _oldBlend, _newBlend;
    private readonly string? _oldAtt, _newAtt;
    public string Description => $"Edit Slot '{_slot.Name}'";

    public EditSlotPropertiesCommand(SlotData slot, Color4 newColor, SlotBlendMode newBlend, string? newAttachment)
    {
        _slot = slot;
        _oldColor = slot.Color; _newColor = newColor;
        _oldBlend = slot.BlendMode; _newBlend = newBlend;
        _oldAtt = slot.AttachmentName; _newAtt = newAttachment;
    }

    public void Execute()
    {
        _slot.Color = _newColor;
        _slot.BlendMode = _newBlend;
        _slot.AttachmentName = _newAtt;
    }

    public void Undo()
    {
        _slot.Color = _oldColor;
        _slot.BlendMode = _oldBlend;
        _slot.AttachmentName = _oldAtt;
    }
}

/// <summary>
/// Reorders a slot in Rig Mode (atomically re-indexing all Skins, Timelines, PathConstraints, and ClippingAttachments).
/// </summary>
public sealed class ReorderSlotCommand : IEditorCommand
{
    private readonly RigDocument _doc;
    private readonly int _fromIndex;
    private readonly int _toIndex;
    public string Description { get; }

    public ReorderSlotCommand(RigDocument doc, int fromIndex, int toIndex)
    {
        _doc = doc;
        _fromIndex = fromIndex;
        _toIndex = toIndex;
        string name = fromIndex >= 0 && fromIndex < doc.Slots.Count ? doc.Slots[fromIndex].Name : $"slot#{fromIndex}";
        Description = $"Draw Order '{name}' ({fromIndex} -> {toIndex})";
    }

    public void Execute() => MoveSlot(_doc, _fromIndex, _toIndex);
    public void Undo() => MoveSlot(_doc, _toIndex, _fromIndex);

    private static void MoveSlot(RigDocument doc, int from, int to)
    {
        int count = doc.Slots.Count;
        if (from == to || from < 0 || from >= count || to < 0 || to >= count) return;

        var order = new List<int>(count);
        for (int i = 0; i < count; i++) order.Add(i);
        order.RemoveAt(from);
        order.Insert(to, from);

        var oldToNew = new int[count];
        for (int newIdx = 0; newIdx < count; newIdx++)
            oldToNew[order[newIdx]] = newIdx;

        ApplySlotPermutation(doc, oldToNew);
    }

    internal static void ApplySlotPermutation(RigDocument doc, int[] oldToNew)
    {
        int count = doc.Slots.Count;
        if (oldToNew.Length != count) return;

        var reordered = new SlotData[count];
        for (int oldIdx = 0; oldIdx < count; oldIdx++)
        {
            int newIdx = oldToNew[oldIdx];
            var slot = doc.Slots[oldIdx];
            slot.Index = newIdx;
            reordered[newIdx] = slot;
        }
        doc.Slots.Clear();
        doc.Slots.AddRange(reordered);

        // Re-index Skins & ClippingAttachments
        foreach (var skin in doc.Skins)
        {
            var remapped = new Dictionary<int, Dictionary<string, RigAttachment>>(skin.Attachments.Count);
            foreach (var kv in skin.Attachments)
            {
                int mapped = kv.Key >= 0 && kv.Key < count ? oldToNew[kv.Key] : kv.Key;
                remapped[mapped] = kv.Value;

                foreach (var att in kv.Value.Values)
                {
                    if (att is ClippingAttachment clip && clip.EndSlotIndex >= 0 && clip.EndSlotIndex < count)
                        clip.EndSlotIndex = oldToNew[clip.EndSlotIndex];
                }
            }
            skin.Attachments.Clear();
            foreach (var kv in remapped) skin.Attachments[kv.Key] = kv.Value;
        }

        // Re-index PathConstraints
        foreach (var pc in doc.PathConstraints)
            if (pc.TargetSlotIndex >= 0 && pc.TargetSlotIndex < count)
                pc.TargetSlotIndex = oldToNew[pc.TargetSlotIndex];

        // Re-index GIF MediaClips
        foreach (var clip in doc.MediaClips)
            if (clip.SlotIndex >= 0 && clip.SlotIndex < count)
                clip.SlotIndex = oldToNew[clip.SlotIndex];
        foreach (var layer in doc.MotionLayers)
            if (layer.SlotIndex >= 0 && layer.SlotIndex < count)
                layer.SlotIndex = oldToNew[layer.SlotIndex];

        // Re-index Timelines
        foreach (var anim in doc.Animations)
        {
            foreach (var tl in anim.Timelines)
            {
                switch (tl)
                {
                    case SlotAttachmentTimeline sat when sat.SlotIndex >= 0 && sat.SlotIndex < count:
                        sat.SlotIndex = oldToNew[sat.SlotIndex];
                        break;
                    case SlotColorTimeline sct when sct.SlotIndex >= 0 && sct.SlotIndex < count:
                        sct.SlotIndex = oldToNew[sct.SlotIndex];
                        break;
                    case DeformTimeline dt when dt.SlotIndex >= 0 && dt.SlotIndex < count:
                        dt.SlotIndex = oldToNew[dt.SlotIndex];
                        break;
                    case DrawOrderTimeline dot:
                        foreach (var k in dot.Keys)
                        {
                            if (k.DrawOrder == null) continue;
                            // Layers added after the key was made are missing from it; they draw on top.
                            k.DrawOrder = k.DrawOrder
                                .Concat(Enumerable.Range(0, count).Skip(k.DrawOrder.Length))
                                .Where(i => i >= 0 && i < count)
                                .Select(i => oldToNew[i])
                                .ToArray();
                            k.RawOffsets.Clear(); // relative to the old layer order; the writers recompute them
                        }
                        break;
                }
            }
        }
    }
}

/// <summary>
/// Atomically reorders one or more slots via a permutation map (used by drag-and-drop and multi-select reorder).
/// </summary>
public sealed class ReorderSlotsCommand : IEditorCommand
{
    private readonly RigDocument _doc;
    private readonly int[] _forwardMap;
    private readonly int[] _inverseMap;
    public string Description { get; }

    public ReorderSlotsCommand(RigDocument doc, int[] oldToNew, string description)
    {
        _doc = doc;
        _forwardMap = (int[])oldToNew.Clone();
        _inverseMap = new int[oldToNew.Length];
        for (int i = 0; i < oldToNew.Length; i++)
            _inverseMap[oldToNew[i]] = i;
        Description = description;
    }

    public void Execute() => ReorderSlotCommand.ApplySlotPermutation(_doc, _forwardMap);
    public void Undo() => ReorderSlotCommand.ApplySlotPermutation(_doc, _inverseMap);
}

/// <summary>
/// Undoable WYSIWYG visibility toggle for one or more slots.
/// </summary>
public sealed class SetSlotsHiddenCommand : IEditorCommand
{
    private readonly RigDocument _doc;
    private readonly List<(int SlotIndex, bool OldHidden, bool NewHidden)> _changes;
    public string Description { get; }

    public SetSlotsHiddenCommand(RigDocument doc, List<(int SlotIndex, bool OldHidden, bool NewHidden)> changes, string description)
    {
        _doc = doc;
        _changes = changes;
        Description = description;
    }

    public void Execute()
    {
        foreach (var (idx, _, newHidden) in _changes)
            if (idx >= 0 && idx < _doc.Slots.Count)
                _doc.Slots[idx].IsHidden = newHidden;
    }

    public void Undo()
    {
        foreach (var (idx, oldHidden, _) in _changes)
            if (idx >= 0 && idx < _doc.Slots.Count)
                _doc.Slots[idx].IsHidden = oldHidden;
    }
}

/// <summary>
/// Edits IK constraint mix/softness/bend/compress/stretch in Rig Mode.
/// </summary>
public sealed class EditIkConstraintCommand : IEditorCommand
{
    private readonly IkConstraintData _ik;
    private readonly float _oldMix, _newMix, _oldSoft, _newSoft;
    private readonly sbyte _oldBend, _newBend;
    private readonly bool _oldComp, _newComp, _oldStretch, _newStretch;
    public string Description => $"Edit IK '{_ik.Name}'";

    public EditIkConstraintCommand(IkConstraintData ik, float mix, float softness, sbyte bend, bool compress, bool stretch)
    {
        _ik = ik;
        _oldMix = ik.Mix; _newMix = mix;
        _oldSoft = ik.Softness; _newSoft = softness;
        _oldBend = ik.BendDirection; _newBend = bend;
        _oldComp = ik.Compress; _newComp = compress;
        _oldStretch = ik.Stretch; _newStretch = stretch;
    }

    public void Execute()
    {
        _ik.Mix = _newMix; _ik.Softness = _newSoft; _ik.BendDirection = _newBend;
        _ik.Compress = _newComp; _ik.Stretch = _newStretch;
    }

    public void Undo()
    {
        _ik.Mix = _oldMix; _ik.Softness = _oldSoft; _ik.BendDirection = _oldBend;
        _ik.Compress = _oldComp; _ik.Stretch = _oldStretch;
    }
}

/// <summary>
/// Edits Transform constraint mix values in Rig Mode.
/// </summary>
public sealed class EditTransformConstraintCommand : IEditorCommand
{
    private readonly TransformConstraintData _tc;
    private readonly float _oR, _oX, _oY, _oSX, _oSY, _oShY;
    private readonly float _nR, _nX, _nY, _nSX, _nSY, _nShY;
    public string Description => $"Edit Transform '{_tc.Name}'";

    public EditTransformConstraintCommand(
        TransformConstraintData tc,
        float mixRotate, float mixX, float mixY, float mixScaleX, float mixScaleY, float mixShearY)
    {
        _tc = tc;
        _oR = tc.MixRotate; _oX = tc.MixX; _oY = tc.MixY; _oSX = tc.MixScaleX; _oSY = tc.MixScaleY; _oShY = tc.MixShearY;
        _nR = mixRotate; _nX = mixX; _nY = mixY; _nSX = mixScaleX; _nSY = mixScaleY; _nShY = mixShearY;
    }

    public void Execute()
    {
        _tc.MixRotate = _nR; _tc.MixX = _nX; _tc.MixY = _nY;
        _tc.MixScaleX = _nSX; _tc.MixScaleY = _nSY; _tc.MixShearY = _nShY;
    }

    public void Undo()
    {
        _tc.MixRotate = _oR; _tc.MixX = _oX; _tc.MixY = _oY;
        _tc.MixScaleX = _oSX; _tc.MixScaleY = _oSY; _tc.MixShearY = _oShY;
    }
}

/// <summary>
/// Helper to compute Bone Compensation child deltas when moving/rotating/scaling a parent bone in Rig Mode.
/// </summary>
public static class BoneCompensationHelper
{
    public static List<(int BoneIndex, BonePose Before, BonePose After)> ComputeBoneEditWithCompensation(
        RigDocument doc,
        int boneIndex,
        BonePose beforePose,
        BonePose afterPose,
        bool compensateChildren)
    {
        var list = new List<(int, BonePose, BonePose)> { (boneIndex, beforePose, afterPose) };
        if (!compensateChildren) return list;

        // Collect direct children
        var childIndices = new List<int>();
        for (int i = 0; i < doc.Bones.Count; i++)
            if (doc.Bones[i].ParentIndex == boneIndex)
                childIndices.Add(i);

        if (childIndices.Count == 0) return list;

        // Evaluate world transforms BEFORE edit
        var beforeRig = new RigState(doc);
        beforeRig.SetToSetupPose();
        beforePose.ApplyToState(beforeRig.Bones[boneIndex]);
        beforeRig.UpdateWorldTransform(disableConstraints: true);

        var childWorlds = new List<(int idx, BonePose origLocal, float wx, float wy, float wRot, float wSx, float wSy)>();
        foreach (int ci in childIndices)
        {
            var cb = beforeRig.Bones[ci];
            childWorlds.Add((ci, BonePose.FromData(doc.Bones[ci]), cb.WorldX, cb.WorldY, cb.WorldRotationX, cb.WorldScaleX, cb.WorldScaleY));
        }

        // Evaluate parent world transform AFTER edit
        var afterRig = new RigState(doc);
        afterRig.SetToSetupPose();
        afterPose.ApplyToState(afterRig.Bones[boneIndex]);
        afterRig.UpdateWorldTransform(disableConstraints: true);
        var newParent = afterRig.Bones[boneIndex];

        foreach (var (ci, origLocal, wx, wy, wRot, wSx, wSy) in childWorlds)
        {
            newParent.WorldToLocal(wx, wy, out float lx, out float ly);
            float lRot = newParent.WorldToLocalRotation(wRot);
            float pSx = MathF.Max(1e-4f, newParent.WorldScaleX);
            float pSy = MathF.Max(1e-4f, newParent.WorldScaleY);
            float lSx = origLocal.ScaleX < 0 ? -(wSx / pSx) : (wSx / pSx);
            float lSy = origLocal.ScaleY < 0 ? -(wSy / pSy) : (wSy / pSy);

            var compPose = new BonePose(lx, ly, lRot, lSx, lSy, origLocal.ShearX, origLocal.ShearY);
            list.Add((ci, origLocal, compPose));
        }

        return list;
    }

    public static List<(int BoneIndex, BonePose Before, BonePose After)> ComputeMultiBoneEditWithCompensation(
        RigDocument doc,
        IReadOnlyList<(int BoneIndex, BonePose Before, BonePose After)> edits,
        bool compensateChildren)
    {
        var result = new List<(int BoneIndex, BonePose Before, BonePose After)>(edits.Count);
        if (edits.Count == 0) return result;
        if (!compensateChildren)
        {
            result.AddRange(edits);
            return result;
        }

        var editedSet = new HashSet<int>();
        foreach (var e in edits)
            editedSet.Add(e.BoneIndex);

        var childToParent = new List<(int ChildIndex, int ParentIndex)>();
        for (int i = 0; i < doc.Bones.Count; i++)
        {
            int p = doc.Bones[i].ParentIndex;
            if (p >= 0 && editedSet.Contains(p) && !editedSet.Contains(i))
                childToParent.Add((i, p));
        }

        result.AddRange(edits);
        if (childToParent.Count == 0) return result;

        var beforeRig = new RigState(doc);
        beforeRig.SetToSetupPose();
        foreach (var (idx, before, _) in edits)
            if (idx >= 0 && idx < beforeRig.Bones.Length)
                before.ApplyToState(beforeRig.Bones[idx]);
        beforeRig.UpdateWorldTransform(disableConstraints: true);

        var afterRig = new RigState(doc);
        afterRig.SetToSetupPose();
        foreach (var (idx, _, after) in edits)
            if (idx >= 0 && idx < afterRig.Bones.Length)
                after.ApplyToState(afterRig.Bones[idx]);
        afterRig.UpdateWorldTransform(disableConstraints: true);

        foreach (var (ci, pi) in childToParent)
        {
            var origLocal = BonePose.FromData(doc.Bones[ci]);
            var cb = beforeRig.Bones[ci];
            var newParent = afterRig.Bones[pi];
            newParent.WorldToLocal(cb.WorldX, cb.WorldY, out float lx, out float ly);
            float lRot = newParent.WorldToLocalRotation(cb.WorldRotationX);
            float pSx = MathF.Max(1e-4f, newParent.WorldScaleX);
            float pSy = MathF.Max(1e-4f, newParent.WorldScaleY);
            float lSx = origLocal.ScaleX < 0 ? -(cb.WorldScaleX / pSx) : (cb.WorldScaleX / pSx);
            float lSy = origLocal.ScaleY < 0 ? -(cb.WorldScaleY / pSy) : (cb.WorldScaleY / pSy);
            result.Add((ci, origLocal, new BonePose(lx, ly, lRot, lSx, lSy, origLocal.ShearX, origLocal.ShearY)));
        }

        return result;
    }
}

/// <summary>
/// Computes counter-transforms for all attachments (Region, Point, unweighted/weighted Mesh/Clipping/Path/BoundingBox)
/// so artwork stays visually frozen in world space when moving, rotating, or scaling bones in Rig Mode.
/// </summary>
public static class ImageCompensationHelper
{
    private const float DegToRad = MathF.PI / 180f;
    private const float RadToDeg = 180f / MathF.PI;

    public static ImageCompensationDelta ComputeImageCompensation(
        RigDocument doc,
        IReadOnlyList<(int BoneIndex, BonePose Before, BonePose After)> boneEntries)
    {
        if (boneEntries.Count == 0 || doc.Bones.Count == 0)
            return ImageCompensationDelta.Empty;

        var beforeRig = new RigState(doc);
        beforeRig.SetToSetupPose();
        foreach (var (idx, before, _) in boneEntries)
            if (idx >= 0 && idx < beforeRig.Bones.Length)
                before.ApplyToState(beforeRig.Bones[idx]);
        beforeRig.UpdateWorldTransform(disableConstraints: true);

        var afterRig = new RigState(doc);
        afterRig.SetToSetupPose();
        foreach (var (idx, _, after) in boneEntries)
            if (idx >= 0 && idx < afterRig.Bones.Length)
                after.ApplyToState(afterRig.Bones[idx]);
        afterRig.UpdateWorldTransform(disableConstraints: true);

        return ComputeImageCompensation(doc, beforeRig, afterRig);
    }

    public static ImageCompensationDelta ComputeImageCompensation(
        RigDocument doc,
        RigState beforeRig,
        RigState afterRig)
    {
        var changedBones = new HashSet<int>();
        int boneCount = Math.Min(doc.Bones.Count, Math.Min(beforeRig.Bones.Length, afterRig.Bones.Length));
        for (int i = 0; i < boneCount; i++)
        {
            var ob = beforeRig.Bones[i];
            var nb = afterRig.Bones[i];
            float detNew = nb.A * nb.D - nb.B * nb.C;
            if (MathF.Abs(detNew) < 1e-10f)
                continue;

            if (MathF.Abs(ob.A - nb.A) > 1e-6f ||
                MathF.Abs(ob.B - nb.B) > 1e-6f ||
                MathF.Abs(ob.C - nb.C) > 1e-6f ||
                MathF.Abs(ob.D - nb.D) > 1e-6f ||
                MathF.Abs(ob.WorldX - nb.WorldX) > 1e-5f ||
                MathF.Abs(ob.WorldY - nb.WorldY) > 1e-5f)
            {
                changedBones.Add(i);
            }
        }

        if (changedBones.Count == 0)
            return ImageCompensationDelta.Empty;

        var delta = new ImageCompensationDelta();
        var seenRegions = new HashSet<RegionAttachment>(ReferenceEqualityComparer.Instance);
        var seenPoints = new HashSet<PointAttachment>(ReferenceEqualityComparer.Instance);
        var seenVertexData = new HashSet<VertexData>(ReferenceEqualityComparer.Instance);

        foreach (var skin in doc.Skins)
        {
            foreach (var (slotIndex, slotMap) in skin.Attachments)
            {
                if (slotIndex < 0 || slotIndex >= doc.Slots.Count) continue;
                int slotBoneIdx = doc.Slots[slotIndex].BoneIndex;

                foreach (var att in slotMap.Values)
                {
                    if (att is RegionAttachment reg)
                    {
                        if (!changedBones.Contains(slotBoneIdx) || !seenRegions.Add(reg))
                            continue;

                        var beforeT = RegionAttachmentTransform.FromAttachment(reg);
                        var afterT = ComputeCompensatedRegion(reg, beforeRig.Bones[slotBoneIdx], afterRig.Bones[slotBoneIdx]);
                        if (afterT != beforeT)
                            delta.Regions.Add((reg, beforeT, afterT));
                    }
                    else if (att is PointAttachment pt)
                    {
                        if (!changedBones.Contains(slotBoneIdx) || !seenPoints.Add(pt))
                            continue;

                        var beforeT = PointAttachmentTransform.FromAttachment(pt);
                        var ob = beforeRig.Bones[slotBoneIdx];
                        var nb = afterRig.Bones[slotBoneIdx];
                        ob.LocalToWorld(pt.X, pt.Y, out float wx, out float wy);
                        nb.WorldToLocal(wx, wy, out float nx, out float ny);
                        float nRot = nb.WorldToLocalRotation(ob.LocalToWorldRotation(pt.Rotation));
                        var afterT = new PointAttachmentTransform(nx, ny, nRot);
                        if (afterT != beforeT)
                            delta.Points.Add((pt, beforeT, afterT));
                    }
                    else if (att is VertexAttachment va)
                    {
                        var vd = va.VertexData;
                        if (vd.Vertices.Length == 0 || !seenVertexData.Add(vd))
                            continue;

                        if (!vd.IsWeighted)
                        {
                            if (!changedBones.Contains(slotBoneIdx))
                                continue;

                            var ob = beforeRig.Bones[slotBoneIdx];
                            var nb = afterRig.Bones[slotBoneIdx];
                            var beforeVerts = (float[])vd.Vertices.Clone();
                            var afterVerts = (float[])vd.Vertices.Clone();
                            int len = Math.Min(afterVerts.Length, vd.WorldVerticesLength);
                            for (int i = 0; i + 1 < len; i += 2)
                            {
                                ob.LocalToWorld(beforeVerts[i], beforeVerts[i + 1], out float wx, out float wy);
                                nb.WorldToLocal(wx, wy, out float nlx, out float nly);
                                afterVerts[i] = nlx;
                                afterVerts[i + 1] = nly;
                            }
                            delta.Vertices.Add((vd, beforeVerts, afterVerts));
                        }
                        else if (vd.Bones != null)
                        {
                            var bones = vd.Bones;
                            var verts = vd.Vertices;
                            bool touchesChanged = false;
                            int v = 0;
                            for (int w = 0; w < vd.WorldVerticesLength && v < bones.Length; w += 2)
                            {
                                int nn = bones[v++];
                                for (int k = 0; k < nn && v < bones.Length; k++)
                                {
                                    if (changedBones.Contains(bones[v++]))
                                        touchesChanged = true;
                                }
                            }

                            if (!touchesChanged) continue;

                            var beforeVerts = (float[])verts.Clone();
                            var afterVerts = (float[])verts.Clone();
                            v = 0;
                            int bi = 0;
                            for (int w = 0; w < vd.WorldVerticesLength && v < bones.Length; w += 2)
                            {
                                int nn = bones[v++];
                                for (int k = 0; k < nn && v < bones.Length && bi + 2 < afterVerts.Length; k++)
                                {
                                    int bIdx = bones[v++];
                                    if (changedBones.Contains(bIdx))
                                    {
                                        var ob = beforeRig.Bones[bIdx];
                                        var nb = afterRig.Bones[bIdx];
                                        ob.LocalToWorld(beforeVerts[bi], beforeVerts[bi + 1], out float wx, out float wy);
                                        nb.WorldToLocal(wx, wy, out float nlx, out float nly);
                                        afterVerts[bi] = nlx;
                                        afterVerts[bi + 1] = nly;
                                    }
                                    bi += 3;
                                }
                            }
                            delta.Vertices.Add((vd, beforeVerts, afterVerts));
                        }
                    }
                }
            }
        }

        return delta.IsEmpty ? ImageCompensationDelta.Empty : delta;
    }

    private static RegionAttachmentTransform ComputeCompensatedRegion(
        RegionAttachment reg,
        BoneState oldBone,
        BoneState newBone)
    {
        oldBone.LocalToWorld(reg.X, reg.Y, out float wx, out float wy);
        newBone.WorldToLocal(wx, wy, out float newX, out float newY);

        float det = newBone.A * newBone.D - newBone.B * newBone.C;
        if (MathF.Abs(det) < 1e-10f)
            return new RegionAttachmentTransform(newX, newY, reg.Rotation, reg.ScaleX, reg.ScaleY);

        float invDet = 1f / det;
        float rad = reg.Rotation * DegToRad;
        float cosR = MathF.Cos(rad);
        float sinR = MathF.Sin(rad);

        // Old region basis axes in world space:
        // col0 = M_old * (cosR * ScaleX, sinR * ScaleX)
        // col1 = M_old * (-sinR * ScaleY, cosR * ScaleY)
        float oldX0 = cosR * reg.ScaleX;
        float oldY0 = sinR * reg.ScaleX;
        float wxX = oldBone.A * oldX0 + oldBone.B * oldY0;
        float wyX = oldBone.C * oldX0 + oldBone.D * oldY0;

        float oldX1 = -sinR * reg.ScaleY;
        float oldY1 = cosR * reg.ScaleY;
        float wxY = oldBone.A * oldX1 + oldBone.B * oldY1;
        float wyY = oldBone.C * oldX1 + oldBone.D * oldY1;

        // Transform world basis vectors into newBone local space: inv(M_new) * col
        float lxX = (wxX * newBone.D - wyX * newBone.B) * invDet;
        float lyX = (wyX * newBone.A - wxX * newBone.C) * invDet;
        float lxY = (wxY * newBone.D - wyY * newBone.B) * invDet;
        float lyY = (wyY * newBone.A - wxY * newBone.C) * invDet;

        float lenX = float.Hypot(lxX, lyX);
        float lenY = float.Hypot(lxY, lyY);

        float newScaleX;
        float newRot;
        float cosNew;
        float sinNew;
        if (lenX > 1e-6f)
        {
            newScaleX = reg.ScaleX < 0f ? -lenX : lenX;
            cosNew = lxX / newScaleX;
            sinNew = lyX / newScaleX;
            newRot = MathF.Atan2(sinNew, cosNew) * RadToDeg;
        }
        else
        {
            newScaleX = reg.ScaleX;
            newRot = newBone.WorldToLocalRotation(oldBone.LocalToWorldRotation(reg.Rotation));
            float nRad = newRot * DegToRad;
            cosNew = MathF.Cos(nRad);
            sinNew = MathF.Sin(nRad);
        }

        float newScaleY;
        if (lenY > 1e-6f)
        {
            float dotY = lxY * (-sinNew) + lyY * cosNew;
            float signY = MathF.Abs(dotY) > 1e-6f
                ? (dotY < 0f ? -1f : 1f)
                : (reg.ScaleY < 0f ? -1f : 1f);
            newScaleY = signY * lenY;
        }
        else
        {
            newScaleY = reg.ScaleY;
        }

        return new RegionAttachmentTransform(newX, newY, newRot, newScaleX, newScaleY);
    }
}

/// <summary>Swaps the whole atlas for a repacked one (sprite replace, repack from folder).</summary>
public sealed class ReplaceAtlasCommand : IEditorCommand
{
    private readonly RigDocument _doc;
    private readonly AtlasDocument? _oldAtlas;
    private readonly AtlasDocument _newAtlas;
    public string Description { get; }
    public long HeldBytes => _oldAtlas?.PixelBytes ?? 0;

    public ReplaceAtlasCommand(RigDocument doc, AtlasDocument newAtlas, string description = "Repack Atlas")
    {
        _doc = doc;
        _oldAtlas = doc.Atlas;
        _newAtlas = newAtlas;
        Description = description;
        doc.LinkToGameTextures(newAtlas);
    }

    public void Execute() => Apply(_newAtlas);
    public void Undo() => Apply(_oldAtlas);

    private void Apply(AtlasDocument? atlas)
    {
        _doc.Atlas = atlas;
        _doc.BindAtlasRegions();
    }
}

/// <summary>
/// Replaces the full pixel buffer &amp; dimensions of a single AtlasPage in-place (for recolor mods &amp; custom textures)
/// while preserving all atlas region definitions and normalized UVs. Fully undoable / redoable.
/// </summary>
public sealed class ReplaceAtlasPageTextureCommand : IEditorCommand
{
    private readonly AtlasPage _page;
    private readonly byte[]? _oldRgba;
    private readonly int _oldWidth;
    private readonly int _oldHeight;
    private readonly string _oldPixelFormat;
    private readonly string? _oldError;

    private readonly byte[] _newRgba;
    private readonly int _newWidth;
    private readonly int _newHeight;
    private readonly string _newPixelFormat;

    public string Description { get; }
    public long HeldBytes => _oldRgba?.Length ?? 0;

    public ReplaceAtlasPageTextureCommand(
        AtlasPage page,
        byte[] newRgba,
        int newWidth,
        int newHeight,
        string newPixelFormat,
        string? description = null)
    {
        _page = page ?? throw new ArgumentNullException(nameof(page));
        _oldRgba = page.RgbaBytes;
        _oldWidth = page.PhysicalWidth;
        _oldHeight = page.PhysicalHeight;
        _oldPixelFormat = page.PixelFormat;
        _oldError = page.TextureLoadError;

        _newRgba = newRgba ?? throw new ArgumentNullException(nameof(newRgba));
        _newWidth = newWidth;
        _newHeight = newHeight;
        _newPixelFormat = newPixelFormat;

        string pageLabel = !string.IsNullOrEmpty(page.TextureObjectName)
            ? page.TextureObjectName
            : (!string.IsNullOrEmpty(page.Name) ? page.Name : $"Page {page.PageIndex + 1}");
        Description = description ?? $"Replace Atlas Texture '{pageLabel}' ({newWidth}×{newHeight})";
    }

    public void Execute()
    {
        _page.RgbaBytes = _newRgba;
        _page.PhysicalWidth = _newWidth;
        _page.PhysicalHeight = _newHeight;
        _page.PixelFormat = _newPixelFormat;
        _page.TextureLoadError = null;
    }

    public void Undo()
    {
        _page.RgbaBytes = _oldRgba;
        _page.PhysicalWidth = _oldWidth;
        _page.PhysicalHeight = _oldHeight;
        _page.PixelFormat = _oldPixelFormat;
        _page.TextureLoadError = _oldError;
    }
}
