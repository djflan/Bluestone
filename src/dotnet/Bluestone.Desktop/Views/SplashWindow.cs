using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Bluestone.Desktop.Theme;

namespace Bluestone.Desktop.Views;

/// <summary>
/// A borderless window that is a slab of black marble with glowing blue and amber veins and the product name. While
/// Bluestone starts it shows what start-up is doing right now; a failed start shows the error and a Quit button instead
/// of leaving the splash up for ever. As About Bluestone (<see cref="CreateAbout"/>) it shows the licence and the
/// non-affiliation notice instead, and closes on Esc or when another window is clicked.
/// </summary>
internal sealed class SplashWindow : Window
{
    public const string NonAffiliationNotice =
        "Bluestone is an independent open-source project and is not affiliated with, authorized, sponsored, or endorsed by the owners " +
        "of the products, formats, or standards it names. Product names and trademarks belong to their respective owners and are used " +
        "only to identify products and describe compatibility. VST is a registered trademark and ASIO is a trademark of Steinberg " +
        "Media Technologies GmbH.";

    public const string Summary =
        "A device-centric digital audio workstation built for tight timing and accuracy, where hardware instruments, " +
        "plugins, and Bluestone's own devices work side by side as peers. Open source under the MIT License.";

    private readonly TextBlock _status;
    private readonly TextBlock _detail;
    private readonly ProgressBar _progress;

    // The progress fill's glow and its top highlight, sized to the fill; the bar's template clips anything drawn in it.
    private readonly Border _fillGlow = new()
    {
        Height = 6,
        CornerRadius = new CornerRadius(3),
        HorizontalAlignment = HorizontalAlignment.Left,
        Background = new SolidColorBrush(Of(Brand.F7Art.Splash.FillGlow)),
        BoxShadow = new BoxShadows(new BoxShadow { Blur = 7, Spread = 0.5, Color = Of(Brand.F7Art.Splash.FillGlow) }),
        IsVisible = false,
    };

    private readonly Border _fillSheen = new()
    {
        Height = 1,
        Margin = new Thickness(3, 0, 0, 0),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        Background = new SolidColorBrush(Of(Brand.F7Art.Splash.FillSheen)) { Opacity = 0.7 },
        IsVisible = false,
    };
    private readonly Button _quit;

    private bool _closing;

    /// <summary>The start-up splash.</summary>
    public SplashWindow()
        : this(about: false)
    {
    }

