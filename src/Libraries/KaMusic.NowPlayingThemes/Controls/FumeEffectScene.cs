using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using Avalonia;
using AvaloniaSilkEffects;
using SkiaSharp;

namespace KugouAvaloniaPlayer.Controls;

// Fume rendering adapter. Layout/timing data is published on the UI thread;
// texture creation, reuse and release happen only in the Silk GL callbacks.
internal sealed class FumeEffectScene : EffectScene
{
    private const int MaxSharpRowExtent = 2048;
    private const int MaxGlowRowExtent = 1024;
    private const float CanonicalSparkSize = 96f;
    private const float CanonicalSparkPadding = 18f;
    private const float CanonicalSparkStroke = 1.25f;

    private sealed record Presentation(Rect Bounds, FumeFrame Frame);

    private readonly record struct VisibleShape(
        int Index,
        FumeBackgroundShape Shape,
        Matrix3x2 WorldTransform,
        float Alpha,
        EffectColor Color,
        float StrokeScale);

    private Presentation? _pending;
    private FumeArticleLayout? _article;
    private EffectPolylineMesh? _geometryMesh;
    private int _geometryShapeCount;
    private readonly Dictionary<FumeRenderLine, RowTexture> _rows = new();
    private readonly List<VisibleShape> _visibleShapes = new(32);
    private EffectTexture? _sparkGlow;
    private double _scaling = 1;
    private float _sharpRasterScale = 1.25f;
    private float _glowRasterScale = 0.75f;
    private float _sparkRasterScale = 1f;
    private int _frameCreatedRows;

    public bool EnableTextPrewarm { get; set; } = true;
    internal int CachedRowTextureCount => _rows.Count;
    internal long GeometryBufferBytes => _geometryMesh?.BufferBytes ?? 0;

    public void Publish(Rect bounds, FumeFrame frame) =>
        Volatile.Write(ref _pending, new Presentation(bounds, frame));
    public void Clear() => Volatile.Write(ref _pending, null);

    public override void Initialize(EffectDevice device)
    {
        // The old context may have been lost without a deinit callback.
        _geometryMesh?.Abandon();
        _geometryMesh = null;
        _geometryShapeCount = 0;
        _rows.Clear();
        _sparkGlow = null;
        _article = null;
        base.Initialize(device);
    }

    public override void Resize(PixelSize size, double renderScaling)
    {
        _scaling = renderScaling > 0 ? renderScaling : 1;
        var sharpScale = (float)Math.Clamp(_scaling * 1.25, 1.0, 2.5);
        var glowScale = (float)Math.Clamp(_scaling * 0.65, 0.75, 1.25);
        var sparkScale = (float)Math.Clamp(_scaling * 0.75, 1.0, 1.5);
        if (MathF.Abs(_sharpRasterScale - sharpScale) > 0.001f ||
            MathF.Abs(_glowRasterScale - glowScale) > 0.001f ||
            MathF.Abs(_sparkRasterScale - sparkScale) > 0.001f)
        {
            ReleaseTextures();
            _sharpRasterScale = sharpScale;
            _glowRasterScale = glowScale;
            _sparkRasterScale = sparkScale;
        }
    }

    public override void Render(EffectRenderContext context)
    {
        var presentation = Volatile.Read(ref _pending);
        if (presentation == null)
        {
            DisposeGpuResources();
            return;
        }

        var frameStart = Stopwatch.GetTimestamp();
        _frameCreatedRows = 0;
        var frame = presentation.Frame;
        if (!ReferenceEquals(_article, frame.Article) ||
            _geometryShapeCount != frame.BackgroundShapes.Count ||
            (_geometryMesh is null && frame.BackgroundShapes.Count > 0))
        {
            ReleaseRows();
            _geometryMesh?.Dispose();
            _geometryMesh = null;
            _article = frame.Article;
            _geometryShapeCount = frame.BackgroundShapes.Count;
            if (_geometryShapeCount > 0)
            {
                var builder = new EffectPolylineMeshBuilder();
                foreach (var shape in frame.BackgroundShapes)
                {
                    var node = BuildGeometry(shape);
                    builder.AddPolyline(node.Points, node.PointColors);
                }
                _geometryMesh = builder.Build(Device);
            }
        }

        new FumeGpuRenderer(presentation.Bounds, frame, this, context).Draw();

        if (EnableTextPrewarm && _frameCreatedRows == 0)
            PrewarmUpcomingRows(frame, frameStart);
    }

