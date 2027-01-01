using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using AvaloniaSilkEffects.Engine;
using AvaloniaSilkEffects.Gpu;

// Koma（帧画）MAD 特效场景：6 种丝滑 AE 级 3D 入场 + 5 种空间退场 + 残影重影 + 主角平面涟漪 + 3D 速度线隧道 + 光学焦距切镜

namespace AvaloniaSilkEffects.Koma;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct KomaGlyphVertex(
    Vector3 Position,
    Vector2 Uv,
    Vector2 LocalUv,
    Vector4 FillColor,
    Vector4 StrokeColor,
    Vector4 Params,
    Vector4 Fx,
    Vector4 Mask);

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct KomaVectorVertex(
    Vector3 Position,
    Vector4 Color);

[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "GPU resources are owned by the OpenGL context and released in DisposeGpuResources().")]
public sealed class KomaEffectScene : EffectScene
{
    private static readonly GpuVertexLayout GlyphLayout = GpuVertexLayout.For<KomaGlyphVertex>(
        new GpuVertexAttribute(0, 3, 0),
        new GpuVertexAttribute(1, 2, 3 * sizeof(float)),
        new GpuVertexAttribute(2, 2, 5 * sizeof(float)),
        new GpuVertexAttribute(3, 4, 7 * sizeof(float)),
        new GpuVertexAttribute(4, 4, 11 * sizeof(float)),
        new GpuVertexAttribute(5, 4, 15 * sizeof(float)),
        new GpuVertexAttribute(6, 4, 19 * sizeof(float)),
        new GpuVertexAttribute(7, 4, 23 * sizeof(float)));

    private static readonly GpuVertexLayout VectorLayout = GpuVertexLayout.For<KomaVectorVertex>(
        new GpuVertexAttribute(0, 3, 0),
        new GpuVertexAttribute(1, 4, 3 * sizeof(float)));

    private readonly Dictionary<int, KomaShotLayout> _layoutCache = [];
    private readonly List<KomaGlyphVertex> _glyphVertices = new(2048);
    private readonly List<KomaVectorVertex> _vectorVertices = new(4096);

    private KomaSongContext _song;
    private KomaSongContext? _pendingSong;
    private VectorGlyphAtlas? _atlas;
    private AudioSpectrumTexture? _spectrumTexture;
    private InstancedPrimitives3D? _instanced3D;
    private GpuShader? _backdropShader;
    private GpuShader? _glyphShader;
    private GpuShader? _vectorShader;

    private readonly MusicFeatureAnalyzer _audioAnalyzer = new();
    private MusicVisualState _musicState;
    private KomaCameraState _camera;
    private PixelSize _pixelSize = new(1280, 720);
    private double _renderScaling = 1;
    private double _time;
    private int _activeShotIndex = -1;

    public KomaEffectScene(KomaSongContext song)
    {
        _song = song ?? throw new ArgumentNullException(nameof(song));
    }

    public KomaSongContext Song => _song;
    public int ActiveShotIndex => _activeShotIndex;
    public bool EnableGlyphPrewarm { get; set; } = true;
    internal int AtlasGlyphCount => _atlas?.GlyphCount ?? 0;
    public MusicVisualInput AudioInput { get; set; }
    public KomaAudioFrame Audio
    {
        get => new(AudioInput.Energy, AudioInput.Bass, AudioInput.Vocal);
        set => AudioInput = new MusicVisualInput(value.Energy, value.Bass, value.Vocal);
    }

    public void SetSong(KomaSongContext next) => _pendingSong = next;

    /// <summary>实时更新主题视觉参数（基调/运镜烈度/反相/空间粒子），不清空排版缓存、不中断当前动画。</summary>
    public void UpdateTheme(KomaTheme nextTheme)
    {
        if (_pendingSong is not null)
            _pendingSong = _pendingSong with { Theme = nextTheme };
        _song = _song with { Theme = nextTheme };
    }

    public override void Initialize(EffectDevice device)
    {
        // A lost context invalidates atlas UVs, even if no deinit callback ran.
        _atlas?.Abandon();
        _layoutCache.Clear();
        base.Initialize(device);
        var gpu = device.Gpu;
        _atlas = new VectorGlyphAtlas(gpu);
        _spectrumTexture = new AudioSpectrumTexture(gpu);
        _instanced3D = new InstancedPrimitives3D(gpu);
        _backdropShader = gpu.CreateShader(KomaShaders.FullscreenVertex, KomaShaders.BackdropFragment, "koma-backdrop");
        _glyphShader = gpu.CreateShader(KomaShaders.GlyphVertex, KomaShaders.GlyphFragment, "koma-sdf-glyph");
        _vectorShader = gpu.CreateShader(KomaShaders.Vector3DVertex, KomaShaders.Vector3DFragment, "koma-vector-3d");
    }

    public override void Resize(PixelSize pixelSize, double renderScaling)
    {
        _pixelSize = new PixelSize(Math.Max(1, pixelSize.Width), Math.Max(1, pixelSize.Height));
        _renderScaling = renderScaling > 0 ? renderScaling : 1;
    }

    public override void Update(in EffectFrame frame)
    {
        if (_pendingSong is { } next)
        {
            _song = next;
            _pendingSong = null;
            _layoutCache.Clear();
            _audioAnalyzer.Reset();
            _musicState = default;
            _activeShotIndex = -1;
        }

        _time = frame.Elapsed.TotalSeconds;
        var dt = (float)Math.Clamp(frame.Delta.TotalSeconds, 0.0, 0.08);
        _musicState = _audioAnalyzer.Update(AudioInput, dt);
        _spectrumTexture?.Upload(_audioAnalyzer);

        var program = _song.Program;
        _activeShotIndex = program.ShotIndexAt(_time);

        var aspect = _pixelSize.Width / (float)Math.Max(1, _pixelSize.Height);
        var camIntensity = Math.Clamp(_song.Theme.CameraIntensity, 0.25f, 1.6f);
        _camera = KomaCamera.Evaluate(program, _activeShotIndex, _time, aspect, _musicState.BeatImpulse, _musicState.Energy, camIntensity);

        // 柔和电影感光学后处理：切镜中段随平滑钟形速度包络联动微幅径向模糊与棱镜色散，杜绝生硬闪屏与全屏故障跳动
        var post = Device.PostProcess;
        post.Reset();
        post.MultisampleCount = PostProcessPipeline.ResolveAdaptiveMsaa(4, _pixelSize, _renderScaling);
        post.ResolutionScale = 1f;
        post.Grain = 0.055f;
        post.Vignette = 0.06f;
        post.Time = (float)_time;
        post.Seed = MathF.Floor((float)(_time * 24.0)) * 0.37f;

        var rush = _camera.TransitionVelocity * MathF.Min(1.25f, camIntensity);
        var heroPulse = _camera.HeroPulse;
        if (rush > 0.01f || heroPulse > 0.04f || _musicState.BeatImpulse > 0.35f)
        {
            post.ZoomBlur = MathF.Min(0.22f, rush * 0.20f);
            post.RgbSplit = MathF.Min(0.24f, rush * 0.18f + heroPulse * 0.08f + _musicState.BeatImpulse * 0.07f);
            post.LensDistortion = MathF.Min(0.14f, rush * 0.12f);
            post.LensDispersion = MathF.Min(0.18f, rush * 0.15f + heroPulse * 0.06f);
        }

        var activePalette = ResolveActivePalette();
        var darkWeight = ComputeDarkWeight(activePalette);
        if (darkWeight > 0.01f)
        {
            post.Bloom = (0.20f + _musicState.BeatImpulse * 0.12f + heroPulse * 0.08f) * darkWeight;
            post.BloomThreshold = 0.68f;
            post.BloomRadius = 0.58f;
            post.BloomStreak = (0.10f + heroPulse * 0.06f) * darkWeight;
        }
    }

    public override void Render(EffectRenderContext context)
    {
        if (_atlas is null || _backdropShader is null || _glyphShader is null || _vectorShader is null)
            return;

        var frameStart = Stopwatch.GetTimestamp();
        var glyphsBefore = _atlas.GlyphCount;
        var builtLayoutThisFrame = false;
        var gpu = Device.Gpu;
        var palette = ResolveActivePalette();

        // 1. 全屏纸面 / 炭墨背景
        DrawBackdrop(gpu, palette, context.PixelSize);

        // 2. 3D 动感背景层：飘浮 3D 几何碎片 + 高速径向速度线隧道（受主题开关控制）
        if (_song.Theme.EnableKineticFx)
            DrawKineticBackground3D(gpu, palette);

        // 3. 渲染可见窗口内的镜头：下一句远景预告 -> 当前句（含主角冲击波）-> 退场句（炸裂/斜斩/穿镜/撕裂）
        var program = _song.Program;
        if (program.Shots.Count > 0)
        {
            var startIdx = Math.Max(0, _activeShotIndex - 1);
            var endIdx = Math.Min(program.Shots.Count - 1, _activeShotIndex + 1);
            if (_activeShotIndex < 0)
            {
                startIdx = 0;
                endIdx = 0;
            }

            for (var idx = endIdx; idx >= startIdx; idx--)
            {
                var shot = program.Shots[idx];
                if (!IsShotVisible(shot, idx)) continue;
                var layout = GetOrBuildLayout(shot, out var built);
                if (built) builtLayoutThisFrame = true;
                RenderShot(gpu, shot, layout, palette, idx);
            }
        }

        // 4. 极简杂志页码角标
        DrawEditorialFolioStamp(gpu, palette);

        // 5. 空闲帧分帧预热下镜头生字，抹平切镜瞬间光栅化尖刺（严格置于绘制后，不改变当前帧字形排布）
        if (EnableGlyphPrewarm && !builtLayoutThisFrame && _atlas.GlyphCount == glyphsBefore)
            PrewarmUpcomingGlyphs(frameStart);
    }

    private bool IsShotVisible(KomaShot shot, int idx)
    {
        if (idx == _activeShotIndex) return true;
        if (idx < _activeShotIndex)
            return _time <= Math.Max(shot.RenderEndTime, _song.Program.Shots[_activeShotIndex].StartTime) + 0.65;
        return _time >= shot.StartTime - 0.35;
    }