    private SplashWindow(bool about)
    {
        IsAbout = about;
        Title = about ? "About Bluestone" : "Bluestone";
        Width = 620;
        Height = about ? 340 : 300;
        CanResize = false;
        ShowInTaskbar = !about;
        WindowStartupLocation = about ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        WindowDecorations = WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;

        _status = new TextBlock { Text = "Starting…", Foreground = new SolidColorBrush(StatusText), FontSize = 13, FontWeight = FontWeight.SemiBold };
        _detail = new TextBlock
        {
            Foreground = new SolidColorBrush(MutedText),
            FontSize = 11,
            TextTrimming = TextTrimming.PrefixCharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        _progress = Progress();
        _quit = new Button { Content = "Quit", IsVisible = false, HorizontalAlignment = HorizontalAlignment.Right };
        _quit.Click += (_, _) => QuitRequested?.Invoke(this, EventArgs.Empty);

        // The stone and the wordmark sit where the approved F7 composition puts them: the gem's centre a little left of a
        // third of the way across and on the wordmark's baseline.
        // About keeps the same composition a little smaller and higher, clear of its small print.
        var gemRadius = SlabHeight * Brand.F7Art.Splash.GemRadius * (about ? Brand.F7Art.Splash.AboutGemScale : 1);
        var markBox = Math.Round(2 * gemRadius / (Brand.F7Art.Radius * 2 / Brand.F7Mark.DesignBox));
        var gemX = SlabWidth * Brand.F7Art.Splash.GemX;
        var gemY = SlabHeight * (about ? Brand.F7Art.Splash.AboutGemY : Brand.F7Art.Splash.GemY);
        var title = new Panel
        {
            Children =
            {
                new Controls.StoneMark
                {
                    Width = markBox,
                    Height = markBox,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(gemX - (markBox / 2) - SideMargin, gemY - (markBox / 2), 0, 0),
                },
                new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(gemX + (gemRadius * 0.866) + WordmarkGap - SideMargin, gemY - 46, 0, 0),
                    Spacing = 4,
                    Children =
                    {
                        Wordmark(),
                        new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 8,
                            Margin = new Thickness(2, 0, 0, 0),
                            Children =
                            {
                                new TextBlock { Text = AppVersion.Release, FontSize = 12, LetterSpacing = 3, Foreground = new SolidColorBrush(VersionText) },
                                new TextBlock { Text = AppVersion.Commit, FontSize = 12, LetterSpacing = 2, Foreground = new SolidColorBrush(MutedText) { Opacity = 0.7 }, IsVisible = AppVersion.Commit.Length > 0 },
                                new Border { Width = 1, Height = 12, Margin = new Thickness(10, 0), VerticalAlignment = VerticalAlignment.Center, Background = new SolidColorBrush(VersionText) { Opacity = 0.6 } },
                                new TextBlock { Text = "PRE-RELEASE", FontSize = 12, FontWeight = FontWeight.Medium, LetterSpacing = 3.5, Foreground = new SolidColorBrush(PreRelease) },
                            },
                        },
                    },
                },
            },
        };

        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
        };
        footer.Children.Add(_status);
        Grid.SetRow(_detail, 1);
        _detail.Margin = new Thickness(0, 3, 0, 0);
        footer.Children.Add(_detail);
        Grid.SetColumn(_quit, 1);
        Grid.SetRow(_quit, 1);
        footer.Children.Add(_quit);
        var bar = new Panel { Margin = new Thickness(0, 9, 0, 0), Children = { _fillGlow, _progress, _fillSheen } };
        Grid.SetRow(bar, 2);
        Grid.SetColumnSpan(bar, 2);
        footer.Children.Add(bar);
        _progress.SizeChanged += (_, _) => FitFillLight();

        // A margin round the marble leaves room for its shadow in the see-through window.
        var shadow = new Border
        {
            Margin = new Thickness(Inset),
            CornerRadius = new CornerRadius(Controls.MarbleSlab.CornerRadius),
            Background = Brushes.Black,
            BoxShadow = BoxShadows.Parse("0 10 30 0 #B0000000"),
        };
        var content = new Border
        {
            Margin = new Thickness(Inset),
            Padding = new Thickness(SideMargin, 0, SideMargin, 25),
            Child = new DockPanel
            {
                Children = { WithDock(about ? AboutFooter() : footer, Dock.Bottom), title },
            },
        };

        var layers = new Panel { Children = { shadow, new Controls.MarbleSlab { Margin = new Thickness(Inset), ForAbout = about } } };
        if (about)
        {
            // The small print sits on a darker fade so the veins do not run through it.
            layers.Children.Add(new Border
            {
                Margin = new Thickness(Inset),
                Height = 170,
                VerticalAlignment = VerticalAlignment.Bottom,
                CornerRadius = new CornerRadius(0, 0, Controls.MarbleSlab.CornerRadius, Controls.MarbleSlab.CornerRadius),
                Background = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                    GradientStops = Stops(Brand.F7Art.Splash.Scrim),
                },
            });
        }

        layers.Children.Add(content);
        Content = layers;
    }

    /// <summary>The space round the marble for its shadow.</summary>
    private const double Inset = 16;

    /// <summary>The slab's size (the window less its shadow margin), which the F7 composition is laid out on.</summary>
    private const double SlabWidth = 620 - (2 * Inset);
    private const double SlabHeight = 300 - (2 * Inset);

    /// <summary>The start-up text and progress bar's distance from the slab's sides, and the gap from the gem to the wordmark.</summary>
    private const double SideMargin = 31;
    private const double WordmarkGap = 34;

    // The splash's text colors, measured from the approved F7 composition; the theme's muted text is too dark on the stone.
    private static readonly Color StatusText = Of(Brand.F7Art.Splash.Status);
    private static readonly Color MutedText = Of(Brand.F7Art.Splash.Detail);
    private static readonly Color VersionText = Of(Brand.F7Art.Splash.Version);
    private static readonly Color PreRelease = Of(Brand.F7Art.Splash.PreRelease);

    /// <summary>The progress fill's glow, for tests.</summary>
    internal Border FillGlow => _fillGlow;

    /// <summary>Whether this is About Bluestone rather than the start-up splash.</summary>
    public bool IsAbout { get; }

    /// <summary>About Bluestone: the splash with the licence and notice in place of start-up progress. Show it with an owner.</summary>
    public static SplashWindow CreateAbout() => new(about: true);

    protected override void OnKeyDown(Avalonia.Input.KeyEventArgs e)
    {
        if (IsAbout && e.Key == Avalonia.Input.Key.Escape)
        {
            e.Handled = true;
            CloseOnce();
            return;
        }

        base.OnKeyDown(e);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (IsAbout)
        {
            // Closes when the user clicks another window (or switches app), like a popover. Posted, because a window also
            // deactivates while it is being closed (by its owner closing, or quitting), and closing it again from inside
            // that would touch the already destroyed native window and crash.
            Deactivated += (_, _) => Dispatcher.UIThread.Post(CloseOnce);
            Activate();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closing = true;
        base.OnClosed(e);
    }

    private void CloseOnce()
    {
        if (!_closing)
        {
            _closing = true;
            Close();
        }
    }

    private static StackPanel AboutFooter() => new()
    {
        Spacing = 8,
        Children =
        {
            new TextBlock { Text = Summary, FontSize = 12, Foreground = new SolidColorBrush(Palette.Text), TextWrapping = TextWrapping.Wrap },
            new TextBlock { Text = NonAffiliationNotice, FontSize = 10, Foreground = new SolidColorBrush(Palette.TextSecondary), TextWrapping = TextWrapping.Wrap, LineHeight = 14 },
        },
    };

    /// <summary>Raised when the user asks to quit after start-up failed.</summary>
    public event EventHandler? QuitRequested;

    /// <summary>Shows what start-up is doing. <paramref name="fraction"/> is 0–1, or null when how long it takes is unknown.</summary>
    public void Report(string status, string? detail = null, double? fraction = null)
    {
        _status.Text = status;
        _detail.Text = detail ?? string.Empty;
        _progress.IsIndeterminate = fraction is null;
        _progress.Value = fraction ?? 0;
        FitFillLight();
    }

    private void FitFillLight()
    {
        var fill = _progress.IsIndeterminate || !_progress.IsVisible ? 0 : _progress.Bounds.Width * Math.Clamp(_progress.Value, 0, 1);
        _fillGlow.IsVisible = _fillSheen.IsVisible = fill >= 6;
        _fillGlow.Width = fill;
        _fillSheen.Width = Math.Max(0, fill - 6);
    }

    /// <summary>Start-up failed: says why and offers to quit.</summary>
    public void ShowFailure(string message)
    {
        _status.Text = "Bluestone could not start";
        _status.Foreground = new SolidColorBrush(Palette.Record);
        _detail.Text = message;
        _detail.TextWrapping = TextWrapping.Wrap;
        _progress.IsVisible = false;
        FitFillLight();
        _quit.IsVisible = true;
    }

    /// <summary>Completes once the window has drawn a frame showing the latest <see cref="Report"/>, so long steps run after it is visible.</summary>
    public async Task RenderedAsync()
    {
        var frame = new TaskCompletionSource();
        RequestAnimationFrame(_ => frame.TrySetResult());
        using (var frameWait = new CancellationTokenSource())
        {
            // Wait at most 100 ms for the frame, then cancel the timer so it does not linger (CA2027).
            await Task.WhenAny(frame.Task, Task.Delay(100, frameWait.Token));
            await frameWait.CancelAsync();
        }

        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    /// <summary>The product name in bold white capitals.</summary>
    private static TextBlock Wordmark() => new()
    {
        Text = "BLUESTONE",
        FontSize = 48,
        FontWeight = FontWeight.Bold,
        Foreground = Brushes.White,
        HorizontalAlignment = HorizontalAlignment.Left,
        IsHitTestVisible = false,
    };

    /// <summary>
    /// The progress bar: a 6-pixel pill whose fill is electric cyan brightening to its leading edge, glowing softly, over a
    /// translucent steel-blue track.
    /// </summary>
    private static ProgressBar Progress()
    {
        var bar = new ProgressBar
        {
            IsIndeterminate = true,
            Height = 6,
            MinHeight = 6,
            Minimum = 0,
            Maximum = 1,
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Of(Brand.F7Art.Splash.Track)),
            Foreground = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                GradientStops = Stops(Brand.F7Art.Splash.Fill),
            },
        };

        return bar;
    }

    private static Color Of(SkiaSharp.SKColor color) => Color.FromArgb(color.Alpha, color.Red, color.Green, color.Blue);

    private static GradientStops Stops(Brand.F7Art.Stop[] stops)
    {
        var result = new GradientStops();
        foreach (var stop in stops)
        {
            result.Add(new GradientStop(Of(stop.Color), stop.At));
        }

        return result;
    }

    private static Control WithDock(Control control, Dock dock)
    {
        DockPanel.SetDock(control, dock);
        return control;
    }
}
