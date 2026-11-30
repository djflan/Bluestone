using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Bluestone.Audio;
using Bluestone.Desktop.Theme;
using Bluestone.Presentation;

namespace Bluestone.Desktop.Controls;

/// <summary>
/// The junction between two devices (ADR 0037, "Pip Foot"): the signal there as a narrow stereo <see cref="LedLadderMeter"/>
/// in its dark well down most of the seam, and one round MIDI LED at the foot, lit in the MIDI colour with a soft bloom
/// (kept inside the seam) while notes are held, dark when idle, and an empty lens in a muted ring where notes cannot pass.
/// The LED is always drawn. Hovered, or focused from the keyboard, a + over the ladder's lower end aims the Browser at
/// this gap (Enter, Space or the menu do too); a point also routed elsewhere shows an aqua tap on the cards' header
/// midline, which opens its connections. The lamp follows the notes
/// (on at once, fading out over <see cref="LampRelease"/> on <see cref="LedMotion"/>); the seam and its meter redraw only
/// when what they show changes.
/// </summary>
public sealed class ChainJunction : Control, ICustomHitTest
{
    public static readonly StyledProperty<JunctionSignal?> SignalProperty = AvaloniaProperty.Register<ChainJunction, JunctionSignal?>(nameof(Signal));

    /// <summary>The device after this point is bypassed: the seam is drawn quieter.</summary>
    public static readonly StyledProperty<bool> IsQuietProperty = AvaloniaProperty.Register<ChainJunction, bool>(nameof(IsQuiet));

    public static readonly StyledProperty<ICommand?> InsertCommandProperty = AvaloniaProperty.Register<ChainJunction, ICommand?>(nameof(InsertCommand));

    public static readonly StyledProperty<ICommand?> RouteCommandProperty = AvaloniaProperty.Register<ChainJunction, ICommand?>(nameof(RouteCommand));

    /// <summary>Clears every clip lamp in the chain: Alt-click on a lit ladder, Alt+Delete, or the context menu.</summary>
    public static readonly StyledProperty<ICommand?> ClearAllClipsCommandProperty = AvaloniaProperty.Register<ChainJunction, ICommand?>(nameof(ClearAllClipsCommand));

    /// <summary>Why Route from Here does not apply here, shown on its greyed menu item; null when it applies or has no reason.</summary>
    public static readonly StyledProperty<string?> RouteUnavailableReasonProperty = AvaloniaProperty.Register<ChainJunction, string?>(nameof(RouteUnavailableReason));

    /// <summary>Why a Master chain's seams cannot start a connection (the Connections inspector has no Master scope yet).</summary>
    public const string MasterRouteReason = "Connections can't start in the Master chain yet. Route from a track's or rack's chain instead.";

    /// <summary>The reason for a view showing the Master's chain (true), or none.</summary>
    public static IValueConverter MasterRouteReasonOf { get; } = new FuncValueConverter<bool, string?>(master => master ? MasterRouteReason : null);

    /// <summary>
    /// A caption on the cards' header midline above the ladder, drawn only while <see cref="ShowCaptions"/> is on and no
    /// routed tap is there. No product view sets one, so the Device View currently shows none.
    /// </summary>
    public static readonly StyledProperty<string?> CaptionProperty = AvaloniaProperty.Register<ChainJunction, string?>(nameof(Caption));

    /// <summary>A bare gap (before the Out card): no MIDI LED, caption or ladder, only the insertion + and the routed tap.</summary>
    public static readonly StyledProperty<bool> IsCompactProperty = AvaloniaProperty.Register<ChainJunction, bool>(nameof(IsCompact));

    public static readonly StyledProperty<TimeSpan> LampReleaseProperty = AvaloniaProperty.Register<ChainJunction, TimeSpan>(nameof(LampRelease), TimeSpan.FromMilliseconds(140));

    /// <summary>What the ladder shows (Settings ▸ Display): the average level with the peak held, or the peak alone.</summary>
    public static readonly StyledProperty<JunctionLevelStyle> LevelStyleProperty = AvaloniaProperty.Register<ChainJunction, JunctionLevelStyle>(nameof(LevelStyle), JunctionLevelStyle.Peak);

