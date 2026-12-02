using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Bluestone.Audio;
using Bluestone.Desktop.Theme;
using Bluestone.Presentation;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// The Out card's body: what leaves the chain, as a wide stereo <see cref="LedLadderMeter"/> with its dB scale beside it
/// and the held peak in a recessed well under both. It follows a <see cref="JunctionSignal"/>'s levels and redraws only
/// when they change. A lit clip lamp clears with a click on the ladder (Alt-click, or the context menu, clears every clip
/// in the chain), as on the seams.
/// </summary>
public sealed class ChainOutMeter : Control
{
    public static readonly StyledProperty<JunctionSignal?> SignalProperty = AvaloniaProperty.Register<ChainOutMeter, JunctionSignal?>(nameof(Signal));

    /// <summary>What the ladder shows (Settings ▸ Display): the average level with the peak held, or the peak alone.</summary>
    public static readonly StyledProperty<JunctionLevelStyle> LevelStyleProperty = AvaloniaProperty.Register<ChainOutMeter, JunctionLevelStyle>(nameof(LevelStyle), JunctionLevelStyle.Peak);

    /// <summary>Clears every clip lamp in the chain: Alt-click on a lit ladder, or the context menu.</summary>
    public static readonly StyledProperty<ICommand?> ClearAllClipsCommandProperty = AvaloniaProperty.Register<ChainOutMeter, ICommand?>(nameof(ClearAllClipsCommand));

    private const double LadderWidth = 22;
    private const double WellHeight = 22;
    private const double WellGap = 10;

    private readonly LedLadderMeter _ladder = new() { Mode = MixerMeterMode.PeakRms, MeterWidth = LadderWidth, ColumnWidth = 7, GradientTarget = MeterGradientTarget.Chain, IsHitTestVisible = false };
    private readonly ConsoleScale _scale = new() { Mode = MixerMeterMode.PeakRms, IsHitTestVisible = false };
    private readonly EventHandler _updated;
    private JunctionSignal? _subscribed;
    private FormattedText? _readout;
    private string _readoutText = string.Empty;
    private long _readoutTenths = long.MaxValue;
    private Cursor? _hand;
    private bool _overClip;

    static ChainOutMeter() => AffectsRender<ChainOutMeter>(SignalProperty);

    public ChainOutMeter()
    {
        _updated = (_, _) => OnFrame();
        foreach (var child in new Control[] { _ladder, _scale })
        {
            LogicalChildren.Add(child);
            VisualChildren.Add(child);
        }

        var clear = new MenuItem { Header = "Clear Clip" };
        clear.Click += (_, _) => ClearClip();
        var clearAll = new MenuItem { Header = ClipLamp.ClearAllHeader };
        clearAll.Click += (_, _) => ClearAllClips();
        ContextMenu = new ContextMenu { Items = { clear, clearAll } };
        ContextMenu.Opening += (_, _) =>
        {
            clear.IsEnabled = Signal?.Levels.Clipped == true;
            clearAll.IsVisible = ClearAllClipsCommand is not null;
            clearAll.IsEnabled = ClearAllClipsCommand?.CanExecute(null) == true;
        };
    }

    public JunctionSignal? Signal { get => GetValue(SignalProperty); set => SetValue(SignalProperty, value); }

    public JunctionLevelStyle LevelStyle { get => GetValue(LevelStyleProperty); set => SetValue(LevelStyleProperty, value); }

    public ICommand? ClearAllClipsCommand { get => GetValue(ClearAllClipsCommandProperty); set => SetValue(ClearAllClipsCommandProperty, value); }

    /// <summary>Clears this meter's latched clip; true if there was one.</summary>
    internal bool ClearClip()
    {
        if (Signal is not { } signal || !signal.Levels.Clipped)
        {
            return false;
        }

        signal.Levels.ResetClip();
        OnFrame();
        return true;
    }

    /// <summary>Clears every clip in the chain through <see cref="ClearAllClipsCommand"/>; true if it ran.</summary>
    internal bool ClearAllClips()
    {
        if (ClearAllClipsCommand?.CanExecute(null) != true)
        {
            return false;
        }

        ClearAllClipsCommand.Execute(null);
        OnFrame();
        return true;
    }

