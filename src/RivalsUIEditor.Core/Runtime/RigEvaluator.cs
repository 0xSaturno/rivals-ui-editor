using System;
using System.Collections.Generic;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Runtime;

public enum MixBlend
{
    Setup,
    First,
    Replace,
    Add
}

/// <summary>
/// Exact v4.0 mathematical evaluation engine (docs/03-runtime-math-and-rendering-engine.md):
/// - All 5 TransformMode 2D affine bone transforms
/// - 1-bone and 2-bone IK solvers (softness, compress, stretch, uniform)
/// - Transform constraints (World/Local x Absolute/Relative, signed negative mixes)
/// - Path constraints (arc-length LUT, Position/Spacing/Rotate modes)
/// - Linear Blend Skinning & Vertex Deform
/// - All 23 v4.0 animation timelines with 18-segment Bezier LUTs
/// </summary>
public static class RigEvaluator
{
    private const float DegToRad = MathF.PI / 180f;
    private const float RadToDeg = 180f / MathF.PI;

    public static void UpdateBoneWorldTransform(RigState rig, BoneState bone)
    {
        UpdateBoneWorldTransformWith(rig, bone, bone.AX, bone.AY, bone.ARotation, bone.AScaleX, bone.AScaleY, bone.AShearX, bone.AShearY);
    }

    public static void UpdateBoneWorldTransformWith(
        RigState rig,
        BoneState bone,
        float x, float y, float rotation,
        float scaleX, float scaleY, float shearX, float shearY)
    {
        bone.AX = x;
        bone.AY = y;
        bone.ARotation = rotation;
        bone.AScaleX = scaleX;
        bone.AScaleY = scaleY;
        bone.AShearX = shearX;
        bone.AShearY = shearY;

        float sx = rig.ScaleX;
        float sy = rig.ScaleY;
        var parent = bone.Parent;

        if (parent == null)
        {
            float rotationY = rotation + 90f + shearY;
            float rx = (rotation + shearX) * DegToRad;
            float ry = rotationY * DegToRad;
            bone.A = MathF.Cos(rx) * scaleX * sx;
            bone.B = MathF.Cos(ry) * scaleY * sx;
            bone.C = MathF.Sin(rx) * scaleX * sy;
            bone.D = MathF.Sin(ry) * scaleY * sy;
            bone.WorldX = x * sx + rig.X;
            bone.WorldY = y * sy + rig.Y;
            return;
        }

        float pa = parent.A, pb = parent.B, pc = parent.C, pd = parent.D;
        bone.WorldX = pa * x + pb * y + parent.WorldX;
        bone.WorldY = pc * x + pd * y + parent.WorldY;

        switch (bone.Data.TransformMode)
        {
            case TransformMode.Normal:
            {
                float rotY = rotation + 90f + shearY;
                float rx = (rotation + shearX) * DegToRad;
                float ry = rotY * DegToRad;
                float la = MathF.Cos(rx) * scaleX;
                float lb = MathF.Cos(ry) * scaleY;
                float lc = MathF.Sin(rx) * scaleX;
                float ld = MathF.Sin(ry) * scaleY;
                bone.A = pa * la + pb * lc;
                bone.B = pa * lb + pb * ld;
                bone.C = pc * la + pd * lc;
                bone.D = pc * lb + pd * ld;
                break;
            }
            case TransformMode.OnlyTranslation:
            {
                float rotY = rotation + 90f + shearY;
                float rx = (rotation + shearX) * DegToRad;
                float ry = rotY * DegToRad;
                bone.A = MathF.Cos(rx) * scaleX * sx;
                bone.B = MathF.Cos(ry) * scaleY * sx;
                bone.C = MathF.Sin(rx) * scaleX * sy;
                bone.D = MathF.Sin(ry) * scaleY * sy;
                break;
            }
            case TransformMode.NoRotationOrReflection:
            {
                float s = pa * pa + pc * pc;
                float prx;
                if (s > 0.0001f)
                {
                    s = MathF.Abs(pa * pd - pb * pc) / s;
                    pa /= sx;
                    pc /= sy;
                    pb = pc * s;
                    pd = pa * s;
                    prx = MathF.Atan2(pc, pa) * RadToDeg;
                }
                else
                {
                    pa = 0f;
                    pc = 0f;
                    prx = 90f - MathF.Atan2(pd, pb) * RadToDeg;
                }
                float rx = (rotation + shearX - prx) * DegToRad;
                float ry = (rotation + shearY - prx + 90f) * DegToRad;
                float la = MathF.Cos(rx) * scaleX;
                float lb = MathF.Cos(ry) * scaleY;
                float lc = MathF.Sin(rx) * scaleX;
                float ld = MathF.Sin(ry) * scaleY;
                bone.A = pa * la - pb * lc;
                bone.B = pa * lb - pb * ld;
                bone.C = pc * la + pd * lc;
                bone.D = pc * lb + pd * ld;
                break;
            }
            case TransformMode.NoScale:
            case TransformMode.NoScaleOrReflection:
            {
                float cosR = MathF.Cos(rotation * DegToRad);
                float sinR = MathF.Sin(rotation * DegToRad);
                float za = (pa * cosR + pb * sinR) / sx;
                float zc = (pc * cosR + pd * sinR) / sy;
                float s = MathF.Sqrt(za * za + zc * zc);
                if (s > 0.00001f) s = 1f / s;
                za *= s;
                zc *= s;
                s = MathF.Sqrt(za * za + zc * zc);
                if (bone.Data.TransformMode == TransformMode.NoScale &&
                    (pa * pd - pb * pc < 0f) != ((sx < 0f) != (sy < 0f)))
                {
                    s = -s;
                }
                float r = MathF.PI * 0.5f + MathF.Atan2(zc, za);
                float zb = MathF.Cos(r) * s;
                float zd = MathF.Sin(r) * s;
                float la = MathF.Cos(shearX * DegToRad) * scaleX;
                float lb = MathF.Cos((90f + shearY) * DegToRad) * scaleY;
                float lc = MathF.Sin(shearX * DegToRad) * scaleX;
                float ld = MathF.Sin((90f + shearY) * DegToRad) * scaleY;
                bone.A = (za * la + zb * lc) * sx;
                bone.B = (za * lb + zb * ld) * sx;
                bone.C = (zc * la + zd * lc) * sy;
                bone.D = (zc * lb + zd * ld) * sy;
                break;
            }
        }
    }

    // =========================================================================
    // Constraint Solvers
    // =========================================================================

    public static void ApplyIkConstraint(RigState rig, IkConstraintState ik)
    {
        if (ik.Mix == 0f || ik.Bones.Length == 0) return;
        float targetX = ik.Target.WorldX;
        float targetY = ik.Target.WorldY;
        if (ik.Bones.Length == 1)
        {
            ApplyIk1(rig, ik.Bones[0], targetX, targetY, ik.Compress, ik.Stretch, ik.Data.Uniform, ik.Mix);
        }
        else if (ik.Bones.Length >= 2)
        {
            ApplyIk2(rig, ik.Bones[0], ik.Bones[1], targetX, targetY, ik.BendDirection, ik.Stretch, ik.Data.Uniform, ik.Softness, ik.Mix);
        }
    }

