using System;
using System.Numerics;

// Koma 暴烈 3D MAD 摄影机：高 G 甩镜滚转、动态 FOV 变焦穿刺（Dolly Zoom）、3D 轨道摆镜与主角字砸屏震颤

namespace AvaloniaSilkEffects.Koma;

internal readonly record struct KomaCameraState(
    Matrix4x4 ViewProj,
    Vector3 Eye,
    Vector3 Target,
    Vector3 Right,
    Vector3 Down,
    Vector3 Forward,
    float FocusDistance,
    float FovRadians,
    float TransitionVelocity,
    float CutFlash,
    float BladeProgress,
    float HeroShake,
    Vector2 BackdropShift);

/// <summary>
/// 确定性 3D MAD 摄影机：为了极限视觉冲击，放开大角度滚转、变焦穿刺与撞击震屏，同时保证 Seek 100% 可复现。
/// </summary>
internal static class KomaCamera
{
    public const float BaseCameraDistance = 820f;
    private const float BaseFovY = 48f * MathF.PI / 180f;
    private const float NearPlane = 24f;
    private const float FarPlane = 8000f;

    public static KomaCameraState Evaluate(
        KomaProgram program,
        int activeIndex,
        double time,
        float aspect,
        float beatImpulse,
        float energy)
    {
        Vector3 targetPos;
        Vector3 stageEuler;
        var velocity = 0f;
        var fovBoost = 0f;
        var rollBoost = 0f;
        var yawBoost = 0f;
        var distOffset = 0f;
        var cutFlash = 0f;
        var bladeProgress = 0f;
        var heroShake = 0f;

        if (program.Shots.Count == 0)
        {
            targetPos = Vector3.Zero;
            stageEuler = Vector3.Zero;
        }
        else if (activeIndex < 0)
        {
            var first = program.Shots[0];
            var pre = Math.Clamp((first.StartTime - time) / 1.8, 0.0, 1.0);
            targetPos = first.StagePosition + new Vector3(0f, 0f, (float)(pre * 320.0));
            stageEuler = first.StageEulerRadians * (float)(1.0 - pre * 0.4);
            fovBoost = (float)(pre * 0.16);
        }
        else
        {
            var current = program.Shots[activeIndex];
            var elapsed = Math.Max(0.0, time - current.StartTime);
            var lineDur = Math.Max(0.25, current.EndTime - current.StartTime);
            var lineFrac = (float)Math.Clamp(elapsed / lineDur, 0.0, 1.0);
            var cutSign = (current.Index & 1) == 0 ? 1f : -1f;

            // 主角字击中时的轻盈光学呼吸脉冲（移除生硬砸屏震颤，改为平滑推进微扩）
            var sinceHero = time - current.HeroHitTime;
            if (sinceHero >= 0.0 && sinceHero < 0.36)
            {
                var h = (float)(sinceHero / 0.36);
                heroShake = MathF.Sin(h * MathF.PI) * MathF.Exp(-h * 2.4f);
                fovBoost += heroShake * 0.045f;
                distOffset -= heroShake * 22f;
            }

            if (activeIndex > 0)
            {
                var prev = program.Shots[activeIndex - 1];
                var cutDur = current.CameraCut switch
                {
                    KomaCameraCutKind.BladeSlashCut => 0.30,
                    KomaCameraCutKind.WhipRollCut => 0.36,
                    KomaCameraCutKind.HyperZoomThrough => 0.44,
                    _ => 0.48,
                };

                var u = Math.Clamp(elapsed / cutDur, 0.0, 1.0);
                // 强劲过冲型 Expo-Out：前 30% 极速甩到，后段带微小物理刹停惯性
                var eased = u >= 1.0 ? 1.0 : 1.0 - Math.Pow(2.0, -11.5 * u);
                var rush = u >= 1.0 ? 0f : (float)Math.Pow(1.0 - u, 2.4);
                velocity = Math.Clamp(rush * 1.45f, 0f, 1f);

                // 不同切镜手法赋予截然不同的 3D 镜头力学
                switch (current.CameraCut)
                {
                    case KomaCameraCutKind.WhipRollCut:
                        // 暴烈 36° 滚转甩镜 + 弧形拉弓
                        rollBoost = rush * 0.64f * cutSign;
                        fovBoost += MathF.Sin((float)u * MathF.PI) * 0.28f;
                        distOffset += MathF.Sin((float)u * MathF.PI) * 140f;
                        break;

                    case KomaCameraCutKind.HyperZoomThrough:
                        // Vertigo 变焦穿刺：FOV 飙到 72° 穿透前一句，再“砰”地回弹定焦
                        fovBoost += MathF.Sin((float)u * MathF.PI) * 0.44f;
                        distOffset -= rush * 260f;
                        rollBoost = rush * 0.22f * cutSign;
                        break;

                    case KomaCameraCutKind.OrbitSwing:
                        // 大幅度 3D 偏航轨道甩弧（±34°）展示强烈前后景深视差
                        yawBoost = rush * 0.60f * cutSign;
                        rollBoost = -rush * 0.24f * cutSign;
                        fovBoost += rush * 0.18f;
                        break;

                    case KomaCameraCutKind.BladeSlashCut:
                        // 双刀硬切：全屏斜切刀光一闪 + 瞬时反相闪光
                        bladeProgress = (float)Math.Clamp(elapsed / 0.34, 0.0, 1.0);
                        cutFlash = elapsed < 0.09 ? (float)(1.0 - elapsed / 0.09) : 0f;
                        rollBoost = rush * 0.30f * cutSign;
                        distOffset -= rush * 110f;
                        break;
                }

                targetPos = Vector3.Lerp(prev.StagePosition, current.StagePosition, (float)eased);
                stageEuler = Vector3.Lerp(prev.StageEulerRadians, current.StageEulerRadians, (float)eased);
            }
            else
            {
                // 首句开场平滑推镜入场
                var introU = Math.Clamp(elapsed / 0.55, 0.0, 1.0);
                var introEase = 1f - (float)EffectEasing.CubicBezier(0.16, 1.0, 0.30, 1.0, introU);
                velocity = introEase * 0.45f;
                fovBoost += introEase * 0.14f;
                distOffset += introEase * 160f;
                rollBoost = introEase * 0.12f;
                targetPos = current.StagePosition;
                stageEuler = current.StageEulerRadians;
            }

            // 句内持续 3D 推进 + 轻微轨道偏航，让文字雕塑在 3D 空间里始终保持动势
            targetPos += new Vector3(
                MathF.Sin(lineFrac * MathF.PI) * 32f * cutSign,
                -lineFrac * 18f,
                -lineFrac * 86f);
            yawBoost += (lineFrac - 0.5f) * 0.16f * cutSign;
        }

        // 流畅手持 3D 视差呼吸 + 鼓点轻推（移除高频硬震屏）
        var breath = CameraBreath.Calculate(time, phase: 0.7, maxOffset: 22.0, maxScale: 1.0, maxRotation: 0.020);
        var beatPunchZ = beatImpulse * 36f + energy * 14f;
        var beatRoll = beatImpulse * 0.022f * MathF.Sin((float)(time * 4.5));

        var yaw = stageEuler.Y + yawBoost + (float)(breath.X * 0.0020);
        var pitch = stageEuler.X + (float)(breath.Y * 0.0016);
        var roll = stageEuler.Z + rollBoost + (float)breath.Rotation + beatRoll;

        var forward = Vector3.Normalize(new Vector3(
            MathF.Sin(yaw) * MathF.Cos(pitch),
            MathF.Sin(pitch),
            -MathF.Cos(yaw) * MathF.Cos(pitch)));
        var worldDown = new Vector3(0f, 1f, 0f);
        var right = Vector3.Normalize(Vector3.Cross(forward, worldDown));
        var down = Vector3.Normalize(Vector3.Cross(right, forward));

        var cr = MathF.Cos(roll);
        var sr = MathF.Sin(roll);
        var rolledRight = right * cr + down * sr;
        var rolledDown = -right * sr + down * cr;

        var camDist = MathF.Max(360f, BaseCameraDistance + distOffset - beatPunchZ);
        var eye = targetPos
                  - forward * camDist
                  + rolledRight * (float)breath.X
                  + rolledDown * (float)breath.Y;

        var fov = Math.Clamp(BaseFovY + fovBoost, 34f * MathF.PI / 180f, 78f * MathF.PI / 180f);
        var viewProj = BuildViewProjection(eye, rolledRight, rolledDown, forward, fov, MathF.Max(0.4f, aspect));
        var backdropShift = new Vector2(yaw * 2.8f + (float)breath.X * 0.003f, pitch * 2.8f + (float)breath.Y * 0.003f);

        return new KomaCameraState(
            ViewProj: viewProj,
            Eye: eye,
            Target: targetPos,
            Right: rolledRight,
            Down: rolledDown,
            Forward: forward,
            FocusDistance: camDist,
            FovRadians: fov,
            TransitionVelocity: velocity,
            CutFlash: cutFlash,
            BladeProgress: bladeProgress,
            HeroShake: heroShake,
            BackdropShift: backdropShift);
    }

