using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using AvaloniaSilkEffects.Gpu;
using AvaloniaSilkEffects.Lyrics.Timing;

// 霓虹透视 MAD 主题主渲染场景：统一 3D 摄影机驱动背景大气、激光透视网格隧道、3D 舞台动效几何、音频频谱墙、SDF 逐字歌词与电影级光学后处理

namespace AvaloniaSilkEffects.Neon;

public sealed class NeonEffectScene : EffectScene
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct GridVertex(Vector3 Pos);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct StageInstance(
        Vector4 CenterExtra,
        Vector4 RightStyle,
        Vector4 UpParam,
        Vector4 Color);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct GlyphInstance(
        Vector4 CenterReveal,
        Vector4 RightImpact,
        Vector4 UpDissolve,
        Vector4 UvRect,
        Vector4 PrimaryColor,
        Vector4 AccentColor,
        Vector4 Meta);

    private static readonly GpuVertexLayout GridLayout = GpuVertexLayout.For<GridVertex>(
        new GpuVertexAttribute(0, 3, 0));

    private static readonly GpuVertexLayout StageInstanceLayout = GpuVertexLayout.For<StageInstance>(
        new GpuVertexAttribute(0, 4, 0),
        new GpuVertexAttribute(1, 4, 16),
        new GpuVertexAttribute(2, 4, 32),
        new GpuVertexAttribute(3, 4, 48));

    private static readonly GpuVertexLayout GlyphInstanceLayout = GpuVertexLayout.For<GlyphInstance>(
        new GpuVertexAttribute(0, 4, 0),
        new GpuVertexAttribute(1, 4, 16),
        new GpuVertexAttribute(2, 4, 32),
        new GpuVertexAttribute(3, 4, 48),
        new GpuVertexAttribute(4, 4, 64),
        new GpuVertexAttribute(5, 4, 80),
        new GpuVertexAttribute(6, 4, 96));

    private NeonSongContext _context;
    private NeonProgram _program;
    private AudioBeatDetector _beatDetector;
    private AudioBeatState _audioState;

    private GpuShader? _backdropShader;
    private GpuShader? _gridShader;
    private GpuShader? _stageShader;
    private GpuShader? _glyphShader;
    private NeonGlyphAtlas? _atlas;

    private readonly GridVertex[] _gridVertices = new GridVertex[12];
    private readonly List<StageInstance> _stageInstances = new(1024);
    private readonly List<GlyphInstance> _glyphInstances = new(512);
    private readonly float[] _smoothedSpectrum = new float[24];
    private readonly List<int> _visibleShotIndices = new(8);

    private double _elapsedSeconds;
    private double _lastFrameTime = double.NaN;
    private PixelSize _pixelSize = new(1280, 720);

    public NeonEffectScene(NeonSongContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _program = NeonProgram.Compile(context.Lines, context.TrackId, context.DurationSeconds);
    }

    public NeonAudioFrame Audio { get; set; }
    public bool Paused { get; set; }

    public void SetSong(NeonSongContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var trackChanged = !string.Equals(_context.TrackId, context.TrackId, StringComparison.Ordinal);
        _context = context;
        _program = NeonProgram.Compile(context.Lines, context.TrackId, context.DurationSeconds);
        if (trackChanged)
        {
            _beatDetector.Reset();
            Array.Clear(_smoothedSpectrum);
        }
    }

    public void UpdatePalette(NeonPalette palette)
    {
        _context = _context with { Palette = palette };
    }

    public override void Initialize(EffectDevice device)
    {
        base.Initialize(device);
        var gpu = device.Gpu;
        _backdropShader = gpu.CreateShader(NeonShaders.FullscreenVertex, NeonShaders.BackdropFragment, "neon-backdrop");
        _gridShader = gpu.CreateShader(NeonShaders.GridTunnelVertex, NeonShaders.GridTunnelFragment, "neon-grid-tunnel");
        _stageShader = gpu.CreateShader(NeonShaders.StageInstancedVertex, NeonShaders.StageInstancedFragment, "neon-stage-instanced");
        _glyphShader = gpu.CreateShader(NeonShaders.GlyphInstancedVertex, NeonShaders.GlyphInstancedFragment, "neon-glyph-instanced");
        _atlas = new NeonGlyphAtlas(gpu);
    }

    public override void Resize(PixelSize pixelSize, double renderScaling)
    {
        if (pixelSize.Width > 0 && pixelSize.Height > 0)
            _pixelSize = pixelSize;
    }

    public override void Update(in EffectFrame frame)
    {
        if (frame.PixelSize.Width > 0 && frame.PixelSize.Height > 0)
            _pixelSize = frame.PixelSize;

        var now = Math.Max(0.0, frame.Elapsed.TotalSeconds);
        var dt = double.IsNaN(_lastFrameTime)
            ? (float)Math.Clamp(frame.Delta.TotalSeconds, 0.0, 0.05)
            : (float)Math.Clamp(Math.Abs(now - _lastFrameTime), 0.0, 0.05);

        // If user seeked far, reset beat impulse cleanly so no stale flash bleeds across cuts.
        if (!double.IsNaN(_lastFrameTime) && Math.Abs(now - _lastFrameTime) > 0.35)
            _beatDetector.Reset();

        _lastFrameTime = now;
        _elapsedSeconds = now;

        var audio = Audio;
        var stepDt = dt > 0.0001f ? dt : (Paused ? 0f : 1f / 60f);
        if (stepDt > 0f)
        {
            _audioState = _beatDetector.Update(audio.Overall, audio.Bass, audio.Mid, audio.High, stepDt);
            UpdateSpectrum(audio, stepDt, now);
        }
    }

    public override void Render(EffectRenderContext context)
    {
        if (_backdropShader is null || _gridShader is null || _stageShader is null || _glyphShader is null || _atlas is null)
            return;

        var gpu = Device.Gpu;
        var width = Math.Max(1, _pixelSize.Width);
        var height = Math.Max(1, _pixelSize.Height);
        var aspect = (float)width / height;
        var time = _elapsedSeconds;
        var palette = _context.Palette;

        _program.EvaluateCamera(time, _audioState.BeatImpulse, _audioState.Bass,
            out var cam, out var transitionVel, out var slashFlash);

        var (primaryCol, secondaryCol, hotCol) = ResolvePolarityColors(palette, cam.AccentPolarity);

        var view = Matrix4x4.CreateLookAt(cam.Position, cam.Target, cam.Up);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(
            Math.Clamp(cam.FovDegrees, 28f, 76f) * (MathF.PI / 180f),
            aspect,
            0.25f,
            240f);
        var viewProj = view * proj;

        var camForward = Vector3.Normalize(cam.Target - cam.Position);
        var camRight = Vector3.Normalize(Vector3.Cross(camForward, cam.Up));
        var camUp = Vector3.Normalize(Vector3.Cross(camRight, camForward));

        // 1. Opaque Far Atmosphere Backdrop (3D camera-coupled sky + aurora + beat ripple + slash flash)
        gpu.SetBlend(GpuBlend.None);
        _backdropShader.Set("uResolution", (float)width, (float)height);
        _backdropShader.Set("uTime", (float)time);
        _backdropShader.Set("uCameraAngles", cam.Yaw, cam.Pitch, cam.Roll);
        _backdropShader.Set("uCameraZ", cam.Position.Z);
        _backdropShader.Set("uBass", _audioState.Bass);
        _backdropShader.Set("uMid", _audioState.Mid);
        _backdropShader.Set("uBeat", _audioState.BeatImpulse);
        _backdropShader.Set("uDeepBg", ToVec3(palette.DeepBg));
        _backdropShader.Set("uHorizonBg", ToVec3(palette.HorizonBg));
        _backdropShader.Set("uPrimaryNeon", ToVec3(primaryCol));
        _backdropShader.Set("uSecondaryNeon", ToVec3(secondaryCol));
        _backdropShader.Set("uHotAccent", ToVec3(hotCol));
        _backdropShader.Set("uSlashFlash", slashFlash);
        _backdropShader.Set("uSlashAngle", cam.ActiveShotIndex % 2 == 0 ? 0.62f : -0.62f);
        gpu.DrawFullscreen(_backdropShader);
        context.Primitives.RecordExternalDrawCalls(1);

        // 2. True 3D Perspective Laser Grid Tunnel (Floor & Ceiling)
        BuildInfiniteGridGeometry(cam.Position);
        gpu.SetBlend(GpuBlend.Additive);
        _gridShader.SetMatrix("uViewProj", viewProj);
        _gridShader.Set("uCameraPos", cam.Position);
        _gridShader.Set("uTime", (float)time);
        _gridShader.Set("uBass", _audioState.Bass);
        _gridShader.Set("uBeat", _audioState.BeatImpulse);
        _gridShader.Set("uPrimaryNeon", ToVec3(primaryCol));
        _gridShader.Set("uSecondaryNeon", ToVec3(secondaryCol));
        gpu.Draw<GridVertex>(_gridShader, GridLayout, _gridVertices);
        context.Primitives.RecordExternalDrawCalls(1);

        // 3. Collect 3D Stage Motion Graphics + Spectrum Walls + Particles + Lyrics
        _stageInstances.Clear();
        _glyphInstances.Clear();
        _visibleShotIndices.Clear();

        CollectCorridorPortals(cam, primaryCol, secondaryCol, hotCol, time);
        CollectSpectrumWalls(cam, primaryCol, secondaryCol, time);
        CollectAmbientParticles(cam, camRight, camUp, primaryCol, secondaryCol, hotCol, time);
        CollectVisibleShots(time);

        if (_visibleShotIndices.Count > 0)
        {
            // Render back-to-front along corridor (higher index = deeper -Z first) so closer glyphs layer cleanly.
            for (var i = _visibleShotIndices.Count - 1; i >= 0; i--)
            {
                var shot = _program.Shots[_visibleShotIndices[i]];
                EmitShotVisuals(shot, cam, camForward, primaryCol, secondaryCol, hotCol, time);
            }
        }

        // If no lyric glyphs were actually emitted (intro, long interlude, or instrumental track), show the 3D holographic title showcase.
        if (_glyphInstances.Count == 0)
        {
            EmitInstrumentalShowcase(cam, camRight, camUp, primaryCol, secondaryCol, hotCol, time);
        }

        // Draw all 3D Motion Graphics, Portals, Spectrum Bars & Sparks in ONE instanced draw call!
        if (_stageInstances.Count > 0)
        {
            gpu.SetBlend(GpuBlend.Additive);
            _stageShader.SetMatrix("uViewProj", viewProj);
            gpu.DrawInstanced(_stageShader, GpuTopology.TriangleStrip, 4, StageInstanceLayout,
                CollectionsMarshal.AsSpan(_stageInstances));
            context.Primitives.RecordExternalDrawCalls(1);
        }

        // Draw all 3D SDF Glyphs (Echoes + Active + Upcoming + Exiting) in ONE instanced draw call!
        if (_glyphInstances.Count > 0)
        {
            gpu.SetBlend(GpuBlend.Alpha);
            _glyphShader.SetMatrix("uViewProj", viewProj);
            _glyphShader.SetTexture("uAtlas", _atlas.Texture);
            gpu.DrawInstanced(_glyphShader, GpuTopology.TriangleStrip, 4, GlyphInstanceLayout,
                CollectionsMarshal.AsSpan(_glyphInstances));
            context.Primitives.RecordExternalDrawCalls(1);
        }

        // 4. Unified Optical Post-Processing (Dual-Filter Bloom + Anamorphic Streak + Whip-Pan ZoomBlur + Prism)
        var pp = Device.PostProcess;
        pp.Reset();
        pp.ResolutionScale = 1.0f;
        pp.MultisampleCount = 4;
        pp.BloomThreshold = 0.58f;
        pp.BloomRadius = 0.64f;
        pp.Bloom = 0.44f + _audioState.BeatImpulse * 0.28f + transitionVel * 0.20f + slashFlash * 0.28f;
        pp.BloomStreak = 0.26f + _audioState.BeatImpulse * 0.30f + transitionVel * 0.22f;
        pp.BloomTint = new EffectColor(
            0.86f + primaryCol.R * 0.14f,
            0.86f + primaryCol.G * 0.14f,
            0.86f + primaryCol.B * 0.14f,
            1f);
        pp.ZoomBlur = Math.Clamp(transitionVel * 0.68f + slashFlash * 0.32f, 0f, 0.90f);
        pp.ZoomBlurCenter = new Vector2(0.5f, 0.5f);
        pp.RgbSplit = 0.05f + _audioState.BeatImpulse * 0.24f + transitionVel * 0.52f + slashFlash * 0.72f;
        pp.LensDispersion = 0.06f + transitionVel * 0.22f;
        pp.LensDistortion = 0.05f + _audioState.Bass * 0.05f;
        pp.Vignette = 0.32f;
        pp.Grain = 0.11f;
        pp.Time = (float)time;
        pp.Seed = (float)(_program.Seed % 997u) * 0.13f;
    }

    private void BuildInfiniteGridGeometry(Vector3 camPos)
    {
        const float halfW = 72f;
        const float floorY = -3.85f;
        const float ceilY = 4.45f;
        var zNear = camPos.Z + 4f;
        var zFar = camPos.Z - 150f;
        var cx = camPos.X;

        // Floor (2 triangles)
        _gridVertices[0] = new(new(cx - halfW, floorY, zNear));
        _gridVertices[1] = new(new(cx + halfW, floorY, zNear));
        _gridVertices[2] = new(new(cx + halfW, floorY, zFar));
        _gridVertices[3] = new(new(cx - halfW, floorY, zNear));
        _gridVertices[4] = new(new(cx + halfW, floorY, zFar));
        _gridVertices[5] = new(new(cx - halfW, floorY, zFar));

        // Ceiling (2 triangles)
        _gridVertices[6] = new(new(cx - halfW, ceilY, zNear));
        _gridVertices[7] = new(new(cx + halfW, ceilY, zFar));
        _gridVertices[8] = new(new(cx + halfW, ceilY, zNear));
        _gridVertices[9] = new(new(cx - halfW, ceilY, zNear));
        _gridVertices[10] = new(new(cx - halfW, ceilY, zFar));
        _gridVertices[11] = new(new(cx + halfW, ceilY, zFar));
    }

    private void CollectCorridorPortals(NeonCameraPose cam, EffectColor primary, EffectColor secondary, EffectColor hot, double time)
    {
        const float spacing = 14f;
        var firstIdx = (int)MathF.Floor(-cam.Position.Z / spacing) - 1;
        for (var k = firstIdx; k < firstIdx + 10; k++)
        {
            var z = -k * spacing;
            var depth = cam.Position.Z - z;
            if (depth < 1.2f || depth > 135f) continue;

            var fog = MathF.Exp(-depth * 0.022f) * SmoothStep(2.2f, 7.5f, depth);
            var isDiamond = (k & 1) != 0;
            var angle = isDiamond
                ? MathF.PI * 0.25f + MathF.Sin((float)time * 0.4f + k * 0.7f) * 0.08f
                : MathF.Sin((float)time * 0.35f + k * 0.9f) * 0.06f;

            var radius = (isDiamond ? 5.6f : 6.4f) + _audioState.Bass * 0.45f + _audioState.BeatImpulse * 0.35f;
            var aspectX = isDiamond ? 1.0f : 1.38f;
            var cosA = MathF.Cos(angle);
            var sinA = MathF.Sin(angle);
            var right = new Vector3(cosA * radius * aspectX, sinA * radius * aspectX, 0f);
            var up = new Vector3(-sinA * radius, cosA * radius, 0f);

            var wave = MathF.Exp(-MathF.Abs(Fract((z * 0.035f) + (float)time * 0.85f) - 0.5f) * 10f);
            var baseCol = isDiamond ? secondary : primary;
            var col = new Vector4(
                baseCol.R * (0.95f + wave * 0.85f + _audioState.BeatImpulse * 0.45f),
                baseCol.G * (0.95f + wave * 0.85f + _audioState.BeatImpulse * 0.45f),
                baseCol.B * (0.95f + wave * 0.85f + _audioState.BeatImpulse * 0.45f),
                fog * (0.42f + wave * 0.38f));

            var center = new Vector3(MathF.Sin(k * 0.7f) * 1.4f, 0.25f, z);
            _stageInstances.Add(new StageInstance(
                new Vector4(center, 0f),
                new Vector4(right, 1f), // style 1 = hollow neon portal
                new Vector4(up, 0.022f),
                col));

            // Flanking vertical HUD light posts along corridor (Right = length axis, Up = thickness axis)
            if (k % 2 == 0)
            {
                var postCol = new Vector4(hot.R * 0.9f, hot.G * 0.9f, hot.B * 0.9f, fog * 0.48f);
                _stageInstances.Add(new StageInstance(
                    new Vector4(center.X - 7.8f, 0.2f, z, 0f),
                    new Vector4(0f, 3.6f, 0f, 2f),
                    new Vector4(0.10f, 0f, 0f, 0f),
                    postCol));
                _stageInstances.Add(new StageInstance(
                    new Vector4(center.X + 7.8f, 0.2f, z, 0f),
                    new Vector4(0f, 3.6f, 0f, 2f),
                    new Vector4(0.10f, 0f, 0f, 0f),
                    postCol));
            }
        }
    }

    private void CollectSpectrumWalls(NeonCameraPose cam, EffectColor primary, EffectColor secondary, double time)
    {
        // Twin 3D neon equalizer walls flanking the perspective corridor.
        const int barCount = 20;
        const float wallOffsetX = 9.4f;
        const float barSpacingZ = 2.6f;

        for (var i = 0; i < barCount; i++)
        {
            var z = cam.Position.Z - 9.5f - i * barSpacingZ;
            var depth = cam.Position.Z - z;
            var fog = MathF.Exp(-depth * 0.025f) * SmoothStep(6f, 12f, depth);
            if (fog < 0.03f) continue;

            var bandIdx = Math.Clamp(i * _smoothedSpectrum.Length / barCount, 0, _smoothedSpectrum.Length - 1);
            var energy = Math.Clamp(_smoothedSpectrum[bandIdx] * 1.15f + 0.08f, 0.08f, 1.0f);

            var tCol = (float)i / (barCount - 1);
            var colRgb = Vector3.Lerp(ToVec3(primary), ToVec3(secondary), tCol) * (0.95f + energy * 0.65f);
            var col = new Vector4(colRgb, fog * 0.58f);

            // Bars face slightly inward along Z so they form architectural side walls.
            var rightVec = new Vector3(0f, 0f, 0.65f);
            var upVec = new Vector3(0f, 2.35f, 0f);
            var baseY = -1.45f;

            _stageInstances.Add(new StageInstance(
                new Vector4(cam.Position.X - wallOffsetX, baseY, z, 0f),
                new Vector4(rightVec, 3f), // style 3 = segmented LED spectrum pillar
                new Vector4(upVec, energy),
                col));
            _stageInstances.Add(new StageInstance(
                new Vector4(cam.Position.X + wallOffsetX, baseY, z, 0f),
                new Vector4(rightVec, 3f),
                new Vector4(upVec, energy),
                col));
        }
    }

    private void CollectAmbientParticles(
        NeonCameraPose cam,
        Vector3 camRight,
        Vector3 camUp,
        EffectColor primary,
        EffectColor secondary,
        EffectColor hot,
        double time)
    {
        const int count = 150;
        const float zSpan = 68f;
        var baseSeed = _program.Seed;

        for (var i = 0; i < count; i++)
        {
            var h1 = Hash01(baseSeed + (uint)(i * 7919 + 17));
            var h2 = Hash01(baseSeed + (uint)(i * 104729 + 53));
            var h3 = Hash01(baseSeed + (uint)(i * 224737 + 97));
            var h4 = Hash01(baseSeed + (uint)(i * 350377 + 131));

            // Seamless wrap in Z ahead of the camera so motes continuously stream past the lens!
            var zRaw = (h3 * zSpan) + (float)(time * (2.6 + h4 * 4.2));
            var relZ = Mod(cam.Position.Z - zRaw, zSpan);
            var worldZ = cam.Position.Z - relZ - 1.2f;
            var depth = cam.Position.Z - worldZ;
            if (depth < 1.2f || depth > zSpan) continue;

            var spreadX = 13.5f;
            var spreadY = 6.2f;
            var worldX = cam.Position.X + (h1 * 2f - 1f) * spreadX + MathF.Sin((float)time * 0.6f + i) * 0.45f;
            var worldY = (h2 * 2f - 1f) * spreadY + MathF.Cos((float)time * 0.5f + i * 1.3f) * 0.35f;

            var fade = SmoothStep(1.2f, 4.0f, depth) * SmoothStep(zSpan, zSpan * 0.55f, depth);
            var isForegroundBokeh = i < 16 && depth < 12f;
            var isStreak = !isForegroundBokeh && (i % 5 == 0);

            var colRgb = (i % 3) switch
            {
                0 => ToVec3(primary),
                1 => ToVec3(secondary),
                _ => ToVec3(hot),
            };

            if (isStreak)
            {
                // Neon cyber speed line aligned along Z, facing camera perpendicular axis!
                var len = 0.85f + h4 * 1.6f + _audioState.BeatImpulse * 0.8f;
                _stageInstances.Add(new StageInstance(
                    new Vector4(worldX, worldY, worldZ, 0f),
                    new Vector4(0f, 0f, len, 2f), // style 2 = speed streak
                    new Vector4(camUp * 0.036f, 0f),
                    new Vector4(colRgb * 1.25f, fade * 0.52f)));
            }
            else
            {
                var size = isForegroundBokeh ? (0.34f + h4 * 0.38f) : (0.045f + h4 * 0.085f);
                var alpha = isForegroundBokeh ? fade * 0.24f : fade * (0.55f + _audioState.High * 0.35f);
                var softness = isForegroundBokeh ? 0.85f : 0.32f;
                _stageInstances.Add(new StageInstance(
                    new Vector4(worldX, worldY, worldZ, 0f),
                    new Vector4(camRight * size, 0f), // style 0 = soft glowing orb
                    new Vector4(camUp * size, softness),
                    new Vector4(colRgb * 1.3f, alpha)));
            }
        }
    }

    private void CollectVisibleShots(double time)
    {
        var shots = _program.Shots;
        for (var i = 0; i < shots.Count; i++)
        {
            var s = shots[i];
            // Pre-show upcoming shot up to 1.35s early so it pulls into focus through the 3D tunnel!
            if (time >= s.Start - 1.35 && time <= s.HoldEnd + 0.15)
                _visibleShotIndices.Add(i);
        }
    }

    private void EmitShotVisuals(
        NeonShot shot,
        NeonCameraPose cam,
        Vector3 camForward,
        EffectColor activePrimary,
        EffectColor activeSecondary,
        EffectColor hot,
        double time)
    {
        var toShot = shot.WorldCenter - cam.Position;
        var depthAlongView = Vector3.Dot(toShot, camForward);
        // Cull shots behind camera lens
        if (depthAlongView < 0.65f || depthAlongView > 95f)
            return;

        var (shotPrimary, shotSecondary, _) = ResolvePolarityColors(_context.Palette, shot.AccentPolarity);
        var shotRight = Vector3.Transform(Vector3.UnitX, shot.Rotation);
        var shotUp = Vector3.Transform(Vector3.UnitY, shot.Rotation);
        var shotNormal = Vector3.Transform(Vector3.UnitZ, shot.Rotation);

        // Compute shot entry fade & exit dissolve progress
        var enterFade = SmoothStep((float)(shot.Start - 1.25), (float)(shot.Start - 0.12), (float)time);
        var dissolve = time > shot.RenderEnd
            ? (float)Math.Clamp((time - shot.RenderEnd) / Math.Max(0.15, shot.HoldEnd - shot.RenderEnd), 0.0, 1.0)
            : 0.0f;

        // Near-lens fade for DepthFlyBy so letters smoothly dissolve into bokeh right as they pass the lens
        var lensFade = SmoothStep(0.8f, 2.8f, depthAlongView);
        var shotOpacity = enterFade * lensFade * (shot.ExitStyle == NeonExitStyle.DepthFlyBy ? (1f - dissolve * 0.72f) : 1f);
        if (shotOpacity < 0.01f)
            return;

        // Real 3D Depth-of-Field blur proportional to distance from focal plane
        var focusError = MathF.Abs(depthAlongView - cam.FocusDistance);
        var dofBlur = Math.Clamp((focusError - 1.4f) / 13.5f, 0f, 1f);
        if (shot.ExitStyle == NeonExitStyle.DepthFlyBy && dissolve > 0f)
            dofBlur = MathF.Max(dofBlur, dissolve * 0.78f);

        // Measure and position every glyph token in local 2D plane of the shot
        var isVertical = shot.Layout == NeonLayoutStyle.VerticalMonolith;
        var tokens = shot.Tokens;
        var entries = new NeonGlyphEntry[tokens.Count];
        var fontFamily = _context.FontFamily;

        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].IsSpace) continue;
            entries[i] = _atlas!.GetOrAdd(tokens[i].Text, fontFamily, bold: true);
        }

        // Compute layout positions in normalized em units, then auto-fit cleanly into 3D frustum
        Span<Vector2> localPositions = tokens.Count <= 256 ? stackalloc Vector2[tokens.Count] : new Vector2[tokens.Count];
        Span<float> localScales = tokens.Count <= 256 ? stackalloc float[tokens.Count] : new float[tokens.Count];
        ComputeShotLayout(shot, entries, localPositions, localScales, out var spanW, out var spanH);

        var baseWorldEm = isVertical ? 1.04f : 1.28f;
        var maxWorldW = isVertical ? 3.2f : 10.6f;
        var maxWorldH = isVertical ? 5.6f : 4.2f;
        var fitScale = MathF.Min(
            maxWorldW / MathF.Max(1.0f, spanW * baseWorldEm),
            maxWorldH / MathF.Max(1.0f, spanH * baseWorldEm));
        var emSize = baseWorldEm * MathF.Min(1.28f, fitScale);

        // Draw crisp 3D HUD framing rails & rotating reticle anchored in this shot's 3D plane!
        EmitShotHudDecor(shot, shotRight, shotUp, shotNormal, spanW * emSize, spanH * emSize,
            shotPrimary, shotSecondary, shotOpacity * (1f - dissolve * 0.85f), time);

        // Emit large architectural wireframe Echo Ghost floating deeper behind the active shot
        var isActiveShot = time >= shot.Start - 0.15 && time <= shot.RenderEnd + 0.25;
        if (isActiveShot && tokens.Count > 0)
        {
            var echoScale = emSize * 2.05f;
            var echoDepthOffset = -shotNormal * 4.2f + shotRight * (MathF.Sin((float)time * 0.45f + shot.Index) * 0.55f);
            var echoAlpha = shotOpacity * (0.11f + _audioState.Mid * 0.07f) * (1f - dissolve);
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].IsSpace || entries[i].QuadWidth <= 0f) continue;
                var e = entries[i];
                var scale = localScales[i] * echoScale;
                var lp = localPositions[i] * echoScale;
                var center = shot.WorldCenter + echoDepthOffset + shotRight * lp.X + shotUp * lp.Y;
                _glyphInstances.Add(new GlyphInstance(
                    new Vector4(center, 1f),
                    new Vector4(shotRight * (e.QuadWidth * 0.5f * scale), 0f),
                    new Vector4(shotUp * (e.QuadHeight * 0.5f * scale), 0f),
                    new Vector4(e.UvMin.X, e.UvMin.Y, e.UvMax.X, e.UvMax.Y),
                    new Vector4(shotSecondary.R, shotSecondary.G, shotSecondary.B, echoAlpha),
                    new Vector4(shotPrimary.R, shotPrimary.G, shotPrimary.B, 0f),
                    new Vector4(-1f, 0.2f, i * 0.17f, (float)time))); // exitStyle = -1 => wireframe echo
            }
        }

        // Emit main kinetic typography glyphs + per-word impact & dissolve spark bursts!
        var primaryVec = ToVec3(shotPrimary);
        var secondaryVec = ToVec3(shotSecondary);
        var hotVec = ToVec3(hot);

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.IsSpace || entries[i].QuadWidth <= 0f) continue;

            var e = entries[i];
            var reveal = (float)LyricTimingHelper.GetProgress(time, token.Start, token.End);
            var sinceHit = (float)(time - token.Start);
            var impact = sinceHit >= 0f && sinceHit < 0.42f
                ? MathF.Exp(-sinceHit * 8.5f)
                : 0f;

            // Elastic BackOut spring pop on word hit!
            var hitPop = 1f;
            var zPop = 0f;
            if (sinceHit >= 0f && sinceHit < 0.36f)
            {
                var u = sinceHit / 0.36f;
                var overshoot = MathF.Sin(u * MathF.PI) * MathF.Exp(-u * 2.8f);
                var dur = (float)Math.Max(0.04, token.End - token.Start);
                // Short punchy syllables pop snappier; sustained notes breathe softly
                var punchAmp = dur < 0.28f ? 0.24f : 0.14f;
                hitPop = 1f + overshoot * punchAmp;
                zPop = overshoot * 0.52f;
            }

            // Gentle float coupled to vocal mid energy while lit
            var floatY = reveal > 0.01f
                ? MathF.Sin((float)time * 3.4f + i * 0.85f) * (0.025f + _audioState.Mid * 0.04f) * reveal
                : 0f;

            var glyphScale = localScales[i] * emSize * hitPop;
            var lp = localPositions[i] * emSize;
            var worldCenter = shot.WorldCenter
                + shotRight * lp.X
                + shotUp * (lp.Y + floatY)
                + shotNormal * (zPop + (token.IsHero ? 0.18f : 0f));

            // Hero words get the hot contrasting accent color for extra PV typography punch
            var gPrimary = token.IsHero ? secondaryVec : primaryVec;
            var gAccent = token.IsHero ? hotVec : secondaryVec;

            _glyphInstances.Add(new GlyphInstance(
                new Vector4(worldCenter, reveal),
                new Vector4(shotRight * (e.QuadWidth * 0.5f * glyphScale), impact),
                new Vector4(shotUp * (e.QuadHeight * 0.5f * glyphScale), dissolve),
                new Vector4(e.UvMin.X, e.UvMin.Y, e.UvMax.X, e.UvMax.Y),
                new Vector4(gPrimary, shotOpacity),
                new Vector4(gAccent, _audioState.Mid * reveal),
                new Vector4((float)shot.ExitStyle, dofBlur, (shot.Index * 31 + i) * 0.137f, (float)time)));

            // Emit deterministic 3D neon spark bursts on word ignition!
            if (sinceHit >= 0f && sinceHit < 0.52f)
                EmitWordImpactSparks(worldCenter, shotRight, shotUp, shotNormal, gPrimary, gAccent,
                    shot.Index, i, sinceHit, token.IsHero ? 7 : 3);

            // Emit drifting neon embers during PlasmaBurn / GridShatter exit!
            if (dissolve > 0.04f && dissolve < 0.96f &&
                (shot.ExitStyle == NeonExitStyle.PlasmaBurn || shot.ExitStyle == NeonExitStyle.GridShatter))
            {
                EmitDissolveSparks(worldCenter, shotRight, shotUp, shotNormal, gAccent, hotVec,
                    shot.Index, i, dissolve, emSize);
            }
        }

        // Small crisp HUD timecode caption under/beside the active shot (classic JP PV detail!)
        if (isActiveShot && shotOpacity > 0.15f)
        {
            var tagScale = 0.24f;
            var tagOrigin = isVertical
                ? shot.WorldCenter + shotRight * (spanW * emSize * 0.5f + 0.65f) - shotUp * (spanH * emSize * 0.42f)
                : shot.WorldCenter - shotRight * (spanW * emSize * 0.48f) - shotUp * (spanH * emSize * 0.58f + 0.42f);
            EmitSmallTextRun(shot.TimecodeLabel, tagOrigin, shotRight, shotUp, tagScale,
                shotSecondary, shotPrimary, shotOpacity * 0.72f * (1f - dissolve), dofBlur, time);
        }
    }

    private void ComputeShotLayout(
        NeonShot shot,
        NeonGlyphEntry[] entries,
        Span<Vector2> positions,
        Span<float> scales,
        out float totalWidth,
        out float totalHeight)
    {
        var tokens = shot.Tokens;
        var count = tokens.Count;
        if (count == 0)
        {
            totalWidth = 1f;
            totalHeight = 1f;
            return;
        }

        var tracking = shot.Layout == NeonLayoutStyle.WideCinema ? 0.22f : 0.06f;

        if (shot.Layout == NeonLayoutStyle.VerticalMonolith)
        {
            // Classic Japanese PV vertical column
            float yCursor = 0f;
            float maxW = 0.9f;
            for (var i = 0; i < count; i++)
            {
                var s = tokens[i].IsHero ? 1.24f : 1.0f;
                scales[i] = s;
                var step = (tokens[i].IsSpace ? 0.45f : 1.06f) * s;
                positions[i] = new Vector2(0f, -(yCursor + step * 0.5f));
                yCursor += step;
                if (!tokens[i].IsSpace)
                    maxW = MathF.Max(maxW, entries[i].QuadWidth * s);
            }
            var halfH = yCursor * 0.5f;
            for (var i = 0; i < count; i++)
                positions[i] = new Vector2(positions[i].X, positions[i].Y + halfH);

            totalWidth = maxW + 0.4f;
            totalHeight = MathF.Max(1.2f, yCursor);
            return;
        }

        if (shot.Layout == NeonLayoutStyle.SplitHorizon && count >= 6)
        {
            // Two-tier staggered split: top-left clause + bottom-right clause
            var split = FindSplitPoint(tokens);
            LayoutHorizontalRun(tokens, entries, 0, split, tracking, positions, scales, out var w1, out var h1);
            LayoutHorizontalRun(tokens, entries, split, count, tracking, positions, scales, out var w2, out var h2);

            var rowGap = MathF.Max(h1, h2) * 0.66f;
            var stagger = MathF.Min(1.6f, (w1 + w2) * 0.14f);
            for (var i = 0; i < split; i++)
                positions[i] += new Vector2(-stagger, rowGap);
            for (var i = split; i < count; i++)
                positions[i] += new Vector2(stagger, -rowGap);

            totalWidth = MathF.Max(w1, w2) + stagger * 2f;
            totalHeight = rowGap * 2f + MathF.Max(h1, h2);
            return;
        }

        // CyberHeroCenter / DiagonalSlash / WideCinema single dynamic line
        LayoutHorizontalRun(tokens, entries, 0, count, tracking, positions, scales, out totalWidth, out totalHeight);

        if (shot.Layout == NeonLayoutStyle.WideCinema)
        {
            // Subtle rhythmic wave elevation across characters
            for (var i = 0; i < count; i++)
            {
                var waveY = MathF.Sin(i * 0.75f + shot.Index) * 0.08f;
                positions[i] += new Vector2(0f, waveY);
            }
        }
    }

    private static void LayoutHorizontalRun(
        IReadOnlyList<NeonGlyphToken> tokens,
        NeonGlyphEntry[] entries,
        int start,
        int end,
        float tracking,
        Span<Vector2> positions,
        Span<float> scales,
        out float width,
        out float height)
    {
        float x = 0f;
        float maxH = 1.0f;
        for (var i = start; i < end; i++)
        {
            var s = tokens[i].IsHero ? 1.28f : 1.0f;
            scales[i] = s;
            var adv = tokens[i].IsSpace ? 0.38f * s : MathF.Max(0.42f, entries[i].Advance) * s;
            var bx = tokens[i].IsSpace ? adv * 0.5f : entries[i].BearingX * s;
            var by = tokens[i].IsSpace ? 0f : entries[i].BearingY * s;
            positions[i] = new Vector2(x + bx, by);
            x += adv + tracking * s;
            if (!tokens[i].IsSpace)
                maxH = MathF.Max(maxH, entries[i].QuadHeight * s);
        }

        width = MathF.Max(0.5f, x - tracking);
        height = maxH;
        var halfW = width * 0.5f;
        for (var i = start; i < end; i++)
            positions[i] -= new Vector2(halfW, 0f);
    }

    private static int FindSplitPoint(IReadOnlyList<NeonGlyphToken> tokens)
    {
        var mid = tokens.Count / 2;
        var best = mid;
        var bestDist = int.MaxValue;
        for (var i = 2; i < tokens.Count - 2; i++)
        {
            if (tokens[i].IsSpace || tokens[i].WordIndex != tokens[i - 1].WordIndex)
            {
                var d = Math.Abs(i - mid);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = i;
                }
            }
        }
        return best;
    }

    private void EmitShotHudDecor(
        NeonShot shot,
        Vector3 right,
        Vector3 up,
        Vector3 normal,
        float worldW,
        float worldH,
        EffectColor primary,
        EffectColor secondary,
        float alpha,
        double time)
    {
        if (alpha < 0.02f) return;
        var halfW = worldW * 0.5f + 0.55f;
        var halfH = worldH * 0.5f + 0.42f;
        var railCol = new Vector4(primary.R * 1.15f, primary.G * 1.15f, primary.B * 1.15f, alpha * 0.62f);
        var accentCol = new Vector4(secondary.R * 1.25f, secondary.G * 1.25f, secondary.B * 1.25f, alpha * 0.68f);

        if (shot.Layout == NeonLayoutStyle.VerticalMonolith)
        {
            // Flanking vertical laser rails beside the vertical column
            _stageInstances.Add(new StageInstance(
                new Vector4(shot.WorldCenter - right * halfW - normal * 0.08f, 0f),
                new Vector4(up * halfH, 2f),
                new Vector4(right * 0.045f, 0f),
                railCol));
            _stageInstances.Add(new StageInstance(
                new Vector4(shot.WorldCenter + right * halfW - normal * 0.08f, 0f),
                new Vector4(up * (halfH * 0.72f), 2f),
                new Vector4(right * 0.032f, 0f),
                accentCol));
        }
        else
        {
            // Upper & lower kinetic laser rails
            var railHalfLen = MathF.Min(halfW * 1.08f, 5.4f);
            _stageInstances.Add(new StageInstance(
                new Vector4(shot.WorldCenter + up * halfH - normal * 0.08f, 0f),
                new Vector4(right * railHalfLen, 2f),
                new Vector4(up * 0.038f, 0f),
                railCol));
            _stageInstances.Add(new StageInstance(
                new Vector4(shot.WorldCenter - up * halfH - normal * 0.08f, 0f),
                new Vector4(right * (railHalfLen * 0.78f), 2f),
                new Vector4(up * 0.030f, 0f),
                accentCol));
        }

        // Rotating corner HUD reticle ring
        var reticleAngle = (float)time * 0.9f + shot.Index;
        var cr = MathF.Cos(reticleAngle);
        var sr = MathF.Sin(reticleAngle);
        var rSize = 0.52f + _audioState.BeatImpulse * 0.14f;
        var retRight = (right * cr + up * sr) * rSize;
        var retUp = (-right * sr + up * cr) * rSize;
        var retPos = shot.WorldCenter + right * (halfW + 0.45f) + up * (halfH * 0.78f) - normal * 0.12f;

        _stageInstances.Add(new StageInstance(
            new Vector4(retPos, 0f),
            new Vector4(retRight, 4f), // style 4 = HUD reticle ring
            new Vector4(retUp, 0f),
            accentCol));
    }

    private void EmitWordImpactSparks(
        Vector3 origin,
        Vector3 right,
        Vector3 up,
        Vector3 normal,
        Vector3 primary,
        Vector3 accent,
        int shotIndex,
        int tokenIndex,
        float age,
        int count)
    {
        var t = Math.Clamp(age / 0.52f, 0f, 1f);
        var fade = (1f - t) * (1f - t);
        if (fade < 0.02f) return;

        for (var k = 0; k < count; k++)
        {
            var seed = _program.Seed + (uint)(shotIndex * 997 + tokenIndex * 37 + k * 131);
            var angle = Hash01(seed) * MathF.Tau;
            var speed = 0.9f + Hash01(seed + 11) * 2.1f;
            var zSpeed = (Hash01(seed + 23) * 2f - 0.6f) * 1.4f;
            var dist = speed * (1f - MathF.Exp(-age * 4.8f));

            var pos = origin
                + right * (MathF.Cos(angle) * dist)
                + up * (MathF.Sin(angle) * dist + age * 0.45f)
                + normal * (zSpeed * age);

            var size = (0.06f + Hash01(seed + 37) * 0.09f) * (1f - t * 0.65f);
            var col = Vector3.Lerp(primary, accent, Hash01(seed + 53)) * 1.65f;

            _stageInstances.Add(new StageInstance(
                new Vector4(pos, 0f),
                new Vector4(right * size, 0f),
                new Vector4(up * size, 0.28f),
                new Vector4(col, fade * 0.85f)));
        }
    }

    private void EmitDissolveSparks(
        Vector3 origin,
        Vector3 right,
        Vector3 up,
        Vector3 normal,
        Vector3 accent,
        Vector3 hot,
        int shotIndex,
        int tokenIndex,
        float dissolve,
        float emSize)
    {
        const int perGlyph = 4;
        for (var k = 0; k < perGlyph; k++)
        {
            var seed = _program.Seed + (uint)(shotIndex * 1543 + tokenIndex * 71 + k * 211);
            var trigger = Hash01(seed) * 0.55f;
            var localAge = (dissolve - trigger) / 0.45f;
            if (localAge <= 0f || localAge >= 1f) continue;

            var fade = MathF.Sin(localAge * MathF.PI);
            var ox = (Hash01(seed + 7) * 2f - 1f) * emSize * 0.45f;
            var oy = (Hash01(seed + 19) * 2f - 1f) * emSize * 0.45f;
            var driftX = MathF.Sin(localAge * 4.5f + seed) * 0.55f + (Hash01(seed + 31) - 0.5f) * 1.2f * localAge;
            var driftY = localAge * (1.25f + Hash01(seed + 43) * 0.9f);
            var driftZ = localAge * (0.8f + _audioState.Bass * 1.4f);

            var pos = origin + right * (ox + driftX) + up * (oy + driftY) + normal * driftZ;
            var size = (0.055f + Hash01(seed + 61) * 0.07f) * (1f - localAge * 0.4f);
            var col = Vector3.Lerp(accent, hot, localAge) * 1.75f;

            _stageInstances.Add(new StageInstance(
                new Vector4(pos, 0f),
                new Vector4(right * size, 0f),
                new Vector4(up * size, 0.25f),
                new Vector4(col, fade * 0.9f)));
        }
    }

    private void EmitInstrumentalShowcase(
        NeonCameraPose cam,
        Vector3 camRight,
        Vector3 camUp,
        EffectColor primary,
        EffectColor secondary,
        EffectColor hot,
        double time)
    {
        var camForward = Vector3.Normalize(cam.Target - cam.Position);
        var center = cam.Position + camForward * 9.5f;

        // Concentric rotating neon rings pulsing with bass
        for (var r = 0; r < 2; r++)
        {
            var ang = (float)time * (r == 0 ? 0.55f : -0.38f);
            var c = MathF.Cos(ang);
            var s = MathF.Sin(ang);
            var rad = (r == 0 ? 2.4f : 3.25f) + _audioState.Bass * 0.42f + _audioState.BeatImpulse * 0.35f;
            var rr = (camRight * c + camUp * s) * rad;
            var ru = (-camRight * s + camUp * c) * rad;
            var col = r == 0 ? primary : secondary;
            _stageInstances.Add(new StageInstance(
                new Vector4(center - camForward * (r * 0.6f), 0f),
                new Vector4(rr, 4f),
                new Vector4(ru, 0f),
                new Vector4(col.R * 1.25f, col.G * 1.25f, col.B * 1.25f, 0.72f)));
        }

        var title = string.IsNullOrWhiteSpace(_context.Metadata.Title) ? "NEON PULSE" : _context.Metadata.Title!;
        var artist = _context.Metadata.Artist;

        EmitSmallTextRun(title, center + camUp * 0.28f, camRight, camUp, 0.68f, primary, secondary, 0.95f, 0f, time, centered: true);
        if (!string.IsNullOrWhiteSpace(artist))
            EmitSmallTextRun(artist!, center - camUp * 0.58f, camRight, camUp, 0.34f, secondary, hot, 0.78f, 0f, time, centered: true);
    }

    private void EmitSmallTextRun(
        string text,
        Vector3 origin,
        Vector3 right,
        Vector3 up,
        float emSize,
        EffectColor primary,
        EffectColor secondary,
        float alpha,
        float dofBlur,
        double time,
        bool centered = false)
    {
        if (string.IsNullOrWhiteSpace(text) || alpha < 0.01f)
            return;

        var clusters = new List<string>(text.Length);
        var enumerator = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            clusters.Add(enumerator.GetTextElement());

        var entries = new NeonGlyphEntry[clusters.Count];
        float totalW = 0f;
        const float tracking = 0.08f;
        for (var i = 0; i < clusters.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(clusters[i]))
            {
                totalW += 0.38f + tracking;
                continue;
            }
            entries[i] = _atlas!.GetOrAdd(clusters[i], _context.FontFamily, bold: true);
            totalW += MathF.Max(0.4f, entries[i].Advance) + tracking;
        }

        var fit = centered ? MathF.Min(1.0f, 8.2f / MathF.Max(1f, totalW * emSize)) : 1.0f;
        var finalEm = emSize * fit;
        var cursorX = centered ? -totalW * 0.5f * finalEm : 0f;

        for (var i = 0; i < clusters.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(clusters[i]))
            {
                cursorX += (0.38f + tracking) * finalEm;
                continue;
            }
            var e = entries[i];
            if (e.QuadWidth > 0f)
            {
                var pos = origin + right * (cursorX + e.BearingX * finalEm) + up * (e.BearingY * finalEm);
                _glyphInstances.Add(new GlyphInstance(
                    new Vector4(pos, 1f),
                    new Vector4(right * (e.QuadWidth * 0.5f * finalEm), 0.15f),
                    new Vector4(up * (e.QuadHeight * 0.5f * finalEm), 0f),
                    new Vector4(e.UvMin.X, e.UvMin.Y, e.UvMax.X, e.UvMax.Y),
                    new Vector4(primary.R, primary.G, primary.B, alpha),
                    new Vector4(secondary.R, secondary.G, secondary.B, _audioState.Mid * 0.4f),
                    new Vector4(0f, dofBlur, i * 0.21f, (float)time)));
            }
            cursorX += (MathF.Max(0.4f, e.Advance) + tracking) * finalEm;
        }
    }

    private void UpdateSpectrum(NeonAudioFrame audio, float dt, double time)
    {
        var bands = audio.SpectrumBands;
        var attack = 1f - MathF.Exp(-22f * dt);
        var decay = 1f - MathF.Exp(-7.5f * dt);

        for (var i = 0; i < _smoothedSpectrum.Length; i++)
        {
            float target;
            if (bands is { Length: > 0 })
            {
                var srcIdx = Math.Clamp(i * bands.Length / _smoothedSpectrum.Length, 0, bands.Length - 1);
                target = Math.Clamp(bands[srcIdx], 0f, 1f);
            }
            else
            {
                // Graceful harmonic synthesis when live FFT spectrum is disabled or unavailable.
                var t = (float)i / (_smoothedSpectrum.Length - 1);
                var env = t < 0.35f ? _audioState.Bass : t < 0.7f ? _audioState.Mid : _audioState.High;
                var wave = 0.5f + 0.5f * MathF.Sin((float)time * (3.2f + i * 0.35f) + i * 0.7f);
                target = Math.Clamp(env * (0.55f + 0.65f * wave) + 0.08f * wave, 0f, 1f);
            }

            var current = _smoothedSpectrum[i];
            var rate = target >= current ? attack : decay;
            _smoothedSpectrum[i] = current + (target - current) * rate;
        }
    }

    private static (EffectColor Primary, EffectColor Secondary, EffectColor Hot) ResolvePolarityColors(NeonPalette p, int polarity) =>
        (polarity % 3) switch
        {
            1 => (p.SecondaryNeon, p.PrimaryNeon, p.HotAccent),
            2 => (p.HotAccent, p.PrimaryNeon, p.SecondaryNeon),
            _ => (p.PrimaryNeon, p.SecondaryNeon, p.HotAccent),
        };

    private static Vector3 ToVec3(EffectColor c) => new(c.R, c.G, c.B);

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        var t = Math.Clamp((x - edge0) / MathF.Max(1e-5f, edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Fract(float x) => x - MathF.Floor(x);

    private static float Mod(float x, float m) => ((x % m) + m) % m;

    private static float Hash01(uint n)
    {
        n = (n ^ 61u) ^ (n >> 16);
        n *= 9u;
        n ^= n >> 4;
        n *= 0x27d4eb2du;
        n ^= n >> 15;
        return (n & 0x00FFFFFFu) / 16777216f;
    }

    public override void DisposeGpuResources()
    {
        _atlas?.Dispose();
        _atlas = null;
        _backdropShader?.Dispose();
        _backdropShader = null;
        _gridShader?.Dispose();
        _gridShader = null;
        _stageShader?.Dispose();
        _stageShader = null;
        _glyphShader?.Dispose();
        _glyphShader = null;
    }
}
