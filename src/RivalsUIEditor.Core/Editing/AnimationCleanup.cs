using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

public readonly record struct FreezeFrameZeroResult(
    int FrozenTracks,
    int AddedFrameZeroKeys,
    int RemovedKeys,
    float PreviousDuration,
    IEditorCommand? UndoCommand);

/// <summary>
/// Animation polish & batch keyframe tools (docs/04 §4.2–4.3):
/// - CleanRedundantKeys: removes redundant linear/constant bone keys within tolerance
/// - OffsetTimelineCyclic: cyclically shifts a looping track by deltaSeconds with seamless t=0 & t=duration keys
/// - SplitBoneTimelineAxes: splits combined 2-channel tracks (Translate/Scale/Shear) into independent X & Y tracks
/// </summary>
public static class AnimationCleanup
{
    /// <summary>
    /// Prunes redundant interior keys in an animation's BoneTimelines whose values already match linear interpolation
    /// between neighbors within epsilon. Returns total removed keys and an undoable CompositeCommand (or null if 0 removed).
    /// </summary>
    public static (int RemovedKeys, IEditorCommand? UndoCommand) CleanRedundantBoneKeys(AnimationData anim, float epsilon = 0.005f)
    {
        var cmds = new List<IEditorCommand>();
        int totalRemoved = 0;

        foreach (var bt in anim.Timelines.OfType<BoneTimeline>().ToList())
        {
            if (bt.Times.Length <= 2) continue;
            var before = TimelineEditor.Snapshot(bt);

            var keep = new List<int> { 0 };
            int n = bt.Times.Length;
            int ch = bt.ChannelCount;

            for (int f = 1; f < n - 1; f++)
            {
                // Preserve any key adjacent to a Bezier or Stepped segment
                if (bt.CurveTypes[f - 1] != CurveType.Linear || bt.CurveTypes[f] != CurveType.Linear)
                {
                    keep.Add(f);
                    continue;
                }

                int prev = keep[^1];
                int next = f + 1;
                float tPrev = bt.Times[prev];
                float tCur = bt.Times[f];
                float tNext = bt.Times[next];
                float span = tNext - tPrev;
                float frac = span > 1e-6f ? (tCur - tPrev) / span : 0f;

                bool redundant = true;
                for (int c = 0; c < ch; c++)
                {
                    float vPrev = bt.Values[prev * ch + c];
                    float vCur = bt.Values[f * ch + c];
                    float vNext = bt.Values[next * ch + c];
                    float interp = vPrev + (vNext - vPrev) * frac;
                    if (MathF.Abs(vCur - interp) > epsilon)
                    {
                        redundant = false;
                        break;
                    }
                }

                if (!redundant) keep.Add(f);
            }
            keep.Add(n - 1);

            int removedHere = n - keep.Count;
            if (removedHere <= 0) continue;

            var temp = new BoneTimeline { BoneIndex = bt.BoneIndex, Kind = bt.Kind, ChannelCount = ch };
            temp.Times = new float[keep.Count];
            temp.Values = new float[keep.Count * ch];
            temp.CurveTypes = new CurveType[keep.Count];
            temp.Beziers = new BezierHandles[]?[keep.Count];

            for (int i = 0; i < keep.Count; i++)
            {
                int src = keep[i];
                temp.Times[i] = bt.Times[src];
                Array.Copy(bt.Values, src * ch, temp.Values, i * ch, ch);
                temp.CurveTypes[i] = src < bt.CurveTypes.Length ? bt.CurveTypes[src] : CurveType.Linear;
                temp.Beziers[i] = src < bt.Beziers.Length ? bt.Beziers[src] : null;
            }
            TimelineEditor.RebuildBezierLuts(temp);

            var after = TimelineEditor.Snapshot(temp);
            cmds.Add(new BoneTimelineMutationCommand($"Clean {bt.Kind}", anim, bt, true, before, after));
            totalRemoved += removedHere;
        }

        if (cmds.Count == 0) return (0, null);
        IEditorCommand batch = cmds.Count == 1 ? cmds[0] : new CompositeCommand($"Clean Up {totalRemoved} Redundant Key(s)", cmds);
        return (totalRemoved, batch);
    }