    // The ladder (and a little round it) is the clip target, only while the lamp is lit.
    private bool IsOverClip(Point point) =>
        Signal?.Levels.Clipped == true && new Rect(0, 0, LadderWidth, Math.Max(0, Bounds.Height - WellHeight - WellGap)).Inflate(3).Contains(point);

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        UpdateHover(IsOverClip(e.GetPosition(this)));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        UpdateHover(false);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || !IsOverClip(e.GetPosition(this)))
        {
            return;
        }

        if (!ClipLamp.IsClearAll(e.KeyModifiers) || !ClearAllClips())
        {
            ClearClip();
        }

        UpdateHover(false);
        e.Handled = true;
    }

    private void UpdateHover(bool overClip)
    {
        if (overClip == _overClip)
        {
            return;
        }

        _overClip = overClip;
        Cursor = overClip ? _hand ??= new Cursor(StandardCursorType.Hand) : Cursor.Default;
        ToolTip.SetTip(this, overClip && Signal is { } signal ? ClipLamp.Tip(Math.Max(signal.Levels.HoldLeft, signal.Levels.HoldRight)) : null);
    }

    /// <summary>The held peak shown in the well, in dBFS ("−∞" while silent).</summary>
    internal string ReadoutText => _readoutText;

    internal LedLadderMeter Ladder => _ladder;

    protected override Size MeasureOverride(Size availableSize)
    {
        _ladder.Measure(Size.Infinity);
        _scale.Measure(Size.Infinity);
        return new Size(LadderWidth + 30, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var height = Math.Max(0, finalSize.Height - WellHeight - WellGap);
        _ladder.Arrange(new Rect(0, 0, LadderWidth, height));
        _scale.Arrange(new Rect(LadderWidth, 0, Math.Max(0, finalSize.Width - LadderWidth), height));
        return finalSize;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SignalProperty)
        {
            Subscribe(VisualRoot is not null ? Signal : null);
            OnFrame();
        }
        else if (change.Property == LevelStyleProperty)
        {
            OnFrame();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LedColours.Changed += OnLedColoursChanged;
        OnLedColoursChanged(this, EventArgs.Empty);
        Subscribe(Signal);
        OnFrame();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Subscribe(null);
        LedColours.Changed -= OnLedColoursChanged;
        base.OnDetachedFromVisualTree(e);
    }

    // The ladder carries no binding of its own, so it follows Settings ▸ Display's 0 dB notch from here.
    private void OnLedColoursChanged(object? sender, EventArgs e) => _ladder.ShowZeroDbNotch = LedColours.ShowZeroDbNotch;

    public override void Render(DrawingContext context)
    {
        var well = new Rect(0, Bounds.Height - WellHeight, Bounds.Width, WellHeight);
        ConsolePaint.Well(context, well, 3, this);
        _readout ??= new FormattedText(_readoutText, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, ConsolePaint.Typeface("Font.Mono", FontWeight.SemiBold), 10, ConsolePaint.Brush(Palette.Text));
        context.DrawText(_readout, new Point(well.X + Math.Round((well.Width - _readout.Width) / 2), well.Y + Math.Round((well.Height - _readout.Height) / 2)));
    }

    private void OnFrame()
    {
        var levels = Signal is { CanCarryAudio: true } signal ? signal.Levels : null;
        var ready = levels is { IsActive: true };
        _ladder.IsReady = ready;
        if (ready)
        {
            LadderLevels.Show(_ladder, levels!, LevelStyle);
        }

        _ladder.IsClipped = levels?.Clipped == true;
        var hold = ready ? Math.Max(levels!.HoldLeft, levels.HoldRight) : double.NegativeInfinity;
        // The readout changes only in tenths of a dB, so it is formatted (and allocated) only when they change; long.MinValue is −∞.
        var silent = hold <= MeterLevels.FloorDecibels || double.IsNaN(hold);
        var tenths = silent ? long.MinValue : (long)Math.Round(hold * 10, MidpointRounding.AwayFromZero);
        if (tenths != _readoutTenths)
        {
            _readoutTenths = tenths;
            _readoutText = silent
                ? "−∞"
                : (tenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture).Replace("-", "−", StringComparison.Ordinal);
            _readout = null;
            InvalidateVisual();
        }
    }

    private void Subscribe(JunctionSignal? signal)
    {
        if (ReferenceEquals(signal, _subscribed))
        {
            return;
        }

        if (_subscribed is { } old)
        {
            old.Levels.Updated -= _updated;
        }

        _subscribed = signal;
        if (signal is not null)
        {
            signal.Levels.Updated += _updated;
        }
    }
}
