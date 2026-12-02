using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Metadata;
using Bluestone.Desktop.Theme;
using SkiaSharp;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// A glyph lamp for styled keys and lamps that cannot draw their own fade (the transport's glyph toggles, input activity
/// lamps, and icon-only command/toggle buttons). With two children, the first is its dark face and the second its lit
/// twin. With one child, the glyph itself dims to <see cref="UnlitOpacity"/> while off, or blends between the configured
/// idle and lit glyph colors. In either form, the light fades out over <see cref="FadeDuration"/> on
/// <see cref="LedMotion"/>'s clock (<see cref="LedLevels"/>), as a
/// <see cref="SquareKey"/> does. Going lit is instant. With Settings ▸ Display ▸ LED fade off or under Reduce motion,
/// going dark is instant too. Opacity changes only on a level step, so a fade sets it at most
/// <see cref="LedLevels.Steps"/> times.
/// Given an <see cref="AutomationProperties.NameProperty"/>, a lamp is a screen-reader element of its own whose item status
/// is "Active" while lit and "Idle" otherwise; unnamed (a key's face) it stays out of the tree, under its key.
/// </summary>
public sealed class LedFade : Control, ILedAnimator
{
    /// <summary>Whether the lit child shows.</summary>
    public static readonly StyledProperty<bool> IsLitProperty = AvaloniaProperty.Register<LedFade, bool>(nameof(IsLit));

    /// <summary>How long the lit child takes to fade out: a key's by default (<see cref="SquareKey.FadeMs"/>); a lamp takes Motion.LampRelease.</summary>
    public static readonly StyledProperty<TimeSpan> FadeDurationProperty =
        AvaloniaProperty.Register<LedFade, TimeSpan>(nameof(FadeDuration), TimeSpan.FromMilliseconds(SquareKey.FadeMs));

    /// <summary>
    /// The colour of the light the lit child throws, as a physical LED's (<see cref="LedLight"/>): a spill and bloom
    /// around it that fades with it. Transparent (the default) throws none.
    /// </summary>
    public static readonly StyledProperty<Color> LightColorProperty =
        AvaloniaProperty.Register<LedFade, Color>(nameof(LightColor), Colors.Transparent);

    /// <summary>How bright that light is: 1 a lit LED's; a line glyph lights less of its lens, so it takes less.</summary>
    public static readonly StyledProperty<double> LightIntensityProperty =
        AvaloniaProperty.Register<LedFade, double>(nameof(LightIntensity), 1);

    /// <summary>The opacity of the unlit glyph; a two-glyph lamp fades its lit face over this one.</summary>
    public static readonly StyledProperty<double> UnlitOpacityProperty =
        AvaloniaProperty.Register<LedFade, double>(nameof(UnlitOpacity), 1);

    /// <summary>Optional idle and lit colors for a single tool glyph, blended on the LED clock.</summary>
    public static readonly StyledProperty<Color?> GlyphIdleColorProperty =
        AvaloniaProperty.Register<LedFade, Color?>(nameof(GlyphIdleColor));

    public static readonly StyledProperty<Color?> GlyphLitColorProperty =
        AvaloniaProperty.Register<LedFade, Color?>(nameof(GlyphLitColor));

    /// <summary>The current tool-glyph brush. Two-child lamps keep their idle face at the idle color.</summary>
    public static readonly DirectProperty<LedFade, IBrush?> GlyphBrushProperty =
        AvaloniaProperty.RegisterDirect<LedFade, IBrush?>(nameof(GlyphBrush), owner => owner.GlyphBrush);

    private readonly LedLevels _lamp;
    private IBrush[]? _glyphBrushes;
    private IBrush? _glyphBrush;
    private int _shownStep = -1;
    private LedSprite? _light;
    private (int, Color, double, Size)? _lightKey;
    private bool _shownTarget;

    public LedFade()
    {
        _lamp = new LedLevels(this, SquareKey.FadeMs, count: 1);
        // Its own children rather than a Panel's, so it can draw the light behind them (a Panel's Render is sealed).
        Children.CollectionChanged += OnChildrenChanged;
        AutomationProperties.SetItemStatus(this, "Idle");
        // After the lamp's own handler, which settles it on leaving the window.
        DetachedFromVisualTree += (_, _) => Sync();
    }