    /// <summary>
    /// Whether a painted <see cref="Caption"/> is drawn above the ladder. The MIDI LED has no caption; its tooltip
    /// and screen-reader text name MIDI, as they name everything that passes.
    /// </summary>
    public static readonly StyledProperty<bool> ShowCaptionsProperty = AvaloniaProperty.Register<ChainJunction, bool>(nameof(ShowCaptions), true);

    /// <summary>The captions' size; the theme sets it from the type ramp.</summary>
    public static readonly StyledProperty<double> CaptionFontSizeProperty = AvaloniaProperty.Register<ChainJunction, double>(nameof(CaptionFontSize), 10);

    /// <summary>The caption's color; the theme sets it.</summary>
    public static readonly StyledProperty<IBrush?> CaptionForegroundProperty = AvaloniaProperty.Register<ChainJunction, IBrush?>(nameof(CaptionForeground));

    /// <summary>The ladder's well starts here, about 2 DIP under the cards' header divider.</summary>
    internal const double LadderTop = 26;

    /// <summary>The routed tap's centre: level with the cards' header midline, in the band above the well.</summary>
    internal const double RoutedCentreY = 12;

    /// <summary>The ladder's well: two 3-wide columns a pixel apart inside its 1.5 rim (1.5 + 3 + 1 + 3 + 1.5).</summary>
    internal const double LadderWidth = 10;

    internal const double LadderColumnWidth = 3;

    internal const double LadderRim = 1.5;

    /// <summary>The foot under the well; the MIDI LED is centred in it, level with the cards' footer row (bottom − 10).</summary>
    internal const double FootHeight = 20;

    /// <summary>The MIDI LED's lens diameter; its socket is <see cref="SocketSize"/>.</summary>
    internal const double LampSize = 7;

    internal const double SocketSize = 8;

    /// <summary>The inner ring of a lamp where notes cannot pass: TextMuted at this alpha, the lens empty.</summary>
    internal const double NoNotesRingAlpha = 0.5;

    /// <summary>The + disc's diameter and its pointer target (24 × 24, centred on it).</summary>
    internal const double PlusSize = 14;

    internal const double PlusTarget = 24;

    /// <summary>How far above the well's bottom the + is centred: over the lower end of the ladder, clear of the LED.</summary>
    internal const double PlusLift = 12;

    /// <summary>The seam's natural width (the theme's DevicePanel.Gap) and the bare last gap's.</summary>
    internal const double SeamWidth = 18;
    internal const double CompactWidth = 16;

    private const double RoutedSize = 7;

    private readonly LedLadderMeter _ladder = new() { Mode = MixerMeterMode.PeakRms, MeterWidth = LadderWidth, ColumnWidth = LadderColumnWidth, RimWidth = LadderRim, GradientTarget = MeterGradientTarget.Chain, IsHitTestVisible = false };
    private readonly PlusLayer _plusLayer;
    private readonly EventHandler _updated;
    private readonly PropertyChangedEventHandler _changed;
    private JunctionSignal? _subscribed;
    private readonly LedLevels _midi;
    private (bool, double, double, double, double, double, double, bool, bool) _described;
    private FormattedText? _caption;
    private Cursor? _hand;
    private bool _hovered;
    private bool _keyboardFocus;
    private Part _over;

    static ChainJunction()
    {
        AffectsRender<ChainJunction>(SignalProperty, IsQuietProperty, InsertCommandProperty, CaptionProperty, IsCompactProperty, ShowCaptionsProperty,
            CaptionFontSizeProperty, CaptionForegroundProperty);
        AffectsMeasure<ChainJunction>(IsCompactProperty);
        FocusableProperty.OverrideDefaultValue<ChainJunction>(false);
        ClipToBoundsProperty.OverrideDefaultValue<ChainJunction>(false);
    }

