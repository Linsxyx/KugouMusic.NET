using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using AvaloniaSilkEffects.Gpu;

// 公共硬件实例化 3D 几何渲染器：通过 glDrawArraysInstanced + GPU 端四元数旋转，单次 DrawCall 渲染数千片 3D 碎片/粒子/色块

namespace AvaloniaSilkEffects.Engine;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct Instance3D(
    Vector3 Position,
    Vector2 Scale,
    Vector4 RotationQuat,
    Vector4 Color);

/// <summary>
/// 基于 OpenGL 3.3 硬件实例化（<c>glDrawArraysInstanced</c>）的 3D 几何批处理器，
/// 供任意原生 OpenGL 主题零开销绘制大量 3D 旋转碎片、粒子、速度条与音频柱。
/// </summary>
internal sealed class InstancedPrimitives3D : IDisposable
{
    private const string InstancedVertexShader = """
        #version 330 core
        layout (location = 0) in vec2 aLocalPos;
        layout (location = 1) in vec3 aInstPos;
        layout (location = 2) in vec2 aInstScale;
        layout (location = 3) in vec4 aInstQuat;
        layout (location = 4) in vec4 aInstColor;
        uniform mat4 uViewProj;
        out vec4 vColor;

        vec3 rotateByQuat(vec3 v, vec4 q) {
            vec3 t = 2.0 * cross(q.xyz, v);
            return v + q.w * t + cross(q.xyz, t);
        }

        void main() {
            vec3 local = vec3(aLocalPos * aInstScale, 0.0);
            vec3 world = aInstPos + rotateByQuat(local, aInstQuat);
            gl_Position = uViewProj * vec4(world, 1.0);
            vColor = aInstColor;
        }
        """;

    private const string InstancedFragmentShader = """
        #version 330 core
        in vec4 vColor;
        out vec4 finalColor;
        void main() {
            finalColor = vColor;
        }
        """;

    private static readonly GpuVertexLayout MeshLayout = new(2 * sizeof(float),
        new GpuVertexAttribute(0, 2, 0, Divisor: 0));

    private static readonly GpuVertexLayout InstanceLayout = GpuVertexLayout.For<Instance3D>(
        new GpuVertexAttribute(1, 3, 0, Divisor: 1),
        new GpuVertexAttribute(2, 2, 3 * sizeof(float), Divisor: 1),
        new GpuVertexAttribute(3, 4, 5 * sizeof(float), Divisor: 1),
        new GpuVertexAttribute(4, 4, 9 * sizeof(float), Divisor: 1));

    private readonly GpuDevice _gpu;
    private readonly GpuShader _shader;
    private readonly GpuBuffer _triangleMesh;
    private readonly GpuBuffer _quadMesh;
    private readonly List<Instance3D> _triangles = new(256);
    private readonly List<Instance3D> _quads = new(256);
    private bool _disposed;

    public InstancedPrimitives3D(GpuDevice gpu)
    {
        _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
        _shader = gpu.CreateShader(InstancedVertexShader, InstancedFragmentShader, "engine-instanced-3d");

        ReadOnlySpan<Vector2> triVerts =
        [
            new(0f, -1f),
            new(0.8660254f, 0.5f),
            new(-0.8660254f, 0.5f),
        ];
        _triangleMesh = gpu.CreateBuffer(triVerts);

        ReadOnlySpan<Vector2> quadVerts =
        [
            new(-0.5f, -0.5f),
            new(0.5f, -0.5f),
            new(0.5f, 0.5f),
            new(-0.5f, -0.5f),
            new(0.5f, 0.5f),
            new(-0.5f, 0.5f),
        ];
        _quadMesh = gpu.CreateBuffer(quadVerts);
    }

    public int QueuedTriangles => _triangles.Count;
    public int QueuedQuads => _quads.Count;

    public void Clear()
    {
        _triangles.Clear();
        _quads.Clear();
    }

    public void AddTriangle(Vector3 position, float radius, Quaternion rotation, EffectColor color)
    {
        var q = Quaternion.Normalize(rotation);
        _triangles.Add(new Instance3D(
            position,
            new Vector2(radius, radius),
            new Vector4(q.X, q.Y, q.Z, q.W),
            color.Premultiplied().ToVector4()));
    }

    public void AddQuad(Vector3 position, Vector2 size, Quaternion rotation, EffectColor color)
    {
        var q = Quaternion.Normalize(rotation);
        _quads.Add(new Instance3D(
            position,
            size,
            new Vector4(q.X, q.Y, q.Z, q.W),
            color.Premultiplied().ToVector4()));
    }

    /// <summary>单次实例化提交所有排队三角形与矩形片（最多 2 次 DrawCall）。</summary>
    public int Flush(in Matrix4x4 viewProj)
    {
        if (_disposed) return 0;
        var drawCalls = 0;
        _gpu.SetBlend(GpuBlend.Alpha);
        _shader.SetMatrixTransposed("uViewProj", viewProj);

        if (_triangles.Count > 0)
        {
            _gpu.DrawInstanced(_shader, MeshLayout, _triangleMesh, 3, InstanceLayout, CollectionsMarshal.AsSpan(_triangles));
            _triangles.Clear();
            drawCalls++;
        }

        if (_quads.Count > 0)
        {
            _gpu.DrawInstanced(_shader, MeshLayout, _quadMesh, 6, InstanceLayout, CollectionsMarshal.AsSpan(_quads));
            _quads.Clear();
            drawCalls++;
        }

        return drawCalls;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _triangles.Clear();
        _quads.Clear();
        _triangleMesh.Dispose();
        _quadMesh.Dispose();
        _shader.Dispose();
    }
}
