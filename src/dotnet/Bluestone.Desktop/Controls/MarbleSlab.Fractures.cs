using Avalonia;
using Bluestone.Desktop.Brand;
using SkiaSharp;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// The marble's fractures, drawn once per slab as geometry. Each trunk in <see cref="F7Art.Marble.Trunks"/> is traced in
/// straight runs with kinks at several scales, as cracked stone is; branches fork off it with a hot spot where they meet,
/// and fine hairline cracks run off both, all placed by the slab's seed. Every crack swells and pinches along its length. Each is drawn as light into two images: one holds
/// the white-hot cores (red), the saturated sheaths (green), and the near halo (blue); the other holds the far glow, which
/// the stone shader reads to light the relief beside each fracture from its side.
/// </summary>
internal sealed partial class MarbleSlab
{
    private static class Fractures
    {
        /// <summary>Points along a fracture, this far apart in slab heights.</summary>
        private const double Step = 0.0025;


        /// <summary>
        /// Draws every fracture into <paramref name="light"/> (cores, sheaths, near halo) and <paramref name="far"/> (far
        /// glow), both scaled so one unit is the slab's height. Keeps them off the title and, for About, the small print.
        /// </summary>
        public static void Draw(SKCanvas light, SKCanvas far, Vector size, Vector seed, bool about)
        {
            var aspect = size.X / size.Y;
            using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, BlendMode = SKBlendMode.Plus };
            using var sheathBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.003f);
            using var nearBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.006f);
            using var bloomBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.016f);
            using var farBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.03f);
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

                Trace(trunk, a, b, salt * 3.1, scale: 1);
                Stroke(trunk, width: 1, t.Strength, t.Warm, fadeOut: false, salt);
                Hairs(trunk, Normalize(b - a), salt * 1.9, count: 4, t);

                var direction = Normalize(b - a);
                for (var j = 1; j <= t.Branches; j++)
                {
                    // Branches fork off 35 to 70 degrees either side, with a hot spot of light where they meet the trunk.
                    var from = trunk[(int)Math.Round((0.1 + (0.8 * Hash(salt, j * 5.3))) * (trunk.Count - 1))];
                    var side = Hash(salt, j * 7.7) < 0.5 ? -1 : 1;
                    var angle = side * (0.6 + (0.6 * Hash(salt, j * 9.1)));
                    var reach = 0.06 + (0.13 * Hash(salt, j * 2.9));
                    var to = from + Scale(Turn(direction, angle), (float)reach);
                    Trace(points, from, to, (salt * 3.1) + (j * 17), scale: 0.4);
                    Stroke(points, 0.5f, t.Strength * 0.8f, t.Warm, fadeOut: true, salt + j);
                    Junction(from, t.Strength * 0.7f);
                    Hairs(points, Normalize(to - from), (salt * 5.7) + (j * 13), count: t.Warm > 0.5f ? 2 : 3, t);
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

            // Fine hairline cracks running off a crack.
            void Hairs(List<SKPoint> line, SKPoint along, double hairSalt, int count, F7Art.Marble.Trunk t)
            {
                for (var k = 1; k <= count; k++)
                {
                    var h = hairSalt + (k * 3.3);
                    var start = line[(int)Math.Round((0.15 + (0.7 * Hash(h, 1.1))) * (line.Count - 1))];
                    var turn = (Hash(h, 2.2) < 0.5 ? -1 : 1) * (0.5 + (0.8 * Hash(h, 3.3)));
                    var end = start + Scale(Turn(along, turn), (float)(0.02 + (0.05 * Hash(h, 4.4))));
                    Trace(hairs, start, end, h, scale: 0.25);
                    Stroke(hairs, 0.28f, t.Strength * 0.5f, t.Warm, fadeOut: true, h);
                }
            }

            // A hot spot where a branch leaves its trunk: the sheath and halo swell there.
            void Junction(SKPoint at, float strength)
            {
                paint.Style = SKPaintStyle.Fill;
                paint.MaskFilter = nearBlur;
                paint.Color = new SKColor(0, 255, 0, (byte)(Math.Clamp(strength, 0, 1) * 200));
                light.DrawCircle(at, 0.004f, paint);
                paint.MaskFilter = bloomBlur;
                paint.Color = new SKColor(0, 0, 255, (byte)(Math.Clamp(strength, 0, 1) * 160));
                light.DrawCircle(at, 0.01f, paint);
                paint.Style = SKPaintStyle.Stroke;
                paint.MaskFilter = null;
            }

            // A crack drawn in short runs, each its own width, so it swells and pinches along its length as a crack through
            // rock does: a white-hot core (red), a saturated sheath (green), its near halo and a broad soft bloom (blue),
            // and the far glow the rock round it is lit by.
            void Stroke(List<SKPoint> line, float width, float strength, float warm, bool fadeOut, double strokeSalt)
            {
                var amber = warm > 0.5f;
                var runs = Math.Max(1, (line.Count - 1) / 10);
                for (var r = 0; r < runs; r++)
                {
                    var first = r * (line.Count - 1) / runs;
                    var last = (r + 1) * (line.Count - 1) / runs;
                    var along = (first + last) / 2f / (line.Count - 1);

                    // Trunks fade in and out at their ends; branches and hairlines fade out from where they fork.
                    var fade = fadeOut
                        ? 1 - SmoothStep(0.4f, 1, along)
                        : SmoothStep(0, 0.08f, along) * (1 - SmoothStep(0.9f, 1, along));
                    var w = width * (float)(0.55 + (0.9 * Hash(strokeSalt, r * 1.7)));
                    var alpha = strength * fade;
                    if (alpha < 0.01f)
                    {
                        continue;
                    }

                    chunk.Reset();
                    chunk.MoveTo(line[first]);
                    for (var p = first + 1; p <= last; p++)
                    {
                        chunk.LineTo(line[p]);
                    }

                    Draw(light, 0.0045f * w * (amber ? 0.85f : 1), null, new SKColor(255, 0, 0), alpha);
                    // Amber light falls off faster than cyan: a tighter sheath and halo, deepening to burnt orange.
                    Draw(light, 0.011f * w * (amber ? 0.8f : 1), sheathBlur, new SKColor(0, 255, 0), alpha);
                    Draw(light, 0.018f * (0.5f + (0.5f * w)) * (amber ? 0.75f : 1), nearBlur, new SKColor(0, 0, 255), alpha * (amber ? 0.75f : 0.9f));
                    if (width >= 1)
                    {
                        Draw(light, 0.03f, bloomBlur, new SKColor(0, 0, 255), alpha * 0.35f);
                    }

                    Draw(far, 0.04f * (amber ? 0.9f : 1), farBlur, SKColors.White, alpha);
                }

                void Draw(SKCanvas canvas, float strokeWidth, SKMaskFilter? blur, SKColor color, float a)
                {
                    paint.Color = color.WithAlpha((byte)Math.Round(Math.Clamp(a, 0, 1) * 255));
                    paint.StrokeWidth = strokeWidth;
                    paint.StrokeJoin = SKStrokeJoin.Round;
                    paint.MaskFilter = blur;
                    canvas.DrawPath(chunk, paint);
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
                far.DrawRect(rect, clear);
            }
        }

        /// <summary>
        /// The points of a fracture from <paramref name="a"/> to <paramref name="b"/>: a broad bend, kinks about 0.045 of
        /// the slab long, finer ones, and a slight wiggle of a pixel or two, each a straight run between random offsets, as
        /// rock cracks. <paramref name="scale"/> shrinks the whole figure for branches and hairlines.
        /// </summary>
        private static void Trace(List<SKPoint> points, SKPoint a, SKPoint b, double salt, double scale)
        {
            points.Clear();
            var direction = b - a;
            var length = Math.Sqrt((direction.X * direction.X) + (direction.Y * direction.Y));
            var t = Normalize(direction);
            var normal = new SKPoint(-t.Y, t.X);
            var count = Math.Max(2, (int)Math.Ceiling(length / Step));
            for (var i = 0; i <= count; i++)
            {
                var along = length * i / count;
                double offset = 0, period = 0.22 * scale, size = 0.045 * scale;
                for (var octave = 0; octave < 4; octave++)
                {
                    offset += Kinked(along / period, salt + (octave * 7)) * size;
                    period *= octave == 0 ? 0.2045 : 0.38;
                    size *= octave == 0 ? 0.355 : octave == 1 ? 0.37 : 0.25;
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