    private static void ApplyIk1(
        RigState rig, BoneState bone, float targetX, float targetY,
        bool compress, bool stretch, bool uniform, float alpha)
    {
        var p = bone.Parent;
        float pa = p != null ? p.A : rig.ScaleX;
        float pb = p != null ? p.B : 0f;
        float pc = p != null ? p.C : 0f;
        float pd = p != null ? p.D : rig.ScaleY;

        float rotationIK = -bone.AShearX - bone.ARotation;
        float tx, ty;
        switch (bone.Data.TransformMode)
        {
            case TransformMode.OnlyTranslation:
                tx = targetX - bone.WorldX;
                ty = targetY - bone.WorldY;
                break;
            case TransformMode.NoRotationOrReflection:
            {
                float s = MathF.Abs(pa * pd - pb * pc) / MathF.Max(0.0001f, pa * pa + pc * pc);
                float sa = pa / rig.ScaleX;
                float sc = pc / rig.ScaleY;
                pb = -sc * s * rig.ScaleX;
                pd = sa * s * rig.ScaleY;
                rotationIK += MathF.Atan2(sc, sa) * RadToDeg;
                goto default;
            }
            default:
            {
                float x = targetX - (p?.WorldX ?? rig.X);
                float y = targetY - (p?.WorldY ?? rig.Y);
                float d = pa * pd - pb * pc;
                if (MathF.Abs(d) < 1e-8f) { tx = 0; ty = 0; }
                else
                {
                    tx = (x * pd - y * pb) / d - bone.AX;
                    ty = (y * pa - x * pc) / d - bone.AY;
                }
                break;
            }
        }

        rotationIK += MathF.Atan2(ty, tx) * RadToDeg;
        if (bone.AScaleX < 0f) rotationIK += 180f;
        if (rotationIK > 180f) rotationIK -= 360f;
        else if (rotationIK < -180f) rotationIK += 360f;

        float sx = bone.AScaleX;
        float sy = bone.AScaleY;
        if (compress || stretch)
        {
            switch (bone.Data.TransformMode)
            {
                case TransformMode.NoScale:
                case TransformMode.NoScaleOrReflection:
                    tx = targetX - bone.WorldX;
                    ty = targetY - bone.WorldY;
                    break;
            }
            float b = bone.Data.Length * sx;
            float dd = MathF.Sqrt(tx * tx + ty * ty);
            if (((compress && dd < b) || (stretch && dd > b)) && b > 0.0001f)
            {
                float s = (dd / b - 1f) * alpha + 1f;
                sx *= s;
                if (uniform) sy *= s;
            }
        }

        UpdateBoneWorldTransformWith(rig, bone, bone.AX, bone.AY, bone.ARotation + rotationIK * alpha, sx, sy, bone.AShearX, bone.AShearY);
    }

    private static void ApplyIk2(
        RigState rig, BoneState parent, BoneState child,
        float targetX, float targetY, int bendDir, bool stretch, bool uniform, float softness, float alpha)
    {
        float px = parent.AX, py = parent.AY;
        float psx = parent.AScaleX, psy = parent.AScaleY;
        float sx = psx, sy = psy;
        float csx = child.AScaleX;
        int os1, os2, s2;
        if (psx < 0f) { psx = -psx; os1 = 180; s2 = -1; } else { os1 = 0; s2 = 1; }
        if (psy < 0f) { psy = -psy; s2 = -s2; }
        if (csx < 0f) { csx = -csx; os2 = 180; } else { os2 = 0; }

        float cx = child.AX, cy, cwx, cwy;
        float a = parent.A, b = parent.B, c = parent.C, d = parent.D;
        bool u = MathF.Abs(psx - psy) <= 0.0001f;
        if (!u || stretch)
        {
            cy = 0f;
            cwx = a * cx + parent.WorldX;
            cwy = c * cx + parent.WorldY;
        }
        else
        {
            cy = child.AY;
            cwx = a * cx + b * cy + parent.WorldX;
            cwy = c * cx + d * cy + parent.WorldY;
        }

        var pp = parent.Parent;
        a = pp != null ? pp.A : rig.ScaleX;
        b = pp != null ? pp.B : 0f;
        c = pp != null ? pp.C : 0f;
        d = pp != null ? pp.D : rig.ScaleY;
        float det = a * d - b * c;
        if (MathF.Abs(det) < 1e-8f) return;
        float id = 1f / det;
        float ppwx = pp?.WorldX ?? rig.X;
        float ppwy = pp?.WorldY ?? rig.Y;

        float x = cwx - ppwx, y = cwy - ppwy;
        float dx = (x * d - y * b) * id - px;
        float dy = (y * a - x * c) * id - py;
        float l1 = MathF.Sqrt(dx * dx + dy * dy);
        float l2 = child.Data.Length * csx;
        float a1, a2;

        if (l1 < 0.0001f)
        {
            ApplyIk1(rig, parent, targetX, targetY, false, stretch, false, alpha);
            UpdateBoneWorldTransformWith(rig, child, cx, cy, 0f, child.AScaleX, child.AScaleY, child.AShearX, child.AShearY);
            return;
        }

        x = targetX - ppwx;
        y = targetY - ppwy;
        float tx = (x * d - y * b) * id - px;
        float ty = (y * a - x * c) * id - py;
        float dd = tx * tx + ty * ty;

        if (softness != 0f)
        {
            softness *= psx * (csx + 1f) * 0.5f;
            float td = MathF.Sqrt(dd);
            float sd = td - l1 - l2 * psx + softness;
            if (sd > 0f)
            {
                float p = MathF.Min(1f, sd / (softness * 2f)) - 1f;
                p = (sd - softness * (1f - p * p)) / td;
                tx -= p * tx;
                ty -= p * ty;
                dd = tx * tx + ty * ty;
            }
        }

        if (u)
        {
            l2 *= psx;
            float cos = (dd - l1 * l1 - l2 * l2) / (2f * l1 * l2);
            if (cos < -1f)
            {
                cos = -1f;
                a2 = MathF.PI * bendDir;
            }
            else if (cos > 1f)
            {
                cos = 1f;
                a2 = 0f;
                if (stretch)
                {
                    float s = (MathF.Sqrt(dd) / (l1 + l2) - 1f) * alpha + 1f;
                    sx *= s;
                    if (uniform) sy *= s;
                }
            }
            else
            {
                a2 = MathF.Acos(cos) * bendDir;
            }
            a1 = MathF.Atan2(ty, tx) - MathF.Atan2(l2 * MathF.Sin(a2), l1 + l2 * cos);
        }
        else
        {
            float ea = psx * l2, eb = psy * l2;
            float aa = ea * ea, bb = eb * eb;
            float ta = MathF.Atan2(ty, tx);
            float c0 = bb * l1 * l1 + aa * dd - aa * bb;
            float c1 = -2f * bb * l1;
            float c2 = bb - aa;
            float disc = c1 * c1 - 4f * c2 * c0;
            bool solved = false;
            if (disc >= 0f)
            {
                float q = MathF.Sqrt(disc);
                if (c1 < 0f) q = -q;
                q = -(c1 + q) * 0.5f;
                float r0 = q / c2, r1 = c0 / q;
                float r = MathF.Abs(r0) < MathF.Abs(r1) ? r0 : r1;
                if (r * r <= dd)
                {
                    float ry = MathF.Sqrt(dd - r * r) * bendDir;
                    a1 = ta - MathF.Atan2(ry, r);
                    a2 = MathF.Atan2(ry / psy, (r - l1) / psx);
                    solved = true;
                }
                else
                {
                    a1 = a2 = 0f;
                }
            }
            else
            {
                a1 = a2 = 0f;
            }

            if (!solved)
            {
                float minAngle = MathF.PI, minX = l1 - ea, minDist = minX * minX, minY = 0f;
                float maxAngle = 0f, maxX = l1 + ea, maxDist = maxX * maxX, maxY = 0f;
                float c3 = -ea * l1 / (aa - bb);
                if (c3 >= -1f && c3 <= 1f)
                {
                    float ac = MathF.Acos(c3);
                    float ex = ea * MathF.Cos(ac) + l1;
                    float ey = eb * MathF.Sin(ac);
                    float ed = ex * ex + ey * ey;
                    if (ed < minDist) { minAngle = ac; minDist = ed; minX = ex; minY = ey; }
                    if (ed > maxDist) { maxAngle = ac; maxDist = ed; maxX = ex; maxY = ey; }
                }
                if (dd <= (minDist + maxDist) * 0.5f)
                {
                    a1 = ta - MathF.Atan2(minY * bendDir, minX);
                    a2 = minAngle * bendDir;
                }
                else
                {
                    a1 = ta - MathF.Atan2(maxY * bendDir, maxX);
                    a2 = maxAngle * bendDir;
                }
            }
        }

        float os = MathF.Atan2(cy, cx) * s2;
        float rotation = parent.ARotation;
        a1 = (a1 - os) * RadToDeg + os1 - rotation;
        if (a1 > 180f) a1 -= 360f;
        else if (a1 < -180f) a1 += 360f;
        UpdateBoneWorldTransformWith(rig, parent, px, py, rotation + a1 * alpha, sx, sy, 0f, 0f);

        rotation = child.ARotation;
        a2 = ((a2 + os) * RadToDeg - child.AShearX) * s2 + os2 - rotation;
        if (a2 > 180f) a2 -= 360f;
        else if (a2 < -180f) a2 += 360f;
        UpdateBoneWorldTransformWith(rig, child, cx, cy, rotation + a2 * alpha, child.AScaleX, child.AScaleY, child.AShearX, child.AShearY);
    }

