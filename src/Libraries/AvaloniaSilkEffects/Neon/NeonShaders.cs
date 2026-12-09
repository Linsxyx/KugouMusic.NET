// 霓虹透视 MAD 主题的全套原生 OpenGL 3.3 / ES 3.0 GLSL 着色器：远景大气、3D 激光透视网格隧道、实例化舞台几何体与 3D SDF 逐字动力学字形

namespace AvaloniaSilkEffects.Neon;

internal static class NeonShaders
{
    public const string FullscreenVertex = """
        #version 330 core
        out vec2 vUv;
        void main() {
            vec2 p = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2);
            vUv = p;
            gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
        }
        """;

    // Layer 1: 3D-camera-coupled deep cyber sky, synthwave aurora ribbons, pulsing horizon core & slash-cut flash.
    public const string BackdropFragment = """
        #version 330 core
        in vec2 vUv;
        uniform vec2 uResolution;
        uniform float uTime;
        uniform vec3 uCameraAngles; // yaw, pitch, roll
        uniform float uCameraZ;
        uniform float uBass;
        uniform float uMid;
        uniform float uBeat;
        uniform vec3 uDeepBg;
        uniform vec3 uHorizonBg;
        uniform vec3 uPrimaryNeon;
        uniform vec3 uSecondaryNeon;
        uniform vec3 uHotAccent;
        uniform float uSlashFlash;
        uniform float uSlashAngle;
        out vec4 finalColor;

        float hash21(vec2 p) {
            p = fract(p * vec2(123.34, 456.21));
            p += dot(p, p + 45.32);
            return fract(p.x * p.y);
        }

        float noise(vec2 p) {
            vec2 i = floor(p);
            vec2 f = fract(p);
            f = f * f * (3.0 - 2.0 * f);
            float a = hash21(i);
            float b = hash21(i + vec2(1.0, 0.0));
            float c = hash21(i + vec2(0.0, 1.0));
            float d = hash21(i + vec2(1.0, 1.0));
            return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
        }

        float fbm(vec2 p) {
            float v = 0.0;
            float a = 0.5;
            mat2 m = mat2(0.8, 0.6, -0.6, 0.8);
            for (int i = 0; i < 4; i++) {
                v += a * noise(p);
                p = m * p * 2.02 + vec2(1.7, 9.2);
                a *= 0.5;
            }
            return v;
        }

        void main() {
            float aspect = uResolution.x / max(uResolution.y, 1.0);
            vec2 p = (vUv - 0.5) * vec2(aspect, 1.0);

            // Couple sky orientation subtly to the 3D camera so whip-pans feel physically grounded.
            float cr = cos(-uCameraAngles.z);
            float sr = sin(-uCameraAngles.z);
            p = mat2(cr, -sr, sr, cr) * p;
            p.x += uCameraAngles.x * 0.42;
            p.y -= uCameraAngles.y * 0.48;

            // Deep night sky to glowing horizon band
            float horizonDist = abs(p.y + 0.03);
            float horizonGlow = exp(-horizonDist * 5.2);
            float upperMist = smoothstep(0.65, -0.15, p.y);
            vec3 col = mix(uDeepBg * 0.72, uHorizonBg, horizonGlow * 0.88 + upperMist * 0.18);

            // Volumetric cyber aurora ribbons drifting with Z progress & vocal mid energy
            vec2 flowUv = vec2(p.x * 1.45 + uCameraZ * 0.015, p.y * 2.2 - uTime * 0.08);
            float n1 = fbm(flowUv + vec2(0.0, uTime * 0.09));
            float n2 = fbm(flowUv * 1.8 - vec2(uTime * 0.12, n1 * 1.6));
            float ribbon = smoothstep(0.32, 0.78, n2) * exp(-abs(p.y - 0.08 + (n1 - 0.5) * 0.42) * 3.4);
            vec3 auroraColor = mix(uPrimaryNeon, uSecondaryNeon, smoothstep(-0.7, 0.7, p.x + (n1 - 0.5) * 0.6));
            col += auroraColor * ribbon * (0.24 + uMid * 0.24 + uBeat * 0.14);

            // Distant neon core / vanishing-point plasma halo pulsing with bass (kept controlled so foreground lyrics own the peak brightness)
            float r = length(p - vec2(0.0, -0.02));
            float sunHalo = exp(-r * (3.6 - uBass * 0.55));
            col += mix(uSecondaryNeon, uPrimaryNeon, 0.45) * sunHalo * (0.14 + uBass * 0.14 + uBeat * 0.12);

            // Expanding beat ripple ring from vanishing point
            float rippleRadius = fract(uTime * 0.45 + uCameraZ * 0.012) * 1.15;
            float ripple = exp(-abs(r - rippleRadius) * 32.0) * (1.0 - rippleRadius) * (0.10 + uBeat * 0.30);
            col += uHotAccent * ripple;

            // Subtle horizontal horizon laser hairline
            float laserLine = exp(-horizonDist * 115.0) * (0.24 + uBeat * 0.34);
            col += mix(uPrimaryNeon, vec3(1.0), 0.35) * laserLine * 0.34;

            // Fine cyber CRT micro-scanlines (kept subtle so typography remains razor clean)
            float scan = 0.965 + 0.035 * sin(gl_FragCoord.y * 1.57);
            col *= scan;

            // Diagonal geometric shutter flash on SlashCut section transitions
            if (uSlashFlash > 0.001) {
                vec2 sp = vUv - 0.5;
                float ca = cos(uSlashAngle);
                float sa = sin(uSlashAngle);
                float diag = sp.x * ca - sp.y * sa;
                float band = exp(-abs(diag) * 14.0);
                vec3 slashCol = mix(uPrimaryNeon, vec3(1.0), 0.55);
                col += slashCol * band * uSlashFlash * 0.95;
            }

            finalColor = vec4(col, 1.0);
        }
        """;