    /// <summary>One dimmable glyph, or the dark face followed by its lit twin.</summary>
    [Content]
    public Avalonia.Controls.Controls Children { get; } = [];

    public bool IsLit { get => GetValue(IsLitProperty); set => SetValue(IsLitProperty, value); }

    public TimeSpan FadeDuration { get => GetValue(FadeDurationProperty); set => SetValue(FadeDurationProperty, value); }

    public Color LightColor { get => GetValue(LightColorProperty); set => SetValue(LightColorProperty, value); }

    public double LightIntensity { get => GetValue(LightIntensityProperty); set => SetValue(LightIntensityProperty, value); }

    public double UnlitOpacity { get => GetValue(UnlitOpacityProperty); set => SetValue(UnlitOpacityProperty, value); }

    public Color? GlyphIdleColor { get => GetValue(GlyphIdleColorProperty); set => SetValue(GlyphIdleColorProperty, value); }

    public Color? GlyphLitColor { get => GetValue(GlyphLitColorProperty); set => SetValue(GlyphLitColorProperty, value); }

    public IBrush? GlyphBrush => _glyphBrush;

    /// <summary>How lit the lit child is (for tests).</summary>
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

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = default(Size);
        foreach (var child in Children)
        {
            child.Measure(availableSize);
            size = new Size(Math.Max(size.Width, child.DesiredSize.Width), Math.Max(size.Height, child.DesiredSize.Height));
        }

        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (var child in Children)
        {
            child.Arrange(new Rect(finalSize));
        }

        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        DrawnLight = null;
        var step = _lamp.Step(0);
        if (step <= 0 || LightColor.A == 0 || Children.Count == 0)
        {
            return;
        }

        // Behind the lit glyph, in its own shape: a backlit legend's light, not a disc.
        var glyph = Children.Count == 1 ? Children[0] : Children[1];
        if (Light(glyph) is not { } light)
        {
            return;
        }

        using (context.PushOpacity(step / (double)LedLevels.Steps))
        {
            light.Draw(context, glyph.Bounds);
        }

