using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Export;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

/// <summary>
/// Undoable mutation command for SlotColorTimeline (used by Glow Pulse / Shimmer Flash presets).
/// </summary>
public sealed class SlotColorTimelineMutationCommand : IEditorCommand
{
    private readonly AnimationData _anim;
    private readonly SlotColorTimeline _timeline;
    private readonly bool _wasPresentBefore;
    private readonly float[] _beforeTimes;
    private readonly float[] _beforeValues;
    private readonly CurveType[] _beforeCurves;
    private readonly BezierHandles[]?[] _beforeBeziers;
    private float[] _afterTimes;
    private float[] _afterValues;
    private CurveType[] _afterCurves;
    private BezierHandles[]?[] _afterBeziers;

    public string Description { get; }

    public SlotColorTimelineMutationCommand(
        string description,
        AnimationData anim,
        SlotColorTimeline timeline,
        bool wasPresentBefore,
        float[] beforeTimes, float[] beforeValues, CurveType[] beforeCurves, BezierHandles[]?[] beforeBeziers,
        float[] afterTimes, float[] afterValues, CurveType[] afterCurves, BezierHandles[]?[] afterBeziers)
    {
        Description = description;
        _anim = anim;
        _timeline = timeline;
        _wasPresentBefore = wasPresentBefore;
        _beforeTimes = beforeTimes; _beforeValues = beforeValues; _beforeCurves = beforeCurves; _beforeBeziers = beforeBeziers;
        _afterTimes = afterTimes; _afterValues = afterValues; _afterCurves = afterCurves; _afterBeziers = afterBeziers;
    }

    public SlotColorTimelineMutationCommand(
        string description,
        AnimationData anim,
        SlotColorTimeline timeline,
        bool wasPresentBefore,
        SlotColorTimelineSnapshot before,
        SlotColorTimelineSnapshot after)
        : this(description, anim, timeline, wasPresentBefore,
               before.Times, before.Values, before.CurveTypes, before.Beziers,
               after.Times, after.Values, after.CurveTypes, after.Beziers)
    {
    }

    public void Execute()
    {
        Apply(_afterTimes, _afterValues, _afterCurves, _afterBeziers);
        if (_timeline.Times.Length == 0)
            _anim.Timelines.Remove(_timeline);
        else if (!_anim.Timelines.Contains(_timeline))
            _anim.Timelines.Add(_timeline);
        _anim.RecomputeDuration();
    }

    public void Undo()
    {
        Apply(_beforeTimes, _beforeValues, _beforeCurves, _beforeBeziers);
        if (!_wasPresentBefore || _timeline.Times.Length == 0)
            _anim.Timelines.Remove(_timeline);
        else if (!_anim.Timelines.Contains(_timeline))
            _anim.Timelines.Add(_timeline);
        _anim.RecomputeDuration();
    }

    public bool CanMerge(IEditorCommand next)
        => next is SlotColorTimelineMutationCommand other
           && ReferenceEquals(other._timeline, _timeline)
           && other.Description == Description;

    public void Merge(IEditorCommand next)
    {
        var other = (SlotColorTimelineMutationCommand)next;
        _afterTimes = other._afterTimes;
        _afterValues = other._afterValues;
        _afterCurves = other._afterCurves;
        _afterBeziers = other._afterBeziers;
    }

    private void Apply(float[] times, float[] values, CurveType[] curves, BezierHandles[]?[] beziers)
    {
        _timeline.Times = (float[])times.Clone();
        _timeline.Values = (float[])values.Clone();
        _timeline.CurveTypes = (CurveType[])curves.Clone();
        _timeline.Beziers = (BezierHandles[]?[])beziers.Clone();
        _timeline.BezierLuts = BezierLut.BuildAll(times, values, _timeline.ChannelCount, curves, beziers);
    }
}

/// <summary>
/// Motion presets as non-destructive adjustment layers (<see cref="MotionLayer"/>): created, edited and removed
/// through undoable commands, evaluated live by <see cref="RigEvaluator"/>, and baked into keys only on export.
/// </summary>
public static class AnimationPresets
{
    /// <summary>Builds a new layer spanning the whole animation, or null (with a reason) when the target is missing.</summary>
    public static MotionLayer? CreateLayer(
        RigDocument doc,
        AnimationData anim,
        MotionPresetKind kind,
        int selectedBoneIndex,
        int selectedSlotIndex,
        float intensity,
        int cycles,
        bool cascadeChildren,
        out string summary)
    {
        var layer = new MotionLayer
        {
            Kind = kind,
            AnimationName = anim.Name,
            Intensity = Math.Clamp(intensity, MotionLayer.MinIntensity, MotionLayer.MaxIntensity),
            Cycles = Math.Clamp(cycles, 1, 64),
            CascadeChildren = cascadeChildren,
            Duration = MathF.Max(0.5f, doc.ComputeContentDuration(anim) > 0.05f ? doc.ComputeContentDuration(anim) : 3f)
        };
        if (layer.TargetsSlot)
        {
            if (selectedSlotIndex < 0 || selectedSlotIndex >= doc.Slots.Count)
            {
                summary = $"Select a slot first to add {layer.KindLabel}.";
                return null;
            }
            layer.SlotIndex = selectedSlotIndex;
        }
        else
        {
            if (selectedBoneIndex < 0 || selectedBoneIndex >= doc.Bones.Count)
            {
                summary = $"Select a bone first to add {layer.KindLabel}.";
                return null;
            }
            layer.BoneIndex = selectedBoneIndex;
        }
        summary = $"Added {layer.KindLabel} motion layer on '{layer.TargetName(doc)}' ({layer.Cycles}× cycle, {layer.Intensity:0.##}×).";
        return layer;
    }