    // Layer 2: True 3D perspective floor & ceiling laser grid with derivative AA and traveling beat pulses.
    public const string GridTunnelVertex = """
        #version 330 core
        layout (location = 0) in vec3 aPos;
        uniform mat4 uViewProj;
        out vec3 vWorldPos;
        void main() {
            vWorldPos = aPos;
            gl_Position = uViewProj * vec4(aPos, 1.0);
        }
        """;

    public const string GridTunnelFragment = """
        #version 330 core
        in vec3 vWorldPos;
        uniform vec3 uCameraPos;
        uniform float uTime;
        uniform float uBass;
        uniform float uBeat;
        uniform vec3 uPrimaryNeon;
        uniform vec3 uSecondaryNeon;
        out vec4 finalColor;

        void main() {
            float depth = max(0.0, uCameraPos.z - vWorldPos.z);
            // Smooth horizon fade-out and near-plane fade-in
            float fog = exp(-depth * 0.026) * smoothstep(0.5, 4.5, depth);
            if (fog < 0.004) discard;

            // Anti-aliased procedural grid using screen-space derivatives
            vec2 coord = vWorldPos.xz * vec2(0.45, 0.38);
            vec2 grid = abs(fract(coord - 0.5) - 0.5) / max(fwidth(coord), vec2(0.0005));
            float lineVal = 1.0 - min(min(grid.x, grid.y), 1.0);

            // Secondary brighter major highway rails every 4 cells
            vec2 majorCoord = coord * 0.25;
            vec2 majorGrid = abs(fract(majorCoord - 0.5) - 0.5) / max(fwidth(majorCoord), vec2(0.0005));
            float majorLine = 1.0 - min(min(majorGrid.x, majorGrid.y), 1.0);

            // Traveling bass pulse wave racing forward down the -Z tunnel
            float wavePos = fract((vWorldPos.z * 0.035) + uTime * 0.85);
            float pulseWave = exp(-abs(wavePos - 0.5) * 16.0) * (0.45 + uBass * 0.85 + uBeat * 1.15);

            // Ceiling grid slightly cooler & more delicate than floor grid
            bool isCeiling = vWorldPos.y > 0.0;
            vec3 baseColor = isCeiling ? uSecondaryNeon : uPrimaryNeon;
            vec3 accentColor = isCeiling ? uPrimaryNeon : uSecondaryNeon;
            float sideGlow = exp(-abs(vWorldPos.x) * 0.075);

            float intensity = (lineVal * 0.42 + majorLine * 0.78) * (0.65 + pulseWave * 1.35) * fog * (0.45 + 0.55 * sideGlow);
            if (isCeiling) intensity *= 0.62;

            vec3 col = mix(baseColor, accentColor, clamp(pulseWave * 0.65, 0.0, 1.0)) * intensity;
            col += vec3(0.85, 0.96, 1.0) * majorLine * pulseWave * 0.28 * fog;

            // Additive premultiplied output
            finalColor = vec4(col, clamp(intensity, 0.0, 1.0));
        }
        """;

