using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Bluestone.Audio;
using Bluestone.Desktop.Theme;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// A still sample of one family of LED indicators, drawn by the real controls in their own gradient: mixer strip meters,
/// device-chain seams (with their MIDI light), or gain LED scales. Display settings stages these so a gradient or color
/// change shows as the app will draw it.
/// </summary>
public sealed class IndicatorPreview : Panel
{
    public static readonly StyledProperty<MeterGradientTarget> FamilyProperty =
        AvaloniaProperty.Register<IndicatorPreview, MeterGradientTarget>(nameof(Family));

    /// <summary>How many indicators it shows side by side.</summary>
    public static readonly StyledProperty<int> CountProperty = AvaloniaProperty.Register<IndicatorPreview, int>(nameof(Count), 4);

    // Levels in dB (left, right, peak hold, clipped): a quiet-to-hot spread so most of a gradient shows, one strip clipping.
    private static readonly (double Left, double Right, double Hold, bool Clip)[] Levels =
        [(-5, -7, -2, false), (-14, -12, -9, false), (0.4, -0.8, 1.2, true), (-24, -26, -20, false)];

    private static readonly double[] Gains = [0, -6, 3, -18];

    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };

    static IndicatorPreview()
    {
        IsHitTestVisibleProperty.OverrideDefaultValue<IndicatorPreview>(false);
    }

    public IndicatorPreview()
    {
        Children.Add(_row);
        Build();
    }

    public MeterGradientTarget Family { get => GetValue(FamilyProperty); set => SetValue(FamilyProperty, value); }

    public int Count { get => GetValue(CountProperty); set => SetValue(CountProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FamilyProperty || change.Property == CountProperty)
        {
            Build();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LedColours.Changed += OnLedColoursChanged;
        OnLedColoursChanged(this, EventArgs.Empty);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LedColours.Changed -= OnLedColoursChanged;
        base.OnDetachedFromVisualTree(e);
    }

    // The mixer-family sample ladders are built here, unbound, so they follow Settings ▸ Display's 0 dB notch from here.
    private void OnLedColoursChanged(object? sender, EventArgs e)
    {
        foreach (var ladder in _row.Children.OfType<LedLadderMeter>())
        {
            ladder.ShowZeroDbNotch = LedColours.ShowZeroDbNotch;
        }
    }

    private void Build()
    {
        _row.Children.Clear();
        var count = Math.Clamp(Count, 1, Levels.Length);
        _row.Spacing = Family switch { MeterGradientTarget.Chain => 2, MeterGradientTarget.Gain => 8, _ => 4 };
        for (var i = 0; i < count; i++)
        {
            var (left, right, hold, clip) = Levels[i];
            _row.Children.Add(Family switch
            {
                MeterGradientTarget.Chain => new ChainSeamPreview(left, right, clip, notesHeld: i != 1),
                MeterGradientTarget.Gain => new GainLedGutter { Value = Gains[i] },
                _ => new LedLadderMeter
                {
                    Mode = MixerMeterMode.PeakRms,
                    LeftValue = left,
                    RightValue = right,
                    LeftPeakHold = hold,
                    RightPeakHold = hold - 1.5,

                    // The second meter's RMS sits above its falling peak, so the stage shows the peak marker.
                    LeftRmsValue = i == 1 ? left + 6 : left - 8,
                    RightRmsValue = i == 1 ? right + 6 : right - 8,
                    IsReady = true,
                    IsClipped = clip,
                    ShowZeroDbNotch = LedColours.ShowZeroDbNotch,
                    Width = 16,
                },
            });
        }
    }
}

/// <summary>
/// A device-chain seam as <see cref="ChainJunction"/> draws one, still: the narrow level ladder in the chain gradient and,
/// at its foot, the round MIDI LED (lit in the MIDI color, with its bloom, while notes are held), drawn by the junction's
/// own code and at its widths so the preview always matches the Device View.
/// </summary>
internal sealed class ChainSeamPreview : Control
{
    // No header band or routed tap here, so the ladder starts near the top of the preview.
    private const double LadderTop = 6;

    private readonly LedLadderMeter _ladder;
    private readonly bool _notesHeld;

    public ChainSeamPreview(double left, double right, bool clipped, bool notesHeld)
    {
        _notesHeld = notesHeld;
        _ladder = new LedLadderMeter
        {
            Mode = MixerMeterMode.PeakRms,
            MeterWidth = ChainJunction.LadderWidth,
            ColumnWidth = ChainJunction.LadderColumnWidth,
            RimWidth = ChainJunction.LadderRim,
            GradientTarget = MeterGradientTarget.Chain,
            LeftValue = left,
            RightValue = right,
            LeftPeakHold = left + 3,
            RightPeakHold = right + 3,
            IsReady = true,
            IsClipped = clipped,
        };
        VisualChildren.Add(_ladder);
        LogicalChildren.Add(_ladder);
        Width = ChainJunction.SeamWidth;
    }

    /// <summary>Whether this seam shows notes held (its MIDI LED lit); for tests.</summary>
    internal bool NotesHeld => _notesHeld;

    /// <summary>The ladder it shows; for tests.</summary>
    internal LedLadderMeter Ladder => _ladder;

    /// <summary>The MIDI LED's centre, at the junction's foot.</summary>
    internal Point LampCentre => new(Math.Round(Bounds.Width / 2), Math.Round(Bounds.Height - (ChainJunction.FootHeight / 2)));

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LedColours.Changed += OnMidiChanged;
        Glow.Changed += OnMidiChanged;
        OnMidiChanged(this, EventArgs.Empty);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LedColours.Changed -= OnMidiChanged;
        Glow.Changed -= OnMidiChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _ladder.Measure(Size.Infinity);
        return new Size(ChainJunction.SeamWidth, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _ladder.Arrange(new Rect(Math.Round((finalSize.Width - ChainJunction.LadderWidth) / 2), LadderTop - ConsoleRail.MeterInset, ChainJunction.LadderWidth,
            Math.Max(0, finalSize.Height - LadderTop - ChainJunction.FootHeight + (2 * ConsoleRail.MeterInset))));
        return finalSize;
    }

    public override void Render(DrawingContext context) =>
        ChainJunction.DrawMidiLamp(context, LampCentre, _notesHeld ? LedLevels.Steps : 0, canCarryNotes: true, new Rect(Bounds.Size));

    private void OnMidiChanged(object? sender, EventArgs e)
    {
        _ladder.ShowZeroDbNotch = LedColours.ShowZeroDbNotch;
        InvalidateVisual();
    }
}
