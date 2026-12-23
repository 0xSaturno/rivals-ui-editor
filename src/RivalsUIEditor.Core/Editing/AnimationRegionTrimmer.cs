using System;
using System.Collections.Generic;
using System.Linq;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Editing;

/// <summary>
/// Non-destructively crops/trims a <see cref="RigDocument"/> to a composition Work Area / Export Region
/// <c>[regionStart, regionEnd]</c>, shifting <paramref name="regionStart"/> to <c>t = 0</c>, evaluating exact
/// boundary keyframes (including Bezier curves) at both endpoints, and trimming all GIF media clips so both
/// exported UE5.3 Spine assets and baked GIF atlases contain ONLY the selected composition region.
/// </summary>
public static class AnimationRegionTrimmer
{
    private const float Eps = 1e-4f;

    public static RigDocument TrimDocumentToRegion(
        RigDocument sourceDoc,
        float regionStart,
        float regionEnd,
        string? animationName)
    {
        ArgumentNullException.ThrowIfNull(sourceDoc);
        regionStart = MathF.Max(0f, regionStart);
        float regionLen = MathF.Max(0.033f, regionEnd - regionStart);
        regionEnd = regionStart + regionLen;

        // Deep-clone skeleton cleanly via v4.0.45 binary round-trip so the live editor document is untouched
        byte[] skelBytes = SkelBinaryWriter.Write(sourceDoc);
        var trimmed = SkelBinaryCodec.Read(skelBytes);
        trimmed.UeMetadata = sourceDoc.UeMetadata;
        trimmed.Atlas = sourceDoc.Atlas;
        trimmed.GifSources.AddRange(sourceDoc.GifSources);
        foreach (var clip in sourceDoc.MediaClips)
            trimmed.MediaClips.Add(clip.Clone());
        trimmed.BindAtlasRegions();

        // Only the animation the work area was set on; a rig's intro and outro keep their full length
        var anim = trimmed.FindAnimation(animationName ?? "Anim_Loop") ?? trimmed.Animations.FirstOrDefault();
        if (anim != null)
        {
            TrimAnimationInPlace(trimmed, anim, regionStart, regionEnd);
            TrimMediaClipsInPlace(trimmed, anim.Name, regionStart, regionEnd);

            // Guarantee the Spine runtime's recomputed Animation.Duration matches regionLen even if no
            // existing track had a keyframe reaching regionEnd (and no GIF clip covers regionEnd yet).
            anim.RecomputeDuration();
            bool coveredByMedia = trimmed.MediaClips.Any(c =>
                c.Enabled &&
                string.Equals(c.AnimationName, anim.Name, StringComparison.Ordinal) &&
                c.TimelineEnd >= regionLen - 0.01f);

            if (!coveredByMedia && anim.Duration < regionLen - 0.005f && trimmed.Bones.Count > 0)
            {
                var anchor = anim.Timelines.OfType<BoneTimeline>()
                    .FirstOrDefault(b => b.BoneIndex == 0 && b.Kind == BoneTimelineKind.Translate);
                if (anchor == null)
                {
                    anchor = new BoneTimeline
                    {
                        BoneIndex = 0,
                        Kind = BoneTimelineKind.Translate,
                        ChannelCount = 2,
                        Times = new[] { 0f, regionLen },
                        Values = new[] { 0f, 0f, 0f, 0f },
                        CurveTypes = new[] { CurveType.Linear, CurveType.Linear },
                        Beziers = new BezierHandles[]?[2]
                    };
                    TimelineEditor.RebuildBezierLuts(anchor);
                    anim.Timelines.Add(anchor);
                }
                else
                {
                    float[] endVal = SampleMultiChannel(anchor.Times, anchor.Values, anchor.CurveTypes, anchor.Beziers, anchor.BezierLuts, anchor.ChannelCount, regionLen);
                    TimelineEditor.UpsertBoneKey(anchor, regionLen, endVal);
                }
                anim.RecomputeDuration();
            }
        }

        trimmed.WorkAreaEnabled = false;
        trimmed.WorkAreaStart = 0f;
        trimmed.WorkAreaEnd = regionLen;
        return trimmed;
    }

