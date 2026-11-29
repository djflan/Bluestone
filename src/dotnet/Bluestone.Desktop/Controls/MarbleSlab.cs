using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Bluestone.Desktop.Brand;
using SkiaSharp;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// A slab of dark, fractured obsidian behind the splash: layered stone with real relief, lit from the upper left, and
/// fractures embedded in it that glow cyan toward the upper left and amber toward the lower right, lighting the ridges
/// beside them. Light travels along the fractures and flecks of mineral twinkle beside them while it is shown. Each slab
/// shows a different part of the stone (<see cref="Seed"/>); the art is in <see cref="F7Art.Marble"/>.
/// <para>
/// The stone does not move, so it is rendered once per size into two images (the lit stone, and where the fractures and
/// their light fall) and each frame only adds the moving light: cheap enough for the render thread at 30 frames a
/// second. Where Skia or the shaders are unavailable it draws a plain dark rounded card instead, so it can never stop
/// start-up. Everything is drawn on the render thread (a composition visual), so work on the UI thread, such as start-up
/// behind the splash, cannot make it stutter.
/// </para>
/// </summary>
internal sealed partial class MarbleSlab : Control
{
    public const double CornerRadius = 18;

    /// <summary>Frames are drawn at most this often; the light moves slowly, so more would only cost power.</summary>
    private static readonly TimeSpan FrameInterval = TimeSpan.FromSeconds(1.0 / 30);

    private static readonly IBrush FallbackFill = new SolidColorBrush(Color.Parse("#0B0D12"));
    private static readonly Lazy<SKRuntimeEffect?> BakeShader = new(() => Compile(BakeSource, "stone"));
    private static readonly Lazy<SKRuntimeEffect?> LightShader = new(() => Compile(Source, "light"));

    /// <summary>
    /// Which part of the stone is shown. Each slab picks one at random, so every launch (and every About) shows a
    /// different stone; set it to show a particular one.
    /// </summary>
#pragma warning disable CA5394 // Decorative variety, not security.
    public Vector Seed { get; set; } = new(Random.Shared.NextDouble() * 40, Random.Shared.NextDouble() * 40);
#pragma warning restore CA5394

    /// <summary>
    /// For previews and tests: hold the light at this many seconds after it started, so a frame can be reproduced
    /// exactly. Set before the slab is shown. Null (the default) lets it run.
    /// </summary>
    internal double? FrozenSeconds { get; set; }

    /// <summary>
    /// Whether the slab is behind About's small print, which runs its full width: the calm area and the fractures'
    /// keep-out then cover the whole lower part. Set before the slab is shown.
    /// </summary>
    internal bool ForAbout { get; set; }

    /// <summary>For review: draw one stage of the stone instead of the finished slab (see <see cref="MarbleView"/>).</summary>
    internal MarbleView View { get; set; }

    private CompositionCustomVisual? _visual;

