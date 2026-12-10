using System;
using System.Numerics;

// 公共原生 3D 透视摄影机内核：提供统一右手 Y 轴向下世界坐标系（+X右/+Y下/-Z入屏）的 ViewProj 投影、焦平面可视边距与光学景深计算

namespace AvaloniaSilkEffects.Engine;

/// <summary>
/// 帧级 3D 透视相机快照，供各原创 OpenGL 主题共享。
/// </summary>
public readonly record struct Camera3DFrame(
    Matrix4x4 ViewProj,
    Vector3 Eye,
    Vector3 Target,
    Vector3 Right,
    Vector3 Down,
    Vector3 Forward,
    float FocusDistance,
    float FovRadians,
    float Aspect)
{
    /// <summary>计算当前相机在焦平面处的实际可视半宽与半高，确保不同窗口宽高比下 HUD / 刀光幕布永不裁边。</summary>
    public Vector2 VisibleHalfExtentsAt(float distance)
    {
        var halfH = MathF.Max(1f, distance) * MathF.Tan(FovRadians * 0.5f);
        return new Vector2(halfH * MathF.Max(0.25f, Aspect), halfH);
    }

    public Vector2 FocusHalfExtents => VisibleHalfExtentsAt(FocusDistance);
}

/// <summary>
/// 原生 OpenGL 3.3 公共 3D 摄影机数学工具集。
/// </summary>
public static class Camera3D
{
    public const float DefaultNearPlane = 24f;
    public const float DefaultFarPlane = 8000f;

    /// <summary>
    /// 根据目标点、视距、欧拉角（Yaw/Pitch/Roll）与 FOV 构造完整 3D 透视相机快照。
    /// </summary>
    public static Camera3DFrame BuildFromOrbit(
        Vector3 target,
        float distance,
        float yawRadians,
        float pitchRadians,
        float rollRadians,
        float fovYRadians,
        float aspect,
        Vector2 screenOffset = default,
        float nearPlane = DefaultNearPlane,
        float farPlane = DefaultFarPlane)
    {
        var safeAspect = MathF.Max(0.35f, aspect);
        var safeFov = Math.Clamp(fovYRadians, 20f * MathF.PI / 180f, 110f * MathF.PI / 180f);
        var safeDist = MathF.Max(nearPlane * 2f, distance);

        var forward = Vector3.Normalize(new Vector3(
            MathF.Sin(yawRadians) * MathF.Cos(pitchRadians),
            MathF.Sin(pitchRadians),
            -MathF.Cos(yawRadians) * MathF.Cos(pitchRadians)));

        var worldDown = new Vector3(0f, 1f, 0f);
        var right = Vector3.Normalize(Vector3.Cross(forward, worldDown));
        var down = Vector3.Normalize(Vector3.Cross(right, forward));

        var cr = MathF.Cos(rollRadians);
        var sr = MathF.Sin(rollRadians);
        var rolledRight = right * cr + down * sr;
        var rolledDown = -right * sr + down * cr;

        var eye = target
                  - forward * safeDist
                  + rolledRight * screenOffset.X
                  + rolledDown * screenOffset.Y;

        var viewProj = BuildViewProjection(eye, rolledRight, rolledDown, forward, safeFov, safeAspect, nearPlane, farPlane);

        return new Camera3DFrame(
            ViewProj: viewProj,
            Eye: eye,
            Target: target,
            Right: rolledRight,
            Down: rolledDown,
            Forward: forward,
            FocusDistance: safeDist,
            FovRadians: safeFov,
            Aspect: safeAspect);
    }

    /// <summary>
    /// 构造适配 GpuShader.SetMatrixTransposed 的行主序 ViewProjection 矩阵：
    /// 输入世界坐标 (+X右, +Y下, -Z前)，输出标准 OpenGL NDC (+X右, +Y上, Z∈[-1,1])。
    /// </summary>
    public static Matrix4x4 BuildViewProjection(
        Vector3 eye,
        Vector3 right,
        Vector3 down,
        Vector3 forward,
        float fovYRadians,
        float aspect,
        float nearPlane = DefaultNearPlane,
        float farPlane = DefaultFarPlane)
    {
        var focalY = 1f / MathF.Tan(fovYRadians * 0.5f);
        var focalX = focalY / MathF.Max(0.35f, aspect);

        var rx = right.X * focalX;
        var ry = right.Y * focalX;
        var rz = right.Z * focalX;
        var rw = -Vector3.Dot(eye, right) * focalX;

        var dx = -down.X * focalY;
        var dy = -down.Y * focalY;
        var dz = -down.Z * focalY;
        var dw = Vector3.Dot(eye, down) * focalY;

        var a = (farPlane + nearPlane) / (farPlane - nearPlane);
        var b = -(2f * farPlane * nearPlane) / (farPlane - nearPlane);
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

    /// <summary>计算 3D 世界坐标点相对当前对焦平面的弥散圆模糊强度 (0..1)。</summary>
    public static float ComputeDefocus(in Camera3DFrame cam, Vector3 worldPos, float sharpBand = 120f, float falloffRange = 420f)
    {
        var depth = Vector3.Dot(worldPos - cam.Eye, cam.Forward);
        var delta = MathF.Abs(depth - cam.FocusDistance);
        return Math.Clamp((delta - sharpBand) / MathF.Max(1f, falloffRange), 0f, 1f);
    }
}
