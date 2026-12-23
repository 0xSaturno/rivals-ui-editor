using System;
using System.Collections.Generic;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Runtime;

public sealed class MixerTrack
{
    public int TrackIndex { get; init; }
    public AnimationData? Animation { get; set; }
    public float Time { get; set; }
    public float Alpha { get; set; } = 0.5f;
    public float Speed { get; set; } = 1.0f;
    public bool Loop { get; set; } = true;
    public bool Enabled { get; set; } = false;
    public MixBlend Blend { get; set; } = MixBlend.Replace;
}

/// <summary>
/// Live multi-track animation mixer (docs/04 §4.5):
/// Layers overlay animation tracks (Track 1..N) with independent alpha weights, speeds,
/// looping, and MixBlend modes on top of the primary base animation.
/// </summary>
public sealed class AnimationMixer
{
    public List<MixerTrack> OverlayTracks { get; } = new()
    {
        new MixerTrack { TrackIndex = 1, Alpha = 0.5f, Speed = 1.0f, Loop = true, Enabled = false, Blend = MixBlend.Replace }
    };

    public void ResetTimes()
    {
        foreach (var t in OverlayTracks) t.Time = 0f;
    }

    public void Advance(double deltaSeconds)
    {
        foreach (var tr in OverlayTracks)
        {
            if (!tr.Enabled || tr.Animation == null || tr.Animation.Duration <= 0.0001f) continue;
            float next = tr.Time + (float)(deltaSeconds * tr.Speed);
            if (tr.Loop)
            {
                next %= tr.Animation.Duration;
                if (next < 0f) next += tr.Animation.Duration;
            }
            else if (next > tr.Animation.Duration)
            {
                next = tr.Animation.Duration;
            }
            tr.Time = next;
        }
    }

    public void ApplyOverlays(RigState rig, bool stepped = false, float fps = 30f)
    {
        foreach (var tr in OverlayTracks)
        {
            if (!tr.Enabled || tr.Animation == null || tr.Alpha <= 0.001f) continue;
            RigEvaluator.ApplyAnimation(
                rig,
                tr.Animation,
                tr.Time,
                loop: tr.Loop,
                alpha: Math.Clamp(tr.Alpha, 0f, 1f),
                blend: tr.Blend,
                stepped: stepped,
                fps: fps);
        }
    }
}
