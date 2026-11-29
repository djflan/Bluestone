using SkiaSharp;

namespace Bluestone.Desktop.Brand;

/// <summary>How the edge of the mark is presented.</summary>
internal enum F7Perimeter
{
    /// <summary>No border: the stone's silhouette is its edge. The primary mark.</summary>
    Borderless,

    /// <summary>A thin white perimeter, for placements that need the silhouette held against a busy ground.</summary>
    Thin,

    /// <summary>The perimeter lit from within, with bloom spilling onto what is behind (still; the splash animates it).</summary>
    Emissive,
}

/// <summary>The parts of the mark's light, each of which can be drawn or left out (for review, mostly).</summary>
[Flags]
internal enum F7Layers
{
    None = 0,

    /// <summary>The six facets' gradients.</summary>
    Facets = 1,

    /// <summary>Light inside each facet along the stone's perimeter (<see cref="F7Art.Band"/>).</summary>
    EdgeLight = 2,

    /// <summary>The specular, the sheens, and the travelling glint.</summary>
    Highlights = 4,

    /// <summary>The narrow light caught right at the boundary.</summary>
    Rim = 8,

    /// <summary>The bloom round the stone and the corona.</summary>
    Bloom = 16,

    All = Facets | EdgeLight | Highlights | Rim | Bloom,
}

/// <summary>How to draw the mark: its perimeter, whether it is small (simplified), and whether it is one color.</summary>
internal readonly record struct F7Style(F7Perimeter Perimeter = F7Perimeter.Borderless, bool Small = false, bool Monochrome = false)
{
    /// <summary>
    /// Which parts of the light are left out, when reviewing one on its own. None by default, so a default style draws
    /// everything.
    /// </summary>
    public F7Layers Without { get; init; }

    /// <summary>Which parts of the light are drawn.</summary>
    public F7Layers Layers => F7Layers.All & ~Without;

    /// <summary>The color a monochrome mark is drawn in.</summary>
    public SKColor Ink { get; init; } = SKColors.White;
}

/// <summary>
/// The light on the mark at one moment: each edge's strength, how awake the light is, and where the travelling light is.
/// Reused frame to frame (as are the paints in <see cref="F7Paints"/>), so the mark's own drawing allocates nothing per
/// frame beyond the corona shader's parameters.
/// </summary>
internal sealed class F7Light
{
    /// <summary>Each outer edge's light, as a multiple of its art strength (1 is the still mark).</summary>
    public float[] Edges { get; } = [1, 1, 1, 1, 1, 1];

    /// <summary>0 asleep (the first frame) to 1 fully lit.</summary>
    public float Wake { get; private set; } = 1;

    /// <summary>Where the travelling light is along the perimeter, in edges from the top corner (0–6); negative for none.</summary>
    public float GlintAt { get; private set; } = -1;

    public float GlintStrength { get; private set; }

    /// <summary>The still mark: every edge at its art strength, no travelling light.</summary>
    public static F7Light Still() => new();

    /// <summary>Sets the light <paramref name="seconds"/> after the mark appeared, as <see cref="F7Art.Motion"/> describes.</summary>
    public void At(double seconds)
    {
        var wake = (float)Ease(Math.Clamp(seconds / F7Art.Motion.WakeSeconds, 0, 1));
        Wake = wake;

        // The travelling light sets off from the upper-left (cyan) corner and goes clockwise, over the top to the amber side.
        var lap = seconds / F7Art.Motion.GlintLapSeconds;
        GlintAt = (float)(((5.0 + (6 * lap)) % 6 + 6) % 6);
        GlintStrength = F7Art.Motion.GlintStrength * wake * (float)(0.65 + (0.35 * Math.Sin((seconds * 0.41) + 1.3)));

        for (var k = 0; k < 6; k++)
        {
            var breath = 1 + (F7Art.Motion.Breath * wake * Math.Sin((2 * Math.PI * seconds / F7Art.Motion.BreathPeriods[k]) + (k * 1.7)));
            var asleep = F7Art.Motion.AsleepEdge + ((1 - F7Art.Motion.AsleepEdge) * wake);

            // Circular distance from this edge's middle to the travelling light, in edges.
            var d = Math.Abs(k + 0.5 - GlintAt);
            d = Math.Min(d, 6 - d);
            var spread = F7Art.Motion.GlintSpread;
            var near = Math.Exp(-(d * d) / (2 * spread * spread));
            Edges[k] = (float)((asleep * breath) + (GlintStrength * near));
        }
    }

