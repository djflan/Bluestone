using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering;
using Bluestone.Desktop.Theme;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// The Machined device card: a slate panel with a soft drop shadow, a 32 DIP header row lit from above, and a dark rim.
/// The selected card is lit (Lit Desk): an aqua rim with a wide soft halo, a pool of light on the desk under it, an
/// aqua-tinted header, and light falling from the header onto the face. Content sits on top; the card draws nothing over it.
/// </summary>
public class DeviceCardPanel : Decorator, ICustomHitTest
{
    public static readonly StyledProperty<bool> IsSelectedProperty = AvaloniaProperty.Register<DeviceCardPanel, bool>(nameof(IsSelected));

    public static readonly StyledProperty<double> HeaderHeightProperty = AvaloniaProperty.Register<DeviceCardPanel, double>(nameof(HeaderHeight), 32);

    /// <summary>Where the card sits on the desk under it; set false where the card is a plain panel (Out).</summary>
    public static readonly StyledProperty<bool> HasHeaderProperty = AvaloniaProperty.Register<DeviceCardPanel, bool>(nameof(HasHeader), true);

    /// <summary>The device could not load: the face takes a faint record-red cast.</summary>
    public static readonly StyledProperty<bool> IsUnavailableProperty = AvaloniaProperty.Register<DeviceCardPanel, bool>(nameof(IsUnavailable));

    private static readonly double Radius = Palette.Number("DevicePanel.CornerRadius");
    private static readonly double CardHalo = Palette.Number("DevicePanel.SelectionHaloAlpha");
    private static readonly double HaloReach = Palette.Number("DevicePanel.SelectionHaloReach");
    private static readonly double DeskPool = Palette.Number("DevicePanel.DeskPoolAlpha");
    private static readonly double PoolReach = Palette.Number("DevicePanel.DeskPoolReach");
    private static readonly double PoolTopReach = Palette.Number("DevicePanel.DeskPoolTopReach");
    private static readonly double PoolBottomReach = Palette.Number("DevicePanel.DeskPoolBottomReach");
    private static readonly double UnavailableTint = Palette.Number("DevicePanel.UnavailableTint");
    private static readonly double HeaderIdleLighten = Palette.Number("DevicePanel.HeaderIdleLighten");
    private static readonly double HeaderSelectedTopTint = Palette.Number("DevicePanel.HeaderSelectedTopTint");
    private static readonly double HeaderSelectedBottomTint = Palette.Number("DevicePanel.HeaderSelectedBottomTint");
    private static readonly double HeaderRuleAlpha = Palette.Number("DevicePanel.HeaderRuleAlpha");
    private static readonly double HeaderSelectedRuleAlpha = Palette.Number("DevicePanel.HeaderSelectedRuleAlpha");
    private static readonly double HeaderIdleRuleAlpha = Palette.Number("DevicePanel.HeaderIdleRuleAlpha");
    private static readonly double SelectedFaceLightAlpha = Palette.Number("DevicePanel.SelectedFaceLightAlpha");
    private static readonly double SelectedFaceLightHeight = Palette.Number("DevicePanel.SelectedFaceLightHeight");
    private static readonly double SheenHeight = Palette.Number("DevicePanel.SheenHeight");
    private static readonly double SelectedRimAlpha = Palette.Number("DevicePanel.SelectedRimAlpha");
    private static readonly double IdleRimAlpha = Palette.Number("DevicePanel.IdleRimAlpha");

    private static readonly BoxShadows Shadow = new(new BoxShadow
    {
        OffsetY = Palette.Number("DevicePanel.DropShadowY"),
        Blur = Palette.Number("DevicePanel.DropShadowBlur"),
        Color = ConsolePaint.Alpha(ConsolePaint.Black, Palette.Number("DevicePanel.DropShadowAlpha")),
    });
    private static readonly IImmutableBrush Pool = new RadialGradientBrush
    {
        Center = new RelativePoint(0.5, 0.9, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.5, 0.9, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.6, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.7, RelativeUnit.Relative),
        GradientStops = { new GradientStop(ConsolePaint.Alpha(Palette.Accent, DeskPool), 0), new GradientStop(ConsolePaint.Alpha(Palette.Accent, 0), 1) },
    }.ToImmutable();