    /// <summary>
    /// Clean-Start / Freeze Frame 0:
    /// Freezes every dopesheet track in <paramref name="anim"/> at frame 0 (inserting a frame-0 keyframe
    /// with its exact live frame-0 state if missing) and strips all keyframes after frame 0 across every
    /// timeline type (bones, slot attachments, slot colors, IK/transform/path constraints, deforms, draw order, events).
    /// Returns a single atomic undoable command.
    /// </summary>
    public static FreezeFrameZeroResult BuildFreezeFrameZeroCommand(RigDocument doc, AnimationData anim)
    {
        if (doc == null || anim == null || anim.Timelines.Count == 0)
            return new FreezeFrameZeroResult(0, 0, 0, anim?.Duration ?? 0f, null);

        var frame0Rig = new RigState(doc);
        frame0Rig.SetToSetupPose();
        RigEvaluator.ApplyAnimation(frame0Rig, anim, 0f, loop: false, motionLayers: false);
        frame0Rig.UpdateWorldTransform();

        var beforeTimelines = new List<TimelineData>(anim.Timelines);
        float beforeDuration = anim.Duration;
        var afterTimelines = new List<TimelineData>(anim.Timelines.Count);

        int frozenTracks = 0;
        int addedZeroKeys = 0;
        int removedKeys = 0;

        foreach (var tl in beforeTimelines)
        {
            var frozen = BuildFrozenTrackAtZero(doc, frame0Rig, tl, out bool addedZero, out int removed);
            if (addedZero) addedZeroKeys++;
            removedKeys += removed;
            if (frozen != null)
            {
                afterTimelines.Add(frozen);
                frozenTracks++;
            }
        }

        if (addedZeroKeys == 0 && removedKeys == 0)
            return new FreezeFrameZeroResult(frozenTracks, 0, 0, beforeDuration, null);

        var cmd = new FreezeFrameZeroCommand(
            $"Freeze Frame 0 Clean Start ({frozenTracks} tracks, -{removedKeys} keys)",
            anim,
            beforeTimelines,
            beforeDuration,
            afterTimelines);

        return new FreezeFrameZeroResult(frozenTracks, addedZeroKeys, removedKeys, beforeDuration, cmd);
    }