    public static void ApplyTransformConstraint(RigState rig, TransformConstraintState tc)
    {
        float mixRotate = tc.MixRotate;
        float mixX = tc.MixX;
        float mixY = tc.MixY;
        float mixScaleX = tc.MixScaleX;
        float mixScaleY = tc.MixScaleY;
        float mixShearY = tc.MixShearY;
        if (mixRotate == 0f && mixX == 0f && mixY == 0f && mixScaleX == 0f && mixScaleY == 0f && mixShearY == 0f)
            return;

        if (tc.Data.Local)
        {
            if (tc.Data.Relative) ApplyTransformRelativeLocal(rig, tc);
            else ApplyTransformAbsoluteLocal(rig, tc);
        }
        else
        {
            if (tc.Data.Relative) ApplyTransformRelativeWorld(tc);
            else ApplyTransformAbsoluteWorld(tc);
        }
    }

    private static void ApplyTransformAbsoluteWorld(TransformConstraintState tc)
    {
        var target = tc.Target;
        var data = tc.Data;
        float ta = target.A, tb = target.B, tcM = target.C, td = target.D;
        float degRadReflect = ta * td - tb * tcM > 0f ? DegToRad : -DegToRad;
        float offsetRotation = data.OffsetRotation * degRadReflect;
        float offsetShearY = data.OffsetShearY * degRadReflect;

        foreach (var bone in tc.Bones)
        {
            if (tc.MixRotate != 0f)
            {
                float a = bone.A, b = bone.B, c = bone.C, d = bone.D;
                float r = MathF.Atan2(tcM, ta) - MathF.Atan2(c, a) + offsetRotation;
                if (r > MathF.PI) r -= MathF.PI * 2f;
                else if (r < -MathF.PI) r += MathF.PI * 2f;
                r *= tc.MixRotate;
                float cos = MathF.Cos(r), sin = MathF.Sin(r);
                bone.A = cos * a - sin * c;
                bone.B = cos * b - sin * d;
                bone.C = sin * a + cos * c;
                bone.D = sin * b + cos * d;
            }

            if (tc.MixX != 0f || tc.MixY != 0f)
            {
                target.LocalToWorld(data.OffsetX, data.OffsetY, out float wx, out float wy);
                bone.WorldX += (wx - bone.WorldX) * tc.MixX;
                bone.WorldY += (wy - bone.WorldY) * tc.MixY;
            }

            if (tc.MixScaleX != 0f || tc.MixScaleY != 0f)
            {
                float s = MathF.Sqrt(bone.A * bone.A + bone.C * bone.C);
                if (s > 0.00001f) s = (s + (MathF.Sqrt(ta * ta + tcM * tcM) - s + data.OffsetScaleX) * tc.MixScaleX) / s;
                bone.A *= s;
                bone.C *= s;

                s = MathF.Sqrt(bone.B * bone.B + bone.D * bone.D);
                if (s > 0.00001f) s = (s + (MathF.Sqrt(tb * tb + td * td) - s + data.OffsetScaleY) * tc.MixScaleY) / s;
                bone.B *= s;
                bone.D *= s;
            }

            if (tc.MixShearY > 0f || tc.MixShearY < 0f)
            {
                float b = bone.B, d = bone.D;
                float by = MathF.Atan2(d, b);
                float r = MathF.Atan2(td, tb) - MathF.Atan2(tcM, ta) - (by - MathF.Atan2(bone.C, bone.A));
                if (r > MathF.PI) r -= MathF.PI * 2f;
                else if (r < -MathF.PI) r += MathF.PI * 2f;
                r = by + (r + offsetShearY) * tc.MixShearY;
                float s = MathF.Sqrt(b * b + d * d);
                bone.B = MathF.Cos(r) * s;
                bone.D = MathF.Sin(r) * s;
            }
        }
    }

    private static void ApplyTransformRelativeWorld(TransformConstraintState tc)
    {
        var target = tc.Target;
        var data = tc.Data;
        float ta = target.A, tb = target.B, tcM = target.C, td = target.D;
        float degRadReflect = ta * td - tb * tcM > 0f ? DegToRad : -DegToRad;
        float offsetRotation = data.OffsetRotation * degRadReflect;
        float offsetShearY = data.OffsetShearY * degRadReflect;

        foreach (var bone in tc.Bones)
        {
            if (tc.MixRotate != 0f)
            {
                float a = bone.A, b = bone.B, c = bone.C, d = bone.D;
                float r = MathF.Atan2(tcM, ta) + offsetRotation;
                if (r > MathF.PI) r -= MathF.PI * 2f;
                else if (r < -MathF.PI) r += MathF.PI * 2f;
                r *= tc.MixRotate;
                float cos = MathF.Cos(r), sin = MathF.Sin(r);
                bone.A = cos * a - sin * c;
                bone.B = cos * b - sin * d;
                bone.C = sin * a + cos * c;
                bone.D = sin * b + cos * d;
            }

            if (tc.MixX != 0f || tc.MixY != 0f)
            {
                target.LocalToWorld(data.OffsetX, data.OffsetY, out float wx, out float wy);
                bone.WorldX += wx * tc.MixX;
                bone.WorldY += wy * tc.MixY;
            }

            if (tc.MixScaleX != 0f || tc.MixScaleY != 0f)
            {
                float s = (MathF.Sqrt(ta * ta + tcM * tcM) - 1f + data.OffsetScaleX) * tc.MixScaleX + 1f;
                bone.A *= s;
                bone.C *= s;

                s = (MathF.Sqrt(tb * tb + td * td) - 1f + data.OffsetScaleY) * tc.MixScaleY + 1f;
                bone.B *= s;
                bone.D *= s;
            }

            if (tc.MixShearY != 0f)
            {
                float r = MathF.Atan2(td, tb) - MathF.Atan2(tcM, ta);
                if (r > MathF.PI) r -= MathF.PI * 2f;
                else if (r < -MathF.PI) r += MathF.PI * 2f;
                float b = bone.B, d = bone.D;
                r = MathF.Atan2(d, b) + (r - MathF.PI * 0.5f + offsetShearY) * tc.MixShearY;
                float s = MathF.Sqrt(b * b + d * d);
                bone.B = MathF.Cos(r) * s;
                bone.D = MathF.Sin(r) * s;
            }
        }
    }

