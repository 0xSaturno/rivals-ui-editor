using System;
using System.Text.Json.Serialization;

namespace RivalsUIEditor.Core.Models;

public enum MotionPresetKind
{
    IdleBreathe,
    HairCapeSway,
    FloatingBob,
    ParallaxDrift,
    GlowPulse,
    ShimmerFlash
}

/// <summary>
/// Non-destructive procedural motion (adjustment layer) evaluated on top of an animation's keyframes.
/// Never writes keys; baked into real timelines only when exporting.
/// </summary>
public sealed class MotionLayer
{
    public const float MinIntensity = 0.01f;
    public const float MaxIntensity = 4f;

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public MotionPresetKind Kind { get; set; }
    public string AnimationName { get; set; } = "Anim_Loop";
    public int BoneIndex { get; set; } = -1;
    public int SlotIndex { get; set; } = -1;
    public float Intensity { get; set; } = 1f;
    public int Cycles { get; set; } = 1;
    public bool CascadeChildren { get; set; } = true;
    public float Start { get; set; }
    public float Duration { get; set; } = 3f;
    public bool Enabled { get; set; } = true;

    [JsonIgnore] public float End => Start + Duration;
    [JsonIgnore] public bool TargetsSlot => Kind is MotionPresetKind.GlowPulse or MotionPresetKind.ShimmerFlash;

    public MotionLayer Clone() => (MotionLayer)MemberwiseClone();

    public void CopyValuesFrom(MotionLayer o)
    {
        Kind = o.Kind; AnimationName = o.AnimationName;
        BoneIndex = o.BoneIndex; SlotIndex = o.SlotIndex;
        Intensity = o.Intensity; Cycles = o.Cycles; CascadeChildren = o.CascadeChildren;
        Start = o.Start; Duration = o.Duration; Enabled = o.Enabled;
    }

    public string KindLabel => Kind switch
    {
        MotionPresetKind.IdleBreathe => "Breathe",
        MotionPresetKind.HairCapeSway => "Sway",
        MotionPresetKind.FloatingBob => "Float",
        MotionPresetKind.ParallaxDrift => "Drift",
        MotionPresetKind.GlowPulse => "Glow",
        MotionPresetKind.ShimmerFlash => "Shimmer",
        _ => Kind.ToString()
    };

    public string TargetName(RigDocument doc) => TargetsSlot
        ? (SlotIndex >= 0 && SlotIndex < doc.Slots.Count ? doc.Slots[SlotIndex].Name : $"slot#{SlotIndex}")
        : (BoneIndex >= 0 && BoneIndex < doc.Bones.Count ? doc.Bones[BoneIndex].Name : $"bone#{BoneIndex}");
}