    public override void DisposeGpuResources()
    {
        ReleaseTextures();
        _geometryMesh?.Dispose();
        _geometryMesh = null;
        _geometryShapeCount = 0;
        _article = null;
    }

    private void ReleaseTextures()
    {
        ReleaseRows();
        if (_sparkGlow is not null)
        {
            Device.Textures.Release(_sparkGlow);
            _sparkGlow = null;
        }
    }

    private void ReleaseRows()
    {
        foreach (var row in _rows.Values)
        {
            if (row.Sharp != null) Device.Textures.Release(row.Sharp);
            if (row.Glow != null) Device.Textures.Release(row.Glow);
        }
        _rows.Clear();
    }

    private sealed class RowTexture
    {
        public EffectTexture? Sharp;
        public EffectTexture? Glow;
        public float SharpPadding;
        public float GlowPadding;
        public float Sigma;
    }

    private static float CapRasterScale(float requestedScale, Vector2 logicalSize, int maxExtent, float minScale)
    {
        var maxDim = MathF.Max(logicalSize.X, logicalSize.Y);
        if (maxDim <= 0f)
            return requestedScale;
        if (maxDim * requestedScale <= maxExtent)
            return requestedScale;
        return MathF.Max(minScale, (maxExtent - 0.5f) / maxDim);
    }

    private RowTexture GetRow(FumeArticleBlock block, FumeRenderLine line, bool glow)
    {
        if (!_rows.TryGetValue(line, out var row))
            _rows.Add(line, row = new RowTexture());
        var texture = glow ? row.Glow : row.Sharp;
        if (texture != null && !texture.IsDisposed)
        {
            Device.Textures.Touch(texture);
            return row;
        }

        // Fixed masks: time, color and opacity never enter the texture cache key.
        float padding;
        float scale;
        float sigma = 0f;
        if (glow)
        {
            sigma = (float)(3 + block.FontSize * 0.12);
            padding = MathF.Ceiling(sigma * 3f + (float)block.FontSize * 0.2f);
            row.Sigma = sigma;
            row.GlowPadding = padding;
        }
        else
        {
            padding = MathF.Ceiling(MathF.Max(4f, (float)block.FontSize * 0.2f));
            row.SharpPadding = padding;
        }

        var size = new Vector2((float)line.Width + 2f * padding,
            (float)block.LineHeight + 2f * padding);
        scale = glow
            ? CapRasterScale(_glowRasterScale, size, MaxGlowRowExtent, minScale: 0.25f)
            : CapRasterScale(_sharpRasterScale, size, MaxSharpRowExtent, minScale: 0.5f);

        var key = FormattableString.Invariant(
            $"fume-row-v2:{block.TypefaceFamily.Length}:{block.TypefaceFamily}:{block.IsHero}:{block.FontSize:R}:{block.LineHeight:R}:{glow}:{line.Text}");
        texture = Device.Textures.GetOrCreateVector(key, size, scale, canvas =>
        {
            var face = EffectTextMetrics.GetTypeface(block.TypefaceFamily, block.IsHero ? 600 : 400, line.Text);
            using var font = new SKFont(face, (float)block.FontSize)
            {
                Edging = SKFontEdging.Antialias,
                Subpixel = true,
            };
            using var paint = new SKPaint { IsAntialias = true, Color = SKColors.White };
            using var blur = glow ? SKMaskFilter.CreateBlur(SKBlurStyle.Normal, sigma) : null;
            paint.MaskFilter = blur;
            canvas.DrawText(line.Text, padding, padding + (float)(block.LineHeight * 0.78), font, paint);
        });
        _frameCreatedRows++;
        if (glow) row.Glow = texture;
        else row.Sharp = texture;
        return row;
    }