    private static double Ease(double t) => 1 - Math.Pow(1 - t, 3);
}

/// <summary>The paints one drawing thread reuses for the mark, so drawing frame after frame allocates none.</summary>
internal sealed class F7Paints : IDisposable
{
    private SKPath[]? _facets;
    private float _facetScale;

    public SKPaint Paint { get; } = new() { IsAntialias = true };

    /// <summary>The paint a bloom pass's layer is composited with.</summary>
    public SKPaint Layer { get; } = new();

    /// <summary>
    /// The facets for drawing at <paramref name="scale"/> device pixels per gem unit: each grown about 0.75 of a device
    /// pixel under the neighbour drawn after it, so every anti-aliased seam falls over a facet's fill rather than the
    /// ground. Kept until the scale changes.
    /// </summary>
    public SKPath[] Facets(float scale)
    {
        if (_facets is null || Math.Abs(scale - _facetScale) > 0.01f)
        {
            Release();
            _facets = F7Mark.GrownFacets(0.75f / Math.Max(scale, 1));
            _facetScale = scale;
        }

        return _facets;
    }

    public void Dispose()
    {
        Paint.Dispose();
        Layer.Dispose();
        Release();
    }

    private void Release()
    {
        foreach (var path in _facets ?? [])
        {
            path.Dispose();
        }

        _facets = null;
    }
}

/// <summary>
/// Bluestone's F7 mark: a borderless hexagonal stone of six broad facets, each with its own gradient, lit at its
/// perimeter. One definition (<see cref="F7Art"/>) and one renderer for the splash, About, icons, and exported images.
/// Everything is drawn in gem units (centre 0,0; corners at radius 1) after <see cref="EnterGemSpace"/>.
/// </summary>
internal static class F7Mark
{
    /// <summary>The design box: the mark is drawn centred in a square of this many units.</summary>
    public const float DesignBox = 100;

    /// <summary>The apothem (centre to the middle of an edge) in gem units.</summary>
    public const float Apothem = 0.8660254f;

    private static readonly SKPoint[] Corners = [.. Enumerable.Range(0, 6).Select(Corner)];

    /// <summary>The stone's silhouette, in gem units.</summary>
    public static readonly SKPath Silhouette = Polygon(Corners);

    private static readonly SKPath[] FacetPaths = [.. Enumerable.Range(0, 6).Select(k => Polygon([new(0, 0), Corners[k], Corners[(k + 1) % 6]]))];

    private static readonly SKShader[] FacetShaders = [.. F7Art.Facets.Select(FacetShader)];
    private static readonly SKShader?[] BandShaders = [.. Enumerable.Range(0, 6).Select(BandShader)];
    private static readonly (SKShader Shader, F7Art.Spot Spot)[][] SpotShaders = [.. F7Art.Facets.Select(f => f.Spots.Select(s => (SpotShader(s), s)).ToArray())];
    private static readonly SKShader[] RimShaders = [.. Enumerable.Range(0, 6).Select(RimShader)];
    private static readonly SKShader CoolGlint = Glint(F7Art.Palette.Cyan);
    private static readonly SKShader WarmGlint = Glint(F7Art.Palette.WarmGlint);

    private static readonly SKShader EmissionNear = EmissionShader(F7Art.EmissionNear);
    private static readonly SKShader EmissionFar = EmissionShader(F7Art.EmissionFar);
    private static readonly SKShader[] StillRimShaders = [.. Enumerable.Range(0, 6).Select(k => EdgeGradient(k, F7Art.StillRim[k]))];

