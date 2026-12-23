using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

public enum KeyframeDotState
{
    Unkeyed,
    Modified,
    KeyedAtTime,
    KeyedElsewhere
}

public enum BezierPreset
{
    Linear,
    Stepped,
    Auto,
    Flat,
    Ease,
    EaseIn,
    EaseOut,
    Bounce
}

public sealed record LoopSeamIssue(
    string TrackLabel,
    TimelineData Timeline,
    float MaxDelta,
    string Detail);

/// <summary>
/// Full v4.0 timeline query, keyframe insertion/deletion/retiming, Bezier handle preset/LUT builder,
/// 4-state keyframe dot calculation, and Anim_Loop seamless boundary auditor/fixer.
/// </summary>
public static class TimelineEditor
{
    public const float TimeEpsilon = 0.0005f;
    private const float ValueEpsilon = 0.001f;

    public static BoneTimeline? FindBoneTimeline(AnimationData anim, int boneIndex, BoneTimelineKind kind)
    {
        foreach (var tl in anim.Timelines)
            if (tl is BoneTimeline bt && bt.BoneIndex == boneIndex && bt.Kind == kind)
                return bt;
        return null;
    }

    public static int FindFrameIndex(float[] times, float time, float eps = TimeEpsilon)
    {
        for (int i = 0; i < times.Length; i++)
            if (MathF.Abs(times[i] - time) <= eps)
                return i;
        return -1;
    }

    public static int GetChannelCount(BoneTimelineKind kind) => kind switch
    {
        BoneTimelineKind.Translate or BoneTimelineKind.Scale or BoneTimelineKind.Shear => 2,
        _ => 1
    };

    public static float SnapToFrame(float time, float fps)
    {
        if (fps <= 0f) fps = 30f;
        float frame = MathF.Round(time * fps);
        return MathF.Max(0f, frame / fps);
    }

    public static BoneTimeline GetOrCreateBoneTimeline(AnimationData anim, int boneIndex, BoneTimelineKind kind)
    {
        var existing = FindBoneTimeline(anim, boneIndex, kind);
        if (existing != null) return existing;

        var tl = new BoneTimeline
        {
            BoneIndex = boneIndex,
            Kind = kind,
            ChannelCount = GetChannelCount(kind),
            Times = Array.Empty<float>(),
            Values = Array.Empty<float>(),
            CurveTypes = Array.Empty<CurveType>(),
            Beziers = Array.Empty<BezierHandles[]?>(),
            BezierLuts = Array.Empty<BezierLut[]?>()
        };
        anim.Timelines.Add(tl);
        return tl;
    }

    /// <summary>
    /// Computes the timeline-space value(s) from a live BoneState relative to its setup BoneData.
    /// </summary>
    public static float[] ComputeBoneTimelineValues(BoneState bone, BoneTimelineKind kind) => kind switch
    {
        BoneTimelineKind.Rotate => new[] { bone.Rotation - bone.Data.Rotation },
        BoneTimelineKind.Translate => new[] { bone.X - bone.Data.X, bone.Y - bone.Data.Y },
        BoneTimelineKind.TranslateX => new[] { bone.X - bone.Data.X },
        BoneTimelineKind.TranslateY => new[] { bone.Y - bone.Data.Y },
        BoneTimelineKind.Scale => new[]
        {
            MathF.Abs(bone.Data.ScaleX) > 1e-6f ? bone.ScaleX / bone.Data.ScaleX : bone.ScaleX,
            MathF.Abs(bone.Data.ScaleY) > 1e-6f ? bone.ScaleY / bone.Data.ScaleY : bone.ScaleY
        },
        BoneTimelineKind.ScaleX => new[] { MathF.Abs(bone.Data.ScaleX) > 1e-6f ? bone.ScaleX / bone.Data.ScaleX : bone.ScaleX },
        BoneTimelineKind.ScaleY => new[] { MathF.Abs(bone.Data.ScaleY) > 1e-6f ? bone.ScaleY / bone.Data.ScaleY : bone.ScaleY },
        BoneTimelineKind.Shear => new[] { bone.ShearX - bone.Data.ShearX, bone.ShearY - bone.Data.ShearY },
        BoneTimelineKind.ShearX => new[] { bone.ShearX - bone.Data.ShearX },
        BoneTimelineKind.ShearY => new[] { bone.ShearY - bone.Data.ShearY },
        _ => new[] { 0f }
    };

    /// <summary>
    /// Evaluates a single BoneTimeline channel at time t (returns setup-relative value, or default if empty).
    /// </summary>
    public static float EvaluateBoneTimelineChannel(BoneTimeline tl, int channel, float time)
    {
        int n = tl.Times.Length;
        int ch = tl.ChannelCount;
        if (n == 0 || channel < 0 || channel >= ch)
            return tl.Kind is BoneTimelineKind.Scale or BoneTimelineKind.ScaleX or BoneTimelineKind.ScaleY ? 1f : 0f;
        if (time <= tl.Times[0] || n == 1) return tl.Values[channel];
        if (time >= tl.Times[n - 1]) return tl.Values[(n - 1) * ch + channel];

        int f = 0;
        for (int i = 0; i < n - 1; i++)
        {
            if (time < tl.Times[i + 1]) { f = i; break; }
            f = i;
        }

        float v0 = tl.Values[f * ch + channel];
        if (tl.CurveTypes[f] == CurveType.Stepped) return v0;

        float t0 = tl.Times[f];
        float t1 = tl.Times[f + 1];
        float v1 = tl.Values[(f + 1) * ch + channel];

        if (tl.CurveTypes[f] == CurveType.Bezier && tl.BezierLuts != null && f < tl.BezierLuts.Length &&
            tl.BezierLuts[f] is { } chLuts && channel < chLuts.Length && chLuts[channel] != null)
        {
            return chLuts[channel].Evaluate(time, t0, v0, t1, v1);
        }

        float denom = t1 - t0;
        float frac = denom > 1e-7f ? (time - t0) / denom : 0f;
        return v0 + (v1 - v0) * frac;
    }

    public static KeyframeDotState GetBoneDotState(AnimationData? anim, BoneState? bone, BoneTimelineKind kind, float time)
    {
        if (anim == null || bone == null) return KeyframeDotState.Unkeyed;
        var tl = FindBoneTimeline(anim, bone.Data.Index, kind);
        var currentVals = ComputeBoneTimelineValues(bone, kind);

        if (tl == null || tl.Times.Length == 0)
        {
            float def = kind is BoneTimelineKind.Scale or BoneTimelineKind.ScaleX or BoneTimelineKind.ScaleY ? 1f : 0f;
            bool dirty = currentVals.Any(v => MathF.Abs(v - def) > ValueEpsilon);
            return dirty ? KeyframeDotState.Modified : KeyframeDotState.Unkeyed;
        }

        bool matchesTimeline = true;
        for (int c = 0; c < currentVals.Length; c++)
        {
            float expected = EvaluateBoneTimelineChannel(tl, c, time);
            if (MathF.Abs(currentVals[c] - expected) > ValueEpsilon)
            {
                matchesTimeline = false;
                break;
            }
        }

        if (!matchesTimeline) return KeyframeDotState.Modified;
        return FindFrameIndex(tl.Times, time) >= 0 ? KeyframeDotState.KeyedAtTime : KeyframeDotState.KeyedElsewhere;
    }