    private static void TrimMediaClipsInPlace(RigDocument doc, string animName, float start, float end)
    {
        float len = end - start;
        for (int i = doc.MediaClips.Count - 1; i >= 0; i--)
        {
            var c = doc.MediaClips[i];
            if (!string.Equals(c.AnimationName, animName, StringComparison.Ordinal))
                continue;

            float clipStart = c.TimelineStart;
            float clipEnd = c.TimelineEnd;

            // Outside the export region completely
            if (clipEnd <= start + Eps || clipStart >= end - Eps)
            {
                doc.MediaClips.RemoveAt(i);
                continue;
            }

            float newStart = MathF.Max(clipStart, start);
            float newEnd = MathF.Min(clipEnd, end);
            float cutLeft = MathF.Max(0f, newStart - clipStart);

            c.PhaseOffsetSec += cutLeft;
            c.TimelineStart = MathF.Max(0f, newStart - start);
            c.TimelineDuration = MathF.Max(0.02f, MathF.Min(len - c.TimelineStart, newEnd - newStart));
        }
    }

    private static void TrimAnimationInPlace(RigDocument doc, AnimationData anim, float start, float end)
    {
        float len = end - start;
        var nextTimelines = new List<TimelineData>(anim.Timelines.Count);

        foreach (var tl in anim.Timelines)
        {
            TimelineData? trimmed = tl switch
            {
                BoneTimeline bt => TrimBoneTimeline(bt, start, end, len),
                SlotAttachmentTimeline sat => TrimSlotAttachmentTimeline(sat, start, end, len),
                SlotColorTimeline sct => TrimSlotColorTimeline(sct, start, end, len),
                IkConstraintTimeline ikt => TrimIkTimeline(ikt, start, end, len),
                TransformConstraintTimeline trt => TrimTransformTimeline(trt, start, end, len),
                PathConstraintTimeline pat => TrimPathTimeline(pat, start, end, len),
                DeformTimeline dt => TrimDeformTimeline(dt, start, end, len),
                DrawOrderTimeline dot => TrimDrawOrderTimeline(dot, start, end),
                EventTimeline evt => TrimEventTimeline(evt, start, end),
                _ => tl
            };

            if (trimmed != null && trimmed.FrameCount > 0)
                nextTimelines.Add(trimmed);
        }

        anim.Timelines.Clear();
        anim.Timelines.AddRange(nextTimelines);
        anim.RecomputeDuration();
    }

    private static BoneTimeline? TrimBoneTimeline(BoneTimeline src, float start, float end, float len)
    {
        if (src.Times.Length == 0 || src.Times[0] > end + Eps) return null;
        var (times, vals, curves, beziers) = TrimMultiChannelTrack(
            src.Times, src.Values, src.CurveTypes, src.Beziers, src.BezierLuts, src.ChannelCount, start, end, len);
        if (times.Length == 0) return null;

        var dst = new BoneTimeline
        {
            BoneIndex = src.BoneIndex,
            Kind = src.Kind,
            ChannelCount = src.ChannelCount,
            Times = times,
            Values = vals,
            CurveTypes = curves,
            Beziers = beziers
        };
        TimelineEditor.RebuildBezierLuts(dst);
        return dst;
    }

    private static SlotColorTimeline? TrimSlotColorTimeline(SlotColorTimeline src, float start, float end, float len)
    {
        if (src.Times.Length == 0 || src.Times[0] > end + Eps) return null;
        var (times, vals, curves, beziers) = TrimMultiChannelTrack(
            src.Times, src.Values, src.CurveTypes, src.Beziers, src.BezierLuts, src.ChannelCount, start, end, len);
        if (times.Length == 0) return null;

        var dst = new SlotColorTimeline
        {
            SlotIndex = src.SlotIndex,
            Kind = src.Kind,
            ChannelCount = src.ChannelCount,
            Times = times,
            Values = vals,
            CurveTypes = curves,
            Beziers = beziers
        };
        dst.BezierLuts = BezierLut.BuildAll(dst.Times, dst.Values, dst.ChannelCount, dst.CurveTypes, dst.Beziers);
        return dst;
    }

    private static TransformConstraintTimeline? TrimTransformTimeline(TransformConstraintTimeline src, float start, float end, float len)
    {
        if (src.Times.Length == 0 || src.Times[0] > end + Eps) return null;
        var (times, vals, curves, beziers) = TrimMultiChannelTrack(
            src.Times, src.Values, src.CurveTypes, src.Beziers, src.BezierLuts, 6, start, end, len);
        if (times.Length == 0) return null;

        var dst = new TransformConstraintTimeline
        {
            TransformConstraintIndex = src.TransformConstraintIndex,
            Times = times,
            Values = vals,
            CurveTypes = curves,
            Beziers = beziers
        };
        dst.BezierLuts = BezierLut.BuildAll(dst.Times, dst.Values, 6, dst.CurveTypes, dst.Beziers);
        return dst;
    }