    /// <summary>The light the stone gives off a little way out, by direction from its centre (<see cref="F7Art.EmissionWide"/>).</summary>
    public static readonly SKShader Emission = EmissionShader(F7Art.EmissionWide);

    private static readonly SKImageFilter FarFilter = SKImageFilter.CreateBlur(F7Art.Bloom.FarBlur, F7Art.Bloom.FarBlur);
    private static readonly SKImageFilter WideFilter = SKImageFilter.CreateBlur(F7Art.Bloom.WideBlur, F7Art.Bloom.WideBlur);
    private static readonly SKImageFilter NearFilter = SKImageFilter.CreateBlur(F7Art.Bloom.NearBlur, F7Art.Bloom.NearBlur);
    private static readonly SKImageFilter RimFilter = SKImageFilter.CreateBlur(F7Art.Bloom.RimBlur, F7Art.Bloom.RimBlur);
    private static readonly (SKImageFilter Filter, SKShader Light, float Strength, float Spread)[] BloomPasses =
        [(FarFilter, EmissionFar, F7Art.Bloom.FarStrength, 1), (WideFilter, Emission, F7Art.Bloom.WideStrength, F7Art.Bloom.WideSpread)];
    private static readonly SKRect BloomBounds = SKRect.Create(-2.6f, -2.6f, 5.2f, 5.2f);

    /// <summary>Corner <paramref name="k"/> in gem units, clockwise from the top.</summary>
    public static SKPoint Corner(int k)
    {
        var radians = (-90 + (60 * (k % 6))) * MathF.PI / 180;
        return new SKPoint(MathF.Cos(radians), MathF.Sin(radians));
    }

    /// <summary>The point <paramref name="along"/> edges round the perimeter from the top corner (0–6).</summary>
    public static SKPoint OnPerimeter(float along)
    {
        var edge = (int)MathF.Floor(along) % 6;
        var t = along - MathF.Floor(along);
        var a = Corners[edge];
        var b = Corners[(edge + 1) % 6];
        return new SKPoint(a.X + ((b.X - a.X) * t), a.Y + ((b.Y - a.Y) * t));
    }

    /// <summary>
    /// Moves <paramref name="canvas"/> into gem units for a mark centred in <paramref name="width"/> by
    /// <paramref name="height"/>, filling the smaller side with the design box. Returns false if there is no room.
    /// </summary>
    public static bool EnterGemSpace(SKCanvas canvas, float width, float height)
    {
        var size = Math.Min(width, height);
        if (size <= 0)
        {
            return false;
        }

        canvas.Translate(width / 2, height / 2);
        canvas.Scale(size / DesignBox * F7Art.Radius);
        return true;
    }