    private KomaPalette ResolveActivePalette()
    {
        var basePalette = _song.Theme.ResolvePalette();
        if (!_song.Theme.EnablePolarityFlips || _activeShotIndex < 0 || _activeShotIndex >= _song.Program.Shots.Count)
            return basePalette;

        var shot = _song.Program.Shots[_activeShotIndex];
        var currInvert = shot.InvertPolarity;
        if (_activeShotIndex > 0)
        {
            var prevInvert = _song.Program.Shots[_activeShotIndex - 1].InvertPolarity;
            if (prevInvert != currInvert)
            {
                // 段落级黑/白反相使用 0.46s 丝滑色盘交叉溶解，彻底消除刺眼 1 帧白黑硬闪
                var blend = MotionPrimitives.SilkInOut(Math.Clamp((_time - shot.StartTime) / 0.46, 0.0, 1.0));
                var fromPal = prevInvert ? basePalette.Inverted() : basePalette;
                var toPal = currInvert ? basePalette.Inverted() : basePalette;
                return KomaPalette.Lerp(fromPal, toPal, blend);
            }
        }

        return currInvert ? basePalette.Inverted() : basePalette;
    }

    private static float ComputeDarkWeight(in KomaPalette palette)
    {
        var luma = palette.Paper.R * 0.299f + palette.Paper.G * 0.587f + palette.Paper.B * 0.114f;
        return Math.Clamp((0.55f - luma) / 0.35f, 0f, 1f);
    }

    private KomaShotLayout GetOrBuildLayout(KomaShot shot, out bool built)
    {
        if (_layoutCache.TryGetValue(shot.Index, out var cached))
        {
            built = false;
            return cached;
        }
        if (_layoutCache.Count > 12)
            _layoutCache.Clear();
        var layout = KomaLayoutEngine.Build(shot, _atlas!, _song.Theme.FontFamily);
        _layoutCache[shot.Index] = layout;
        built = true;
        return layout;
    }

    private void PrewarmUpcomingGlyphs(long frameStart)
    {
        if (_atlas is null)
            return;
        if (Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds >= 4.0)
            return;

        var shots = _song.Program.Shots;
        if (shots.Count == 0)
            return;

        const int maxGlyphsPerFrame = 2;
        var fontFamily = _song.Theme.FontFamily;
        var prewarmStart = Stopwatch.GetTimestamp();
        var warmed = 0;

        bool WarmOne(string glyph, int weight, bool preferJapanese)
        {
            if (string.IsNullOrWhiteSpace(glyph) || _atlas.Contains(glyph, fontFamily, weight, preferJapanese))
                return false;
            _atlas.GetOrAdd(glyph, fontFamily, weight, preferJapanese);
            warmed++;
            return warmed >= maxGlyphsPerFrame ||
                Stopwatch.GetElapsedTime(prewarmStart).TotalMilliseconds >= 3.5 ||
                Stopwatch.GetElapsedTime(frameStart).TotalMilliseconds >= 5.5;
        }

        var baseIdx = Math.Max(-1, _activeShotIndex);
        for (var offset = 1; offset <= 2; offset++)
        {
            var nextIdx = baseIdx + offset;
            if (nextIdx >= shots.Count)
                break;

            var nextShot = shots[nextIdx];
            if (offset > 1 && nextShot.StartTime > _time + 3.0)
                break;

            if (nextShot.HasHeroWatermark && WarmOne(nextShot.HeroGlyph, 900, nextShot.PreferJapaneseFont))
                return;

            for (var ci = 0; ci < nextShot.Clusters.Count; ci++)
            {
                var cluster = nextShot.Clusters[ci];
                var weight = ResolveClusterWeight(nextShot, cluster);
                for (var ui = 0; ui < cluster.Units.Count; ui++)
                {
                    var unit = cluster.Units[ui];
                    if (unit.IsWordUnit && unit.Text.Length > 1)
                    {
                        var enumerator = StringInfo.GetTextElementEnumerator(unit.Text);
                        while (enumerator.MoveNext())
                        {
                            var gText = enumerator.GetTextElement();
                            if (WarmOne(gText, weight, preferJapanese: false))
                                return;
                            if (nextShot.PreferJapaneseFont && WarmOne(gText, weight, preferJapanese: true))
                                return;
                        }
                    }
                    else
                    {
                        var isJp = unit.Text.Length > 0 && unit.Text[0] is (>= '\u3040' and <= '\u30FF');
                        if (WarmOne(unit.Text, weight, isJp))
                            return;
                        if (nextShot.PreferJapaneseFont != isJp && WarmOne(unit.Text, weight, nextShot.PreferJapaneseFont))
                            return;
                    }
                }
            }
        }
    }

    private static int ResolveClusterWeight(KomaShot shot, KomaClusterSpec cluster) =>
        shot.Composition switch
        {
            KomaCompositionKind.StencilSlash => 900,
            KomaCompositionKind.StaircasePivot => cluster.Role switch
            {
                KomaClusterRole.Hero => 900,
                KomaClusterRole.Tail => 700,
                _ => 800,
            },
            _ => cluster.Role == KomaClusterRole.Hero ? 900 : 800,
        };

    private void DrawBackdrop(GpuDevice gpu, in KomaPalette palette, PixelSize size)
    {
        gpu.SetBlend(GpuBlend.None);
        gpu.SetStencil(GpuStencil.Disabled);
        var s = _backdropShader!;
        s.Set("uPaperColor", palette.Paper);
        s.Set("uEdgeColor", palette.PaperEdge);
        s.Set("uInkColor", palette.Ink);
        s.Set("uAccentColor", palette.Accent);
        s.Set("uResolution", size.Width, size.Height);
        s.Set("uCameraShift", _camera.BackdropShift);
        s.Set("uTime", (float)_time);
        s.Set("uBass", _musicState.Bass);
        s.Set("uBeat", MathF.Max(_musicState.BeatImpulse, _camera.HeroPulse));
        s.Set("uIsDark", ComputeDarkWeight(palette));
        s.SetTexture("uSpectrum", _spectrumTexture?.Texture);
        gpu.DrawFullscreen(s);
        Device.Primitives.RecordExternalDrawCalls(1);
    }

    /// <summary>
    /// 3D 动感空间层：通过 Engine.InstancedPrimitives3D 硬件实例化单批渲染空间悬浮碎片 + 3D 径向速度线隧道。
    /// </summary>
    private void DrawKineticBackground3D(GpuDevice gpu, in KomaPalette palette)
    {
        _vectorVertices.Clear();
        _instanced3D?.Clear();
        var basePos = _camera.Target;
        var anchorIdx = Math.Max(0, _activeShotIndex);

        // A. 3D 空间悬浮旋转碎片（通过 OpenGL 3.3 glDrawArraysInstanced 硬件实例化单批提交）
        for (var i = 0; i < 24; i++)
        {
            var r = new DeterministicRandom((uint)((anchorIdx * 131 + i) * 7919 + 17));
            var rx = r.NextSingle() * 1600f - 800f;
            var ry = r.NextSingle() * 960f - 480f;
            var rz = r.NextSingle() * 1400f - 900f;
            var drift = (float)(_time * (0.6 + r.NextSingle() * 1.4));
            var center = basePos + new Vector3(
                rx + MathF.Sin(drift) * 35f,
                ry + MathF.Cos(drift * 0.8f) * 28f,
                rz);

            var sz = 10f + r.NextSingle() * 24f;
            var isAccent = (i % 4 == 0);
            var col = WithAlpha(isAccent ? palette.Accent : palette.Ink, isAccent ? 0.52f : 0.14f);
            var spin = Quaternion.CreateFromYawPitchRoll(drift * 1.1f, drift * 0.7f, drift * 0.9f);
            if (_instanced3D is not null)
            {
                if ((i & 1) == 0) _instanced3D.AddTriangle(center, sz, spin, col);
                else _instanced3D.AddQuad(center, new Vector2(sz * 1.6f, sz * 0.45f), spin, col);
            }
        }

        if (_instanced3D is not null)
            Device.Primitives.RecordExternalDrawCalls(_instanced3D.Flush(_camera.ViewProj));

        // B. 高速 3D 速度线隧道（甩镜、穿镜、主角脉动或强鼓点时爆发）
        var speedEnergy = MathF.Max(_camera.TransitionVelocity, MathF.Max(_camera.HeroPulse * 0.75f, _musicState.BeatImpulse * 0.75f));
        if (speedEnergy > 0.08f)
        {
            const int streakCount = 34;
            for (var i = 0; i < streakCount; i++)
            {
                var angle = (i / (float)streakCount) * MathF.PI * 2f + MathF.Sin(anchorIdx * 2.1f) * 0.4f;
                var r = new DeterministicRandom((uint)(i * 3571 + anchorIdx * 97 + 13));
                var radius = 260f + r.NextSingle() * 440f;
                var zHead = -180f + ((float)(_time * 1800.0) + r.NextSingle() * 1200f) % 1200f - 500f;
                var len = (180f + r.NextSingle() * 320f) * (0.4f + speedEnergy * 0.9f);

                var dir = _camera.Right * MathF.Cos(angle) + _camera.Down * MathF.Sin(angle);
                var pA = _camera.Target + dir * radius + _camera.Forward * zHead;
                var pB = pA - _camera.Forward * len;
                var isAccent = (i % 5 == 0);
                var thickness = (isAccent ? 3.8f : 2.2f) * (0.5f + speedEnergy * 0.7f);
                var col = WithAlpha(isAccent ? palette.Accent : palette.Ink, speedEnergy * (isAccent ? 0.52f : 0.24f));
                AddWorldLine3D(pA, pB, thickness, col);
            }
        }

        FlushVectors(gpu);
    }