    private static PathConstraintTimeline? TrimPathTimeline(PathConstraintTimeline src, float start, float end, float len)
    {
        if (src.Times.Length == 0 || src.Times[0] > end + Eps) return null;
        var (times, vals, curves, beziers) = TrimMultiChannelTrack(
            src.Times, src.Values, src.CurveTypes, src.Beziers, src.BezierLuts, src.ChannelCount, start, end, len);
        if (times.Length == 0) return null;

        var dst = new PathConstraintTimeline
        {
            PathConstraintIndex = src.PathConstraintIndex,
            Kind = src.Kind,
            ChannelCount = src.ChannelCount,
            Times = times,
            Values = vals,
            CurveTypes = curves,
            Beziers = beziers
        };
        dst.BezierLuts = BezierLut.BuildAll(dst.Times, dst.Values, dst.ChannelCount, dst.CurveTypes, dst.Beziers);
        return dst;
    }

    private static IkConstraintTimeline? TrimIkTimeline(IkConstraintTimeline src, float start, float end, float len)
    {
        if (src.Times.Length == 0 || src.Times[0] > end + Eps) return null;

        // Pack mix + softness into a 2-channel array so we can reuse exact curve sampling
        int n = src.Times.Length;
        var packed = new float[n * 2];
        for (int i = 0; i < n; i++)
        {
            packed[i * 2] = src.Mix[i];
            packed[i * 2 + 1] = src.Softness[i];
        }

        var (times, vals, curves, beziers) = TrimMultiChannelTrack(
            src.Times, packed, src.CurveTypes, src.Beziers, src.BezierLuts, 2, start, end, len);
        if (times.Length == 0) return null;

        int m = times.Length;
        var mix = new float[m];
        var soft = new float[m];
        var bend = new sbyte[m];
        var comp = new bool[m];
        var stretch = new bool[m];

        for (int i = 0; i < m; i++)
        {
            mix[i] = vals[i * 2];
            soft[i] = vals[i * 2 + 1];
            int origIdx = FindStepFrameIndex(src.Times, start + times[i]);
            bend[i] = src.BendDirection[origIdx];
            comp[i] = src.Compress[origIdx];
            stretch[i] = src.Stretch[origIdx];
        }

        var dst = new IkConstraintTimeline
        {
            IkConstraintIndex = src.IkConstraintIndex,
            Times = times,
            Mix = mix,
            Softness = soft,
            BendDirection = bend,
            Compress = comp,
            Stretch = stretch,
            CurveTypes = curves,
            Beziers = beziers
        };
        dst.BezierLuts = BezierLut.BuildAll(times, vals, 2, curves, beziers);
        return dst;
    }

    private static SlotAttachmentTimeline? TrimSlotAttachmentTimeline(SlotAttachmentTimeline src, float start, float end, float len)
    {
        if (src.Times.Length == 0) return null;
        var times = new List<float>();
        var names = new List<string?>();

        // State active at regionStart (if timeline started at or before regionStart)
        if (src.Times[0] <= start + Eps)
        {
            int idx = FindStepFrameIndex(src.Times, start);
            times.Add(0f);
            names.Add(src.AttachmentNames[idx]);
        }

        for (int i = 0; i < src.Times.Length; i++)
        {
            float t = src.Times[i];
            if (t <= start + Eps || t > end + Eps) continue;
            times.Add(MathF.Min(len, t - start));
            names.Add(src.AttachmentNames[i]);
        }

        if (times.Count == 0) return null;
        return new SlotAttachmentTimeline
        {
            SlotIndex = src.SlotIndex,
            Times = times.ToArray(),
            AttachmentNames = names.ToArray()
        };
    }