    /// <summary>Draws the stone itself (no bloom), in gem units.</summary>
    public static void DrawStone(SKCanvas canvas, F7Paints paints, F7Style style, F7Light light)
    {
        var paint = paints.Paint;
        Reset(paint);
        if (style.Monochrome)
        {
            DrawMonochrome(canvas, paint, style, paints.Facets(DeviceScale(canvas)));
            return;
        }

        // At icon sizes (up to 32 device pixels a radius, a 64-pixel icon) the facets are drawn exactly, without
        // anti-aliasing, so each seam lands on the pixel grid as one crisp step; larger, each is grown a little under the
        // facet drawn after it and drawn anti-aliased. Either way they sit inside one anti-aliased silhouette.
        var scale = DeviceScale(canvas);
        var exact = style.Small || scale <= 32;
        var facets = exact ? FacetPaths : paints.Facets(scale);
        canvas.Save();
        canvas.ClipPath(Silhouette, antialias: true);
        for (var k = 0; k < 6; k++)
        {
            var facet = F7Art.Facets[k];
            paint.IsAntialias = !exact;
            if (style.Small)
            {
                paint.Color = facet.Flat;
                canvas.DrawPath(facets[k], paint);
                paint.IsAntialias = true;
                continue;
            }

            paint.Color = style.Layers.HasFlag(F7Layers.Facets) ? SKColors.White : SKColors.Black;
            paint.Shader = style.Layers.HasFlag(F7Layers.Facets) ? FacetShaders[k] : null;
            canvas.DrawPath(facets[k], paint);
            paint.IsAntialias = true;

            canvas.Save();
            canvas.ClipPath(FacetPaths[k], antialias: true);
            var edge = light.Edges[k];
            if (BandShaders[k] is { } band && style.Layers.HasFlag(F7Layers.EdgeLight))
            {
                Light(canvas, paint, band, Math.Min(edge, 1.3f), SKBlendMode.Screen);
            }

            foreach (var (shader, spot) in style.Layers.HasFlag(F7Layers.Highlights) ? SpotShaders[k] : [])
            {
                var strength = spot.Strength * (spot.Hot ? 0.8f + (0.2f * light.Wake) : 1);
                Light(canvas, paint, shader, strength, spot.Hot ? SKBlendMode.Plus : SKBlendMode.Screen);
            }

            canvas.Restore();
        }

        canvas.Restore();
        if (!style.Small && style.Layers.HasFlag(F7Layers.Highlights) && light.GlintAt >= 0 && light.GlintStrength > 0.01f)
        {
            DrawGlint(canvas, paint, light);
        }

        Reset(paint);
        if (style.Perimeter == F7Perimeter.Thin)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = style.Small ? 0.07f : 0.028f;
            paint.StrokeJoin = SKStrokeJoin.Miter;
            paint.Color = SKColors.White.WithAlpha(235);
            canvas.DrawPath(Silhouette, paint);
        }
        else if (!style.Small && style.Perimeter == F7Perimeter.Borderless && style.Layers.HasFlag(F7Layers.Rim))
        {
            // With no bloom round it, the rim is only the facets' own light caught at the boundary, in their hues.
            DrawRim(canvas, paint, StillRimShaders, light, F7Art.Bloom.StillRimWidth, 1);
        }