    static DeviceCardPanel()
    {
        AffectsRender<DeviceCardPanel>(IsSelectedProperty, HeaderHeightProperty, HasHeaderProperty, IsUnavailableProperty);
        ClipToBoundsProperty.OverrideDefaultValue<DeviceCardPanel>(false);
    }

    /// <summary>The halo and the pool of light are drawn outside the card; only the card itself takes the pointer.</summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    public bool IsSelected { get => GetValue(IsSelectedProperty); set => SetValue(IsSelectedProperty, value); }

    public double HeaderHeight { get => GetValue(HeaderHeightProperty); set => SetValue(HeaderHeightProperty, value); }

    public bool HasHeader { get => GetValue(HasHeaderProperty); set => SetValue(HasHeaderProperty, value); }

    public bool IsUnavailable { get => GetValue(IsUnavailableProperty); set => SetValue(IsUnavailableProperty, value); }

    public override void Render(DrawingContext context)
    {
        var r = ConsolePaint.Snap(new Rect(Bounds.Size), this);
        if (r.Width < 4 || r.Height < 4)
        {
            return;
        }

        var selected = IsSelected;
        var rounded = new RoundedRect(r, Radius);
        if (selected)
        {
            // The pool stays on the desk either side: it reaches only as far as the gap, never over the neighbouring cards.
            context.FillRectangle(
                Pool,
                new Rect(r.X - PoolReach, r.Y - PoolTopReach,
                    r.Width + (2 * PoolReach), r.Height + PoolBottomReach));
            Glow.Halo(context, r, Radius, Palette.Accent, CardHalo, HaloReach);
        }

        context.DrawRectangle(
            ConsolePaint.Brush(IsUnavailable
                ? ConsolePaint.Mix(Palette.Panel, Palette.Record, UnavailableTint)
                : Palette.Panel),
            null,
            rounded,
            Shadow);
        using (context.PushClip(rounded))
        {
            if (HasHeader)
            {
                var header = new Rect(r.X, r.Y, r.Width, HeaderHeight);
                context.FillRectangle(
                    selected
                        ? ConsolePaint.Vertical(
                            ConsolePaint.Mix(Palette.PanelHeader, Palette.Accent, HeaderSelectedTopTint),
                            ConsolePaint.Mix(Palette.PanelHeader, Palette.Accent, HeaderSelectedBottomTint))
                        : ConsolePaint.Vertical(
                            ConsolePaint.Lighter(Palette.PanelHeader, HeaderIdleLighten),
                            Palette.PanelHeader),
                    header);
                ConsolePaint.Sheen(context, r, SheenHeight);
                ConsolePaint.HLine(context, ConsolePaint.Alpha(ConsolePaint.Black, HeaderRuleAlpha), r.X, r.Right, header.Bottom - 1, this);
                if (selected)
                {
                    // Light falling from the lit header onto the face.
                    context.FillRectangle(
                        ConsolePaint.Vertical(
                            ConsolePaint.Alpha(Palette.Accent, SelectedFaceLightAlpha),
                            ConsolePaint.Alpha(Palette.Accent, 0)),
                        new Rect(r.X, header.Bottom, r.Width, SelectedFaceLightHeight));
                }
            }
            else
            {
                ConsolePaint.Sheen(context, r, SheenHeight);
            }

            ConsolePaint.HLine(
                context,
                ConsolePaint.Alpha(ConsolePaint.White, selected ? HeaderSelectedRuleAlpha : HeaderIdleRuleAlpha),
                r.X,
                r.Right,
                r.Y,
                this);
        }

        ConsolePaint.OutlineInside(
            context,
            r,
            Radius,
            selected
                ? ConsolePaint.Alpha(Palette.Accent, SelectedRimAlpha)
                : ConsolePaint.Alpha(ConsolePaint.Black, IdleRimAlpha),
            this);
    }
}
