using System;
using System.Numerics;
using AvaloniaSilkEffects.Engine;

// Koma 3D MAD 摄影机导演：基于公共 Engine.Camera3D 驱动句间甩镜滚转、动态 FOV 变焦穿刺与 3D 轨道摆镜

namespace AvaloniaSilkEffects.Koma;

internal readonly record struct KomaCameraState(
    Camera3DFrame Frame,
    float TransitionVelocity,
    float RackFocusAmount,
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
        var rackFocusAmount = 0f;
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
            targetPos = first.StagePosition + new Vector3(0f, 0f, (float)(pre * 260.0));
            stageEuler = first.StageEulerRadians * (float)(1.0 - pre * 0.35);
            fovBoost = (float)(pre * 0.12);
        }
        else
        {
            var current = program.Shots[activeIndex];
            var elapsed = Math.Max(0.0, time - current.StartTime);
            var lineDur = Math.Max(0.25, current.EndTime - current.StartTime);
            var lineFrac = (float)Math.Clamp(elapsed / lineDur, 0.0, 1.0);
            var cutSign = (current.Index & 1) == 0 ? 1f : -1f;

            var sinceHero = time - current.HeroHitTime;
            if (sinceHero >= 0.0 && sinceHero < 0.42)
            {
                var h = (float)(sinceHero / 0.42);
                heroPulse = MathF.Sin(h * MathF.PI) * MathF.Exp(-h * 2.2f);
                fovBoost += heroPulse * 0.032f;
                distOffset -= heroPulse * 16f;
            }

            // 句内平滑推进漂移（配合句间端到端连续插值，消除切镜首帧跳变）
            var currDriftPos = ComputeLineDriftPos(lineFrac, cutSign);
            var currDriftYaw = ComputeLineDriftYaw(lineFrac, cutSign);

            if (activeIndex > 0)
            {
                var prev = program.Shots[activeIndex - 1];
                var prevSign = (prev.Index & 1) == 0 ? 1f : -1f;
                var prevEndFrac = (float)Math.Clamp(
                    (current.StartTime - prev.StartTime) / Math.Max(0.25, prev.EndTime - prev.StartTime),
                    0.0, 1.0);
                var prevEndPos = prev.StagePosition + ComputeLineDriftPos(prevEndFrac, prevSign);
                var prevEndYaw = ComputeLineDriftYaw(prevEndFrac, prevSign);

                var cutDur = current.CameraCut switch
                {
                    KomaCameraCutKind.WhipRollCut => 0.52,
                    KomaCameraCutKind.HyperZoomThrough => 0.56,
                    KomaCameraCutKind.RackFocusDrift => 0.58,
                    _ => 0.62,
                };

                var u = Math.Clamp(elapsed / cutDur, 0.0, 1.0);
                // S 型丝滑起止曲线：起帧速度为 0、中段流畅加速、落点温柔刹停（杜绝 1 帧闪跳）
                var eased = MotionPrimitives.SilkInOut(u);
                // 钟形速度包络：u=0 与 u=1 均为 0，仅在镜头中段平滑起伏
                var impulse = u is <= 0.0 or >= 1.0 ? 0f : MathF.Sin(MathF.Pow((float)u, 0.72f) * MathF.PI);
                velocity = Math.Clamp(impulse * 0.85f, 0f, 1f);

                var lateralOffset = 0f;
                switch (current.CameraCut)
                {
                    case KomaCameraCutKind.WhipRollCut:
                        rollBoost = impulse * 0.26f * cutSign * intensity;
                        fovBoost += impulse * 0.15f * intensity;
                        distOffset += impulse * 88f * intensity;
                        break;

                    case KomaCameraCutKind.HyperZoomThrough:
                        fovBoost += impulse * 0.22f * intensity;
                        distOffset -= impulse * 165f * intensity;
                        rollBoost = impulse * 0.11f * cutSign * intensity;
                        break;

                    case KomaCameraCutKind.OrbitSwing:
                        yawBoost = impulse * 0.34f * cutSign * intensity;
                        rollBoost = -impulse * 0.13f * cutSign * intensity;
                        fovBoost += impulse * 0.10f * intensity;
                        break;

                    case KomaCameraCutKind.RackFocusDrift:
                        rackFocusAmount = impulse;
                        lateralOffset = impulse * 68f * cutSign * intensity;
                        yawBoost = impulse * 0.16f * cutSign * intensity;
                        distOffset += impulse * 52f * intensity;
                        fovBoost += impulse * 0.07f * intensity;
                        break;
                }

                targetPos = Vector3.Lerp(prevEndPos, current.StagePosition + currDriftPos, eased);
                targetPos.X += lateralOffset;
                stageEuler = Vector3.Lerp(prev.StageEulerRadians, current.StageEulerRadians, eased);
                yawBoost += prevEndYaw + (currDriftYaw - prevEndYaw) * eased;
            }
            else
            {
                var introU = Math.Clamp(elapsed / 0.60, 0.0, 1.0);
                var introEase = 1f - MotionPrimitives.LiquidOut(introU);
                velocity = MathF.Sin((float)introU * MathF.PI) * 0.35f;
                fovBoost += introEase * 0.11f;
                distOffset += introEase * 130f;
                rollBoost = introEase * 0.08f;
                targetPos = current.StagePosition + currDriftPos;
                stageEuler = current.StageEulerRadians;
                yawBoost += currDriftYaw;
            }
        }

        var breath = CameraBreath.Calculate(time, phase: 0.7, maxOffset: 18.0, maxScale: 1.0, maxRotation: 0.016);
        var beatPunchZ = (beatImpulse * 24f + energy * 10f) * intensity;
        var beatRoll = beatImpulse * 0.014f * MathF.Sin((float)(time * 4.0)) * intensity;

        var yaw = stageEuler.Y * intensity + yawBoost + (float)(breath.X * 0.0018);
        var pitch = stageEuler.X * intensity + (float)(breath.Y * 0.0014);
        var roll = stageEuler.Z * intensity + rollBoost + (float)breath.Rotation + beatRoll;
        var camDist = MathF.Max(380f, BaseCameraDistance + distOffset - beatPunchZ);
        var fov = Math.Clamp(BaseFovY + fovBoost, 36f * MathF.PI / 180f, 70f * MathF.PI / 180f);

        var frame = Camera3D.BuildFromOrbit(
            target: targetPos,
            distance: camDist,
            yawRadians: yaw,
            pitchRadians: pitch,
            rollRadians: roll,
            fovYRadians: fov,
            aspect: aspect,
            screenOffset: new Vector2((float)breath.X, (float)breath.Y));

        var backdropShift = new Vector2(yaw * 2.4f + (float)breath.X * 0.0025f, pitch * 2.4f + (float)breath.Y * 0.0025f);

        return new KomaCameraState(
            Frame: frame,
            TransitionVelocity: velocity,
            RackFocusAmount: rackFocusAmount,
            HeroPulse: heroPulse,
            BackdropShift: backdropShift);
    }

    private static Vector3 ComputeLineDriftPos(float lineFrac, float cutSign)
    {
        var s = MotionPrimitives.SilkInOut(lineFrac);
        return new Vector3(
            MathF.Sin(lineFrac * MathF.PI) * 24f * cutSign,
            -s * 14f,
            -s * 68f);
    }

    private static float ComputeLineDriftYaw(float lineFrac, float cutSign) =>
        (MotionPrimitives.SilkInOut(lineFrac) - 0.5f) * 0.12f * cutSign;

    public static Quaternion StageRotation(in KomaShot shot) =>
        Quaternion.CreateFromYawPitchRoll(shot.StageEulerRadians.Y * 0.65f, shot.StageEulerRadians.X * 0.65f, shot.StageEulerRadians.Z * 0.55f);

    public static Vector3 LocalToWorld(in KomaShot shot, Vector2 local, float depthOffset) =>
        shot.StagePosition + Vector3.Transform(new Vector3(local.X, local.Y, depthOffset), StageRotation(shot));

    public static float ComputeDefocus(in KomaCameraState cam, Vector3 worldPos) =>
        Camera3D.ComputeDefocus(cam.Frame, worldPos);
}