    private static DeformTimeline? TrimDeformTimeline(DeformTimeline src, float start, float end, float len)
    {
        if (src.Times.Length == 0 || src.Times[0] > end + Eps) return null;

        var outTimes = new List<float>();
        var outVerts = new List<float[]>();
        var outCurves = new List<CurveType>();
        var outBeziers = new List<BezierHandles?>();

        // Only emit t = 0 boundary if the timeline is already active at regionStart (Spine leaves tracks unapplied before Times[0])
        if (src.Times[0] <= start + Eps)
        {
            int exactStart = FindExactFrame(src.Times, start);
            outTimes.Add(0f);
            outVerts.Add(SampleDeformAt(src, start));
            if (exactStart >= 0 && exactStart < src.CurveTypes.Length)
            {
                outCurves.Add(src.CurveTypes[exactStart]);
                outBeziers.Add(ShiftBezier(src.Beziers[exactStart], -start));
            }
            else
            {
                outCurves.Add(CurveType.Linear);
                outBeziers.Add(null);
            }
        }

        // Interior frames strictly inside (start, end)
        for (int i = 0; i < src.Times.Length; i++)
        {
            float t = src.Times[i];
            if (t <= start + Eps || t >= end - Eps) continue;
            outTimes.Add(t - start);
            outVerts.Add((float[])src.FrameVertices[i].Clone());
            outCurves.Add(i < src.CurveTypes.Length ? src.CurveTypes[i] : CurveType.Linear);
            outBeziers.Add(i < src.Beziers.Length ? ShiftBezier(src.Beziers[i], -start) : null);
        }

        // End boundary at t = len (unless start == end)
        if (len > Eps)
        {
            // If last segment was Bezier from an interior key that overshot regionEnd, make that closing segment Linear
            // so the boundary pose at t=len matches exact sampled vertices without handle overshoot.
            int lastSeg = outCurves.Count - 1;
            if (lastSeg >= 0 && outCurves[lastSeg] == CurveType.Bezier)
            {
                int origEnd = FindExactFrame(src.Times, end);
                if (origEnd < 0)
                {
                    outCurves[lastSeg] = CurveType.Linear;
                    outBeziers[lastSeg] = null;
                }
            }

            outTimes.Add(len);
            outVerts.Add(SampleDeformAt(src, end));
            outCurves.Add(CurveType.Linear);
            outBeziers.Add(null);
        }

        var dst = new DeformTimeline
        {
            SkinIndex = src.SkinIndex,
            SlotIndex = src.SlotIndex,
            AttachmentName = src.AttachmentName,
            Attachment = src.Attachment,
            Times = outTimes.ToArray(),
            FrameVertices = outVerts.ToArray(),
            CurveTypes = outCurves.ToArray(),
            Beziers = outBeziers.ToArray(),
            BezierLuts = new BezierLut?[outTimes.Count]
        };

        for (int f = 0; f < dst.Times.Length - 1; f++)
        {
            if (dst.CurveTypes[f] == CurveType.Bezier && dst.Beziers[f].HasValue)
            {
                var bh = dst.Beziers[f]!.Value;
                dst.BezierLuts[f] = BezierLut.Build(dst.Times[f], 0f, bh.Cx1, bh.Cy1, bh.Cx2, bh.Cy2, dst.Times[f + 1], 1f);
            }
        }
        return dst;
    }

    private static DrawOrderTimeline? TrimDrawOrderTimeline(DrawOrderTimeline src, float start, float end)
    {
        if (src.Keys.Count == 0) return null;
        var dst = new DrawOrderTimeline();

        if (src.Keys[0].Time <= start + Eps)
        {
            int idx = 0;
            for (int i = 0; i < src.Keys.Count; i++)
            {
                if (src.Keys[i].Time <= start + Eps) idx = i;
                else break;
            }
            dst.Keys.Add(CloneDrawOrderKey(src.Keys[idx], 0f));
        }

        foreach (var k in src.Keys)
        {
            if (k.Time <= start + Eps || k.Time > end + Eps) continue;
            dst.Keys.Add(CloneDrawOrderKey(k, k.Time - start));
        }

        return dst.Keys.Count > 0 ? dst : null;
    }

    private static EventTimeline? TrimEventTimeline(EventTimeline src, float start, float end)
    {
        if (src.Keys.Count == 0) return null;
        var dst = new EventTimeline();
        foreach (var k in src.Keys)
        {
            if (k.Time < start - Eps || k.Time > end + Eps) continue;
            dst.Keys.Add(new EventKey
            {
                Time = MathF.Max(0f, k.Time - start),
                EventIndex = k.EventIndex,
                IntValue = k.IntValue,
                FloatValue = k.FloatValue,
                HasCustomString = k.HasCustomString,
                StringValue = k.StringValue,
                Volume = k.Volume,
                Balance = k.Balance
            });
        }
        return dst.Keys.Count > 0 ? dst : null;
    }

    private static DrawOrderKey CloneDrawOrderKey(DrawOrderKey src, float newTime)
    {
        var copy = new DrawOrderKey
        {
            Time = newTime,
            DrawOrder = src.DrawOrder != null ? (int[])src.DrawOrder.Clone() : null
        };
        copy.RawOffsets.AddRange(src.RawOffsets);
        return copy;
    }