    // Layer 3A: Instanced 3D Motion Graphics (portals, laser rails, HUD reticles, 3D equalizer bars, sparks & bokeh).
    public const string StageInstancedVertex = """
        #version 330 core
        layout (location = 0) in vec4 aCenterSize;   // xyz = world center, w = unused/param
        layout (location = 1) in vec4 aRight;        // xyz = local half-right vector, w = style (0..4)
        layout (location = 2) in vec4 aUp;           // xyz = local half-up vector, w = param1 (thickness/fill)
        layout (location = 3) in vec4 aColor;        // rgba (rgb can exceed 1.0 for bloom emission)
        uniform mat4 uViewProj;
        out vec2 vLocalUv;
        out vec4 vColor;
        out float vStyle;
        out float vParam;
        out float vExtra;

        void main() {
            // 4-vertex TriangleStrip quad: (-1,-1), (1,-1), (-1,1), (1,1)
            vec2 corner = vec2((gl_VertexID & 1) * 2 - 1, ((gl_VertexID >> 1) & 1) * 2 - 1);
            vec3 worldPos = aCenterSize.xyz + aRight.xyz * corner.x + aUp.xyz * corner.y;
            gl_Position = uViewProj * vec4(worldPos, 1.0);
            vLocalUv = corner;
            vColor = aColor;
            vStyle = aRight.w;
            vParam = aUp.w;
            vExtra = aCenterSize.w;
        }
        """;

    public const string StageInstancedFragment = """
        #version 330 core
        in vec2 vLocalUv;
        in vec4 vColor;
        in float vStyle;
        in float vParam;
        in float vExtra;
        out vec4 finalColor;

        void main() {
            int style = int(vStyle + 0.5);
            float alpha = 0.0;
            float coreBoost = 0.0;

            if (style == 0) {
                // Soft glowing neon spark / foreground bokeh orb
                float d = length(vLocalUv);
                if (d > 1.0) discard;
                float softness = clamp(vParam, 0.15, 0.95);
                float halo = pow(max(0.0, 1.0 - d), 1.0 + softness * 2.4);
                float hot = exp(-d * d * 14.0);
                alpha = halo * 0.72 + hot * 0.65;
                coreBoost = hot * 0.55;
            } else if (style == 1) {
                // Hollow 3D geometric portal frame (sharp glowing border + brighter corners)
                vec2 a = abs(vLocalUv);
                float edgeDist = 1.0 - max(a.x, a.y);
                float thickness = max(0.012, vParam);
                float frame = smoothstep(thickness * 1.4, thickness * 0.25, edgeDist);
                float glow = exp(-edgeDist * 14.0) * 0.42;
                float corner = smoothstep(0.76, 0.96, min(a.x, a.y)) * frame;
                alpha = frame * 0.92 + glow + corner * 0.55;
                coreBoost = frame * 0.25 + corner * 0.6;
            } else if (style == 2) {
                // Laser rail / speed streak / HUD bar
                float yDist = abs(vLocalUv.y);
                float xFade = smoothstep(1.0, 0.62, abs(vLocalUv.x));
                float core = exp(-yDist * 7.5);
                float wide = exp(-yDist * 2.4) * 0.45;
                alpha = (core + wide) * xFade;
                coreBoost = core * 0.5;
            } else if (style == 3) {
                // 3D segmented LED spectrum equalizer pillar
                float y01 = vLocalUv.y * 0.5 + 0.5; // 0 bottom -> 1 top
                float fill = clamp(vParam, 0.02, 1.0);
                if (y01 > fill + 0.04) discard;
                float seg = step(0.18, fract(y01 * 18.0));
                float xEdge = smoothstep(1.0, 0.72, abs(vLocalUv.x));
                float cap = exp(-abs(y01 - fill) * 42.0);
                float body = step(y01, fill) * (0.28 + 0.72 * seg) * (0.35 + 0.65 * y01);
                alpha = (body + cap * 1.25) * xEdge;
                coreBoost = cap * 0.85;
            } else {
                // Style 4: Rotating HUD reticle ring with 4 cardinal ticks
                float r = length(vLocalUv);
                if (r > 1.0) discard;
                float ring = exp(-abs(r - 0.86) * 28.0);
                float innerRing = exp(-abs(r - 0.62) * 34.0) * 0.35;
                float ang = atan(vLocalUv.y, vLocalUv.x);
                float ticks = smoothstep(0.88, 0.98, abs(cos(ang * 2.0))) * smoothstep(0.68, 0.74, r) * smoothstep(0.98, 0.92, r);
                alpha = ring * 0.85 + innerRing + ticks * 0.9;
                coreBoost = ticks * 0.45;
            }

            float finalA = clamp(alpha * vColor.a, 0.0, 1.0);
            if (finalA < 0.002) discard;
            vec3 rgb = (vColor.rgb + vec3(coreBoost)) * finalA;
            finalColor = vec4(rgb, finalA);
        }
        """;