    private void RenderShot(GpuDevice gpu, KomaShot shot, KomaShotLayout layout, in KomaPalette palette, int shotIndex)
    {
        var isRetiring = shotIndex < _activeShotIndex;
        var isPreview = shotIndex > _activeShotIndex;

        var exitProgress = 0f;
        if (isRetiring)
        {
            var exitStart = Math.Min(shot.EndTime, _song.Program.Shots[_activeShotIndex].StartTime);
            var exitDur = shot.Exit switch
            {
                KomaExitKind.ShatterExplode => 0.56,
                KomaExitKind.GuillotineSplit => 0.46,
                KomaExitKind.HyperZoomPast => 0.50,
                KomaExitKind.GlitchRip => 0.42,
                _ => 0.48,
            };
            exitProgress = (float)Math.Clamp((_time - exitStart) / exitDur, 0.0, 1.0);
            if (exitProgress >= 1f) return;
        }

        var previewAlpha = isPreview
            ? (float)Math.Clamp(1.0 - (shot.StartTime - _time) / 0.35, 0.0, 1.0) * 0.22f
            : 1f;

        // 退场特效：GuillotineSplit（硬件模板一刀斜斩！上半画飞向左上，下半画飞向右下，接缝爆出点睛刀光）
        if (isRetiring && shot.Exit == KomaExitKind.GuillotineSplit)
        {
            RenderGuillotineSplitExit(gpu, shot, layout, palette, exitProgress);
            return;
        }

        // 构图特效：StencilSlash（跨斜切带正反极性同屏撕裂）
        if (layout.StencilCut.Enabled && !isPreview)
        {
            var slashEnter = MotionPrimitives.SilkInOut(Math.Clamp((_time - shot.StartTime) / 0.38, 0.0, 1.0));
            var slashAlpha = (1f - exitProgress) * slashEnter;
            if (slashAlpha > 0.01f)
            {
                gpu.Clear(null, stencil: true);
                gpu.SetColorWrite(false);
                gpu.SetStencil(GpuStencil.WriteOne);
                _vectorVertices.Clear();
                AddStencilBandQuad(shot, layout.StencilCut, slashEnter, EffectColor.White);
                FlushVectors(gpu);
                gpu.SetColorWrite(true);

                gpu.SetStencil(GpuStencil.NotEqualOne);
                RenderShotLayers(gpu, shot, layout, palette, exitProgress, previewAlpha, isRetiring, isPreview, Vector2.Zero);

                var inverted = palette.Inverted();
                gpu.SetStencil(GpuStencil.EqualOne);
                _vectorVertices.Clear();
                AddStencilBandQuad(shot, layout.StencilCut, slashEnter, WithAlpha(inverted.Paper, slashAlpha));
                FlushVectors(gpu);
                RenderShotLayers(gpu, shot, layout, inverted, exitProgress, previewAlpha, isRetiring, isPreview, Vector2.Zero);

                gpu.SetStencil(GpuStencil.Disabled);
                _vectorVertices.Clear();
                AddStencilSeamLines(shot, layout.StencilCut, slashEnter, WithAlpha(palette.Accent, 0.96f * slashAlpha));
                FlushVectors(gpu);
                return;
            }
        }

        RenderShotLayers(gpu, shot, layout, palette, exitProgress, previewAlpha, isRetiring, isPreview, Vector2.Zero);
    }

    /// <summary>
    /// 斜切斩断退场：用硬件模板把整句从斜对角劈成两半，各自沿切线反向加速抽离 + 刀锋闪光！
    /// </summary>
    private void RenderGuillotineSplitExit(
        GpuDevice gpu,
        KomaShot shot,
        KomaShotLayout layout,
        in KomaPalette palette,
        float exitProgress)
    {
        var slide = (float)EffectEasing.EaseInOutCubic(exitProgress);
        var angle = (shot.Index & 1) == 0 ? -0.34f : 0.34f;
        var dir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
        var perp = new Vector2(-dir.Y, dir.X);
        var sepDist = slide * 440f;
        var gapOpen = slide * 28f;

        // 上半边模板
        gpu.Clear(null, stencil: true);
        gpu.SetColorWrite(false);
        gpu.SetStencil(GpuStencil.WriteOne);
        _vectorVertices.Clear();
        AddHalfPlaneQuad(shot, dir, -perp, 1800f);
        FlushVectors(gpu);
        gpu.SetColorWrite(true);

        gpu.SetStencil(GpuStencil.EqualOne);
        RenderShotLayers(gpu, shot, layout, palette, exitProgress * 0.45f, 1f - exitProgress * 0.85f,
            isRetiring: true, isPreview: false, stageShift2D: -dir * sepDist - perp * gapOpen);

        // 下半边模板（NotEqualOne）
        gpu.SetStencil(GpuStencil.NotEqualOne);
        RenderShotLayers(gpu, shot, layout, palette, exitProgress * 0.45f, 1f - exitProgress * 0.85f,
            isRetiring: true, isPreview: false, stageShift2D: dir * sepDist + perp * gapOpen);

        gpu.SetStencil(GpuStencil.Disabled);

        // 精致细刃切缝微光
        var flash = MathF.Sin(exitProgress * MathF.PI);
        if (flash > 0.02f)
        {
            _vectorVertices.Clear();
            AddLine2D(shot, -dir * 1200f, dir * 1200f, 4.5f * flash, 140f, WithAlpha(palette.Accent, flash * 0.78f));
            AddLine2D(shot, -dir * 1200f, dir * 1200f, 1.8f * flash, 144f, WithAlpha(palette.Paper, flash * 0.85f));
            FlushVectors(gpu);
        }
    }