    private EffectTexture GetOrCreateSparkGlow()
    {
        if (_sparkGlow is not null && !_sparkGlow.IsDisposed)
        {
            Device.Textures.Touch(_sparkGlow);
            return _sparkGlow;
        }

        var key = FormattableString.Invariant($"fume-spark-canonical-v3:{_sparkRasterScale:R}");
        var logical = new Vector2(CanonicalSparkSize + CanonicalSparkPadding * 2f);
        _sparkGlow = Device.Textures.GetOrCreateVector(key, logical, _sparkRasterScale, canvas =>
        {
            var h = CanonicalSparkSize * 0.5f;
            var a = h * 0.26f;
            using var path = new SKPath();
            path.MoveTo(0, -h);
            path.LineTo(a, -a);
            path.LineTo(h, 0);
            path.LineTo(a, a);
            path.LineTo(0, h);
            path.LineTo(-a, a);
            path.LineTo(-h, 0);
            path.LineTo(-a, -a);
            path.Close();
            using var blur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 5f);
            using var paint = new SKPaint
            {
                IsAntialias = true,
                Color = SKColors.White,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = CanonicalSparkStroke,
                StrokeCap = SKStrokeCap.Round,
                MaskFilter = blur,
            };
            var center = h + CanonicalSparkPadding;
            canvas.Translate(center, center);
            canvas.DrawPath(path, paint);
        });
        return _sparkGlow;
    }

    private void PrewarmUpcomingRows(in FumeFrame frame, long frameStart)
    {
        if (frame.IsOverview || frame.Article.ChronologicalBlocks.Count == 0)
            return;
        if (Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds >= 3.5)
            return;
        if (Device.Textures.ResidentBytes + 8L * 1024 * 1024 >= Device.Textures.ResidentByteLimit ||
            Device.Textures.Count + 4 >= Device.Textures.ResidentTextureLimit)
            return;

        var chrono = frame.Article.ChronologicalBlocks;
        var startIdx = 0;
        if (frame.CurrentLineIndex >= 0)
        {
            for (var i = 0; i < chrono.Count; i++)
            {
                if (chrono[i].SourceLineIndex >= frame.CurrentLineIndex)
                {
                    startIdx = i;
                    break;
                }
            }
        }

        const int maxWarmRows = 2;
        var prewarmStart = Stopwatch.GetTimestamp();
        var warmed = 0;
        var endIdx = Math.Min(chrono.Count - 1, startIdx + 4);
        for (var i = startIdx; i <= endIdx && warmed < maxWarmRows; i++)
        {
            var block = chrono[i];
            for (var li = 0; li < block.RenderLines.Count && warmed < maxWarmRows; li++)
            {
                var line = block.RenderLines[li];
                if (_rows.TryGetValue(line, out var existing) &&
                    existing.Sharp is not null && !existing.Sharp.IsDisposed)
                {
                    continue;
                }

                GetRow(block, line, glow: false);
                warmed++;
                if (Stopwatch.GetElapsedTime(prewarmStart).TotalMilliseconds >= 2.0 ||
                    Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds >= 5.0)
                    return;
            }
        }
    }

    internal static PolylineNode BuildGeometry(FumeBackgroundShape shape)
    {
        var h = (float)(shape.Size * 0.5);
        Vector2[] points;
        if (shape.Kind == FumeShapeKind.Ring)
        {
            points = new Vector2[129];
            for (var i = 0; i < points.Length; i++)
            {
                var gap = Math.Clamp(shape.RingGapSize, 0.18, Math.PI * 0.6);
                var angle = (float)(shape.RingGapStart + gap + (Math.PI * 2 - gap) * i / (points.Length - 1));
                points[i] = new Vector2(MathF.Cos(angle), MathF.Sin(angle)) * h;
            }
        }
        else if (shape.Kind == FumeShapeKind.Square)
            points = [new(-h,-h), new(h,-h), new(h,h), new(-h,h), new(-h,-h)];
        else if (shape.Kind == FumeShapeKind.Spark)
        {
            var a = h * 0.26f;
            points = [new(0,-h),new(a,-a),new(h,0),new(a,a),new(0,h),new(-a,a),new(-h,0),new(-a,-a),new(0,-h)];
        }
        else
        {
            var a = h * 0.6f;
            points = [new(-a,-h),new(a,-h),new(a,-a),new(h,-a),new(h,a),new(a,a),new(a,h),
                new(-a,h),new(-a,a),new(-h,a),new(-h,-a),new(-a,-a),new(-a,-h)];
        }
        if (shape.Kind == FumeShapeKind.Spark)
            return new PolylineNode { Points = points, TailAlpha = 1, HeadAlpha = 1 };

        // Subdivide straight edges too, so the four spatial gradient stops survive rotation.
        var gradientPoints = new List<Vector2>();
        for (var i = 0; i < points.Length - 1; i++)
        {
            var steps = Math.Max(1, (int)Math.Ceiling(Vector2.Distance(points[i], points[i + 1]) / (shape.Size / 48)));
            for (var step = 0; step < steps; step++)
                gradientPoints.Add(Vector2.Lerp(points[i], points[i + 1], (float)step / steps));
        }
        gradientPoints.Add(points[^1]);
        var colors = new EffectColor[gradientPoints.Count];
        for (var i = 0; i < colors.Length; i++)
            colors[i] = GeometryColor(gradientPoints[i] / (float)shape.Size);
        return new PolylineNode { Points = gradientPoints, PointColors = colors, TailAlpha = 1, HeadAlpha = 1 };
    }

    private static EffectColor GeometryColor(Vector2 point)
    {
        var t = Math.Clamp(Vector2.Dot(point + new Vector2(0.55f, 0.28f), new Vector2(1.1f, 0.56f)) / 1.5236f, 0, 1);
        float colorMix, alpha;
        if (t < 0.28f)
        {
            var progress = t / 0.28f;
            colorMix = 0.24f * progress;
            alpha = 0.18f + (0.58f - 0.18f) * progress;
        }
        else if (t < 0.54f)
        {
            var progress = (t - 0.28f) / 0.26f;
            colorMix = 0.24f + (0.62f - 0.24f) * progress;
            alpha = 0.58f + (0.92f - 0.58f) * progress;
        }
        else
        {
            var progress = (t - 0.54f) / 0.46f;
            colorMix = 0.62f + (1 - 0.62f) * progress;
            alpha = 0.92f + (0.7f - 0.92f) * progress;
        }
        return new EffectColor((98 + (214 - 98) * colorMix) / 255,
            (126 + (169 - 126) * colorMix) / 255, (145 + (31 - 145) * colorMix) / 255, alpha);
    }

    private readonly struct FumeGpuRenderer(
        Rect bounds, FumeFrame frame, FumeEffectScene scene, EffectRenderContext context)
    {
        private static readonly EffectColor Accent = new(214 / 255f, 169 / 255f, 31 / 255f);
        private static readonly EffectColor Secondary = new(98 / 255f, 126 / 255f, 145 / 255f);

        private Matrix3x2 Camera(double x, double y, double scale) =>
            Matrix3x2.CreateTranslation((float)-x, (float)-y) *
            Matrix3x2.CreateScale((float)scale) *
            Matrix3x2.CreateTranslation((float)(bounds.Width * 0.5), (float)(bounds.Height * 0.5)) *
            Matrix3x2.CreateScale((float)scene._scaling);

        public void Draw()
        {
            DrawBackground();
            var camera = Camera(frame.CameraX, frame.CameraY, frame.CameraScale);
            foreach (var block in frame.Article.Blocks)
            {
                var left = bounds.Width * 0.5 + (block.X - frame.CameraX) * frame.CameraScale;
                var top = bounds.Height * 0.5 + (block.Y - frame.CameraY) * frame.CameraScale;
                if (left + block.Width * frame.CameraScale < -180 || left > bounds.Width + 180 ||
                    top + block.Height * frame.CameraScale < -180 || top > bounds.Height + 180) continue;
                DrawBlock(block, camera);
            }
        }

        private void DrawBackground()
        {
            var mesh = scene._geometryMesh;
            if (mesh is null || mesh.IsDisposed || frame.BackgroundShapes.Count == 0)
                return;

            var cx = Mix(frame.Article.Width * 0.5, frame.CameraX, 0.9);
            var cy = Mix(frame.Article.Height * 0.5, frame.CameraY, 0.74) -
                Math.Clamp(bounds.Height * 0.22 / Math.Max(frame.CameraScale, 0.001), 48, 180);
            var scale = Math.Clamp(frame.CameraScale * 0.94, 0.22, 2.24);
            var dpiScaling = scene._scaling;
            var strokeScale = (float)(scale * dpiScaling);
            var viewW = bounds.Width * dpiScaling;
            var viewH = bounds.Height * dpiScaling;

            var visible = scene._visibleShapes;
            visible.Clear();
            var hasVisibleSparks = false;

            var shapeCount = Math.Min(frame.BackgroundShapes.Count, mesh.ShapeCount);
            for (var i = 0; i < shapeCount; i++)
            {
                var shape = frame.BackgroundShapes[i];
                var band = Math.Clamp(frame.Energy.At(shape.AudioBand), 0, 1);
                var audioScale = shape.AudioBand < 0 ? 1 : Mix(0.95, 1.45, band);
                var audioOpacity = shape.AudioBand < 0 ? 1 : Mix(0.85, 1.55, band);
                var opacityBoost = shape.Kind == FumeShapeKind.Spark ? 2.35 : 2.15;
                var alpha = (float)Math.Clamp(shape.Opacity * audioOpacity * frame.BackgroundObjectOpacity * opacityBoost, 0, 0.56);
                if (alpha <= 0) continue;

                var response = Mix(0.58, 1.16, shape.Depth);
                var vibration = shape.AudioBand < 0 ? 0 : band * (shape.Kind == FumeShapeKind.Spark ? 10 : 5);
                var phase = shape.Rotation * 1.7 + shape.Depth * 12.0;
                var vibrationX = Math.Sin(frame.PlaybackSeconds * (2.4 + shape.Depth * 1.8) + phase) * vibration;
                var vibrationY = Math.Cos(frame.PlaybackSeconds * (2.0 + shape.Depth * 1.4) + phase * 1.31) * vibration * 0.72;
                var x = shape.X + (cx - frame.Article.Width * 0.5) * (1 - response) * 0.72 + vibrationX;
                var y = shape.Y + (cy - frame.Article.Height * 0.5) * (1 - response) * 0.72 + vibrationY;
                var posX = (float)((bounds.Width * 0.5 + (x - cx) * scale) * dpiScaling);
                var posY = (float)((bounds.Height * 0.5 + (y - cy) * scale) * dpiScaling);
                var totalScale = (float)(audioScale * scale * dpiScaling);
                var extent = (float)(shape.Size * totalScale);
                if (posX + extent < 0 || posY + extent < 0 || posX - extent > viewW || posY - extent > viewH)
                    continue;

                var rotation = (float)(shape.Rotation + frame.PlaybackSeconds * shape.RotationSpeed);
                var worldTransform = Matrix3x2.CreateScale(totalScale) *
                                     Matrix3x2.CreateRotation(rotation) *
                                     Matrix3x2.CreateTranslation(posX, posY);
                var color = shape.IsAccent ? Accent : Secondary;
                visible.Add(new VisibleShape(i, shape, worldTransform, alpha, color, strokeScale));
                if (shape.Kind == FumeShapeKind.Spark)
                    hasVisibleSparks = true;
            }

            if (visible.Count == 0)
                return;

            // Pass A: batch all visible Spark glows through a single canonical texture (1 Flush total).
            if (hasVisibleSparks)
            {
                var sparkGlow = scene.GetOrCreateSparkGlow();
                for (var i = 0; i < visible.Count; i++)
                {
                    var item = visible[i];
                    if (item.Shape.Kind != FumeShapeKind.Spark)
                        continue;
                    var quadSize = new Vector2((float)item.Shape.Size + CanonicalSparkPadding * 2f);
                    var transform = Matrix3x2.CreateTranslation(-quadSize * 0.5f) * item.WorldTransform;
                    context.Primitives.DrawTexture(
                        sparkGlow, transform, quadSize, item.Alpha * 0.75f,
                        EffectBlendMode.Alpha, item.Color);
                }
            }

            // Pass B: depth-ordered static GPU polyline strokes (0 dynamic vertex uploads per frame).
            for (var i = 0; i < visible.Count; i++)
            {
                var item = visible[i];
                if (item.Shape.Kind == FumeShapeKind.Spark)
                {
                    context.Primitives.DrawStaticPolyline(
                        mesh, item.Index, item.WorldTransform,
                        (float)(item.Shape.StrokeWidth * 1.15) * item.StrokeScale,
                        item.Alpha, tintOverride: item.Color);
                    continue;
                }

                context.Primitives.DrawStaticPolyline(
                    mesh, item.Index, item.WorldTransform,
                    (float)Math.Max(item.Shape.StrokeWidth * 0.28, 0.14) * item.StrokeScale,
                    item.Alpha * 0.56f);
                context.Primitives.DrawStaticPolyline(
                    mesh, item.Index, item.WorldTransform,
                    (float)Math.Max(item.Shape.StrokeWidth * 0.92, 0.78) * item.StrokeScale,
                    item.Alpha);
            }
        }

        private void DrawBlock(FumeArticleBlock block, Matrix3x2 camera)
        {
            var start = block.Line.Start.TotalSeconds;
            var end = start + Math.Max(block.Line.Duration.TotalSeconds, 0.12);
            var trailDuration = Math.Clamp(Math.Max(end - start, 0.18) * (block.IsHero ? 0.42 : 0.52), 0.45, 1.45);
            var waiting = block.IsHero ? 0.06 : 0.035;
            var active = block.IsHero ? 0.985 : 0.92;
            var passed = block.IsHero ? 0.74 : 0.58;
            var holding = block.SourceLineIndex == frame.CurrentLineIndex && frame.PlaybackSeconds >= end;
            var isPassed = !holding && frame.PlaybackSeconds >= end + trailDuration;
            if (isPassed && frame.TextHoldRatio < 1 && !frame.IsOverview)
            {
                var duration = Math.Clamp((frame.Article.LastEndSeconds - frame.Article.FirstStartSeconds) * frame.TextHoldRatio, 2.4, 130);
                passed = Mix(passed, block.IsHero ? 0.11 : 0.075, EaseInCubic((frame.PlaybackSeconds - end - trailDuration) / duration));
            }
            var printed = FumePlayback.ResolvePrintedProgress(block, frame.PlaybackSeconds);
            var timed = FumePlayback.HasTimedWordRanges(block);
            for (var lineIndex = 0; lineIndex < block.RenderLines.Count; lineIndex++)
            {
                var line = block.RenderLines[lineIndex];
                var row = scene.GetRow(block, line, false);
                var lineY = (float)(block.Y + lineIndex * block.LineHeight);
                var sharpTransform = Matrix3x2.CreateTranslation((float)block.X - row.SharpPadding,
                    lineY - row.SharpPadding) * camera;
                var alpha = frame.PlaybackSeconds < start ? waiting : isPassed ? passed : waiting;

                // Separate local whole-line glow; never blur the entire scene.
                if (frame.GlowIntensity > 0 && frame.PlaybackSeconds >= start && !isPassed)
                {
                    row = scene.GetRow(block, line, true);
                    var glowTransform = Matrix3x2.CreateTranslation((float)block.X - row.GlowPadding,
                        lineY - row.GlowPadding) * camera;
                    var progress = Math.Clamp((frame.PlaybackSeconds - start) / Math.Max(end - start, 0.18), 0, 1);
                    var envelope = progress <= 0.8 ? EaseOutCubic(progress / 0.8) : 1 - EaseInCubic((progress - 0.8) / 0.2);
                    var glowAlpha = ((block.IsHero ? 0.16 : 0.12) + envelope * (block.IsHero ? 0.26 : 0.2)) * frame.GlowIntensity;
                    context.Primitives.DrawTexture(row.Glow!, glowTransform, row.Glow!.LogicalSize,
                        (float)glowAlpha, EffectBlendMode.Alpha, Accent);
                }
                context.Primitives.DrawTexture(row.Sharp!, sharpTransform, row.Sharp!.LogicalSize,
                    (float)alpha, EffectBlendMode.Alpha, frame.LyricColor);
                if (frame.PlaybackSeconds < start || isPassed) continue;
                for (var glyph = line.Start; glyph < line.End; glyph++)
                {
                    var range = timed && glyph < block.WordRangeByGlyph.Count ? block.WordRangeByGlyph[glyph] : -1;
                    var fraction = FumePlayback.ResolvePlayedFraction(block, glyph, range, printed, frame.PlaybackSeconds);
                    if (fraction <= 0) continue;
                    FumePlayback.ResolveGlyphTiming(block, glyph, range, out var glyphStart, out var glyphEnd);
                    var trailStart = glyphStart + Math.Max(glyphEnd - glyphStart, 0.001) * 0.18;
                    var trail = Math.Pow(Math.Clamp((frame.PlaybackSeconds - trailStart) / trailDuration, 0, 1), 1.35);
                    var t = (float)(0.18 + trail * 0.82);
                    var primary = frame.LyricColor;
                    var color = new EffectColor(
                        Accent.R + (primary.R - Accent.R) * t, Accent.G + (primary.G - Accent.G) * t,
                        Accent.B + (primary.B - Accent.B) * t, primary.A * (float)active);
                    var x = (float)(block.GlyphOffsets[glyph] - block.GlyphOffsets[line.Start]) + row.SharpPadding;
                    var width = (float)(block.GlyphOffsets[glyph + 1] - block.GlyphOffsets[glyph]);
                    context.Primitives.DrawTextureSlice(row.Sharp!, sharpTransform, x, x + width * (float)fraction, color);
                }
            }
        }

        private static double Mix(double from, double to, double t) => from + (to - from) * t;
        private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);
        private static double EaseInCubic(double t) => Math.Pow(Math.Clamp(t, 0, 1), 3);
    }
}