    // Layer 3B: Instanced 3D SDF Kinetic Typography Shader (word ignition, outline-to-fill, glow, DOF & 4 GPU exits).
    public const string GlyphInstancedVertex = """
        #version 330 core
        layout (location = 0) in vec4 aCenterReveal;  // xyz = world center, w = revealProgress (0..1)
        layout (location = 1) in vec4 aRightImpact;   // xyz = half-right vec, w = impactFlash (0..1)
        layout (location = 2) in vec4 aUpDissolve;    // xyz = half-up vec, w = dissolveProgress (0..1)
        layout (location = 3) in vec4 aUvRect;        // xy = uvMin, zw = uvMax
        layout (location = 4) in vec4 aPrimaryColor;  // rgb = primary neon, a = opacity
        layout (location = 5) in vec4 aAccentColor;   // rgb = accent neon, a = vocalEnergy
        layout (location = 6) in vec4 aMeta;          // x = exitStyle (-1=echo, 0=fly, 1=burn, 2=glitch, 3=shatter), y = dofBlur, z = charSeed, w = time
        uniform mat4 uViewProj;

        out vec2 vAtlasUv;
        out vec4 vUvBounds;
        out vec2 vLocalUv;
        out vec4 vPrimaryColor;
        out vec4 vAccentColor;
        out vec4 vAnim;  // x = reveal, y = impact, z = dissolve, w = dofBlur
        out vec3 vMeta;  // x = exitStyle, y = charSeed, z = time

        void main() {
            vec2 corner = vec2((gl_VertexID & 1) * 2 - 1, ((gl_VertexID >> 1) & 1) * 2 - 1);

            // Expand quad slightly during GridShatter or GlitchSlice exit so displaced fragments never clip.
            float dissolve = aUpDissolve.w;
            float exitStyle = aMeta.x;
            vec2 expand = vec2(1.0);
            if (dissolve > 0.001 && exitStyle > 1.5 && exitStyle < 2.5) {
                expand.x = 1.0 + dissolve * 0.45;
            } else if (dissolve > 0.001 && exitStyle > 2.5) {
                expand = vec2(1.0 + dissolve * 0.35);
            }

            vec2 scaledCorner = corner * expand;
            vec2 uv01 = vec2(scaledCorner.x * 0.5 + 0.5, 0.5 - scaledCorner.y * 0.5);

            vec3 worldPos = aCenterReveal.xyz
                + aRightImpact.xyz * scaledCorner.x
                + aUpDissolve.xyz * scaledCorner.y;

            gl_Position = uViewProj * vec4(worldPos, 1.0);
            vLocalUv = uv01;
            vUvBounds = aUvRect;
            vAtlasUv = mix(aUvRect.xy, aUvRect.zw, uv01);
            vPrimaryColor = aPrimaryColor;
            vAccentColor = aAccentColor;
            vAnim = vec4(aCenterReveal.w, aRightImpact.w, dissolve, aMeta.y);
            vMeta = vec3(exitStyle, aMeta.z, aMeta.w);
        }
        """;