    private static TimelineData? BuildFrozenTrackAtZero(
        RigDocument doc,
        RigState frame0Rig,
        TimelineData tl,
        out bool addedZeroKey,
        out int removedKeys)
    {
        addedZeroKey = false;
        removedKeys = 0;
        const float eps = TimelineEditor.TimeEpsilon;

        switch (tl)
        {
            case BoneTimeline bt:
            {
                if (bt.Times.Length == 0) return null;
                bool hasZero = bt.Times[0] <= eps;
                addedZeroKey = !hasZero;
                removedKeys = hasZero ? bt.Times.Length - 1 : bt.Times.Length;

                int ch = Math.Max(1, bt.ChannelCount);
                float[] vals;
                if (hasZero && bt.Values.Length >= ch)
                {
                    vals = new float[ch];
                    Array.Copy(bt.Values, 0, vals, 0, ch);
                }
                else if (bt.BoneIndex >= 0 && bt.BoneIndex < frame0Rig.Bones.Length)
                {
                    vals = TimelineEditor.ComputeBoneTimelineValues(frame0Rig.Bones[bt.BoneIndex], bt.Kind);
                }
                else
                {
                    vals = new float[ch];
                }

                return new BoneTimeline
                {
                    BoneIndex = bt.BoneIndex,
                    Kind = bt.Kind,
                    ChannelCount = ch,
                    Times = new[] { 0f },
                    Values = vals,
                    CurveTypes = new[] { CurveType.Linear },
                    Beziers = new BezierHandles[]?[] { null },
                    BezierLuts = null
                };
            }

            case SlotAttachmentTimeline satl:
            {
                if (satl.Times.Length == 0) return null;
                bool hasZero = satl.Times[0] <= eps;
                addedZeroKey = !hasZero;
                removedKeys = hasZero ? satl.Times.Length - 1 : satl.Times.Length;

                string? att = hasZero
                    ? satl.AttachmentNames[0]
                    : (satl.SlotIndex >= 0 && satl.SlotIndex < doc.Slots.Count ? doc.Slots[satl.SlotIndex].AttachmentName : null);

                return new SlotAttachmentTimeline
                {
                    SlotIndex = satl.SlotIndex,
                    Times = new[] { 0f },
                    AttachmentNames = new[] { att }
                };
            }

            case SlotColorTimeline sctl:
            {
                if (sctl.Times.Length == 0) return null;
                bool hasZero = sctl.Times[0] <= eps;
                addedZeroKey = !hasZero;
                removedKeys = hasZero ? sctl.Times.Length - 1 : sctl.Times.Length;

                int ch = Math.Max(1, sctl.ChannelCount);
                float[] vals = new float[ch];
                if (hasZero && sctl.Values.Length >= ch)
                {
                    Array.Copy(sctl.Values, 0, vals, 0, ch);
                }
                else if (sctl.SlotIndex >= 0 && sctl.SlotIndex < doc.Slots.Count)
                {
                    var slot = doc.Slots[sctl.SlotIndex];
                    var c = slot.Color;
                    var d = slot.DarkColor ?? new Color4(0, 0, 0, 1);
                    float[] setup = sctl.Kind switch
                    {
                        SlotColorTimelineKind.Rgba => new[] { c.R, c.G, c.B, c.A },
                        SlotColorTimelineKind.Rgb => new[] { c.R, c.G, c.B },
                        SlotColorTimelineKind.Alpha => new[] { c.A },
                        SlotColorTimelineKind.Rgba2 => new[] { c.R, c.G, c.B, c.A, d.R, d.G, d.B },
                        SlotColorTimelineKind.Rgb2 => new[] { c.R, c.G, c.B, d.R, d.G, d.B },
                        _ => new float[ch]
                    };
                    Array.Copy(setup, vals, Math.Min(setup.Length, ch));
                }

                return new SlotColorTimeline
                {
                    SlotIndex = sctl.SlotIndex,
                    Kind = sctl.Kind,
                    ChannelCount = ch,
                    Times = new[] { 0f },
                    Values = vals,
                    CurveTypes = new[] { CurveType.Linear },
                    Beziers = new BezierHandles[]?[] { null },
                    BezierLuts = null
                };
            }

            case IkConstraintTimeline ik:
            {
                if (ik.Times.Length == 0) return null;
                bool hasZero = ik.Times[0] <= eps;
                addedZeroKey = !hasZero;
                removedKeys = hasZero ? ik.Times.Length - 1 : ik.Times.Length;

                float mix = 1f, softness = 0f;
                sbyte bend = 1;
                bool compress = false, stretch = false;
                if (hasZero)
                {
                    mix = ik.Mix[0];
                    softness = ik.Softness[0];
                    bend = ik.BendDirection[0];
                    compress = ik.Compress[0];
                    stretch = ik.Stretch[0];
                }
                else if (ik.IkConstraintIndex >= 0 && ik.IkConstraintIndex < doc.IkConstraints.Count)
                {
                    var d = doc.IkConstraints[ik.IkConstraintIndex];
                    mix = d.Mix;
                    softness = d.Softness;
                    bend = d.BendDirection;
                    compress = d.Compress;
                    stretch = d.Stretch;
                }

                return new IkConstraintTimeline
                {
                    IkConstraintIndex = ik.IkConstraintIndex,
                    Times = new[] { 0f },
                    Mix = new[] { mix },
                    Softness = new[] { softness },
                    BendDirection = new[] { bend },
                    Compress = new[] { compress },
                    Stretch = new[] { stretch },
                    CurveTypes = new[] { CurveType.Linear },
                    Beziers = new BezierHandles[]?[] { null },
                    BezierLuts = null
                };
            }

            case TransformConstraintTimeline tc:
            {
                if (tc.Times.Length == 0) return null;
                bool hasZero = tc.Times[0] <= eps;
                addedZeroKey = !hasZero;
                removedKeys = hasZero ? tc.Times.Length - 1 : tc.Times.Length;

                float[] vals = new float[6];
                if (hasZero && tc.Values.Length >= 6)
                {
                    Array.Copy(tc.Values, 0, vals, 0, 6);
                }
                else if (tc.TransformConstraintIndex >= 0 && tc.TransformConstraintIndex < doc.TransformConstraints.Count)
                {
                    var d = doc.TransformConstraints[tc.TransformConstraintIndex];
                    vals = new[] { d.MixRotate, d.MixX, d.MixY, d.MixScaleX, d.MixScaleY, d.MixShearY };
                }

                return new TransformConstraintTimeline
                {
                    TransformConstraintIndex = tc.TransformConstraintIndex,
                    Times = new[] { 0f },
                    Values = vals,
                    CurveTypes = new[] { CurveType.Linear },
                    Beziers = new BezierHandles[]?[] { null },
                    BezierLuts = null
                };
            }

            case PathConstraintTimeline pc:
            {
                if (pc.Times.Length == 0) return null;
                bool hasZero = pc.Times[0] <= eps;
                addedZeroKey = !hasZero;
                removedKeys = hasZero ? pc.Times.Length - 1 : pc.Times.Length;

                int ch = Math.Max(1, pc.ChannelCount);
                float[] vals = new float[ch];
                if (hasZero && pc.Values.Length >= ch)
                {
                    Array.Copy(pc.Values, 0, vals, 0, ch);
                }
                else if (pc.PathConstraintIndex >= 0 && pc.PathConstraintIndex < doc.PathConstraints.Count)
                {
                    var d = doc.PathConstraints[pc.PathConstraintIndex];
                    float[] setup = pc.Kind switch
                    {
                        PathTimelineKind.Position => new[] { d.Position },
                        PathTimelineKind.Spacing => new[] { d.Spacing },
                        PathTimelineKind.Mix => new[] { d.MixRotate, d.MixX, d.MixY },
                        _ => new float[ch]
                    };
                    Array.Copy(setup, vals, Math.Min(setup.Length, ch));
                }

                return new PathConstraintTimeline
                {
                    PathConstraintIndex = pc.PathConstraintIndex,
                    Kind = pc.Kind,
                    ChannelCount = ch,
                    Times = new[] { 0f },
                    Values = vals,
                    CurveTypes = new[] { CurveType.Linear },
                    Beziers = new BezierHandles[]?[] { null },
                    BezierLuts = null
                };
            }

            case DeformTimeline dt:
            {
                if (dt.Times.Length == 0 || dt.FrameVertices.Length == 0) return null;
                bool hasZero = dt.Times[0] <= eps;
                addedZeroKey = !hasZero;
                removedKeys = hasZero ? dt.Times.Length - 1 : dt.Times.Length;

                int vLen = dt.FrameVertices[0].Length;
                float[] verts;
                if (hasZero)
                {
                    verts = (float[])dt.FrameVertices[0].Clone();
                }
                else if (dt.Attachment != null && !dt.Attachment.VertexData.IsWeighted && dt.Attachment.VertexData.Vertices.Length >= vLen)
                {
                    verts = new float[vLen];
                    Array.Copy(dt.Attachment.VertexData.Vertices, 0, verts, 0, vLen);
                }
                else
                {
                    verts = new float[vLen];
                }

                return new DeformTimeline
                {
                    SkinIndex = dt.SkinIndex,
                    SlotIndex = dt.SlotIndex,
                    AttachmentName = dt.AttachmentName,
                    Attachment = dt.Attachment,
                    Times = new[] { 0f },
                    FrameVertices = new[] { verts },
                    CurveTypes = new[] { CurveType.Linear },
                    Beziers = new BezierHandles?[] { null },
                    BezierLuts = null
                };
            }

            case DrawOrderTimeline dotl:
            {
                if (dotl.Keys.Count == 0) return null;
                bool hasZero = dotl.Keys[0].Time <= eps;
                addedZeroKey = !hasZero;
                removedKeys = hasZero ? dotl.Keys.Count - 1 : dotl.Keys.Count;

                var result = new DrawOrderTimeline();
                if (hasZero)
                {
                    var src = dotl.Keys[0];
                    var copy = new DrawOrderKey
                    {
                        Time = 0f,
                        DrawOrder = src.DrawOrder != null ? (int[])src.DrawOrder.Clone() : null
                    };
                    copy.RawOffsets.AddRange(src.RawOffsets);
                    result.Keys.Add(copy);
                }
                else
                {
                    result.Keys.Add(new DrawOrderKey { Time = 0f, DrawOrder = null });
                }
                return result;
            }

            case EventTimeline ev:
            {
                if (ev.Keys.Count == 0) return null;
                var kept = new List<EventKey>();
                foreach (var k in ev.Keys)
                {
                    if (k.Time <= eps)
                    {
                        kept.Add(new EventKey
                        {
                            Time = 0f,
                            EventIndex = k.EventIndex,
                            IntValue = k.IntValue,
                            FloatValue = k.FloatValue,
                            HasCustomString = k.HasCustomString,
                            StringValue = k.StringValue,
                            Volume = k.Volume,
                            Balance = k.Balance
                        });
                    }
                }
                removedKeys = ev.Keys.Count - kept.Count;
                if (kept.Count == 0) return null;

                var result = new EventTimeline();
                result.Keys.AddRange(kept);
                return result;
            }

            default:
                return tl;
        }
    }

    private sealed class FreezeFrameZeroCommand : IEditorCommand
    {
        private readonly AnimationData _anim;
        private readonly List<TimelineData> _beforeTimelines;
        private readonly float _beforeDuration;
        private readonly List<TimelineData> _afterTimelines;
        public string Description { get; }

        public FreezeFrameZeroCommand(
            string description,
            AnimationData anim,
            List<TimelineData> beforeTimelines,
            float beforeDuration,
            List<TimelineData> afterTimelines)
        {
            Description = description;
            _anim = anim;
            _beforeTimelines = beforeTimelines;
            _beforeDuration = beforeDuration;
            _afterTimelines = afterTimelines;
        }

        public void Execute()
        {
            _anim.Timelines.Clear();
            _anim.Timelines.AddRange(_afterTimelines);
            _anim.RecomputeDuration();
        }

        public void Undo()
        {
            _anim.Timelines.Clear();
            _anim.Timelines.AddRange(_beforeTimelines);
            _anim.Duration = _beforeDuration;
        }
    }
}