    /// <summary>
    /// Inserts or updates a keyframe at the given time in a BoneTimeline and rebuilds Bezier LUTs.
    /// </summary>
    public static int UpsertBoneKey(BoneTimeline tl, float time, float[] channelValues)
    {
        time = MathF.Max(0f, time);
        int ch = tl.ChannelCount;
        int n = tl.Times.Length;
        int existing = FindFrameIndex(tl.Times, time);

        if (existing >= 0)
        {
            for (int c = 0; c < ch; c++)
                tl.Values[existing * ch + c] = channelValues[c];
            RebuildBezierLuts(tl);
            return existing;
        }

        int insertIdx = 0;
        while (insertIdx < n && tl.Times[insertIdx] < time) insertIdx++;

        var newTimes = new float[n + 1];
        var newValues = new float[(n + 1) * ch];
        var newCurves = new CurveType[n + 1];
        var newBeziers = new BezierHandles[]?[n + 1];

        for (int i = 0; i < insertIdx; i++)
        {
            newTimes[i] = tl.Times[i];
            Array.Copy(tl.Values, i * ch, newValues, i * ch, ch);
            newCurves[i] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBeziers[i] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
        }

        newTimes[insertIdx] = time;
        for (int c = 0; c < ch; c++)
            newValues[insertIdx * ch + c] = channelValues[c];
        newCurves[insertIdx] = CurveType.Linear;
        newBeziers[insertIdx] = null;

        for (int i = insertIdx; i < n; i++)
        {
            newTimes[i + 1] = tl.Times[i];
            Array.Copy(tl.Values, i * ch, newValues, (i + 1) * ch, ch);
            newCurves[i + 1] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBeziers[i + 1] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
        }

        // If inserting split an existing Bezier segment at insertIdx-1, clamp/reset that segment to linear so handles stay in bounds
        if (insertIdx > 0 && newCurves[insertIdx - 1] == CurveType.Bezier)
        {
            newCurves[insertIdx - 1] = CurveType.Linear;
            newBeziers[insertIdx - 1] = null;
        }

        tl.Times = newTimes;
        tl.Values = newValues;
        tl.CurveTypes = newCurves;
        tl.Beziers = newBeziers;
        RebuildBezierLuts(tl);
        return insertIdx;
    }