    public static IEditorCommand BuildAddLayerCommand(RigDocument doc, AnimationData anim, MotionLayer layer)
        => new MotionLayerListCommand($"Add Motion Layer: {layer.KindLabel} ({layer.TargetName(doc)})", doc, anim, layer, add: true);

    public static IEditorCommand BuildRemoveLayerCommand(RigDocument doc, AnimationData? anim, MotionLayer layer)
        => new MotionLayerListCommand($"Delete Motion Layer: {layer.KindLabel} ({layer.TargetName(doc)})", doc, anim, layer, add: false);

    /// <summary>Captures an edit already made to <paramref name="layer"/> (it holds the after values) for undo/redo.</summary>
    public static IEditorCommand BuildEditLayerCommand(string description, AnimationData? anim, MotionLayer layer, MotionLayer before)
        => new EditMotionLayerCommand(description, anim, layer, before, layer.Clone());

    /// <summary>Animation length must reach the layer's end or playback wraps before it finishes.</summary>
    private static void ExtendDuration(AnimationData? anim, MotionLayer layer)
    {
        if (anim != null && string.Equals(anim.Name, layer.AnimationName, StringComparison.Ordinal) && layer.End > anim.Duration)
            anim.Duration = layer.End;
    }

    private sealed class MotionLayerListCommand : IEditorCommand
    {
        private readonly RigDocument _doc;
        private readonly AnimationData? _anim;
        private readonly MotionLayer _layer;
        private readonly bool _add;
        private readonly float _durationBefore;
        private int _index = -1;
        public string Description { get; }

        public MotionLayerListCommand(string description, RigDocument doc, AnimationData? anim, MotionLayer layer, bool add)
        {
            Description = description;
            _doc = doc; _anim = anim; _layer = layer; _add = add;
            _durationBefore = anim?.Duration ?? 0f;
        }

        public void Execute() { if (_add) Insert(); else Remove(); }
        public void Undo() { if (_add) Remove(); else Insert(); }

        private void Insert()
        {
            if (_doc.MotionLayers.Contains(_layer)) return;
            _doc.MotionLayers.Insert(_index >= 0 && _index <= _doc.MotionLayers.Count ? _index : _doc.MotionLayers.Count, _layer);
            ExtendDuration(_anim, _layer);
        }

        private void Remove()
        {
            _index = _doc.MotionLayers.IndexOf(_layer);
            if (_index >= 0) _doc.MotionLayers.RemoveAt(_index);
            if (_add && _anim != null) _anim.Duration = _durationBefore;
        }
    }

    private sealed class EditMotionLayerCommand : IEditorCommand
    {
        private readonly AnimationData? _anim;
        private readonly MotionLayer _layer;
        private readonly MotionLayer _before;
        private MotionLayer _after;
        public string Description { get; }

        public EditMotionLayerCommand(string description, AnimationData? anim, MotionLayer layer, MotionLayer before, MotionLayer after)
        {
            Description = description;
            _anim = anim; _layer = layer; _before = before.Clone(); _after = after.Clone();
        }

        public void Execute() { _layer.CopyValuesFrom(_after); ExtendDuration(_anim, _layer); }
        public void Undo() => _layer.CopyValuesFrom(_before);

        // Slider drags arrive as many small edits; keep them as one undo step
        public bool CanMerge(IEditorCommand next)
            => next is EditMotionLayerCommand o && ReferenceEquals(o._layer, _layer) && o.Description == Description;

        public void Merge(IEditorCommand next) => _after = ((EditMotionLayerCommand)next)._after;
    }
}

/// <summary>
/// Spine has no adjustment layers: on export, samples each animation with its motion layers applied
/// and writes the result as Auto-bezier keys on the affected bones and slots.
/// </summary>
public static class MotionLayerBaker
{
    /// <summary>Returns <paramref name="src"/> untouched when it has no enabled layers, else a baked copy.</summary>
    public static RigDocument BakeCopy(RigDocument src)
    {
        if (!src.MotionLayers.Any(l => l.Enabled)) return src;
        var doc = ProjectWorkspace.CloneRigDocument(src, copyAtlas: false);
        Bake(doc);
        return doc;
    }