    /// <summary>
    /// The SkSL that renders the still, lit stone once per size, over the fracture fields drawn beforehand
    /// (MarbleSlab.Fractures.cs). Positions in logical pixels; the slab's height is the pattern's unit. The stone is built
    /// as geology, not noise, so it reads as broken rock even with no light from the fractures:
    /// <list type="bullet">
    /// <item><b>Macrostructure:</b> broad plates (warped cells, stretched along strata rising to the right), each a flat
    /// plane at its own height and tilt, so neighbours meet at abrupt steps, plus diagonal layering.</item>
    /// <item><b>Mesostructure:</b> smaller overlapping planes over the plates, and chipped, bevelled lips along every step
    /// on its upper side with a cast shadow on its lower side.</item>
    /// <item><b>Microstructure:</b> a fine grain in the normal only, stronger where the fractures light the stone.</item>
    /// <item><b>Fractures:</b> their channel (<c>field</c>, green) is cut into the height field, so its walls slope toward
    /// the crack; their reach (red) lights only the faces turned toward the nearest crack, leaving those facing away
    /// in deep shadow.</item>
    /// </list>
    /// <c>view</c> selects a diagnostic: 1 height, 2 normals, 3 stone under a neutral light only, 4 the fractures'
    /// geometry with no emission, 6 the fractures' light on the stone only; anything else is the finished stone.
    /// </summary>
    internal const string BakeSource = """
        uniform float2 size;
        uniform float2 seed;
        uniform float strata;
        uniform float terraces;
        uniform float3 keyLight;
        uniform float3 deep;
        uniform float3 body;
        uniform float3 edge;
        uniform float3 lip;
        uniform float3 cyanLip;
        uniform float3 amberLip;
        uniform float3 gem;
        uniform float4 calmTitle;
        uniform float4 calmFooter;
        uniform float3 calmLevels;
        uniform float view;
        uniform shader field;

        float hash(float2 p) {
            p = fract(p * float2(123.34, 456.21));
            p += dot(p, p + 45.32);
            return fract(p.x * p.y);
        }

        float noise(float2 p) {
            float2 i = floor(p);
            float2 f = fract(p);
            float2 u = f * f * (3.0 - 2.0 * f);
            return mix(mix(hash(i), hash(i + float2(1, 0)), u.x),
                       mix(hash(i + float2(0, 1)), hash(i + float2(1, 1)), u.x), u.y);
        }

        float fbm(float2 p) {
            float v = 0.0;
            float a = 0.5;
            for (int i = 0; i < 4; i++) {
                v += a * noise(p);
                p = p * 2.03 + float2(17.1, 9.2);
                a *= 0.5;
            }
            return v / 0.9375;
        }

        float2 turn(float2 p, float a) {
            float c = cos(a);
            float s = sin(a);
            return float2(c * p.x - s * p.y, s * p.x + c * p.y);
        }

        float calm(float2 f, float4 r, float soft) {
            float2 c = clamp(f, r.xy, r.zw);
            return 1.0 - smoothstep(0.0, soft, length(f - c));
        }

        float2 site(float2 c) {
            return c + float2(hash(c), hash(c + 19.1)) * 0.9 + 0.05;
        }

        // A plate: a flat plane through its cell's site, at its own height and tilt (mostly across the strata).
        float plane(float2 c, float2 p, float salt) {
            float b = hash(c + salt);
            float2 g = (float2(hash(c + salt + 3.7), hash(c + salt + 8.1)) - 0.5) * float2(0.35, 1.3);
            return b + dot(g, p - site(c));
        }

        float2 tilt(float2 c, float salt) {
            return (float2(hash(c + salt + 3.7), hash(c + salt + 8.1)) - 0.5) * float2(0.35, 1.3);
        }

        // The two nearest cells to p: their indices, and how far p is from the boundary between them.
        float4 cells(float2 p, out float edgeDist) {
            float2 i = floor(p);
            float2 c1 = float2(0.0);
            float2 c2 = float2(0.0);
            float d1 = 9.0;
            float d2 = 9.0;
            for (int y = -1; y <= 1; y++) {
                for (int x = -1; x <= 1; x++) {
                    float2 c = i + float2(float(x), float(y));
                    float d = length(site(c) - p);
                    if (d < d1) {
                        d2 = d1;
                        c2 = c1;
                        d1 = d;
                        c1 = c;
                    } else if (d < d2) {
                        d2 = d;
                        c2 = c;
                    }
                }
            }
            float2 a = site(c1);
            float2 b = site(c2);
            float2 n = normalize(b - a);
            edgeDist = dot((a + b) * 0.5 - p, n);
            return float4(c1, c2);
        }

        // One layer of plates at a scale (cells per slab height, along and across the strata): its height and slope at q,
        // and the step to the neighbouring plate. Returns height, slope (in q), and the step's chipped bevel and shadow.
        struct Plates {
            float h;
            float2 slope;
            float bevel;
            float shadow;
            float2 toward;
        };

        Plates plates(float2 q, float2 scale, float amp, float salt, float chip, float2 light) {
            float2 warp = (float2(fbm(q * 2.3 + salt), fbm(q * 2.3 + salt + 5.1)) - 0.5) * 0.55;
            float2 p = q * scale + warp;
            float e;
            float4 c = cells(p, e);
            e += (noise(p * 7.0 + salt) - 0.5) * chip;
            float here = plane(c.xy, p, salt);
            float there = plane(c.zw, p, salt);
            float step = (here - there) * amp;
            float2 toward = normalize((site(c.zw) - site(c.xy)) / scale);
            Plates r;
            r.h = here * amp;
            r.slope = tilt(c.xy, salt) * scale * amp;
            r.toward = toward;
            float width = 0.018 + 0.03 * noise(p * 3.1 + salt);
            float near = 1.0 - smoothstep(0.0, width, max(e, 0.0));

            // On the higher side the plate's lip is bevelled down toward its neighbour; on the lower side the higher
            // neighbour casts a shadow if it stands between this point and the light.
            r.bevel = step > 0.0 ? near * min(step * 9.0, 1.4) : 0.0;
            float rise = max(-step, 0.0);
            float thrown = 1.0 - smoothstep(0.0, width * (0.6 + rise * 14.0), max(e, 0.0));
            r.shadow = step < 0.0 ? thrown * clamp(dot(toward, light) * 2.0, 0.0, 1.0) * min(rise * 10.0, 1.0) : 0.0;
            return r;
        }

        half4 main(float2 xy) {
            float2 uv = xy / size.y;
            float2 f = xy / size;
            float aspect = size.x / size.y;
            float quiet = max(calm(f, calmTitle, 0.12), calm(f, calmFooter, 0.12));
            float3 l = normalize(keyLight);
            float2 lq = turn(l.xy, strata);

            // Strata coordinates: x along the strata (rising to the right), y across them (down and to the right).
            float2 q = turn(uv + seed, strata);

            Plates big = plates(q, float2(1.6, 4.6), 0.07, 1.3, 0.12, lq);
            Plates small = plates(q, float2(5.5, 14.0), 0.022, 7.9, 0.2, lq);
            small.slope *= 0.5;

            // Diagonal layering: each layer climbs to a lip and breaks off, bending with the plates.
            float t = q.y * terraces + fbm(q * float2(1.2, 3.0) + 4.0) * 2.0 + big.h * 18.0;
            float layer = fract(t);
            float lipped = step(0.35, hash(float2(floor(t), floor(q.x * 4.0 + hash(float2(floor(t), 2.0)) * 3.0))));
            float layerFoot = (1.0 - smoothstep(0.0, 0.22, layer)) * lipped;
            float layerLip = smoothstep(0.86, 0.97, layer) * (1.0 - smoothstep(0.97, 1.0, layer)) * lipped;

            // The fracture channel, cut into the stone: its walls slope down into the crack.
            float channel = float(field.eval(xy).g);
            float2 channelSlope = float2(float(field.eval(xy + float2(1.0, 0.0)).g) - float(field.eval(xy - float2(1.0, 0.0)).g),
                                         float(field.eval(xy + float2(0.0, 1.0)).g) - float(field.eval(xy - float2(0.0, 1.0)).g)) * 0.5;

            // Fine grain, in the normal only.
            float2 g = float2(noise(q * float2(90.0, 160.0)) - noise(q * float2(90.0, 160.0) + float2(0.5, 0.0)),
                              noise(q * float2(90.0, 160.0)) - noise(q * float2(90.0, 160.0) + float2(0.0, 0.5)));
            float reach = float(field.eval(xy).r);
            float grain = 0.3 + 0.5 * smoothstep(0.05, 0.5, reach);

            // The normal: the plates' tilts, their bevelled lips, the layering, the channel walls, and the grain.
            float2 slopeQ = big.slope + small.slope + float2(0.0, 0.12 * (1.0 - layerLip * 3.0));
            slopeQ -= big.toward * big.bevel * 0.9 + small.toward * small.bevel * 0.7;
            float2 slope = turn(slopeQ, -strata) - channelSlope * size.y * 0.01 + g * grain;
            float3 n = normalize(float3(-slope, 1.0));

            float height = big.h + small.h + layer * 0.01 * lipped - channel * 0.03;
            float occlusion = (1.0 - 0.75 * big.shadow) * (1.0 - 0.55 * small.shadow) * (1.0 - 0.6 * layerFoot) * (1.0 - 0.7 * channel);

            if (view > 0.5 && view < 1.5) {
                return half4(half3(clamp(height * 5.0 + 0.5, 0.0, 1.0)), 1.0);
            }
            if (view > 1.5 && view < 2.5) {
                return half4(half3(n * 0.5 + 0.5), 1.0);
            }

            // The key light: grazing, from the upper left.
            float lambert = max(dot(n, l), 0.0);
            float lit = lambert * occlusion;

            if (view > 2.5 && view < 4.5) {
                float3 neutral = float3(0.03) + float3(0.85) * lit * lit + float3(0.35) * layerLip * lambert;
                if (view > 3.5) {
                    neutral = mix(neutral, float3(0.0), channel * 0.85);
                }
                return half4(half3(neutral), 1.0);
            }

            // The fractures' light on the stone: from the direction of the nearest crack (the slope of its reach), a
            // little above the surface, so faces turned toward it catch it and faces turned away stay dark.
            float2 rs = float2(float(field.eval(xy + float2(1.5, 0.0)).r) - float(field.eval(xy - float2(1.5, 0.0)).r),
                               float(field.eval(xy + float2(0.0, 1.5)).r) - float(field.eval(xy - float2(0.0, 1.5)).r));
            float3 toCrack = normalize(float3(rs / max(length(rs), 1e-4), 0.45));
            float facing = max(dot(n, toCrack), 0.0);
            float warmth = smoothstep(0.42, 0.58, f.x);
            // Mostly the ledges, lips, and chipped edges catch it; open faces only faintly, and only close to the crack.
            float ledges = clamp(big.bevel + small.bevel * 0.8 + layerLip, 0.0, 1.5);
            float crackLight = reach * reach * pow(facing, 3.0) * 0.4 * (1.0 - 0.6 * channel) * occlusion;
            crackLight += reach * ledges * facing * 0.9;
            float3 crackColor = mix(cyanLip, amberLip, warmth);

            if (view > 5.5 && view < 6.5) {
                return half4(half3(crackColor * crackLight * 1.6), 1.0);
            }

            // The gem lights the stone round it the same way: cyan to its left, amber to its right.
            float2 gemAt = float2(gem.x * aspect, gem.y);
            float2 toGem = gemAt - uv;
            float gemDistance = max(length(toGem) - gem.z * 0.9, 0.0);
            float gemFacing = max(dot(n, normalize(float3(toGem / max(length(toGem), 1e-4) * 0.8, 0.35))), 0.0);
            float gemLight = exp(-gemDistance / 0.16) * gemFacing * gemFacing * (1.0 - 0.6 * quiet);
            float gemAngle = degrees(atan(-toGem.y, -toGem.x));
            float gemWarm = smoothstep(-60.0, -35.0, gemAngle) * (1.0 - smoothstep(85.0, 105.0, gemAngle));

            // Broad blue bands across the strata where the relief catches more light (two fixed, as in the composition).
            float2 jitter = (float2(hash(seed + 1.3), hash(seed + 2.7)) - 0.5) * 0.06;
            // Squared by multiplying: pow() of a negative base is undefined in SkSL and differs between GPU and CPU.
            float b1 = (f.y + 0.6 * f.x - 0.32 + jitter.x) / 0.07;
            float b2 = (f.y + 0.6 * f.x - 0.95 + jitter.y) / 0.06;
            float bands = 0.35 + 1.1 * exp(-b1 * b1) + 0.6 * exp(-b2 * b2) + 0.6 * smoothstep(0.45, 0.8, fbm(q * float2(0.8, 2.4) + 21.0));
            bands *= 1.0 - 0.6 * quiet;

            // Calm behind the text: dimmer and flatter.
            float contrast = mix(1.0, calmLevels.y, quiet);
            float level = mix(1.0, calmLevels.x, quiet);
            float shade = mix(0.3, lit, contrast) * level;

            float3 albedo = mix(deep, body, smoothstep(0.2, 0.8, fbm(q * float2(1.1, 3.3) + 6.0)));
            // Fine mineral grit darkens and breaks up every face, so the rock never reads as smooth slate.
            float grit = 0.6 + 0.8 * noise(q * float2(120.0, 220.0) + 3.0) * noise(q * float2(55.0, 95.0) + 8.0) * 2.0;
            float3 col = albedo * (0.35 + 1.7 * shade) * mix(1.0, grit, 0.55);
            float3 lipColor = mix(edge, cyanLip, 0.5 * (1.0 - smoothstep(0.45, 0.7, f.x)));
            col += lipColor * pow(shade, 3.0) * 0.8 * bands * grit;
            col += mix(lip, lipColor, 0.5) * (big.bevel + small.bevel * 0.6 + layerLip * 0.8) * lambert * occlusion * 0.35 * bands * level;
            col += crackColor * crackLight * 1.25 * mix(1.0, grit, 0.5);
            col += mix(cyanLip, amberLip, gemWarm) * gemLight * 0.35;
            return half4(half3(col), 1.0);
        }
        """;

