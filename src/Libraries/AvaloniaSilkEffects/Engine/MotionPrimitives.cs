using System;
using System.Numerics;
using System.Runtime.CompilerServices;

// 公共 AE 级动效原语库：提供统一缓动曲线、2D 向量旋转与可组合字形进出场动力学姿态计算

namespace AvaloniaSilkEffects.Engine;

/// <summary>
/// 公共动效曲线与向量工具，供所有原生 OpenGL 动效主题复用。
/// </summary>
public static class MotionPrimitives
{
    /// <summary>AE 黄金液态长减速曲线（起势干脆、落点极丝滑：CubicBezier(0.16, 1, 0.30, 1)）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float LiquidOut(double t) =>
        (float)EffectEasing.CubicBezier(0.16, 1.0, 0.30, 1.0, Math.Clamp(t, 0.0, 1.0));

    /// <summary>两端柔顺起止曲线（CubicBezier(0.45, 0, 0.25, 1)），适合拉帘与斜切幕布。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SilkInOut(double t) =>
        (float)EffectEasing.CubicBezier(0.45, 0.0, 0.25, 1.0, Math.Clamp(t, 0.0, 1.0));

    /// <summary>高速甩镜刹停曲线（ExpoOut）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SnappyWhip(double t) =>
        (float)EffectEasing.ExpoOut(Math.Clamp(t, 0.0, 1.0));

    /// <summary>轻微弹性回弹曲线，适合卡片与几何饰件落地。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ElasticPop(double t, double overshoot = 1.65) =>
        (float)EffectEasing.SoftBack(Math.Clamp(t, 0.0, 1.0), overshoot);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 Rotate2D(Vector2 v, float angleRadians)
    {
        var c = MathF.Cos(angleRadians);
        var s = MathF.Sin(angleRadians);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EffectColor WithAlpha(EffectColor color, float alpha) =>
        color with { A = Math.Clamp(alpha, 0f, 1f) };
}