        Reset(paint);
    }

    /// <summary>The bloom behind the stone: a wide bloom onto the ground and a near halo hugging the perimeter.</summary>
    public static void DrawBloomBehind(SKCanvas canvas, F7Paints paints, F7Light light)
    {
        var paint = paints.Paint;
        Reset(paint);
        var breath = Average(light.Edges);
        paints.Layer.BlendMode = SKBlendMode.SrcOver;
        foreach (var (filter, shader, strength, spread) in BloomPasses)
        {
            paints.Layer.ImageFilter = filter;
            paints.Layer.Color = SKColors.White.WithAlpha(Alpha(strength * Math.Min(breath, 1.1f)));
            canvas.SaveLayer(BloomBounds, paints.Layer);
            canvas.Scale(spread);
            paint.Shader = shader;
            canvas.DrawPath(Silhouette, paint);
            canvas.Restore();
        }

        Reset(paint);
        paints.Layer.ImageFilter = NearFilter;
        paints.Layer.Color = SKColors.White.WithAlpha(Alpha(F7Art.Bloom.NearStrength * Math.Min(breath, 1.1f)));
        canvas.SaveLayer(BloomBounds, paints.Layer);
        paint.Shader = EmissionNear;
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = F7Art.Bloom.NearWidth;
        paint.StrokeJoin = SKStrokeJoin.Round;
        canvas.DrawPath(Silhouette, paint);
        canvas.Restore();

        Reset(paint);
        paints.Layer.ImageFilter = null;
    }

    /// <summary>The rim over the stone: light caught right at the boundary, softened so it reads as light, not a line.</summary>
    public static void DrawFlare(SKCanvas canvas, F7Paints paints, F7Light light)
    {
        var paint = paints.Paint;
        Reset(paint);
        paints.Layer.ImageFilter = RimFilter;
        paints.Layer.BlendMode = SKBlendMode.SrcOver;
        paints.Layer.Color = SKColors.White;
        canvas.SaveLayer(BloomBounds, paints.Layer);
        DrawRim(canvas, paint, RimShaders, light, F7Art.Bloom.RimWidth, 0.25f + (0.75f * light.Wake));
        canvas.Restore();

        Reset(paint);
        paints.Layer.ImageFilter = null;
    }

    /// <summary>The whole still mark in one call: bloom and rim when emissive, the stone otherwise as styled.</summary>
    public static void Draw(SKCanvas canvas, float width, float height, F7Style style)
    {
        canvas.Save();
        if (EnterGemSpace(canvas, width, height))
        {
            using var paints = new F7Paints();
            var light = F7Light.Still();
            var emissive = style.Perimeter == F7Perimeter.Emissive && !style.Monochrome && style.Layers.HasFlag(F7Layers.Bloom);
            if (emissive)
            {
                DrawBloomBehind(canvas, paints, light);
            }

            DrawStone(canvas, paints, style, light);
            if (emissive)
            {
                DrawFlare(canvas, paints, light);
            }
        }

        canvas.Restore();
    }

    /// <summary>The still mark as a PNG, <paramref name="pixels"/> square, with <paramref name="inset"/> pixels clear round it.</summary>
    public static byte[] RenderPng(int pixels, F7Style style, float inset = 0)
    {
        using var surface = SKSurface.Create(new SKImageInfo(pixels, pixels, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Skia could not make a surface for the mark.");
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Translate(inset, inset);
        var box = pixels - (2 * inset);
        Draw(surface.Canvas, box, box, style with { Small = style.Small || pixels <= F7Art.SmallPixels });
        using var image = surface.Snapshot();
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    private static void DrawMonochrome(SKCanvas canvas, SKPaint paint, F7Style style, SKPath[] grown)
    {
        // One ink: each facet keeps its place in the light (bright cyan and orange, dark lower left) as a tone of the ink.
        canvas.Save();
        canvas.ClipPath(Silhouette, antialias: true);
        for (var k = 0; k < 6; k++)
        {
            var flat = F7Art.Facets[k].Flat;
            var luma = ((0.2126f * flat.Red) + (0.7152f * flat.Green) + (0.0722f * flat.Blue)) / 255;
            var tone = 0.22f + (0.78f * MathF.Pow(Math.Clamp(luma / 0.75f, 0, 1), 0.6f));
            paint.Color = style.Ink.WithAlpha((byte)(style.Ink.Alpha * tone));
            canvas.DrawPath(grown[k], paint);
        }

        canvas.Restore();
    }

    /// <summary>
    /// The six facets, each grown by <paramref name="by"/> gem units under the neighbour drawn after it (its outer corners
    /// pushed past the silhouette, which clips them). Facets are drawn in order, so each seam's anti-aliased edge is the
    /// later facet's own exact edge, lying on the spoke and blending over the earlier facet's fill: the seams stay on the
    /// spokes, so each diagonal through the centre stays one straight line.
    /// </summary>
    internal static SKPath[] GrownFacets(float by)
    {
        var facets = new SKPath[6];
        for (var k = 0; k < 6; k++)
        {
            var a = Corners[k];
            var b = Corners[(k + 1) % 6];

            // Facet k + 1 is drawn after facet k, except that facet 0, drawn first, lies under facet 5 too.
            var growA = k == 0 ? by : 0;
            var growB = k < 5 ? by : 0;
            var awayFromB = Away(a, b);
            var awayFromA = Away(b, a);

            // The centre moves to where the two (possibly) shifted spokes cross.
            var det = (awayFromB.X * awayFromA.Y) - (awayFromB.Y * awayFromA.X);
            var centre = new SKPoint(
                ((growA * awayFromA.Y) - (growB * awayFromB.Y)) / det,
                ((awayFromB.X * growB) - (awayFromA.X * growA)) / det);
            facets[k] = Polygon(
            [
                centre,
                new((1.1f * a.X) + (growA * awayFromB.X), (1.1f * a.Y) + (growA * awayFromB.Y)),
                new((1.1f * b.X) + (growB * awayFromA.X), (1.1f * b.Y) + (growB * awayFromA.Y)),
            ]);
        }

        return facets;

        // The unit normal to the spoke through corner c, on the side away from the other corner.
        static SKPoint Away(SKPoint c, SKPoint other)
        {
            var normal = new SKPoint(-c.Y, c.X);
            return (normal.X * other.X) + (normal.Y * other.Y) > 0 ? new SKPoint(-normal.X, -normal.Y) : normal;
        }
    }

    /// <summary>Device pixels per gem unit under the canvas's current transform.</summary>
    private static float DeviceScale(SKCanvas canvas)
    {
        var m = canvas.TotalMatrix;
        return MathF.Sqrt((m.ScaleX * m.ScaleX) + (m.SkewY * m.SkewY));
    }

    private static void DrawRim(SKCanvas canvas, SKPaint paint, SKShader[] rims, F7Light light, float width, float strength)
    {
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = width;
        paint.StrokeCap = SKStrokeCap.Round;
        for (var k = 0; k < 6; k++)
        {
            paint.Shader = rims[k];
            paint.Color = SKColors.White.WithAlpha(Alpha(strength * Math.Clamp(0.8f + (0.2f * light.Edges[k]), 0, 1)));
            canvas.DrawLine(Corners[k], Corners[(k + 1) % 6], paint);
        }

        Reset(paint);
    }

    private static void DrawGlint(SKCanvas canvas, SKPaint paint, F7Light light)
    {
        var at = OnPerimeter(light.GlintAt);

        // Amber on the warm side of the perimeter (from just before the upper-right corner round to just past the
        // bottom), cyan on the cool side, crossing over where the light does.
        var angle = MathF.Atan2(at.Y, at.X) * 180 / MathF.PI;
        var warm = Math.Clamp(Math.Min(angle + 46, 96 - angle) / 20, 0, 1);

        canvas.Save();
        canvas.ClipPath(Silhouette, antialias: true);
        canvas.Translate(at.X, at.Y);
        canvas.Scale(F7Art.Motion.GlintRadius);
        var area = SKRect.Create(-1, -1, 2, 2);
        Light(canvas, paint, CoolGlint, light.GlintStrength * (1 - warm), SKBlendMode.Plus, area);
        Light(canvas, paint, WarmGlint, light.GlintStrength * warm, SKBlendMode.Plus, area);
        canvas.Restore();
    }

    private static void Light(SKCanvas canvas, SKPaint paint, SKShader shader, float strength, SKBlendMode blend, SKRect? area = null)
    {
        if (strength <= 0.004f)
        {
            return;
        }

        paint.Style = SKPaintStyle.Fill;
        paint.Shader = shader;
        paint.BlendMode = blend;
        paint.Color = SKColors.White.WithAlpha(Alpha(strength));
        canvas.DrawRect(area ?? SKRect.Create(-1.1f, -1.1f, 2.2f, 2.2f), paint);
        paint.BlendMode = SKBlendMode.SrcOver;
        paint.Shader = null;
    }

    private static void Reset(SKPaint paint)
    {
        paint.Shader = null;
        paint.Style = SKPaintStyle.Fill;
        paint.BlendMode = SKBlendMode.SrcOver;
        paint.Color = SKColors.White;
        paint.IsAntialias = true;
    }

    private static float Average(float[] values)
    {
        var total = 0f;
        foreach (var value in values)
        {
            total += value;
        }

        return total / values.Length;
    }

    private static SKShader FacetShader(F7Art.Facet facet) => SKShader.CreateLinearGradient(
        facet.From,
        facet.To,
        [.. facet.Stops.Select(stop => stop.Color)],
        [.. facet.Stops.Select(stop => stop.At)],
        SKShaderTileMode.Clamp);

    /// <summary>
    /// Facet <paramref name="k"/>'s inward edge light: its ramp running from the outer edge inward over the band's width
    /// (inside a facet, distance from its own outer edge is its distance to the stone's perimeter), masked along the edge
    /// from the first corner's strength to the second's.
    /// </summary>
    private static SKShader? BandShader(int k)
    {
        if (F7Art.Facets[k].Band is not { } band)
        {
            return null;
        }

        var a = Corners[k];
        var b = Corners[(k + 1) % 6];
        var middle = new SKPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        var inward = new SKPoint(-middle.X / Apothem, -middle.Y / Apothem);
        var to = new SKPoint(middle.X + (inward.X * band.Width), middle.Y + (inward.Y * band.Width));
        using var across = SKShader.CreateLinearGradient(
            middle,
            to,
            [.. band.Ramp.Select(stop => stop.Color)],
            [.. band.Ramp.Select(stop => stop.At)],
            SKShaderTileMode.Clamp);
        using var along = SKShader.CreateLinearGradient(
            a,
            b,
            [SKColors.White.WithAlpha(Alpha(band.FromStrength)), SKColors.White.WithAlpha(Alpha(band.ToStrength))],
            SKShaderTileMode.Clamp);
        return SKShader.CreateCompose(along, across, SKBlendMode.SrcIn);
    }

    /// <summary>A soft spot, elliptical and turned as <paramref name="spot"/> says; hot spots run white at the core.</summary>
    private static SKShader SpotShader(F7Art.Spot spot)
    {
        var matrix = SKMatrix.CreateScale(1, spot.Squash)
            .PostConcat(SKMatrix.CreateRotationDegrees(spot.Degrees))
            .PostConcat(SKMatrix.CreateTranslation(spot.At.X, spot.At.Y));
        var c = spot.Color;
        SKColor[] colors = spot.Hot
            ? [c, c.WithAlpha(150), F7Art.Palette.SpecularHalo.WithAlpha(60), F7Art.Palette.SpecularHalo.WithAlpha(0)]
            : [c, c.WithAlpha(120), c.WithAlpha(30), c.WithAlpha(0)];
        return SKShader.CreateRadialGradient(new SKPoint(0, 0), spot.Radius, colors, [0, 0.15f, 0.45f, 1], SKShaderTileMode.Clamp, matrix);
    }

    private static SKShader RimShader(int k) => EdgeGradient(k, F7Art.Rim[k]);

    /// <summary>A gradient along outer edge <paramref name="k"/>, from its first corner to its second.</summary>
    private static SKShader EdgeGradient(int k, F7Art.Stop[] stops) => SKShader.CreateLinearGradient(
        Corners[k],
        Corners[(k + 1) % 6],
        [.. stops.Select(stop => stop.Color)],
        [.. stops.Select(stop => stop.At)],
        SKShaderTileMode.Clamp);

    private static SKShader Glint(SKColor color) => SKShader.CreateRadialGradient(
        new SKPoint(0, 0),
        1,
        [SKColors.White, color.WithAlpha(140), color.WithAlpha(30), color.WithAlpha(0)],
        [0, 0.2f, 0.55f, 1],
        SKShaderTileMode.Clamp);

    /// <summary>A sweep round the centre through an emission table. Skia's sweep starts pointing right and turns clockwise.</summary>
    private static SKShader EmissionShader((float Degrees, SKColor Color)[] emission) => SKShader.CreateSweepGradient(
        new SKPoint(0, 0),
        [.. emission.Select(e => e.Color)],
        [.. emission.Select(e => e.Degrees / 360)]);

    private static SKPath Polygon(SKPoint[] corners)
    {
        var path = new SKPath();
        path.MoveTo(corners[0]);
        foreach (var corner in corners.Skip(1))
        {
            path.LineTo(corner);
        }

        path.Close();

        // Shared paths are drawn from the UI and render threads; computing their bounds now keeps them read-only after.
        _ = path.Bounds;
        return path;
    }

    private static byte Alpha(float strength) => (byte)Math.Round(Math.Clamp(strength, 0, 1) * 255);
}
