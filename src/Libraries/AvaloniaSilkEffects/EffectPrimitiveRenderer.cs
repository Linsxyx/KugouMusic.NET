using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using AvaloniaSilkEffects.Gpu;

namespace AvaloniaSilkEffects;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct EffectVertex(Vector2 Position, Vector2 Uv, Vector4 Color, float Blur = 0);

public sealed class EffectPrimitiveRenderer : IDisposable
{
    private const string VertexShader = """
        #version 330 core
        layout (location = 0) in vec2 aPosition;
        layout (location = 1) in vec2 aUv;
        layout (location = 2) in vec4 aColor;
        layout (location = 3) in float aBlur;
        uniform vec2 uViewport;
        out vec2 vUv;
        out vec4 vColor;
        out float vBlur;
        void main() {
            vec2 clip = vec2(aPosition.x * 2.0 / uViewport.x - 1.0,
                             1.0 - aPosition.y * 2.0 / uViewport.y);
            gl_Position = vec4(clip, 0.0, 1.0);
            vUv = aUv;
            vColor = aColor;
            vBlur = aBlur;
        }
        """;

    private const string FragmentShader = """
        #version 330 core
        in vec2 vUv;
        in vec4 vColor;
        in float vBlur;
        uniform sampler2D uTexture;
        out vec4 finalColor;
        void main() {
            if (vBlur < 0.35) {
                finalColor = texture(uTexture, vUv) * vColor;
                return;
            }
            // Defocus: a golden-angle disc of taps read from a mip level that
            // already integrates the gaps between them, so large radii stay smooth.
            vec2 texel = 1.0 / vec2(textureSize(uTexture, 0));
            float lod = max(0.0, log2(vBlur) - 1.5);
            vec4 sum = textureLod(uTexture, vUv, lod);
            float weight = 1.0;
            for (int i = 0; i < 16; i++) {
                float f = (float(i) + 0.5) / 16.0;
                float angle = float(i) * 2.39996323;
                vec2 offset = vec2(cos(angle), sin(angle)) * sqrt(f) * vBlur;
                float w = 1.0 - f * 0.55;
                vec2 uv = vUv + offset * texel;
                // Outside the quad is transparent; clamping would smear the
                // border texels into a visible box around the glyph.
                float inside = step(0.0, uv.x) * step(uv.x, 1.0) * step(0.0, uv.y) * step(uv.y, 1.0);
                sum += textureLod(uTexture, uv, lod) * (w * inside);
                weight += w;
            }
            finalColor = sum / weight * vColor;
        }
        """;

    private const string StaticPolylineVertexShader = """
        #version 330 core
        layout (location = 0) in vec2 aBasePosition;
        layout (location = 1) in vec2 aMiterVector;
        layout (location = 2) in vec4 aColor;
        uniform vec2 uViewport;
        uniform vec4 uBasis;
        uniform vec2 uTranslation;
        uniform float uHalfWidth;
        uniform float uAlpha;
        uniform vec4 uTint;
        uniform int uUsePointColors;
        out vec4 vColor;
        void main() {
            vec2 colX = uBasis.xy;
            vec2 colY = uBasis.zw;
            vec2 center = aBasePosition.x * colX + aBasePosition.y * colY + uTranslation;
            float basisScale = max(length(colX), 1e-6);
            vec2 miterDir = (aMiterVector.x * colX + aMiterVector.y * colY) / basisScale;
            vec2 pos = center + miterDir * uHalfWidth;
            vec2 clip = vec2(pos.x * 2.0 / uViewport.x - 1.0,
                             1.0 - pos.y * 2.0 / uViewport.y);
            gl_Position = vec4(clip, 0.0, 1.0);
            vec4 baseColor = uUsePointColors != 0 ? aColor : uTint;
            float a = clamp(baseColor.a * uAlpha, 0.0, 1.0);
            vColor = vec4(baseColor.rgb * a, a);
        }
        """;