    public const string GlyphInstancedFragment = """
        #version 330 core
        in vec2 vAtlasUv;
        in vec4 vUvBounds;
        in vec2 vLocalUv;
        in vec4 vPrimaryColor;
        in vec4 vAccentColor;
        in vec4 vAnim;  // x = reveal, y = impact, z = dissolve, w = dofBlur
        in vec3 vMeta;  // x = exitStyle, y = charSeed, z = time
        uniform sampler2D uAtlas;
        out vec4 finalColor;

        vec4 sampleAtlasClamped(vec2 uv) {
            if (uv.x < vUvBounds.x || uv.x > vUvBounds.z || uv.y < vUvBounds.y || uv.y > vUvBounds.w)
                return vec4(0.0, 0.0, 0.5, 1.0);
            return texture(uAtlas, uv);
        }

        float hash21(vec2 p) {
            p = fract(p * vec2(127.1, 311.7));
            p += dot(p, p + 34.12);
            return fract(p.x * p.y);
        }

        float valueNoise(vec2 p) {
            vec2 i = floor(p);
            vec2 f = fract(p);
            f = f * f * (3.0 - 2.0 * f);
            float a = hash21(i);
            float b = hash21(i + vec2(1.0, 0.0));
            float c = hash21(i + vec2(0.0, 1.0));
            float d = hash21(i + vec2(1.0, 1.0));
            return mix(mix(a, b, f.x), mix(c, d, f.x), f.y);
        }

        void main() {
            float reveal = clamp(vAnim.x, 0.0, 1.0);
            float impact = clamp(vAnim.y, 0.0, 1.0);
            float dissolve = clamp(vAnim.z, 0.0, 1.0);
            float dofBlur = clamp(vAnim.w, 0.0, 1.0);
            float exitStyle = vMeta.x;
            float charSeed = vMeta.y;
            float time = vMeta.z;

            vec2 sampleUv = vAtlasUv;
            vec2 localUv = vLocalUv;
            float glitchSplit = 0.0;
            float burnEdge = 0.0;
            float exitFade = 1.0;

            // GPU-native completed lyric dissolution modes
            if (dissolve > 0.001 && exitStyle >= 0.5) {
                if (exitStyle < 1.5) {
                    // Style 1: Plasma Burn Dissolve with blazing neon ember edge
                    float n = valueNoise(localUv * 7.5 + vec2(charSeed * 13.7, time * 0.45)) * 0.65
                            + valueNoise(localUv * 16.0 - vec2(charSeed * 5.3, time * 0.9)) * 0.35;
                    float sweep = n * 0.72 + (1.0 - localUv.y) * 0.28;
                    float threshold = dissolve * 1.18;
                    if (sweep < threshold - 0.08) discard;
                    burnEdge = smoothstep(threshold + 0.10, threshold - 0.01, sweep) * smoothstep(0.0, 0.15, dissolve);
                    exitFade = smoothstep(threshold - 0.08, threshold + 0.04, sweep);
                } else if (exitStyle < 2.5) {
                    // Style 2: Cyber Glitch Slice Tear
                    float band = floor(localUv.y * 14.0);
                    float bandRnd = hash21(vec2(band, floor(charSeed * 97.0)));
                    float dir = bandRnd > 0.5 ? 1.0 : -1.0;
                    float shift = dir * dissolve * dissolve * (0.012 + bandRnd * 0.028);
                    sampleUv.x += shift;
                    glitchSplit = dissolve * 0.0085;
                    float scanMask = step(dissolve * 0.95, hash21(vec2(band + 19.0, floor(time * 24.0) + charSeed)));
                    exitFade = (1.0 - dissolve * 0.85) * (0.35 + 0.65 * scanMask);
                } else {
                    // Style 3: Micro-Grid Fragment Evaporation
                    vec2 cell = floor(localUv * 10.0);
                    float cellRnd = hash21(cell + vec2(charSeed * 31.0));
                    float cellProgress = clamp((dissolve * 1.45 - cellRnd * 0.55) / 0.65, 0.0, 1.0);
                    if (cellProgress >= 0.98) discard;
                    sampleUv.y += cellProgress * 0.018;
                    burnEdge = sin(cellProgress * 3.14159) * 0.9;
                    exitFade = 1.0 - cellProgress;
                }
            }

            vec4 tex = sampleAtlasClamped(sampleUv);
            float sdf = tex.r;
            float vGrad = tex.b;

            // Derivative-based SDF edge width + true depth-of-field softening
            float aa = max(fwidth(sdf), 0.012) + dofBlur * 0.16;

            // Echo Ghost mode (exitStyle < 0): giant architectural wireframe silhouette in background depth
            if (exitStyle < -0.5) {
                float wire = 1.0 - smoothstep(0.018, 0.018 + aa * 1.35, abs(sdf - 0.495));
                float a = wire * vPrimaryColor.a;
                if (a < 0.003) discard;
                vec3 echoCol = mix(vPrimaryColor.rgb, vAccentColor.rgb, vGrad) * a;
                finalColor = vec4(echoCol, a);
                return;
            }

            // Core solid fill + sharp neon wireframe outline + soft outer neon aura + subtle dark readability halo
            float fillMask = smoothstep(0.5 - aa, 0.5 + aa, sdf);
            float outlineMask = 1.0 - smoothstep(0.026, 0.026 + aa * 1.25, abs(sdf - 0.49));
            float outerAura = smoothstep(0.24 - dofBlur * 0.08, 0.52, sdf) * (1.0 - fillMask * 0.45);
            float darkBacking = smoothstep(0.18, 0.48, sdf) * (1.0 - fillMask) * (1.0 - dofBlur * 0.7);

            // Diagonal plasma wave sweep across the glyph as the word is sung
            float waveCoord = localUv.x * 0.78 + localUv.y * 0.22;
            float waveNoise = (valueNoise(localUv * 9.0 + vec2(charSeed * 7.1, time * 1.5)) - 0.5) * 0.12;
            float sweepFront = reveal * 1.24 - 0.12;
            float litFactor = smoothstep(waveCoord + waveNoise - 0.10, waveCoord + waveNoise + 0.08, sweepFront);
            // Blazing hot leading edge while sweep is actively crossing the glyph
            float sweepEdge = exp(-abs((waveCoord + waveNoise) - sweepFront) * 18.0) * smoothstep(0.0, 0.12, reveal) * smoothstep(1.0, 0.85, reveal);

            // Pre-sung anticipation state: crisp hollow neon outline + readable dark-tinted glass interior
            vec3 preOutlineCol = mix(vPrimaryColor.rgb, vAccentColor.rgb, 0.30) * 1.05;
            vec3 preFillCol = vPrimaryColor.rgb * 0.22;

            // Lit sung state: crisp white-hot core tinted with metallic vertical neon gradient + vocal shimmer
            float vocalPulse = vAccentColor.a;
            vec3 gradTint = mix(vec3(1.0), mix(vPrimaryColor.rgb, vAccentColor.rgb, vGrad), 0.28);
            vec3 litFillCol = gradTint * (1.12 + impact * 0.55 + vocalPulse * 0.20);
            vec3 litAuraCol = mix(vPrimaryColor.rgb, vAccentColor.rgb, 0.45 + vGrad * 0.35);

            // Combine pre-sung and lit states
            float coreAlpha = mix(outlineMask * 0.90 + fillMask * 0.24, fillMask, litFactor);
            vec3 coreRgb = mix(preOutlineCol * outlineMask + preFillCol * fillMask, litFillCol * fillMask, litFactor);

            // Add blazing sweep leading edge, impact glow, and outer neon aura
            float auraStrength = mix(0.24, 0.46 + impact * 0.55 + vocalPulse * 0.22, litFactor);
            vec3 totalRgb = coreRgb
                + litAuraCol * outerAura * auraStrength
                + mix(vAccentColor.rgb, vec3(1.0), 0.65) * sweepEdge * fillMask * 1.35;

            // Add chromatic fringe on GlitchSlice or near-lens DepthFlyBy
            float chromaOffset = glitchSplit + (exitStyle < 0.5 ? dofBlur * 0.0055 : 0.0);
            if (chromaOffset > 0.0005) {
                float rSdf = sampleAtlasClamped(sampleUv + vec2(chromaOffset, 0.0)).r;
                float bSdf = sampleAtlasClamped(sampleUv - vec2(chromaOffset, 0.0)).r;
                float rMask = smoothstep(0.5 - aa, 0.5 + aa, rSdf);
                float bMask = smoothstep(0.5 - aa, 0.5 + aa, bSdf);
                totalRgb += vAccentColor.rgb * max(0.0, rMask - fillMask) * 0.75;
                totalRgb += vPrimaryColor.rgb * max(0.0, bMask - fillMask) * 0.75;
            }

            // Blazing ember edge during PlasmaBurn / GridShatter exit
            if (burnEdge > 0.001) {
                vec3 ember = mix(vAccentColor.rgb, vec3(1.0, 0.92, 0.96), 0.55);
                totalRgb += ember * burnEdge * (fillMask + outerAura * 0.5) * 1.55;
            }

            // Subtle dark backing opacity boosts contrast against bright midground lasers without graying the glow
            float totalAlpha = clamp((coreAlpha + outerAura * auraStrength * 0.65 + darkBacking * 0.42) * vPrimaryColor.a * exitFade, 0.0, 1.0);
            if (totalAlpha < 0.003) discard;

            // Premultiplied output (allows bright emissive rgb to punch cleanly into PostProcessPipeline Bloom!)
            finalColor = vec4(totalRgb * vPrimaryColor.a * exitFade, totalAlpha);
        }
        """;
}
