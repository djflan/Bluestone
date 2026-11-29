using Avalonia;
using Bluestone.Desktop.Brand;
using SkiaSharp;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// The marble's fractures, drawn once per slab as geometry. Each trunk in <see cref="F7Art.Marble.Trunks"/> is traced in
/// straight runs with kinks at several scales (cyan ones meander), branches fork off it, and fine secondary cracks run off
/// both, all placed by the slab's seed. A fracture is modelled as separate fields, so the stone shader can treat it as a
/// crack in the rock rather than light painted on it:
/// <list type="bullet">
/// <item>the <b>channel</b>: a recessed, chipped crack whose width swells and pinches; it is cut into the stone's height
/// field, so its walls slope toward the crack (field image, green);</item>
/// <item>the <b>emission</b> inside it: a white-hot core and a saturated sheath whose strength varies along the crack and
/// is hidden in places, as if overlapping stone covered it (light image, red and green). Secondary cracks are mostly dark
/// grooves with little light;</item>
/// <item>the <b>reach</b> of its light onto the stone round it, which the stone shader turns into directional lighting
/// (field image, red);</item>
/// <item>the <b>bloom</b>: a tight atmospheric halo, added last (light image, blue).</item>
/// </list>
/// </summary>
internal sealed partial class MarbleSlab
{
    private static class Fractures
    {
        /// <summary>Points along a fracture, this far apart in slab heights.</summary>
        private const double Step = 0.0025;