    // =========================================================================
    // Multi-Channel Curve Sampling & Trimming
    // =========================================================================

    private static (float[] Times, float[] Values, CurveType[] Curves, BezierHandles[]?[] Beziers)
        TrimMultiChannelTrack(
            float[] srcTimes,
            float[] srcValues,
            CurveType[] srcCurves,
            BezierHandles[]?[] srcBeziers,
            BezierLut[]?[]? srcLuts,
            int ch,
            float start,
            float end,
            float len)
    {
        var outTimes = new List<float>();
        var outValues = new List<float>();
        var outCurves = new List<CurveType>();
        var outBeziers = new List<BezierHandles[]?>();

        // 1. Start keyframe at t = 0 ONLY when the source timeline is already active at regionStart
        // (In Spine runtime, tracks with Times[0] > t do not apply until Times[0]!)
        if (srcTimes[0] <= start + Eps)
        {
            int exactStart = FindExactFrame(srcTimes, start);
            float[] startVal = SampleMultiChannel(srcTimes, srcValues, srcCurves, srcBeziers, srcLuts, ch, start);
            outTimes.Add(0f);
            outValues.AddRange(startVal);
            if (exactStart >= 0 && exactStart < srcCurves.Length)
            {
                outCurves.Add(srcCurves[exactStart]);
                outBeziers.Add(ShiftBezierArray(srcBeziers, exactStart, -start));
            }
            else
            {
                // Mid-segment cut at start: preserve Stepped if inside a Stepped hold, else Linear to next interior key
                int prevIdx = FindStepFrameIndex(srcTimes, start);
                bool stepped = prevIdx >= 0 && prevIdx < srcCurves.Length && srcCurves[prevIdx] == CurveType.Stepped && start >= srcTimes[0];
                outCurves.Add(stepped ? CurveType.Stepped : CurveType.Linear);
                outBeziers.Add(null);
            }
        }

        // 2. Interior keyframes strictly inside (start, end)
        for (int i = 0; i < srcTimes.Length; i++)
        {
            float t = srcTimes[i];
            if (t <= start + Eps || t >= end - Eps) continue;

            outTimes.Add(t - start);
            int baseIdx = i * ch;
            for (int c = 0; c < ch; c++)
                outValues.Add(srcValues[baseIdx + c]);
            outCurves.Add(i < srcCurves.Length ? srcCurves[i] : CurveType.Linear);
            outBeziers.Add(ShiftBezierArray(srcBeziers, i, -start));
        }

        // 3. End keyframe at t = len
        if (len > Eps)
        {
            int exactEnd = FindExactFrame(srcTimes, end);
            // If the segment leading into regionEnd was Bezier and we cut mid-segment, flatten to Linear so
            // the end boundary matches exact evaluated value without Bezier overshoot past regionEnd.
            int lastSeg = outCurves.Count - 1;
            if (lastSeg >= 0 && outCurves[lastSeg] == CurveType.Bezier && exactEnd < 0)
            {
                outCurves[lastSeg] = CurveType.Linear;
                outBeziers[lastSeg] = null;
            }

            float[] endVal = SampleMultiChannel(srcTimes, srcValues, srcCurves, srcBeziers, srcLuts, ch, end);
            outTimes.Add(len);
            outValues.AddRange(endVal);
            outCurves.Add(CurveType.Linear);
            outBeziers.Add(null);
        }

        return (outTimes.ToArray(), outValues.ToArray(), outCurves.ToArray(), outBeziers.ToArray());
    }

