using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bluestone.Presentation;

namespace Bluestone.Desktop.Views;

/// <summary>The shared docked and detached view for the track-owned mixer console.</summary>
/// <remarks>
/// The strips area sets a height tier on the view. At or above <c>Mixer.RoomyStripHeight</c> every band has its full
/// height. Below it the view is <c>tight</c>: one-line readouts and a shorter name block, with the star-sized rails giving
/// up height first, so the default docked mixer keeps its insert stack and sends. Below <c>Mixer.FullStripHeight</c> it
/// is also <c>short</c>: the processing band folds into a one-line cue that still opens every device and send.
/// </remarks>
public partial class MixerConsoleView : UserControl
{
    private const string TightClass = "tight";
    private const string ShortClass = "short";

    private MixerConsoleViewModel? _console;

    static MixerConsoleView()
    {
        // A class handler, not one on the view: the chain and Master flyouts render their rows in a popup outside the view.
        Button.KeyDownEvent.AddClassHandler<Button>(ToggleInsertPower, RoutingStrategies.Tunnel);
    }

    public MixerConsoleView()
    {
        InitializeComponent();
        StripsArea.SizeChanged += (_, e) => UpdateHeightClasses(e.NewSize.Height);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Listen(IsAttachedToVisualTree() ? DataContext as MixerConsoleViewModel : null);
    }

    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Listen(DataContext as MixerConsoleViewModel);
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        Listen(null);
        base.OnDetachedFromVisualTree(e);
    }

    // Only while shown, so a closed detached Mixer is not kept alive by the console it showed.
    private void Listen(MixerConsoleViewModel? console)
    {
        if (ReferenceEquals(console, _console))
        {
            return;
        }

        if (_console is not null)
        {
            _console.RevealRequested -= OnRevealRequested;
        }

        _console = console;
        if (_console is not null)
        {
            _console.RevealRequested += OnRevealRequested;
        }
    }

    private bool IsAttachedToVisualTree() => TopLevel.GetTopLevel(this) is not null;

    // "Show in Mixer" (the Device View's Out strip ↗): scroll that track's strip into sight. Master is pinned, always in
    // sight. Posted so a Mixer that was just shown has laid its strips out first.
    private void OnRevealRequested(object? sender, MixerMeterStripViewModel strip)
    {
        if (strip is not MixerTrackStripViewModel)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => TrackStrips.ContainerFromItem(strip)?.BringIntoView(), DispatcherPriority.Loaded);
    }

    private void UpdateHeightClasses(double height)
    {
        var known = height > 0;
        Classes.Set(TightClass, known && height < Token("Mixer.RoomyStripHeight"));
        Classes.Set(ShortClass, known && height < Token("Mixer.FullStripHeight"));
    }

    private double Token(string key) =>
        this.TryFindResource(key, out var value) && value is double tokenHeight ? tokenHeight : double.PositiveInfinity;

    /// <summary>
    /// An insert row has one Tab stop, its name: Enter opens the device and Space turns it on or off, so a keyboard user
    /// reaches bypass without a second stop per row. Handled on the way down so the name button does not also click; this
    /// holds wherever the row is, in a strip or in a flyout.
    /// </summary>
    private static void ToggleInsertPower(Button button, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None || !ReferenceEquals(e.Source, button))
        {
            return;
        }

        if (button is { DataContext: MixerInsertViewModel insert } && button.Classes.Contains("insertName"))
        {
            insert.IsEnabled = !insert.IsEnabled;
            e.Handled = true;
        }
    }
}