        DrawnLight = light;
    }

    // The lit glyph's light, baked from its pixels the first time it shows fully lit, and again only when the glow setting,
    // the colour, the intensity, or its size changes.
    private LedSprite? Light(Control glyph)
    {
        var key = (Glow.Version, LightColor, LightIntensity, glyph.Bounds.Size);
        if (_lightKey == key)
        {
            return _light;
        }

        if (!Glow.IsOn)
        {
            (_light, _lightKey) = (null, key);
            return null;
        }

        if (!glyph.IsVisible || glyph.Opacity < 1 || glyph.Bounds.Width < 1 || glyph.Bounds.Height < 1)
        {
            // Mid-fade, or not laid out: keep the last light until the glyph shows whole again.
            return _light;
        }

        var scale = LedLight.Scale;
        var pixels = new PixelSize((int)Math.Ceiling(glyph.Bounds.Width * scale), (int)Math.Ceiling(glyph.Bounds.Height * scale));
        using var target = new RenderTargetBitmap(pixels, new Vector(96 * scale, 96 * scale));
        target.Render(glyph);
        var info = new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var mask = new SKBitmap(info);
        target.CopyPixels(new PixelRect(pixels), mask.GetPixels(), mask.ByteCount, mask.RowBytes);
        using var image = SKImage.FromBitmap(mask);
        (_light, _lightKey) = (LedLight.BakeShape(LightColor, image, glyph.Bounds.Size, LightIntensity), key);
        return _light;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LightColorProperty || change.Property == LightIntensityProperty)
        {
            InvalidateVisual();
        }
        else if (change.Property == FadeDurationProperty)
        {
            _lamp.FadeMs = FadeDuration.TotalMilliseconds;
        }
        else if (change.Property == IsLitProperty)
        {
            AutomationProperties.SetItemStatus(this, IsLit ? "Active" : "Idle");
            _lamp.Set(0, IsLit, LedMotion.Now);
            if (_lamp.IsRunning)
            {
                // The lamp runs on the clock itself; this rides along to show each step it reaches.
                LedMotion.Start(this, this);
            }

            Sync();
        }
        else if (change.Property == UnlitOpacityProperty)
        {
            _shownStep = -1;
            Sync();
        }
        else if (change.Property == GlyphIdleColorProperty || change.Property == GlyphLitColorProperty)
        {
            PrepareGlyphBrushes();
            _shownStep = -1;
            Sync();
        }
    }

    private void PrepareGlyphBrushes()
    {
        if (GlyphIdleColor is not { } idle || GlyphLitColor is not { } lit)
        {
            _glyphBrushes = null;
            SetAndRaise(GlyphBrushProperty, ref _glyphBrush, null);
            return;
        }

        // Prebuild the same discrete levels as LedLevels, so clock ticks don't allocate brushes.
        _glyphBrushes = new IBrush[LedLevels.Steps + 1];
        for (var step = 0; step <= LedLevels.Steps; step++)
        {
            byte Mix(byte from, byte to) => (byte)(from + ((to - from) * step / LedLevels.Steps));
            _glyphBrushes[step] = new SolidColorBrush(Color.FromArgb(
                Mix(idle.A, lit.A), Mix(idle.R, lit.R), Mix(idle.G, lit.G), Mix(idle.B, lit.B)));
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new LampPeer(this);

    private void OnChildrenChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems is { } gone)
        {
            foreach (Control child in gone)
            {
                LogicalChildren.Remove(child);
                VisualChildren.Remove(child);
            }
        }

        if (e.NewItems is { } added)
        {
            var at = e.NewStartingIndex;
            foreach (Control child in added)
            {
                LogicalChildren.Insert(Math.Min(at, LogicalChildren.Count), child);
                VisualChildren.Insert(Math.Min(at, VisualChildren.Count), child);
                at++;
            }
        }

        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            LogicalChildren.Clear();
            VisualChildren.Clear();
        }

        InvalidateMeasure();
        _shownStep = -1;
        Sync();
    }

    bool ILedAnimator.Advance(TopLevel top, double now)
    {
        // Advancing twice at one time is harmless: a level depends only on the time.
        var moving = _lamp.Advance(top, now);
        Sync();
        return moving;
    }

    private void Sync()
    {
        var step = _lamp.Step(0);
        var target = _lamp.Target(0);
        if (step == _shownStep && target == _shownTarget)
        {
            return;
        }

        if (step != _shownStep && LightColor.A != 0)
        {
            InvalidateVisual();
        }

        _shownStep = step;
        _shownTarget = target;
        if (_glyphBrushes is { } brushes)
        {
            SetAndRaise(GlyphBrushProperty, ref _glyphBrush, brushes[Children.Count == 1 ? step : 0]);
        }

        if (Children.Count == 1)
        {
            // A single-glyph lamp keeps its legend visible in both states. Color and opacity follow the same LED step.
            Children[0].IsVisible = true;
            Children[0].Opacity = UnlitOpacity + ((1 - UnlitOpacity) * step / LedLevels.Steps);
            return;
        }

        if (Children.Count > 0)
        {
            Children[0].IsVisible = !target;
            Children[0].Opacity = UnlitOpacity;
        }

        if (Children.Count > 1)
        {
            var lit = Children[1];
            lit.Opacity = step / (double)LedLevels.Steps;
            lit.IsVisible = step > 0;
            // While it fades over the dark face, the lit copy is decoration: screen readers find only the dark one.
            lit.SetValue(AutomationProperties.AccessibilityViewProperty, target ? AccessibilityView.Content : AccessibilityView.Raw);
        }
    }

    private sealed class LampPeer(LedFade owner) : ControlAutomationPeer(owner)
    {
        private bool IsNamed => !string.IsNullOrEmpty(AutomationProperties.GetName(owner));

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        protected override bool IsContentElementCore() => IsNamed;

        protected override bool IsControlElementCore() => IsNamed;
    }
}