    private static void ApplyTransformAbsoluteLocal(RigState rig, TransformConstraintState tc)
    {
        var target = tc.Target;
        var data = tc.Data;
        foreach (var bone in tc.Bones)
        {
            float rotation = bone.ARotation;
            if (tc.MixRotate != 0f)
            {
                float r = target.ARotation - rotation + data.OffsetRotation;
                r -= (16384 - (int)(16384.499999999996 - r / 360f)) * 360f;
                rotation += r * tc.MixRotate;
            }
            float x = bone.AX + (target.AX - bone.AX + data.OffsetX) * tc.MixX;
            float y = bone.AY + (target.AY - bone.AY + data.OffsetY) * tc.MixY;
            float sx = bone.AScaleX;
            if (tc.MixScaleX != 0f && sx != 0f)
                sx = (sx + (target.AScaleX - sx + data.OffsetScaleX) * tc.MixScaleX) / sx;
            float sy = bone.AScaleY;
            if (tc.MixScaleY != 0f && sy != 0f)
                sy = (sy + (target.AScaleY - sy + data.OffsetScaleY) * tc.MixScaleY) / sy;
            float shearY = bone.AShearY;
            if (tc.MixShearY != 0f)
            {
                float r = target.AShearY - shearY + data.OffsetShearY;
                r -= (16384 - (int)(16384.499999999996 - r / 360f)) * 360f;
                shearY += r * tc.MixShearY;
            }
            UpdateBoneWorldTransformWith(rig, bone, x, y, rotation, sx, sy, bone.AShearX, shearY);
        }
    }

    private static void ApplyTransformRelativeLocal(RigState rig, TransformConstraintState tc)
    {
        var target = tc.Target;
        var data = tc.Data;
        foreach (var bone in tc.Bones)
        {
            float rotation = bone.ARotation + (target.ARotation + data.OffsetRotation) * tc.MixRotate;
            float x = bone.AX + (target.AX + data.OffsetX) * tc.MixX;
            float y = bone.AY + (target.AY + data.OffsetY) * tc.MixY;
            float sx = bone.AScaleX * (((target.AScaleX - 1f + data.OffsetScaleX) * tc.MixScaleX) + 1f);
            float sy = bone.AScaleY * (((target.AScaleY - 1f + data.OffsetScaleY) * tc.MixScaleY) + 1f);
            float shearY = bone.AShearY + (target.AShearY + data.OffsetShearY) * tc.MixShearY;
            UpdateBoneWorldTransformWith(rig, bone, x, y, rotation, sx, sy, bone.AShearX, shearY);
        }
    }

    public static void ApplyPathConstraint(RigState rig, PathConstraintState pc)
    {
        if (pc.Target.Attachment is not PathAttachment pathAtt) return;
        float mixRotate = pc.MixRotate, mixX = pc.MixX, mixY = pc.MixY;
        if (mixRotate == 0f && mixX == 0f && mixY == 0f) return;

        int worldCount = pathAtt.VertexData.WorldVerticesLength;
        if (worldCount < 6) return;

        var world = new float[worldCount];
        ComputeWorldVertices(rig, pathAtt, pc.Target, world);

        bool closed = pathAtt.Closed;
        int curveCount = worldCount / 6;
        if (!closed) curveCount--;
        if (curveCount <= 0) return;

        // Build cumulative arc-length table with 10 uniform-u chords per curve
        const int subdiv = 10;
        var sampleX = new float[curveCount * subdiv + 1];
        var sampleY = new float[curveCount * subdiv + 1];
        var cumLen = new float[curveCount * subdiv + 1];
        int si = 0;
        float totalLen = 0f;

        for (int c = 0; c < curveCount; c++)
        {
            int i0 = c * 6 + 2; // anchor 0
            int i1 = c * 6 + 4; // handleOut 0
            int nextBase = ((c + 1) % (worldCount / 6)) * 6;
            int i2 = nextBase;     // handleIn 1
            int i3 = nextBase + 2; // anchor 1

            float x0 = world[i0], y0 = world[i0 + 1];
            float cx1 = world[i1], cy1 = world[i1 + 1];
            float cx2 = world[i2], cy2 = world[i2 + 1];
            float x3 = world[i3], y3 = world[i3 + 1];

            if (c == 0)
            {
                sampleX[0] = x0;
                sampleY[0] = y0;
                cumLen[0] = 0f;
            }

            for (int k = 1; k <= subdiv; k++)
            {
                float t = k / (float)subdiv;
                float u = 1f - t;
                float px = u * u * u * x0 + 3 * u * u * t * cx1 + 3 * u * t * t * cx2 + t * t * t * x3;
                float py = u * u * u * y0 + 3 * u * u * t * cy1 + 3 * u * t * t * cy2 + t * t * t * y3;
                float dx = px - sampleX[si];
                float dy = py - sampleY[si];
                totalLen += MathF.Sqrt(dx * dx + dy * dy);
                si++;
                sampleX[si] = px;
                sampleY[si] = py;
                cumLen[si] = totalLen;
            }
        }

        if (totalLen < 1e-5f) return;

        float startPos = pc.Data.PositionMode == PositionMode.Percent ? pc.Position * totalLen : pc.Position;
        int boneCount = pc.Bones.Length;
        var positions = new float[boneCount + 1];
        float cur = startPos;

        float boneLenSum = 0f;
        if (pc.Data.SpacingMode == SpacingMode.Proportional)
        {
            foreach (var b in pc.Bones) boneLenSum += MathF.Max(0.0001f, b.Data.Length * b.WorldScaleX);
        }

        for (int i = 0; i < boneCount; i++)
        {
            positions[i] = cur;
            float bLen = pc.Bones[i].Data.Length * pc.Bones[i].WorldScaleX;
            cur += pc.Data.SpacingMode switch
            {
                SpacingMode.Length => bLen + pc.Spacing,
                SpacingMode.Fixed => pc.Spacing,
                SpacingMode.Percent => pc.Spacing * totalLen,
                SpacingMode.Proportional => boneLenSum > 0f ? (bLen / boneLenSum) * pc.Spacing * totalLen : 0f,
                _ => bLen + pc.Spacing
            };
        }
        positions[boneCount] = cur;

        void SampleAt(float dist, out float px, out float py, out float tangentRad)
        {
            if (closed)
            {
                dist %= totalLen;
                if (dist < 0f) dist += totalLen;
            }
            else
            {
                dist = Math.Clamp(dist, 0f, totalLen);
            }
            int idx = Array.BinarySearch(cumLen, dist);
            if (idx < 0) idx = ~idx;
            int i1 = Math.Clamp(idx, 1, cumLen.Length - 1);
            int i0 = i1 - 1;
            float segLen = cumLen[i1] - cumLen[i0];
            float f = segLen > 1e-6f ? (dist - cumLen[i0]) / segLen : 0f;
            px = sampleX[i0] + (sampleX[i1] - sampleX[i0]) * f;
            py = sampleY[i0] + (sampleY[i1] - sampleY[i0]) * f;
            tangentRad = MathF.Atan2(sampleY[i1] - sampleY[i0], sampleX[i1] - sampleX[i0]);
        }

        float offsetRad = pc.Data.OffsetRotation * DegToRad;
        for (int i = 0; i < boneCount; i++)
        {
            var bone = pc.Bones[i];
            SampleAt(positions[i], out float px, out float py, out float tang);
            bone.WorldX += (px - bone.WorldX) * mixX;
            bone.WorldY += (py - bone.WorldY) * mixY;

            float targetRad = tang + offsetRad;
            if (pc.Data.RotateMode is RotateMode.Chain or RotateMode.ChainScale)
            {
                SampleAt(positions[i + 1], out float nx, out float ny, out _);
                float dx = nx - px;
                float dy = ny - py;
                targetRad = MathF.Atan2(dy, dx) + offsetRad;
                if (pc.Data.RotateMode == RotateMode.ChainScale && bone.Data.Length > 0.0001f)
                {
                    float chord = MathF.Sqrt(dx * dx + dy * dy);
                    float s = (chord / (bone.Data.Length * MathF.Max(0.0001f, bone.WorldScaleX)) - 1f) * mixRotate + 1f;
                    bone.A *= s;
                    bone.C *= s;
                }
            }

            if (mixRotate != 0f)
            {
                float r = targetRad - MathF.Atan2(bone.C, bone.A);
                if (r > MathF.PI) r -= MathF.PI * 2f;
                else if (r < -MathF.PI) r += MathF.PI * 2f;
                r *= mixRotate;
                float cos = MathF.Cos(r), sin = MathF.Sin(r);
                float a = bone.A, b = bone.B, c = bone.C, d = bone.D;
                bone.A = cos * a - sin * c;
                bone.B = cos * b - sin * d;
                bone.C = sin * a + cos * c;
                bone.D = sin * b + cos * d;
            }
        }
    }