    private void RenderShotLayers(
        GpuDevice gpu,
        KomaShot shot,
        KomaShotLayout layout,
        in KomaPalette palette,
        float exitProgress,
        float previewAlpha,
        bool isRetiring,
        bool isPreview,
        Vector2 stageShift2D)
    {
        var dissolve = isRetiring && shot.Exit == KomaExitKind.InkBurnDissolve ? exitProgress : 0f;
        var glitch = isRetiring && shot.Exit == KomaExitKind.GlitchRip ? exitProgress * 1.9f : 0f;
        var fadeMul = isRetiring
            ? (shot.Exit == KomaExitKind.ShatterExplode
                ? MathF.Pow(1f - exitProgress, 1.15f)
                : MathF.Pow(1f - exitProgress, 1.35f))
            : previewAlpha;

        if (fadeMul <= 0.005f) return;

        // 1. 构图巨型弧线
        if (layout.HorizonArc is { } arc)
        {
            _vectorVertices.Clear();
            var arcEnter = (float)EffectEasing.ExpoOut(Math.Clamp((_time - shot.StartTime + 0.08) / 0.32, 0.0, 1.0));
            var arcScale = isRetiring ? 1f + exitProgress * 0.35f : 1f;
            var arcColor = WithAlpha(arc.UseAccent ? palette.Accent : palette.Ink, fadeMul * 0.95f);
            AddHorizonArc(shot, arc with { Center = arc.Center + stageShift2D, Radius = arc.Radius * arcScale }, arcEnter, arcColor);
            FlushVectors(gpu);
        }

        // 2. 主角词到位时的轻盈平面涟漪（极细同心圆线与放射刻度，移除沉重砸屏冲击波）
        if (!isPreview && !isRetiring)
        {
            var sinceHero = _time - shot.HeroHitTime;
            if (sinceHero >= 0.0 && sinceHero < 0.52)
                DrawHeroGraphicRipple(gpu, shot, layout, palette, (float)(sinceHero / 0.52));
        }

        // 3. 退场 3D 炸裂碎片粒子（ShatterExplode / InkBurnDissolve）
        if (isRetiring && shot.Exit is KomaExitKind.ShatterExplode or KomaExitKind.InkBurnDissolve)
            DrawExitShards3D(gpu, shot, layout, palette, exitProgress);

        // 4. 背后 3x 巨型淡描边底字（随歌词节奏轻柔展开）
        if (layout.GhostWatermark is { } ghost)
        {
            _glyphVertices.Clear();
            var gEnter = (float)EffectEasing.CubicBezier(0.16, 1.0, 0.30, 1.0, Math.Clamp((_time - shot.StartTime) / 0.48, 0.0, 1.0));
            var ghostScale = 0.88f + 0.12f * gEnter;
            var explodePush = isRetiring && shot.Exit == KomaExitKind.ShatterExplode ? exitProgress * 280f : 0f;
            var worldCenter = KomaCamera.LocalToWorld(shot, ghost.Position + stageShift2D, ghost.DepthOffset + explodePush);
            var defocus = KomaCamera.ComputeDefocus(_camera, worldCenter) * 0.55f + (isRetiring ? exitProgress * 0.5f : 0f);
            var gRot = Quaternion.CreateFromYawPitchRoll(
                isRetiring ? exitProgress * 0.8f : 0f,
                0f,
                ghost.Rotation + (isRetiring ? exitProgress * 0.45f : 0f));

            EmitGlyph3D(
                shot,
                ghost with { Position = ghost.Position + stageShift2D, FontSize = ghost.FontSize * (ghostScale + _camera.HeroPulse * 0.04f), DepthOffset = ghost.DepthOffset + explodePush },
                localRotation3D: gRot,
                mode: 2f,
                strokeWidth: 0.036f,
                sweep: 1f,
                defocus: defocus,
                dissolve: dissolve * 0.9f,
                glitch: glitch * 0.6f,
                accentPulse: 0f,
                fillColor: WithAlpha(palette.GhostInk, fadeMul * gEnter * (palette.IsDark ? 0.56f : 0.70f)),
                strokeColor: palette.Paper,
                posOffset: Vector2.Zero);
            FlushGlyphs(gpu, palette);
        }

        // 5. 倾斜纸卡（支持入场 3D 翻折/弹砸 + 退场炸散）
        if (layout.Cards.Count > 0)
        {
            _vectorVertices.Clear();
            for (var ci = 0; ci < layout.Cards.Count; ci++)
            {
                var card = layout.Cards[ci];
                var cT = Math.Clamp((_time - card.StartTime + 0.05) / 0.24, 0.0, 1.0);
                if (cT <= 0.005) continue;
                var cEnter = (float)EffectEasing.SoftBack(cT, 1.65);
                var shift = stageShift2D;
                var rot = card.Rotation;
                var zOff = card.DepthOffset;

                if (isRetiring && shot.Exit == KomaExitKind.ShatterExplode)
                {
                    var dir = (ci & 1) == 0 ? new Vector2(-1f, -0.7f) : new Vector2(1f, 0.8f);
                    shift += dir * exitProgress * 360f;
                    rot += ((ci & 1) == 0 ? -1f : 1f) * exitProgress * 1.4f;
                    zOff += exitProgress * 240f;
                }
                else if (isRetiring && shot.Exit == KomaExitKind.HyperZoomPast)
                {
                    zOff += exitProgress * exitProgress * 640f;
                }

                AddEditorialCard(shot, card with { Center = card.Center + shift, Rotation = rot, DepthOffset = zOff }, cEnter, palette, fadeMul);
            }
            FlushVectors(gpu);
        }

        // 6. 贴字微装饰件
        if (layout.Ornaments.Count > 0)
        {
            _vectorVertices.Clear();
            for (var oi = 0; oi < layout.Ornaments.Count; oi++)
            {
                var orn = layout.Ornaments[oi];
                var oEnter = (float)Math.Clamp((_time - orn.StartTime + 0.03) / 0.22, 0.0, 1.0);
                if (oEnter <= 0.005f) continue;
                var shift = stageShift2D;
                var zOff = orn.DepthOffset;
                if (isRetiring && shot.Exit == KomaExitKind.ShatterExplode)
                {
                    var ang = oi * 1.73f;
                    shift += new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * exitProgress * 420f;
                    zOff += exitProgress * 260f;
                }
                AddOrnament(shot, orn with { Position = orn.Position + shift, DepthOffset = zOff }, oEnter, palette, fadeMul);
            }
            FlushVectors(gpu);
        }

        // 7. 逐字 3D SDF 主体字形 + 华丽入场多重残影 + 炸裂 3D 翻滚退场
        _glyphVertices.Clear();
        _vectorVertices.Clear();

        foreach (var g in layout.Glyphs)
        {
            var elapsed = _time - g.StartTime;
            var dur = Math.Max(0.06, g.EndTime - g.StartTime);

            // 预告态设计：ElasticDriftSnap 轻柔景深漂浮预告；InkBloomUnfurl 提前平滑勾勒细空心线框；
            // 其余丝滑遮罩/翻折/滑移模式保持画布干净，等待卡点瞬间优雅流动显露
            if (!isPreview && elapsed < 0)
            {
                if (shot.Entrance == KomaEntranceKind.ElasticDriftSnap && _time >= shot.StartTime - 0.18)
                {
                    EmitScatteredPreGlyph(shot, g, palette, stageShift2D, fadeMul);
                }
                else if (shot.Entrance == KomaEntranceKind.InkBloomUnfurl && elapsed >= -0.24)
                {
                    var preU = (float)Math.Clamp((elapsed + 0.24) / 0.24, 0.0, 1.0);
                    var preEase = (float)EffectEasing.CubicOut(preU);
                    var prePos = g.Position + stageShift2D;
                    var preRot = Quaternion.CreateFromYawPitchRoll(0f, 0f, g.Rotation);
                    EmitGlyph3D(shot, g with { Position = prePos, FontSize = g.FontSize * (0.94f + 0.06f * preEase) },
                        preRot, mode: 2f, strokeWidth: 0.032f,
                        sweep: 1f, defocus: (1f - preEase) * 0.16f, dissolve: 0f, glitch: 0f, accentPulse: 0f,
                        fillColor: WithAlpha(palette.MutedInk, 0.36f * preEase * fadeMul), strokeColor: palette.Paper, posOffset: Vector2.Zero);
                }
                continue;
            }

            // 6 种丝滑 AE 级入场编排（零生硬印章砸屏，强调速度剪切、无痕遮罩切缝、3D 折纸、有机墨浪与拉帘轨道）
            var enterDur = shot.Entrance switch
            {
                KomaEntranceKind.MaskSlideUp => 0.34,
                KomaEntranceKind.RibbonUnfold => 0.38,
                KomaEntranceKind.KineticGlide => 0.36,
                KomaEntranceKind.InkBloomUnfurl => 0.34,
                KomaEntranceKind.ShutterSweep => 0.32,
                _ => 0.40,
            };
            var hitT = isPreview ? 1.0 : Math.Clamp(elapsed / enterDur, 0.0, 1.0);
            // AE 黄金减速曲线：起势利落、收尾极长极丝滑
            var liquid = (float)EffectEasing.CubicBezier(0.16, 1.0, 0.30, 1.0, hitT);
            var inv = 1f - liquid;
            var sign = (g.OrderInShot & 1) == 0 ? 1f : -1f;

            var posOffset = stageShift2D;
            var zOffset = 0f;
            var scaleX = 1f;
            var scaleY = 1f;
            var skewX = 0f;
            var pitch = 0f;
            var yaw = 0f;
            var roll = g.Rotation;
            var enterDefocus = 0f;
            var enterAlpha = 1f;
            var trailStrength = 0f;
            var trailOffset2D = Vector2.Zero;
            var maskVec = Vector4.Zero;
            var customSweep = -1f;

            if (!isPreview)
            {
                switch (shot.Entrance)
                {
                    case KomaEntranceKind.MaskSlideUp:
                    {
                        // 无痕切缝滑出：沿字形自身纵轴从隐形基准切缝中平滑升起 + 轻微速度拉伸与切线亮痕
                        var slideDown = Rotate2D(new Vector2(0f, g.FontSize * 0.86f), g.Rotation);
                        posOffset += slideDown * inv;
                        scaleY = 1f + inv * 0.12f;
                        skewX = inv * 0.11f * sign;
                        var clipVal = 1.04f - inv * 0.90f;
                        maskVec = new Vector4(1f, clipVal, inv * 0.72f, 0f);
                        customSweep = 1f;

                        // 在隐形基准切缝处闪过一道极细 1.8px 亮线，字形升完后同步消隐
                        var slitAlpha = MathF.Sin((float)hitT * MathF.PI);
                        if (slitAlpha > 0.02f)
                        {
                            var slitHalf = g.FontSize * 0.56f * (0.4f + 0.6f * slitAlpha);
                            var slitCenter = g.Position + stageShift2D + Rotate2D(new Vector2(0f, g.FontSize * 0.50f), g.Rotation);
                            var slitDir = Rotate2D(new Vector2(1f, 0f), g.Rotation);
                            AddLine2D(shot, slitCenter - slitDir * slitHalf, slitCenter + slitDir * slitHalf,
                                1.8f, g.DepthOffset + 6f, WithAlpha(palette.Accent, slitAlpha * 0.82f * fadeMul));
                        }
                        break;
                    }

                    case KomaEntranceKind.RibbonUnfold:
                    {
                        // 3D 丝带折纸展开：像精致纸卡绕前沿 72° 平滑翻平 + 柔和淡入消除硬跳
                        yaw = inv * 1.26f * sign;
                        pitch = inv * 0.24f;
                        posOffset += Rotate2D(new Vector2(-36f * sign, 14f), g.Rotation) * inv;
                        zOffset = MathF.Sin((float)hitT * MathF.PI) * 32f;
                        skewX = inv * 0.14f * -sign;
                        enterAlpha = (float)Math.Clamp(hitT / 0.24, 0.0, 1.0);
                        trailStrength = inv * 0.75f;
                        trailOffset2D = Rotate2D(new Vector2(-18f * sign, 0f), g.Rotation);
                        customSweep = 1f;
                        break;
                    }

                    case KomaEntranceKind.KineticGlide:
                    {
                        // 惯性丝滑滑移：沿词组切线顺滑滑入 + 明显速度剪切形变（动时前倾、停时回正）+ 双细线残影
                        var glideDir = Rotate2D(new Vector2(-sign, 0f), g.Rotation);
                        posOffset += glideDir * (inv * 240f);
                        skewX = sign * inv * 0.28f;
                        enterAlpha = (float)Math.Clamp(hitT / 0.20, 0.0, 1.0);
                        enterDefocus = inv * 0.22f;
                        trailStrength = inv * 0.92f;
                        trailOffset2D = glideDir * 44f;
                        customSweep = 1f;
                        break;
                    }

                    case KomaEntranceKind.InkBloomUnfurl:
                    {
                        // 版画墨韵晕开：由提前勾勒的空心线框在卡点瞬间被斜向有机墨浪灌满实心 + 轻盈浮升
                        var bloomScale = 0.98f + MathF.Sin((float)hitT * MathF.PI) * 0.045f;
                        scaleX = bloomScale;
                        scaleY = bloomScale;
                        zOffset = MathF.Sin((float)hitT * MathF.PI) * 24f;
                        maskVec = new Vector4(3f, 0f, 0.92f, 0f);
                        customSweep = (float)EffectEasing.CubicBezier(0.22, 1.0, 0.36, 1.0, hitT);
                        break;
                    }

                    case KomaEntranceKind.ShutterSweep:
                    {
                        // 优雅光刃轨道遮罩揭示：文字沿细光刃平滑像素级显露（移除扫屏粗黑矩形，消除闪烁感）
                        var tSweep = (float)hitT;
                        var reveal = MotionPrimitives.LiquidOut(tSweep);
                        var revealX = MathF.Max(0f, reveal * 1.06f);
                        maskVec = new Vector4(2f, revealX, 0f, 0f);
                        customSweep = 1f;

                        var edgeAlpha = MathF.Sin(tSweep * MathF.PI);
                        if (edgeAlpha > 0.03f)
                        {
                            var edgeX = (reveal - 0.5f) * g.FontSize * 1.04f;
                            var edgePos = g.Position + stageShift2D + Rotate2D(new Vector2(edgeX, 0f), g.Rotation);
                            AddRotatedRect3D(shot, edgePos, new Vector2(3.6f, g.FontSize * 0.96f),
                                g.Rotation, g.DepthOffset + 10f, WithAlpha(palette.Accent, fadeMul * edgeAlpha * 0.82f));
                        }
                        break;
                    }

                    case KomaEntranceKind.ElasticDriftSnap:
                    {
                        // 3D 景深悬浮归位：优雅的光学拉焦归位（比乱序弹跳柔和高级得多）
                        var sr = new DeterministicRandom((uint)(g.OrderInShot * 4999 + shot.Index * 71 + 9));
                        var sOff = new Vector2(sr.NextSingle() * 240f - 120f, sr.NextSingle() * 180f - 90f);
                        var sZ = sr.NextSingle() * 280f - 140f;
                        posOffset += sOff * inv;
                        zOffset = sZ * inv;
                        yaw = (sr.NextSingle() * 0.65f - 0.325f) * inv;
                        pitch = (sr.NextSingle() * 0.45f - 0.225f) * inv;
                        roll += (sr.NextSingle() * 0.48f - 0.24f) * inv;
                        enterDefocus = inv * 0.52f;
                        enterAlpha = 0.22f + 0.78f * liquid;
                        customSweep = 1f;
                        break;
                    }
                }

                // 延音柔和呼吸
                if (elapsed > enterDur && elapsed < dur)
                {
                    var breathScale = 1f + MathF.Sin((float)((elapsed - enterDur) * 5.2)) * 0.018f * (0.4f + _musicState.Vocal);
                    scaleX *= breathScale;
                    scaleY *= breathScale;
                }
            }

            // 5 种炸裂退场 3D 动力学
            var exitDefocus = 0f;
            if (isRetiring)
            {
                var ex2 = exitProgress * exitProgress;
                switch (shot.Exit)
                {
                    case KomaExitKind.ShatterExplode:
                    {
                        var er = new DeterministicRandom((uint)(g.OrderInShot * 6133 + shot.Index * 53 + 3));
                        var ang = er.NextSingle() * MathF.PI * 2f;
                        var spd = 340f + er.NextSingle() * 440f;
                        posOffset += new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * (exitProgress * spd);
                        zOffset += (140f + er.NextSingle() * 380f) * exitProgress;
                        yaw += (er.NextSingle() * 5.0f - 2.5f) * exitProgress;
                        pitch += (er.NextSingle() * 4.5f - 2.25f) * exitProgress;
                        roll += (er.NextSingle() * 4.0f - 2.0f) * exitProgress;
                        exitDefocus = exitProgress * 0.55f;
                        break;
                    }
                    case KomaExitKind.HyperZoomPast:
                        zOffset += ex2 * 780f;
                        posOffset += g.Position * (ex2 * 0.65f);
                        scaleX *= 1f + ex2 * 1.2f;
                        scaleY *= 1f + ex2 * 1.2f;
                        roll += sign * ex2 * 0.35f;
                        exitDefocus = exitProgress * 0.92f;
                        break;

                    case KomaExitKind.GlitchRip:
                        posOffset.X += sign * exitProgress * 220f;
                        break;
                }
            }

            var sweep = isPreview ? 0f : (customSweep >= 0f ? customSweep : (float)EffectEasing.ExpoOut(Math.Clamp(elapsed / Math.Min(0.18, Math.Max(0.06, dur * 0.6)), 0.0, 1.0)));
            var accentPulse = isPreview ? 0f : MathF.Exp((float)(-elapsed * 12.0)) * 0.65f;
            var localRot3D = Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll);
            var glyphAlpha = fadeMul * enterAlpha;

            var placed = g with
            {
                Position = g.Position + posOffset,
                DepthOffset = g.DepthOffset + zOffset,
            };

            var worldCenter = KomaCamera.LocalToWorld(shot, placed.Position, placed.DepthOffset);
            var rackDefocus = _camera.RackFocusAmount * (isRetiring ? 0.30f : 0.16f);
            var defocus = MathF.Min(1f, MathF.Max(KomaCamera.ComputeDefocus(_camera, worldCenter), MathF.Max(rackDefocus, MathF.Max(enterDefocus, exitDefocus))));

            var (fillCol, strokeCol, mode, strokeW) = placed.Style switch
            {
                KomaGlyphStyle.Outline => (WithAlpha(palette.Ink, glyphAlpha), palette.Paper, 1f, 0.084f),
                KomaGlyphStyle.InvertedSolid => (WithAlpha(palette.Paper, glyphAlpha), palette.Ink, 0f, 0.04f),
                KomaGlyphStyle.AccentSolid => (WithAlpha(palette.Accent, glyphAlpha), palette.Paper, 0f, 0.04f),
                _ => (WithAlpha(palette.Ink, glyphAlpha), palette.Paper, 0f, 0.04f),
            };

            // 精致细线空心残影拖尾（替代厚重糊脸重影，保留丝滑动态残影高级感）
            if (trailStrength > 0.06f && !isRetiring)
            {
                for (var tIdx = 2; tIdx >= 1; tIdx--)
                {
                    var lag = tIdx * 0.52f * trailStrength;
                    var trailColor = tIdx == 1
                        ? WithAlpha(palette.Accent, 0.56f * trailStrength * glyphAlpha)
                        : WithAlpha(palette.MutedInk, 0.34f * trailStrength * glyphAlpha);
                    var trailPlaced = placed with
                    {
                        Position = placed.Position + trailOffset2D * lag,
                        DepthOffset = placed.DepthOffset - 4f * tIdx,
                    };
                    EmitGlyph3D(shot, trailPlaced, localRot3D,
                        mode: 2f,
                        strokeWidth: 0.036f,
                        sweep: 1f,
                        defocus: MathF.Min(1f, defocus + 0.08f * tIdx),
                        dissolve: 0f, glitch: 0f, accentPulse: 0f,
                        fillColor: trailColor, strokeColor: palette.Paper, posOffset: Vector2.Zero,
                        scaleXY: new Vector2(scaleX, scaleY), skewX: skewX * 1.15f, mask: maskVec);
                }
            }

            // GlitchRip 退场双色撕裂残影
            if (isRetiring && shot.Exit == KomaExitKind.GlitchRip)
            {
                var tear = exitProgress * 54f;
                EmitGlyph3D(shot, placed with { Position = placed.Position + new Vector2(-tear, 0) }, localRot3D,
                    mode: 0f, strokeWidth: 0.04f, sweep: 1f, defocus: 0.1f, dissolve: 0f, glitch: glitch * 1.3f, accentPulse: 0f,
                    fillColor: WithAlpha(palette.Accent, glyphAlpha * 0.72f), strokeColor: palette.Paper, posOffset: Vector2.Zero,
                    scaleXY: new Vector2(scaleX, scaleY), skewX: skewX);
            }

            // 柔和接触阴影
            if (sweep > 0.15f && placed.Style != KomaGlyphStyle.InvertedSolid && dissolve < 0.4f)
            {
                EmitGlyph3D(shot, placed, localRot3D,
                    mode: 3f, strokeWidth: 0f, sweep: 1f,
                    defocus: MathF.Min(1f, defocus + 0.12f),
                    dissolve: dissolve, glitch: glitch, accentPulse: 0f,
                    fillColor: WithAlpha(palette.Shadow, palette.Shadow.A * glyphAlpha * sweep),
                    strokeColor: palette.Paper,
                    posOffset: new Vector2(placed.FontSize * 0.052f, placed.FontSize * 0.072f),
                    scaleXY: new Vector2(scaleX, scaleY), skewX: skewX, mask: maskVec);
            }

            // 主体字形
            EmitGlyph3D(shot, placed, localRot3D,
                mode: mode, strokeWidth: strokeW, sweep: sweep,
                defocus: defocus, dissolve: dissolve, glitch: glitch,
                accentPulse: accentPulse, fillColor: fillCol, strokeColor: strokeCol, posOffset: Vector2.Zero,
                scaleXY: new Vector2(scaleX, scaleY), skewX: skewX, mask: maskVec);
        }

