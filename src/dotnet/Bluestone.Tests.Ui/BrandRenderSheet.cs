using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Bluestone.Desktop.Brand;
using Bluestone.Desktop.Controls;
using Bluestone.Desktop.Views;

namespace Bluestone.Tests.Ui;

/// <summary>
/// The brand render sheet: the F7 mark and the splash, drawn by Bluestone's own renderer with fixed seeds and frozen
/// timestamps so every image can be reproduced and compared. Written to <c>frames/brand/</c> in the test output, or to
/// the folder in <c>BLUESTONE_BRAND_SHEET</c>. Explicit: run it when reviewing the brand.
/// <code>dotnet test --project Bluestone.Tests.Ui -- --filter-class "*BrandRenderSheet*" --explicit only</code>
/// </summary>
public sealed class BrandRenderSheet
{
    /// <summary>Marble seeds shown on the sheet; the first is the one used for the timeline.</summary>
    public static readonly Vector[] Seeds =
    [
        new(7.3, 21.9), new(0, 0), new(18.4, 3.1), new(29.7, 33.2),
        new(39.9, 12.6), new(12.5, 27.7), new(3.3, 9.9), new(25.1, 17.4),
    ];

    private static readonly int[] IconSizes = [16, 32, 64, 128, 512];

    /// <summary>Moments of the animation: the wake-up, then steady light.</summary>
    public static readonly double[] Moments = [0, 0.3, 0.6, 1.1, 3, 6, 10, 20];

    private static string Folder
    {
        get
        {
            var folder = Environment.GetEnvironmentVariable("BLUESTONE_BRAND_SHEET") is { Length: > 0 } set
                ? set
                : Path.Combine(AppContext.BaseDirectory, "frames", "brand");
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    [Fact(Explicit = true)]
    public Task RenderTheMark() => HeadlessApp.RunAsync(() =>
    {
        foreach (var (name, style) in new (string, F7Style)[]
        {
            ("borderless", new F7Style()),
            ("thin", new F7Style(F7Perimeter.Thin)),
            ("emissive", new F7Style(F7Perimeter.Emissive)),
            ("mono-white", new F7Style(Monochrome: true)),
            ("mono-black", new F7Style(Monochrome: true) { Ink = SkiaSharp.SKColors.Black }),
        })
        {
            File.WriteAllBytes(Path.Combine(Folder, $"mark-{name}-512.png"), F7Mark.RenderPng(512, style, inset: 40));
        }

        foreach (var pixels in IconSizes)
        {
            File.WriteAllBytes(Path.Combine(Folder, $"icon-{pixels}.png"), F7Mark.RenderPng(pixels, new F7Style()));
        }

        File.WriteAllBytes(Path.Combine(Folder, "dock-512.png"), StoneMark.CreateDockImage(512));
        File.WriteAllText(Path.Combine(Folder, "mark-borderless.svg"), F7Svg.Write(512, new F7Style()));
        File.WriteAllText(Path.Combine(Folder, "mark-mono-white.svg"), F7Svg.Write(512, new F7Style(Monochrome: true)));

        foreach (var seconds in Moments)
        {
            using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(512, 512, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul));
            surface.Canvas.Clear(SkiaSharp.SKColor.Parse("#03070B"));
            // A 300-unit box in the middle leaves room for the bloom and corona, as the app's unclipped visual does.
            surface.Canvas.Translate(106, 106);
            StoneMark.DrawAnimated(surface.Canvas, 300, 300, seconds);
            using var image = surface.Snapshot();
            using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(Folder, Name("mark-animated", seconds) + ".png"), png.ToArray());
        }

        return Task.CompletedTask;
    });

    [Fact(Explicit = true)]
    public Task RenderTheSplash() => HeadlessApp.RunAsync(async () =>
    {
        await Splash(Seeds[0], 6, scale: 1, "splash-native");
        foreach (var seconds in Moments)
        {
            await Splash(Seeds[0], seconds, scale: 2, Name("splash-time", seconds));
        }

        for (var i = 0; i < Seeds.Length; i++)
        {
            await Splash(Seeds[i], 6, scale: 2, $"splash-seed-{i}");
        }

        await Splash(Seeds[0], 6, scale: 2, "splash-indeterminate", fraction: null);
        await Splash(Seeds[0], 6, scale: 2, "about", about: true);
    });

