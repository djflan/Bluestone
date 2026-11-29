using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Bluestone.Desktop.Controls;
using Bluestone.Desktop.Views;

namespace Bluestone.Tests.Ui;

/// <summary>The start-up splash says what start-up is doing, and a failed start offers a way out instead of hanging.</summary>
public sealed class SplashWindowTests
{
    [Fact]
    public Task Report_ShowsTheStepAndItsProgress() => HeadlessApp.RunAsync(async () =>
    {
        var splash = new SplashWindow();
        splash.GetLogicalDescendants().OfType<MarbleSlab>().Single().Seed = new Vector(7.3, 21.9);
        splash.Show();
        splash.Report("Scanning plugins (2 of 4)…", "Surge XT.vst3", 0.25);
        await splash.RenderedAsync();

        var texts = splash.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("BLUESTONE", texts);
        Assert.Contains("PRE-RELEASE", texts);
        Assert.Contains(Bluestone.Desktop.AppVersion.Release, texts);
        Assert.Contains("Scanning plugins (2 of 4)…", texts);
        Assert.Contains("Surge XT.vst3", texts);
        Assert.Equal(LogoVariant.Splash, splash.GetLogicalDescendants().OfType<StoneMark>().Single().Variant);
        Assert.True(splash.GetLogicalDescendants().OfType<StoneMark>().Single().IsAnimated, "Expected the on-screen splash mark to animate on the render thread.");
        var progress = splash.GetLogicalDescendants().OfType<ProgressBar>().Single();
        Assert.False(progress.IsIndeterminate);
        Assert.Equal(0.25, progress.Value);

        splash.UpdateLayout();
        using (var frame = splash.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "frames");
            Directory.CreateDirectory(directory);
            frame.Save(Path.Combine(directory, "splash-logo.png"), new PngBitmapEncoderOptions());
        }

        splash.Report("Loading device profiles…");
        Assert.True(progress.IsIndeterminate);
        splash.Close();
    });

    /// <summary>The progress fill glows along its own length only, and not while progress is unknown or start-up failed.</summary>
    [Fact]
    public Task ProgressGlow_FollowsTheFill() => HeadlessApp.RunAsync(async () =>
    {
        var splash = new SplashWindow();
        splash.Show();
        splash.Report("Scanning plugins…", "Surge XT.vst3", 0.5);
        await splash.RenderedAsync();
        splash.UpdateLayout();
        var progress = splash.GetLogicalDescendants().OfType<ProgressBar>().Single();
        Assert.True(splash.FillGlow.IsVisible);
        Assert.Equal(progress.Bounds.Width * 0.5, splash.FillGlow.Width, 1);

        splash.Report("Loading device profiles…");
        Assert.False(splash.FillGlow.IsVisible);

        splash.Report("Scanning plugins…", null, 0.8);
        Assert.True(splash.FillGlow.IsVisible);
        splash.ShowFailure("The profiles folder could not be read.");
        Assert.False(splash.FillGlow.IsVisible);
        splash.Close();
    });

    /// <summary>Taken out of the window and put back, the mark and the marble start their render-thread visuals afresh.</summary>
    [Fact]
    public Task MarkAndMarble_AnimateAgain_WhenReattached() => HeadlessApp.RunAsync(async () =>
    {
        var splash = new SplashWindow();
        var mark = splash.GetLogicalDescendants().OfType<StoneMark>().Single();
        var marble = splash.GetLogicalDescendants().OfType<MarbleSlab>().Single();
        marble.Seed = new Vector(7.3, 21.9);
        splash.Show();
        await splash.RenderedAsync();
        var markParent = (Panel)mark.Parent!;
        var marbleParent = (Panel)marble.Parent!;
        var marbleIndex = marbleParent.Children.IndexOf(marble);

        markParent.Children.Remove(mark);
        marbleParent.Children.Remove(marble);
        Assert.False(mark.IsAnimated);
        splash.UpdateLayout();
        using (splash.CaptureRenderedFrame())
        {
        }

        markParent.Children.Add(mark);
        marbleParent.Children.Insert(marbleIndex, marble);
        splash.UpdateLayout();
        Assert.True(mark.IsAnimated, "Expected the mark to animate again once it is back on screen.");

        // With the mark hidden, glowing fracture colors can only come from the marble's render-thread visual; the plain
        // card under it has none.
        mark.IsVisible = false;
        splash.UpdateLayout();
        using var frame = splash.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
        var (_, blue, _, total) = Sample(frame);
        Assert.True(blue > total / 400, $"Expected the marble's fractures to draw again once it is back on screen; {blue} of {total} samples were blue.");
        splash.Close();
    });

    [Fact]
    public Task ShowFailure_ExplainsAndQuitRaisesQuitRequested() => HeadlessApp.RunAsync(() =>
    {
        var splash = new SplashWindow();
        var quit = false;
        splash.QuitRequested += (_, _) => quit = true;
        splash.Show();
        splash.ShowFailure("The profiles folder could not be read.");

        Assert.Contains("The profiles folder could not be read.", splash.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));
        Assert.False(splash.GetLogicalDescendants().OfType<ProgressBar>().Single().IsVisible);
        var button = splash.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, "Quit"));
        Assert.True(button.IsVisible);
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.True(quit);
        splash.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task About_ShowsTheNoticeInsteadOfProgress_AndOpensOnce() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        app.Window.ShowAbout();
        app.Window.ShowAbout();

        var about = Assert.Single(app.Window.OwnedWindows.OfType<SplashWindow>());
        Assert.True(about.IsAbout);
        var texts = about.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("BLUESTONE", texts);
        Assert.Contains(Bluestone.Desktop.AppVersion.Release, texts);
        Assert.Contains(SplashWindow.NonAffiliationNotice, texts);
        Assert.Contains(SplashWindow.Summary, texts);
        Assert.Empty(about.GetLogicalDescendants().OfType<ProgressBar>());
        app.SaveFrame("about", about);

        about.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Assert.Empty(app.Window.OwnedWindows.OfType<SplashWindow>());

        app.Window.ShowAbout();
        Assert.Single(app.Window.OwnedWindows.OfType<SplashWindow>()).Close();
    });

    /// <summary>Windows and Linux have no native menu bar, so About is in the window's own Help menu.</summary>
    [Fact]
    public Task About_OpensFromTheInWindowHelpMenu() => HeadlessApp.RunAsync(async () =>
    {
        await using var app = await AppUnderTest.OpenAsync();
        app.ChooseFromMenu("Help", "About Bluestone");

        var about = Assert.Single(app.Window.OwnedWindows.OfType<SplashWindow>());
        Assert.True(about.IsAbout);
        about.Close();
    });

    [Theory]
    [InlineData("0.0.1+f3d6f8f2013231bb148f33b23729e7e137edbc94", "v0.0.1 f3d6f8f")]
    [InlineData("0.0.1+abc", "v0.0.1 abc")]
    [InlineData("0.0.1", "v0.0.1")]
    [InlineData("0.0.1+", "v0.0.1")]
    [InlineData(null, "development build")]
    public void AppVersion_ShowsSemverAndShortCommit(string? informationalVersion, string expected) =>
        Assert.Equal(expected, Bluestone.Desktop.AppVersion.Format(informationalVersion));

    /// <summary>The build takes its version from the latest vX.Y.Z tag (0.0.0 without one) and records its commit.</summary>
    [Fact]
    public void BuiltVersion_IsSemverWithItsCommit() =>
        Assert.Matches(@"^v\d+\.\d+\.\d+( [0-9a-f]{7})?$", Bluestone.Desktop.AppVersion.Display);

    [Fact]
    public void MarbleShader_Compiles()
    {
        using var effect = SkiaSharp.SKRuntimeEffect.CreateShader(MarbleSlab.Source, out var errors);
        Assert.True(effect is not null, errors);
    }

    [Fact]
    public Task StoneMark_DockImage_IsPaddedPng() => HeadlessApp.RunAsync(() =>
    {
        using var png = new MemoryStream(StoneMark.CreateDockImage(100));
        using var image = new Bitmap(png);
        Assert.Equal(new PixelSize(100, 100), image.PixelSize);

        var pixels = Pixels(image);
        Assert.All(Enumerable.Range(0, image.PixelSize.Width * 8), pixel => Assert.Equal((byte)0, pixels[(pixel * 4) + 3]));
        Assert.Contains(pixels.Where((_, index) => index % 4 == 3), alpha => alpha > 0);
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(0, 512, 40)]
    [InlineData(1, 256, 0)]
    [InlineData(2, 32, 0)]
    public Task StoneMark_ExportsTheAzureBlueAndOrangeHexGemstone(int variantValue, int pixels, double inset) => HeadlessApp.RunAsync(() =>
    {
        var variant = (LogoVariant)variantValue;
        var png = StoneMark.CreatePng(pixels, variant, inset);
        var directory = Path.Combine(AppContext.BaseDirectory, "frames");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, $"stone-mark-{variant.ToString().ToLowerInvariant()}.png"), png);

        if (variant == LogoVariant.Splash)
        {
            var preview = new Border
            {
                Width = pixels,
                Height = pixels,
                Padding = new Thickness(inset),
                Background = new SolidColorBrush(Color.Parse("#030D24")),
                Child = new StoneMark(),
            };
            preview.Measure(new Size(pixels, pixels));
            preview.Arrange(new Rect(0, 0, pixels, pixels));
            using var frame = new RenderTargetBitmap(new PixelSize(pixels, pixels));
            frame.Render(preview);
            frame.Save(Path.Combine(directory, "stone-mark-preview.png"), new PngBitmapEncoderOptions());
        }

        using var stream = new MemoryStream(png);
        using var image = new Bitmap(stream);
        Assert.Equal(new PixelSize(pixels, pixels), image.PixelSize);

        var rgba = Pixels(image);
        int azure = 0, blue = 0, orange = 0;
        for (var i = 0; i < rgba.Length; i += 4)
        {
            if (rgba[i + 3] < 180)
            {
                continue;
            }

            var (b, g, r) = (rgba[i], rgba[i + 1], rgba[i + 2]);
            if (g > r + 35 && b > r + 35)
            {
                azure++;
            }

            if (b > r + 40)
            {
                blue++;
            }

            if (r > b + 40 && g > b + 20)
            {
                orange++;
            }
        }

        Assert.True(azure > 1, $"Expected azure facets in the {variant} logo.");
        Assert.True(blue > 1, $"Expected blue facets in the {variant} logo.");
        Assert.True(orange > 1, $"Expected orange facets in the {variant} logo.");
        return Task.CompletedTask;
    });

    /// <summary>The splash bloom spills a few design units beyond the stone: cyan on the left, amber on the right. Icons have none.</summary>
    [Fact]
    public Task StoneMark_SplashBloom_IsCyanAndAmberBeyondTheStone() => HeadlessApp.RunAsync(() =>
    {
        using var splashStream = new MemoryStream(StoneMark.CreatePng(256, LogoVariant.Splash, inset: 24));
        using var iconStream = new MemoryStream(StoneMark.CreatePng(256, LogoVariant.ApplicationIcon, inset: 24));
        using var splash = new Bitmap(splashStream);
        using var icon = new Bitmap(iconStream);
        var glowing = Pixels(splash);
        var plain = Pixels(icon);

        // The mark spans 208 px from x = 24; the stone's flat sides are at design x ≈ 9 and 91, so these mirrored pixels are 3–4 units outside.
        var left = ((128 * 256) + 36) * 4;
        var right = ((128 * 256) + 219) * 4;

        Assert.Equal((byte)0, plain[left + 3]);
        Assert.Equal((byte)0, plain[right + 3]);
        Assert.True(glowing[left + 3] > 40, $"Expected bloom beyond the stone's cyan edge; alpha was {glowing[left + 3]}.");
        Assert.True(glowing[right + 3] > 40, $"Expected bloom beyond the stone's amber edge; alpha was {glowing[right + 3]}.");
        Assert.True(glowing[left] > glowing[left + 2] + 3 && glowing[left + 1] > glowing[left + 2] + 3);
        Assert.True(glowing[right + 2] > glowing[right] + 3);
        return Task.CompletedTask;
    });

    /// <summary>
    /// The F7 stone's light runs from the upper left to the lower right: luminous cyan upper left, vivid orange right and
    /// amber lower right, with the dark pair across that axis (steel blue upper right, near-black lower left).
    /// </summary>
    [Fact]
    public Task StoneMark_Facets_FollowTheLightFromCyanToAmber() => HeadlessApp.RunAsync(() =>
    {
        using var stream = new MemoryStream(StoneMark.CreatePng(256, LogoVariant.ApplicationIcon));
        using var image = new Bitmap(stream);
        var pixels = Pixels(image);

        // The stone fills the 100-unit box to radius 47, centred: sample each facet at its centroid (half a radius out).
        (byte B, byte G, byte R) At(double degrees)
        {
            var radians = degrees * Math.PI / 180;
            var x = (int)Math.Round(128 + (Math.Cos(radians) * 0.5 * 120.3));
            var y = (int)Math.Round(128 + (Math.Sin(radians) * 0.5 * 120.3));
            var i = ((y * 256) + x) * 4;
            return (pixels[i], pixels[i + 1], pixels[i + 2]);
        }

        var upperLeft = At(-120);
        var upperRight = At(-60);
        var right = At(0);
        var lowerRight = At(60);
        var lowerLeft = At(120);
        Assert.True(upperLeft.B > 200 && upperLeft.G > 150 && upperLeft.R < 60, $"Expected luminous cyan upper left; was {upperLeft}.");
        Assert.True(upperRight.B > upperRight.R + 40 && upperRight.B < 140, $"Expected dark steel blue upper right; was {upperRight}.");
        Assert.True(right.R > 230 && right.G > 100 && right.B < 40, $"Expected vivid orange on the right; was {right}.");
        Assert.True(lowerRight.R > lowerRight.B + 120, $"Expected amber lower right; was {lowerRight}.");
        Assert.True(lowerLeft.R + lowerLeft.G + lowerLeft.B < 80, $"Expected the lower left nearly black; was {lowerLeft}.");
        return Task.CompletedTask;
    });

    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(7.3, 21.9)]
    [InlineData(18.4, 3.1)]
    [InlineData(29.7, 33.2)]
    [InlineData(39.9, 12.6)]
    public Task Marble_IsDarkStoneWithBlueVeins_WhateverItsSeed(double x, double y) => HeadlessApp.RunAsync(() =>
    {
        var splash = new SplashWindow();
        splash.GetLogicalDescendants().OfType<MarbleSlab>().Single().Seed = new Vector(x, y);
        // The glowing stone mark is not marble; leave it out of the count.
        splash.GetLogicalDescendants().OfType<StoneMark>().Single().IsVisible = false;
        splash.Show();
        splash.UpdateLayout();
        using var frame = splash.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered.");
        var directory = Path.Combine(AppContext.BaseDirectory, "frames");
        Directory.CreateDirectory(directory);
        frame.Save(Path.Combine(directory, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"splash-{x}-{y}.png")), new PngBitmapEncoderOptions());
        var (dark, blue, gold, total) = Sample(frame);

        splash.Close();
        Assert.True(dark > total / 2, $"Expected mostly dark stone; {dark} of {total} samples were dark.");
        Assert.True(blue > total / 400, $"Expected some glowing blue veins; {blue} of {total} samples were blue.");
        Assert.True(gold > 0, "Expected some gold flecks beside the veins.");
        return Task.CompletedTask;
    });

    // Controls are made on the UI thread: making one on a test thread starts Avalonia there and breaks later tests.
    [Fact]
    public Task EachSlab_ShowsADifferentPartOfTheMarble() => HeadlessApp.RunAsync(() =>
    {
        Assert.NotEqual(new MarbleSlab().Seed, new MarbleSlab().Seed);
        return Task.CompletedTask;
    });

    /// <summary>Counts dark, blue, and gold pixels in the marble, inside the shadow margin. Gold flecks are a pixel or two, so every pixel is checked for them.</summary>
    private static (int Dark, int Blue, int Gold, int Total) Sample(Bitmap frame)
    {
        var pixels = Pixels(frame);
        var width = frame.PixelSize.Width;
        var height = frame.PixelSize.Height;
        int dark = 0, blue = 0, gold = 0, total = 0;
        for (var y = height / 6; y < height * 5 / 6; y++)
        {
            for (var x = width / 12; x < width * 11 / 12; x++)
            {
                var i = ((y * width) + x) * 4;
                var (b, g, r) = (pixels[i], pixels[i + 1], pixels[i + 2]);
                if (r > 110 && r > b + 30 && g > b)
                {
                    gold++;
                }

                if ((x | y) % 2 != 0)
                {
                    continue;
                }

                total++;
                if (r < 40 && g < 40 && b < 50)
                {
                    dark++;
                }

                if (b > 120 && b > r + 50)
                {
                    blue++;
                }
            }
        }

        return (dark, blue, gold, total);
    }

    private static readonly double[] SteadySeconds = [5.5, 10.5];

    /// <summary>
    /// The splash mark's first frame is the still stone, its light only half awake; then the light wakes, the perimeter's
    /// light breathes and travels so the stone's light changes, and a corona streams off the perimeter and keeps moving.
    /// Its facets never move: the stone's centre stays as the still mark draws it.
    /// </summary>
    [Fact]
    public Task AnimatedMark_WakesFromTheStillStoneThenBreathesAndStreams() => HeadlessApp.RunAsync(() =>
    {
        using var stillStream = new MemoryStream(StoneMark.CreatePng(256, LogoVariant.Splash, inset: 24));
        using var stillImage = new Bitmap(stillStream);
        var still = Pixels(stillImage);

        // In design units from the centre: the stone's flat sides are at 40.7 and its corners at 47; past 52 is clear of it.
        var first = AnimatedMarkPixels(0);
        var core = Changed(first, still, 0, 18);
        Assert.True(core.Max <= 16, $"Expected the first frame's stone to match the still mark; a channel differed by {core.Max}.");
        var asleep = Light(first, 52, 70);

        var frames = SteadySeconds.Select(AnimatedMarkPixels).ToArray();
        foreach (var (frame, seconds) in frames.Zip(SteadySeconds))
        {
            Assert.True(Changed(frame, still, 0, 18).Max <= 16, $"Expected the facets to hold still at {seconds} s.");
            var corona = Light(frame, 52, 70);
            Assert.True(corona > asleep * 1.3, $"Expected the light to have woken by {seconds} s; {corona} against {asleep} asleep.");
        }

        var moving = Changed(frames[0], frames[1], 28, 70);
        Assert.True(moving.Over > 1_000, $"Expected the perimeter light and corona to move; only {moving.Over} channels differed.");
        return Task.CompletedTask;

        // Channels that differ, between two radii of the mark's design box.
        static (int Max, int Over) Changed(byte[] frame, byte[] other, double inner, double outer)
        {
            int max = 0, over = 0;
            foreach (var i in Within(inner, outer))
            {
                for (var channel = 0; channel < 4; channel++)
                {
                    var difference = Math.Abs(frame[i + channel] - other[i + channel]);
                    max = Math.Max(max, difference);
                    over += difference > 16 ? 1 : 0;
                }
            }

            return (max, over);
        }

        static long Light(byte[] frame, double inner, double outer) => Within(inner, outer).Sum(i => (long)frame[i] + frame[i + 1] + frame[i + 2]);

        // The mark spans 208 px from 24 px in, so a design unit is 2.08 px.
        static IEnumerable<int> Within(double inner, double outer) =>
            from y in Enumerable.Range(0, 256)
            from x in Enumerable.Range(0, 256)
            let r = Math.Sqrt(Math.Pow(((x - 24) / 2.08) - 50, 2) + Math.Pow(((y - 24) / 2.08) - 50, 2))
            where r >= inner && r < outer
            select ((y * 256) + x) * 4;
    });

    /// <summary>The small-icon SVG draws each face in its one flat color, as the small PNG does, with no gradients.</summary>
    [Fact]
    public void SmallSvg_UsesTheFlatFacetColors()
    {
        var svg = Bluestone.Desktop.Brand.F7Svg.Write(32, new Bluestone.Desktop.Brand.F7Style(Small: true));
        Assert.DoesNotContain("linearGradient", svg, StringComparison.Ordinal);
        foreach (var facet in Bluestone.Desktop.Brand.F7Art.Facets)
        {
            Assert.Contains($"fill=\"#{facet.Flat.Red:X2}{facet.Flat.Green:X2}{facet.Flat.Blue:X2}\"", svg, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void MarbleBakeShader_Compiles()
    {
        using var effect = SkiaSharp.SKRuntimeEffect.CreateShader(MarbleSlab.BakeSource, out var errors);
        Assert.True(effect is not null, errors);
    }

    [Fact]
    public void CoronaShader_Compiles()
    {
        using var effect = SkiaSharp.SKRuntimeEffect.CreateShader(StoneMark.CoronaSource, out var errors);
        Assert.True(effect is not null, errors);
    }

    /// <summary>One frame of the animated splash mark, drawn as <see cref="StoneMark.CreatePng"/> draws the still one (256 px, inset 24).</summary>
    private static byte[] AnimatedMarkPixels(double seconds)
    {
        using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(256, 256, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
        surface.Canvas.Clear(SkiaSharp.SKColors.Transparent);
        surface.Canvas.Translate(24, 24);
        StoneMark.DrawAnimated(surface.Canvas, 208, 208, seconds);
        using var image = surface.Snapshot();
        using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var directory = Path.Combine(AppContext.BaseDirectory, "frames");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, string.Create(System.Globalization.CultureInfo.InvariantCulture, $"stone-mark-animated-{seconds:F2}.png")), data.ToArray());
        using var stream = new MemoryStream(data.ToArray());
        using var bitmap = new Bitmap(stream);
        return Pixels(bitmap);
    }

    private static byte[] Pixels(Bitmap frame)
    {
        var size = frame.PixelSize;
        var stride = size.Width * 4;
        var pixels = new byte[stride * size.Height];
        using var copy = new WriteableBitmap(size, frame.Dpi, PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var buffer = copy.Lock())
        {
            frame.CopyPixels(new PixelRect(size), buffer.Address, pixels.Length, stride);
            System.Runtime.InteropServices.Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
        }

        // Frames from the headless renderer may be RGBA; normalise to BGRA so the checks read the right channels.
        if (frame.Format == PixelFormat.Rgba8888)
        {
            for (var i = 0; i < pixels.Length; i += 4)
            {
                (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
            }
        }

        return pixels;
    }
}