    private const string StaticPolylineFragmentShader = """
        #version 330 core
        in vec4 vColor;
        out vec4 finalColor;
        void main() {
            finalColor = vColor;
        }
        """;

    internal static readonly GpuVertexLayout Layout = GpuVertexLayout.For<EffectVertex>(
        new GpuVertexAttribute(0, 2, 0),
        new GpuVertexAttribute(1, 2, 2 * sizeof(float)),
        new GpuVertexAttribute(2, 4, 4 * sizeof(float)),
        new GpuVertexAttribute(3, 1, 8 * sizeof(float)));

    private readonly GpuDevice _device;
    private readonly GpuShader _shader;
    private GpuShader? _staticPolylineShader;
    private readonly GpuTexture _whiteTexture;
    private readonly List<EffectVertex> _vertices = new(2048);
    private GpuTexture _activeTexture;
    private EffectBlendMode _activeBlend;
    private Vector2 _viewport;

    internal int FrameDrawCalls { get; private set; }
    internal int FrameFlushes { get; private set; }
    internal long FrameUploadedBytes { get; private set; }

    internal void RecordExternalDrawCalls(int count) => FrameDrawCalls += count;

    internal EffectPrimitiveRenderer(GpuDevice device)
    {
        _device = device;
        _shader = device.CreateShader(VertexShader, FragmentShader, "effects-2d");
        _whiteTexture = device.CreateTexture(1, 1, [255, 255, 255, 255], GpuFilter.Nearest);
        _activeTexture = _whiteTexture;
        device.Resources.Texture(_whiteTexture.Id, 4);
    }

    internal void Begin(int width, int height)
    {
        _viewport = new Vector2(width, height);
        _activeTexture = _whiteTexture;
        _activeBlend = EffectBlendMode.Alpha;
        _vertices.Clear();
        FrameDrawCalls = 0;
        FrameFlushes = 0;
        FrameUploadedBytes = 0;
    }

    internal Vector2 Viewport => _viewport;

    /// <summary>Flushes pending geometry and retargets the pixel space, e.g. to an offscreen group.</summary>
    internal void SetViewport(Vector2 viewport)
    {
        Flush();
        _viewport = viewport;
    }

    public void DrawShape(ShapeNode shape)
    {
        var color = WithAlpha(shape.Color, shape.WorldAlpha);
        switch (shape.Shape)
        {
            case EffectShapeKind.Rectangle:
                DrawQuad(shape.WorldTransform, shape.Size, color, shape.BlendMode, _whiteTexture);
                break;
            case EffectShapeKind.Ellipse:
                DrawEllipse(shape.WorldTransform, shape.Size, color, shape.BlendMode);
                break;
            case EffectShapeKind.Line:
                DrawLine(shape.WorldTransform, Vector2.Zero, shape.Size, shape.StrokeWidth, color, shape.BlendMode);
                break;
        }
    }

    /// <summary>
    /// Draws a shape slice from a retained <see cref="EffectPolylineMesh"/> with zero per-frame CPU tessellation
    /// or dynamic vertex uploads. Intended for rigid similarity transforms (translation, rotation, uniform scale).
    /// </summary>
    public void DrawStaticPolyline(
        EffectPolylineMesh mesh,
        int shapeIndex,
        Matrix3x2 transform,
        float strokeWidth,
        float alpha,
        EffectColor? tintOverride = null,
        EffectBlendMode blendMode = EffectBlendMode.Alpha)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (mesh.IsDisposed || mesh.Buffer is not { } buffer || (uint)shapeIndex >= (uint)mesh.ShapeCount)
            return;

        var clampedAlpha = Math.Clamp(alpha, 0f, 1f);
        if (clampedAlpha <= 0f)
            return;

        var slice = mesh.Slices[shapeIndex];
        if (slice.VertexCount <= 0)
            return;

        if (_vertices.Count > 0)
            Flush();