    /// <summary>
    /// The diagnostic sequence, each stage on its own so geometry, material, light, and bloom can be judged apart:
    /// the stone's height, normals, and neutral lighting; the fractures' geometry, emission, and light on the stone; the
    /// gem's base gradients, its inward edge light, and its full light; then the finished splash.
    /// </summary>
    [Fact(Explicit = true)]
    public Task RenderTheDiagnostics() => HeadlessApp.RunAsync(async () =>
    {
        var stages = new (MarbleView View, string Name)[]
        {
            (MarbleView.Height, "diag-01-stone-height"),
            (MarbleView.Normals, "diag-02-stone-normals"),
            (MarbleView.NeutralStone, "diag-03-stone-neutral-light"),
            (MarbleView.FractureGeometry, "diag-04-fracture-geometry"),
            (MarbleView.FractureEmission, "diag-05-fracture-emission"),
            (MarbleView.FractureLight, "diag-06-fracture-light-no-bloom"),
        };
        foreach (var (view, name) in stages)
        {
            var slab = new MarbleSlab { Seed = Seeds[0], FrozenSeconds = 6, View = view, Width = 588, Height = 268 };
            var window = new Window
            {
                Width = 1176,
                Height = 536,
                Background = Brushes.Black,
                Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(2, 2), Child = slab },
            };
            window.Show();
            window.UpdateLayout();
            using (var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
            {
                frame.Save(Path.Combine(Folder, name + ".png"), new PngBitmapEncoderOptions());
            }

            window.Close();
        }

        File.WriteAllBytes(Path.Combine(Folder, "diag-07-gem-base-gradients.png"), F7Mark.RenderPng(512, new F7Style { Without = F7Layers.All & ~F7Layers.Facets }, inset: 40));
        File.WriteAllBytes(Path.Combine(Folder, "diag-08-gem-edge-light-only.png"), F7Mark.RenderPng(512, new F7Style { Without = F7Layers.All & ~F7Layers.EdgeLight }, inset: 40));
        using (var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(512, 512, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul)))
        {
            surface.Canvas.Clear(SkiaSharp.SKColor.Parse("#03070B"));
            surface.Canvas.Translate(106, 106);
            StoneMark.DrawAnimated(surface.Canvas, 300, 300, 6);
            using var image = surface.Snapshot();
            using var png = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(Folder, "diag-09-gem-full-light.png"), png.ToArray());
        }

        await Splash(Seeds[0], 6, scale: 2, "diag-10-final-composite");
    });

    private static async Task Splash(Vector seed, double seconds, int scale, string name, double? fraction = 0.7, bool about = false)
    {
        var splash = about ? SplashWindow.CreateAbout() : new SplashWindow();
        var marble = splash.GetLogicalDescendants().OfType<MarbleSlab>().Single();
        marble.Seed = seed;
        marble.FrozenSeconds = seconds;
        splash.GetLogicalDescendants().OfType<StoneMark>().Single().FrozenSeconds = seconds;
        if (!about)
        {
            splash.Report("Scanning plugins…", "VST3 / u-he / Dune 3.vst3", fraction);
        }

        if (scale != 1)
        {
            var root = (Control)splash.Content!;
            splash.Content = null;
            splash.Width *= scale;
            splash.Height *= scale;
            splash.Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = root };
        }

        splash.Show();
        splash.UpdateLayout();
        if (!about)
        {
            await splash.RenderedAsync();
        }

        using (var frame = splash.CaptureRenderedFrame() ?? throw new InvalidOperationException("Nothing was rendered."))
        {
            frame.Save(Path.Combine(Folder, name + ".png"), new PngBitmapEncoderOptions());
        }

        splash.Close();
    }

    private static string Name(string prefix, double seconds) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{prefix}-{seconds:00.0}s");
}
