using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using AvaloniaSilkEffects.Lyrics.Timing;

// 霓虹透视 MAD 导演与镜头编排编译器：将整首歌词确定性地排布为 3D 走廊中的镜头锚点、版式、转场与退场剧本

namespace AvaloniaSilkEffects.Neon;

internal enum NeonLayoutStyle
{
    CyberHeroCenter = 0,
    VerticalMonolith = 1,
    DiagonalSlash = 2,
    SplitHorizon = 3,
    WideCinema = 4,
}

internal enum NeonTransitionKind
{
    FlyThrough = 0,
    WhipPan = 1,
    SlashCut = 2,
}

internal enum NeonExitStyle
{
    DepthFlyBy = 0,
    PlasmaBurn = 1,
    GlitchSlice = 2,
    GridShatter = 3,
}

internal readonly record struct NeonGlyphToken(
    string Text,
    int WordIndex,
    int CharIndexInLine,
    double Start,
    double End,
    bool IsHero,
    bool IsSpace);

internal sealed record NeonShot(
    int Index,
    NeonLine Line,
    double Start,
    double End,
    double RenderEnd,
    double HoldEnd,
    double GapBefore,
    Vector3 WorldCenter,
    float Yaw,
    float Pitch,
    float Roll,
    Quaternion Rotation,
    NeonLayoutStyle Layout,
    NeonTransitionKind TransitionIn,
    NeonExitStyle ExitStyle,
    int AccentPolarity,
    int HeroWordIndex,
    IReadOnlyList<NeonGlyphToken> Tokens,
    string TimecodeLabel);

internal readonly record struct NeonCameraPose(
    Vector3 Position,
    Vector3 Target,
    Vector3 Up,
    float Yaw,
    float Pitch,
    float Roll,
    float FovDegrees,
    float FocusDistance,
    int ActiveShotIndex,
    int AccentPolarity);

internal sealed class NeonProgram
{
    public const float CorridorStepZ = 18.0f;
    public const float CameraRestDistance = 9.0f;

    public NeonProgram(string trackId, uint seed, IReadOnlyList<NeonShot> shots, double durationSeconds)
    {
        TrackId = trackId;
        Seed = seed;
        Shots = shots;
        DurationSeconds = durationSeconds;
    }

    public string TrackId { get; }
    public uint Seed { get; }
    public IReadOnlyList<NeonShot> Shots { get; }
    public double DurationSeconds { get; }

