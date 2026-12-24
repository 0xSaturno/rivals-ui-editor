using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

/// <summary>An endless line things snap to: every point p where Normal · p = Offset. Normal has length 1, so slanted lines work too.</summary>
public readonly record struct SnapLine(Vector2 Normal, float Offset)
{
    public static SnapLine Vertical(float x) => new(Vector2.UnitX, x);
    public static SnapLine Horizontal(float y) => new(Vector2.UnitY, y);

    public static SnapLine Through(Vector2 a, Vector2 b)
    {
        var along = Vector2.Normalize(b - a);
        var normal = new Vector2(along.Y, -along.X);
        return new SnapLine(normal, Vector2.Dot(normal, a));
    }
}

public static class SnapSolver
{
    /// <summary>The nameplate as the game shows it: its two slanted sides, top, bottom and both centre lines.</summary>
    public static readonly SnapLine[] PlateLines = BuildPlateLines();

    private static SnapLine[] BuildPlateLines()
    {
        const float bottom = NameplateTemplateFactory.SafeFrameY, height = NameplateTemplateFactory.SafeFrameHeight;
        var p = NameplateTemplateFactory.InGameCutoutPolygon; // top left, bottom left, bottom right, top right
        return new[]
        {
            SnapLine.Through(new(p[0], p[1]), new(p[2], p[3])),
            SnapLine.Through(new(p[4], p[5]), new(p[6], p[7])),
            SnapLine.Horizontal(bottom),
            SnapLine.Horizontal(bottom + height),
            SnapLine.Horizontal(bottom + height * 0.5f),
            SnapLine.Vertical(NameplateTemplateFactory.SafeFrameX + NameplateTemplateFactory.SafeFrameWidth * 0.5f)
        };
    }

    /// <summary>
    /// Adjusts a move so that the moved thing's pivot, centre or outer edge lands on a line within <paramref name="reach"/>.
    /// The nearest line wins; a second one can then still be met by sliding along the first.
    /// </summary>
    /// <param name="shape">Outline points before the move; may be empty.</param>
    /// <param name="axis">Unit direction the move is locked to, or null for a free move.</param>
    /// <param name="hits">Receives the lines that were met.</param>
    public static Vector2 Snap(Vector2 pivot, IReadOnlyList<Vector2> shape, IReadOnlyCollection<SnapLine> lines, Vector2 move, float reach, Vector2? axis, List<SnapLine> hits)
    {
        // Lines share a few directions, so the shape is measured once for each.
        var extents = new Dictionary<Vector2, (float Min, float Max)>();
        Vector2? direction = axis;
        for (int pass = 0; pass < (axis == null ? 2 : 1); pass++)
        {
            float best = float.PositiveInfinity;
            Vector2 bestShift = default;
            SnapLine bestLine = default;
            foreach (var line in lines)
            {
                var along = direction ?? line.Normal;
                float slope = Vector2.Dot(along, line.Normal);
                if (MathF.Abs(slope) < 0.5f) continue; // moving that way hardly gets nearer to this line

                if (!extents.TryGetValue(line.Normal, out var extent))
                    extents[line.Normal] = extent = Measure(shape, line.Normal, Vector2.Dot(pivot, line.Normal));
                float moved = Vector2.Dot(move, line.Normal);
                ReadOnlySpan<float> parts = stackalloc float[] { Vector2.Dot(pivot, line.Normal), (extent.Min + extent.Max) * 0.5f, extent.Min, extent.Max };
                foreach (float part in parts)
                {
                    float shift = (line.Offset - part - moved) / slope;
                    if (MathF.Abs(shift) > reach || MathF.Abs(shift) >= best) continue;
                    (best, bestShift, bestLine) = (MathF.Abs(shift), along * shift, line);
                }
            }
            if (float.IsPositiveInfinity(best)) break;
            move += bestShift;
            hits.Add(bestLine);
            direction = new Vector2(-bestLine.Normal.Y, bestLine.Normal.X);
        }
        return move;
    }

    /// <summary>
    /// False when the animation moves the whole nameplate into place, as in two thirds of the game's own.
    /// Its setup pose then lies somewhere else, so the plate's lines mean nothing in Rig mode.
    /// </summary>
    public static bool SetupPoseSitsOnPlate(RigDocument doc)
    {
        var animation = doc.FindAnimation("Anim_Loop") ?? doc.Animations.FirstOrDefault();
        if (animation == null || doc.Bones.Count == 0) return true;
        var rig = new RigState(doc);
        rig.SetToSetupPose();
        rig.UpdateWorldTransform();
        var setup = rig.Bones.Select(b => new Vector2(b.WorldX, b.WorldY)).ToArray();
        RigEvaluator.ApplyAnimation(rig, animation, 0f);
        rig.UpdateWorldTransform();
        var shifts = rig.Bones.Select((b, i) => Vector2.Distance(setup[i], new Vector2(b.WorldX, b.WorldY))).Order().ToArray();
        return shifts[shifts.Length / 2] < 15f;
    }

    private static (float Min, float Max) Measure(IReadOnlyList<Vector2> shape, Vector2 normal, float fallback)
    {
        if (shape.Count == 0) return (fallback, fallback);
        float min = float.PositiveInfinity, max = float.NegativeInfinity;
        foreach (var point in shape)
        {
            float d = Vector2.Dot(point, normal);
            min = MathF.Min(min, d);
            max = MathF.Max(max, d);
        }
        return (min, max);
    }
}

/// <summary>Adds, moves or removes ruler guides.</summary>
public sealed class SetGuidesCommand(RigDocument doc, IReadOnlyList<RulerGuide> after, string description) : IEditorCommand
{
    private readonly IReadOnlyList<RulerGuide> _before = doc.Guides;
    public string Description => description;
    public void Execute() => doc.Guides = after;
    public void Undo() => doc.Guides = _before;
}
