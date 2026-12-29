using System;
using System.Collections.Generic;

namespace RivalsUIEditor.Core.Models;

public sealed class GifDecodedFrame
{
    public byte[] RgbaBytes { get; init; } = Array.Empty<byte>();
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>Cumulative start timestamp in seconds within the source GIF.</summary>
    public float StartTimeSec { get; init; }
    /// <summary>Display duration of this frame in seconds.</summary>
    public float DurationSec { get; init; }
}

/// <summary>
/// Non-destructive decoded animated GIF source shared by one or more <see cref="GifMediaClip"/> timeline blocks.
/// Raw bytes are preserved losslessly inside .ruiproj workspaces so trimming, splitting, or re-optimizing never degrades quality.
/// </summary>
public sealed class GifSourceAsset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string FileName { get; set; } = "clip.gif";
    /// <summary>The GIF file, or the animated WebP made from a video.</summary>
    public byte[] RawGifBytes { get; set; } = Array.Empty<byte>();
    public bool IsVideo => Editing.FfmpegVideoService.IsVideoFile(FileName);
    public int Width { get; set; }
    public int Height { get; set; }
    public List<GifDecodedFrame> Frames { get; } = new();
    public float TotalDurationSec { get; set; }
    public float NativeFps => TotalDurationSec > 0.001f && Frames.Count > 0 ? Frames.Count / TotalDurationSec : 15f;

    public int SampleFrameIndexAt(float sourceTimeSec)
    {
        int n = Frames.Count;
        if (n <= 1) return 0;
        if (sourceTimeSec <= 0f) return 0;
        if (sourceTimeSec >= TotalDurationSec) return n - 1;

        int lo = 0, hi = n - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            var f = Frames[mid];
            if (sourceTimeSec < f.StartTimeSec)
                hi = mid - 1;
            else if (sourceTimeSec >= f.StartTimeSec + f.DurationSec)
                lo = mid + 1;
            else
                return mid;
        }

        return Math.Clamp(lo, 0, n - 1);
    }
}

/// <summary>
/// Premiere Pro–style non-destructive GIF media clip block bound to a Spine Bone + Slot.
/// Supports timeline sliding, left/right trimming, Alt+drag speed stretching, looping, razor splitting,
/// standard Spine Bone transform keyframes (Translate/Rotate/Scale/Shear), and smart export atlas baking.
/// </summary>
public sealed class GifMediaClip
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "GIF Clip";
    public string SourceId { get; set; } = string.Empty;
    public string AnimationName { get; set; } = "Anim_Loop";

    /// <summary>Dedicated Bone index hosting this clip's Translate/Rotate/Scale/Shear keyframes.</summary>
    public int BoneIndex { get; set; }
    /// <summary>Dedicated Slot index hosting this clip's rendered quad in DrawOrder (inside clipping mask).</summary>
    public int SlotIndex { get; set; }

    // Premiere-style timeline placement & trim
    public float TimelineStart { get; set; }
    public float TimelineDuration { get; set; } = 3.0f;
    public float SourceIn { get; set; }
    public float SourceOut { get; set; } = 3.0f;
    /// <summary>Optional phase offset (in timeline seconds) applied when cropping a looping clip to a Work Area.</summary>
    public float PhaseOffsetSec { get; set; }
    public float Speed { get; set; } = 1.0f;
    public bool Loop { get; set; } = true;
    public bool Enabled { get; set; } = true;

    // On-screen display dimensions in Spine world units (preserved even if export texture resolution is scaled down!)
    public float DisplayWidth { get; set; } = 400f;
    public float DisplayHeight { get; set; } = 192f;

    // Per-clip export atlas optimization defaults
    public float TargetFps { get; set; } = 15f;
    public float ResolutionScale { get; set; } = 1.0f;
    public float DedupThreshold { get; set; } = 0.015f;
    public bool QuantizeColors { get; set; } = false;

    public float TimelineEnd => TimelineStart + TimelineDuration;

    public int? EvaluateSourceFrameIndex(GifSourceAsset source, float timelineTime)
    {
        if (!Enabled || source.Frames.Count == 0) return null;
        if (timelineTime < TimelineStart - 1e-4f || timelineTime > TimelineStart + TimelineDuration + 1e-4f)
            return null;

        float localElapsed = (MathF.Max(0f, timelineTime - TimelineStart) + PhaseOffsetSec) * Math.Clamp(Speed, 0.05f, 16f);
        float srcIn = Math.Clamp(SourceIn, 0f, MathF.Max(0f, source.TotalDurationSec - 0.005f));
        float srcOut = Math.Clamp(SourceOut, srcIn + 0.01f, MathF.Max(srcIn + 0.01f, source.TotalDurationSec));
        float trimSpan = MathF.Max(0.01f, srcOut - srcIn);

        float srcTime;
        if (Loop)
        {
            srcTime = srcIn + (localElapsed % trimSpan);
        }
        else
        {
            srcTime = srcIn + MathF.Min(localElapsed, trimSpan - 0.0001f);
        }

        return source.SampleFrameIndexAt(srcTime);
    }

    public GifMediaClip Clone() => new()
    {
        Id = Id,
        Name = Name,
        SourceId = SourceId,
        AnimationName = AnimationName,
        BoneIndex = BoneIndex,
        SlotIndex = SlotIndex,
        TimelineStart = TimelineStart,
        TimelineDuration = TimelineDuration,
        SourceIn = SourceIn,
        SourceOut = SourceOut,
        PhaseOffsetSec = PhaseOffsetSec,
        Speed = Speed,
        Loop = Loop,
        Enabled = Enabled,
        DisplayWidth = DisplayWidth,
        DisplayHeight = DisplayHeight,
        TargetFps = TargetFps,
        ResolutionScale = ResolutionScale,
        DedupThreshold = DedupThreshold,
        QuantizeColors = QuantizeColors
    };
}

/// <summary>Live runtime media frame bound to a SlotState during frame evaluation.</summary>
public readonly record struct RuntimeMediaFrame(
    GifSourceAsset Source,
    int FrameIndex,
    float DisplayWidth,
    float DisplayHeight);