    public static NeonProgram Compile(IReadOnlyList<NeonLine> lines, string trackId, double? durationSeconds = null)
    {
        var seed = HashSeed(trackId);
        var rng = new DeterministicRandom(seed);
        var shots = new List<NeonShot>(lines.Count);

        var lastLayout = NeonLayoutStyle.WideCinema;
        var polarity = 0;

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line.Text))
                continue;

            var start = Math.Max(0, line.Start);
            var end = Math.Max(start + 0.15, line.End);
            var nextStart = i + 1 < lines.Count ? Math.Max(end, lines[i + 1].Start) : end + 4.0;
            var prevEnd = shots.Count > 0 ? shots[^1].End : 0.0;
            var gapBefore = shots.Count > 0 ? Math.Max(0, start - prevEnd) : start;

            double? lastWordEnd = line.Words.Count > 0 ? line.Words[^1].End : null;
            var renderEnd = LyricTimingHelper.CalculateRenderEndTime(start, end, lastWordEnd);
            var gapAfter = Math.Max(0, nextStart - renderEnd);

            var tokens = BuildTokens(line, start, end, out var heroWordIndex, out var visibleCount, out var cjkRatio);

            // Pick transition style based on musical pacing (gap before this shot).
            NeonTransitionKind transition;
            if (shots.Count == 0)
                transition = NeonTransitionKind.FlyThrough;
            else if (gapBefore < 0.42)
                transition = NeonTransitionKind.WhipPan;
            else if (gapBefore > 2.4 || (shots.Count % 4 == 0 && rng.NextSingle() < 0.65f))
                transition = NeonTransitionKind.SlashCut;
            else
                transition = rng.NextSingle() < 0.35f ? NeonTransitionKind.WhipPan : NeonTransitionKind.FlyThrough;

            if (transition == NeonTransitionKind.SlashCut || (shots.Count > 0 && shots.Count % 5 == 0))
                polarity = (polarity + 1) % 3;

            // Pick layout archetype fitting the text characteristics without repeating back-to-back.
            var layout = PickLayout(visibleCount, cjkRatio, lastLayout, ref rng);
            lastLayout = layout;

            // Pick exit style: FlyThrough prefers DepthFlyBy so lyrics physically glide past the lens.
            var exitStyle = PickExitStyle(gapAfter, shots.Count, ref rng);
            var dissolveDuration = exitStyle == NeonExitStyle.DepthFlyBy
                ? Math.Clamp(Math.Min(gapAfter + 0.95, 1.45), 0.75, 1.45)
                : Math.Clamp(Math.Min(gapAfter + 0.65, 1.05), 0.48, 1.05);
            var holdEnd = renderEnd + dissolveDuration;

            var shotIndex = shots.Count;
            var z = -shotIndex * CorridorStepZ;
            // Rhythmic S-curve corridor motion so camera visibly swings across the neon tunnel.
            var lateralSign = (shotIndex % 2 == 0) ? 1f : -1f;
            var x = lateralSign * (1.1f + rng.NextSingle() * 2.1f);
            var y = (rng.NextSingle() * 2f - 1f) * 0.95f;
            if (layout == NeonLayoutStyle.VerticalMonolith)
                y *= 0.45f;

            var yaw = -lateralSign * (0.08f + rng.NextSingle() * 0.14f);
            var pitch = (rng.NextSingle() * 2f - 1f) * 0.055f;
            var roll = layout == NeonLayoutStyle.DiagonalSlash
                ? lateralSign * (0.065f + rng.NextSingle() * 0.045f)
                : (rng.NextSingle() * 2f - 1f) * 0.042f;
            var rotation = Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll);

            var mins = (int)(start / 60);
            var secs = start - mins * 60;
            var timecode = $"SEQ.{shotIndex + 1:D2} // {mins:D2}:{secs:00.0}";

            shots.Add(new NeonShot(
                shotIndex,
                line,
                start,
                end,
                renderEnd,
                holdEnd,
                gapBefore,
                new Vector3(x, y, z),
                yaw,
                pitch,
                roll,
                rotation,
                layout,
                transition,
                exitStyle,
                polarity,
                heroWordIndex,
                tokens,
                timecode));
        }

        var computedDuration = durationSeconds ?? (shots.Count > 0 ? shots[^1].HoldEnd + 4.0 : 180.0);
        return new NeonProgram(trackId, seed, shots, Math.Max(1.0, computedDuration));
    }

    /// <summary>
    /// 根据绝对播放时间确定性求值当前 3D 摄影机位姿、转场速度（驱动 ZoomBlur）与斜切闪光。
    /// </summary>
    public void EvaluateCamera(
        double time,
        float beatImpulse,
        float bassEnergy,
        out NeonCameraPose pose,
        out float transitionVelocity,
        out float slashFlash)
    {
        transitionVelocity = 0f;
        slashFlash = 0f;

        if (Shots.Count == 0)
        {
            // Instrumental cruise down an infinite neon perspective highway.
            var cruiseZ = -(float)(time * 4.5);
            var swayX = MathF.Sin((float)(time * 0.42)) * 1.4f;
            var swayY = MathF.Cos((float)(time * 0.31)) * 0.45f + 0.25f;
            var yaw = MathF.Sin((float)(time * 0.28)) * 0.11f;
            var pitch = MathF.Cos((float)(time * 0.23)) * 0.035f;
            var roll = MathF.Sin((float)(time * 0.37)) * 0.045f + beatImpulse * 0.018f;
            var rot = Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll);
            var pos = new Vector3(swayX, swayY, cruiseZ + CameraRestDistance - beatImpulse * 0.35f);
            var forward = Vector3.Transform(-Vector3.UnitZ, rot);
            var up = Vector3.Transform(Vector3.UnitY, rot);
            pose = new NeonCameraPose(pos, pos + forward * 10f, up, yaw, pitch, roll, 50f + beatImpulse * 2.2f, CameraRestDistance, -1, 0);
            return;
        }

        // Find current or next shot.
        var activeIdx = FindActiveOrNextShot(time);
        var current = Shots[activeIdx];

        // Intro glide before the first lyric enters.
        if (activeIdx == 0 && time < current.Start)
        {
            var lead = Math.Clamp((current.Start - time) / Math.Max(0.8, Math.Min(current.Start, 3.0)), 0.0, 1.0);
            var ease = (float)EffectEasing.CubicOut(1.0 - lead);
            var targetPose = ComputeShotCamera(current, 0f, time);
            var introPos = targetPose.Position + new Vector3(0f, 0.55f * (1f - ease), 12f * (1f - ease));
            var introTarget = current.WorldCenter;
            var rot = Quaternion.CreateFromYawPitchRoll(targetPose.Yaw * ease, targetPose.Pitch * ease, targetPose.Roll * ease);
            var up = Vector3.Transform(Vector3.UnitY, rot);
            pose = ApplyAudioCameraFeel(
                new NeonCameraPose(introPos, introTarget, up, targetPose.Yaw * ease, targetPose.Pitch * ease, targetPose.Roll * ease,
                    52f - 4f * ease, Vector3.Distance(introPos, introTarget), -1, current.AccentPolarity),
                time, beatImpulse, bassEnergy);
            return;
        }

        // Check if we are currently transitioning from previous shot into activeIdx.
        if (activeIdx > 0)
        {
            var prev = Shots[activeIdx - 1];
            var transDuration = current.TransitionIn switch
            {
                NeonTransitionKind.WhipPan => Math.Clamp(current.GapBefore + 0.24, 0.22, 0.44),
                NeonTransitionKind.SlashCut => Math.Clamp(current.GapBefore + 0.28, 0.28, 0.52),
                _ => Math.Clamp(Math.Min(current.GapBefore + 0.36, 0.85), 0.34, 0.85),
            };
            var transStart = current.Start - transDuration * 0.72;
            var transEnd = current.Start + transDuration * 0.28;

            if (time >= transStart && time < transEnd)
            {
                var u = (float)Math.Clamp((time - transStart) / Math.Max(0.05, transEnd - transStart), 0.0, 1.0);
                var eased = current.TransitionIn == NeonTransitionKind.WhipPan
                    ? EaseWhipPan(u)
                    : (float)EffectEasing.EaseInOutCubic(u);

                var fromPose = ComputeShotCamera(prev, 1f, time);
                var toPose = ComputeShotCamera(current, 0f, time);

                // Arc subtly outward during whip-pan so the camera swings dramatically.
                var arc = MathF.Sin(u * MathF.PI);
                var pos = Vector3.Lerp(fromPose.Position, toPose.Position, eased);
                if (current.TransitionIn == NeonTransitionKind.WhipPan)
                    pos.Z += arc * 1.4f;

                var target = Vector3.Lerp(fromPose.Target, toPose.Target, eased);
                var yaw = EffectMath.Lerp(fromPose.Yaw, toPose.Yaw, eased);
                var pitch = EffectMath.Lerp(fromPose.Pitch, toPose.Pitch, eased);
                var roll = EffectMath.Lerp(fromPose.Roll, toPose.Roll, eased) + arc * (current.TransitionIn == NeonTransitionKind.WhipPan ? 0.055f : 0.02f) * (activeIdx % 2 == 0 ? 1f : -1f);
                var rot = Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll);
                var up = Vector3.Transform(Vector3.UnitY, rot);

                transitionVelocity = arc * (current.TransitionIn == NeonTransitionKind.WhipPan ? 1.0f : 0.45f);
                if (current.TransitionIn == NeonTransitionKind.SlashCut)
                    slashFlash = MathF.Pow(MathF.Max(0f, 1f - MathF.Abs(u - 0.48f) * 3.8f), 1.6f);

                var fov = EffectMath.Lerp(fromPose.FovDegrees, toPose.FovDegrees, eased) + transitionVelocity * 7.5f;
                var focusDist = EffectMath.Lerp(fromPose.FocusDistance, toPose.FocusDistance, eased);
                pose = ApplyAudioCameraFeel(
                    new NeonCameraPose(pos, target, up, yaw, pitch, roll, fov, focusDist, activeIdx, current.AccentPolarity),
                    time, beatImpulse, bassEnergy);
                return;
            }
        }

        // Long interlude between activeIdx - 1 (already ended) and activeIdx (still far ahead).
        if (time < current.Start - 0.65 && activeIdx > 0)
        {
            var prev = Shots[activeIdx - 1];
            var gapSpan = Math.Max(0.5, current.Start - prev.RenderEnd);
            var u = (float)Math.Clamp((time - prev.RenderEnd) / gapSpan, 0.0, 1.0);
            var fromPose = ComputeShotCamera(prev, 1f, time);
            var toPose = ComputeShotCamera(current, 0f, time);
            var eased = (float)EffectEasing.EaseInOut(u);
            var pos = Vector3.Lerp(fromPose.Position, toPose.Position, eased);
            pos.Y += MathF.Sin(u * MathF.PI) * 0.65f;
            var target = Vector3.Lerp(fromPose.Target, toPose.Target, eased);
            var yaw = EffectMath.Lerp(fromPose.Yaw, toPose.Yaw, eased);
            var pitch = EffectMath.Lerp(fromPose.Pitch, toPose.Pitch, eased);
            var roll = EffectMath.Lerp(fromPose.Roll, toPose.Roll, eased);
            var rot = Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll);
            var up = Vector3.Transform(Vector3.UnitY, rot);
            pose = ApplyAudioCameraFeel(
                new NeonCameraPose(pos, target, up, yaw, pitch, roll, 51f, Vector3.Distance(pos, target), -1, prev.AccentPolarity),
                time, beatImpulse, bassEnergy);
            return;
        }

        // Locked onto active shot with continuous cinematic dolly-in & slight orbital drift.
        var lineSpan = Math.Max(0.25, current.End - current.Start);
        var lineProgress = (float)Math.Clamp((time - current.Start) / lineSpan, 0.0, 1.25);
        var shotPose = ComputeShotCamera(current, lineProgress, time);
        pose = ApplyAudioCameraFeel(shotPose, time, beatImpulse, bassEnergy);
    }

    private NeonCameraPose ComputeShotCamera(NeonShot shot, float lineProgress, double time)
    {
        var p = Math.Clamp(lineProgress, 0f, 1.3f);
        // Gentle push-in during singing, giving unmistakable 3D depth parallax against the tunnel & portals.
        var dist = CameraRestDistance + 0.65f - p * 1.15f;
        var orbitYaw = shot.Yaw + (p - 0.5f) * 0.07f * (shot.Index % 2 == 0 ? 1f : -1f);
        var orbitPitch = shot.Pitch + MathF.Sin((float)(time * 0.7 + shot.Index)) * 0.012f;
        var roll = shot.Roll + (p - 0.5f) * 0.018f;

        var rot = Quaternion.CreateFromYawPitchRoll(orbitYaw, orbitPitch, roll);
        var offset = Vector3.Transform(new Vector3(0f, 0f, dist), rot);
        var pos = shot.WorldCenter + offset;
        var up = Vector3.Transform(Vector3.UnitY, rot);

        return new NeonCameraPose(
            pos,
            shot.WorldCenter,
            up,
            orbitYaw,
            orbitPitch,
            roll,
            FovDegrees: 48f,
            FocusDistance: dist,
            ActiveShotIndex: shot.Index,
            AccentPolarity: shot.AccentPolarity);
    }

    private static NeonCameraPose ApplyAudioCameraFeel(NeonCameraPose pose, double time, float beatImpulse, float bassEnergy)
    {
        var breath = CameraBreath.Calculate(time, phase: 0.7, maxOffset: 0.14, maxScale: 0, maxRotation: 0.008);
        var forward = Vector3.Normalize(pose.Target - pose.Position);
        var right = Vector3.Normalize(Vector3.Cross(forward, pose.Up));
        var up = Vector3.Normalize(Vector3.Cross(right, forward));

        // Subtle beat kick pushes camera slightly forward along view ray and adds kinetic roll snap.
        var kickPos = pose.Position
            + right * (float)breath.X
            + up * (float)breath.Y
            + forward * (beatImpulse * 0.32f + bassEnergy * 0.10f);

        var kickRoll = pose.Roll + (float)breath.Rotation + beatImpulse * 0.012f * MathF.Sin((float)time * 9f);
        var rollQuat = Quaternion.CreateFromAxisAngle(forward, kickRoll - pose.Roll);
        var kickedUp = Vector3.Transform(up, rollQuat);

        return pose with
        {
            Position = kickPos,
            Up = kickedUp,
            Roll = kickRoll,
            FovDegrees = pose.FovDegrees + beatImpulse * 2.1f + bassEnergy * 0.9f,
        };
    }

    private int FindActiveOrNextShot(double time)
    {
        var lo = 0;
        var hi = Shots.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (Shots[mid].RenderEnd < time)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    private static List<NeonGlyphToken> BuildTokens(
        NeonLine line,
        double lineStart,
        double lineEnd,
        out int heroWordIndex,
        out int visibleCount,
        out float cjkRatio)
    {
        var tokens = new List<NeonGlyphToken>(line.Text.Length);
        var words = line.Words;
        heroWordIndex = -1;
        var bestWordScore = -1.0;
        visibleCount = 0;
        var cjkCount = 0;

        if (words.Count > 0)
        {
            for (var w = 0; w < words.Count; w++)
            {
                var word = words[w];
                var clean = word.Text.Trim();
                if (clean.Length == 0) continue;
                var dur = Math.Max(0.02, word.End - word.Start);
                // Prefer sustained or impactful non-punctuation words as the visual hero word.
                var score = dur * 1.4 + (clean.Length >= 2 ? 0.35 : 0.1) + (w == words.Count - 1 ? 0.25 : 0.0);
                if (score > bestWordScore)
                {
                    bestWordScore = score;
                    heroWordIndex = w;
                }
            }

            for (var w = 0; w < words.Count; w++)
            {
                var word = words[w];
                var clusters = SplitTextElements(word.Text);
                if (clusters.Count == 0) continue;
                var wStart = Math.Max(lineStart, word.Start);
                var wEnd = Math.Max(wStart + 0.02, word.End);
                var step = (wEnd - wStart) / clusters.Count;
                for (var c = 0; c < clusters.Count; c++)
                {
                    var text = clusters[c];
                    var isSpace = string.IsNullOrWhiteSpace(text);
                    if (!isSpace)
                    {
                        visibleCount++;
                        if (IsCjkCluster(text)) cjkCount++;
                    }
                    tokens.Add(new NeonGlyphToken(
                        text,
                        w,
                        tokens.Count,
                        wStart + step * c,
                        wStart + step * (c + 1),
                        IsHero: w == heroWordIndex && !isSpace,
                        IsSpace: isSpace));
                }
            }
        }
        else
        {
            // Non-KRC fallback: evenly distribute timing across grapheme clusters.
            var clusters = SplitTextElements(line.Text);
            var timings = LyricTimingHelper.DistributeEvenly(clusters.Count, lineStart, lineEnd);
            heroWordIndex = clusters.Count > 3 ? clusters.Count / 2 : 0;
            for (var c = 0; c < clusters.Count; c++)
            {
                var text = clusters[c];
                var isSpace = string.IsNullOrWhiteSpace(text);
                if (!isSpace)
                {
                    visibleCount++;
                    if (IsCjkCluster(text)) cjkCount++;
                }
                tokens.Add(new NeonGlyphToken(
                    text,
                    c,
                    c,
                    timings[c].Start,
                    timings[c].End,
                    IsHero: !isSpace && c >= heroWordIndex && c <= heroWordIndex + 1,
                    IsSpace: isSpace));
            }
        }

        cjkRatio = visibleCount > 0 ? (float)cjkCount / visibleCount : 0f;
        return tokens;
    }

    private static List<string> SplitTextElements(string text)
    {
        var list = new List<string>(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
            list.Add(enumerator.GetTextElement());
        return list;
    }

    private static bool IsCjkCluster(string text)
    {
        foreach (var ch in text)
        {
            if ((ch >= 0x4E00 && ch <= 0x9FFF) ||   // CJK Unified Ideographs
                (ch >= 0x3040 && ch <= 0x30FF) ||   // Hiragana + Katakana
                (ch >= 0xAC00 && ch <= 0xD7AF))     // Hangul
                return true;
        }
        return false;
    }

    private static NeonLayoutStyle PickLayout(int visibleCount, float cjkRatio, NeonLayoutStyle lastLayout, ref DeterministicRandom rng)
    {
        var candidates = new List<NeonLayoutStyle>(5)
        {
            NeonLayoutStyle.CyberHeroCenter,
            NeonLayoutStyle.DiagonalSlash,
            NeonLayoutStyle.WideCinema,
        };

        // Classic JP PV vertical column works best for CJK lines with 4..11 characters.
        if (cjkRatio >= 0.55f && visibleCount is >= 4 and <= 11)
            candidates.Add(NeonLayoutStyle.VerticalMonolith);

        if (visibleCount >= 8)
            candidates.Add(NeonLayoutStyle.SplitHorizon);

        candidates.Remove(lastLayout);
        if (candidates.Count == 0)
            return NeonLayoutStyle.CyberHeroCenter;

        return candidates[(int)(rng.NextSingle() * candidates.Count) % candidates.Count];
    }

    private static NeonExitStyle PickExitStyle(double gapAfter, int shotIndex, ref DeterministicRandom rng)
    {
        // Prefer depth fly-by on ~45% of lines for signature 3D MAD continuity,
        // and alternate PlasmaBurn / GlitchSlice / GridShatter for crisp visual variety.
        var roll = rng.NextSingle();
        if (roll < 0.44f)
            return NeonExitStyle.DepthFlyBy;
        if (roll < 0.66f)
            return NeonExitStyle.PlasmaBurn;
        if (roll < 0.85f)
            return NeonExitStyle.GlitchSlice;
        return NeonExitStyle.GridShatter;
    }

    private static float EaseWhipPan(float t)
    {
        // Aggressive S-curve: slow anticipation -> explosive mid-sweep -> crisp spring settle.
        t = Math.Clamp(t, 0f, 1f);
        if (t < 0.5f)
            return 8f * t * t * t * t;
        var f = 1f - t;
        return 1f - 8f * f * f * f * f;
    }

    internal static uint HashSeed(string input)
    {
        unchecked
        {
            var hash = 2166136261u;
            foreach (var ch in input)
            {
                hash ^= ch;
                hash *= 16777619u;
            }
            return hash == 0 ? 1337u : hash;
        }
    }
}