    public static void Bake(RigDocument doc)
    {
        float fps = doc.Header.Fps > 0 ? doc.Header.Fps : 30f;
        foreach (var anim in doc.Animations)
        {
            var layers = doc.MotionLayers
                .Where(l => l.Enabled && string.Equals(l.AnimationName, anim.Name, StringComparison.Ordinal))
                .ToList();
            if (layers.Count == 0) continue;

            var bones = new SortedSet<int>();
            var slots = new SortedSet<int>();
            foreach (var l in layers)
            {
                if (l.TargetsSlot) { if (l.SlotIndex >= 0 && l.SlotIndex < doc.Slots.Count) slots.Add(l.SlotIndex); }
                else foreach (int b in RigEvaluator.MotionLayerBones(doc, l)) bones.Add(b);
            }

            float dur = MathF.Max(anim.Duration, layers.Max(l => l.End));
            int n = Math.Max(2, (int)MathF.Ceiling(dur * fps - 1e-3f) + 1);
            var times = new float[n];
            for (int i = 0; i < n; i++) times[i] = i == n - 1 ? dur : MathF.Min(i / fps, dur);

            var rot = bones.ToDictionary(b => b, _ => new float[n]);
            var tr = bones.ToDictionary(b => b, _ => new float[n * 2]);
            var sc = bones.ToDictionary(b => b, _ => new float[n * 2]);
            var alpha = slots.ToDictionary(s => s, _ => new float[n]);

            var rig = new RigState(doc);
            for (int i = 0; i < n; i++)
            {
                rig.SetToSetupPose();
                anim.Duration = dur; // so sampling at the layer's end does not wrap
                RigEvaluator.ApplyAnimation(rig, anim, times[i], loop: false);
                foreach (int b in bones)
                {
                    var bs = rig.Bones[b];
                    var d = bs.Data;
                    rot[b][i] = bs.Rotation + bs.MotionRotation - d.Rotation;
                    tr[b][i * 2] = bs.X + bs.MotionX - d.X;
                    tr[b][i * 2 + 1] = bs.Y + bs.MotionY - d.Y;
                    sc[b][i * 2] = SafeDiv(bs.ScaleX * bs.MotionScaleX, d.ScaleX);
                    sc[b][i * 2 + 1] = SafeDiv(bs.ScaleY * bs.MotionScaleY, d.ScaleY);
                }
                foreach (int s in slots) alpha[s][i] = rig.Slots[s].Color.A;
            }

            anim.Timelines.RemoveAll(t =>
                (t is BoneTimeline bt && bones.Contains(bt.BoneIndex) && bt.Kind is BoneTimelineKind.Rotate
                    or BoneTimelineKind.Translate or BoneTimelineKind.TranslateX or BoneTimelineKind.TranslateY
                    or BoneTimelineKind.Scale or BoneTimelineKind.ScaleX or BoneTimelineKind.ScaleY)
                || (t is SlotColorTimeline st && slots.Contains(st.SlotIndex) && st.Kind == SlotColorTimelineKind.Alpha));

            foreach (int b in bones)
            {
                anim.Timelines.Add(BakedBone(b, BoneTimelineKind.Rotate, 1, times, rot[b]));
                anim.Timelines.Add(BakedBone(b, BoneTimelineKind.Translate, 2, times, tr[b]));
                anim.Timelines.Add(BakedBone(b, BoneTimelineKind.Scale, 2, times, sc[b]));
            }
            // Appended last so it overrides the alpha of any RGBA timeline on the same slot
            foreach (int s in slots)
            {
                var st = new SlotColorTimeline
                {
                    SlotIndex = s, Kind = SlotColorTimelineKind.Alpha, ChannelCount = 1,
                    Times = (float[])times.Clone(), Values = alpha[s],
                    CurveTypes = AutoCurves(n), Beziers = AutoBeziers(times, alpha[s], 1)
                };
                TimelineEditor.RebuildBezierLuts(st);
                anim.Timelines.Add(st);
            }
            anim.Duration = dur;
        }
        doc.MotionLayers.Clear();
    }

    private static float SafeDiv(float v, float setup) => MathF.Abs(setup) > 1e-6f ? v / setup : 1f;

    private static BoneTimeline BakedBone(int bone, BoneTimelineKind kind, int ch, float[] times, float[] values)
    {
        var tl = new BoneTimeline
        {
            BoneIndex = bone, Kind = kind, ChannelCount = ch,
            Times = (float[])times.Clone(), Values = values,
            CurveTypes = AutoCurves(times.Length), Beziers = AutoBeziers(times, values, ch)
        };
        TimelineEditor.RebuildBezierLuts(tl);
        return tl;
    }

    private static CurveType[] AutoCurves(int n) => Enumerable.Repeat(CurveType.Bezier, n - 1).ToArray();

    // Baked keys get Auto bezier handles, like the timeline's Auto curve preset
    private static BezierHandles[]?[] AutoBeziers(float[] times, float[] values, int ch)
    {
        var result = new BezierHandles[]?[times.Length - 1];
        for (int f = 0; f < result.Length; f++)
        {
            var h = new BezierHandles[ch];
            for (int c = 0; c < ch; c++) h[c] = TimelineEditor.ComputeAutoBezier(times, values, ch, f, c);
            result[f] = h;
        }
        return result;
    }
}