    // =========================================================================
    // Vertex Skinning & Region World Geometry
    // =========================================================================

    public static void ComputeRegionWorldVertices(RegionAttachment att, BoneState bone, Span<float> world)
    {
        float x = bone.WorldX, y = bone.WorldY;
        float a = bone.A, b = bone.B, c = bone.C, d = bone.D;
        var off = att.Offset;
        for (int i = 0; i < 8; i += 2)
        {
            float ox = off[i], oy = off[i + 1];
            world[i] = ox * a + oy * b + x;
            world[i + 1] = ox * c + oy * d + y;
        }
    }

    public static void ComputeWorldVertices(RigState rig, VertexAttachment att, SlotState slot, Span<float> world)
    {
        var vd = att.VertexData;
        int worldLen = vd.WorldVerticesLength;
        var deform = slot.Deform;
        int deformLen = slot.DeformLength;
        bool hasDeform = deformLen > 0;

        if (!vd.IsWeighted)
        {
            var src = hasDeform && deformLen >= worldLen ? deform : vd.Vertices;
            var bone = slot.Bone;
            float a = bone.A, b = bone.B, c = bone.C, d = bone.D;
            float bx = bone.WorldX, by = bone.WorldY;
            for (int i = 0; i < worldLen; i += 2)
            {
                float vx = src[i], vy = src[i + 1];
                world[i] = vx * a + vy * b + bx;
                world[i + 1] = vx * c + vy * d + by;
            }
        }
        else
        {
            var bones = vd.Bones!;
            var verts = vd.Vertices;
            var rigBones = rig.Bones;
            int v = 0, bi = 0, di = 0;
            bool useDeform = hasDeform && deformLen >= vd.DeformFloatCount;

            for (int w = 0; w < worldLen; w += 2)
            {
                float wx = 0f, wy = 0f;
                int nn = bones[v++];
                for (int k = 0; k < nn; k++)
                {
                    var bone = rigBones[bones[v++]];
                    float vx = verts[bi] + (useDeform ? deform[di] : 0f);
                    float vy = verts[bi + 1] + (useDeform ? deform[di + 1] : 0f);
                    float weight = verts[bi + 2];
                    wx += (vx * bone.A + vy * bone.B + bone.WorldX) * weight;
                    wy += (vx * bone.C + vy * bone.D + bone.WorldY) * weight;
                    bi += 3;
                    di += 2;
                }
                world[w] = wx;
                world[w + 1] = wy;
            }
        }
    }

    // =========================================================================
    // Animation Evaluation (all 23 track types + 18-segment Bezier LUT)
    // =========================================================================

    public static void ApplyAnimation(
        RigState rig,
        AnimationData animation,
        float time,
        bool loop = true,
        float alpha = 1f,
        MixBlend blend = MixBlend.First,
        bool stepped = false,
        float fps = 30f,
        bool motionLayers = true)
    {
        float duration = animation.Duration;
        if (loop && duration > 0f)
        {
            time %= duration;
            if (time < 0f) time += duration;
        }
        else if (time < 0f)
        {
            time = 0f;
        }

        if (stepped && fps > 0f)
            time = MathF.Floor(time * fps) / fps;

        foreach (var tl in animation.Timelines)
        {
            switch (tl)
            {
                case BoneTimeline btl:
                    ApplyBoneTimeline(rig, btl, time, alpha, blend);
                    break;
                case SlotAttachmentTimeline satl:
                    ApplySlotAttachmentTimeline(rig, satl, time, blend);
                    break;
                case SlotColorTimeline sctl:
                    ApplySlotColorTimeline(rig, sctl, time, alpha, blend);
                    break;
                case IkConstraintTimeline iktl:
                    ApplyIkTimeline(rig, iktl, time, alpha, blend);
                    break;
                case TransformConstraintTimeline tctl:
                    ApplyTransformTimeline(rig, tctl, time, alpha, blend);
                    break;
                case PathConstraintTimeline pctl:
                    ApplyPathTimeline(rig, pctl, time, alpha, blend);
                    break;
                case DeformTimeline dtl:
                    ApplyDeformTimeline(rig, dtl, time, alpha, blend);
                    break;
                case DrawOrderTimeline dotl:
                    ApplyDrawOrderTimeline(rig, dotl, time, blend);
                    break;
            }
        }

        var doc = rig.Document;
        if (motionLayers && doc.MotionLayers.Count > 0)
            ApplyMotionLayers(rig, animation, time, alpha);

        // Evaluate non-destructive GIF media clips belonging to this animation
        if (doc.MediaClips.Count > 0)
        {
            for (int i = 0; i < doc.MediaClips.Count; i++)
            {
                var clip = doc.MediaClips[i];
                if (!string.Equals(clip.AnimationName, animation.Name, StringComparison.Ordinal))
                    continue;
                if (clip.SlotIndex >= 0 && clip.SlotIndex < rig.Slots.Length)
                {
                    rig.Slots[clip.SlotIndex].MediaClipOwned = true;
                    rig.Slots[clip.SlotIndex].RuntimeMediaFrame = null;
                }
            }

            for (int i = 0; i < doc.MediaClips.Count; i++)
            {
                var clip = doc.MediaClips[i];
                if (!clip.Enabled || !string.Equals(clip.AnimationName, animation.Name, StringComparison.Ordinal))
                    continue;
                if (clip.SlotIndex < 0 || clip.SlotIndex >= rig.Slots.Length)
                    continue;
                var src = doc.FindGifSource(clip.SourceId);
                if (src == null) continue;

                int? frameIdx = clip.EvaluateSourceFrameIndex(src, time);
                if (frameIdx.HasValue)
                    rig.Slots[clip.SlotIndex].RuntimeMediaFrame = new RuntimeMediaFrame(src, frameIdx.Value, clip.DisplayWidth, clip.DisplayHeight);
            }
        }
    }

