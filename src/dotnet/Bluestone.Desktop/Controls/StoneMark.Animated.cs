using Avalonia;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Bluestone.Desktop.Brand;
using SkiaSharp;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// The splash mark on screen, drawn with Skia on the render thread so start-up work on the UI thread cannot make it
/// stutter. Its first frame is the still mark, its edges only half lit; then the light wakes, each edge breathes on its
/// own slow period, a travelling light circles the perimeter and lights the facets it passes, and a corona streams off
/// the perimeter (StoneMark.Corona.cs). The geometry never moves: the stone stays recognisable throughout.
/// </summary>
internal sealed partial class StoneMark
{
    /// <summary>How long the light takes to come alive after the mark first appears, in seconds.</summary>
    internal const double WakeSeconds = F7Art.Motion.WakeSeconds;

    private static readonly TimeSpan FrameInterval = TimeSpan.FromSeconds(1.0 / 30);

    /// <summary>
    /// Draws the animated mark <paramref name="seconds"/> after it first appeared, centred in <paramref name="width"/> by
    /// <paramref name="height"/>, as the still splash mark is.
    /// </summary>
    internal static void DrawAnimated(SKCanvas canvas, double width, double height, double seconds)
    {
        using var paints = new F7Paints();
        DrawAnimated(canvas, paints, new F7Light(), width, height, seconds);
    }

    private static void DrawAnimated(SKCanvas canvas, F7Paints paints, F7Light light, double width, double height, double seconds)
    {
        canvas.Save();
        if (F7Mark.EnterGemSpace(canvas, (float)width, (float)height))
        {
            light.At(seconds);
            F7Mark.DrawBloomBehind(canvas, paints, light);
            Corona.Draw(canvas, paints.Paint, seconds, light);
            F7Mark.DrawStone(canvas, paints, new F7Style(F7Perimeter.Emissive), light);
            F7Mark.DrawFlare(canvas, paints, light);
        }

        canvas.Restore();
    }

    internal sealed class AnimatedMark : CompositionCustomVisualHandler, IDisposable
    {
        private F7Paints? _paints;
        private readonly F7Light _light = new();
        private TimeSpan? _start;
        private TimeSpan _lastFrame;
        private double? _frozen;
        private bool _running;
        private bool _stopped;

        public override void OnMessage(object message)
        {
            switch (message)
            {
                case Start start:
                    _start = null;
                    _frozen = start.FrozenSeconds;
                    _running = start.FrozenSeconds is null;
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

        // The light moves slowly, so 30 frames a second is plenty.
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

        // The far bloom and corona spill well past the mark's box.
        public override Rect GetRenderBounds()
        {
            var size = EffectiveSize;
            return new Rect(0, 0, size.X, size.Y).Inflate(Math.Min(size.X, size.Y) * 0.9);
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
            var seconds = _frozen ?? (CompositionNow - _start.Value).TotalSeconds;
            DrawAnimated(lease.SkCanvas, _paints ??= new F7Paints(), _light, size.X, size.Y, seconds);
        }

        public void Dispose()
        {
            _paints?.Dispose();
            _paints = null;
        }

        /// <summary>Starts the light, or (for previews) holds it at <see cref="FrozenSeconds"/>.</summary>
        public sealed record Start(double? FrozenSeconds);

        public sealed class Stop
        {
            public static readonly Stop Instance = new();
        }
    }
}