        FlushGlyphs(gpu, palette);
        FlushVectors(gpu);
    }

    private void EmitScatteredPreGlyph(KomaShot shot, KomaGlyphPlacement g, in KomaPalette palette, Vector2 stageShift2D, float fadeMul)
    {
        var sr = new DeterministicRandom((uint)(g.OrderInShot * 4999 + shot.Index * 71 + 9));
        var sOff = new Vector2(sr.NextSingle() * 240f - 120f, sr.NextSingle() * 180f - 90f);
        var sZ = sr.NextSingle() * 280f - 140f;
        var drift = MathF.Sin((float)(_time * 2.6 + g.OrderInShot)) * 10f;
        var rot3D = Quaternion.CreateFromYawPitchRoll(sr.NextSingle() * 0.65f - 0.325f, sr.NextSingle() * 0.45f - 0.225f, g.Rotation + sr.NextSingle() * 0.48f - 0.24f);
        EmitGlyph3D(
            shot,
            g with { Position = g.Position + stageShift2D + sOff + new Vector2(0, drift), DepthOffset = g.DepthOffset + sZ },
            rot3D, mode: 2f, strokeWidth: 0.034f, sweep: 1f, defocus: 0.44f, dissolve: 0f, glitch: 0f, accentPulse: 0f,
            fillColor: WithAlpha(palette.MutedInk, 0.24f * fadeMul), strokeColor: palette.Paper, posOffset: Vector2.Zero);
    }

    /// <summary>主角词到位时的轻盈平面细线涟漪与精致放射刻度（替代沉重印章砸屏冲击波）。</summary>
    private void DrawHeroGraphicRipple(GpuDevice gpu, KomaShot shot, KomaShotLayout layout, in KomaPalette palette, float t)
    {
        _vectorVertices.Clear();
        var ease = (float)EffectEasing.CubicBezier(0.16, 1.0, 0.30, 1.0, t);
        var fade = MathF.Pow(1f - t, 1.65f);
        var c = layout.HeroCenter;
        var z = layout.HeroDepth - 18f;

        // 纤细精巧的双层图形波纹环（印刷线宽，不再厚重压画面）
        var rOuter = layout.HeroRadius * (0.65f + ease * 2.35f);
        var rInner = layout.HeroRadius * (0.45f + ease * 1.65f);
        AddArc2D(shot, c, rOuter, MathF.Max(1.0f, 3.2f * fade), 0f, MathF.PI * 2f, z, WithAlpha(palette.MutedInk, fade * 0.55f));
        AddArc2D(shot, c, rInner, MathF.Max(1.0f, 2.4f * fade), 0f, MathF.PI * 2f, z + 3f, WithAlpha(palette.Accent, fade * 0.85f));

        // 8 道极简放射短刻度线
        const int ticks = 8;
        for (var i = 0; i < ticks; i++)
        {
            var ang = (i / (float)ticks) * MathF.PI * 2f + shot.Index * 0.42f;
            var dir = new Vector2(MathF.Cos(ang), MathF.Sin(ang));
            var r0 = layout.HeroRadius * (0.75f + ease * 1.45f);
            var r1 = r0 + layout.HeroRadius * (0.42f * fade);
            var col = (i % 2 == 0) ? WithAlpha(palette.Accent, fade * 0.82f) : WithAlpha(palette.Ink, fade * 0.48f);
            AddLine2D(shot, c + dir * r0, c + dir * r1, 2.0f * fade + 0.6f, z + 5f, col);
        }

        FlushVectors(gpu);
    }

    /// <summary>退场炸裂时通过 Engine.InstancedPrimitives3D 硬件实例化单批发射的 3D 翻滚碎片与灰烬粒子。</summary>
    private void DrawExitShards3D(GpuDevice gpu, KomaShot shot, KomaShotLayout layout, in KomaPalette palette, float exitProgress)
    {
        if (_instanced3D is null) return;
        _instanced3D.Clear();
        var fade = 1f - exitProgress;
        var isBurn = shot.Exit == KomaExitKind.InkBurnDissolve;
        const int count = 36;
        for (var i = 0; i < count; i++)
        {
            var r = new DeterministicRandom((uint)(shot.Index * 311 + i * 977 + 5));
            var origin = new Vector2(r.NextSingle() * 520f - 260f, r.NextSingle() * 300f - 150f);
            var ang = r.NextSingle() * MathF.PI * 2f;
            var vel = isBurn
                ? new Vector2(r.NextSingle() * 140f - 70f, -(180f + r.NextSingle() * 260f))
                : new Vector2(MathF.Cos(ang), MathF.Sin(ang)) * (260f + r.NextSingle() * 520f);
            var pos2D = origin + vel * exitProgress;
            var z = (isBurn ? 40f : 120f + r.NextSingle() * 440f) * exitProgress;
            var world = KomaCamera.LocalToWorld(shot, pos2D, z);
            var spin = Quaternion.CreateFromYawPitchRoll(exitProgress * (r.NextSingle() * 8f - 4f), exitProgress * 5f, ang + exitProgress * 6f);
            var sz = (isBurn ? 8f + r.NextSingle() * 12f : 14f + r.NextSingle() * 28f) * (0.35f + fade * 0.65f);
            var isAcc = isBurn ? (i % 2 == 0) : (i % 3 == 0);
            var col = WithAlpha(isAcc ? palette.Accent : palette.Ink, fade * 0.92f);
            if ((i & 1) == 0) _instanced3D.AddTriangle(world, sz, spin, col);
            else _instanced3D.AddQuad(world, new Vector2(sz * 1.5f, sz * 0.45f), spin, col);
        }
        Device.Primitives.RecordExternalDrawCalls(_instanced3D.Flush(_camera.ViewProj));
    }

    private void DrawEditorialFolioStamp(GpuDevice gpu, in KomaPalette palette)
    {
        if (_activeShotIndex < 0 || _song.Program.Shots.Count == 0) return;

        var label = $"{_activeShotIndex + 1:D2} / {_song.Program.Shots.Count:D2}";
        var title = _song.Metadata.Title;
        if (!string.IsNullOrWhiteSpace(title))
            label = $"{label}  {title.Trim()}";
        if (label.Length > 26)
            label = label[..26];

        _glyphVertices.Clear();
        // 直接复用 Engine.Camera3D 的焦平面可视半宽/半高，确保在 16:10 / 4:3 等任意窗口下页码永不裁边
        var extents = _camera.Frame.FocusHalfExtents;
        var cursorX = -extents.X + 34f;
        var y = extents.Y - 34f;
        var fontSize = 15f;
        var stampColor = WithAlpha(palette.MutedInk, 0.58f);

        foreach (var ch in label)
        {
            var s = ch.ToString();
            var m = _atlas!.GetOrAdd(s, _song.Theme.FontFamily, 600);
            if (m.HasPixels)
            {
                var p = new KomaGlyphPlacement(s, new Vector2(cursorX + m.Advance * fontSize * 0.5f, y),
                    fontSize, 600, 0f, KomaGlyphStyle.Solid, 0, 1, 0, 0, false, 0f);
                EmitScreenPinnedGlyph(p, m, stampColor, palette.Paper);
            }
            cursorX += MathF.Max(0.32f, m.Advance) * fontSize * 1.05f;
        }
        FlushGlyphs(gpu, palette);
    }

    private void EmitScreenPinnedGlyph(KomaGlyphPlacement g, VectorGlyphMetrics m, EffectColor fill, EffectColor paper)
    {
        var center = _camera.Eye + _camera.Forward * _camera.FocusDistance
                   + _camera.Right * g.Position.X
                   + _camera.Down * g.Position.Y;

        var ox = m.Advance * 0.5f;
        var oy = m.FontVerticalCenter;
        var minX = (m.QuadMin.X - ox) * g.FontSize;
        var maxX = (m.QuadMax.X - ox) * g.FontSize;
        var minY = (m.QuadMin.Y - oy) * g.FontSize;
        var maxY = (m.QuadMax.Y - oy) * g.FontSize;

        var p0 = center + _camera.Right * minX + _camera.Down * minY;
        var p1 = center + _camera.Right * maxX + _camera.Down * minY;
        var p2 = center + _camera.Right * maxX + _camera.Down * maxY;
        var p3 = center + _camera.Right * minX + _camera.Down * maxY;

        var fillVec = fill.ToVector4();
        var strokeVec = paper.ToVector4();
        var parms = new Vector4(0f, 0.04f, 1f, 0f);
        var fx = Vector4.Zero;
        var mask = Vector4.Zero;

        _glyphVertices.Add(new KomaGlyphVertex(p0, new Vector2(m.UvMin.X, m.UvMin.Y), new Vector2(0, 0), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p1, new Vector2(m.UvMax.X, m.UvMin.Y), new Vector2(1, 0), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p2, new Vector2(m.UvMax.X, m.UvMax.Y), new Vector2(1, 1), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p0, new Vector2(m.UvMin.X, m.UvMin.Y), new Vector2(0, 0), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p2, new Vector2(m.UvMax.X, m.UvMax.Y), new Vector2(1, 1), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p3, new Vector2(m.UvMin.X, m.UvMax.Y), new Vector2(0, 1), fillVec, strokeVec, parms, fx, mask));
    }

    /// <summary>支持每个单字独立 3D 四元数旋转、非均匀拉伸、速度剪切形变（Skew）与像素级轨道遮罩的 SDF 字形顶点发射器。</summary>
    private void EmitGlyph3D(
        KomaShot shot,
        KomaGlyphPlacement g,
        Quaternion localRotation3D,
        float mode,
        float strokeWidth,
        float sweep,
        float defocus,
        float dissolve,
        float glitch,
        float accentPulse,
        EffectColor fillColor,
        EffectColor strokeColor,
        Vector2 posOffset,
        Vector2? scaleXY = null,
        float skewX = 0f,
        Vector4 mask = default)
    {
        var m = _atlas!.GetOrAdd(g.Glyph, _song.Theme.FontFamily, g.FontWeight, shot.PreferJapaneseFont);
        if (!m.HasPixels) return;

        var sc = scaleXY ?? Vector2.One;
        // 横排词组统一对齐字体的 Ascent/Descent 排印基线中轴（杜绝 `降らせ` / `てあげ` 上下跳动）；单字竖排与大底字按墨迹居中
        var ox = g.AlignToBaseline ? m.Advance * 0.5f : (m.InkMin.X + m.InkMax.X) * 0.5f;
        var oy = g.AlignToBaseline ? m.FontVerticalCenter : (m.InkMin.Y + m.InkMax.Y) * 0.5f;
        var minX = (m.QuadMin.X - ox) * g.FontSize * sc.X;
        var maxX = (m.QuadMax.X - ox) * g.FontSize * sc.X;
        var minY = (m.QuadMin.Y - oy) * g.FontSize * sc.Y;
        var maxY = (m.QuadMax.Y - oy) * g.FontSize * sc.Y;

        var stageRot = KomaCamera.StageRotation(shot);
        var centerLocal = new Vector3(g.Position.X + posOffset.X, g.Position.Y + posOffset.Y, g.DepthOffset);

        Vector3 ToWorld(float lx, float ly)
        {
            var shearedX = lx + ly * skewX;
            var rotated = Vector3.Transform(new Vector3(shearedX, ly, 0f), localRotation3D);
            return shot.StagePosition + Vector3.Transform(centerLocal + rotated, stageRot);
        }

        var p0 = ToWorld(minX, minY);
        var p1 = ToWorld(maxX, minY);
        var p2 = ToWorld(maxX, maxY);
        var p3 = ToWorld(minX, maxY);

        var fillVec = fillColor.ToVector4();
        var strokeVec = strokeColor.ToVector4();
        var parms = new Vector4(mode, strokeWidth, sweep, defocus);
        var fx = new Vector4(dissolve, glitch, (g.OrderInShot + 1) * 1.37f + shot.Index * 5.1f, accentPulse);

        _glyphVertices.Add(new KomaGlyphVertex(p0, new Vector2(m.UvMin.X, m.UvMin.Y), new Vector2(0, 0), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p1, new Vector2(m.UvMax.X, m.UvMin.Y), new Vector2(1, 0), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p2, new Vector2(m.UvMax.X, m.UvMax.Y), new Vector2(1, 1), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p0, new Vector2(m.UvMin.X, m.UvMin.Y), new Vector2(0, 0), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p2, new Vector2(m.UvMax.X, m.UvMax.Y), new Vector2(1, 1), fillVec, strokeVec, parms, fx, mask));
        _glyphVertices.Add(new KomaGlyphVertex(p3, new Vector2(m.UvMin.X, m.UvMax.Y), new Vector2(0, 1), fillVec, strokeVec, parms, fx, mask));
    }

    private void AddEditorialCard(KomaShot shot, KomaCardPlacement card, float enter, in KomaPalette palette, float fadeMul)
    {
        var size = card.Size * Math.Clamp(0.84f + 0.16f * enter, 0.1f, 1.2f);
        var alpha = Math.Clamp(enter, 0f, 1f) * fadeMul;

        for (var s = 2; s >= 0; s--)
        {
            var pad = 4f + s * 6f;
            var shAlpha = palette.Shadow.A * alpha * (0.44f - s * 0.11f);
            AddRotatedRect3D(
                shot,
                card.Center + new Vector2(6f + s * 2f, 8f + s * 2f),
                size + new Vector2(pad, pad),
                card.Rotation,
                card.DepthOffset - 4f,
                WithAlpha(palette.Shadow, shAlpha));
        }

        var fill = card.FilledInk ? WithAlpha(palette.Ink, alpha * 0.97f) : WithAlpha(palette.Paper, alpha * 0.95f);
        AddRotatedRect3D(shot, card.Center, size, card.Rotation, card.DepthOffset, fill);

        var borderCol = WithAlpha(card.FilledInk ? palette.Accent : palette.Ink, alpha * (card.FilledInk ? 0.92f : 0.82f));
        var hw = size.X * 0.5f;
        var hh = size.Y * 0.5f;
        var c0 = card.Center + Rotate2D(new Vector2(-hw, -hh), card.Rotation);
        var c1 = card.Center + Rotate2D(new Vector2(hw, -hh), card.Rotation);
        var c2 = card.Center + Rotate2D(new Vector2(hw, hh), card.Rotation);
        var c3 = card.Center + Rotate2D(new Vector2(-hw, hh), card.Rotation);

        if (card.DashedBorder)
        {
            AddDashedLine2D(shot, c0, c1, 2.0f, 9f, 6f, card.DepthOffset + 1f, borderCol);
            AddDashedLine2D(shot, c1, c2, 2.0f, 9f, 6f, card.DepthOffset + 1f, borderCol);
            AddDashedLine2D(shot, c2, c3, 2.0f, 9f, 6f, card.DepthOffset + 1f, borderCol);
            AddDashedLine2D(shot, c3, c0, 2.0f, 9f, 6f, card.DepthOffset + 1f, borderCol);
        }
        else
        {
            AddLine2D(shot, c0, c1, 2.0f, card.DepthOffset + 1f, borderCol);
            AddLine2D(shot, c1, c2, 2.0f, card.DepthOffset + 1f, borderCol);
            AddLine2D(shot, c2, c3, 2.0f, card.DepthOffset + 1f, borderCol);
            AddLine2D(shot, c3, c0, 2.0f, card.DepthOffset + 1f, borderCol);
        }
    }

    private void AddOrnament(KomaShot shot, KomaOrnamentPlacement orn, float enter, in KomaPalette palette, float fadeMul)
    {
        var eased = (float)EffectEasing.ExpoOut(enter);
        var primary = WithAlpha(orn.UseAccent ? palette.Accent : palette.Ink, fadeMul * 0.92f);
        var muted = WithAlpha(palette.MutedInk, fadeMul * 0.68f);

        switch (orn.Kind)
        {
            case KomaOrnamentKind.HatchBars:
            {
                const int bars = 6;
                for (var i = 0; i < bars; i++)
                {
                    var frac = (i / (float)(bars - 1)) - 0.5f;
                    var x = frac * orn.Size.X;
                    var len = orn.Size.Y * (0.76f + 0.24f * MathF.Sin(i * 1.4f + 0.5f)) * eased;
                    var a = orn.Position + Rotate2D(new Vector2(x, -orn.Size.Y * 0.45f), orn.Rotation);
                    var b = orn.Position + Rotate2D(new Vector2(x + frac * 6f, -orn.Size.Y * 0.45f + len), orn.Rotation);
                    AddLine2D(shot, a, b, 3.0f, orn.DepthOffset, WithAlpha(palette.MutedInk, fadeMul * (0.48f + (i % 2) * 0.30f)));
                }
                break;
            }
            case KomaOrnamentKind.DoubleArc:
            {
                var rOuter = MathF.Min(orn.Size.X, orn.Size.Y) * 0.5f * (0.72f + 0.28f * eased);
                var rInner = rOuter * 0.64f;
                var sweep = MathF.PI * 1.08f * eased;
                AddArc2D(shot, orn.Position, rOuter, 2.4f, orn.Rotation, sweep, orn.DepthOffset, WithAlpha(palette.Ink, fadeMul * 0.82f));
                AddArc2D(shot, orn.Position, rInner, 2.4f, orn.Rotation + 0.08f, sweep * 0.9f, orn.DepthOffset, primary);
                break;
            }
            case KomaOrnamentKind.HalftoneWedge:
            {
                const int cols = 4;
                const int rows = 7;
                for (var row = 0; row < rows; row++)
                {
                    var rowReveal = Math.Clamp((eased * 1.35f) - row * 0.06f, 0f, 1f);
                    if (rowReveal <= 0.02f) continue;
                    var maxCol = row < 2 ? 2 : cols;
                    for (var col = 0; col < maxCol; col++)
                    {
                        var lx = (col / (float)(cols - 1) - 0.5f) * orn.Size.X;
                        var ly = (row / (float)(rows - 1) - 0.5f) * orn.Size.Y;
                        var pt = orn.Position + Rotate2D(new Vector2(lx, ly), orn.Rotation);
                        var radius = (row < 3 ? 2.6f : 3.5f) * rowReveal;
                        var dotCol = row < 3 ? primary : WithAlpha(palette.Ink, fadeMul * 0.80f);
                        AddCircle2D(shot, pt, radius, 8, orn.DepthOffset, dotCol);
                    }
                }
                break;
            }
            case KomaOrnamentKind.DashedGuide:
            {
                var half = orn.Size.X * 0.5f * eased;
                var a = orn.Position + Rotate2D(new Vector2(-half, 0f), orn.Rotation);
                var b = orn.Position + Rotate2D(new Vector2(half, 0f), orn.Rotation);
                AddDashedLine2D(shot, a, b, 2.8f, 16f, 9f, orn.DepthOffset, muted);
                var a2 = orn.Position + Rotate2D(new Vector2(-half * 0.7f, -9f), orn.Rotation);
                var b2 = orn.Position + Rotate2D(new Vector2(half * 0.9f, -9f), orn.Rotation);
                AddLine2D(shot, a2, b2, 1.4f, orn.DepthOffset, WithAlpha(palette.Ink, fadeMul * 0.48f));
                break;
            }
            case KomaOrnamentKind.InterlacedSine:
            {
                const int segs = 36;
                var drawSegs = Math.Max(2, (int)(segs * eased));
                var amp = orn.Size.Y * 0.50f;
                var cycles = 4.2f;
                for (var wave = 0; wave < 2; wave++)
                {
                    var phase = wave * MathF.PI + (float)(_time * 2.2);
                    var col = wave == 0 ? WithAlpha(palette.Ink, fadeMul * 0.82f) : muted;
                    var prev = Vector2.Zero;
                    for (var i = 0; i <= drawSegs; i++)
                    {
                        var f = i / (float)segs;
                        var lx = (f - 0.5f) * orn.Size.X;
                        var ly = MathF.Sin(f * cycles * MathF.PI * 2f + phase) * amp;
                        var pt = orn.Position + Rotate2D(new Vector2(lx, ly), orn.Rotation);
                        if (i > 0) AddLine2D(shot, prev, pt, 2.4f, orn.DepthOffset, col);
                        prev = pt;
                    }
                }
                break;
            }
            case KomaOrnamentKind.SolidBlock:
            {
                var pop = (float)EffectEasing.SoftBack(enter, 2.0);
                var sz = orn.Size * Math.Clamp(pop, 0f, 1.25f);
                var col = WithAlpha(orn.UseAccent ? palette.Accent : palette.Ink, fadeMul * 0.98f);
                AddRotatedRect3D(shot, orn.Position, sz, orn.Rotation, orn.DepthOffset, col);
                break;
            }
            case KomaOrnamentKind.CrossMark:
            {
                var r = MathF.Min(orn.Size.X, orn.Size.Y) * 0.5f * eased;
                var a = orn.Position + Rotate2D(new Vector2(-r, 0), orn.Rotation);
                var b = orn.Position + Rotate2D(new Vector2(r, 0), orn.Rotation);
                var c = orn.Position + Rotate2D(new Vector2(0, -r), orn.Rotation);
                var d = orn.Position + Rotate2D(new Vector2(0, r), orn.Rotation);
                AddLine2D(shot, a, b, 2.8f, orn.DepthOffset, primary);
                AddLine2D(shot, c, d, 2.8f, orn.DepthOffset, primary);
                break;
            }
        }
    }

    private void AddHorizonArc(KomaShot shot, KomaHorizonArc arc, float enter, EffectColor color)
    {
        var sweep = arc.SweepAngle * enter;
        var start = arc.StartAngle + (arc.SweepAngle - sweep) * 0.5f;
        AddArc2D(shot, arc.Center, arc.Radius, arc.Thickness, start, sweep, -90f, color);
    }

    private void AddStencilBandQuad(KomaShot shot, KomaStencilCut cut, float enter, EffectColor color)
    {
        var dir = Vector2.Normalize(cut.Direction);
        var perp = new Vector2(-dir.Y, dir.X);
        var halfLen = 1600f;
        var halfW = cut.Width * 0.5f * enter;
        var p0 = KomaCamera.LocalToWorld(shot, cut.Origin - dir * halfLen - perp * halfW, 0f);
        var p1 = KomaCamera.LocalToWorld(shot, cut.Origin + dir * halfLen - perp * halfW, 0f);
        var p2 = KomaCamera.LocalToWorld(shot, cut.Origin + dir * halfLen + perp * halfW, 0f);
        var p3 = KomaCamera.LocalToWorld(shot, cut.Origin - dir * halfLen + perp * halfW, 0f);
        AddQuad3D(p0, p1, p2, p3, color);
    }

    private void AddHalfPlaneQuad(KomaShot shot, Vector2 dir, Vector2 sideNormal, float extent)
    {
        var p0 = KomaCamera.LocalToWorld(shot, -dir * extent, 0f);
        var p1 = KomaCamera.LocalToWorld(shot, dir * extent, 0f);
        var p2 = KomaCamera.LocalToWorld(shot, dir * extent + sideNormal * extent, 0f);
        var p3 = KomaCamera.LocalToWorld(shot, -dir * extent + sideNormal * extent, 0f);
        AddQuad3D(p0, p1, p2, p3, EffectColor.White);
    }

    private void AddStencilSeamLines(KomaShot shot, KomaStencilCut cut, float enter, EffectColor color)
    {
        var dir = Vector2.Normalize(cut.Direction);
        var perp = new Vector2(-dir.Y, dir.X);
        var halfLen = 1150f * enter;
        var halfW = cut.Width * 0.5f * enter;
        AddLine2D(shot, cut.Origin - dir * halfLen - perp * halfW, cut.Origin + dir * halfLen - perp * halfW, 3.8f, 120f, color);
        AddLine2D(shot, cut.Origin - dir * halfLen + perp * halfW, cut.Origin + dir * halfLen + perp * halfW, 3.8f, 120f, color);
    }

    private void AddRotatedRect3D(KomaShot shot, Vector2 center, Vector2 size, float rotation, float depthOffset, EffectColor color)
    {
        var hw = size.X * 0.5f;
        var hh = size.Y * 0.5f;
        var p0 = KomaCamera.LocalToWorld(shot, center + Rotate2D(new Vector2(-hw, -hh), rotation), depthOffset);
        var p1 = KomaCamera.LocalToWorld(shot, center + Rotate2D(new Vector2(hw, -hh), rotation), depthOffset);
        var p2 = KomaCamera.LocalToWorld(shot, center + Rotate2D(new Vector2(hw, hh), rotation), depthOffset);
        var p3 = KomaCamera.LocalToWorld(shot, center + Rotate2D(new Vector2(-hw, hh), rotation), depthOffset);
        AddQuad3D(p0, p1, p2, p3, color);
    }

    private void AddLine2D(KomaShot shot, Vector2 a, Vector2 b, float thickness, float depthOffset, EffectColor color)
    {
        var delta = b - a;
        var len = delta.Length();
        if (len <= 0.01f) return;
        var n = new Vector2(-delta.Y, delta.X) / len * (thickness * 0.5f);
        var p0 = KomaCamera.LocalToWorld(shot, a - n, depthOffset);
        var p1 = KomaCamera.LocalToWorld(shot, b - n, depthOffset);
        var p2 = KomaCamera.LocalToWorld(shot, b + n, depthOffset);
        var p3 = KomaCamera.LocalToWorld(shot, a + n, depthOffset);
        AddQuad3D(p0, p1, p2, p3, color);
    }

    private void AddDashedLine2D(KomaShot shot, Vector2 a, Vector2 b, float thickness, float dashLen, float gapLen, float depthOffset, EffectColor color)
    {
        var delta = b - a;
        var total = delta.Length();
        if (total <= 0.01f) return;
        var dir = delta / total;
        var step = dashLen + gapLen;
        for (var d = 0f; d < total; d += step)
        {
            var end = MathF.Min(total, d + dashLen);
            AddLine2D(shot, a + dir * d, a + dir * end, thickness, depthOffset, color);
        }
    }

    private void AddArc2D(KomaShot shot, Vector2 center, float radius, float thickness, float startAngle, float sweepAngle, float depthOffset, EffectColor color)
    {
        if (MathF.Abs(sweepAngle) < 0.005f || radius <= 0.5f) return;
        var segments = Math.Clamp((int)(MathF.Abs(sweepAngle) * radius / 14f), 14, 72);
        var rIn = MathF.Max(0.5f, radius - thickness * 0.5f);
        var rOut = radius + thickness * 0.5f;

        for (var i = 0; i < segments; i++)
        {
            var a0 = startAngle + sweepAngle * (i / (float)segments);
            var a1 = startAngle + sweepAngle * ((i + 1) / (float)segments);
            var d0 = new Vector2(MathF.Cos(a0), MathF.Sin(a0));
            var d1 = new Vector2(MathF.Cos(a1), MathF.Sin(a1));

            var p0 = KomaCamera.LocalToWorld(shot, center + d0 * rIn, depthOffset);
            var p1 = KomaCamera.LocalToWorld(shot, center + d0 * rOut, depthOffset);
            var p2 = KomaCamera.LocalToWorld(shot, center + d1 * rOut, depthOffset);
            var p3 = KomaCamera.LocalToWorld(shot, center + d1 * rIn, depthOffset);
            AddQuad3D(p0, p1, p2, p3, color);
        }
    }

    private void AddCircle2D(KomaShot shot, Vector2 center, float radius, int segments, float depthOffset, EffectColor color)
    {
        var c3 = KomaCamera.LocalToWorld(shot, center, depthOffset);
        var colVec = color.Premultiplied().ToVector4();
        var prev = KomaCamera.LocalToWorld(shot, center + new Vector2(radius, 0f), depthOffset);
        for (var i = 1; i <= segments; i++)
        {
            var angle = i * MathF.PI * 2f / segments;
            var curr = KomaCamera.LocalToWorld(shot, center + new Vector2(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius), depthOffset);
            _vectorVertices.Add(new KomaVectorVertex(c3, colVec));
            _vectorVertices.Add(new KomaVectorVertex(prev, colVec));
            _vectorVertices.Add(new KomaVectorVertex(curr, colVec));
            prev = curr;
        }
    }

    private void AddWorldTriangle3D(Vector3 center, float radius, Quaternion rot, EffectColor color)
    {
        var c = color.Premultiplied().ToVector4();
        var v0 = center + Vector3.Transform(new Vector3(0f, -radius, 0f), rot);
        var v1 = center + Vector3.Transform(new Vector3(radius * 0.866f, radius * 0.5f, 0f), rot);
        var v2 = center + Vector3.Transform(new Vector3(-radius * 0.866f, radius * 0.5f, 0f), rot);
        _vectorVertices.Add(new KomaVectorVertex(v0, c));
        _vectorVertices.Add(new KomaVectorVertex(v1, c));
        _vectorVertices.Add(new KomaVectorVertex(v2, c));
    }

    private void AddWorldQuad3D(Vector3 center, Vector2 size, Quaternion rot, EffectColor color)
    {
        var hw = size.X * 0.5f;
        var hh = size.Y * 0.5f;
        var p0 = center + Vector3.Transform(new Vector3(-hw, -hh, 0f), rot);
        var p1 = center + Vector3.Transform(new Vector3(hw, -hh, 0f), rot);
        var p2 = center + Vector3.Transform(new Vector3(hw, hh, 0f), rot);
        var p3 = center + Vector3.Transform(new Vector3(-hw, hh, 0f), rot);
        AddQuad3D(p0, p1, p2, p3, color);
    }

    private void AddWorldLine3D(Vector3 a, Vector3 b, float thickness, EffectColor color)
    {
        var dir = b - a;
        var len = dir.Length();
        if (len <= 0.001f) return;
        var perp = Vector3.Cross(dir / len, _camera.Forward);
        if (perp.LengthSquared() < 0.0001f) perp = _camera.Right;
        perp = Vector3.Normalize(perp) * (thickness * 0.5f);
        AddQuad3D(a - perp, b - perp, b + perp, a + perp, color);
    }

    private void AddQuad3D(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, EffectColor color)
    {
        var c = color.Premultiplied().ToVector4();
        _vectorVertices.Add(new KomaVectorVertex(p0, c));
        _vectorVertices.Add(new KomaVectorVertex(p1, c));
        _vectorVertices.Add(new KomaVectorVertex(p2, c));
        _vectorVertices.Add(new KomaVectorVertex(p0, c));
        _vectorVertices.Add(new KomaVectorVertex(p2, c));
        _vectorVertices.Add(new KomaVectorVertex(p3, c));
    }

    private void FlushGlyphs(GpuDevice gpu, in KomaPalette palette)
    {
        if (_glyphVertices.Count == 0 || _glyphShader is null || _atlas is null) return;
        gpu.SetBlend(GpuBlend.Alpha);
        _glyphShader.SetMatrixTransposed("uViewProj", _camera.ViewProj);
        _glyphShader.SetTexture("uAtlas", _atlas.Texture);
        _glyphShader.Set("uAccentColor", palette.Accent);
        gpu.Draw<KomaGlyphVertex>(_glyphShader, GlyphLayout, CollectionsMarshal.AsSpan(_glyphVertices));
        Device.Primitives.RecordExternalDrawCalls(1);
        _glyphVertices.Clear();
    }

    private void FlushVectors(GpuDevice gpu)
    {
        if (_vectorVertices.Count == 0 || _vectorShader is null) return;
        gpu.SetBlend(GpuBlend.Alpha);
        _vectorShader.SetMatrixTransposed("uViewProj", _camera.ViewProj);
        gpu.Draw<KomaVectorVertex>(_vectorShader, VectorLayout, CollectionsMarshal.AsSpan(_vectorVertices));
        Device.Primitives.RecordExternalDrawCalls(1);
        _vectorVertices.Clear();
    }

    private static Vector2 Rotate2D(Vector2 v, float angle)
    {
        var c = MathF.Cos(angle);
        var s = MathF.Sin(angle);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    private static EffectColor WithAlpha(EffectColor c, float alpha) =>
        c with { A = Math.Clamp(alpha, 0f, 1f) };

    public override void DisposeGpuResources()
    {
        _layoutCache.Clear();
        _atlas?.Dispose();
        _spectrumTexture?.Dispose();
        _instanced3D?.Dispose();
        _backdropShader?.Dispose();
        _glyphShader?.Dispose();
        _vectorShader?.Dispose();
        _atlas = null;
        _spectrumTexture = null;
        _instanced3D = null;
        _backdropShader = null;
        _glyphShader = null;
        _vectorShader = null;
    }
}
