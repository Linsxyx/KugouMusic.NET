using System.Numerics;
using System.Runtime.InteropServices;
using AvaloniaSilkEffects.Gpu;

namespace AvaloniaSilkEffects;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct PolylineMeshVertex(
    Vector2 BasePosition,
    Vector2 MiterVector,
    Vector4 Color);

internal readonly record struct PolylineMeshSlice(
    int FirstVertex,
    int VertexCount,
    bool HasPointColors);

/// <summary>
/// Builds a retained static GPU polyline mesh (<see cref="EffectPolylineMesh"/>) containing one or more
/// rigid local-space polylines packed into a single immutable vertex buffer.
/// </summary>
public sealed class EffectPolylineMeshBuilder
{
    private readonly List<PolylineMeshVertex> _vertices = [];
    private readonly List<PolylineMeshSlice> _slices = [];

    /// <summary>
    /// Appends a local-space polyline with precomputed unit miter vectors and optional per-vertex colors.
    /// Returns the shape index used with <see cref="EffectPrimitiveRenderer.DrawStaticPolyline"/>.
    /// </summary>
    public int AddPolyline(IReadOnlyList<Vector2> points, IReadOnlyList<EffectColor>? pointColors = null)
    {
        ArgumentNullException.ThrowIfNull(points);
        var shapeIndex = _slices.Count;
        var pointCount = points.Count;
        if (pointCount < 2)
        {
            _slices.Add(new PolylineMeshSlice(_vertices.Count, 0, false));
            return shapeIndex;
        }

        var hasPointColors = pointColors is not null && pointColors.Count >= pointCount;
        var normals = new Vector2[pointCount - 1];
        for (var i = 0; i < pointCount - 1; i++)
        {
            var delta = points[i + 1] - points[i];
            normals[i] = delta.LengthSquared() <= float.Epsilon
                ? (i > 0 ? normals[i - 1] : Vector2.UnitY)
                : Vector2.Normalize(new Vector2(-delta.Y, delta.X));
        }

        var miters = new Vector2[pointCount];
        for (var i = 0; i < pointCount; i++)
        {
            if (i == 0)
            {
                miters[i] = normals[0];
            }
            else if (i == pointCount - 1)
            {
                miters[i] = normals[pointCount - 2];
            }
            else
            {
                var sum = normals[i - 1] + normals[i];
                var join = sum.LengthSquared() <= 0.000001f ? normals[i] : Vector2.Normalize(sum);
                var denominator = MathF.Abs(Vector2.Dot(join, normals[i]));
                var miterScale = MathF.Min(1f / MathF.Max(0.2f, denominator), 2.5f);
                miters[i] = join * miterScale;
            }
        }

        var firstVertex = _vertices.Count;
        var segmentCount = pointCount - 1;
        if (_vertices.Capacity < firstVertex + segmentCount * 6)
            _vertices.Capacity = Math.Max(_vertices.Capacity * 2, firstVertex + segmentCount * 6);

        for (var i = 0; i < segmentCount; i++)
        {
            var p0 = points[i];
            var p1 = points[i + 1];
            var m0 = miters[i];
            var m1 = miters[i + 1];
            var c0 = hasPointColors ? pointColors![i].ToVector4() : Vector4.One;
            var c1 = hasPointColors ? pointColors![i + 1].ToVector4() : Vector4.One;

            var l0 = new PolylineMeshVertex(p0, -m0, c0);
            var r0 = new PolylineMeshVertex(p0, m0, c0);
            var l1 = new PolylineMeshVertex(p1, -m1, c1);
            var r1 = new PolylineMeshVertex(p1, m1, c1);

            _vertices.Add(l0);
            _vertices.Add(l1);
            _vertices.Add(r1);
            _vertices.Add(l0);
            _vertices.Add(r1);
            _vertices.Add(r0);
        }

        _slices.Add(new PolylineMeshSlice(firstVertex, segmentCount * 6, hasPointColors));
        return shapeIndex;
    }

    public EffectPolylineMesh Build(EffectDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var buffer = _vertices.Count > 0
            ? device.Gpu.CreateBuffer<PolylineMeshVertex>(CollectionsMarshal.AsSpan(_vertices))
            : null;
        return new EffectPolylineMesh(buffer, [.. _slices]);
    }
}

/// <summary>
/// GPU-resident static polyline mesh. Rendered via <see cref="EffectPrimitiveRenderer.DrawStaticPolyline"/>
/// with zero per-frame CPU tessellation or dynamic vertex uploads.
/// </summary>
public sealed class EffectPolylineMesh : IDisposable
{
    internal static readonly GpuVertexLayout Layout = GpuVertexLayout.For<PolylineMeshVertex>(
        new GpuVertexAttribute(0, 2, 0),
        new GpuVertexAttribute(1, 2, 2 * sizeof(float)),
        new GpuVertexAttribute(2, 4, 4 * sizeof(float)));

    private GpuBuffer? _buffer;
    private readonly PolylineMeshSlice[] _slices;
    private bool _disposed;

    internal EffectPolylineMesh(GpuBuffer? buffer, PolylineMeshSlice[] slices)
    {
        _buffer = buffer;
        _slices = slices;
    }

    internal GpuBuffer? Buffer => _buffer;
    internal ReadOnlySpan<PolylineMeshSlice> Slices => _slices;

    public int ShapeCount => _slices.Length;
    public long BufferBytes => _buffer?.Size ?? 0;
    public bool IsDisposed => _disposed;

    /// <summary>Marks GPU storage lost when the owning GL context was abandoned without deinit.</summary>
    public void Abandon()
    {
        if (_disposed) return;
        _disposed = true;
        _buffer?.Abandon();
        _buffer = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _buffer?.Dispose();
        _buffer = null;
    }
}