        /// <summary>
        /// Draws every fracture into <paramref name="light"/> (cores, sheaths, bloom) and <paramref name="field"/> (the
        /// reach of its light, and its channel), both scaled so one unit is the slab's height. Keeps them off the title and, for About, the small print.
        /// </summary>
        public static void Draw(SKCanvas light, SKCanvas field, Vector size, Vector seed, bool about)
        {
            var aspect = size.X / size.Y;
            using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, BlendMode = SKBlendMode.Plus };
            using var sheathBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.0025f);
            using var nearBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.006f);
            using var farBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.03f);
            using var wallBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.0018f);
            using var chipped = SKPathEffect.CreateDiscrete(0.005f, 0.0016f, (uint)Math.Abs((seed.X * 977) + 1));
            var points = new List<SKPoint>();
            var trunk = new List<SKPoint>();
            var hairs = new List<SKPoint>();
            using var chunk = new SKPath();

            var trunks = F7Art.Marble.Trunks;
            for (var i = 0; i < trunks.Length; i++)
            {
                var t = trunks[i];
                var salt = (i * 11.3) + 1 + Math.Floor((seed.X * 13) + (seed.Y * 7));
                var a = new SKPoint((float)((t.From.X + Jitter(salt, 1)) * aspect), (float)(t.From.Y + Jitter(salt, 2)));
                var b = new SKPoint((float)((t.To.X + Jitter(salt, 3)) * aspect), (float)(t.To.Y + Jitter(salt, 4)));

                // Cyan cracks meander along the edges of the rock's plates; amber ones are more jagged.
                Trace(trunk, a, b, salt * 3.1, scale: 1, meander: t.Warm < 0.5f);
                Stroke(trunk, width: 1, emissive: t.Strength, t.Warm, fadeOut: false, salt);
                Secondary(trunk, Normalize(b - a), salt * 1.9, count: 4, t);

                var direction = Normalize(b - a);
                for (var j = 1; j <= t.Branches; j++)
                {
                    // Branches fork off 35 to 70 degrees either side: narrower, dimmer cracks than their trunk.
                    var from = trunk[(int)Math.Round((0.1 + (0.8 * Hash(salt, j * 5.3))) * (trunk.Count - 1))];
                    var side = Hash(salt, j * 7.7) < 0.5 ? -1 : 1;
                    var angle = side * (0.6 + (0.6 * Hash(salt, j * 9.1)));
                    var cool = t.Warm < 0.5f;
                    var reach = cool ? 0.04 + (0.07 * Hash(salt, j * 2.9)) : 0.06 + (0.12 * Hash(salt, j * 2.9));
                    var to = from + Scale(Turn(direction, angle), (float)reach);
                    Trace(points, from, to, (salt * 3.1) + (j * 17), scale: 0.4, meander: cool, anchored: true);
                    Stroke(points, 0.6f, emissive: t.Strength * 0.55f, t.Warm, fadeOut: true, salt + j);
                    Secondary(points, Normalize(to - from), (salt * 5.7) + (j * 13), count: 2, t);
                }
            }

            // Fractures never cross the title, nor About's small print.
            if (about)
            {
                KeepOut(F7Art.Marble.CalmAboutTitle, 0);
                KeepOut(F7Art.Marble.CalmAboutFooter, 0);
            }
            else
            {
                KeepOut(F7Art.Marble.KeepOutTitle, 0);
            }

            // Fine secondary cracks running off a crack: dark grooves in the rock, only faintly lit.
            void Secondary(List<SKPoint> line, SKPoint along, double crackSalt, int count, F7Art.Marble.Trunk t)
            {
                for (var k = 1; k <= count; k++)
                {
                    var h = crackSalt + (k * 3.3);
                    var start = line[(int)Math.Round((0.15 + (0.7 * Hash(h, 1.1))) * (line.Count - 1))];
                    var turn = (Hash(h, 2.2) < 0.5 ? -1 : 1) * (0.5 + (0.8 * Hash(h, 3.3)));
                    var end = start + Scale(Turn(along, turn), (float)(0.025 + (0.05 * Hash(h, 4.4))));
                    Trace(hairs, start, end, h, scale: 0.25, meander: t.Warm < 0.5f, anchored: true);
                    Stroke(hairs, 0.35f, emissive: t.Strength * 0.14f, t.Warm, fadeOut: true, h);
                }
            }

            // A crack drawn in short runs, each its own width and brightness, so it swells and pinches and its light comes
            // and goes along its length: the chipped channel and its reach (field), and the core, sheath, and bloom (light).
            void Stroke(List<SKPoint> line, float width, float emissive, float warm, bool fadeOut, double strokeSalt)
            {
                var amber = warm > 0.5f;
                var runs = Math.Max(1, (line.Count - 1) / 8);
                for (var r = 0; r < runs; r++)
                {
                    var first = r * (line.Count - 1) / runs;
                    var last = (r + 1) * (line.Count - 1) / runs;
                    var along = (first + last) / 2f / (line.Count - 1);

                    // Trunks fade in and out at their ends; branches and secondary cracks fade out from where they fork.
                    var fade = fadeOut
                        ? 1 - SmoothStep(0.45f, 1, along)
                        : SmoothStep(0, 0.06f, along) * (1 - SmoothStep(0.92f, 1, along));
                    var w = width * fade * (float)(0.45 + (1.1 * Hash(strokeSalt, r * 1.7)));
                    if (w < 0.02f)
                    {
                        continue;
                    }

                    // How much light this run lets out: mostly open, sometimes dim, now and then hidden under stone.
                    var open = (float)Hash(strokeSalt, (r * 2.3) + 5);
                    var glow = emissive * fade * (open < 0.18f ? 0.08f : 0.45f + (0.55f * open));

                    chunk.Reset();
                    chunk.MoveTo(line[first]);
                    for (var p = first + 1; p <= last; p++)
                    {
                        chunk.LineTo(line[p]);
                    }

                    Draw(field, 0.006f * w, wallBlur, chipped, new SKColor(0, 255, 0), Math.Min(1, 0.55f + (0.45f * w)));
                    Draw(light, 0.0042f * w * (amber ? 0.85f : 1), null, chipped, new SKColor(255, 0, 0), glow * glow);
                    Draw(light, 0.0095f * w, sheathBlur, chipped, new SKColor(0, 255, 0), glow);
                    Draw(light, 0.022f * (0.4f + (0.6f * w)) * (amber ? 0.8f : 1), nearBlur, null, new SKColor(0, 0, 255), glow * (amber ? 0.7f : 0.85f));
                    Draw(field, 0.045f * (amber ? 0.9f : 1), farBlur, null, new SKColor(255, 0, 0), glow);
                }

                void Draw(SKCanvas canvas, float strokeWidth, SKMaskFilter? blur, SKPathEffect? edge, SKColor color, float a)
                {
                    paint.Color = color.WithAlpha((byte)Math.Round(Math.Clamp(a, 0, 1) * 255));
                    paint.StrokeWidth = strokeWidth;
                    paint.StrokeJoin = SKStrokeJoin.Round;
                    paint.MaskFilter = blur;
                    paint.PathEffect = edge;
                    canvas.DrawPath(chunk, paint);
                    paint.PathEffect = null;
                }
            }

            void KeepOut(SKRect area, float grow)
            {
                using var clear = new SKPaint
                {
                    IsAntialias = true,
                    BlendMode = SKBlendMode.DstOut,
                    MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.015f),
                };
                var rect = new SKRect(
                    (float)((area.Left - grow) * aspect),
                    area.Top - grow,
                    (float)((area.Right + grow) * aspect),
                    area.Bottom + grow);
                light.DrawRect(rect, clear);
                field.DrawRect(rect, clear);
            }
        }

        /// <summary>
        /// The points of a fracture from <paramref name="a"/> to <paramref name="b"/>: a broad bend, kinks about 0.045 of
        /// the slab long, finer ones, and a slight wiggle of a pixel or two, each a straight run between random offsets, as
        /// rock cracks. <paramref name="scale"/> shrinks the whole figure for branches and hairlines.
        /// </summary>
        private static void Trace(List<SKPoint> points, SKPoint a, SKPoint b, double salt, double scale, bool meander = false, bool anchored = false)
        {
            points.Clear();
            var direction = b - a;
            var length = Math.Sqrt((direction.X * direction.X) + (direction.Y * direction.Y));
            var t = Normalize(direction);
            var normal = new SKPoint(-t.Y, t.X);
            var count = Math.Max(2, (int)Math.Ceiling(length / Step));
            var period0 = 0.22 * scale;
            for (var i = 0; i <= count; i++)
            {
                var along = length * i / count;
                var wander = meander ? 0.35 * period0 * Smooth(along / (period0 * 0.6), salt + 41) : 0;
                double offset = 0, period = period0, size = 0.045 * scale;
                for (var octave = 0; octave < 4; octave++)
                {
                    // A meandering crack bends smoothly, wandering as a crack along a rock plate does rather than kinking into
                    // the regular zigzag of lightning; only its finest scale stays ragged.
                    var k = meander && octave < 3 ? Smooth((along + wander) / period, salt + (octave * 7)) : Kinked(along / period, salt + (octave * 7));
                    offset += k * size * (meander && octave == 3 ? 0.55 : 1);
                    period *= octave == 0 ? 0.2045 : 0.38;
                    size *= octave == 0 ? 0.355 : octave == 1 ? 0.37 : 0.25;
                }

                // A branch or secondary crack starts on its parent: its wander eases in from nothing over its first stretch.
                if (anchored)
                {
                    var ease = Math.Clamp(along / (0.08 * scale), 0, 1);
                    offset *= ease * ease * (3 - (2 * ease));
                }

                points.Add(a + Scale(t, (float)along) + Scale(normal, (float)offset));
            }
        }

        /// <summary>Piecewise-linear noise: straight runs between random values at whole numbers, -1 to 1.</summary>
        private static double Kinked(double x, double salt)
        {
            var i = Math.Floor(x);
            var f = x - i;
            return (((1 - f) * Hash(i, salt)) + (f * Hash(i + 1, salt))) * 2 - 1;
        }

        /// <summary>Smooth noise: values at whole numbers joined by smoothstep curves, -1 to 1.</summary>
        private static double Smooth(double x, double salt)
        {
            var i = Math.Floor(x);
            var f = x - i;
            f = f * f * (3 - (2 * f));
            return ((((1 - f) * Hash(i, salt)) + (f * Hash(i + 1, salt))) * 2) - 1;
        }

        private static double Jitter(double salt, double k) => (Hash(salt, k) - 0.5) * 0.04;

        /// <summary>The shaders' hash, so a seed means the same in both.</summary>
        private static double Hash(double x, double y)
        {
            x = Fract(x * 123.34);
            y = Fract(y * 456.21);
            var d = (x * (x + 45.32)) + (y * (y + 45.32));
            x += d;
            y += d;
            return Fract(x * y);
        }

        private static double Fract(double v) => v - Math.Floor(v);

        private static float SmoothStep(float from, float to, float x)
        {
            var t = Math.Clamp((x - from) / (to - from), 0, 1);
            return t * t * (3 - (2 * t));
        }

        private static SKPoint Normalize(SKPoint v)
        {
            var length = MathF.Sqrt((v.X * v.X) + (v.Y * v.Y));
            return new SKPoint(v.X / length, v.Y / length);
        }

        private static SKPoint Scale(SKPoint v, float s) => new(v.X * s, v.Y * s);

        private static SKPoint Turn(SKPoint v, double radians)
        {
            var c = (float)Math.Cos(radians);
            var s = (float)Math.Sin(radians);
            return new SKPoint((c * v.X) - (s * v.Y), (s * v.X) + (c * v.Y));
        }
    }
}