    public static bool DeleteBoneKey(BoneTimeline tl, int frameIndex)
    {
        int n = tl.Times.Length;
        if (frameIndex < 0 || frameIndex >= n) return false;
        int ch = tl.ChannelCount;
        int nn = n - 1;

        var newTimes = new float[nn];
        var newValues = new float[nn * ch];
        var newCurves = new CurveType[nn];
        var newBeziers = new BezierHandles[]?[nn];

        int dst = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == frameIndex) continue;
            newTimes[dst] = tl.Times[i];
            Array.Copy(tl.Values, i * ch, newValues, dst * ch, ch);
            newCurves[dst] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBeziers[dst] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
            dst++;
        }

        // Clamp/linearize segment adjacent to deleted frame
        if (frameIndex > 0 && frameIndex - 1 < nn && newCurves[frameIndex - 1] == CurveType.Bezier)
        {
            newCurves[frameIndex - 1] = CurveType.Linear;
            newBeziers[frameIndex - 1] = null;
        }
        if (nn > 0)
        {
            newCurves[nn - 1] = CurveType.Linear;
            newBeziers[nn - 1] = null;
        }

        tl.Times = newTimes;
        tl.Values = newValues;
        tl.CurveTypes = newCurves;
        tl.Beziers = newBeziers;
        RebuildBezierLuts(tl);
        return true;
    }

    /// <summary>
    /// Moves a keyframe in a BoneTimeline to a new time (and optional new values), keeping Bezier handle shapes proportional.
    /// </summary>
    public static int MoveBoneKey(BoneTimeline tl, int frameIndex, float newTime, float[]? newChannelValues = null)
    {
        int n = tl.Times.Length;
        if (frameIndex < 0 || frameIndex >= n) return frameIndex;
        int ch = tl.ChannelCount;

        // Clamp strictly between neighbor keys (prevent key inversion during drag)
        float minT = frameIndex > 0 ? tl.Times[frameIndex - 1] + 0.001f : 0f;
        float maxT = frameIndex < n - 1 ? tl.Times[frameIndex + 1] - 0.001f : float.MaxValue;
        newTime = Math.Clamp(newTime, minT, maxT);

        float oldTime = tl.Times[frameIndex];
        float[] oldVals = new float[ch];
        for (int c = 0; c < ch; c++) oldVals[c] = tl.Values[frameIndex * ch + c];

        tl.Times[frameIndex] = newTime;
        if (newChannelValues != null)
        {
            for (int c = 0; c < ch; c++)
                tl.Values[frameIndex * ch + c] = newChannelValues[c];
        }

        // Proportionally retime/revalue adjacent Bezier handles so segments remain valid single-valued functions
        if (frameIndex > 0 && tl.CurveTypes[frameIndex - 1] == CurveType.Bezier && tl.Beziers[frameIndex - 1] is { } prevBez)
        {
            float t0 = tl.Times[frameIndex - 1];
            float oldSpan = MathF.Max(1e-5f, oldTime - t0);
            float newSpan = MathF.Max(1e-5f, newTime - t0);
            float ratioT = newSpan / oldSpan;
            var updated = new BezierHandles[ch];
            for (int c = 0; c < ch; c++)
            {
                float v0 = tl.Values[(frameIndex - 1) * ch + c];
                float oldV1 = oldVals[c];
                float newV1 = tl.Values[frameIndex * ch + c];
                var h = prevBez[c];
                float cx1 = Math.Clamp(t0 + (h.Cx1 - t0) * ratioT, t0, newTime);
                float cx2 = Math.Clamp(t0 + (h.Cx2 - t0) * ratioT, t0, newTime);
                float oldDv = oldV1 - v0;
                float newDv = newV1 - v0;
                float cy1 = MathF.Abs(oldDv) > 1e-5f ? v0 + (h.Cy1 - v0) * (newDv / oldDv) : h.Cy1;
                float cy2 = MathF.Abs(oldDv) > 1e-5f ? v0 + (h.Cy2 - v0) * (newDv / oldDv) : h.Cy2 + (newV1 - oldV1);
                updated[c] = new BezierHandles(cx1, cy1, cx2, cy2);
            }
            tl.Beziers[frameIndex - 1] = updated;
        }

        if (frameIndex < n - 1 && tl.CurveTypes[frameIndex] == CurveType.Bezier && tl.Beziers[frameIndex] is { } nextBez)
        {
            float t2 = tl.Times[frameIndex + 1];
            float oldSpan = MathF.Max(1e-5f, t2 - oldTime);
            float newSpan = MathF.Max(1e-5f, t2 - newTime);
            float ratioT = newSpan / oldSpan;
            var updated = new BezierHandles[ch];
            for (int c = 0; c < ch; c++)
            {
                float v2 = tl.Values[(frameIndex + 1) * ch + c];
                float oldV1 = oldVals[c];
                float newV1 = tl.Values[frameIndex * ch + c];
                var h = nextBez[c];
                float cx1 = Math.Clamp(t2 - (t2 - h.Cx1) * ratioT, newTime, t2);
                float cx2 = Math.Clamp(t2 - (t2 - h.Cx2) * ratioT, newTime, t2);
                float oldDv = v2 - oldV1;
                float newDv = v2 - newV1;
                float cy1 = MathF.Abs(oldDv) > 1e-5f ? v2 - (v2 - h.Cy1) * (newDv / oldDv) : h.Cy1 + (newV1 - oldV1);
                float cy2 = MathF.Abs(oldDv) > 1e-5f ? v2 - (v2 - h.Cy2) * (newDv / oldDv) : h.Cy2;
                updated[c] = new BezierHandles(cx1, cy1, cx2, cy2);
            }
            tl.Beziers[frameIndex] = updated;
        }

        RebuildBezierLuts(tl);
        return frameIndex;
    }

    /// <summary>
    /// Applies a Bezier/Linear/Stepped preset to transition segment [frameIndex -> frameIndex + 1].
    /// </summary>
    public static void ApplyCurvePreset(BoneTimeline tl, int frameIndex, BezierPreset preset)
    {
        if (frameIndex < 0 || frameIndex >= tl.Times.Length - 1) return;
        int ch = tl.ChannelCount;

        if (preset == BezierPreset.Linear)
        {
            tl.CurveTypes[frameIndex] = CurveType.Linear;
            tl.Beziers[frameIndex] = null;
            RebuildBezierLuts(tl);
            return;
        }
        if (preset == BezierPreset.Stepped)
        {
            tl.CurveTypes[frameIndex] = CurveType.Stepped;
            tl.Beziers[frameIndex] = null;
            RebuildBezierLuts(tl);
            return;
        }

        float t0 = tl.Times[frameIndex];
        float t1 = tl.Times[frameIndex + 1];
        float dt = MathF.Max(1e-5f, t1 - t0);

        var handles = new BezierHandles[ch];
        for (int c = 0; c < ch; c++)
        {
            float v0 = tl.Values[frameIndex * ch + c];
            float v1 = tl.Values[(frameIndex + 1) * ch + c];
            float dv = v1 - v0;

            handles[c] = preset switch
            {
                BezierPreset.Flat or BezierPreset.Ease => new BezierHandles(
                    t0 + dt * 0.3333f, v0,
                    t0 + dt * 0.6667f, v1),
                BezierPreset.EaseIn => new BezierHandles(
                    t0 + dt * 0.55f, v0,
                    t0 + dt * 0.85f, v0 + dv * 0.65f),
                BezierPreset.EaseOut => new BezierHandles(
                    t0 + dt * 0.15f, v0 + dv * 0.35f,
                    t0 + dt * 0.45f, v1),
                BezierPreset.Bounce => new BezierHandles(
                    t0 + dt * 0.25f, v1 + dv * 0.18f,
                    t0 + dt * 0.75f, v1),
                BezierPreset.Auto => ComputeAutoBezier(tl.Times, tl.Values, ch, frameIndex, c),
                _ => new BezierHandles(t0 + dt * 0.3333f, v0 + dv * 0.3333f, t0 + dt * 0.6667f, v0 + dv * 0.6667f)
            };
        }

        tl.CurveTypes[frameIndex] = CurveType.Bezier;
        tl.Beziers[frameIndex] = handles;
        RebuildBezierLuts(tl);
    }

    /// <summary>Auto (smooth, overshoot-free) handles for segment f of channel c in flattened key arrays.</summary>
    public static BezierHandles ComputeAutoBezier(float[] times, float[] values, int ch, int f, int c)
    {
        int n = times.Length;
        float t0 = times[f], t1 = times[f + 1];
        float v0 = values[f * ch + c], v1 = values[(f + 1) * ch + c];
        float dt = MathF.Max(1e-5f, t1 - t0);

        float slope0 = 0f;
        if (f > 0)
        {
            float vp = values[(f - 1) * ch + c];
            if ((v0 - vp) * (v1 - v0) > 0f)
                slope0 = (v1 - vp) / MathF.Max(1e-5f, t1 - times[f - 1]);
        }

        float slope1 = 0f;
        if (f + 2 < n)
        {
            float vn = values[(f + 2) * ch + c];
            if ((v1 - v0) * (vn - v1) > 0f)
                slope1 = (vn - v0) / MathF.Max(1e-5f, times[f + 2] - t0);
        }

        float cx1 = t0 + dt / 3f;
        float cy1 = v0 + slope0 * (dt / 3f);
        float cx2 = t1 - dt / 3f;
        float cy2 = v1 - slope1 * (dt / 3f);
        return new BezierHandles(cx1, cy1, cx2, cy2);
    }

    public static void SetBezierHandle(BoneTimeline tl, int segmentIndex, int channel, BezierHandles handles)
    {
        if (segmentIndex < 0 || segmentIndex >= tl.Times.Length - 1) return;
        int ch = tl.ChannelCount;
        if (channel < 0 || channel >= ch) return;

        float t0 = tl.Times[segmentIndex];
        float t1 = tl.Times[segmentIndex + 1];
        var clamped = new BezierHandles(
            Math.Clamp(handles.Cx1, t0, t1),
            handles.Cy1,
            Math.Clamp(handles.Cx2, t0, t1),
            handles.Cy2);

        if (tl.CurveTypes[segmentIndex] != CurveType.Bezier || tl.Beziers[segmentIndex] == null)
        {
            ApplyCurvePreset(tl, segmentIndex, BezierPreset.Ease);
        }

        var arr = (BezierHandles[])tl.Beziers[segmentIndex]!.Clone();
        arr[channel] = clamped;
        tl.Beziers[segmentIndex] = arr;
        RebuildBezierLuts(tl);
    }

    public static void RebuildBezierLuts(BoneTimeline tl) =>
        tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, tl.ChannelCount, tl.CurveTypes, tl.Beziers);

    /// <summary>
    /// Audits an animation (typically Anim_Loop) for boundary mismatches where value(0) != value(duration).
    /// </summary>
    public static List<LoopSeamIssue> AuditSeamlessLoop(RigDocument doc, AnimationData anim, float tolerance = 0.01f)
    {
        var issues = new List<LoopSeamIssue>();
        if (anim.Duration <= 0.001f) return issues;

        foreach (var tl in anim.Timelines)
        {
            if (tl is BoneTimeline bt && bt.Times.Length >= 2)
            {
                float maxDelta = 0f;
                for (int c = 0; c < bt.ChannelCount; c++)
                {
                    float vStart = EvaluateBoneTimelineChannel(bt, c, 0f);
                    float vEnd = EvaluateBoneTimelineChannel(bt, c, anim.Duration);
                    float d = MathF.Abs(vEnd - vStart);
                    if (d > maxDelta) maxDelta = d;
                }
                if (maxDelta > tolerance)
                {
                    string bName = bt.BoneIndex >= 0 && bt.BoneIndex < doc.Bones.Count ? doc.Bones[bt.BoneIndex].Name : $"bone#{bt.BoneIndex}";
                    issues.Add(new LoopSeamIssue($"{bName} ({bt.Kind})", bt, maxDelta,
                        $"Start vs End drift = {maxDelta:F2} at t={anim.Duration:F2}s"));
                }
            }
            else if (tl is SlotColorTimeline sct && sct.Times.Length >= 2)
            {
                float maxDelta = 0f;
                int ch = sct.ChannelCount;
                int last = sct.Times.Length - 1;
                if (MathF.Abs(sct.Times[0]) <= 0.01f && MathF.Abs(sct.Times[last] - anim.Duration) <= 0.01f)
                {
                    for (int c = 0; c < ch; c++)
                    {
                        float d = MathF.Abs(sct.Values[last * ch + c] - sct.Values[c]);
                        if (d > maxDelta) maxDelta = d;
                    }
                    if (maxDelta > tolerance)
                    {
                        string sName = sct.SlotIndex >= 0 && sct.SlotIndex < doc.Slots.Count ? doc.Slots[sct.SlotIndex].Name : $"slot#{sct.SlotIndex}";
                        issues.Add(new LoopSeamIssue($"{sName} ({sct.Kind})", sct, maxDelta,
                            $"Color start vs end drift = {maxDelta:F2}"));
                    }
                }
            }
        }
        return issues;
    }

    /// <summary>
    /// Collects all unique keyframe timestamps across every timeline in an animation.
    /// </summary>
    public static float[] GetAllKeyTimes(AnimationData anim)
    {
        var set = new SortedSet<float>();
        foreach (var tl in anim.Timelines)
        {
            switch (tl)
            {
                case BoneTimeline bt: foreach (var t in bt.Times) set.Add(MathF.Round(t, 4)); break;
                case SlotAttachmentTimeline sat: foreach (var t in sat.Times) set.Add(MathF.Round(t, 4)); break;
                case SlotColorTimeline sct: foreach (var t in sct.Times) set.Add(MathF.Round(t, 4)); break;
                case IkConstraintTimeline ikt: foreach (var t in ikt.Times) set.Add(MathF.Round(t, 4)); break;
                case TransformConstraintTimeline tct: foreach (var t in tct.Times) set.Add(MathF.Round(t, 4)); break;
                case PathConstraintTimeline pct: foreach (var t in pct.Times) set.Add(MathF.Round(t, 4)); break;
                case DeformTimeline dt: foreach (var t in dt.Times) set.Add(MathF.Round(t, 4)); break;
                case DrawOrderTimeline dot: foreach (var k in dot.Keys) set.Add(MathF.Round(k.Time, 4)); break;
                case EventTimeline et: foreach (var k in et.Keys) set.Add(MathF.Round(k.Time, 4)); break;
            }
        }
        return set.ToArray();
    }

    public static BoneTimelineSnapshot Snapshot(BoneTimeline tl) => new(
        (float[])tl.Times.Clone(),
        (float[])tl.Values.Clone(),
        (CurveType[])tl.CurveTypes.Clone(),
        tl.Beziers.Select(b => b != null ? (BezierHandles[])b.Clone() : null).ToArray());

    public static void Restore(BoneTimeline tl, BoneTimelineSnapshot snap)
    {
        tl.Times = (float[])snap.Times.Clone();
        tl.Values = (float[])snap.Values.Clone();
        tl.CurveTypes = (CurveType[])snap.CurveTypes.Clone();
        tl.Beziers = snap.Beziers.Select(b => b != null ? (BezierHandles[])b.Clone() : null).ToArray();
        RebuildBezierLuts(tl);
    }

    // =========================================================================
    // Slot Attachment Timeline Editing (Layer Show / Hide / Sprite Swap Keys)
    // =========================================================================

    public static SlotAttachmentTimeline? FindSlotAttachmentTimeline(AnimationData anim, int slotIndex)
    {
        foreach (var tl in anim.Timelines)
            if (tl is SlotAttachmentTimeline sat && sat.SlotIndex == slotIndex)
                return sat;
        return null;
    }

    public static string? EvaluateSlotAttachment(SlotAttachmentTimeline tl, float time, string? setupAttachment)
    {
        int n = tl.Times.Length;
        if (n == 0 || time < tl.Times[0]) return setupAttachment;
        int f = 0;
        for (int i = 0; i < n - 1; i++)
        {
            if (time < tl.Times[i + 1]) { f = i; break; }
            f = i + 1;
        }
        return tl.AttachmentNames[f];
    }

    public static KeyframeDotState GetSlotAttachmentDotState(AnimationData? anim, SlotState? slot, float time)
    {
        if (anim == null || slot == null) return KeyframeDotState.Unkeyed;
        var tl = FindSlotAttachmentTimeline(anim, slot.Data.Index);
        string? currentAtt = slot.Attachment?.Name;

        if (tl == null || tl.Times.Length == 0)
        {
            bool dirty = !string.Equals(currentAtt, slot.Data.AttachmentName, StringComparison.Ordinal);
            return dirty ? KeyframeDotState.Modified : KeyframeDotState.Unkeyed;
        }

        string? expected = EvaluateSlotAttachment(tl, time, slot.Data.AttachmentName);
        if (!string.Equals(currentAtt, expected, StringComparison.Ordinal))
            return KeyframeDotState.Modified;

        return FindFrameIndex(tl.Times, time) >= 0 ? KeyframeDotState.KeyedAtTime : KeyframeDotState.KeyedElsewhere;
    }

    public static int UpsertSlotAttachmentKey(SlotAttachmentTimeline tl, float time, string? attachmentName)
    {
        time = MathF.Max(0f, time);
        int n = tl.Times.Length;
        int existing = FindFrameIndex(tl.Times, time);
        if (existing >= 0)
        {
            tl.AttachmentNames[existing] = attachmentName;
            return existing;
        }

        int insertIdx = 0;
        while (insertIdx < n && tl.Times[insertIdx] < time) insertIdx++;

        var newTimes = new float[n + 1];
        var newNames = new string?[n + 1];

        for (int i = 0; i < insertIdx; i++)
        {
            newTimes[i] = tl.Times[i];
            newNames[i] = tl.AttachmentNames[i];
        }
        newTimes[insertIdx] = time;
        newNames[insertIdx] = attachmentName;
        for (int i = insertIdx; i < n; i++)
        {
            newTimes[i + 1] = tl.Times[i];
            newNames[i + 1] = tl.AttachmentNames[i];
        }

        tl.Times = newTimes;
        tl.AttachmentNames = newNames;
        return insertIdx;
    }

    public static bool DeleteSlotAttachmentKey(SlotAttachmentTimeline tl, int frameIndex)
    {
        int n = tl.Times.Length;
        if (frameIndex < 0 || frameIndex >= n) return false;
        int nn = n - 1;
        var newTimes = new float[nn];
        var newNames = new string?[nn];
        int dst = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == frameIndex) continue;
            newTimes[dst] = tl.Times[i];
            newNames[dst] = tl.AttachmentNames[i];
            dst++;
        }
        tl.Times = newTimes;
        tl.AttachmentNames = newNames;
        return true;
    }

    public static int MoveSlotAttachmentKey(SlotAttachmentTimeline tl, int frameIndex, float newTime)
    {
        int n = tl.Times.Length;
        if (frameIndex < 0 || frameIndex >= n) return frameIndex;
        float minT = frameIndex > 0 ? tl.Times[frameIndex - 1] + 0.001f : 0f;
        float maxT = frameIndex < n - 1 ? tl.Times[frameIndex + 1] - 0.001f : float.MaxValue;
        tl.Times[frameIndex] = Math.Clamp(newTime, minT, maxT);
        return frameIndex;
    }

    public static SlotAttachmentTimelineSnapshot Snapshot(SlotAttachmentTimeline tl) => new(
        (float[])tl.Times.Clone(),
        (string?[])tl.AttachmentNames.Clone());

    public static void Restore(SlotAttachmentTimeline tl, SlotAttachmentTimelineSnapshot snap)
    {
        tl.Times = (float[])snap.Times.Clone();
        tl.AttachmentNames = (string?[])snap.AttachmentNames.Clone();
    }

    // =========================================================================
    // Slot Color / Alpha Timeline Editing (Layer Opacity Keyframing)
    // =========================================================================

    public static SlotColorTimeline? FindSlotAlphaTimeline(AnimationData anim, int slotIndex)
    {
        SlotColorTimeline? fallback = null;
        foreach (var tl in anim.Timelines)
        {
            if (tl is not SlotColorTimeline sct || sct.SlotIndex != slotIndex) continue;
            if (sct.Kind == SlotColorTimelineKind.Alpha) return sct;
            if (sct.Kind is SlotColorTimelineKind.Rgba or SlotColorTimelineKind.Rgba2)
                fallback ??= sct;
        }
        return fallback;
    }

    public static int GetAlphaChannelIndex(SlotColorTimelineKind kind) => kind switch
    {
        SlotColorTimelineKind.Alpha => 0,
        SlotColorTimelineKind.Rgba or SlotColorTimelineKind.Rgba2 => 3,
        _ => -1
    };

    public static float EvaluateSlotColorChannel(SlotColorTimeline tl, int channel, float time, float defaultValue)
    {
        int n = tl.Times.Length;
        int ch = tl.ChannelCount;
        if (n == 0 || channel < 0 || channel >= ch || time < tl.Times[0])
            return defaultValue;
        if (n == 1) return tl.Values[channel];
        if (time >= tl.Times[n - 1]) return tl.Values[(n - 1) * ch + channel];

        int f = 0;
        for (int i = 0; i < n - 1; i++)
        {
            if (time < tl.Times[i + 1]) { f = i; break; }
            f = i;
        }

        float v0 = tl.Values[f * ch + channel];
        if (f < tl.CurveTypes.Length && tl.CurveTypes[f] == CurveType.Stepped) return v0;

        float t0 = tl.Times[f];
        float t1 = tl.Times[f + 1];
        float v1 = tl.Values[(f + 1) * ch + channel];

        if (f < tl.CurveTypes.Length && tl.CurveTypes[f] == CurveType.Bezier &&
            tl.BezierLuts != null && f < tl.BezierLuts.Length &&
            tl.BezierLuts[f] is { } chLuts && channel < chLuts.Length && chLuts[channel] != null)
        {
            return chLuts[channel].Evaluate(time, t0, v0, t1, v1);
        }

        float denom = t1 - t0;
        float frac = denom > 1e-7f ? (time - t0) / denom : 0f;
        return v0 + (v1 - v0) * frac;
    }

    public static KeyframeDotState GetSlotAlphaDotState(AnimationData? anim, SlotState? slot, float time)
    {
        if (anim == null || slot == null) return KeyframeDotState.Unkeyed;
        var tl = FindSlotAlphaTimeline(anim, slot.Data.Index);
        float curAlpha = slot.Color.A;

        if (tl == null || tl.Times.Length == 0)
        {
            bool dirty = MathF.Abs(curAlpha - slot.Data.Color.A) > 0.005f;
            return dirty ? KeyframeDotState.Modified : KeyframeDotState.Unkeyed;
        }

        int alphaCh = GetAlphaChannelIndex(tl.Kind);
        if (alphaCh < 0) return KeyframeDotState.Unkeyed;

        float expected = EvaluateSlotColorChannel(tl, alphaCh, time, slot.Data.Color.A);
        if (MathF.Abs(curAlpha - expected) > 0.005f)
            return KeyframeDotState.Modified;

        return FindFrameIndex(tl.Times, time) >= 0 ? KeyframeDotState.KeyedAtTime : KeyframeDotState.KeyedElsewhere;
    }

    public static int UpsertSlotAlphaKey(SlotColorTimeline tl, float time, float alpha, Color4 setupColor, Color4? setupDarkColor = null)
    {
        time = MathF.Max(0f, time);
        alpha = Math.Clamp(alpha, 0f, 1f);
        int ch = tl.ChannelCount;
        int alphaCh = GetAlphaChannelIndex(tl.Kind);
        if (alphaCh < 0 || alphaCh >= ch) return -1;

        var vals = new float[ch];
        if (tl.Kind == SlotColorTimelineKind.Alpha)
        {
            vals[0] = alpha;
        }
        else if (tl.Kind == SlotColorTimelineKind.Rgba)
        {
            vals[0] = EvaluateSlotColorChannel(tl, 0, time, setupColor.R);
            vals[1] = EvaluateSlotColorChannel(tl, 1, time, setupColor.G);
            vals[2] = EvaluateSlotColorChannel(tl, 2, time, setupColor.B);
            vals[3] = alpha;
        }
        else if (tl.Kind == SlotColorTimelineKind.Rgba2)
        {
            var dc = setupDarkColor ?? new Color4(0f, 0f, 0f, 1f);
            vals[0] = EvaluateSlotColorChannel(tl, 0, time, setupColor.R);
            vals[1] = EvaluateSlotColorChannel(tl, 1, time, setupColor.G);
            vals[2] = EvaluateSlotColorChannel(tl, 2, time, setupColor.B);
            vals[3] = alpha;
            vals[4] = EvaluateSlotColorChannel(tl, 4, time, dc.R);
            vals[5] = EvaluateSlotColorChannel(tl, 5, time, dc.G);
            vals[6] = EvaluateSlotColorChannel(tl, 6, time, dc.B);
        }

        int n = tl.Times.Length;
        int existing = FindFrameIndex(tl.Times, time);
        if (existing >= 0)
        {
            tl.Values[existing * ch + alphaCh] = alpha;
            RebuildBezierLuts(tl);
            return existing;
        }

        int insertIdx = 0;
        while (insertIdx < n && tl.Times[insertIdx] < time) insertIdx++;

        var newTimes = new float[n + 1];
        var newValues = new float[(n + 1) * ch];
        var newCurves = new CurveType[n + 1];
        var newBeziers = new BezierHandles[]?[n + 1];

        for (int i = 0; i < insertIdx; i++)
        {
            newTimes[i] = tl.Times[i];
            Array.Copy(tl.Values, i * ch, newValues, i * ch, ch);
            newCurves[i] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBeziers[i] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
        }

        newTimes[insertIdx] = time;
        Array.Copy(vals, 0, newValues, insertIdx * ch, ch);
        newCurves[insertIdx] = CurveType.Linear;
        newBeziers[insertIdx] = null;

        for (int i = insertIdx; i < n; i++)
        {
            newTimes[i + 1] = tl.Times[i];
            Array.Copy(tl.Values, i * ch, newValues, (i + 1) * ch, ch);
            newCurves[i + 1] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBeziers[i + 1] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
        }

        if (insertIdx > 0 && newCurves[insertIdx - 1] == CurveType.Bezier)
        {
            newCurves[insertIdx - 1] = CurveType.Linear;
            newBeziers[insertIdx - 1] = null;
        }

        tl.Times = newTimes;
        tl.Values = newValues;
        tl.CurveTypes = newCurves;
        tl.Beziers = newBeziers;
        RebuildBezierLuts(tl);
        return insertIdx;
    }

    public static bool DeleteSlotColorKey(SlotColorTimeline tl, int frameIndex)
    {
        int n = tl.Times.Length;
        if (frameIndex < 0 || frameIndex >= n) return false;
        int ch = tl.ChannelCount;
        int nn = n - 1;

        var newTimes = new float[nn];
        var newValues = new float[nn * ch];
        var newCurves = new CurveType[nn];
        var newBeziers = new BezierHandles[]?[nn];

        int dst = 0;
        for (int i = 0; i < n; i++)
        {
            if (i == frameIndex) continue;
            newTimes[dst] = tl.Times[i];
            Array.Copy(tl.Values, i * ch, newValues, dst * ch, ch);
            newCurves[dst] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBeziers[dst] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
            dst++;
        }

        if (frameIndex > 0 && frameIndex - 1 < nn && newCurves[frameIndex - 1] == CurveType.Bezier)
        {
            newCurves[frameIndex - 1] = CurveType.Linear;
            newBeziers[frameIndex - 1] = null;
        }
        if (nn > 0)
        {
            newCurves[nn - 1] = CurveType.Linear;
            newBeziers[nn - 1] = null;
        }

        tl.Times = newTimes;
        tl.Values = newValues;
        tl.CurveTypes = newCurves;
        tl.Beziers = newBeziers;
        RebuildBezierLuts(tl);
        return true;
    }

    public static int MoveSlotColorKey(SlotColorTimeline tl, int frameIndex, float newTime)
    {
        int n = tl.Times.Length;
        if (frameIndex < 0 || frameIndex >= n) return frameIndex;
        int ch = tl.ChannelCount;

        float minT = frameIndex > 0 ? tl.Times[frameIndex - 1] + 0.001f : 0f;
        float maxT = frameIndex < n - 1 ? tl.Times[frameIndex + 1] - 0.001f : float.MaxValue;
        newTime = Math.Clamp(newTime, minT, maxT);

        float oldTime = tl.Times[frameIndex];
        tl.Times[frameIndex] = newTime;

        if (frameIndex > 0 && frameIndex - 1 < tl.CurveTypes.Length &&
            tl.CurveTypes[frameIndex - 1] == CurveType.Bezier &&
            frameIndex - 1 < tl.Beziers.Length && tl.Beziers[frameIndex - 1] is { } prevBez)
        {
            float t0 = tl.Times[frameIndex - 1];
            float ratioT = MathF.Max(1e-5f, newTime - t0) / MathF.Max(1e-5f, oldTime - t0);
            var updated = new BezierHandles[ch];
            for (int c = 0; c < ch; c++)
            {
                var h = prevBez[c];
                updated[c] = new BezierHandles(
                    Math.Clamp(t0 + (h.Cx1 - t0) * ratioT, t0, newTime), h.Cy1,
                    Math.Clamp(t0 + (h.Cx2 - t0) * ratioT, t0, newTime), h.Cy2);
            }
            tl.Beziers[frameIndex - 1] = updated;
        }

        if (frameIndex < n - 1 && frameIndex < tl.CurveTypes.Length &&
            tl.CurveTypes[frameIndex] == CurveType.Bezier &&
            frameIndex < tl.Beziers.Length && tl.Beziers[frameIndex] is { } nextBez)
        {
            float t2 = tl.Times[frameIndex + 1];
            float ratioT = MathF.Max(1e-5f, t2 - newTime) / MathF.Max(1e-5f, t2 - oldTime);
            var updated = new BezierHandles[ch];
            for (int c = 0; c < ch; c++)
            {
                var h = nextBez[c];
                updated[c] = new BezierHandles(
                    Math.Clamp(t2 - (t2 - h.Cx1) * ratioT, newTime, t2), h.Cy1,
                    Math.Clamp(t2 - (t2 - h.Cx2) * ratioT, newTime, t2), h.Cy2);
            }
            tl.Beziers[frameIndex] = updated;
        }

        RebuildBezierLuts(tl);
        return frameIndex;
    }

    public static void ApplyCurvePreset(SlotColorTimeline tl, int frameIndex, BezierPreset preset)
    {
        if (frameIndex < 0 || frameIndex >= tl.Times.Length - 1) return;
        int ch = tl.ChannelCount;

        if (preset == BezierPreset.Linear)
        {
            tl.CurveTypes[frameIndex] = CurveType.Linear;
            tl.Beziers[frameIndex] = null;
            RebuildBezierLuts(tl);
            return;
        }
        if (preset == BezierPreset.Stepped)
        {
            tl.CurveTypes[frameIndex] = CurveType.Stepped;
            tl.Beziers[frameIndex] = null;
            RebuildBezierLuts(tl);
            return;
        }

        float t0 = tl.Times[frameIndex];
        float t1 = tl.Times[frameIndex + 1];
        float dt = MathF.Max(1e-5f, t1 - t0);

        var handles = new BezierHandles[ch];
        for (int c = 0; c < ch; c++)
        {
            float v0 = tl.Values[frameIndex * ch + c];
            float v1 = tl.Values[(frameIndex + 1) * ch + c];
            float dv = v1 - v0;

            handles[c] = preset switch
            {
                BezierPreset.Flat or BezierPreset.Ease or BezierPreset.Auto => new BezierHandles(
                    t0 + dt * 0.3333f, v0,
                    t0 + dt * 0.6667f, v1),
                BezierPreset.EaseIn => new BezierHandles(
                    t0 + dt * 0.55f, v0,
                    t0 + dt * 0.85f, v0 + dv * 0.65f),
                BezierPreset.EaseOut => new BezierHandles(
                    t0 + dt * 0.15f, v0 + dv * 0.35f,
                    t0 + dt * 0.45f, v1),
                BezierPreset.Bounce => new BezierHandles(
                    t0 + dt * 0.25f, v1 + dv * 0.18f,
                    t0 + dt * 0.75f, v1),
                _ => new BezierHandles(t0 + dt * 0.3333f, v0 + dv * 0.3333f, t0 + dt * 0.6667f, v0 + dv * 0.6667f)
            };
        }

        tl.CurveTypes[frameIndex] = CurveType.Bezier;
        tl.Beziers[frameIndex] = handles;
        RebuildBezierLuts(tl);
    }

    public static void RebuildBezierLuts(SlotColorTimeline tl) =>
        tl.BezierLuts = BezierLut.BuildAll(tl.Times, tl.Values, tl.ChannelCount, tl.CurveTypes, tl.Beziers);

    public static SlotColorTimelineSnapshot Snapshot(SlotColorTimeline tl) => new(
        (float[])tl.Times.Clone(),
        (float[])tl.Values.Clone(),
        (CurveType[])tl.CurveTypes.Clone(),
        tl.Beziers.Select(b => b != null ? (BezierHandles[])b.Clone() : null).ToArray());

    public static void Restore(SlotColorTimeline tl, SlotColorTimelineSnapshot snap)
    {
        tl.Times = (float[])snap.Times.Clone();
        tl.Values = (float[])snap.Values.Clone();
        tl.CurveTypes = (CurveType[])snap.CurveTypes.Clone();
        tl.Beziers = snap.Beziers.Select(b => b != null ? (BezierHandles[])b.Clone() : null).ToArray();
        RebuildBezierLuts(tl);
    }

    public static int UpsertSlotColorKey(SlotColorTimeline tl, float time, float[] channelValues)
    {
        time = MathF.Max(0f, time);
        int ch = tl.ChannelCount;
        int n = tl.Times.Length;
        int existing = FindFrameIndex(tl.Times, time);

        if (existing >= 0)
        {
            for (int c = 0; c < ch && c < channelValues.Length; c++)
                tl.Values[existing * ch + c] = channelValues[c];
            RebuildBezierLuts(tl);
            return existing;
        }

        int insertIdx = 0;
        while (insertIdx < n && tl.Times[insertIdx] < time) insertIdx++;

        var newTimes = new float[n + 1];
        var newValues = new float[(n + 1) * ch];
        var newCurves = new CurveType[n + 1];
        var newBeziers = new BezierHandles[]?[n + 1];

        for (int i = 0; i < insertIdx; i++)
        {
            newTimes[i] = tl.Times[i];
            Array.Copy(tl.Values, i * ch, newValues, i * ch, ch);
            newCurves[i] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBeziers[i] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
        }

        newTimes[insertIdx] = time;
        for (int c = 0; c < ch && c < channelValues.Length; c++)
            newValues[insertIdx * ch + c] = channelValues[c];
        newCurves[insertIdx] = CurveType.Linear;
        newBeziers[insertIdx] = null;

        for (int i = insertIdx; i < n; i++)
        {
            newTimes[i + 1] = tl.Times[i];
            Array.Copy(tl.Values, i * ch, newValues, (i + 1) * ch, ch);
            newCurves[i + 1] = i < tl.CurveTypes.Length ? tl.CurveTypes[i] : CurveType.Linear;
            newBeziers[i + 1] = i < tl.Beziers.Length ? tl.Beziers[i] : null;
        }

        if (insertIdx > 0 && newCurves[insertIdx - 1] == CurveType.Bezier)
        {
            newCurves[insertIdx - 1] = CurveType.Linear;
            newBeziers[insertIdx - 1] = null;
        }

        tl.Times = newTimes;
        tl.Values = newValues;
        tl.CurveTypes = newCurves;
        tl.Beziers = newBeziers;
        RebuildBezierLuts(tl);
        return insertIdx;
    }

    // =========================================================================
    // Multi-Keyframe Copy & Paste (Ctrl+C / Ctrl+V)
    // =========================================================================

    public static TimelineClipboardData CopyKeyframes(IEnumerable<(TimelineData Timeline, int FrameIndex)> selection)
    {
        var items = new List<(TimelineData Timeline, int FrameIndex, float Time)>();
        float minTime = float.MaxValue;

        foreach (var (tl, frameIdx) in selection)
        {
            float[] times = tl switch
            {
                BoneTimeline bt => bt.Times,
                SlotAttachmentTimeline sat => sat.Times,
                SlotColorTimeline sct => sct.Times,
                _ => Array.Empty<float>()
            };
            if (frameIdx < 0 || frameIdx >= times.Length) continue;
            float t = times[frameIdx];
            if (t < minTime) minTime = t;
            items.Add((tl, frameIdx, t));
        }

        if (items.Count == 0)
            return TimelineClipboardData.Empty;

        var boneKeys = new List<CopiedBoneKey>();
        var attKeys = new List<CopiedSlotAttachmentKey>();
        var colorKeys = new List<CopiedSlotColorKey>();

        foreach (var (tl, f, t) in items)
        {
            float relTime = MathF.Max(0f, t - minTime);
            if (tl is BoneTimeline bt)
            {
                int ch = bt.ChannelCount;
                var vals = new float[ch];
                Array.Copy(bt.Values, f * ch, vals, 0, ch);
                var curve = f < bt.CurveTypes.Length ? bt.CurveTypes[f] : CurveType.Linear;
                BezierHandles[]? relBez = null;
                float srcDt = 0f;
                if (curve == CurveType.Bezier && f < bt.Beziers.Length && bt.Beziers[f] is { } bez && f + 1 < bt.Times.Length)
                {
                    srcDt = bt.Times[f + 1] - t;
                    relBez = new BezierHandles[bez.Length];
                    for (int c = 0; c < bez.Length; c++)
                        relBez[c] = new BezierHandles(bez[c].Cx1 - t, bez[c].Cy1, bez[c].Cx2 - t, bez[c].Cy2);
                }
                boneKeys.Add(new CopiedBoneKey(bt.BoneIndex, bt.Kind, ch, relTime, vals, curve, relBez, srcDt));
            }
            else if (tl is SlotAttachmentTimeline sat)
            {
                string? attName = f < sat.AttachmentNames.Length ? sat.AttachmentNames[f] : null;
                attKeys.Add(new CopiedSlotAttachmentKey(sat.SlotIndex, relTime, attName));
            }
            else if (tl is SlotColorTimeline sct)
            {
                int ch = sct.ChannelCount;
                var vals = new float[ch];
                Array.Copy(sct.Values, f * ch, vals, 0, ch);
                var curve = f < sct.CurveTypes.Length ? sct.CurveTypes[f] : CurveType.Linear;
                BezierHandles[]? relBez = null;
                float srcDt = 0f;
                if (curve == CurveType.Bezier && f < sct.Beziers.Length && sct.Beziers[f] is { } bez && f + 1 < sct.Times.Length)
                {
                    srcDt = sct.Times[f + 1] - t;
                    relBez = new BezierHandles[bez.Length];
                    for (int c = 0; c < bez.Length; c++)
                        relBez[c] = new BezierHandles(bez[c].Cx1 - t, bez[c].Cy1, bez[c].Cx2 - t, bez[c].Cy2);
                }
                colorKeys.Add(new CopiedSlotColorKey(sct.SlotIndex, sct.Kind, ch, relTime, vals, curve, relBez, srcDt));
            }
        }

        return new TimelineClipboardData(boneKeys, attKeys, colorKeys);
    }

    public static (IEditorCommand? Command, List<(TimelineData Timeline, int FrameIndex)> PastedKeys) PasteKeyframes(
        AnimationData targetAnim,
        TimelineClipboardData clipboard,
        float targetTime,
        float fps = 30f,
        int maxBoneCount = int.MaxValue,
        int maxSlotCount = int.MaxValue)
    {
        var pastedRefs = new List<(TimelineData Timeline, int FrameIndex)>();
        if (clipboard.IsEmpty)
            return (null, pastedRefs);

        float baseTime = SnapToFrame(MathF.Max(0f, targetTime), fps);
        var cmds = new List<IEditorCommand>();

        // 1. Bone timelines
        foreach (var group in clipboard.BoneKeys.GroupBy(k => (k.BoneIndex, k.Kind)))
        {
            if (group.Key.BoneIndex < 0 || group.Key.BoneIndex >= maxBoneCount) continue;
            var existing = FindBoneTimeline(targetAnim, group.Key.BoneIndex, group.Key.Kind);
            bool wasPresent = existing != null;
            var tl = existing ?? new BoneTimeline
            {
                BoneIndex = group.Key.BoneIndex,
                Kind = group.Key.Kind,
                ChannelCount = group.First().ChannelCount,
                Times = Array.Empty<float>(),
                Values = Array.Empty<float>(),
                CurveTypes = Array.Empty<CurveType>(),
                Beziers = Array.Empty<BezierHandles[]?>(),
                BezierLuts = Array.Empty<BezierLut[]?>()
            };

            var before = Snapshot(tl);
            var ordered = group.OrderBy(k => k.RelativeTime).ToList();
            var pastedTimes = new List<(float Time, CopiedBoneKey Key)>(ordered.Count);

            foreach (var k in ordered)
            {
                float t = SnapToFrame(baseTime + k.RelativeTime, fps);
                UpsertBoneKey(tl, t, k.Values);
                pastedTimes.Add((t, k));
            }

            // Restore Stepped / matching Bezier curves on pasted segments
            foreach (var (t, k) in pastedTimes)
            {
                int idx = FindFrameIndex(tl.Times, t);
                if (idx < 0) continue;
                if (k.CurveType == CurveType.Stepped)
                {
                    tl.CurveTypes[idx] = CurveType.Stepped;
                    tl.Beziers[idx] = null;
                }
                else if (k.CurveType == CurveType.Bezier && k.RelativeBeziers != null &&
                         idx + 1 < tl.Times.Length &&
                         MathF.Abs((tl.Times[idx + 1] - tl.Times[idx]) - k.SourceSegmentDt) <= 0.01f)
                {
                    var absBez = new BezierHandles[k.RelativeBeziers.Length];
                    for (int c = 0; c < absBez.Length; c++)
                    {
                        var h = k.RelativeBeziers[c];
                        absBez[c] = new BezierHandles(t + h.Cx1, h.Cy1, t + h.Cx2, h.Cy2);
                    }
                    tl.CurveTypes[idx] = CurveType.Bezier;
                    tl.Beziers[idx] = absBez;
                }
            }
            RebuildBezierLuts(tl);

            if (!wasPresent && !targetAnim.Timelines.Contains(tl))
                targetAnim.Timelines.Add(tl);

            var after = Snapshot(tl);
            cmds.Add(new BoneTimelineMutationCommand($"Paste {ordered.Count} key(s)", targetAnim, tl, wasPresent, before, after));

            foreach (var (t, _) in pastedTimes)
            {
                int idx = FindFrameIndex(tl.Times, t);
                if (idx >= 0) pastedRefs.Add((tl, idx));
            }
        }

        // 2. Slot Attachment timelines
        foreach (var group in clipboard.SlotAttachmentKeys.GroupBy(k => k.SlotIndex))
        {
            if (group.Key < 0 || group.Key >= maxSlotCount) continue;
            var existing = FindSlotAttachmentTimeline(targetAnim, group.Key);
            bool wasPresent = existing != null;
            var tl = existing ?? new SlotAttachmentTimeline
            {
                SlotIndex = group.Key,
                Times = Array.Empty<float>(),
                AttachmentNames = Array.Empty<string?>()
            };

            var before = Snapshot(tl);
            var ordered = group.OrderBy(k => k.RelativeTime).ToList();
            var times = new List<float>(ordered.Count);

            foreach (var k in ordered)
            {
                float t = SnapToFrame(baseTime + k.RelativeTime, fps);
                UpsertSlotAttachmentKey(tl, t, k.AttachmentName);
                times.Add(t);
            }

            if (!wasPresent && !targetAnim.Timelines.Contains(tl))
                targetAnim.Timelines.Add(tl);

            var after = Snapshot(tl);
            cmds.Add(new SlotAttachmentTimelineMutationCommand($"Paste {ordered.Count} attachment key(s)", targetAnim, tl, wasPresent, before, after));

            foreach (float t in times)
            {
                int idx = FindFrameIndex(tl.Times, t);
                if (idx >= 0) pastedRefs.Add((tl, idx));
            }
        }

        // 3. Slot Color/Alpha timelines
        foreach (var group in clipboard.SlotColorKeys.GroupBy(k => (k.SlotIndex, k.Kind)))
        {
            if (group.Key.SlotIndex < 0 || group.Key.SlotIndex >= maxSlotCount) continue;
            var existing = targetAnim.Timelines
                .OfType<SlotColorTimeline>()
                .FirstOrDefault(s => s.SlotIndex == group.Key.SlotIndex && s.Kind == group.Key.Kind);
            bool wasPresent = existing != null;
            var tl = existing ?? new SlotColorTimeline
            {
                SlotIndex = group.Key.SlotIndex,
                Kind = group.Key.Kind,
                ChannelCount = group.First().ChannelCount,
                Times = Array.Empty<float>(),
                Values = Array.Empty<float>(),
                CurveTypes = Array.Empty<CurveType>(),
                Beziers = Array.Empty<BezierHandles[]?>(),
                BezierLuts = Array.Empty<BezierLut[]?>()
            };

            var before = Snapshot(tl);
            var ordered = group.OrderBy(k => k.RelativeTime).ToList();
            var pastedTimes = new List<(float Time, CopiedSlotColorKey Key)>(ordered.Count);

            foreach (var k in ordered)
            {
                float t = SnapToFrame(baseTime + k.RelativeTime, fps);
                UpsertSlotColorKey(tl, t, k.Values);
                pastedTimes.Add((t, k));
            }

            foreach (var (t, k) in pastedTimes)
            {
                int idx = FindFrameIndex(tl.Times, t);
                if (idx < 0) continue;
                if (k.CurveType == CurveType.Stepped)
                {
                    tl.CurveTypes[idx] = CurveType.Stepped;
                    tl.Beziers[idx] = null;
                }
                else if (k.CurveType == CurveType.Bezier && k.RelativeBeziers != null &&
                         idx + 1 < tl.Times.Length &&
                         MathF.Abs((tl.Times[idx + 1] - tl.Times[idx]) - k.SourceSegmentDt) <= 0.01f)
                {
                    var absBez = new BezierHandles[k.RelativeBeziers.Length];
                    for (int c = 0; c < absBez.Length; c++)
                    {
                        var h = k.RelativeBeziers[c];
                        absBez[c] = new BezierHandles(t + h.Cx1, h.Cy1, t + h.Cx2, h.Cy2);
                    }
                    tl.CurveTypes[idx] = CurveType.Bezier;
                    tl.Beziers[idx] = absBez;
                }
            }
            RebuildBezierLuts(tl);

            if (!wasPresent && !targetAnim.Timelines.Contains(tl))
                targetAnim.Timelines.Add(tl);

            var after = Snapshot(tl);
            cmds.Add(new SlotColorTimelineMutationCommand($"Paste {ordered.Count} color key(s)", targetAnim, tl, wasPresent, before, after));

            foreach (var (t, _) in pastedTimes)
            {
                int idx = FindFrameIndex(tl.Times, t);
                if (idx >= 0) pastedRefs.Add((tl, idx));
            }
        }

        if (cmds.Count == 0)
            return (null, pastedRefs);

        targetAnim.RecomputeDuration();
        string desc = pastedRefs.Count == 1
            ? $"Paste Keyframe at {baseTime:F2}s"
            : $"Paste {pastedRefs.Count} Keyframes at {baseTime:F2}s";
        IEditorCommand batch = cmds.Count == 1 ? cmds[0] : new CompositeCommand(desc, cmds);
        return (batch, pastedRefs);
    }
}

