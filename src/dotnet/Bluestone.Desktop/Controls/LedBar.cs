using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Bluestone.Desktop.Theme;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// A styled rounded bar lamp (the transport's beat segments) that throws a physical LED's light (<see cref="LedLight"/>) in
/// <see cref="LightColor"/> around its rounded shape, as the meters' and keys' LEDs do. Transparent (the default) throws
/// none, so a style lights it by giving it a colour. The light follows the glow setting.
/// </summary>
public sealed class LedBar : Control
{
    public static readonly StyledProperty<IBrush?> BackgroundProperty = Border.BackgroundProperty.AddOwner<LedBar>();

    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty = Border.CornerRadiusProperty.AddOwner<LedBar>();

    public static readonly StyledProperty<Color> LightColorProperty = LedFade.LightColorProperty.AddOwner<LedBar>();

    public static readonly StyledProperty<double> LightIntensityProperty = LedFade.LightIntensityProperty.AddOwner<LedBar>();

    static LedBar() => AffectsRender<LedBar>(BackgroundProperty, CornerRadiusProperty, LightColorProperty, LightIntensityProperty);

    public IBrush? Background { get => GetValue(BackgroundProperty); set => SetValue(BackgroundProperty, value); }

    public CornerRadius CornerRadius { get => GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }

    public Color LightColor { get => GetValue(LightColorProperty); set => SetValue(LightColorProperty, value); }

    public double LightIntensity { get => GetValue(LightIntensityProperty); set => SetValue(LightIntensityProperty, value); }

    /// <summary>The light drawn on the last render, or null if none was (for tests).</summary>
    internal LedSprite? DrawnLight { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Glow.Changed += OnGlowChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Glow.Changed -= OnGlowChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnGlowChanged(object? sender, EventArgs e) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        DrawnLight = null;
        if (LightColor.A != 0 && Bounds.Width > 0 && Bounds.Height > 0)
        {
            // Whole-pixel sizes, so a resizing counter reuses a handful of baked lights instead of one per width.
            var size = new Size(Math.Max(1, Math.Round(Bounds.Width)), Math.Max(1, Math.Round(Bounds.Height)));
            var radius = Math.Min(CornerRadius.TopLeft, Math.Min(size.Width, size.Height) / 2);
            if (LedLight.For(LightColor, size, radius, ellipse: false, LightIntensity) is { } light)
            {
                light.Draw(context, new Rect(new Point((Bounds.Width - size.Width) / 2, (Bounds.Height - size.Height) / 2), size));
                DrawnLight = light;
            }
        }

        // Its own face rather than a Border's, so the light sits behind it (a Border's Render is sealed).
        var bar = new Rect(Bounds.Size);
        var corner = Math.Min(CornerRadius.TopLeft, Math.Min(bar.Width, bar.Height) / 2);
        context.DrawRectangle(Background, null, new RoundedRect(bar, corner));
    }
}