    private static Matrix4x4 BuildViewProjection(
        Vector3 eye,
        Vector3 right,
        Vector3 down,
        Vector3 forward,
        float fovY,
        float aspect)
    {
        var focalY = 1f / MathF.Tan(fovY * 0.5f);
        var focalX = focalY / aspect;

        var rx = right.X * focalX;
        var ry = right.Y * focalX;
        var rz = right.Z * focalX;
        var rw = -Vector3.Dot(eye, right) * focalX;

        var dx = -down.X * focalY;
        var dy = -down.Y * focalY;
        var dz = -down.Z * focalY;
        var dw = Vector3.Dot(eye, down) * focalY;

        var a = (FarPlane + NearPlane) / (FarPlane - NearPlane);
        var b = -(2f * FarPlane * NearPlane) / (FarPlane - NearPlane);
        var fx = forward.X;
        var fy = forward.Y;
        var fz = forward.Z;
        var fw = -Vector3.Dot(eye, forward);

        return new Matrix4x4(
            rx, ry, rz, rw,
            dx, dy, dz, dw,
            fx * a, fy * a, fz * a, fw * a + b,
            fx, fy, fz, fw);
    }

    public static Quaternion StageRotation(in KomaShot shot) =>
        Quaternion.CreateFromYawPitchRoll(shot.StageEulerRadians.Y * 0.65f, shot.StageEulerRadians.X * 0.65f, shot.StageEulerRadians.Z * 0.55f);

    public static Vector3 LocalToWorld(in KomaShot shot, Vector2 local, float depthOffset) =>
        shot.StagePosition + Vector3.Transform(new Vector3(local.X, local.Y, depthOffset), StageRotation(shot));

    public static float ComputeDefocus(in KomaCameraState cam, Vector3 worldPos)
    {
        var depth = Vector3.Dot(worldPos - cam.Eye, cam.Forward);
        var delta = MathF.Abs(depth - cam.FocusDistance);
        return Math.Clamp((delta - 120f) / 420f, 0f, 1f);
    }
}
