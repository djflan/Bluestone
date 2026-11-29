using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Bluestone.Desktop.Brand;

namespace Bluestone.Desktop.Controls;

internal enum LogoVariant
{
    /// <summary>The stone lit at its perimeter with its bloom, for the splash and About.</summary>
    Splash,

    /// <summary>The borderless stone without bloom, for window, taskbar, and Dock icons.</summary>
    ApplicationIcon,

    /// <summary>Flat facets and a hairline of edge light, for roughly 16–32 pixels.</summary>
    Small,
}

/// <summary>
/// Bluestone's mark on screen: the F7 stone (<see cref="F7Mark"/>, art in <see cref="F7Art"/>), a borderless hexagon of
/// six broad facets lit at its perimeter. The splash variant is animated on the render thread (StoneMark.Animated.cs):
/// its first frame is the still mark, then the light wakes, breathes, travels round the perimeter, and streams off it as
/// a corona. Elsewhere, and wherever the compositor is unavailable, the still mark is drawn by the same renderer.
/// Exported images and icons are the still mark.
/// </summary>
internal sealed partial class StoneMark : Control
{
    private LogoVariant _variant;
    private CompositionCustomVisual? _animated;

    public StoneMark()
    {
        IsHitTestVisible = false;
    }

    public LogoVariant Variant
    {
        get => _variant;
        set
        {
            _variant = value;
            UpdateAnimation();
            InvalidateVisual();
        }
    }

    /// <summary>
    /// For previews and tests: hold the animation at this many seconds after it started, so a frame can be reproduced
    /// exactly. Set before the mark is shown. Null (the default) lets it run.
    /// </summary>
    internal double? FrozenSeconds { get; set; }

    /// <summary>Whether the mark is being drawn by the animated render-thread visual rather than as the still mark.</summary>
    internal bool IsAnimated => _animated is not null;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateAnimation();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopAnimation();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_animated is not null)
        {
            _animated.Size = new Vector(e.NewSize.Width, e.NewSize.Height);
        }
    }

    public override void Render(DrawingContext context)
    {
        if (_animated is null && Bounds.Width >= 1 && Bounds.Height >= 1)
        {
            context.Custom(new StillMark(new Rect(Bounds.Size), StyleOf(_variant)));
        }
    }

    /// <summary>
    /// Animates the splash mark while it is on screen, and shows the still mark otherwise (icons, exports, and anywhere
    /// the compositor is unavailable).
    /// </summary>
    private void UpdateAnimation()
    {
        if (_variant == LogoVariant.Splash && _animated is null && ElementComposition.GetElementVisual(this)?.Compositor is { } compositor)
        {
            _animated = compositor.CreateCustomVisual(new AnimatedMark());
            _animated.Size = new Vector(Bounds.Width, Bounds.Height);

            // Composition visuals clip to their size by default; the bloom and corona must spill past the mark's box.
            _animated.ClipToBounds = false;
            ElementComposition.SetElementChildVisual(this, _animated);
            _animated.SendHandlerMessage(new AnimatedMark.Start(FrozenSeconds));
        }
        else if (_variant != LogoVariant.Splash)
        {
            StopAnimation();
        }
    }

    private void StopAnimation()
    {
        if (_animated is not null)
        {
            _animated.SendHandlerMessage(AnimatedMark.Stop.Instance);
            ElementComposition.SetElementChildVisual(this, null);
            _animated = null;
        }
    }

    private static F7Style StyleOf(LogoVariant variant) => variant switch
    {
        LogoVariant.Splash => new F7Style(F7Perimeter.Emissive),
        LogoVariant.Small => new F7Style(Small: true),
        _ => new F7Style(),
    };

    /// <summary>Exports the still mark as a PNG at the requested pixel size, with <paramref name="inset"/> pixels clear round it.</summary>
    public static byte[] CreatePng(int pixels, LogoVariant variant, double inset = 0) =>
        F7Mark.RenderPng(pixels, StyleOf(variant), (float)inset);

    /// <summary>The application-window and taskbar icon: the borderless stone, simplified at small sizes.</summary>
    public static WindowIcon CreateIcon(int pixels = 256) =>
        new(new MemoryStream(CreatePng(pixels, pixels <= F7Art.SmallPixels ? LogoVariant.Small : LogoVariant.ApplicationIcon)));

    /// <summary>The macOS Dock image, padded to sit on Apple's icon grid.</summary>
    public static byte[] CreateDockImage(int pixels = 512) => CreatePng(pixels, LogoVariant.ApplicationIcon, inset: pixels / 10.0);

    /// <summary>The still mark, drawn with Skia by the shared renderer.</summary>
    private sealed class StillMark(Rect bounds, F7Style style) : ICustomDrawOperation
    {
        // The emissive mark's far bloom spills well past its box.
        public Rect Bounds { get; } = bounds.Inflate(Math.Min(bounds.Width, bounds.Height) * 0.9);

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => other is StillMark mark && mark.Bounds == Bounds && mark.Style == style;

        private F7Style Style => style;

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
            {
                return;
            }

            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            canvas.Save();
            canvas.Translate((float)bounds.X, (float)bounds.Y);
            F7Mark.Draw(canvas, (float)bounds.Width, (float)bounds.Height, style);
            canvas.Restore();
        }

        public void Dispose()
        {
        }
    }
}
