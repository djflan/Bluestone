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
internal sealed class MarbleSlab : Control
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

    private CompositionCustomVisual? _visual;

    /// <summary>
    /// The SkSL that renders the still stone once per size. <c>pass</c> 0 gives the lit stone's color; pass 1 gives the
    /// fractures (red: their white-hot cores; green: their saturated sheaths; blue: their halo and the light it throws on
    /// the relief beside them). Positions in logical pixels; the slab's height is the pattern's unit.
    /// <list type="bullet">
    /// <item>The stone is a height field of terraces across strata rising to the right: each terrace climbs slowly to a
    /// lit lip and breaks off in a shadowed cliff, offset block by block, over broad swathes and fine flaked grain. A
    /// grazing key light from the upper left shades it from its normal.</item>
    /// <item>Fractures run along trunks (<see cref="F7Art.Marble.Trunks"/>) in straight segments with sharp kinks, at
    /// three scales, as lightning and cracked stone do, with branches forking off; each launch's seed redraws them.</item>
    /// <item>The stone near a fracture, or near the gem, is lit from that side: its lips take the light's color.</item>
    /// </list>
    /// </summary>
    internal const string BakeSource = """
        uniform float2 size;
        uniform float2 seed;
        uniform float pass;
        uniform float strata;
        uniform float terraces;
        uniform float3 keyLight;
        uniform float3 deep;
        uniform float3 body;
        uniform float3 lip;
        uniform float3 cyanLip;
        uniform float3 amberLip;
        uniform float4 trunks[6];
        uniform float4 trunkStyle[6];
        uniform float3 gem;
        uniform float4 calmTitle;
        uniform float4 calmFooter;
        uniform float calmFeather;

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
            for (int i = 0; i < 5; i++) {
                v += a * noise(p);
                p = p * 2.03 + float2(17.1, 9.2);
                a *= 0.5;
            }
            return v / 0.96875;
        }

        // Piecewise-linear noise along a line: straight runs with sharp kinks, and its slope.
        float kinked(float x, float s) {
            float i = floor(x);
            return mix(hash(float2(i, s)), hash(float2(i + 1.0, s)), fract(x)) * 2.0 - 1.0;
        }

        float kinkSlope(float x, float s) {
            float i = floor(x);
            return (hash(float2(i + 1.0, s)) - hash(float2(i, s))) * 2.0;
        }

        // How far a fracture strays from its straight line, at a distance along it: a broad bend, then kinks about
        // 0.045 of the slab long, then finer jags.
        float2 stray(float along, float s, float amp) {
            float d = kinked(along / 0.22, s) * 0.045 + kinked(along / 0.045, s + 7.0) * 0.016
                    + kinked(along / 0.017, s + 13.0) * 0.006 + kinked(along / 0.007, s + 19.0) * 0.0022;
            float k = kinkSlope(along / 0.22, s) * 0.045 / 0.22 + kinkSlope(along / 0.045, s + 7.0) * 0.016 / 0.045
                    + kinkSlope(along / 0.017, s + 13.0) * 0.006 / 0.017 + kinkSlope(along / 0.007, s + 19.0) * 0.0022 / 0.007;
            return float2(d, k) * amp;
        }

        // Distance (in slab heights) from p to a fracture running from a to b; y is how far along it (0 to 1).
        float2 bolt(float2 p, float2 a, float2 b, float s, float amp) {
            float2 d = b - a;
            float len = length(d);
            float2 t = d / len;
            float2 q = p - a;
            float along = dot(q, t);
            float across = dot(q, float2(-t.y, t.x));
            float2 st = stray(along, s, amp);
            float off = abs(across - st.x) / sqrt(1.0 + st.y * st.y);
            return float2(max(off, max(-along, along - len)), along / len);
        }

        // The point a distance along a fracture, kinks included.
        float2 boltAt(float2 a, float2 b, float u, float s, float amp) {
            float2 d = b - a;
            float len = length(d);
            float2 t = d / len;
            return a + t * (u * len) + float2(-t.y, t.x) * stray(u * len, s, amp).x;
        }

        float2 toward(float2 p, float2 a, float2 b) {
            float2 ab = b - a;
            float2 c = a + ab * clamp(dot(p - a, ab) / dot(ab, ab), 0.0, 1.0);
            float2 d = c - p;
            return d / max(length(d), 1e-5);
        }

        float2 turn(float2 p, float a) {
            float c = cos(a);
            float s = sin(a);
            return float2(c * p.x - s * p.y, s * p.x + c * p.y);
        }

        // 1 inside a rectangle (left, top, right, bottom), fading out over soft.
        float calm(float2 f, float4 r, float soft) {
            float2 c = clamp(f, r.xy, r.zw);
            return 1.0 - smoothstep(0.0, soft, length(f - c));
        }

        // The stone's height: terraces across the strata (rising down-right to a lip, then a cliff), over broad swathes.
        // .y is how far up its terrace the point is (0 at the cliff's foot, 1 at the lip).
        float2 height(float2 uv) {
            // Strata coordinates: x along the strata (rising to the right), y across them (down and to the right).
            float2 q = turn(uv + seed, strata);
            float2 w = float2(fbm(q * float2(0.8, 2.4) + 1.7), fbm(q * float2(0.8, 2.4) + 9.2)) - 0.5;
            float2 s = q + w * float2(0.22, 0.06);
            float t = s.y * terraces + fbm(s * float2(1.0, 3.0) + 4.0) * 2.2;
            float band = floor(t);
            t += (hash(float2(band, floor(s.x * 2.6 + hash(float2(band, 3.0)) * 4.0))) - 0.5) * 0.7;
            float f = fract(t);
            float swath = 0.35 + 0.65 * smoothstep(0.3, 0.72, fbm(s * float2(0.9, 2.7) + 11.0));
            float h = swath * (f * 0.045) + fbm(s * float2(2.2, 6.6)) * 0.02;
            return float2(h, f * swath);
        }

        half4 main(float2 xy) {
            float2 uv = xy / size.y;
            float2 f = xy / size;
            float aspect = size.x / size.y;
            float e = 1.0 / size.y;

            float quiet = max(calm(f, calmTitle, calmFeather), calm(f, calmFooter, calmFeather));
            float2 h0 = height(uv);
            float hx = height(uv + float2(e, 0.0)).x;
            float hy = height(uv + float2(0.0, e)).x;

            // Fine flaked grain lives only in the normal, so it textures the light without changing the form.
            float2 g = float2(noise(uv * 120.0 + seed * 9.0) - noise(uv * 120.0 + seed * 9.0 + float2(0.6, 0.0)),
                              noise(uv * 120.0 + seed * 9.0) - noise(uv * 120.0 + seed * 9.0 + float2(0.0, 0.6)));
            float3 n = normalize(float3((h0.x - hx) / e + g.x * 0.35, (h0.x - hy) / e + g.y * 0.35, 1.0));

            float3 l = normalize(keyLight);
            float lambert = max(dot(n, l), 0.0);

            // The terrace climbs out of the shadow of the cliff above it to its lit lip, then breaks off.
            float terrace = smoothstep(0.0, 0.85, h0.y) * (1.0 - smoothstep(0.9, 1.0, h0.y));
            float shade = lambert * (0.25 + 0.75 * terrace);

            // Calm behind the text: half as bright, a third the contrast. Elsewhere, more detail toward the slab's edges.
            float edge = smoothstep(0.15, 0.55, length((f - float2(0.55, 0.5)) * float2(1.0, 1.3)));
            shade = mix(shade, 0.35 + (shade - 0.35) * 0.35, quiet) * mix(1.0, 0.5, quiet) * (0.8 + 0.35 * edge);

            // The fractures: trunks and their branches.
            float core = 0.0;
            float sheath = 0.0;
            float halo = 0.0;
            float cool = 0.0;
            float warm = 0.0;
            float best = 0.0;
            float2 lightFrom = float2(0.0);
            for (int i = 0; i < 6; i++) {
                float4 tr = trunks[i];
                float4 st = trunkStyle[i];
                float salt = st.w + floor(seed.x * 13.0 + seed.y * 7.0);
                float2 a = float2((tr.x + (hash(float2(salt, 1.0)) - 0.5) * 0.05) * aspect, tr.y + (hash(float2(salt, 2.0)) - 0.5) * 0.05);
                float2 b = float2((tr.z + (hash(float2(salt, 3.0)) - 0.5) * 0.05) * aspect, tr.w + (hash(float2(salt, 4.0)) - 0.5) * 0.05);

                // Only fractures near enough to light this point are traced.
                float2 ab = b - a;
                float2 nearest = a + ab * clamp(dot(uv - a, ab) / dot(ab, ab), 0.0, 1.0);
                if (length(uv - nearest) < 0.42 && st.y > 0.0) {
                    for (int j = 0; j < 7; j++) {
                        float fj = float(j);
                        float on = step(fj, st.z);
                        float2 from = a;
                        float2 to = b;
                        float amp = 1.0;
                        float width = 1.0;
                        float strength = st.y;
                        float s = salt * 3.1;
                        if (j > 0) {
                            // A branch forks off the trunk, 35 to 70 degrees to either side, and thins out.
                            float u = 0.12 + 0.76 * hash(float2(salt, fj * 5.3));
                            from = boltAt(a, b, u, salt * 3.1, 1.0);
                            float side = hash(float2(salt, fj * 7.7)) < 0.5 ? -1.0 : 1.0;
                            float angle = side * (0.6 + 0.6 * hash(float2(salt, fj * 9.1)));
                            float reach = 0.05 + 0.11 * hash(float2(salt, fj * 2.9));
                            to = from + turn(normalize(ab), angle) * reach;
                            amp = 0.55;
                            width = 0.45;
                            strength *= 0.75 * on;
                            s = salt * 3.1 + fj * 17.0;
                        }

                        float2 bl = bolt(uv, from, to, s, amp);
                        float fade = j > 0 ? 1.0 - smoothstep(0.35, 1.0, bl.y) : smoothstep(-0.05, 0.08, bl.y) * (1.0 - smoothstep(0.92, 1.05, bl.y));
                        float w = strength * fade;
                        float d = bl.x;
                        core = max(core, w * (1.0 - smoothstep(0.0007 * width, 0.003 * width, d)));
                        sheath = max(sheath, w * exp(-(d * d) / (0.0001 * width * width)));
                        float glow = w * exp(-d / (mix(0.036, 0.022, st.x) * (0.55 + 0.45 * width)));
                        halo += glow;
                        warm += glow * st.x;
                        cool += glow * (1.0 - st.x);
                        if (glow > best) {
                            best = glow;
                            lightFrom = toward(uv, from, to);
                        }
                    }
                }
            }

            halo = clamp(halo, 0.0, 1.0);
            float warmth = (warm + 1e-4) / (warm + cool + 2e-4);

            // Light from the fractures falls on the faces turned toward them.
            float facing = max(dot(n, normalize(float3(lightFrom * 0.85, 0.5))), 0.0);

            // The gem lights the stone round it: cyan to its left, amber to its right.
            float2 gemAt = float2(gem.x * aspect, gem.y);
            float2 toGem = gemAt - uv;
            float gemDistance = max(length(toGem) - gem.z * 0.9, 0.0);
            float gemLight = exp(-gemDistance / 0.16) * max(dot(n, normalize(float3(toGem / max(length(toGem), 1e-4) * 0.8, 0.35))), 0.0);
            float gemAngle = degrees(atan(-toGem.y, -toGem.x));
            float gemWarm = smoothstep(-60.0, -35.0, gemAngle) * (1.0 - smoothstep(85.0, 105.0, gemAngle));

            if (pass < 0.5) {
                float cloud = fbm(turn(uv + seed, strata) * float2(1.1, 3.3) + 6.0);
                float3 col = mix(deep, body, smoothstep(0.2, 0.8, cloud)) * (0.45 + 1.4 * shade);
                float3 lipColor = mix(lip, mix(cyanLip, amberLip, warmth), clamp(halo * 1.6, 0.0, 1.0));
                col += lipColor * pow(shade, 3.0) * 0.55;
                col += mix(cyanLip, amberLip, warmth) * halo * facing * (0.35 + 0.65 * terrace) * 0.55;
                col += mix(cyanLip, amberLip, gemWarm) * gemLight * (0.3 + 0.7 * terrace) * 0.35 * (1.0 - 0.6 * quiet);
                return half4(half3(col), 1.0);
            }

            // Fractures sink into the cliff shadows they cross.
            float depth = 0.6 + 0.4 * smoothstep(0.0, 0.2, terrace);
            return half4(half(core * depth), half(sheath * depth), half(halo * (0.35 + 0.65 * facing)), 1.0);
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
        uniform float3 gains;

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
            float3 c = float3(cracks.eval(xy).rgb);
            float core = c.r;
            float sheath = c.g;
            float halo = c.b;

            // Cyan fractures gather to the left, amber to the right; none cross the middle.
            float2 f = xy / size;
            float warm = smoothstep(0.42, 0.58, f.x);

            // Light travels slowly up the fractures; the stone breathes with it.
            float2 uv = xy / size.y;
            float along = uv.x * 1.3 - uv.y * 1.9 + 0.3 * sin(uv.y * 4.0 + seed.x);
            float p1 = pow(0.5 + 0.5 * sin(along * 3.0 - time * 0.7), 6.0);
            float p2 = pow(0.5 + 0.5 * sin(along * 1.9 + 2.3 - time * 0.45), 8.0);
            float pulse = max(p1, p2 * 0.85);
            float breathe = 0.9 + 0.1 * sin(time * 0.4 + warm * 2.4);
            float flow = (0.7 + 0.3 * pulse) * breathe;

            col += mix(cyanHalo, amberHalo, warm) * halo * gains.x * flow;
            col += mix(cyanSheath, amberSheath, warm) * sheath * gains.y * flow;
            col = mix(col, mix(cyanCore, amberCore, warm), clamp(core * gains.z * (0.75 + 0.25 * pulse), 0.0, 1.0));

            // Flecks of mineral beside the fractures catch the light and twinkle.
            float2 grid = floor(xy / 4.0);
            float2 cell = grid + floor(seed * 97.0);
            float h = hash(cell);
            float2 centre = (grid + 0.25 + 0.5 * float2(hash(cell + 3.1), hash(cell + 8.7))) * 4.0;
            float fleck = 1.0 - smoothstep(0.3, 1.0, length(xy - centre));
            float sparkle = step(0.86, h) * fleck * smoothstep(0.1, 0.5, halo) * (1.0 - core);
            float twinkle = max(sin(time * (0.5 + 1.6 * hash(cell + 1.7)) + h * 40.0), 0.0);
            col += mix(cyanCore, amberCore, warm) * sparkle * twinkle * 0.7;

            // A rounded edge, anti-aliased, with a thin glass rim all round that catches more light along the top.
            float sd = roundedBox(xy - size * 0.5, size * 0.5 - 0.5, radius);
            float alpha = 1.0 - smoothstep(-0.75, 0.75, sd);
            float rim = 1.0 - smoothstep(0.0, 1.2, abs(sd + 0.9));
            col += float3(0.56, 0.71, 0.78) * rim * (0.22 + 0.28 * smoothstep(0.5, 0.0, f.y));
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
        _visual.SendHandlerMessage(new Start(Seed, FrozenSeconds));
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

    private sealed record Start(Vector Seed, double? FrozenSeconds);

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
        private TimeSpan? _start;
        private TimeSpan _lastFrame;
        private double? _frozen;
        private bool _running;

        private Baked? _baked;

        public override void OnMessage(object message)
        {
            switch (message)
            {
                case Start start:
                    _seed = start.Seed;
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
            if (size.X < 1 || size.Y < 1 || drawingContext.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
            {
                return;
            }

            _start ??= CompositionNow;
            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            var matrix = canvas.TotalMatrix;
            var scale = Math.Max(1f, MathF.Sqrt((matrix.ScaleX * matrix.ScaleX) + (matrix.SkewY * matrix.SkewY)));
            if (_baked is null || !_baked.Fits(size, scale, lease.GrContext))
            {
                _baked?.Dispose();
                _baked = Baked.Create(bake, lease.GrContext, size, scale, _seed);
                if (_baked is null)
                {
                    return;
                }
            }

            var uniforms = new SKRuntimeEffectUniforms(light)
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
            };
            var children = new SKRuntimeEffectChildren(light) { ["stone"] = _baked.Stone, ["cracks"] = _baked.Cracks };
            using var shader = light.ToShader(uniforms, children);
            _paint.Shader = shader;
            canvas.DrawRect(SKRect.Create((float)size.X, (float)size.Y), _paint);
            _paint.Shader = null;
        }

        public void Dispose()
        {
            _baked?.Dispose();
            _baked = null;
        }

        private static readonly float[] CyanHalo = Rgb(F7Art.Marble.CyanHalo);
        private static readonly float[] CyanSheath = Rgb(F7Art.Marble.CyanSheath);
        private static readonly float[] CyanCore = Rgb(F7Art.Marble.CyanCore);
        private static readonly float[] AmberHalo = Rgb(F7Art.Marble.AmberHalo);
        private static readonly float[] AmberSheath = Rgb(F7Art.Marble.AmberSheath);
        private static readonly float[] AmberCore = Rgb(F7Art.Marble.AmberCore);
        private static readonly float[] Gains = [F7Art.Marble.HaloGain, F7Art.Marble.SheathGain, F7Art.Marble.CoreGain];

        private static float[] Rgb(SKColor color) => [color.Red / 255f, color.Green / 255f, color.Blue / 255f];

        private static readonly float[] TrunkLines = [.. F7Art.Marble.Trunks.SelectMany(t => new[] { t.From.X, t.From.Y, t.To.X, t.To.Y })];
        private static readonly float[] TrunkStyles = [.. F7Art.Marble.Trunks.Select((t, i) => (t, i)).SelectMany(x => new[] { x.t.Warm, x.t.Strength, x.t.Branches, (x.i * 11.3f) + 1 })];

        /// <summary>The still stone at one size and scale: its lit color and where its fractures are, as image shaders.</summary>
        private sealed class Baked : IDisposable
        {
            private readonly SKImage _stone;
            private readonly SKImage _cracks;
            private readonly Vector _size;
            private readonly float _scale;
            private readonly GRContext? _context;

            private Baked(SKImage stone, SKImage cracks, Vector size, float scale, GRContext? context)
            {
                _stone = stone;
                _cracks = cracks;
                _size = size;
                _scale = scale;
                _context = context;
                var local = SKMatrix.CreateScale(1 / scale, 1 / scale);
                var sampling = new SKSamplingOptions(SKFilterMode.Linear);
                Stone = stone.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling, local);
                Cracks = cracks.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, sampling, local);
            }

            public SKShader Stone { get; }

            public SKShader Cracks { get; }

            public bool Fits(Vector size, float scale, GRContext? context) =>
                size == _size && Math.Abs(scale - _scale) < 0.01f && ReferenceEquals(context, _context);

            /// <summary>Renders both passes at device resolution, on the GPU where there is one. Null if Skia cannot.</summary>
            public static Baked? Create(SKRuntimeEffect bake, GRContext? context, Vector size, float scale, Vector seed)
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

                var stone = Pass(0);
                var cracks = Pass(1);
                return new Baked(stone, cracks, size, scale, context);

                SKImage Pass(float pass)
                {
                    var m = F7Art.Marble.KeyLight;
                    var uniforms = new SKRuntimeEffectUniforms(bake)
                    {
                        ["size"] = new[] { (float)size.X, (float)size.Y },
                        ["seed"] = new[] { (float)seed.X, (float)seed.Y },
                        ["pass"] = pass,
                        ["strata"] = -F7Art.Marble.StrataDegrees * MathF.PI / 180,
                        ["terraces"] = F7Art.Marble.Terraces,
                        ["keyLight"] = new[] { m.X, m.Y, m.Z },
                        ["deep"] = Rgb(F7Art.Marble.Deep),
                        ["body"] = Rgb(F7Art.Marble.Body),
                        ["lip"] = Rgb(F7Art.Marble.Lip),
                        ["cyanLip"] = Rgb(F7Art.Marble.CyanLip),
                        ["amberLip"] = Rgb(F7Art.Marble.AmberLip),
                        ["trunks"] = TrunkLines,
                        ["trunkStyle"] = TrunkStyles,
                        ["gem"] = new[] { F7Art.Splash.GemX, F7Art.Splash.GemY, F7Art.Splash.GemRadius },
                        ["calmTitle"] = Rect(F7Art.Marble.CalmTitle),
                        ["calmFooter"] = Rect(F7Art.Marble.CalmFooter),
                        ["calmFeather"] = F7Art.Marble.CalmFeather,
                    };
                    using var shader = bake.ToShader(uniforms);
                    using var paint = new SKPaint { Shader = shader };
                    var canvas = surface.Canvas;
                    canvas.Save();
                    canvas.Clear(SKColors.Black);
                    canvas.Scale(scale);
                    canvas.DrawRect(SKRect.Create((float)size.X, (float)size.Y), paint);
                    canvas.Restore();
                    return surface.Snapshot();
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
