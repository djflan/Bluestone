using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Bluestone.Desktop.Controls;
using Bluestone.Desktop.Theme;
using Bluestone.Presentation;

namespace Bluestone.Tests.Ui;

/// <summary>
/// The "Pip Foot" junction (ADR 0037, 2026-11 note): no MIDI port glyph at the top, one round MIDI LED centred in the
/// foot (level with the cards' footer row) and always drawn, a narrower whole-pixel ladder well taking the freed height,
/// an 18-wide seam, and the + floating over the ladder's lower end on hover or keyboard focus. Every LED effect and
/// setting still reaches the LED.
/// </summary>
public sealed class JunctionPipFootTests
{
    private const double Height = 212;
    private static readonly double[] GlowStrengths = [1, 2];

    [Fact]
    public Task TheSeam_Is18Wide_AndTheLadderTakesTheFreedHeightInANarrowerWell() => HeadlessApp.RunAsync(() =>
    {
        Assert.Equal(18d, Avalonia.Application.Current!.FindResource("DevicePanel.Gap"));
        var junction = new ChainJunction { Signal = Notes(held: false), Height = Height };
        var window = Show(junction, 18);
        try
        {
            Assert.Equal(18, junction.DesiredSize.Width);
            Assert.Equal(18, junction.Bounds.Width);
            var well = junction.Ladder.WellRect;
            var top = junction.Ladder.TranslatePoint(well.TopLeft, junction)!.Value.Y;
            Assert.Equal(26, top, 0.5);
            Assert.Equal(Height - 20, top + well.Height, 0.5);

            // 1.5 rim + 3 + 1 + 3 + 1.5: whole-pixel columns, no 2.5-wide ones.
            Assert.Equal(10, well.Width);
            Assert.Equal(3, junction.Ladder.ColumnWidth);
            Assert.Equal(1.5, junction.Ladder.RimWidth);
            Assert.Equal(1, well.Width - (2 * junction.Ladder.RimWidth) - (2 * junction.Ladder.ColumnWidth));

            // At least 4 DIP between the well and the LED's socket.
            Assert.True(junction.LampCentre.Y - (ChainJunction.SocketSize / 2) - (top + well.Height) >= 4);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task TheMidiLed_IsCentredAtTheFoot_AndNothingIsDrawnAtTheTop() => HeadlessApp.RunAsync(() =>
    {
        var signal = Notes(held: true);
        var junction = new ChainJunction { Signal = signal, Height = Height };
        var window = Show(junction, 18);
        try
        {
            using var frame = Capture(window);
            Assert.Equal(new Point(9, Height - 10), junction.LampCentre);
            Assert.Equal(junction.LampCentre, junction.DrawnLamp);

            // The lit lens is the MIDI colour; above the well (where the port glyph was) nothing is drawn at all.
            var lens = frame.At(junction, junction.LampCentre + new Point(1, 1));
            Assert.True(lens.B > 180 && lens.R < 140, $"The lit LED is the accent MIDI colour, not {lens}.");
            Assert.Equal(0, frame.Brightest(junction, new Rect(0, 0, 18, ChainJunction.LadderTop - 1)));
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task TheLed_ShowsIdle_Held_AndCannotCarryNotes_Differently() => HeadlessApp.RunAsync(() =>
    {
        var held = new ChainJunction { Signal = Notes(held: true), Height = Height };
        var idle = new ChainJunction { Signal = Notes(held: false), Height = Height };
        var none = new ChainJunction { Signal = new JunctionSignal(), Height = Height };
        var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { held, idle, none } };
        var window = new Window { Width = 54, Height = Height, Background = Brushes.Black, Content = row };
        window.Show();
        try
        {
            using var frame = Capture(window);
            var lit = frame.At(held, held.LampCentre + new Point(1, 1));
            var dark = frame.At(idle, idle.LampCentre + new Point(1, 1));
            var empty = frame.At(none, none.LampCentre);
            var ring = frame.At(none, none.LampCentre + new Point(2.5, 0));
            Assert.True(lit.B > dark.B + 100, $"Held {lit} is far brighter than idle {dark}.");

            // Idle reads off: the well with at most 15% of the MIDI colour.
            var well = Palette.Well;
            var midi = LedColours.Midi;
            Assert.True(Math.Abs(dark.B - well.B) <= (Math.Abs(midi.B - well.B) * 0.15) + 3, $"Idle lens {dark} is the well {well} with a trace of MIDI.");
            Assert.True(dark.B > empty.B, $"Idle {dark} keeps a trace of colour; where notes cannot pass the lens is empty ({empty}).");
            Assert.True(ring.R > empty.R + 15, $"Where notes cannot pass, a muted ring ({ring}) circles the empty lens ({empty}).");
            Assert.Equal(held.LampCentre, none.LampCentre);
            Assert.Contains("MIDI", idle.Describe(), StringComparison.OrdinalIgnoreCase);

            // For review: held, idle and cannot-carry-notes side by side.
            var directory = Path.Combine(AppContext.BaseDirectory, "frames");
            Directory.CreateDirectory(directory);
            using var image = window.CaptureRenderedFrame()!;
            image.Save(Path.Combine(directory, "junction-led-states.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task TheBloom_FollowsTheGlowSetting_FallsOffInsideTheSeam_AndNeverSpills() => HeadlessApp.RunAsync(() =>
    {
        var junction = new ChainJunction { Signal = Notes(held: true), Height = Height, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center };
        var window = new Window { Width = 60, Height = Height, Background = Brushes.Black, Content = junction };
        window.Show();
        var (on, strength) = (Glow.IsOn, Glow.Strength);
        try
        {
            var y = junction.LampCentre.Y;
            int Halo(FrameCapture frame) => Math.Max(frame.Brightest(junction, new Rect(2, y - 2, 2, 4)), frame.Brightest(junction, new Rect(14, y - 2, 2, 4)));
            int Edge(FrameCapture frame) => Math.Max(frame.Brightest(junction, new Rect(0, y - 12, 1, 24)), frame.Brightest(junction, new Rect(17, y - 12, 1, 24)));
            int Outside(FrameCapture frame)
            {
                var left = junction.Bounds.X;
                var right = junction.Bounds.Right;
                var band = junction.Bounds.Y + y - 12;
                return Math.Max(frame.BrightestInWindow(new Rect(left - 1, band, 1, 24)), frame.BrightestInWindow(new Rect(right, band, 1, 24)));
            }

            foreach (var level in GlowStrengths)
            {
                Glow.Use(true, level);
                using var glowing = Capture(window);
                Assert.True(Halo(glowing) > 0, $"The bloom lights the seam on both sides of the LED at strength {level}.");

                // It fades out inside the seam's half-width: no hard cut at the cards' edges, nothing on the pixel beside it.
                Assert.True(Edge(glowing) <= 6, $"The seam's outermost columns stay dark ({Edge(glowing)}) at strength {level}.");
                Assert.Equal(0, Outside(glowing));
            }

            Glow.Use(false, 1);
            using var dark = Capture(window);
            Assert.Equal(0, Halo(dark));
        }
        finally
        {
            Glow.Use(on, strength);
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task KeyboardFocused_ThePlusFloatsOverTheLadder_AndTheLitLedStays() => HeadlessApp.RunAsync(() =>
    {
        var junction = new ChainJunction { Signal = Routed(Notes(held: true)), Height = Height, InsertCommand = new Insert() };
        var window = Show(junction, 18);
        try
        {
            Assert.False(junction.ShowsPlus);
            var plus = junction.Targets.Plus;
            var well = junction.Ladder.TranslatePoint(junction.Ladder.WellRect.BottomLeft, junction)!.Value.Y;
            Assert.True(plus.Bottom < well && plus.Top > ChainJunction.LadderTop, "The + sits over the ladder's lower end.");
            Assert.True(plus.Bottom < junction.LampCentre.Y - (ChainJunction.SocketSize / 2), "The + is clear of the LED.");

            Assert.True(junction.Focus(NavigationMethod.Tab));
            using var frame = Capture(window);
            Assert.True(junction.ShowsPlus);
            Assert.Equal(junction.LampCentre, junction.DrawnLamp);
            var lens = frame.At(junction, junction.LampCentre + new Point(1, 1));
            Assert.True(lens.B > 180, $"The LED stays lit ({lens}) while the + shows.");

            // The + is an opaque disc drawn over the ladder, not under it: its face shows where a column would be.
            var face = frame.At(junction, plus.Center + new Point(-2.5, 2.5));
            var key = Palette.Key;
            Assert.True(Math.Abs(face.R - key.R) <= 12 && Math.Abs(face.G - key.G) <= 12 && Math.Abs(face.B - key.B) <= 12,
                $"The +'s face ({face}) is the key colour ({key}) over the ladder.");

            // The routed tap sits on the cards' header midline, above the well.
            Assert.Equal(new Point(9, 12), junction.Targets.Routed.Center);
            Assert.True(junction.Targets.Routed.Bottom < ChainJunction.LadderTop);
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task Hovered_ThePlusHasA24Target_TheLedStaysLit_AndAClickDoesNotPinIt() => HeadlessApp.RunAsync(() =>
    {
        var insert = new Insert();
        var junction = new ChainJunction { Signal = Notes(held: true), Height = Height, InsertCommand = insert };
        var window = Show(junction, 18);
        try
        {
            var plus = junction.Targets.Plus;
            window.MouseMove(plus.Center);
            using (var hovered = Capture(window))
            {
                Assert.True(junction.ShowsPlus);
                Assert.Equal(junction.LampCentre, junction.DrawnLamp);
                Assert.True(hovered.At(junction, junction.LampCentre + new Point(1, 1)).B > 180, "Hovered, the LED stays lit.");
            }

            // The pointer target is 24 × 24 around the 14 disc: a press 11 above its centre still inserts.
            var edge = new Point(plus.Center.X, plus.Center.Y - 11);
            window.MouseMove(edge);
            window.MouseDown(edge, MouseButton.Left);
            window.MouseUp(edge, MouseButton.Left);
            Assert.Equal(1, insert.Runs);
            Assert.True(junction.Focus(NavigationMethod.Pointer));
            window.MouseMove(new Point(30, 5));
            window.UpdateLayout();
            Assert.False(junction.ShowsPlus, "A click's focus does not hold the + once the pointer leaves.");
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task TheLed_FadesThroughItsReleaseAtTheFoot_AndUnderReduceMotionSwitchesOffAtOnce() => HeadlessApp.RunAsync(() =>
    {
        using var clock = new ManualLedClock();
        var signal = Notes(held: false);
        var update = typeof(JunctionSignal).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var junction = new ChainJunction { Signal = signal, Height = Height };
        var window = Show(junction, 18);
        try
        {
            int Lens()
            {
                using var frame = Capture(window);
                return frame.At(junction, junction.LampCentre + new Point(1, 1)).B;
            }

            clock.Time = 1000;
            var idle = Lens();
            update.Invoke(signal, [true, null, 1_000_000_000L]);
            var lit = Lens();
            update.Invoke(signal, [false, null, 1_000_000_000L]);
            clock.Frame(1070);
            var fading = Lens();
            Assert.True(fading > idle + 20 && fading < lit - 20, $"Halfway through the 140 ms release the lens ({fading}) is between idle ({idle}) and lit ({lit}).");
            clock.Frame(1200);
            Assert.Equal(idle, Lens());

            LedMotion.ReduceMotion = true;
            update.Invoke(signal, [true, null, 1_000_000_000L]);
            Assert.Equal(lit, Lens());
            update.Invoke(signal, [false, null, 1_000_000_000L]);
            Assert.Equal(idle, Lens());
        }
        finally
        {
            LedMotion.ReduceMotion = false;
            window.Close();
        }

        return Task.CompletedTask;
    });

    [Fact]
    public Task TheDisplayPreview_DrawsTheSameSeam() => HeadlessApp.RunAsync(() =>
    {
        var preview = new IndicatorPreview { Family = MeterGradientTarget.Chain, Height = 120 };
        var window = new Window { Width = 200, Height = 120, Background = Brushes.Black, Content = preview };
        window.Show();
        try
        {
            using var frame = Capture(window);
            var seams = preview.GetVisualDescendants().OfType<ChainSeamPreview>().ToList();
            Assert.Equal(4, seams.Count);
            foreach (var seam in seams)
            {
                Assert.Equal(ChainJunction.SeamWidth, seam.Bounds.Width);
                Assert.Equal(ChainJunction.LadderWidth, seam.Ladder.WellRect.Width);
                Assert.Equal(new Point(9, 120 - 10), seam.LampCentre);
                Assert.Equal(ChainJunction.LadderColumnWidth, seam.Ladder.ColumnWidth);
                Assert.Equal(ChainJunction.LadderRim, seam.Ladder.RimWidth);
                var lens = frame.At(seam, seam.LampCentre + new Point(1, 1));
                Assert.True(seam.NotesHeld ? lens.B > 180 : lens.B < 100, $"The preview's MIDI LED ({lens}) shows notes held: {seam.NotesHeld}.");
            }
        }
        finally
        {
            window.Close();
        }

        return Task.CompletedTask;
    });

    private static JunctionSignal Notes(bool held)
    {
        var signal = new JunctionSignal();
        typeof(JunctionSignal).GetProperty(nameof(JunctionSignal.CanCarryNotes))!.SetValue(signal, true);
        if (held)
        {
            typeof(JunctionSignal).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(signal, [true, null, 1_000_000_000L]);
        }

        return signal;
    }

    private static JunctionSignal Routed(JunctionSignal signal)
    {
        typeof(JunctionSignal).GetProperty(nameof(JunctionSignal.Routes))!.SetValue(signal, "Sidechain");
        return signal;
    }

    private static Window Show(Control control, double width)
    {
        var window = new Window { Width = width, Height = Height, Background = Brushes.Black, Content = control };
        window.Show();
        window.UpdateLayout();
        return window;
    }

    private static FrameCapture Capture(Window window)
    {
        window.UpdateLayout();
        return new FrameCapture(window);
    }

    private sealed class Insert : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public int Runs { get; private set; }

        public void Execute(object? parameter) => Runs++;
    }

    private sealed class FrameCapture : IDisposable
    {
        private readonly Window _window;
        private readonly byte[] _pixels;
        private readonly int _stride;
        private readonly (int R, int B) _channels;
        private readonly PixelSize _size;

        public FrameCapture(Window window)
        {
            _window = window;
            using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
            _size = frame.PixelSize;
            _stride = _size.Width * 4;
            _pixels = new byte[_stride * _size.Height];
            var handle = GCHandle.Alloc(_pixels, GCHandleType.Pinned);
            try
            {
                frame.CopyPixels(new PixelRect(_size), handle.AddrOfPinnedObject(), _pixels.Length, _stride);
            }
            finally
            {
                handle.Free();
            }

            _channels = frame.Format == Avalonia.Platform.PixelFormats.Bgra8888 ? (2, 0) : (0, 2);
        }

        public (byte R, byte G, byte B) At(Visual visual, Point point)
        {
            var at = visual.TranslatePoint(point, _window)!.Value;
            return Pixel((int)at.X, (int)at.Y);
        }

        public int Brightest(Visual visual, Rect area)
        {
            var origin = visual.TranslatePoint(area.TopLeft, _window)!.Value;
            return BrightestInWindow(new Rect(origin, area.Size));
        }

        public int BrightestInWindow(Rect area)
        {
            var brightest = 0;
            for (var y = Math.Max(0, (int)area.Y); y < Math.Min(_size.Height, (int)area.Bottom); y++)
            {
                for (var x = Math.Max(0, (int)area.X); x < Math.Min(_size.Width, (int)area.Right); x++)
                {
                    var (r, g, b) = Pixel(x, y);
                    brightest = Math.Max(brightest, Math.Max(r, Math.Max(g, b)));
                }
            }

            return brightest;
        }

        public void Dispose()
        {
        }

        private (byte R, byte G, byte B) Pixel(int x, int y)
        {
            var offset = (y * _stride) + (x * 4);
            return (_pixels[offset + _channels.R], _pixels[offset + 1], _pixels[offset + _channels.B]);
        }
    }
}
