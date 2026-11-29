using System.Globalization;
using System.Text;
using SkiaSharp;

namespace Bluestone.Desktop.Brand;

/// <summary>
/// The still F7 mark as an SVG document, written from the same definition (<see cref="F7Art"/>) the renderer draws, for
/// the website and other vector use: each facet's gradient, the light along its edge, its soft spots (blended as light
/// with CSS blend modes), and the rim in the facets' own hues. Monochrome writes each facet as a tone of one ink.
/// </summary>
internal static class F7Svg
{
    public static string Write(float size, F7Style style)
    {
        var svg = new StringBuilder();
        var defs = new StringBuilder();
        var body = new StringBuilder();
        var corners = Enumerable.Range(0, 6).Select(F7Mark.Corner).ToArray();
        var half = F7Mark.DesignBox / 2 / F7Art.Radius;
        svg.Append(Invariant($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{size}\" height=\"{size}\" viewBox=\"{-half} {-half} {2 * half} {2 * half}\">"));
        defs.Append(Invariant($"<clipPath id=\"stone\"><polygon points=\"{Points(corners)}\"/></clipPath>"));
        body.Append("<g clip-path=\"url(#stone)\" style=\"isolation:isolate\">");

        for (var k = 0; k < 6; k++)
        {
            var a = corners[k];
            var b = corners[(k + 1) % 6];
            var triangle = Points([new SKPoint(0, 0), a, b]);
            var facet = F7Art.Facets[k];
            if (style.Monochrome)
            {
                var flat = facet.Flat;
                var luma = ((0.2126f * flat.Red) + (0.7152f * flat.Green) + (0.0722f * flat.Blue)) / 255;
                var tone = 0.22f + (0.78f * MathF.Pow(Math.Clamp(luma / 0.75f, 0, 1), 0.6f));
                body.Append(Invariant($"<polygon points=\"{triangle}\" fill=\"{Hex(style.Ink)}\" fill-opacity=\"{tone * style.Ink.Alpha / 255:0.###}\" stroke=\"{Hex(style.Ink)}\" stroke-opacity=\"{tone * style.Ink.Alpha / 255:0.###}\" stroke-width=\"0.004\" stroke-linejoin=\"round\"/>"));
                continue;
            }

            // At icon sizes each face is its single flat color, as the renderer draws it.
            if (style.Small)
            {
                body.Append(Invariant($"<polygon points=\"{triangle}\" fill=\"{Hex(facet.Flat)}\" stroke=\"{Hex(facet.Flat)}\" stroke-width=\"0.006\" stroke-linejoin=\"round\"/>"));
                continue;
            }

            defs.Append(Linear($"f{k}", facet.From, facet.To, facet.Stops));
            defs.Append(Invariant($"<clipPath id=\"c{k}\"><polygon points=\"{triangle}\"/></clipPath>"));

            // The face, stroked hairline-thin in its own gradient so neighbouring faces meet without a seam.
            body.Append(Invariant($"<polygon points=\"{triangle}\" fill=\"url(#f{k})\" stroke=\"url(#f{k})\" stroke-width=\"0.006\" stroke-linejoin=\"round\"/>"));

            body.Append(Invariant($"<g clip-path=\"url(#c{k})\">"));
            if (facet.Band is { } band)
            {
                var middle = new SKPoint((a.X + b.X) / 2, (a.Y + b.Y) / 2);
                var to = new SKPoint(middle.X * (1 - (band.Width / F7Mark.Apothem)), middle.Y * (1 - (band.Width / F7Mark.Apothem)));
                defs.Append(Linear($"b{k}", middle, to, band.Ramp));
                defs.Append(Linear($"bm{k}", a, b, [new(SKColors.White.WithAlpha(Alpha(band.FromStrength)), 0), new(SKColors.White.WithAlpha(Alpha(band.ToStrength)), 1)]));
                defs.Append(Invariant($"<mask id=\"m{k}\" maskContentUnits=\"userSpaceOnUse\"><rect x=\"-1.2\" y=\"-1.2\" width=\"2.4\" height=\"2.4\" fill=\"url(#bm{k})\"/></mask>"));
                body.Append(Invariant($"<rect x=\"-1.2\" y=\"-1.2\" width=\"2.4\" height=\"2.4\" fill=\"url(#b{k})\" mask=\"url(#m{k})\" style=\"mix-blend-mode:screen\"/>"));
            }

            for (var i = 0; i < facet.Spots.Length; i++)
            {
                var spot = facet.Spots[i];
                var c = spot.Color;
                var halo = spot.Hot ? F7Art.Palette.SpecularHalo : c;
                var id = Invariant($"s{k}{i}");
                defs.Append(Invariant($"<radialGradient id=\"{id}\" gradientUnits=\"userSpaceOnUse\" cx=\"0\" cy=\"0\" r=\"{spot.Radius}\" gradientTransform=\"translate({spot.At.X} {spot.At.Y}) rotate({spot.Degrees}) scale(1 {spot.Squash})\">"));
                defs.Append(Stop(c, 0)).Append(Stop(c.WithAlpha(spot.Hot ? (byte)150 : (byte)120), 0.15f)).Append(Stop(halo.WithAlpha(spot.Hot ? (byte)60 : (byte)30), 0.45f)).Append(Stop(halo.WithAlpha(0), 1));
                defs.Append("</radialGradient>");
                body.Append(Invariant($"<rect x=\"-1.2\" y=\"-1.2\" width=\"2.4\" height=\"2.4\" fill=\"url(#{id})\" fill-opacity=\"{spot.Strength:0.###}\" style=\"mix-blend-mode:{(spot.Hot ? "plus-lighter" : "screen")}\"/>"));
            }

            body.Append("</g>");
        }

        if (!style.Monochrome && !style.Small)
        {
            for (var k = 0; k < 6; k++)
            {
                var a = corners[k];
                var b = corners[(k + 1) % 6];
                defs.Append(Linear($"r{k}", a, b, F7Art.StillRim[k]));
                body.Append(Invariant($"<line x1=\"{a.X}\" y1=\"{a.Y}\" x2=\"{b.X}\" y2=\"{b.Y}\" stroke=\"url(#r{k})\" stroke-width=\"{F7Art.Bloom.StillRimWidth}\" stroke-linecap=\"round\"/>"));
            }
        }

        body.Append("</g>");
        return svg.Append("<defs>").Append(defs).Append("</defs>").Append(body).Append("</svg>").ToString();
    }

    private static string Linear(string id, SKPoint from, SKPoint to, F7Art.Stop[] stops)
    {
        var gradient = new StringBuilder(Invariant($"<linearGradient id=\"{id}\" gradientUnits=\"userSpaceOnUse\" x1=\"{from.X}\" y1=\"{from.Y}\" x2=\"{to.X}\" y2=\"{to.Y}\">"));
        foreach (var stop in stops)
        {
            gradient.Append(Stop(stop.Color, stop.At));
        }

        return gradient.Append("</linearGradient>").ToString();
    }

    private static string Stop(SKColor color, float at) =>
        Invariant($"<stop offset=\"{at:0.###}\" stop-color=\"{Hex(color)}\" stop-opacity=\"{color.Alpha / 255f:0.###}\"/>");

    private static string Points(SKPoint[] points) => string.Join(' ', points.Select(p => Invariant($"{p.X:0.#####},{p.Y:0.#####}")));

    private static string Hex(SKColor color) => Invariant($"#{color.Red:X2}{color.Green:X2}{color.Blue:X2}");

    private static byte Alpha(float strength) => (byte)Math.Round(Math.Clamp(strength, 0, 1) * 255);

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
