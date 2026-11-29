using Bluestone.Desktop.Brand;
using SkiaSharp;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// The corona: streamers of light flowing off the stone's perimeter like a solar wind, in the light each edge gives off
/// (cyan on the left, amber on the right, barely any off the dark edges), strongest where an edge is lit hardest. A GPU
/// shader draws it on the render thread with the rest of the animated mark; where the shader cannot run there is simply
/// no corona.
/// </summary>
internal sealed partial class StoneMark
{
    private static class Corona
    {
        private static readonly Lazy<SKRuntimeEffect?> Shader = new(Compile);

        private static readonly SKRect Area = SKRect.Create(
            -1 - F7Art.Corona.Reach - 0.1f,
            -1 - F7Art.Corona.Reach - 0.1f,
            2 * (1 + F7Art.Corona.Reach + 0.1f),
            2 * (1 + F7Art.Corona.Reach + 0.1f));

        /// <summary>Draws the corona in gem units, as strong as the light has woken and each edge is lit.</summary>
        public static void Draw(SKCanvas canvas, SKPaint paint, double seconds, F7Light light)
        {
            if (light.Wake <= 0 || Shader.Value is not { } effect)
            {
                return;
            }

            // Each edge's light as it breathes, times how strongly the art says that edge gives off light at all.
            var e = light.Edges;
            var w = F7Art.EdgeStrength;
            using var uniforms = new SKRuntimeEffectUniforms(effect)
            {
                ["time"] = (float)seconds,
                ["strength"] = light.Wake * F7Art.Corona.Strength,
                ["apothem"] = F7Mark.Apothem,
                ["reach"] = F7Art.Corona.Reach,
                ["gainsA"] = new[] { e[0] * w[0], e[1] * w[1], e[2] * w[2] },
                ["gainsB"] = new[] { e[3] * w[3], e[4] * w[4], e[5] * w[5] },
            };
            using var children = new SKRuntimeEffectChildren(effect) { ["glow"] = F7Mark.Emission };
            using var shader = effect.ToShader(uniforms, children);

            // Added to what is behind it, as light is: it brightens the marble rather than covering it.
            paint.Shader = shader;
            paint.Style = SKPaintStyle.Fill;
            paint.BlendMode = SKBlendMode.Plus;
            paint.Color = SKColors.White;
            canvas.DrawRect(Area, paint);
            paint.Shader = null;
            paint.BlendMode = SKBlendMode.SrcOver;
        }

