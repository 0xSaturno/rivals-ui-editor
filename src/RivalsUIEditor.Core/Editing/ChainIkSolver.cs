using System;
using System.Collections.Generic;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;

namespace RivalsUIEditor.Core.Editing;

public readonly record struct ChainIkOptions(
    int ChainLength = 3,
    float Tolerance = 0.65f,
    bool IncludeRoot = false,
    int MaxIterations = 18);

/// <summary>
/// Damped Cyclic Coordinate Descent (CCD) Auto-IK solver for Spine bone hierarchies in Animate Mode.
/// Solves deterministically from drag-start poses so dragging in circles never accumulates drift or wind-up,
/// and smoothly distributes motion up the parent chain according to ChainLength and Tolerance.
/// </summary>
public static class ChainIkSolver
{
    private const float RadToDeg = 180f / MathF.PI;

    /// <summary>
    /// Collects ancestor bone indices that will rotate to move <paramref name="effectorBoneIndex"/>,
    /// ordered nearest-to-effector first (e.g. [forearm, upperArm, shoulder, chest]).
    /// Stops before the skeleton root unless <paramref name="includeRoot"/> is true.
    /// </summary>
    public static int[] CollectChain(RigState rig, int effectorBoneIndex, int chainLength, bool includeRoot = false)
    {
        if (rig == null || effectorBoneIndex < 0 || effectorBoneIndex >= rig.Bones.Length)
            return Array.Empty<int>();

        int maxJoints = Math.Clamp(chainLength, 1, 12);
        var chain = new List<int>(maxJoints);
        var cur = rig.Bones[effectorBoneIndex].Parent;

        while (cur != null && chain.Count < maxJoints)
        {
            if (!includeRoot && cur.Parent == null)
                break;

            chain.Add(cur.Data.Index);
            cur = cur.Parent;
        }

        return chain.ToArray();
    }

    /// <summary>
    /// Compliance weight [0.04..1.0] for joint at <paramref name="rankFromEffector"/> (0 = immediate parent of dragged bone).
    /// Lower tolerance keeps upper joints firmer; higher tolerance lets shoulders/torso follow smoothly.
    /// </summary>
    public static float ComputeJointWeight(int rankFromEffector, float tolerance)
    {
        if (rankFromEffector <= 0) return 1f;
        float tol = Math.Clamp(tolerance, 0.05f, 1.0f);
        return Math.Clamp(MathF.Pow(tol, 1.5f * rankFromEffector), 0.04f, 1.0f);
    }

    /// <summary>
    /// Maximum allowed rotation delta (degrees from drag-start pose) for joint at <paramref name="rankFromEffector"/>.
    /// Prevents torso/shoulder ancestors from spinning unnaturally when tolerance is low.
    /// </summary>
    public static float ComputeMaxDeltaDeg(int rankFromEffector, float tolerance)
    {
        if (rankFromEffector <= 0) return 165f;
        float tol = Math.Clamp(tolerance, 0.05f, 1.0f);
        float factor = MathF.Pow(tol, 1.15f * rankFromEffector);
        return 12f + (165f - 12f) * factor;
    }