    public ChainJunction()
    {
        _updated = (_, _) => OnFrame();
        _midi = new LedLevels(this, LampRelease.TotalMilliseconds, count: 1);
        _changed = (_, e) =>
        {
            if (e.PropertyName is nameof(JunctionSignal.Label) or nameof(JunctionSignal.CanCarryNotes) or nameof(JunctionSignal.CanCarryAudio)
                or nameof(JunctionSignal.Routes) or nameof(JunctionSignal.IsInsertionPoint) or nameof(JunctionSignal.NotesHeld))
            {
                UpdateName();
                OnFrame();
                InvalidateVisual();
            }
        };
        LogicalChildren.Add(_ladder);
        VisualChildren.Add(_ladder);

        // The + floats over the ladder, so it is drawn by a layer above it rather than under it in Render.
        _plusLayer = new PlusLayer(this) { IsHitTestVisible = false };
        VisualChildren.Add(_plusLayer);
        var insert = new MenuItem { Header = "Insert Device Here" };
        insert.Click += (_, _) => Run(InsertCommand);
        var route = new MenuItem { Header = "Route from Here…" };
        ToolTip.SetShowOnDisabled(route, true);
        route.Click += (_, _) => Run(RouteCommand);
        var clear = new MenuItem { Header = "Clear Clip", InputGesture = new KeyGesture(Key.Delete) };
        clear.Click += (_, _) => ClearClip();
        var clearAll = new MenuItem { Header = ClipLamp.ClearAllHeader, InputGesture = ClipLamp.ClearAllGesture };
        clearAll.Click += (_, _) => ClearAllClips();
        ContextMenu = new ContextMenu { Items = { insert, route, new Separator(), clear, clearAll } };
        ContextMenu.Opening += (_, _) =>
        {
            insert.IsEnabled = InsertCommand?.CanExecute(Signal) == true;
            route.IsEnabled = RouteCommand?.CanExecute(Signal) == true;
            ToolTip.SetTip(route, route.IsEnabled ? null : RouteUnavailableReason);
            clear.IsEnabled = Signal?.Levels.Clipped == true;
            clearAll.IsVisible = ClearAllClipsCommand is not null;
            clearAll.IsEnabled = ClearAllClipsCommand?.CanExecute(null) == true;
        };
    }

    private enum Part
    {
        None,
        Plus,
        Routed,
        Clip,
    }

    public JunctionSignal? Signal { get => GetValue(SignalProperty); set => SetValue(SignalProperty, value); }

    public bool IsQuiet { get => GetValue(IsQuietProperty); set => SetValue(IsQuietProperty, value); }

    public ICommand? InsertCommand { get => GetValue(InsertCommandProperty); set => SetValue(InsertCommandProperty, value); }

    public ICommand? RouteCommand { get => GetValue(RouteCommandProperty); set => SetValue(RouteCommandProperty, value); }

    public string? RouteUnavailableReason { get => GetValue(RouteUnavailableReasonProperty); set => SetValue(RouteUnavailableReasonProperty, value); }

    public ICommand? ClearAllClipsCommand { get => GetValue(ClearAllClipsCommandProperty); set => SetValue(ClearAllClipsCommandProperty, value); }

    public string? Caption { get => GetValue(CaptionProperty); set => SetValue(CaptionProperty, value); }

    public bool IsCompact { get => GetValue(IsCompactProperty); set => SetValue(IsCompactProperty, value); }

    public TimeSpan LampRelease { get => GetValue(LampReleaseProperty); set => SetValue(LampReleaseProperty, value); }

    public JunctionLevelStyle LevelStyle { get => GetValue(LevelStyleProperty); set => SetValue(LevelStyleProperty, value); }

    public bool ShowCaptions { get => GetValue(ShowCaptionsProperty); set => SetValue(ShowCaptionsProperty, value); }

    public double CaptionFontSize { get => GetValue(CaptionFontSizeProperty); set => SetValue(CaptionFontSizeProperty, value); }

    public IBrush? CaptionForeground { get => GetValue(CaptionForegroundProperty); set => SetValue(CaptionForegroundProperty, value); }

    /// <summary>The <see cref="Caption"/> as last drawn (null until drawn, or while hidden or empty); for tests.</summary>
    internal FormattedText? DrawnCaption { get; private set; }

    /// <summary>Where the MIDI LED was last drawn (null until drawn, or on a bare gap); for tests.</summary>
    internal Point? DrawnLamp { get; private set; }

    /// <summary>The ladder showing the signal here.</summary>
    internal LedLadderMeter Ladder => _ladder;

    /// <summary>How lit the MIDI LED is now: 1 while notes are held, falling to 0 over <see cref="LampRelease"/>.</summary>
    internal double LampGlow => _midi.Level(0);

