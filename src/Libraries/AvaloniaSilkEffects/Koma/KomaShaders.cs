// Koma 原生 OpenGL 3.3 Core 着色器集：纸面/炭墨背景、3D 透视 SDF 字形（含虚实混排/描边/软阴影/灼烧消散/切片撕裂）、3D 平面图形

namespace AvaloniaSilkEffects.Koma;

internal static class KomaShaders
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

    /// <summary>
    /// 90/8/2 版画纸面/炭墨背景着色器：纸纤维微颗粒 + 柔美底部渐晕（参考截图底部光影）+ 随 3D 镜头微移的极淡建筑参考网格。
    /// </summary>
    public const string BackdropFragment = """
        #version 330 core
        in vec2 vUv;
        uniform vec4 uPaperColor;
        uniform vec4 uEdgeColor;
        uniform vec4 uInkColor;
        uniform vec4 uAccentColor;
        uniform vec2 uResolution;
        uniform vec2 uCameraShift;
        uniform float uTime;
        uniform float uBass;
        uniform float uBeat;
        uniform float uIsDark;
        uniform sampler2D uSpectrum;
        out vec4 finalColor;

        float hash21(vec2 p) {
            p = fract(p * vec2(123.34, 456.21));
            p += dot(p, p + 45.32);
            return fract(p.x * p.y);
        }

        void main() {
            vec2 uv = vUv;
            // 底部轻微托底阴影与四周微弱压暗（复现日系高调文字 PV 的实体纸面层次）
            float bottomShade = (1.0 - smoothstep(0.0, 0.20, uv.y)) * (uIsDark > 0.5 ? 0.35 : 0.62);
            float radial = length((uv - 0.5) * vec2(1.15, 1.0));
            float edge = smoothstep(0.42, 1.08, radial) * 0.48;
            vec3 col = mix(uPaperColor.rgb, uEdgeColor.rgb, clamp(bottomShade + edge, 0.0, 1.0));

            // 随 3D 镜头移动的极淡摄影台参考十字与细网格（极克制，绝不抢字）
            vec2 aspect = vec2(uResolution.x / max(uResolution.y, 1.0), 1.0);
            vec2 gridUv = (uv - 0.5) * aspect * 6.5 + uCameraShift * 0.65;
            vec2 cell = abs(fract(gridUv - 0.5) - 0.5) / max(fwidth(gridUv), vec2(0.0005));
            float line = 1.0 - min(min(cell.x, cell.y), 1.0);
            float gridAlpha = (uIsDark > 0.5 ? 0.045 : 0.032) * (1.0 - smoothstep(0.25, 0.92, radial));
            col = mix(col, uInkColor.rgb, line * gridAlpha);

            // 采样实时 64-bin FFT 频谱纹理：在底边极克制地映出一道呼吸频谱微光
            float spec = texture(uSpectrum, vec2(uv.x, 0.5)).g;
            float specBand = (1.0 - smoothstep(0.0, 0.18, uv.y)) * spec * (uIsDark > 0.5 ? 0.16 : 0.09);
            // 节拍瞬态在边缘极轻地呼吸出一丝点睛色
            float beatHalo = smoothstep(0.32, 1.05, radial) * (uBeat * 0.09 + uBass * 0.03) + specBand;
            col = mix(col, uAccentColor.rgb, clamp(beatHalo, 0.0, 0.18));

            // 细微印刷纸纤维颗粒
            float grain = (hash21(gl_FragCoord.xy * 0.75 + floor(uTime * 12.0)) - 0.5);
            col += grain * (uIsDark > 0.5 ? 0.018 : 0.012);

            finalColor = vec4(clamp(col, 0.0, 1.0), 1.0);
        }
        """;

    public const string GlyphVertex = """
        #version 330 core
        layout (location = 0) in vec3 aPos;
        layout (location = 1) in vec2 aUv;
        layout (location = 2) in vec2 aLocalUv;
        layout (location = 3) in vec4 aFillColor;
        layout (location = 4) in vec4 aStrokeColor;
        layout (location = 5) in vec4 aParams;
        layout (location = 6) in vec4 aFx;
        layout (location = 7) in vec4 aMask;
        uniform mat4 uViewProj;
        out vec2 vUv;
        out vec2 vLocalUv;
        out vec4 vFillColor;
        out vec4 vStrokeColor;
        out vec4 vParams;
        out vec4 vFx;
        out vec4 vMask;
        void main() {
            gl_Position = uViewProj * vec4(aPos, 1.0);
            vUv = aUv;
            vLocalUv = aLocalUv;
            vFillColor = aFillColor;
            vStrokeColor = aStrokeColor;
            vParams = aParams;
            vFx = aFx;
            vMask = aMask;
        }
        """;

    /// <summary>
    /// 原生 OpenGL 3.3 高清 4 通道矢量字形着色器（R=精确矢量填充、G=精确矢量粗描边、B=极细线框、A=柔化接触投影）：
    /// - mode 0: 实心重黑体 + 逐字方向光带/有机墨韵灌注（未扫到部分先显精确极细线框）
    /// - mode 1: 精确矢量空心粗描边字 + 内部填纸色（彻底消除低分 SDF 糊边与假名鼓包）
    /// - mode 2: 3x 巨型极淡矢量细线水印底字与残影
    /// - mode 3: 预柔化高斯接触投影
    /// </summary>
    public const string GlyphFragment = """
        #version 330 core
        in vec2 vUv;
        in vec2 vLocalUv;
        in vec4 vFillColor;
        in vec4 vStrokeColor;
        in vec4 vParams; // x=mode, y=strokeW(reserved), z=sweep(0..1), w=defocus(0..1)
        in vec4 vFx;     // x=dissolve(0..1), y=glitchSlice(0..1), z=seed, w=accentPulse(0..1)
        in vec4 vMask;   // x=clipMode(0=none,1=slitBottom,2=curtainLeft,3=inkFlood), y=clipVal, z=edgeAccent, w=unused
        uniform sampler2D uAtlas;
        uniform vec4 uAccentColor;
        out vec4 finalColor;

        float hash21(vec2 p) {
            p = fract(p * vec2(234.34, 435.345));
            p += dot(p, p + 34.23);
            return fract(p.x * p.y);
        }

        float valueNoise(vec2 p) {
            vec2 i = floor(p);
            vec2 f = fract(p);
            vec2 u = f * f * (3.0 - 2.0 * f);
            float a = hash21(i);
            float b = hash21(i + vec2(1.0, 0.0));
            float c = hash21(i + vec2(0.0, 1.0));
            float d = hash21(i + vec2(1.0, 1.0));
            return mix(mix(a, b, u.x), mix(c, d, u.x), u.y);
        }

        vec4 sampleGlyph(vec2 uv, float defocus) {
            vec4 center = texture(uAtlas, uv);
            if (defocus < 0.025) return center;
            // 仅在真正景深失焦/掠镜虚化时做 5 点圆盘柔焦，焦内保持 100% 矢量印刷锐度
            vec2 texel = 1.0 / vec2(textureSize(uAtlas, 0));
            float r = defocus * 5.5;
            vec4 sum = center * 2.0;
            sum += texture(uAtlas, uv + vec2( r,  0.0) * texel);
            sum += texture(uAtlas, uv + vec2(-r,  0.0) * texel);
            sum += texture(uAtlas, uv + vec2( 0.0,  r) * texel);
            sum += texture(uAtlas, uv + vec2( 0.0, -r) * texel);
            return sum / 6.0;
        }

        void main() {
            float mode = vParams.x;
            float sweep = vParams.z;
            float defocus = vParams.w;
            float dissolve = vFx.x;
            float glitch = vFx.y;
            float seed = vFx.z;
            float accentPulse = vFx.w;
            float clipMode = vMask.x;
            float clipVal = vMask.y;
            float edgeAccent = vMask.z;

            vec2 uv = vUv;
            vec2 luv = vLocalUv;
            if (glitch > 0.001) {
                float band = floor(luv.y * 9.0);
                float h = hash21(vec2(band, seed));
                float dir = step(0.45, h) * 2.0 - 1.0;
                float shift = dir * glitch * (0.04 + 0.08 * h);
                uv.x += shift * 0.035;
                luv.x += shift;
                if (luv.x < -0.15 || luv.x > 1.15) discard;
            }

            // 像素级轨道遮罩（Track-Matte Clipping）：用于无痕切缝滑出与双色拉帘揭示
            float matte = 1.0;
            float matteRim = 0.0;
            if (clipMode > 0.5 && clipMode < 1.5) {
                matte = 1.0 - smoothstep(clipVal - 0.025, clipVal + 0.015, luv.y);
                matteRim = smoothstep(clipVal - 0.09, clipVal - 0.01, luv.y) * matte * edgeAccent;
                if (matte < 0.004) discard;
            } else if (clipMode > 1.5 && clipMode < 2.5) {
                matte = 1.0 - smoothstep(clipVal - 0.025, clipVal + 0.015, luv.x);
                if (matte < 0.004) discard;
            }

            vec4 ch = sampleGlyph(uv, defocus);
            float fillMask = ch.r;
            float boldOutline = ch.g;
            float thinOutline = ch.b;
            float shadowMask = ch.a;

            vec4 outCol = vec4(0.0);

            if (mode > 2.5) {
                // Mode 3: 预柔化高斯接触投影
                float a = shadowMask * vFillColor.a * matte;
                outCol = vec4(vFillColor.rgb * a, a);
            } else if (mode > 1.5) {
                // Mode 2: 巨型极淡矢量细线水印底字与动态细线残影
                float a = thinOutline * vFillColor.a * matte;
                outCol = vec4(vFillColor.rgb * a, a);
            } else if (mode > 0.5) {
                // Mode 1: 精确矢量空心粗描边字（内填纸色不透底字，外描均匀锐利矢量粗边）
                float outer = clamp(max(boldOutline, fillMask), 0.0, 1.0);
                float sweepCoord = luv.x * 0.72 + luv.y * 0.28;
                if (clipMode > 2.5) {
                    float inkN = valueNoise(luv * 8.0 + vec2(seed * 2.7)) - 0.5;
                    sweepCoord += inkN * 0.26;
                }
                float lit = smoothstep(sweepCoord - 0.14, sweepCoord + 0.04, sweep * 1.24 - 0.08);
                float floodEdge = smoothstep(sweepCoord - 0.16, sweepCoord - 0.02, sweep * 1.24 - 0.08) * (1.0 - lit);
                vec3 rgb = mix(vStrokeColor.rgb, vFillColor.rgb, boldOutline);
                rgb = mix(rgb, uAccentColor.rgb, clamp(accentPulse * 0.35 * boldOutline + floodEdge * edgeAccent + matteRim, 0.0, 1.0));
                float alpha = mix(thinOutline * 0.36, outer, lit) * vFillColor.a * matte;
                outCol = vec4(rgb * alpha, alpha);
            } else {
                // Mode 0: 精确矢量实心重黑体 + 逐字方向光带/有机墨韵灌注
                float sweepCoord = luv.x * 0.75 + luv.y * 0.25;
                if (clipMode > 2.5) {
                    float inkN = valueNoise(luv * 8.5 + vec2(seed * 3.1)) - 0.5;
                    sweepCoord += inkN * 0.28;
                }
                float lit = smoothstep(sweepCoord - 0.15, sweepCoord + 0.04, sweep * 1.26 - 0.08);
                float floodEdge = smoothstep(sweepCoord - 0.18, sweepCoord - 0.01, sweep * 1.26 - 0.08) * (1.0 - lit);
                float alpha = mix(thinOutline * 0.32, fillMask, lit) * vFillColor.a * matte;
                vec3 rgb = mix(vFillColor.rgb, uAccentColor.rgb, clamp(accentPulse * 0.38 + floodEdge * edgeAccent * 0.95 + matteRim * 0.75, 0.0, 1.0));
                outCol = vec4(rgb * alpha, alpha);
            }

            if (dissolve > 0.001 && outCol.a > 0.001) {
                float n = valueNoise(luv * 11.0 + vec2(seed * 7.3, seed * 3.1)) * 0.7
                        + valueNoise(luv * 24.0 - vec2(seed * 4.1)) * 0.3;
                float cut = dissolve * 1.16 - 0.08;
                float keep = smoothstep(cut - 0.05, cut + 0.05, n);
                float ember = smoothstep(cut - 0.02, cut + 0.04, n) * (1.0 - smoothstep(cut + 0.04, cut + 0.14, n));
                outCol.rgb = mix(outCol.rgb, uAccentColor.rgb * outCol.a, ember * 0.9);
                outCol *= keep;
            }

            if (outCol.a < 0.002) discard;
            finalColor = outCol;
        }
        """;

    public const string Vector3DVertex = """
        #version 330 core
        layout (location = 0) in vec3 aPos;
        layout (location = 1) in vec4 aColor;
        uniform mat4 uViewProj;
        out vec4 vColor;
        void main() {
            gl_Position = uViewProj * vec4(aPos, 1.0);
            vColor = aColor;
        }
        """;

    public const string Vector3DFragment = """
        #version 330 core
        in vec4 vColor;
        out vec4 finalColor;
        void main() {
            finalColor = vColor;
        }
        """;
}
