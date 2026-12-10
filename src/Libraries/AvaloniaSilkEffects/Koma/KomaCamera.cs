using System;
using System.Numerics;
using AvaloniaSilkEffects.Engine;

// Koma 3D MAD 摄影机导演：基于公共 Engine.Camera3D 驱动句间甩镜滚转、动态 FOV 变焦穿刺与 3D 轨道摆镜

namespace AvaloniaSilkEffects.Koma;

internal readonly record struct KomaCameraState(
    Camera3DFrame Frame,
    float TransitionVelocity,
    float CutFlash,
    float BladeProgress,
    float HeroPulse,
    Vector2 BackdropShift)
{
    public Matrix4x4 ViewProj => Frame.ViewProj;
    public Vector3 Eye => Frame.Eye;
    public Vector3 Target => Frame.Target;
    public Vector3 Right => Frame.Right;
    public Vector3 Down => Frame.Down;
    public Vector3 Forward => Frame.Forward;
    public float FocusDistance => Frame.FocusDistance;
    public float FovRadians => Frame.FovRadians;
}

/// <summary>
/// 确定性 3D MAD 摄影机调度器，底层透视投影与焦平面运算完全委托给公共 <see cref="Camera3D"/>。
/// </summary>
internal static class KomaCamera
{
    public const float BaseCameraDistance = 820f;
    private const float BaseFovY = 48f * MathF.PI / 180f;

    public static KomaCameraState Evaluate(
        KomaProgram program,
        int activeIndex,
        double time,
        float aspect,
        float beatImpulse,
        float energy,
        float cameraIntensity = 1.0f)
    {
        var intensity = Math.Clamp(cameraIntensity, 0.25f, 1.6f);
        Vector3 targetPos;
        Vector3 stageEuler;
        var velocity = 0f;
        var fovBoost = 0f;
        var rollBoost = 0f;
        var yawBoost = 0f;
        var distOffset = 0f;
        var cutFlash = 0f;
        var bladeProgress = 0f;
        var heroPulse = 0f;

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

            var sinceHero = time - current.HeroHitTime;
            if (sinceHero >= 0.0 && sinceHero < 0.36)
            {
                var h = (float)(sinceHero / 0.36);
                heroPulse = MathF.Sin(h * MathF.PI) * MathF.Exp(-h * 2.4f);
                fovBoost += heroPulse * 0.045f;
                distOffset -= heroPulse * 22f;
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
                var eased = u >= 1.0 ? 1.0 : 1.0 - Math.Pow(2.0, -11.5 * u);
                var rush = u >= 1.0 ? 0f : (float)Math.Pow(1.0 - u, 2.4);
                velocity = Math.Clamp(rush * 1.45f, 0f, 1f);

                switch (current.CameraCut)
                {
                    case KomaCameraCutKind.WhipRollCut:
                        rollBoost = rush * 0.64f * cutSign * intensity;
                        fovBoost += MathF.Sin((float)u * MathF.PI) * 0.28f * intensity;
                        distOffset += MathF.Sin((float)u * MathF.PI) * 140f * intensity;
                        break;

                    case KomaCameraCutKind.HyperZoomThrough:
                        fovBoost += MathF.Sin((float)u * MathF.PI) * 0.44f * intensity;
                        distOffset -= rush * 260f * intensity;
                        rollBoost = rush * 0.22f * cutSign * intensity;
                        break;

                    case KomaCameraCutKind.OrbitSwing:
                        yawBoost = rush * 0.60f * cutSign * intensity;
                        rollBoost = -rush * 0.24f * cutSign * intensity;
                        fovBoost += rush * 0.18f * intensity;
                        break;

                    case KomaCameraCutKind.BladeSlashCut:
                        bladeProgress = (float)Math.Clamp(elapsed / 0.34, 0.0, 1.0);
                        cutFlash = elapsed < 0.09 ? (float)(1.0 - elapsed / 0.09) : 0f;
                        rollBoost = rush * 0.30f * cutSign * intensity;
                        distOffset -= rush * 110f * intensity;
                        break;
                }

                targetPos = Vector3.Lerp(prev.StagePosition, current.StagePosition, (float)eased);
                stageEuler = Vector3.Lerp(prev.StageEulerRadians, current.StageEulerRadians, (float)eased);
            }
            else
            {
                var introU = Math.Clamp(elapsed / 0.55, 0.0, 1.0);
                var introEase = 1f - MotionPrimitives.LiquidOut(introU);
                velocity = introEase * 0.45f;
                fovBoost += introEase * 0.14f;
                distOffset += introEase * 160f;
                rollBoost = introEase * 0.12f;
                targetPos = current.StagePosition;
                stageEuler = current.StageEulerRadians;
            }

            targetPos += new Vector3(
                MathF.Sin(lineFrac * MathF.PI) * 32f * cutSign,
                -lineFrac * 18f,
                -lineFrac * 86f);
            yawBoost += (lineFrac - 0.5f) * 0.16f * cutSign;
        }

        var breath = CameraBreath.Calculate(time, phase: 0.7, maxOffset: 22.0, maxScale: 1.0, maxRotation: 0.020);
        var beatPunchZ = (beatImpulse * 36f + energy * 14f) * intensity;
        var beatRoll = beatImpulse * 0.022f * MathF.Sin((float)(time * 4.5)) * intensity;

        var yaw = stageEuler.Y * intensity + yawBoost + (float)(breath.X * 0.0020);
        var pitch = stageEuler.X * intensity + (float)(breath.Y * 0.0016);
        var roll = stageEuler.Z * intensity + rollBoost + (float)breath.Rotation + beatRoll;
        var camDist = MathF.Max(360f, BaseCameraDistance + distOffset - beatPunchZ);
        var fov = Math.Clamp(BaseFovY + fovBoost, 34f * MathF.PI / 180f, 78f * MathF.PI / 180f);

        var frame = Camera3D.BuildFromOrbit(
            target: targetPos,
            distance: camDist,
            yawRadians: yaw,
            pitchRadians: pitch,
            rollRadians: roll,
            fovYRadians: fov,
            aspect: aspect,
            screenOffset: new Vector2((float)breath.X, (float)breath.Y));

        var backdropShift = new Vector2(yaw * 2.8f + (float)breath.X * 0.003f, pitch * 2.8f + (float)breath.Y * 0.003f);

        return new KomaCameraState(
            Frame: frame,
            TransitionVelocity: velocity,
            CutFlash: cutFlash,
            BladeProgress: bladeProgress,
            HeroPulse: heroPulse,
            BackdropShift: backdropShift);
    }

    public static Quaternion StageRotation(in KomaShot shot) =>
        Quaternion.CreateFromYawPitchRoll(shot.StageEulerRadians.Y * 0.65f, shot.StageEulerRadians.X * 0.65f, shot.StageEulerRadians.Z * 0.55f);

    public static Vector3 LocalToWorld(in KomaShot shot, Vector2 local, float depthOffset) =>
        shot.StagePosition + Vector3.Transform(new Vector3(local.X, local.Y, depthOffset), StageRotation(shot));

    public static float ComputeDefocus(in KomaCameraState cam, Vector3 worldPos) =>
        Camera3D.ComputeDefocus(cam.Frame, worldPos);
}
