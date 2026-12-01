using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Bluestone.Desktop.Theme;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// A styled rounded bar lamp (the transport's beat segments): a dark <see cref="Background"/> face with a lit
/// <see cref="LitBackground"/> face over it while <see cref="IsLit"/>. The lit face throws a physical LED's light
/// (<see cref="LedLight"/>) in <see cref="LightColor"/> around its rounded shape, as the meters' and keys' LEDs do; going
/// dark, face and light fade out together over <see cref="FadeDuration"/> on <see cref="LedMotion"/>'s clock, as a
/// <see cref="LedFade"/> does (instantly with LED fade off or under Reduce motion), smoothly rather than in an LED's steps.
/// An <see cref="IsMomentary"/> bar flashes instead: it lights fully when it becomes lit and starts fading at once, even
/// while it stays lit (with no fade to show the flash, it holds lit). The light follows the glow setting.
/// </summary>
public sealed class LedBar : Control, ILedAnimator
{
    public static readonly StyledProperty<IBrush?> BackgroundProperty = Border.BackgroundProperty.AddOwner<LedBar>();

    /// <summary>The lit face, shown over the dark one at the lamp's level.</summary>
    public static readonly StyledProperty<IBrush?> LitBackgroundProperty = AvaloniaProperty.Register<LedBar, IBrush?>(nameof(LitBackground));

    public static readonly StyledProperty<CornerRadius> CornerRadiusProperty = Border.CornerRadiusProperty.AddOwner<LedBar>();

    public static readonly StyledProperty<Color> LightColorProperty = LedFade.LightColorProperty.AddOwner<LedBar>();

    public static readonly StyledProperty<double> LightIntensityProperty = LedFade.LightIntensityProperty.AddOwner<LedBar>();

    public static readonly StyledProperty<bool> IsLitProperty = LedFade.IsLitProperty.AddOwner<LedBar>();

    public static readonly StyledProperty<TimeSpan> FadeDurationProperty = LedFade.FadeDurationProperty.AddOwner<LedBar>();

    /// <summary>Whether becoming lit flashes the bar (lit, then fading straight away) rather than holding it lit.</summary>
    public static readonly StyledProperty<bool> IsMomentaryProperty = AvaloniaProperty.Register<LedBar, bool>(nameof(IsMomentary));

    public static readonly StyledProperty<long> PulseProperty = AvaloniaProperty.Register<LedBar, long>(nameof(Pulse));

    private readonly LedLevels _lamp;
    private double _shownLevel = -1;

    static LedBar() => AffectsRender<LedBar>(BackgroundProperty, LitBackgroundProperty, CornerRadiusProperty, LightColorProperty, LightIntensityProperty);

    public LedBar() => _lamp = new LedLevels(this, SquareKey.FadeMs, count: 1);

    public IBrush? Background { get => GetValue(BackgroundProperty); set => SetValue(BackgroundProperty, value); }

    public IBrush? LitBackground { get => GetValue(LitBackgroundProperty); set => SetValue(LitBackgroundProperty, value); }

    public CornerRadius CornerRadius { get => GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }

    public Color LightColor { get => GetValue(LightColorProperty); set => SetValue(LightColorProperty, value); }

    public double LightIntensity { get => GetValue(LightIntensityProperty); set => SetValue(LightIntensityProperty, value); }

    public bool IsLit { get => GetValue(IsLitProperty); set => SetValue(IsLitProperty, value); }

    public TimeSpan FadeDuration { get => GetValue(FadeDurationProperty); set => SetValue(FadeDurationProperty, value); }

    public bool IsMomentary { get => GetValue(IsMomentaryProperty); set => SetValue(IsMomentaryProperty, value); }

    public long Pulse { get => GetValue(PulseProperty); set => SetValue(PulseProperty, value); }

    /// <summary>How lit the bar is (for tests).</summary>
    internal LedLevels Lamp => _lamp;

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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FadeDurationProperty)
        {
            _lamp.FadeMs = FadeDuration.TotalMilliseconds;
        }
        else if (change.Property == IsLitProperty || (change.Property == IsMomentaryProperty && IsLit))
        {
            SetLit(IsLit, restart: false);
        }
        else if (change.Property == PulseProperty && IsLit && IsMomentary)
        {
            SetLit(lit: true, restart: true);
        }
    }

    private void SetLit(bool lit, bool restart)
    {
        var now = LedMotion.Now;
        if (restart)
        {
            _lamp.Set(0, lit, now, instant: true);
        }
        else
        {
            _lamp.Set(0, lit, now);
        }

        // Without a fade the flash would never show, so a momentary bar then holds lit like any other.
        if (lit && IsMomentary && LedMotion.Fades && _lamp.FadeMs > 0)
        {
            _lamp.Set(0, false, now);
        }

        if (_lamp.IsRunning)
        {
            LedMotion.Start(this, this);
        }

        Sync();
    }

    bool ILedAnimator.Advance(TopLevel top, double now)
    {
        var moving = _lamp.Advance(top, now);
        Sync();
        return moving;
    }

    private void Sync()
    {
        // The exact level, not the LED's quantized step: a long fade in a few steps reads as choppy.
        var level = _lamp.Level(0);
        if (level != _shownLevel)
        {
            _shownLevel = level;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        DrawnLight = null;
        var level = _lamp.Level(0);
        if (level > 0 && LightColor.A != 0 && Bounds.Width > 0 && Bounds.Height > 0)
        {
            // Whole-pixel sizes, so a resizing counter reuses a handful of baked lights instead of one per width.
            var size = new Size(Math.Max(1, Math.Round(Bounds.Width)), Math.Max(1, Math.Round(Bounds.Height)));
            var radius = Math.Min(CornerRadius.TopLeft, Math.Min(size.Width, size.Height) / 2);
            if (LedLight.For(LightColor, size, radius, ellipse: false, LightIntensity) is { } light)
            {
                using (context.PushOpacity(level))
                {
                    light.Draw(context, new Rect(new Point((Bounds.Width - size.Width) / 2, (Bounds.Height - size.Height) / 2), size));
                }

                DrawnLight = light;
            }
        }

        // Its own faces rather than a Border's, so the light sits behind them (a Border's Render is sealed).
        var bar = new Rect(Bounds.Size);
        var shape = new RoundedRect(bar, Math.Min(CornerRadius.TopLeft, Math.Min(bar.Width, bar.Height) / 2));
        context.DrawRectangle(Background, null, shape);
        if (level > 0 && LitBackground is not null)
        {
            using (context.PushOpacity(level))
            {
                context.DrawRectangle(LitBackground, null, shape);
            }
        }
    }
}