    /// <summary>Where the + is (drawn only while hovered or focused) and where the routed tap is, in the seam's coordinates.</summary>
    internal (Rect Plus, Rect Routed) Targets => (PlusRect, RoutedRect);

    /// <summary>The MIDI LED's centre: the foot's middle, level with the cards' footer row.</summary>
    internal Point LampCentre => new(Center, Math.Round(Bounds.Height - (FootHeight / 2)));

    /// <summary>
    /// Whether the + shows: while hovered, or focused from the keyboard (focus-visible). A click's focus does not hold it,
    /// so it never sticks after the pointer leaves.
    /// </summary>
    internal bool ShowsPlus => InsertCommand is not null && Signal is not null && (_hovered || (_keyboardFocus && IsFocused));

    /// <summary>What the seam carries now, in words, for its tooltip and screen readers.</summary>
    internal string Describe() => Signal is not { } signal ? string.Empty
        : SignalDescription.Describe(signal.Label, signal.CanCarryNotes, signal.NotesHeld, signal.CanCarryAudio, signal.Levels, signal.IsRouted ? signal.Routes : null)
            + (signal.CanCarryAudio && signal.Levels.Clipped ? "; clip latched (Delete clears it; Alt+Delete clears every clip in the chain)" : string.Empty);

    /// <summary>Clears a latched clip; true if there was one.</summary>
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

    private double Center => Math.Round(Bounds.Width / 2);

    private Rect LadderRect => new(Center - (LadderWidth / 2), LadderTop, LadderWidth, Math.Max(0, Bounds.Height - LadderTop - FootHeight));

    // Over the ladder's lower end on a seam; on the bare last gap, on the foot row where the seams' LEDs sit.
    private Rect PlusRect => IsCompact
        ? new(Center - (PlusSize / 2), LampCentre.Y - (PlusSize / 2), PlusSize, PlusSize)
        : new(Center - (PlusSize / 2), Math.Round(LadderRect.Bottom - PlusLift - (PlusSize / 2)), PlusSize, PlusSize);

    // On the cards' header midline, in the band above the well; it reserves no room of its own.
    private Rect RoutedRect => new(Center - (RoutedSize / 2), RoutedCentreY - (RoutedSize / 2), RoutedSize, RoutedSize);

    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    protected override AutomationPeer OnCreateAutomationPeer() => new JunctionPeer(this);