public sealed record CopiedBoneKey(
    int BoneIndex,
    BoneTimelineKind Kind,
    int ChannelCount,
    float RelativeTime,
    float[] Values,
    CurveType CurveType,
    BezierHandles[]? RelativeBeziers,
    float SourceSegmentDt);

public sealed record CopiedSlotAttachmentKey(
    int SlotIndex,
    float RelativeTime,
    string? AttachmentName);

public sealed record CopiedSlotColorKey(
    int SlotIndex,
    SlotColorTimelineKind Kind,
    int ChannelCount,
    float RelativeTime,
    float[] Values,
    CurveType CurveType,
    BezierHandles[]? RelativeBeziers,
    float SourceSegmentDt);

public sealed class TimelineClipboardData
{
    public static readonly TimelineClipboardData Empty = new(
        Array.Empty<CopiedBoneKey>(),
        Array.Empty<CopiedSlotAttachmentKey>(),
        Array.Empty<CopiedSlotColorKey>());

    public IReadOnlyList<CopiedBoneKey> BoneKeys { get; }
    public IReadOnlyList<CopiedSlotAttachmentKey> SlotAttachmentKeys { get; }
    public IReadOnlyList<CopiedSlotColorKey> SlotColorKeys { get; }

    public int TotalCount => BoneKeys.Count + SlotAttachmentKeys.Count + SlotColorKeys.Count;
    public bool IsEmpty => TotalCount == 0;

    public TimelineClipboardData(
        IReadOnlyList<CopiedBoneKey> boneKeys,
        IReadOnlyList<CopiedSlotAttachmentKey> slotAttachmentKeys,
        IReadOnlyList<CopiedSlotColorKey> slotColorKeys)
    {
        BoneKeys = boneKeys;
        SlotAttachmentKeys = slotAttachmentKeys;
        SlotColorKeys = slotColorKeys;
    }
}

public sealed record BoneTimelineSnapshot(
    float[] Times,
    float[] Values,
    CurveType[] CurveTypes,
    BezierHandles[]?[] Beziers);

public sealed record SlotAttachmentTimelineSnapshot(
    float[] Times,
    string?[] AttachmentNames);

public sealed record SlotColorTimelineSnapshot(
    float[] Times,
    float[] Values,
    CurveType[] CurveTypes,
    BezierHandles[]?[] Beziers);