        /// <summary>Compiles the shader, or returns null (with the reason traced) where it cannot run.</summary>
        internal static SKRuntimeEffect? Compile()
        {
            try
            {
                var effect = SKRuntimeEffect.CreateShader(CoronaSource, out var errors);
                if (effect is null)
                {
                    System.Diagnostics.Trace.TraceWarning($"The logo corona shader did not compile: {errors}");
                }

                return effect;
            }
#pragma warning disable CA1031 // Decoration must never stop start-up; the mark is drawn without its corona instead.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                System.Diagnostics.Trace.TraceWarning($"The logo corona shader is unavailable: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>
    /// The SkSL source, in gem units (centre 0,0; corners at radius 1). Streamers are noise laid out by direction from the
    /// centre and distance past the perimeter, flowing outward with time: broad, slowly turning rays set how far the light
    /// reaches and soft knots of light stream out along them. The colour is the stone's emission in that direction,
    /// whitening right at the perimeter; each edge's light (gainsA, gainsB) scales it.
    /// </summary>
    internal const string CoronaSource = """
        uniform float time;
        uniform float strength;
        uniform float apothem;
        uniform float reach;
        uniform float3 gainsA;
        uniform float3 gainsB;
        uniform shader glow;

        float hash(float3 p) {
            p = fract(p * float3(0.1031, 0.1030, 0.0973));
            p += dot(p, p.yxz + 33.33);
            return fract((p.x + p.y) * p.z);
        }

        float noise(float3 p) {
            float3 i = floor(p);
            float3 f = fract(p);
            float3 u = f * f * (3.0 - 2.0 * f);
            return mix(mix(mix(hash(i), hash(i + float3(1, 0, 0)), u.x),
                           mix(hash(i + float3(0, 1, 0)), hash(i + float3(1, 1, 0)), u.x), u.y),
                       mix(mix(hash(i + float3(0, 0, 1)), hash(i + float3(1, 0, 1)), u.x),
                           mix(hash(i + float3(0, 1, 1)), hash(i + float3(1, 1, 1)), u.x), u.y), u.z);
        }

        float fbm(float3 p) {
            float v = 0.0;
            float a = 0.5;
            for (int i = 0; i < 4; i++) {
                v += a * noise(p);
                p = p * 2.03 + float3(3.1, 1.7, 5.3);
                a *= 0.5;
            }
            return v / 0.9375;
        }

        // Signed distance to a hexagon with its points at the top and bottom (after Inigo Quilez's sdHexagon).
        float hexagon(float2 p, float r) {
            const float3 k = float3(-0.866025404, 0.5, 0.577350269);
            p = abs(p.yx);
            p -= 2.0 * min(dot(k.xy, p), 0.0) * k.xy;
            p -= float2(clamp(p.x, -k.z * r, k.z * r), r);
            return length(p) * sign(p.y);
        }

        // How lit the perimeter is in this direction: each edge's light, weighted by how near its middle the direction is.
        float edgeLight(float angle) {
            float total = 0.0;
            float weight = 0.0;
            for (int k = 0; k < 6; k++) {
                float middle = radians(-60.0 + 60.0 * float(k));
                float d = abs(mod(angle - middle + 3.14159265, 6.2831853) - 3.14159265);
                float w = exp(-d * d / 0.18);
                float g = k == 0 ? gainsA.x : k == 1 ? gainsA.y : k == 2 ? gainsA.z : k == 3 ? gainsB.x : k == 4 ? gainsB.y : gainsB.z;
                total += g * w;
                weight += w;
            }
            return total / weight;
        }

        half4 main(float2 xy) {
            float d = hexagon(xy, apothem);
            if (d < -0.04 || d > reach) {
                return half4(0);
            }

            float past = max(d, 0.0);
            float angle = atan(xy.y, xy.x);
            float2 u = xy / max(length(xy), 0.001);

            // The wind bends the streamers a little as they leave the stone.
            float bend = past * 0.35 * (noise(float3(u * 1.5, time * 0.2)) - 0.5);
            u = float2(u.x * cos(bend) - u.y * sin(bend), u.x * sin(bend) + u.y * cos(bend));

            // Broad rays that turn slowly set how far the light reaches; soft knots of light stream outward along them.
            // Both stay low in frequency, so the corona reads as streaming light, never as fine hair.
            float rays = fbm(float3(u * 2.6, time * 0.1 - past * 0.5));
            float ray = smoothstep(0.38, 0.78, rays);
            float knots = fbm(float3(u * 5.5, past * 2.6 - time * 0.8));
            float extent = 0.05 + 0.34 * ray * ray + 0.04 * knots;

            float light = exp(-past / extent) * (0.25 + 0.75 * pow(knots, 1.2) * (0.45 + 0.55 * ray));
            light *= smoothstep(-0.04, 0.02, d);
            light *= 1.0 - smoothstep(reach * 0.7, reach, d);
            light *= 0.88 + 0.12 * sin(time * 0.8);

            half4 c = glow.eval(xy);
            float lit = float(c.a) * edgeLight(angle);
            float3 col = float3(c.rgb) / max(float(c.a), 0.001);
            col = mix(col, float3(1.0), 0.5 * exp(-past / 0.05) * clamp(lit, 0.0, 1.0));
            float a = clamp(light * lit * strength, 0.0, 1.0);
            return half4(half3(col * a), half(a));
        }
        """;
}
