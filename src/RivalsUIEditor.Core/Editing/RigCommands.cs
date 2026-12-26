using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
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
    public long HeldBytes => _commands.Sum(c => c.HeldBytes);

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
    public List<(DeformTimeline Track, float[][] Before, float[][] After)> Deforms { get; } = new();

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
        foreach (var (track, _, after) in Deforms)
            track.FrameVertices = after;
    }

    public void ApplyBefore()
    {
        foreach (var (r, before, _) in Regions)
            before.ApplyTo(r);
        foreach (var (p, before, _) in Points)
            before.ApplyTo(p);
        foreach (var (vd, before, _) in Vertices)
            vd.Vertices = (float[])before.Clone();
        foreach (var (track, before, _) in Deforms)
            track.FrameVertices = before;
    }

    internal bool MatchesTargets(ImageCompensationDelta other)
    {
        if (Regions.Count != other.Regions.Count ||
            Points.Count != other.Points.Count ||
            Vertices.Count != other.Vertices.Count ||
            !Deforms.Select(d => d.Track).SequenceEqual(other.Deforms.Select(d => d.Track)))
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
        for (int i = 0; i < Deforms.Count; i++)
            Deforms[i] = (Deforms[i].Track, Deforms[i].Before, other.Deforms[i].After);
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
        => ComputeMultiBoneEditWithCompensation(doc, new[] { (boneIndex, beforePose, afterPose) }, compensateChildren);

    private const float RadToDeg = 180f / MathF.PI;

    /// <summary>
    /// The pose that leaves a bone exactly where <paramref name="world"/> has it while its parent goes to <paramref name="parent"/>.
    /// Under an uneven scale that takes shear too: dividing the scales alone stretched the bone a bit more with every turn of its parent.
    /// </summary>
    public static BonePose KeepInPlace(BonePose pose, BoneState world, BoneState parent)
    {
        float det = parent.A * parent.D - parent.B * parent.C;
        if (MathF.Abs(det) < 1e-10f) return pose; // the parent is squashed flat, nothing brings the bone back
        parent.WorldToLocal(world.WorldX, world.WorldY, out float x, out float y);
        pose = pose with { X = x, Y = y };
        float Near(float angle) => pose.Rotation + MathF.IEEERemainder(angle - pose.Rotation, 360f); // no jump by a full turn

        var (pa, pb, pc, pd, parentTurn) = (parent.A, parent.B, parent.C, parent.D, 0f);
        switch (world.Data.TransformMode)
        {
            case TransformMode.OnlyTranslation:
                return pose;
            case TransformMode.NoScale or TransformMode.NoScaleOrReflection:
                return pose with { Rotation = Near(parent.WorldToLocalRotation(world.WorldRotationX - pose.ShearX + (pose.ScaleX < 0f ? 180f : 0f))) };
            case TransformMode.NoRotationOrReflection: // see RigEvaluator
                float s = MathF.Abs(det) / MathF.Max(1e-10f, pa * pa + pc * pc);
                (pb, pd, parentTurn) = (-pc * s, pa * s, MathF.Atan2(pc, pa) * RadToDeg);
                det = pa * pd - pb * pc;
                break;
        }

        // The bone's own matrix is its world matrix with the parent's taken out.
        float a = (world.A * pd - world.C * pb) / det, c = (world.C * pa - world.A * pc) / det;
        float b = (world.B * pd - world.D * pb) / det, d = (world.D * pa - world.B * pc) / det;
        float scaleX = float.Hypot(a, c), scaleY = float.Hypot(b, d);
        if (!(scaleX > 1e-6f && scaleY > 1e-6f)) return pose; // squashed flat itself, so its direction is lost
        if (pose.ScaleX < 0f) scaleX = -scaleX;
        if ((a * d - b * c) * scaleX < 0f) scaleY = -scaleY;
        float turn = MathF.Atan2(c / scaleX, a / scaleX) * RadToDeg - pose.ShearX;
        float shearY = MathF.IEEERemainder(MathF.Atan2(d / scaleY, b / scaleY) * RadToDeg - 90f - turn, 360f);
        static float Clean(float now, float was, float rounding) => MathF.Abs(now - was) <= rounding ? was : now; // or tiny errors would add up
        return pose with
        {
            Rotation = Near(turn + parentTurn),
            ScaleX = Clean(scaleX, pose.ScaleX, 1e-5f * MathF.Abs(scaleX)),
            ScaleY = Clean(scaleY, pose.ScaleY, 1e-5f * MathF.Abs(scaleY)),
            ShearY = Clean(shearY, pose.ShearY, 1e-3f),
        };
    }

    /// <summary>
    /// How far a bone's own rotation has to change to turn it by <paramref name="worldDegrees"/> on screen. An uneven or mirrored parent makes that a different angle.
    /// </summary>
    public static float LocalTurn(BonePose pose, TransformMode mode, float parentA, float parentB, float parentC, float parentD, float worldDegrees)
    {
        if (mode is TransformMode.OnlyTranslation or TransformMode.NoRotationOrReflection) return worldDegrees; // doesn't follow the parent's turning
        var parent = new BoneState(new BoneData()) { A = parentA, B = parentB, C = parentC, D = parentD };
        if (MathF.Abs(parentA * parentD - parentB * parentC) < 1e-10f) return worldDegrees;
        float own = pose.Rotation + pose.ShearX;
        return MathF.IEEERemainder(parent.WorldToLocalRotation(parent.LocalToWorldRotation(own) + worldDegrees) - own, 360f);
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
            result.Add((ci, origLocal, KeepInPlace(origLocal, beforeRig.Bones[ci], afterRig.Bones[pi])));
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

    /// <summary>The images among these layers that can be moved on their own.</summary>
    public static HashSet<RigAttachment> MovableImages(RigState rig, IEnumerable<int> slots) => slots
        .Where(i => i >= 0 && i < rig.Slots.Length)
        .Select(i => rig.Slots[i].Attachment)
        .Where(a => a is RegionAttachment or MeshAttachment or ClippingAttachment)
        .ToHashSet()!;

    /// <summary>Moves, turns or scales the images of these layers in world space and leaves every bone where it is.</summary>
    public static ImageCompensationDelta MoveImages(RigState rig, IEnumerable<int> slots, Matrix3x2 move)
    {
        if (MathF.Abs(move.GetDeterminant()) < 1e-4f || !Matrix3x2.Invert(move, out var back)) return ImageCompensationDelta.Empty; // squashed flat, could never be scaled back
        // Moving an image over a still bone is the same as holding it still while its bones move the opposite way.
        var opposite = new RigState(rig.Document);
        for (int i = 0; i < rig.Bones.Length; i++)
        {
            var (from, to) = (rig.Bones[i], opposite.Bones[i]);
            var x = Vector2.TransformNormal(new Vector2(from.A, from.C), back);
            var y = Vector2.TransformNormal(new Vector2(from.B, from.D), back);
            var origin = Vector2.Transform(new Vector2(from.WorldX, from.WorldY), back);
            (to.A, to.C, to.B, to.D, to.WorldX, to.WorldY) = (x.X, x.Y, y.X, y.Y, origin.X, origin.Y);
        }
        return ComputeImageCompensation(rig.Document, rig, opposite, MovableImages(rig, slots));
    }

    /// <summary>The world matrix of a pose (its shear is ignored).</summary>
    public static Matrix3x2 PoseMatrix(BonePose pose) => Matrix3x2.CreateScale(pose.ScaleX, pose.ScaleY) *
        Matrix3x2.CreateRotation(pose.Rotation * DegToRad) * Matrix3x2.CreateTranslation(pose.X, pose.Y);

    /// <summary>
    /// Where the centre of this layer's image sits in the world, how far it is turned and how much it is scaled.
    /// A mesh stores none of that, so it is fitted from how the picture lies on its points.
    /// </summary>
    public static BonePose? ImagePose(RigState rig, int slotIndex)
    {
        if (slotIndex < 0 || slotIndex >= rig.Slots.Length) return null;
        var slot = rig.Slots[slotIndex];
        Vector2 center, x, y; // x and y: how one image pixel to the right and one up look in the world
        if (slot.Attachment is RegionAttachment region)
        {
            var b = slot.Bone;
            var bone = new Matrix3x2(b.A, b.C, b.B, b.D, b.WorldX, b.WorldY);
            var (sin, cos) = MathF.SinCos(region.Rotation * DegToRad);
            center = Vector2.Transform(new Vector2(region.X, region.Y), bone);
            x = Vector2.TransformNormal(new Vector2(cos, sin) * region.ScaleX, bone);
            y = Vector2.TransformNormal(new Vector2(-sin, cos) * region.ScaleY, bone);
        }
        else if (slot.Attachment is MeshAttachment mesh)
        {
            var world = MeshEditor.ComputeWorldVertices(rig, slot, mesh);
            int n = Math.Min(world.Length, mesh.RegionUVs.Length) / 2;
            if (n < 3) return null;
            var size = new Vector2(
                mesh.Width > 0 ? mesh.Width : mesh.Region?.OriginalWidth is > 0 and var w ? w : 1f,
                mesh.Height > 0 ? mesh.Height : mesh.Region?.OriginalHeight is > 0 and var h ? h : 1f);
            Vector2 Pixel(int i) => new Vector2(mesh.RegionUVs[i * 2] - 0.5f, 0.5f - mesh.RegionUVs[i * 2 + 1]) * size;
            Vector2 World(int i) => new(world[i * 2], world[i * 2 + 1]);
            Vector2 midPixel = default, midWorld = default;
            for (int i = 0; i < n; i++) (midPixel, midWorld) = (midPixel + Pixel(i) / n, midWorld + World(i) / n);

            float xx = 0, xy = 0, yy = 0; // least squares fit
            Vector2 px = default, py = default;
            for (int i = 0; i < n; i++)
            {
                var (p, q) = (Pixel(i) - midPixel, World(i) - midWorld);
                (xx, xy, yy, px, py) = (xx + p.X * p.X, xy + p.X * p.Y, yy + p.Y * p.Y, px + p.X * q, py + p.Y * q);
            }
            float det = xx * yy - xy * xy;
            if (!(det > 1e-6f * xx * yy)) return null; // every point on one line
            x = (px * yy - py * xy) / det;
            y = (py * xx - px * xy) / det;
            center = midWorld - midPixel.X * x - midPixel.Y * y;
        }
        else return null;

        float scaleX = x.Length();
        if (scaleX < 1e-6f) return null;
        float scaleY = (x.X * y.Y - x.Y * y.X) / scaleX;
        float angle = MathF.Atan2(x.Y, x.X) * RadToDeg;
        if (scaleY < 0 && MathF.Abs(angle) > 90f) // mirrored left to right, not upside down and turned around
            (scaleX, scaleY, angle) = (-scaleX, -scaleY, angle - MathF.CopySign(180f, angle));
        return new BonePose(center.X, center.Y, angle, scaleX, scaleY, 0f, 0f);
    }

    private static List<int> WeightedPairBones(VertexData vd)
    {
        var result = new List<int>();
        for (int w = 0, v = 0; w < vd.WorldVerticesLength && v < vd.Bones!.Length; w += 2)
            for (int n = vd.Bones[v++]; n > 0 && v < vd.Bones.Length; n--)
                result.Add(vd.Bones[v++]);
        return result;
    }

    public static ImageCompensationDelta ComputeImageCompensation(
        RigDocument doc,
        RigState beforeRig,
        RigState afterRig,
        IReadOnlySet<RigAttachment>? only = null)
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
        var deformTracks = doc.Animations.SelectMany(a => a.Timelines).OfType<DeformTimeline>().ToLookup(t => t.Attachment?.VertexData);

        foreach (var skin in doc.Skins)
        {
            foreach (var (slotIndex, slotMap) in skin.Attachments)
            {
                if (slotIndex < 0 || slotIndex >= doc.Slots.Count) continue;
                int slotBoneIdx = doc.Slots[slotIndex].BoneIndex;

                foreach (var att in slotMap.Values)
                {
                    if (only != null && !only.Contains(att)) continue;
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

                        // The bone behind each stored x,y pair: the layer's own, or one per weight.
                        var pairBones = vd.Bones == null ? Enumerable.Repeat(slotBoneIdx, vd.WorldVerticesLength / 2).ToList() : WeightedPairBones(vd);
                        if (!pairBones.Any(changedBones.Contains)) continue;

                        float[] Carry(float[] pairs, int stride, bool offsets)
                        {
                            var moved = (float[])pairs.Clone();
                            for (int p = 0, i = 0; p < pairBones.Count && i + 1 < pairs.Length; p++, i += stride)
                            {
                                if (!changedBones.Contains(pairBones[p])) continue;
                                var ob = beforeRig.Bones[pairBones[p]];
                                var nb = afterRig.Bones[pairBones[p]];
                                ob.LocalToWorld(pairs[i], pairs[i + 1], out float wx, out float wy);
                                if (offsets) (wx, wy) = (wx - ob.WorldX + nb.WorldX, wy - ob.WorldY + nb.WorldY); // a direction turns with the bone but has no position
                                nb.WorldToLocal(wx, wy, out moved[i], out moved[i + 1]);
                            }
                            return moved;
                        }

                        delta.Vertices.Add((vd, (float[])vd.Vertices.Clone(), Carry(vd.Vertices, vd.Bones == null ? 2 : 3, offsets: false)));
                        // Deform keys hold whole positions on an unweighted mesh and offsets on a weighted one.
                        foreach (var track in deformTracks[vd])
                            delta.Deforms.Add((track, track.FrameVertices, track.FrameVertices.Select(f => Carry(f, 2, offsets: vd.Bones != null)).ToArray()));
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