    protected override Size MeasureOverride(Size availableSize)
    {
        _ladder.Measure(Size.Infinity);
        _plusLayer.Measure(Size.Infinity);
        return new Size(IsCompact ? CompactWidth : SeamWidth, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // The meter insets its well by MeterInset top and bottom; give it that much more so the well fills the ladder span.
        var ladder = new Rect(Math.Round((finalSize.Width - LadderWidth) / 2), LadderTop - ConsoleRail.MeterInset, LadderWidth,
            Math.Max(0, finalSize.Height - LadderTop - FootHeight + (2 * ConsoleRail.MeterInset)));
        _ladder.Arrange(ladder);
        _plusLayer.Arrange(new Rect(finalSize));
        return finalSize;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SignalProperty || change.Property == InsertCommandProperty)
        {
            _plusLayer?.InvalidateVisual();
        }

        if (change.Property == SignalProperty)
        {
            // Without a junction (the trailing wire of an empty chain) the seam is only drawing: not a tab stop, no menu.
            Focusable = Signal is not null;
            ContextMenu!.IsEnabled = Signal is not null;
            Subscribe(VisualRoot is not null ? Signal : null);
            UpdateName();
            OnFrame();
        }
        else if (change.Property == IsCompactProperty)
        {
            _ladder.IsVisible = !IsCompact;
        }
        else if (change.Property == IsQuietProperty)
        {
            _ladder.Opacity = IsQuiet ? 0.55 : 1;
        }
        else if (change.Property == LevelStyleProperty)
        {
            OnFrame();
        }
        else if (change.Property == LampReleaseProperty)
        {
            _midi.FadeMs = LampRelease.TotalMilliseconds;
        }
        else if (change.Property == CaptionFontSizeProperty || change.Property == CaptionForegroundProperty || change.Property == CaptionProperty)
        {
            _caption = null;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        LedColours.Changed += OnLedColoursChanged;
        Glow.Changed += OnLedColoursChanged;
        OnLedColoursChanged(this, EventArgs.Empty);
        Subscribe(Signal);
        UpdateName();
        OnFrame();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Subscribe(null);
        LedColours.Changed -= OnLedColoursChanged;
        Glow.Changed -= OnLedColoursChanged;
        base.OnDetachedFromVisualTree(e);
    }

    // The MIDI LED's lens comes from LedColours and its bloom from Glow, both cached there; a new colour or glow redraws.
    private void OnLedColoursChanged(object? sender, EventArgs e)
    {
        _ladder.ShowZeroDbNotch = LedColours.ShowZeroDbNotch;
        InvalidateVisual();
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        ToolTip.SetTip(this, Describe());
        _hovered = true;
        Redraw();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var over = PartAt(e.GetPosition(this));
        if (over != _over)
        {
            _over = over;
            Cursor = over == Part.None ? Cursor.Default : _hand ??= new Cursor(StandardCursorType.Hand);
            ToolTip.SetTip(this, over switch
            {
                Part.Plus => "Insert a device here: opens the Browser aimed at this gap",
                Part.Routed => $"Also sent to {Signal?.Routes}. Click to open the connections from here.",
                Part.Clip => ClipLamp.Tip(Math.Max(Signal?.Levels.HoldLeft ?? double.NegativeInfinity, Signal?.Levels.HoldRight ?? double.NegativeInfinity)),
                _ => Describe(),
            });
            Redraw();
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovered = false;
        _over = Part.None;
        Cursor = Cursor.Default;
        Redraw();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        switch (PartAt(e.GetPosition(this)))
        {
            case Part.Plus:
                Run(InsertCommand);
                e.Handled = true;
                break;
            case Part.Routed:
                Run(RouteCommand);
                e.Handled = true;
                break;
            case Part.Clip:
                if (!ClipLamp.IsClearAll(e.KeyModifiers) || !ClearAllClips())
                {
                    ClearClip();
                }

                e.Handled = true;
                break;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key is Key.Enter or Key.Space && e.KeyModifiers == KeyModifiers.None)
        {
            Run(InsertCommand);
            e.Handled = true;
        }
        else if (e.Key is Key.Delete or Key.Back && e.KeyModifiers == KeyModifiers.None && ClearClip())
        {
            e.Handled = true;
        }
        else if (e.Key is Key.Delete or Key.Back && e.KeyModifiers == KeyModifiers.Alt && ClearAllClips())
        {
            e.Handled = true;
        }
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        _keyboardFocus = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;
        Redraw();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _keyboardFocus = false;
        Redraw();
    }

    // The seam and the + layer above its ladder: whatever shows or moves the + redraws both.
    private void Redraw()
    {
        InvalidateVisual();
        _plusLayer.InvalidateVisual();
    }

    private void Run(ICommand? command)
    {
        if (command?.CanExecute(Signal) == true)
        {
            command.Execute(Signal);
        }
    }

    private Part PartAt(Point point)
    {
        if (Signal is not { } signal)
        {
            return Part.None;
        }

        if (signal.IsRouted && RoutedRect.Inflate(4).Contains(point))
        {
            return Part.Routed;
        }

        if (ShowsPlus && PlusRect.Inflate((PlusTarget - PlusSize) / 2).Contains(point))
        {
            return Part.Plus;
        }

        // A latched clip clears with a click on the ladder, as on a console's peak lamp. A bare gap draws no ladder, so it
        // offers no invisible target there.
        return !IsCompact && signal.Levels.Clipped && LadderRect.Inflate(3).Contains(point) ? Part.Clip : Part.None;
    }

    public override void Render(DrawingContext context)
    {
        var center = Center;
        var signal = Signal;
        if (IsFocused && Classes.Contains(":focus-visible"))
        {
            // Keyboard focus: a solid outline around the junction, as on the square keys; never a glow.
            context.DrawRectangle(null, ConsolePaint.Pen(Palette.Focus, 1.5), new RoundedRect(new Rect(Bounds.Size).Deflate(1), 4));
        }

        if (signal is { IsInsertionPoint: true })
        {
            // The gap the Browser's next insert goes into, marked as a drop's insertion marker marks it.
            context.DrawRectangle(ConsolePaint.Brush(ConsolePaint.Alpha(Palette.Accent, 0.85)), null, new Rect(center - 1.5, 0, 3, Bounds.Height), 1.5, 1.5);
        }

        if (signal is null)
        {
            return;
        }

        DrawnLamp = null;
        DrawnCaption = null;
        if (IsCompact)
        {
            DrawTap(context, signal);
            return;
        }

        if (ShowCaptions && Caption is { Length: > 0 } text && !signal.IsRouted)
        {
            // On the cards' header midline, above the well; a routed tap owns that spot, and its tooltip names the signal.
            _caption ??= Text(text.ToUpperInvariant(), CaptionBrush, CaptionFontSize);
            context.DrawText(_caption, new Point(center - Math.Round(_caption.Width / 2), Math.Max(0, Math.Round(RoutedCentreY - (_caption.Height / 2)))));
            DrawnCaption = _caption;
        }

        // The LED always shows, hovered and focused too; the + floats over the ladder's lower end, above it.
        var step = signal.CanCarryNotes ? _midi.Step(0) : 0;
        DrawMidiLamp(context, LampCentre, step, signal.CanCarryNotes, new Rect(Bounds.Size));
        DrawnLamp = LampCentre;
        DrawTap(context, signal);
    }

    /// <summary>
    /// Draws the round MIDI LED at <paramref name="centre"/>, <paramref name="step"/> of the way lit: its bloom (from
    /// <see cref="Glow"/>, so the LED glow setting reaches it, clipped to <paramref name="clip"/> so it never spills onto
    /// the cards and falling off inside the seam's half-width), a dark socket, and the lens in the MIDI colour. Where notes
    /// cannot pass the socket holds an empty lens inside a muted ring.
    /// Shared with the Display settings' preview so the two always look alike.
    /// </summary>
    internal static void DrawMidiLamp(DrawingContext context, Point centre, int step, bool canCarryNotes, Rect clip)
    {
        var radius = LampSize / 2;
        var socket = SocketSize / 2;
        var glow = canCarryNotes ? step / (double)LedLevels.Steps : 0;
        if (glow > 0.01 && Glow.Bloom(LedColours.Midi, Palette.GlowAlpha * 1.1) is { } bloom)
        {
            using (context.PushClip(clip))
            using (context.PushOpacity(glow))
            {
                // An ellipse whose gradient reaches nothing at the seam's half-width (less half a pixel), so even at
                // glow strength 2 the light fades out inside the seam instead of being cut at the cards' edges.
                var reach = radius + (Glow.Reach * 2);
                var across = Math.Min(reach, (clip.Width / 2) - 0.5);
                context.DrawEllipse(bloom, null, centre, across, reach);
            }
        }

        context.DrawEllipse(ConsolePaint.Brush(Palette.Well), ConsolePaint.Pen(ConsolePaint.Alpha(ConsolePaint.Black, 0.55)), centre, socket, socket);
        if (!canCarryNotes)
        {
            context.DrawEllipse(null, ConsolePaint.Pen(ConsolePaint.Alpha(Palette.TextMuted, NoNotesRingAlpha), 1), centre, radius - 1, radius - 1);
            return;
        }

        context.DrawEllipse(LedColours.MidiLamp(step), null, centre, radius - 0.5, radius - 0.5);
        if (step == LedLevels.Steps)
        {
            // A lit lens's specular, as on the gain LEDs.
            context.DrawEllipse(ConsolePaint.Brush(ConsolePaint.Alpha(ConsolePaint.White, 0.55)), null, new Point(centre.X - 0.9, centre.Y - 1), 1, 0.8);
        }
    }

    private void DrawTap(DrawingContext context, JunctionSignal signal)
    {
        // The routed tap: the signal is also taken from here.
        if (signal.IsRouted)
        {
            var mark = RoutedRect;
            context.DrawEllipse(ConsolePaint.Brush(Palette.Well), null, mark.Center, (mark.Width / 2) + 1.5, (mark.Height / 2) + 1.5);
            context.DrawEllipse(ConsolePaint.Brush(Palette.Accent), null, mark.Center, mark.Width / 2, mark.Height / 2);
            if (_over == Part.Routed)
            {
                context.DrawEllipse(null, ConsolePaint.Pen(Palette.Accent), mark.Center, (mark.Width / 2) + 2.5, (mark.Height / 2) + 2.5);
            }
        }
    }

    private void DrawPlus(DrawingContext context)
    {
        if (ShowsPlus)
        {
            var plus = PlusRect;
            var hot = _over == Part.Plus;
            context.DrawEllipse(ConsolePaint.Brush(hot ? Palette.Accent : Palette.Key), hot ? null : ConsolePaint.Pen(ConsolePaint.Alpha(ConsolePaint.Black, 0.55)), plus.Center, plus.Width / 2, plus.Height / 2);
            var pen = ConsolePaint.Pen(hot ? Palette.Well : Palette.Text, 1.25, PenLineCap.Round);
            context.DrawLine(pen, new Point(plus.Center.X - 3.5, plus.Center.Y), new Point(plus.Center.X + 3.5, plus.Center.Y));
            context.DrawLine(pen, new Point(plus.Center.X, plus.Center.Y - 3.5), new Point(plus.Center.X, plus.Center.Y + 3.5));
        }
    }

    // Draws the + above the ladder (a later visual child than it); not hit-testable, the junction takes the pointer.
    private sealed class PlusLayer(ChainJunction owner) : Control
    {
        public override void Render(DrawingContext context) => owner.DrawPlus(context);

        protected override Size MeasureOverride(Size availableSize) => default;
    }

    private IBrush CaptionBrush => CaptionForeground ?? ConsolePaint.Brush(Palette.TextSecondary);

    private static FormattedText Text(string text, IBrush brush, double size) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, ConsolePaint.Typeface("Font.Ui", FontWeight.SemiBold), size, brush);

    // Each frame: the lamp follows the notes (on at once, fading over LampRelease on LedMotion's clock) and the ladder takes the levels. Nothing is
    // invalidated unless what is shown has changed, so idle seams cost nothing.
    private void OnFrame()
    {
        if (Signal is not { } signal)
        {
            _ladder.IsReady = false;
            return;
        }

        var drawn = _midi.Step(0);
        _midi.Set(0, signal.NotesHeld, LedMotion.Now);
        if (_midi.Step(0) != drawn)
        {
            InvalidateVisual();
        }

        var levels = signal.Levels;
        var ready = signal.CanCarryAudio && levels.IsActive;
        _ladder.IsReady = ready;
        if (ready)
        {
            LadderLevels.Show(_ladder, levels, LevelStyle);
        }

        _ladder.IsClipped = signal.CanCarryAudio && levels.Clipped;

        // Under the pointer the description follows what is there, but is rebuilt only when that changes (as on main), so
        // a steady signal costs nothing while hovered.
        if (_hovered && _over == Part.None)
        {
            var shown = (ready, levels.PeakLeft, levels.PeakRight, levels.RmsLeft, levels.RmsRight, levels.HoldLeft, levels.HoldRight, levels.Clipped, signal.NotesHeld);
            if (shown != _described)
            {
                _described = shown;
                ToolTip.SetTip(this, Describe());
            }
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
            old.PropertyChanged -= _changed;
        }

        _subscribed = signal;
        _midi.Set(0, false, 0, instant: true);
        if (signal is not null)
        {
            signal.Levels.Updated += _updated;
            signal.PropertyChanged += _changed;
        }
    }

    private void UpdateName() => AutomationProperties.SetName(this, Signal?.Label ?? "Signal");

    // For screen readers: a button named after the junction ("After Arpeggiator"), whose help text says what is there now,
    // and whose invoke aims the Browser at its gap, as Enter and the + do.
    private sealed class JunctionPeer(ChainJunction owner) : ControlAutomationPeer(owner), IInvokeProvider
    {
        public void Invoke() => owner.Run(owner.InsertCommand);

        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;

        protected override string? GetNameCore() => owner.Signal?.Label ?? base.GetNameCore();

        protected override string? GetHelpTextCore() => owner.Describe();

        protected override bool IsContentElementCore() => owner.Signal is not null;

        protected override bool IsControlElementCore() => owner.Signal is not null;
    }
}