    /// <summary>
    /// Solves the chain rotations from <paramref name="startPoses"/> so that <paramref name="effectorBoneIndex"/>'s
    /// world origin moves toward (<paramref name="targetWorldX"/>, <paramref name="targetWorldY"/>).
    /// Returns a map of BoneIndex -> solved BonePose for every rotating joint in <paramref name="chainBoneIndices"/>.
    /// </summary>
    public static Dictionary<int, BonePose> Solve(
        RigState rig,
        int effectorBoneIndex,
        IReadOnlyDictionary<int, BonePose> startPoses,
        int[] chainBoneIndices,
        float targetWorldX,
        float targetWorldY,
        ChainIkOptions options)
    {
        var result = new Dictionary<int, BonePose>(chainBoneIndices.Length);
        if (rig == null || chainBoneIndices.Length == 0 ||
            effectorBoneIndex < 0 || effectorBoneIndex >= rig.Bones.Length)
            return result;

        int n = chainBoneIndices.Length;
        float tol = Math.Clamp(options.Tolerance, 0.05f, 1.0f);
        int maxIter = Math.Clamp(options.MaxIterations, 1, 40);

        Span<float> startRot = n <= 16 ? stackalloc float[n] : new float[n];
        Span<float> cumDelta = n <= 16 ? stackalloc float[n] : new float[n];
        Span<float> weights = n <= 16 ? stackalloc float[n] : new float[n];
        Span<float> maxDegs = n <= 16 ? stackalloc float[n] : new float[n];

        // Reset chain joints & effector to drag-start poses so solve is deterministic with zero hysteresis
        for (int i = 0; i < n; i++)
        {
            int bIdx = chainBoneIndices[i];
            var bone = rig.Bones[bIdx];
            var sp = startPoses.TryGetValue(bIdx, out var p) ? p : BonePose.FromState(bone);
            sp.ApplyToState(bone);
            startRot[i] = sp.Rotation;
            cumDelta[i] = 0f;
            weights[i] = ComputeJointWeight(i, tol);
            maxDegs[i] = ComputeMaxDeltaDeg(i, tol);
        }

        var eff = rig.Bones[effectorBoneIndex];
        if (startPoses.TryGetValue(effectorBoneIndex, out var effStart))
            effStart.ApplyToState(eff);

        // Update sub-chain world transforms from highest ancestor down to effector
        UpdateSubChainWorldTransforms(rig, chainBoneIndices, n - 1, effectorBoneIndex);

        for (int iter = 0; iter < maxIter; iter++)
        {
            float errX = targetWorldX - eff.WorldX;
            float errY = targetWorldY - eff.WorldY;
            if (errX * errX + errY * errY < 0.01f)
                break;

            bool anyMoved = false;

            for (int i = 0; i < n; i++)
            {
                var joint = rig.Bones[chainBoneIndices[i]];
                float ex = eff.WorldX - joint.WorldX;
                float ey = eff.WorldY - joint.WorldY;
                float tx = targetWorldX - joint.WorldX;
                float ty = targetWorldY - joint.WorldY;

                float eLenSq = ex * ex + ey * ey;
                float tLenSq = tx * tx + ty * ty;
                if (eLenSq < 1e-4f || tLenSq < 1e-4f)
                    continue;

                float cross = ex * ty - ey * tx;
                float dot = ex * tx + ey * ty;
                float worldDeltaDeg = MathF.Atan2(cross, dot) * RadToDeg;
                if (MathF.Abs(worldDeltaDeg) < 1e-4f)
                    continue;

                // Account for reflected parent coordinate spaces (e.g. ScaleX = -1 mirrored limbs)
                float det;
                if (joint.Data.TransformMode == TransformMode.OnlyTranslation)
                    det = rig.ScaleX * rig.ScaleY;
                else if (joint.Parent != null)
                    det = joint.Parent.A * joint.Parent.D - joint.Parent.B * joint.Parent.C;
                else
                    det = rig.ScaleX * rig.ScaleY;

                float localDeltaDeg = det < 0f ? -worldDeltaDeg : worldDeltaDeg;
                float step = localDeltaDeg * (0.55f * weights[i]);
                float nextDelta = Math.Clamp(cumDelta[i] + step, -maxDegs[i], maxDegs[i]);

                if (MathF.Abs(nextDelta - cumDelta[i]) < 1e-5f)
                    continue;

                cumDelta[i] = nextDelta;
                joint.Rotation = startRot[i] + nextDelta;
                anyMoved = true;

                UpdateSubChainWorldTransforms(rig, chainBoneIndices, i, effectorBoneIndex);
            }

            if (!anyMoved)
                break;
        }

        for (int i = 0; i < n; i++)
        {
            int bIdx = chainBoneIndices[i];
            var bone = rig.Bones[bIdx];
            var sp = startPoses.TryGetValue(bIdx, out var p) ? p : BonePose.FromState(bone);
            result[bIdx] = sp with { Rotation = startRot[i] + cumDelta[i] };
        }

        return result;
    }

    private static void UpdateSubChainWorldTransforms(
        RigState rig,
        int[] chainBoneIndices,
        int fromRankInclusive,
        int effectorBoneIndex)
    {
        for (int k = fromRankInclusive; k >= 0; k--)
        {
            var b = rig.Bones[chainBoneIndices[k]];
            RigEvaluator.UpdateBoneWorldTransformWith(rig, b, b.X, b.Y, b.Rotation, b.ScaleX, b.ScaleY, b.ShearX, b.ShearY);
        }

        var eff = rig.Bones[effectorBoneIndex];
        RigEvaluator.UpdateBoneWorldTransformWith(rig, eff, eff.X, eff.Y, eff.Rotation, eff.ScaleX, eff.ScaleY, eff.ShearX, eff.ShearY);
    }
}