    /// <summary>
    /// The SkSL drawn every frame over the baked stone: the fractures' halo, sheath, and core in their colors with light
    /// travelling slowly along them, mineral flecks twinkling beside them, and the slab's rounded, glass-rimmed edge.
    /// </summary>
    internal const string Source = """
        uniform shader stone;
        uniform shader cracks;
        uniform float2 size;
        uniform float time;
        uniform float radius;
        uniform float2 seed;
        uniform float3 cyanHalo;
        uniform float3 cyanSheath;
        uniform float3 cyanCore;
        uniform float3 amberHalo;
        uniform float3 amberSheath;
        uniform float3 amberCore;
        uniform float4 gains;
        uniform float3 rimColor;
        uniform float view;

        float hash(float2 p) {
            p = fract(p * float2(123.34, 456.21));
            p += dot(p, p + 45.32);
            return fract(p.x * p.y);
        }

        float roundedBox(float2 p, float2 extent, float r) {
            float2 q = abs(p) - extent + r;
            return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
        }

        half4 main(float2 xy) {
            float3 col = float3(stone.eval(xy).rgb);
            float3 c = float3(cracks.eval(xy).rgb) * (view < 0.5 || (view > 4.5 && view < 5.5) ? 1.0 : 0.0);
            if (view > 4.5 && view < 5.5) {
                col = float3(0.0);
            }
            float core = c.r;
            float sheath = c.g;
            float halo = c.b;

            // Cyan fractures gather to the left, amber to the right; none cross the middle.
            float2 f = xy / size;
            float warm = smoothstep(0.42, 0.58, f.x);

            // Light travels slowly up the fractures; the stone breathes with it.
            float2 uv = xy / size.y;
            float along = uv.x * 1.3 - uv.y * 1.9 + 0.3 * sin(uv.y * 4.0 + seed.x);
            float p1 = pow(max(0.5 + 0.5 * sin(along * 3.0 - time * 0.7), 0.0), 6.0);
            float p2 = pow(max(0.5 + 0.5 * sin(along * 1.9 + 2.3 - time * 0.45), 0.0), 8.0);
            float pulse = max(p1, p2 * 0.85);
            float breathe = 0.9 + 0.1 * sin(time * 0.4 + warm * 2.4);
            float flow = (0.7 + 0.3 * pulse) * breathe;

            // The fractures' light is broken up by the rock it shines through: grains of brighter and darker light.
            float grain = 0.6 + 0.8 * hash(floor(xy * 0.75) + floor(seed * 31.0));
            col += mix(cyanHalo, amberHalo, warm) * halo * gains.x * flow * mix(1.0, grain, 0.5);
            col += mix(cyanSheath, amberSheath, warm) * sheath * gains.y * flow * mix(1.0, grain, 0.35);
            col = mix(col, mix(cyanCore, amberCore, warm), clamp(core * gains.z * mix(1.0, gains.w, warm) * (0.75 + 0.25 * pulse), 0.0, 1.0));

            // Flecks of mineral beside the fractures catch the light and twinkle.
            float2 grid = floor(xy / 4.0);
            float2 cell = grid + floor(seed * 97.0);
            float h = hash(cell);
            float2 centre = (grid + 0.25 + 0.5 * float2(hash(cell + 3.1), hash(cell + 8.7))) * 4.0;
            float fleck = 1.0 - smoothstep(0.3, 1.0, length(xy - centre));
            float sparkle = step(0.86, h) * fleck * smoothstep(0.1, 0.5, halo) * (1.0 - core);
            float twinkle = max(sin(time * (0.5 + 1.6 * hash(cell + 1.7)) + h * 40.0), 0.0);
            col += mix(cyanCore, amberCore, warm) * sparkle * twinkle * 0.7 * (view < 0.5 ? 1.0 : 0.0);

            // A rounded edge, anti-aliased, with a thin glass rim all round that catches more light along the top.
            float sd = roundedBox(xy - size * 0.5, size * 0.5 - 0.5, radius);
            float alpha = 1.0 - smoothstep(-0.75, 0.75, sd);
            float rim = 1.0 - smoothstep(0.0, 1.2, abs(sd + 0.9));
            col += rimColor * rim * (0.22 + 0.28 * (1.0 - smoothstep(0.0, 0.5, f.y)));
            return half4(half3(col) * half(alpha), half(alpha));
        }
        """;