        _staticPolylineShader ??= _device.CreateShader(
            StaticPolylineVertexShader,
            StaticPolylineFragmentShader,
            "effects-static-polyline");

        var usePointColors = slice.HasPointColors && tintOverride is null;
        var tint = tintOverride ?? EffectColor.White;
        _staticPolylineShader.Set("uViewport", _viewport.X, _viewport.Y);
        _staticPolylineShader.Set("uBasis", transform.M11, transform.M12, transform.M21, transform.M22);
        _staticPolylineShader.Set("uTranslation", transform.M31, transform.M32);
        _staticPolylineShader.Set("uHalfWidth", MathF.Max(0.01f, strokeWidth * 0.5f));
        _staticPolylineShader.Set("uAlpha", clampedAlpha);
        _staticPolylineShader.Set("uTint", tint);
        _staticPolylineShader.Set("uUsePointColors", usePointColors ? 1 : 0);

        _device.SetBlend(ToGpu(blendMode));
        _device.Draw(_staticPolylineShader, EffectPolylineMesh.Layout, buffer, slice.FirstVertex, slice.VertexCount);
        FrameDrawCalls++;
    }

    public void DrawPolyline(PolylineNode polyline)
    {
        var start = Math.Clamp(polyline.StartPointIndex, 0, polyline.Points.Count - 2);
        var end = Math.Clamp(polyline.EndPointIndex, start + 1, polyline.Points.Count - 1);
        var pointCount = end - start + 1;
        if (pointCount < 2)
            return;

        Select(_whiteTexture, polyline.BlendMode);
        var positions = ArrayPool<Vector2>.Shared.Rent(pointCount);
        var normals = ArrayPool<Vector2>.Shared.Rent(pointCount - 1);
        var left = ArrayPool<Vector2>.Shared.Rent(pointCount);
        var right = ArrayPool<Vector2>.Shared.Rent(pointCount);
        var colors = ArrayPool<Vector4>.Shared.Rent(pointCount);
        try
        {
            for (var index = 0; index < pointCount; index++)
                positions[index] = Vector2.Transform(polyline.Points[start + index], polyline.WorldTransform);
            if (polyline.StartPositionOverride is { } first)
                positions[0] = Vector2.Transform(first, polyline.WorldTransform);
            if (polyline.EndPositionOverride is { } last)
                positions[pointCount - 1] = Vector2.Transform(last, polyline.WorldTransform);
            for (var index = 0; index < pointCount - 1; index++)
            {
                var delta = positions[index + 1] - positions[index];
                normals[index] = delta.LengthSquared() <= float.Epsilon
                    ? (index > 0 ? normals[index - 1] : Vector2.UnitY)
                    : Vector2.Normalize(new Vector2(-delta.Y, delta.X));
            }

            for (var index = 0; index < pointCount; index++)
            {
                var progress = index / (float)(pointCount - 1);
                var halfWidth = MathF.Max(0.01f, Lerp(polyline.TailWidth, polyline.HeadWidth, progress) * 0.5f);
                Vector2 join;
                float miterLength;
                if (index == 0)
                {
                    join = normals[0];
                    miterLength = halfWidth;
                }
                else if (index == pointCount - 1)
                {
                    join = normals[pointCount - 2];
                    miterLength = halfWidth;
                }
                else
                {
                    var sum = normals[index - 1] + normals[index];
                    join = sum.LengthSquared() <= 0.000001f ? normals[index] : Vector2.Normalize(sum);
                    var denominator = MathF.Abs(Vector2.Dot(join, normals[index]));
                    miterLength = MathF.Min(halfWidth / MathF.Max(0.2f, denominator), halfWidth * 2.5f);
                }
                left[index] = positions[index] - join * miterLength;
                right[index] = positions[index] + join * miterLength;
                var color = polyline.PointColors is { } pointColors && start + index < pointColors.Count
                    ? pointColors[start + index]
                    : polyline.Color;
                var alpha = color.A * polyline.WorldAlpha * Lerp(polyline.TailAlpha, polyline.HeadAlpha, progress);
                colors[index] = (color with { A = Math.Clamp(alpha, 0, 1) }).Premultiplied().ToVector4();
            }

            for (var index = 0; index < pointCount - 1; index++)
            {
                AddTriangle(left[index], left[index + 1], right[index + 1], colors[index], colors[index + 1], colors[index + 1]);
                AddTriangle(left[index], right[index + 1], right[index], colors[index], colors[index + 1], colors[index]);
            }
        }
        finally
        {
            ArrayPool<Vector2>.Shared.Return(positions);
            ArrayPool<Vector2>.Shared.Return(normals);
            ArrayPool<Vector2>.Shared.Return(left);
            ArrayPool<Vector2>.Shared.Return(right);
            ArrayPool<Vector4>.Shared.Return(colors);
        }
    }

    public void DrawPolygon(PolygonNode polygon)
    {
        Select(_whiteTexture, polygon.BlendMode);
        var color = WithAlpha(polygon.Color, polygon.WorldAlpha).Premultiplied().ToVector4();
        var transform = polygon.WorldTransform;
        var indices = polygon.TriangleIndices;
        for (var index = 0; index < indices.Length; index += 3)
            AddTriangle(
                Vector2.Transform(polygon.Points[indices[index]], transform),
                Vector2.Transform(polygon.Points[indices[index + 1]], transform),
                Vector2.Transform(polygon.Points[indices[index + 2]], transform),
                color);
    }

    public void DrawSprite(SpriteNode sprite)
    {
        var anchor = sprite.Texture!.LogicalSize * sprite.Anchor;
        var transform = Matrix3x2.CreateTranslation(-anchor) * sprite.WorldTransform;
        DrawTexture(
            sprite.Texture!,
            transform,
            sprite.Size == Vector2.Zero ? sprite.Texture!.LogicalSize : sprite.Size,
            sprite.WorldAlpha,
            sprite.BlendMode,
            sprite.Tint,
            sprite.Blur);
    }

    public void DrawTexture(
        EffectTexture texture,
        Matrix3x2 transform,
        Vector2 size,
        float alpha = 1,
        EffectBlendMode blendMode = EffectBlendMode.Alpha,
        EffectColor? tint = null,
        float blur = 0) =>
        DrawQuad(transform, size, WithAlpha(tint ?? EffectColor.White, alpha), blendMode, texture.Gpu,
            BlurInTexels(texture, size, blur));

    // Blur is authored in the node's local units; the shader samples in texels of
    // the (possibly higher-resolution) raster, so convert by the texel density.
    private static float BlurInTexels(EffectTexture texture, Vector2 size, float blur) =>
        blur <= 0 || size.X <= 0 ? 0 : MathF.Min(blur * texture.Width / size.X, 64);

    public void DrawRectangle(
        Matrix3x2 transform,
        Vector2 size,
        EffectColor color,
        EffectBlendMode blendMode = EffectBlendMode.Alpha) =>
        DrawQuad(transform, size, color, blendMode, _whiteTexture);

    /// <summary>Draws the sub-rectangle <paramref name="uv"/> (u0, v0, u1, v1) of a texture as a quad of <paramref name="size"/>.</summary>
    public void DrawTextureRegion(EffectTexture texture, Matrix3x2 transform, Vector2 size, Vector4 uv,
        float alpha = 1, EffectColor? tint = null, EffectBlendMode blendMode = EffectBlendMode.Alpha)
    {
        Select(texture.Gpu, blendMode);
        var color = WithAlpha(tint ?? EffectColor.White, alpha).Premultiplied().ToVector4();
        var a = Vector2.Transform(Vector2.Zero, transform);
        var b = Vector2.Transform(new Vector2(size.X, 0), transform);
        var c = Vector2.Transform(size, transform);
        var d = Vector2.Transform(new Vector2(0, size.Y), transform);
        _vertices.Add(new EffectVertex(a, new Vector2(uv.X, uv.Y), color));
        _vertices.Add(new EffectVertex(b, new Vector2(uv.Z, uv.Y), color));
        _vertices.Add(new EffectVertex(c, new Vector2(uv.Z, uv.W), color));
        _vertices.Add(new EffectVertex(a, new Vector2(uv.X, uv.Y), color));
        _vertices.Add(new EffectVertex(c, new Vector2(uv.Z, uv.W), color));
        _vertices.Add(new EffectVertex(d, new Vector2(uv.X, uv.W), color));
    }

    /// <summary>Draws a horizontal slice without a scissor change or batch flush.</summary>
    public void DrawTextureSlice(EffectTexture texture, Matrix3x2 transform,
        float left, float right, EffectColor tint)
    {
        var size = texture.LogicalSize;
        left = Math.Clamp(left, 0, size.X);
        right = Math.Clamp(right, left, size.X);
        if (right <= left) return;
        Select(texture.Gpu, EffectBlendMode.Alpha);
        var a = Vector2.Transform(new Vector2(left, 0), transform);
        var b = Vector2.Transform(new Vector2(right, 0), transform);
        var c = Vector2.Transform(new Vector2(right, size.Y), transform);
        var d = Vector2.Transform(new Vector2(left, size.Y), transform);
        var color = tint.Premultiplied().ToVector4();
        var u0 = left / size.X;
        var u1 = right / size.X;
        _vertices.Add(new EffectVertex(a, new Vector2(u0, 0), color));
        _vertices.Add(new EffectVertex(b, new Vector2(u1, 0), color));
        _vertices.Add(new EffectVertex(c, new Vector2(u1, 1), color));
        _vertices.Add(new EffectVertex(a, new Vector2(u0, 0), color));
        _vertices.Add(new EffectVertex(c, new Vector2(u1, 1), color));
        _vertices.Add(new EffectVertex(d, new Vector2(u0, 1), color));
    }

    public void DrawLine(
        Matrix3x2 transform,
        Vector2 start,
        Vector2 end,
        float width,
        EffectColor color,
        EffectBlendMode blendMode = EffectBlendMode.Alpha)
    {
        Select(_whiteTexture, blendMode);
        var delta = end - start;
        if (delta.LengthSquared() < float.Epsilon)
            return;
        var normal = Vector2.Normalize(new Vector2(-delta.Y, delta.X)) * (width * 0.5f);
        AddQuad(
            Vector2.Transform(start - normal, transform),
            Vector2.Transform(end - normal, transform),
            Vector2.Transform(end + normal, transform),
            Vector2.Transform(start + normal, transform),
            color.Premultiplied().ToVector4());
    }

    public void DrawEllipse(
        Matrix3x2 transform,
        Vector2 size,
        EffectColor color,
        EffectBlendMode blendMode = EffectBlendMode.Alpha,
        int segments = 48)
    {
        Select(_whiteTexture, blendMode);
        segments = Math.Clamp(segments, 12, 128);
        var center = Vector2.Transform(size * 0.5f, transform);
        var packed = color.Premultiplied().ToVector4();
        for (var i = 0; i < segments; i++)
        {
            var a0 = MathF.Tau * i / segments;
            var a1 = MathF.Tau * (i + 1) / segments;
            var p0 = Vector2.Transform(new Vector2(
                size.X * (0.5f + 0.5f * MathF.Cos(a0)),
                size.Y * (0.5f + 0.5f * MathF.Sin(a0))), transform);
            var p1 = Vector2.Transform(new Vector2(
                size.X * (0.5f + 0.5f * MathF.Cos(a1)),
                size.Y * (0.5f + 0.5f * MathF.Sin(a1))), transform);
            AddTriangle(center, p0, p1, packed);
        }
    }

    internal void Flush()
    {
        if (_vertices.Count == 0)
            return;

        _shader.Set("uViewport", _viewport.X, _viewport.Y);
        _shader.SetTexture("uTexture", _activeTexture);
        _device.SetBlend(ToGpu(_activeBlend));
        var data = CollectionsMarshal.AsSpan(_vertices);
        var uploadBytes = data.Length * Marshal.SizeOf<EffectVertex>();
        _device.Draw<EffectVertex>(_shader, Layout, data);
        FrameDrawCalls++;
        FrameFlushes++;
        FrameUploadedBytes += uploadBytes;
        _device.Resources.Uploaded(uploadBytes);
        _vertices.Clear();
    }

    internal static nuint GrowCapacity(nuint required)
    {
        nuint capacity = 64 * 1024;
        while (capacity < required)
            capacity *= 2;
        return capacity;
    }

    private void DrawQuad(Matrix3x2 transform, Vector2 size, EffectColor color, EffectBlendMode blendMode, GpuTexture texture,
        float blur = 0)
    {
        Select(texture, blendMode);
        AddQuad(
            Vector2.Transform(Vector2.Zero, transform),
            Vector2.Transform(new Vector2(size.X, 0), transform),
            Vector2.Transform(size, transform),
            Vector2.Transform(new Vector2(0, size.Y), transform),
            color.Premultiplied().ToVector4(),
            blur);
    }

    private void AddQuad(Vector2 topLeft, Vector2 topRight, Vector2 bottomRight, Vector2 bottomLeft, Vector4 color,
        float blur = 0)
    {
        _vertices.Add(new EffectVertex(topLeft, new Vector2(0, 0), color, blur));
        _vertices.Add(new EffectVertex(topRight, new Vector2(1, 0), color, blur));
        _vertices.Add(new EffectVertex(bottomRight, new Vector2(1, 1), color, blur));
        _vertices.Add(new EffectVertex(topLeft, new Vector2(0, 0), color, blur));
        _vertices.Add(new EffectVertex(bottomRight, new Vector2(1, 1), color, blur));
        _vertices.Add(new EffectVertex(bottomLeft, new Vector2(0, 1), color, blur));
    }

    private void AddTriangle(Vector2 a, Vector2 b, Vector2 c, Vector4 color)
    {
        _vertices.Add(new EffectVertex(a, Vector2.Zero, color));
        _vertices.Add(new EffectVertex(b, Vector2.Zero, color));
        _vertices.Add(new EffectVertex(c, Vector2.Zero, color));
    }

    private void AddTriangle(Vector2 a, Vector2 b, Vector2 c, Vector4 colorA, Vector4 colorB, Vector4 colorC)
    {
        _vertices.Add(new EffectVertex(a, Vector2.Zero, colorA));
        _vertices.Add(new EffectVertex(b, Vector2.Zero, colorB));
        _vertices.Add(new EffectVertex(c, Vector2.Zero, colorC));
    }

    private static float Lerp(float start, float end, float progress) => start + (end - start) * progress;

    private void Select(GpuTexture texture, EffectBlendMode blendMode)
    {
        if (_vertices.Count > 0 && (!ReferenceEquals(_activeTexture, texture) || _activeBlend != blendMode))
            Flush();
        _activeTexture = texture;
        _activeBlend = blendMode;
    }

    internal static GpuBlend ToGpu(EffectBlendMode mode) => mode switch
    {
        EffectBlendMode.Additive => GpuBlend.Additive,
        EffectBlendMode.Screen => GpuBlend.Screen,
        EffectBlendMode.Multiply => GpuBlend.Multiply,
        _ => GpuBlend.Alpha,
    };

    private static EffectColor WithAlpha(EffectColor color, float alpha) =>
        color with { A = color.A * Math.Clamp(alpha, 0, 1) };

    public void Dispose()
    {
        _staticPolylineShader?.Dispose();
        _staticPolylineShader = null;
        _shader.Dispose();
        _whiteTexture.Dispose();
        _device.Resources.ReleaseTexture(_whiteTexture.Id);
    }
}