    private static float[] SampleMultiChannel(
        float[] times,
        float[] values,
        CurveType[] curves,
        BezierHandles[]?[] beziers,
        BezierLut[]?[]? luts,
        int ch,
        float time)
    {
        var result = new float[ch];
        int n = times.Length;
        if (n == 0) return result;
        if (time <= times[0] + Eps || n == 1)
        {
            Array.Copy(values, 0, result, 0, ch);
            return result;
        }
        if (time >= times[n - 1] - Eps)
        {
            Array.Copy(values, (n - 1) * ch, result, 0, ch);
            return result;
        }

        int frame = FindStepFrameIndex(times, time);
        if (frame >= n - 1)
        {
            Array.Copy(values, (n - 1) * ch, result, 0, ch);
            return result;
        }

        float t0 = times[frame];
        float t1 = times[frame + 1];
        var ctype = frame < curves.Length ? curves[frame] : CurveType.Linear;

        if (ctype == CurveType.Stepped || t1 - t0 <= 1e-7f)
        {
            Array.Copy(values, frame * ch, result, 0, ch);
            return result;
        }

        float alpha = Math.Clamp((time - t0) / (t1 - t0), 0f, 1f);
        for (int c = 0; c < ch; c++)
        {
            float v0 = values[frame * ch + c];
            float v1 = values[(frame + 1) * ch + c];
            if (ctype == CurveType.Bezier)
            {
                BezierLut? lut = luts != null && frame < luts.Length && luts[frame] != null && c < luts[frame]!.Length
                    ? luts[frame]![c]
                    : null;
                if (lut == null && frame < beziers.Length && beziers[frame] != null && c < beziers[frame]!.Length)
                {
                    var bh = beziers[frame]![c];
                    lut = BezierLut.Build(t0, v0, bh.Cx1, bh.Cy1, bh.Cx2, bh.Cy2, t1, v1);
                }
                result[c] = lut != null ? lut.Evaluate(time, t0, v0, t1, v1) : v0 + (v1 - v0) * alpha;
            }
            else
            {
                result[c] = v0 + (v1 - v0) * alpha;
            }
        }
        return result;
    }

    private static float[] SampleDeformAt(DeformTimeline src, float time)
    {
        int n = src.Times.Length;
        if (n == 0) return Array.Empty<float>();
        if (time <= src.Times[0] + Eps || n == 1)
            return (float[])src.FrameVertices[0].Clone();
        if (time >= src.Times[n - 1] - Eps)
            return (float[])src.FrameVertices[n - 1].Clone();

        int frame = FindStepFrameIndex(src.Times, time);
        if (frame >= n - 1) return (float[])src.FrameVertices[n - 1].Clone();

        var v0 = src.FrameVertices[frame];
        var v1 = src.FrameVertices[frame + 1];
        var ctype = frame < src.CurveTypes.Length ? src.CurveTypes[frame] : CurveType.Linear;
        if (ctype == CurveType.Stepped) return (float[])v0.Clone();

        float t0 = src.Times[frame];
        float t1 = src.Times[frame + 1];
        float pct = t1 > t0 ? Math.Clamp((time - t0) / (t1 - t0), 0f, 1f) : 0f;
        if (ctype == CurveType.Bezier)
        {
            var lut = src.BezierLuts != null && frame < src.BezierLuts.Length ? src.BezierLuts[frame] : null;
            if (lut == null && frame < src.Beziers.Length && src.Beziers[frame].HasValue)
            {
                var bh = src.Beziers[frame]!.Value;
                lut = BezierLut.Build(t0, 0f, bh.Cx1, bh.Cy1, bh.Cx2, bh.Cy2, t1, 1f);
            }
            if (lut != null) pct = lut.Evaluate(time, t0, 0f, t1, 1f);
        }

        int len = Math.Min(v0.Length, v1.Length);
        var res = new float[len];
        for (int i = 0; i < len; i++)
            res[i] = v0[i] + (v1[i] - v0[i]) * pct;
        return res;
    }

    private static BezierHandles[]? ShiftBezierArray(BezierHandles[]?[] arr, int frameIdx, float deltaT)
    {
        if (frameIdx < 0 || frameIdx >= arr.Length || arr[frameIdx] == null) return null;
        var src = arr[frameIdx]!;
        var copy = new BezierHandles[src.Length];
        for (int c = 0; c < src.Length; c++)
            copy[c] = new BezierHandles(src[c].Cx1 + deltaT, src[c].Cy1, src[c].Cx2 + deltaT, src[c].Cy2);
        return copy;
    }

    private static BezierHandles? ShiftBezier(BezierHandles? bh, float deltaT)
        => bh.HasValue ? new BezierHandles(bh.Value.Cx1 + deltaT, bh.Value.Cy1, bh.Value.Cx2 + deltaT, bh.Value.Cy2) : null;

    private static int FindExactFrame(float[] times, float t)
    {
        for (int i = 0; i < times.Length; i++)
            if (MathF.Abs(times[i] - t) <= Eps) return i;
        return -1;
    }

    private static int FindStepFrameIndex(float[] times, float t)
    {
        if (times.Length <= 1 || t <= times[0]) return 0;
        int lo = 0, hi = times.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (times[mid] <= t + Eps) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }
}