    /// <summary>Compiles a shader, or returns null (with the reason traced) where it cannot run.</summary>
    internal static SKRuntimeEffect? Compile(string source, string name)
    {
        try
        {
            var effect = SKRuntimeEffect.CreateShader(source, out var errors);
            if (effect is null)
            {
                System.Diagnostics.Trace.TraceWarning($"The splash {name} shader did not compile: {errors}");
            }

            return effect;
        }
#pragma warning disable CA1031 // Decoration must never stop start-up; the plain card is drawn instead.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            System.Diagnostics.Trace.TraceWarning($"The splash {name} shader is unavailable: {ex.Message}");
            return null;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (BakeShader.Value is not { } bake || LightShader.Value is not { } light
            || ElementComposition.GetElementVisual(this)?.Compositor is not { } compositor)
        {
            return;
        }

        _visual = compositor.CreateCustomVisual(new MarbleVisual(bake, light));
        _visual.Size = new Vector(Bounds.Width, Bounds.Height);
        ElementComposition.SetElementChildVisual(this, _visual);
        _visual.SendHandlerMessage(new Start(Seed, FrozenSeconds, ForAbout, View));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_visual is not null)
        {
            _visual.SendHandlerMessage(Stop.Instance);
            ElementComposition.SetElementChildVisual(this, null);
            _visual = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_visual is not null)
        {
            _visual.Size = new Vector(e.NewSize.Width, e.NewSize.Height);
        }
    }

    /// <summary>The plain card, under the marble, so it shows wherever the shader cannot be drawn.</summary>
    public override void Render(DrawingContext context)
    {
        if (Bounds.Width >= 1 && Bounds.Height >= 1)
        {
            context.DrawRectangle(FallbackFill, null, new RoundedRect(new Rect(Bounds.Size), CornerRadius));
        }
    }

    private sealed record Start(Vector Seed, double? FrozenSeconds, bool About, MarbleView View);

    private sealed class Stop
    {
        public static readonly Stop Instance = new();
    }

    /// <summary>
    /// Bakes the still stone on the render thread when the size or scale changes, then draws the moving light over it
    /// each frame, asking for the next frame at most every <see cref="FrameInterval"/>.
    /// </summary>
    private sealed class MarbleVisual(SKRuntimeEffect bake, SKRuntimeEffect light) : CompositionCustomVisualHandler, IDisposable
    {
        private readonly SKPaint _paint = new() { IsAntialias = true };
        private Vector _seed;
        private bool _about;
        private MarbleView _view;
        private TimeSpan? _start;
        private TimeSpan _lastFrame;
        private double? _frozen;
        private bool _running;
        private bool _stopped;

        private Baked? _baked;

        // A bake Skia could not make (no surface) is not retried every frame, only when the size or scale changes.
        private (Vector Size, float Scale)? _failed;

        public override void OnMessage(object message)
        {
            switch (message)
            {
                case Start start:
                    _seed = start.Seed;
                    _about = start.About;
                    _view = start.View;
                    _frozen = start.FrozenSeconds;
                    _start = null;
                    _running = start.FrozenSeconds is null;
                    _baked?.Dispose();
                    _baked = null;
                    Invalidate();
                    if (_running)
                    {
                        RegisterForNextAnimationFrameUpdate();
                    }

                    break;
                case Stop:
                    _running = false;
                    _stopped = true;
                    Dispose();
                    break;
            }
        }

        public override void OnAnimationFrameUpdate()
        {
            if (!_running)
            {
                return;
            }

            if (CompositionNow - _lastFrame >= FrameInterval)
            {
                _lastFrame = CompositionNow;
                Invalidate();
            }

            RegisterForNextAnimationFrameUpdate();
        }

        public override void OnRender(ImmediateDrawingContext drawingContext)
        {
            var size = EffectiveSize;
            if (_stopped || size.X < 1 || size.Y < 1 || drawingContext.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
            {
                return;
            }

            _start ??= CompositionNow;
            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            var matrix = canvas.TotalMatrix;
            var scale = Math.Max(1f, MathF.Sqrt((matrix.ScaleX * matrix.ScaleX) + (matrix.SkewY * matrix.SkewY)));
            if (_baked is null || !_baked.Fits(size, scale))
            {
                if (_failed == (size, scale))
                {
                    return;
                }

                _baked?.Dispose();
                _baked = Baked.Create(bake, lease.GrContext, size, scale, _seed, _about, _view);
                _failed = _baked is null ? (size, scale) : null;
                if (_baked is null)
                {
                    return;
                }
            }

            using var uniforms = new SKRuntimeEffectUniforms(light)
            {
                ["size"] = new[] { (float)size.X, (float)size.Y },
                ["time"] = (float)(_frozen ?? (CompositionNow - _start.Value).TotalSeconds),
                ["radius"] = (float)CornerRadius,
                ["seed"] = new[] { (float)_seed.X, (float)_seed.Y },
                ["cyanHalo"] = CyanHalo,
                ["cyanSheath"] = CyanSheath,
                ["cyanCore"] = CyanCore,
                ["amberHalo"] = AmberHalo,
                ["amberSheath"] = AmberSheath,
                ["amberCore"] = AmberCore,
                ["gains"] = Gains,
                ["rimColor"] = RimColor,
                ["view"] = (float)_view,
            };
            using var children = new SKRuntimeEffectChildren(light) { ["stone"] = _baked.Stone, ["cracks"] = _baked.Cracks };
            using var shader = light.ToShader(uniforms, children);
            _paint.Shader = shader;
            canvas.DrawRect(SKRect.Create((float)size.X, (float)size.Y), _paint);
            _paint.Shader = null;
        }

        public void Dispose()
        {
            _baked?.Dispose();
            _baked = null;
            _paint.Dispose();
        }

        private static readonly float[] CyanHalo = Rgb(F7Art.Marble.CyanHalo);
        private static readonly float[] CyanSheath = Rgb(F7Art.Marble.CyanSheath);
        private static readonly float[] CyanCore = Rgb(F7Art.Marble.CyanCore);
        private static readonly float[] AmberHalo = Rgb(F7Art.Marble.AmberHalo);
        private static readonly float[] AmberSheath = Rgb(F7Art.Marble.AmberSheath);
        private static readonly float[] AmberCore = Rgb(F7Art.Marble.AmberCore);
        private static readonly float[] RimColor = Rgb(F7Art.Marble.Rim);
        private static readonly float[] Gains = [F7Art.Marble.HaloGain, F7Art.Marble.SheathGain, F7Art.Marble.CoreGain, F7Art.Marble.AmberCoreGain];

        private static float[] Rgb(SKColor color) => [color.Red / 255f, color.Green / 255f, color.Blue / 255f];

        /// <summary>The still stone at one size and scale: its lit color and where its fractures are, as image shaders.</summary>
        private sealed class Baked : IDisposable
        {
            private readonly SKImage _stone;
            private readonly SKImage _cracks;
            private readonly Vector _size;
            private readonly float _scale;

            private Baked(SKImage stone, SKImage cracks, Vector size, float scale)
            {
                _stone = stone;
                _cracks = cracks;
                _size = size;
                _scale = scale;
                var local = SKMatrix.CreateScale(1 / scale, 1 / scale);
                var sampling = new SKSamplingOptions(SKFilterMode.Linear);
                Stone = stone.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling, local);
                Cracks = cracks.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling, local);
            }

            public SKShader Stone { get; }

            public SKShader Cracks { get; }

            public bool Fits(Vector size, float scale) => size == _size && Math.Abs(scale - _scale) < 0.01f;

            /// <summary>Renders both passes at device resolution, on the GPU where there is one. Null if Skia cannot.</summary>
            public static Baked? Create(SKRuntimeEffect bake, GRContext? context, Vector size, float scale, Vector seed, bool about, MarbleView view)
            {
                var info = new SKImageInfo(
                    (int)Math.Ceiling(size.X * scale),
                    (int)Math.Ceiling(size.Y * scale),
                    SKColorType.Rgba8888,
                    SKAlphaType.Premul);
                using var surface = context is not null ? SKSurface.Create(context, false, info) : SKSurface.Create(info);
                if (surface is null)
                {
                    return null;
                }

                // The fractures first: their light, and the field (their reach and channel) the stone is shaped and lit by.
                using var glowSurface = context is not null ? SKSurface.Create(context, false, info) : SKSurface.Create(info);
                if (glowSurface is null)
                {
                    return null;
                }

                foreach (var canvas in new[] { surface.Canvas, glowSurface.Canvas })
                {
                    canvas.Clear(SKColors.Black);
                    canvas.Save();
                    canvas.Scale((float)(scale * size.Y));
                }

                Fractures.Draw(surface.Canvas, glowSurface.Canvas, size, seed, about);
                surface.Canvas.Restore();
                glowSurface.Canvas.Restore();
                using var glow = glowSurface.Snapshot();
                var local = SKMatrix.CreateScale(1 / scale, 1 / scale);
                var sampling = new SKSamplingOptions(SKFilterMode.Linear);
                using var glowShader = glow.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling, local);

                var cracks = surface.Snapshot();
                var m = F7Art.Marble.KeyLight;
                using var uniforms = new SKRuntimeEffectUniforms(bake)
                {
                    ["size"] = new[] { (float)size.X, (float)size.Y },
                    ["seed"] = new[] { (float)seed.X, (float)seed.Y },
                    ["strata"] = F7Art.Marble.StrataDegrees * MathF.PI / 180,
                    ["terraces"] = F7Art.Marble.Terraces,
                    ["keyLight"] = new[] { m.X, m.Y, m.Z },
                    ["deep"] = Rgb(F7Art.Marble.Deep),
                    ["body"] = Rgb(F7Art.Marble.Body),
                    ["edge"] = Rgb(F7Art.Marble.Edge),
                    ["lip"] = Rgb(F7Art.Marble.Lip),
                    ["cyanLip"] = Rgb(F7Art.Marble.CyanLip),
                    ["amberLip"] = Rgb(F7Art.Marble.AmberLip),
                    ["gem"] = about
                        ? new[] { F7Art.Splash.GemX, F7Art.Splash.AboutGemY, F7Art.Splash.GemRadius * F7Art.Splash.AboutGemScale }
                        : new[] { F7Art.Splash.GemX, F7Art.Splash.GemY, F7Art.Splash.GemRadius },
                    ["calmTitle"] = Rect(about ? F7Art.Marble.CalmAboutTitle : F7Art.Marble.CalmTitle),
                    ["calmFooter"] = Rect(about ? F7Art.Marble.CalmAboutFooter : F7Art.Marble.CalmFooter),
                    ["calmLevels"] = new[] { F7Art.Marble.CalmBrightness, F7Art.Marble.CalmContrast, 0f },
                    ["view"] = (float)view,
                };
                using var children = new SKRuntimeEffectChildren(bake) { ["field"] = glowShader };
                using (var shader = bake.ToShader(uniforms, children))
                using (var paint = new SKPaint { Shader = shader })
                {
                    var canvas = surface.Canvas;
                    canvas.Save();
                    canvas.Clear(SKColors.Black);
                    canvas.Scale(scale);
                    canvas.DrawRect(SKRect.Create((float)size.X, (float)size.Y), paint);
                    canvas.Restore();
                }

                // Kept as raster images: Skia uploads them once and reuses the texture, and releasing them never needs the
                // GPU context, whichever thread and moment that happens on.
                var stoneRaster = Raster(surface.Snapshot());
                var cracksRaster = Raster(cracks);
                if (stoneRaster is null || cracksRaster is null)
                {
                    stoneRaster?.Dispose();
                    cracksRaster?.Dispose();
                    return null;
                }

                return new Baked(stoneRaster, cracksRaster, size, scale);

                // An image already in memory comes back as the same managed object, which must then not be disposed.
                static SKImage? Raster(SKImage image)
                {
                    var raster = image.ToRasterImage(true);
                    if (!ReferenceEquals(raster, image))
                    {
                        image.Dispose();
                    }

                    return raster;
                }

                static float[] Rect(SKRect r) => [r.Left, r.Top, r.Right, r.Bottom];
            }

            public void Dispose()
            {
                Stone.Dispose();
                Cracks.Dispose();
                _stone.Dispose();
                _cracks.Dispose();
            }
        }
    }
}

/// <summary>A stage of the marble, drawn on its own for review; <see cref="Final"/> is the finished slab.</summary>
internal enum MarbleView
{
    Final = 0,
    Height = 1,
    Normals = 2,
    NeutralStone = 3,
    FractureGeometry = 4,
    FractureEmission = 5,
    FractureLight = 6,
}