    /// <summary>Adds every enabled motion layer of <paramref name="animation"/> on top of the keyed pose.</summary>
    private static void ApplyMotionLayers(RigState rig, AnimationData animation, float time, float alpha)
    {
        var doc = rig.Document;
        foreach (var l in doc.MotionLayers)
        {
            if (!l.Enabled || l.Duration <= 1e-4f || !string.Equals(l.AnimationName, animation.Name, StringComparison.Ordinal))
                continue;
            float u = time - l.Start;
            if (u < 0f || u > l.Duration) continue;

            float p = MathF.Tau * Math.Clamp(l.Cycles, 1, 64) * u / l.Duration;
            float k = Math.Clamp(l.Intensity, MotionLayer.MinIntensity, MotionLayer.MaxIntensity) * alpha;

            if (l.TargetsSlot)
            {
                if (l.SlotIndex < 0 || l.SlotIndex >= rig.Slots.Length) continue;
                float depth, shape;
                if (l.Kind == MotionPresetKind.GlowPulse)
                {
                    depth = MathF.Min(0.95f, 0.55f * k);
                    shape = 0.5f + 0.5f * MathF.Cos(p); // 1 -> 0 -> 1
                }
                else
                {
                    depth = MathF.Min(0.95f, 0.75f * k);
                    shape = ShimmerShape((p / MathF.Tau) % 1f);
                }
                var slot = rig.Slots[l.SlotIndex];
                slot.Color = slot.Color with { A = slot.Color.A * (1f - depth * (1f - shape)) };
                continue;
            }

            if (l.BoneIndex < 0 || l.BoneIndex >= rig.Bones.Length) continue;
            var bone = rig.Bones[l.BoneIndex];
            switch (l.Kind)
            {
                case MotionPresetKind.IdleBreathe:
                {
                    float wave = 0.5f - 0.5f * MathF.Cos(p);
                    bone.MotionScaleX *= 1f - 0.012f * k * wave;
                    bone.MotionScaleY *= 1f + 0.045f * k * wave;
                    bone.MotionY += 4.5f * k * wave;
                    break;
                }
                case MotionPresetKind.HairCapeSway:
                {
                    int cur = l.BoneIndex;
                    int maxDepth = l.CascadeChildren ? 6 : 1;
                    for (int depth = 0; depth < maxDepth && cur >= 0; depth++)
                    {
                        rig.Bones[cur].MotionRotation += MathF.Sin(p - depth * 0.55f) * (8f + depth * 2.5f) * k;
                        cur = FirstChildBone(doc, cur);
                    }
                    break;
                }
                case MotionPresetKind.FloatingBob:
                    bone.MotionY += MathF.Sin(p) * 12f * k;
                    bone.MotionRotation += MathF.Cos(p) * 2.4f * k;
                    break;
                case MotionPresetKind.ParallaxDrift:
                    bone.MotionX += MathF.Sin(p) * 16f * k;
                    bone.MotionY += MathF.Sin(p * 2f) * 6f * k; // Lissajous figure-8
                    break;
            }
        }
    }

    /// <summary>Bones a motion layer moves (the sway preset cascades down the first-child chain).</summary>
    public static IEnumerable<int> MotionLayerBones(RigDocument doc, MotionLayer l)
    {
        if (l.TargetsSlot || l.BoneIndex < 0 || l.BoneIndex >= doc.Bones.Count) yield break;
        int cur = l.BoneIndex;
        int maxDepth = l.Kind == MotionPresetKind.HairCapeSway && l.CascadeChildren ? 6 : 1;
        for (int depth = 0; depth < maxDepth && cur >= 0; depth++)
        {
            yield return cur;
            cur = FirstChildBone(doc, cur);
        }
    }

    private static int FirstChildBone(RigDocument doc, int parent)
    {
        for (int i = 0; i < doc.Bones.Count; i++)
            if (doc.Bones[i].ParentIndex == parent) return i;
        return -1;
    }

    // Shimmer flash per cycle: rest -> peak at 20% -> small after-glow at 45% -> rest from 75%.
    private static float ShimmerShape(float f)
    {
        static float Ease(float a, float b, float t) { t = t * t * (3f - 2f * t); return a + (b - a) * t; }
        if (f < 0.20f) return Ease(0f, 1f, f / 0.20f);
        if (f < 0.45f) return Ease(1f, 0.05f, (f - 0.20f) / 0.25f);
        if (f < 0.75f) return Ease(0.05f, 0f, (f - 0.45f) / 0.30f);
        return 0f;
    }

