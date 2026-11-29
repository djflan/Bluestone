using Avalonia;
using Bluestone.Desktop.Brand;
using SkiaSharp;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// The marble's fractures, drawn once per slab as geometry. Each trunk in <see cref="F7Art.Marble.Trunks"/> is traced in
/// straight runs with sharp kinks at three scales, as lightning and cracked stone are; branches fork off it and short
/// hairline capillaries gather round it, all placed by the slab's seed. Each is drawn as light into two images: one holds
/// the white-hot cores (red), the saturated sheaths (green), and the near halo (blue); the other holds the far glow, which
/// the stone shader reads to light the relief beside each fracture from its side.
/// </summary>
internal sealed partial class MarbleSlab
{
    private static class Fractures
    {
        /// <summary>Points along a fracture, this far apart in slab heights.</summary>
        private const double Step = 0.0025;

        private static readonly float[] FadeEnds = [0, 1, 1, 0];
        private static readonly float[] FadeEndsAt = [0, 0.08f, 0.92f, 1];
        private static readonly float[] FadeOut = [1, 1, 0];
        private static readonly float[] FadeOutAt = [0, 0.35f, 1];

        /// <summary>
        /// Draws every fracture into <paramref name="light"/> (cores, sheaths, near halo) and <paramref name="far"/> (far
        /// glow), both scaled so one unit is the slab's height. Keeps them off the title and, for About, the small print.
        /// </summary>
        public static void Draw(SKCanvas light, SKCanvas far, Vector size, Vector seed, bool about)
        {
            var aspect = size.X / size.Y;
            using var paint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, BlendMode = SKBlendMode.Plus };
            using var sheathBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.0035f);
            using var nearBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.005f);
            using var farBlur = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.03f);
            var points = new List<SKPoint>();
            var trunk = new List<SKPoint>();
            var twigs = new List<SKPoint>();

            var trunks = F7Art.Marble.Trunks;
            for (var i = 0; i < trunks.Length; i++)
            {
                var t = trunks[i];
                var salt = (i * 11.3) + 1 + Math.Floor((seed.X * 13) + (seed.Y * 7));
                var a = new SKPoint((float)((t.From.X + Jitter(salt, 1)) * aspect), (float)(t.From.Y + Jitter(salt, 2)));
                var b = new SKPoint((float)((t.To.X + Jitter(salt, 3)) * aspect), (float)(t.To.Y + Jitter(salt, 4)));

                Trace(trunk, a, b, salt * 3.1, scale: 1);
                Stroke(trunk, width: 1, t.Strength, t.Warm, fadeOut: false);

                var direction = Normalize(b - a);
                for (var j = 1; j < 14; j++)
                {
                    // Branches (1–7) fork off 35 to 70 degrees either side; capillaries (8–13) are short hairlines.
                    var branch = j < 8;
                    if (branch && j > t.Branches)
                    {
                        continue;
                    }

                    var from = trunk[(int)Math.Round((0.1 + (0.8 * Hash(salt, j * 5.3))) * (trunk.Count - 1))];
                    var side = Hash(salt, j * 7.7) < 0.5 ? -1 : 1;
                    var angle = side * (branch ? 0.6 + (0.6 * Hash(salt, j * 9.1)) : 0.3 + (1.1 * Hash(salt, j * 9.1)));
                    var reach = branch ? 0.06 + (0.13 * Hash(salt, j * 2.9)) : 0.02 + (0.03 * Hash(salt, j * 2.9));
                    var to = from + Scale(Turn(direction, angle), (float)reach);
                    Trace(points, from, to, (salt * 3.1) + (j * 17), scale: branch ? 0.4 : 0.2);
                    Stroke(points, branch ? 0.45f : 0.25f, t.Strength * (branch ? 0.75f : 0.4f), t.Warm, fadeOut: true);
                    if (!branch)
                    {
                        continue;
                    }

                    // Each branch forks again, once or twice, into finer twigs: a network, not rods.
                    var forked = Normalize(to - from);
                    for (var k = 1; k <= 2; k++)
                    {
                        var twigSalt = (salt * 5.7) + (j * 13) + (k * 3.3);
                        var start = points[(int)Math.Round((0.25 + (0.5 * Hash(twigSalt, 1.1))) * (points.Count - 1))];
                        var turn = (Hash(twigSalt, 2.2) < 0.5 ? -1 : 1) * (0.5 + (0.6 * Hash(twigSalt, 3.3)));
                        var end = start + Scale(Turn(forked, turn), (float)(0.025 + (0.05 * Hash(twigSalt, 4.4))));
                        Trace(twigs, start, end, twigSalt, scale: 0.25);
                        Stroke(twigs, 0.3f, t.Strength * 0.55f, t.Warm, fadeOut: true);
                    }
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

            void Stroke(List<SKPoint> line, float width, float strength, float warm, bool fadeOut)
            {
                using var path = new SKPath();
                path.AddPoly([.. line], close: false);
                // Amber is crisper and redder than cyan: a smaller core, a tighter near halo, a shorter reach. Cyan's
                // branches and capillaries stay fine, so the network reads as dendrites rather than a soft mass.
                var amber = warm > 0.5f;
                var fine = !amber && width < 1;
                var core = width * (amber ? 0.8f : 1);
                var sheath = width * (fine ? 0.7f : 1);
                var sheathStrength = strength * (fine ? 0.75f : 1);
                var nearStrength = strength;
                var reach = amber ? 0.9f : 1;

                // Trunks fade in and out at their ends; branches and capillaries fade out from where they fork.
                var (fades, at) = fadeOut ? (FadeOut, FadeOutAt) : (FadeEnds, FadeEndsAt);
                Draw(light, 0.0026f * core, null, new SKColor(255, 0, 0), strength);
                Draw(light, 0.006f * sheath, sheathBlur, new SKColor(0, 255, 0), sheathStrength);
                Draw(light, (amber ? 0.011f : 0.008f) * (0.6f + (0.4f * width)), nearBlur, new SKColor(0, 0, 255), nearStrength);
                Draw(far, 0.05f * reach, farBlur, SKColors.White, strength);

                void Draw(SKCanvas canvas, float strokeWidth, SKMaskFilter? blur, SKColor color, float alpha)
                {
                    var colors = new SKColor[fades.Length];
                    for (var k = 0; k < fades.Length; k++)
                    {
                        colors[k] = color.WithAlpha((byte)Math.Round(Math.Clamp(alpha * fades[k], 0, 1) * 255));
                    }

                    using var shader = SKShader.CreateLinearGradient(line[0], line[^1], colors, at, SKShaderTileMode.Clamp);
                    paint.Shader = shader;
                    paint.StrokeWidth = strokeWidth;
                    paint.StrokeJoin = SKStrokeJoin.Round;
                    paint.MaskFilter = blur;
                    canvas.DrawPath(path, paint);
                    paint.Shader = null;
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
        /// the slab long, then finer jags, each a straight run between random offsets; <paramref name="scale"/> shrinks the
        /// whole figure for branches and capillaries.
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
                    size *= octave == 0 ? 0.355 : 0.37;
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