    private static int SearchFrame(float[] times, float time)
    {
        int lo = 0, hi = times.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (times[mid] <= time) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    private static float EvalChannel(
        float[] times, float[] values, int ch, int c,
        CurveType[] curveTypes, BezierLut[]?[]? luts, float time)
    {
        int count = times.Length;
        if (count == 0) return 0f;
        if (time <= times[0] || count == 1) return values[c];
        if (time >= times[count - 1]) return values[(count - 1) * ch + c];

        int f = SearchFrame(times, time);
        if (f >= count - 1) return values[(count - 1) * ch + c];

        float v0 = values[f * ch + c];
        var ctype = curveTypes[f];
        if (ctype == CurveType.Stepped) return v0;

        float t0 = times[f];
        float t1 = times[f + 1];
        float v1 = values[(f + 1) * ch + c];
        if (ctype == CurveType.Bezier && luts != null && luts[f] is { } chLuts && chLuts[c] != null)
            return chLuts[c].Evaluate(time, t0, v0, t1, v1);

        float denom = t1 - t0;
        float frac = denom > 1e-7f ? (time - t0) / denom : 0f;
        return v0 + (v1 - v0) * frac;
    }

    private static void ApplyBoneTimeline(RigState rig, BoneTimeline tl, float time, float alpha, MixBlend blend)
    {
        if (tl.BoneIndex < 0 || tl.BoneIndex >= rig.Bones.Length || tl.Times.Length == 0) return;
        var bone = rig.Bones[tl.BoneIndex];
        if (!bone.Active) return;

        if (time < tl.Times[0])
        {
            if (blend == MixBlend.Setup)
            {
                switch (tl.Kind)
                {
                    case BoneTimelineKind.Rotate: bone.Rotation = bone.Data.Rotation; break;
                    case BoneTimelineKind.Translate: bone.X = bone.Data.X; bone.Y = bone.Data.Y; break;
                    case BoneTimelineKind.TranslateX: bone.X = bone.Data.X; break;
                    case BoneTimelineKind.TranslateY: bone.Y = bone.Data.Y; break;
                    case BoneTimelineKind.Scale: bone.ScaleX = bone.Data.ScaleX; bone.ScaleY = bone.Data.ScaleY; break;
                    case BoneTimelineKind.ScaleX: bone.ScaleX = bone.Data.ScaleX; break;
                    case BoneTimelineKind.ScaleY: bone.ScaleY = bone.Data.ScaleY; break;
                    case BoneTimelineKind.Shear: bone.ShearX = bone.Data.ShearX; bone.ShearY = bone.Data.ShearY; break;
                    case BoneTimelineKind.ShearX: bone.ShearX = bone.Data.ShearX; break;
                    case BoneTimelineKind.ShearY: bone.ShearY = bone.Data.ShearY; break;
                }
            }
            return;
        }

        float v0 = EvalChannel(tl.Times, tl.Values, tl.ChannelCount, 0, tl.CurveTypes, tl.BezierLuts, time);
        float v1 = tl.ChannelCount > 1 ? EvalChannel(tl.Times, tl.Values, tl.ChannelCount, 1, tl.CurveTypes, tl.BezierLuts, time) : 0f;

        switch (tl.Kind)
        {
            case BoneTimelineKind.Rotate:
                bone.Rotation = MixAdditive(bone.Data.Rotation, bone.Rotation, v0, alpha, blend);
                break;
            case BoneTimelineKind.Translate:
                bone.X = MixAdditive(bone.Data.X, bone.X, v0, alpha, blend);
                bone.Y = MixAdditive(bone.Data.Y, bone.Y, v1, alpha, blend);
                break;
            case BoneTimelineKind.TranslateX:
                bone.X = MixAdditive(bone.Data.X, bone.X, v0, alpha, blend);
                break;
            case BoneTimelineKind.TranslateY:
                bone.Y = MixAdditive(bone.Data.Y, bone.Y, v0, alpha, blend);
                break;
            case BoneTimelineKind.Scale:
                bone.ScaleX = MixScale(bone.Data.ScaleX, bone.ScaleX, v0, alpha, blend);
                bone.ScaleY = MixScale(bone.Data.ScaleY, bone.ScaleY, v1, alpha, blend);
                break;
            case BoneTimelineKind.ScaleX:
                bone.ScaleX = MixScale(bone.Data.ScaleX, bone.ScaleX, v0, alpha, blend);
                break;
            case BoneTimelineKind.ScaleY:
                bone.ScaleY = MixScale(bone.Data.ScaleY, bone.ScaleY, v0, alpha, blend);
                break;
            case BoneTimelineKind.Shear:
                bone.ShearX = MixAdditive(bone.Data.ShearX, bone.ShearX, v0, alpha, blend);
                bone.ShearY = MixAdditive(bone.Data.ShearY, bone.ShearY, v1, alpha, blend);
                break;
            case BoneTimelineKind.ShearX:
                bone.ShearX = MixAdditive(bone.Data.ShearX, bone.ShearX, v0, alpha, blend);
                break;
            case BoneTimelineKind.ShearY:
                bone.ShearY = MixAdditive(bone.Data.ShearY, bone.ShearY, v0, alpha, blend);
                break;
        }
    }

    private static float MixAdditive(float setup, float current, float delta, float alpha, MixBlend blend) => blend switch
    {
        MixBlend.Setup => setup + delta * alpha,
        MixBlend.First or MixBlend.Replace => current + (setup + delta - current) * alpha,
        MixBlend.Add => current + delta * alpha,
        _ => setup + delta
    };

    private static float MixScale(float setup, float current, float mult, float alpha, MixBlend blend)
    {
        float target = setup * mult;
        return blend switch
        {
            MixBlend.Setup => setup + (target - setup) * alpha,
            MixBlend.First or MixBlend.Replace => current + (target - current) * alpha,
            MixBlend.Add => current + (target - setup) * alpha,
            _ => target
        };
    }

    private static void ApplySlotAttachmentTimeline(RigState rig, SlotAttachmentTimeline tl, float time, MixBlend blend)
    {
        if (tl.SlotIndex < 0 || tl.SlotIndex >= rig.Slots.Length || tl.Times.Length == 0) return;
        var slot = rig.Slots[tl.SlotIndex];
        if (!slot.Bone.Active) return;

        if (time < tl.Times[0])
        {
            if (blend == MixBlend.Setup || blend == MixBlend.First)
                slot.Attachment = slot.SetupAttachment;
            return;
        }

        int f = SearchFrame(tl.Times, time);
        slot.Attachment = rig.GetAttachment(tl.SlotIndex, tl.AttachmentNames[f]);
    }

    private static void ApplySlotColorTimeline(RigState rig, SlotColorTimeline tl, float time, float alpha, MixBlend blend)
    {
        if (tl.SlotIndex < 0 || tl.SlotIndex >= rig.Slots.Length || tl.Times.Length == 0) return;
        var slot = rig.Slots[tl.SlotIndex];
        if (!slot.Bone.Active) return;

        if (time < tl.Times[0])
        {
            if (blend == MixBlend.Setup)
            {
                slot.Color = slot.Data.Color;
                slot.DarkColor = slot.Data.DarkColor;
            }
            return;
        }

        float MixC(float setup, float cur, float target) => blend switch
        {
            MixBlend.Setup => setup + (target - setup) * alpha,
            MixBlend.First or MixBlend.Replace => cur + (target - cur) * alpha,
            MixBlend.Add => cur + (target - setup) * alpha,
            _ => target
        };

        int ch = tl.ChannelCount;
        float C(int c) => EvalChannel(tl.Times, tl.Values, ch, c, tl.CurveTypes, tl.BezierLuts, time);

        var cur = slot.Color;
        var def = slot.Data.Color;

        switch (tl.Kind)
        {
            case SlotColorTimelineKind.Rgba:
                slot.Color = new Color4(MixC(def.R, cur.R, C(0)), MixC(def.G, cur.G, C(1)), MixC(def.B, cur.B, C(2)), MixC(def.A, cur.A, C(3)));
                break;
            case SlotColorTimelineKind.Rgb:
                slot.Color = new Color4(MixC(def.R, cur.R, C(0)), MixC(def.G, cur.G, C(1)), MixC(def.B, cur.B, C(2)), cur.A);
                break;
            case SlotColorTimelineKind.Alpha:
                slot.Color = new Color4(cur.R, cur.G, cur.B, MixC(def.A, cur.A, C(0)));
                break;
            case SlotColorTimelineKind.Rgba2:
            {
                slot.Color = new Color4(MixC(def.R, cur.R, C(0)), MixC(def.G, cur.G, C(1)), MixC(def.B, cur.B, C(2)), MixC(def.A, cur.A, C(3)));
                var curD = slot.DarkColor ?? new Color4(0, 0, 0, 1);
                var defD = slot.Data.DarkColor ?? new Color4(0, 0, 0, 1);
                slot.DarkColor = new Color4(MixC(defD.R, curD.R, C(4)), MixC(defD.G, curD.G, C(5)), MixC(defD.B, curD.B, C(6)), 1f);
                break;
            }
            case SlotColorTimelineKind.Rgb2:
            {
                slot.Color = new Color4(MixC(def.R, cur.R, C(0)), MixC(def.G, cur.G, C(1)), MixC(def.B, cur.B, C(2)), cur.A);
                var curD = slot.DarkColor ?? new Color4(0, 0, 0, 1);
                var defD = slot.Data.DarkColor ?? new Color4(0, 0, 0, 1);
                slot.DarkColor = new Color4(MixC(defD.R, curD.R, C(3)), MixC(defD.G, curD.G, C(4)), MixC(defD.B, curD.B, C(5)), 1f);
                break;
            }
        }
    }

    private static void ApplyIkTimeline(RigState rig, IkConstraintTimeline tl, float time, float alpha, MixBlend blend)
    {
        if (tl.IkConstraintIndex < 0 || tl.IkConstraintIndex >= rig.IkConstraints.Length || tl.Times.Length == 0) return;
        var ik = rig.IkConstraints[tl.IkConstraintIndex];
        if (!ik.Active) return;

        if (time < tl.Times[0])
        {
            if (blend == MixBlend.Setup) ik.SetToSetupPose();
            return;
        }

        int f = SearchFrame(tl.Times, time);
        float mix, softness;
        if (f >= tl.Times.Length - 1 || tl.CurveTypes[f] == CurveType.Stepped)
        {
            mix = tl.Mix[f];
            softness = tl.Softness[f];
        }
        else if (tl.CurveTypes[f] == CurveType.Bezier && tl.BezierLuts != null && tl.BezierLuts[f] is { Length: 2 } luts)
        {
            mix = luts[0].Evaluate(time, tl.Times[f], tl.Mix[f], tl.Times[f + 1], tl.Mix[f + 1]);
            softness = luts[1].Evaluate(time, tl.Times[f], tl.Softness[f], tl.Times[f + 1], tl.Softness[f + 1]);
        }
        else
        {
            float denom = tl.Times[f + 1] - tl.Times[f];
            float frac = denom > 1e-7f ? (time - tl.Times[f]) / denom : 0f;
            mix = tl.Mix[f] + (tl.Mix[f + 1] - tl.Mix[f]) * frac;
            softness = tl.Softness[f] + (tl.Softness[f + 1] - tl.Softness[f]) * frac;
        }

        if (blend == MixBlend.Setup)
        {
            ik.Mix = ik.Data.Mix + (mix - ik.Data.Mix) * alpha;
            ik.Softness = ik.Data.Softness + (softness - ik.Data.Softness) * alpha;
        }
        else
        {
            ik.Mix += (mix - ik.Mix) * alpha;
            ik.Softness += (softness - ik.Softness) * alpha;
        }
        ik.BendDirection = tl.BendDirection[f];
        ik.Compress = tl.Compress[f];
        ik.Stretch = tl.Stretch[f];
    }

    private static void ApplyTransformTimeline(RigState rig, TransformConstraintTimeline tl, float time, float alpha, MixBlend blend)
    {
        if (tl.TransformConstraintIndex < 0 || tl.TransformConstraintIndex >= rig.TransformConstraints.Length || tl.Times.Length == 0) return;
        var tc = rig.TransformConstraints[tl.TransformConstraintIndex];
        if (!tc.Active) return;

        if (time < tl.Times[0])
        {
            if (blend == MixBlend.Setup) tc.SetToSetupPose();
            return;
        }

        float E(int c) => EvalChannel(tl.Times, tl.Values, 6, c, tl.CurveTypes, tl.BezierLuts, time);
        if (blend == MixBlend.Setup)
        {
            tc.MixRotate = tc.Data.MixRotate + (E(0) - tc.Data.MixRotate) * alpha;
            tc.MixX = tc.Data.MixX + (E(1) - tc.Data.MixX) * alpha;
            tc.MixY = tc.Data.MixY + (E(2) - tc.Data.MixY) * alpha;
            tc.MixScaleX = tc.Data.MixScaleX + (E(3) - tc.Data.MixScaleX) * alpha;
            tc.MixScaleY = tc.Data.MixScaleY + (E(4) - tc.Data.MixScaleY) * alpha;
            tc.MixShearY = tc.Data.MixShearY + (E(5) - tc.Data.MixShearY) * alpha;
        }
        else
        {
            tc.MixRotate += (E(0) - tc.MixRotate) * alpha;
            tc.MixX += (E(1) - tc.MixX) * alpha;
            tc.MixY += (E(2) - tc.MixY) * alpha;
            tc.MixScaleX += (E(3) - tc.MixScaleX) * alpha;
            tc.MixScaleY += (E(4) - tc.MixScaleY) * alpha;
            tc.MixShearY += (E(5) - tc.MixShearY) * alpha;
        }
    }

    private static void ApplyPathTimeline(RigState rig, PathConstraintTimeline tl, float time, float alpha, MixBlend blend)
    {
        if (tl.PathConstraintIndex < 0 || tl.PathConstraintIndex >= rig.PathConstraints.Length || tl.Times.Length == 0) return;
        var pc = rig.PathConstraints[tl.PathConstraintIndex];
        if (!pc.Active) return;

        if (time < tl.Times[0])
        {
            if (blend == MixBlend.Setup) pc.SetToSetupPose();
            return;
        }

        float E(int c) => EvalChannel(tl.Times, tl.Values, tl.ChannelCount, c, tl.CurveTypes, tl.BezierLuts, time);
        switch (tl.Kind)
        {
            case PathTimelineKind.Position:
                pc.Position = blend == MixBlend.Setup ? pc.Data.Position + (E(0) - pc.Data.Position) * alpha : pc.Position + (E(0) - pc.Position) * alpha;
                break;
            case PathTimelineKind.Spacing:
                pc.Spacing = blend == MixBlend.Setup ? pc.Data.Spacing + (E(0) - pc.Data.Spacing) * alpha : pc.Spacing + (E(0) - pc.Spacing) * alpha;
                break;
            case PathTimelineKind.Mix:
                pc.MixRotate = blend == MixBlend.Setup ? pc.Data.MixRotate + (E(0) - pc.Data.MixRotate) * alpha : pc.MixRotate + (E(0) - pc.MixRotate) * alpha;
                pc.MixX = blend == MixBlend.Setup ? pc.Data.MixX + (E(1) - pc.Data.MixX) * alpha : pc.MixX + (E(1) - pc.MixX) * alpha;
                pc.MixY = blend == MixBlend.Setup ? pc.Data.MixY + (E(2) - pc.Data.MixY) * alpha : pc.MixY + (E(2) - pc.MixY) * alpha;
                break;
        }
    }

    private static void ApplyDeformTimeline(RigState rig, DeformTimeline tl, float time, float alpha, MixBlend blend)
    {
        if (tl.SlotIndex < 0 || tl.SlotIndex >= rig.Slots.Length || tl.Times.Length == 0 || tl.Attachment == null) return;
        var slot = rig.Slots[tl.SlotIndex];
        if (!slot.Bone.Active) return;
        if (slot.Attachment is not VertexAttachment slotAtt || slotAtt.EffectiveTimelineAttachment != tl.Attachment)
            return;

        int vertexCount = tl.FrameVertices[0].Length;
        if (time < tl.Times[0])
        {
            if (blend == MixBlend.Setup) slot.DeformLength = 0;
            return;
        }

        if (slot.Deform.Length < vertexCount)
            slot.Deform = new float[vertexCount];
        slot.DeformLength = vertexCount;

        var deform = slot.Deform;
        if (time >= tl.Times[^1])
        {
            var last = tl.FrameVertices[^1];
            if (alpha >= 1f && (blend == MixBlend.First || blend == MixBlend.Replace || blend == MixBlend.Setup))
            {
                Array.Copy(last, deform, vertexCount);
            }
            else
            {
                for (int i = 0; i < vertexCount; i++)
                    deform[i] += (last[i] - deform[i]) * alpha;
            }
            return;
        }

        int f = SearchFrame(tl.Times, time);
        var prev = tl.FrameVertices[f];
        var next = tl.FrameVertices[f + 1];
        float percent;
        if (tl.CurveTypes[f] == CurveType.Stepped)
            percent = 0f;
        else if (tl.CurveTypes[f] == CurveType.Bezier && tl.BezierLuts != null && tl.BezierLuts[f] is { } lut)
            percent = lut.Evaluate(time, tl.Times[f], 0f, tl.Times[f + 1], 1f);
        else
        {
            float denom = tl.Times[f + 1] - tl.Times[f];
            percent = denom > 1e-7f ? (time - tl.Times[f]) / denom : 0f;
        }

        if (alpha >= 1f && (blend == MixBlend.First || blend == MixBlend.Replace || blend == MixBlend.Setup))
        {
            for (int i = 0; i < vertexCount; i++)
                deform[i] = prev[i] + (next[i] - prev[i]) * percent;
        }
        else
        {
            for (int i = 0; i < vertexCount; i++)
            {
                float target = prev[i] + (next[i] - prev[i]) * percent;
                deform[i] += (target - deform[i]) * alpha;
            }
        }
    }

    private static void ApplyDrawOrderTimeline(RigState rig, DrawOrderTimeline tl, float time, MixBlend blend)
    {
        if (tl.Keys.Count == 0) return;
        if (time < tl.Keys[0].Time)
        {
            if (blend == MixBlend.Setup || blend == MixBlend.First)
            {
                for (int i = 0; i < rig.Slots.Length; i++)
                    rig.DrawOrder[i] = rig.Slots[i];
            }
            return;
        }

        int idx = 0;
        for (int i = 0; i < tl.Keys.Count; i++)
        {
            if (tl.Keys[i].Time <= time) idx = i;
            else break;
        }

        var order = tl.Keys[idx].DrawOrder;
        if (order == null)
        {
            for (int i = 0; i < rig.Slots.Length; i++)
                rig.DrawOrder[i] = rig.Slots[i];
        }
        else
        {
            for (int i = 0; i < order.Length && i < rig.DrawOrder.Length; i++)
                rig.DrawOrder[i] = rig.Slots[order[i]];
        }
    }
}
